//! The state of one run of the shell and the files it keeps in its data folder.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use serde::{Deserialize, Serialize};
use serde_json::json;
use url::Url;

use crate::address::{self, AddressStore, Resolved, Source};
use crate::config::Config;
use crate::i18n::Strings;
use crate::log::Log;
use crate::origin::NavPolicy;
use crate::presence::Presence;
use crate::registry::{Hive, Registry};
use crate::seams::{Notifier, Opener, Prompter, Ringer};

/// What the configured address is, as the shell sees it now.
#[derive(Debug, Clone)]
pub enum AddressState {
    Configured(Url, Source),
    InvalidPolicy,
    Missing,
}

/// The "server cannot be reached" page's schedule.
#[derive(Debug, Default, Clone)]
pub struct Retry {
    pub attempt: u32,
    /// When the next attempt starts (ms since the epoch), while the page is shown.
    pub next_at: Option<f64>,
    /// Bumped by every new schedule: a sleeping timer of an older one does nothing.
    pub generation: u64,
}

/// Seconds before attempt `n` (1-based): 1, 2, 4, 8, 15, then every 30.
pub fn backoff_seconds(attempt: u32) -> u64 {
    match attempt {
        0 | 1 => 1,
        2 => 2,
        3 => 4,
        4 => 8,
        5 => 15,
        _ => 30,
    }
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UserSettings {
    /// The user's answer on the setup page (the third source of the address).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub server_url: Option<String>,
}

#[derive(Debug, Default, Serialize, Deserialize, Clone)]
#[serde(rename_all = "camelCase")]
pub struct RememberedPin {
    /// The configured address the pin was reached from.
    pub address: String,
    pub origin: String,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ShellState {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pin: Option<RememberedPin>,
}

pub fn read_json<T: for<'de> Deserialize<'de> + Default>(path: &Path) -> T {
    std::fs::read(path).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or_default()
}

/// Writes through a temporary file, so a crash never leaves half a file.
pub fn write_json<T: Serialize>(path: &Path, value: &T) -> std::io::Result<()> {
    let tmp = path.with_extension("tmp");
    std::fs::write(&tmp, serde_json::to_vec_pretty(value)?)?;
    std::fs::rename(tmp, path)
}

pub struct Paths {
    pub data: PathBuf,
    pub profile: PathBuf,
    pub settings: PathBuf,
    pub state: PathBuf,
    pub window_state: PathBuf,
    pub logs: PathBuf,
}

impl Paths {
    pub fn new(data: PathBuf) -> Paths {
        Paths {
            profile: data.join("WebView2"),
            settings: data.join("settings.json"),
            state: data.join("state.json"),
            window_state: data.join("window-state.json"),
            logs: data.join("logs"),
            data,
        }
    }
}

/// The address sources of a real run: the registry, then the settings file.
pub struct RegistryAddresses<'a> {
    pub registry: &'a dyn Registry,
    pub settings: &'a Path,
    pub test_policy: Option<String>,
    pub test_installed: Option<String>,
    pub test: bool,
}

impl AddressStore for RegistryAddresses<'_> {
    fn policy(&self) -> Option<String> {
        if self.test {
            return self.test_policy.clone();
        }
        self.registry.read_string(Hive::LocalMachine, address::POLICY_KEY, address::SERVER_URL_VALUE)
    }
    fn installed(&self) -> Option<String> {
        if self.test {
            return self.test_installed.clone();
        }
        self.registry
            .read_string(Hive::LocalMachine, address::INSTALL_KEY, address::SERVER_URL_VALUE)
            .or_else(|| self.registry.read_string(Hive::CurrentUser, address::INSTALL_KEY, address::SERVER_URL_VALUE))
    }
    fn user(&self) -> Option<String> {
        read_json::<UserSettings>(self.settings).server_url
    }
}

pub struct Shell {
    pub config: Config,
    pub paths: Paths,
    pub language: &'static str,
    pub strings: &'static Strings,
    pub log: Arc<Log>,
    pub registry: Box<dyn Registry>,
    pub notifier: Box<dyn Notifier>,
    pub opener: Box<dyn Opener>,
    pub prompter: Arc<dyn Prompter>,
    pub ringer: Arc<dyn Ringer>,
    pub exe: PathBuf,

    pub nav: Mutex<NavPolicy>,
    pub address: Mutex<AddressState>,
    pub retry: Mutex<Retry>,
    /// The origin of the top-level document now shown (set when its content starts loading).
    pub current_origin: Mutex<Option<String>>,
    /// The web application on the current document said hello over the bridge (it handles `desktop://open`).
    pub page_ready: AtomicBool,
    /// A path to open once the origin is pinned (a link or a notice that came early).
    pub pending_path: Mutex<Option<String>>,
    pub shown: AtomicBool,
    /// The saved window state was maximized: applied when the window is first shown (`ui::show_window`).
    pub maximize_on_show: AtomicBool,
    pub unread: AtomicU32,
    pub next_download: AtomicU64,
    /// Whether the person can see and use the window (presence.rs).
    pub presence: Presence,
    /// The page on the pinned origin said it has work in hand (an upload, a set of files waiting, an unsent message):
    /// the updater's restart waits (update.rs). Cleared when another document starts loading (it reports its own).
    pub page_pending: AtomicBool,
    /// The rings of incoming calls and the call this device is in (ring.rs).
    pub calls: crate::ring::Calls,
    /// The system proxy resolver switch in this run and its fall-back (resolver.rs).
    pub resolver: crate::resolver::Run,
    /// The WebView2 runtime version read at the start (resolver.rs; `None`: not read or not known).
    pub resolver_runtime: Option<String>,
    /// The loop guard of the page's failed processes (crash.rs).
    pub crash: Mutex<crate::crash::Budget>,
}

impl Shell {
    pub fn resolve_address(&self) -> AddressState {
        let store = RegistryAddresses {
            registry: self.registry.as_ref(),
            settings: &self.paths.settings,
            test_policy: self.config.test_policy_url.clone(),
            test_installed: self.config.test_installed_url.clone(),
            test: self.config.test,
        };
        let state = match address::resolve(&store) {
            Resolved::Address(url, source) => AddressState::Configured(url, source),
            Resolved::InvalidPolicy(e) => {
                self.log.event("address.invalid-policy", json!({ "error": e }));
                AddressState::InvalidPolicy
            }
            Resolved::None => AddressState::Missing,
        };
        if let Ok(mut a) = self.address.lock() {
            *a = state.clone();
        }
        state
    }

    pub fn configured(&self) -> Option<(Url, Source)> {
        match &*self.address.lock().ok()? {
            AddressState::Configured(u, s) => Some((u.clone(), *s)),
            _ => None,
        }
    }

    pub fn pinned(&self) -> Option<String> {
        self.nav.lock().ok()?.pinned().map(String::from)
    }

    /// Whether the top-level document now shown is on the pinned origin.
    pub fn on_pinned_origin(&self) -> bool {
        let current = self.current_origin.lock().ok().and_then(|c| c.clone());
        current.is_some() && current == self.pinned()
    }

    pub fn remember_pin(&self, address: &Url, origin: &str) {
        let mut state: ShellState = read_json(&self.paths.state);
        let previous = state.pin.as_ref().map(|p| p.origin.clone());
        if previous.as_deref() != Some(origin) {
            self.log.event("origin.changed", json!({ "hadPin": previous.is_some() }));
        }
        state.pin = Some(RememberedPin { address: address.to_string(), origin: origin.to_string() });
        if let Err(e) = write_json(&self.paths.state, &state) {
            self.log.event("state.write-failed", json!({ "error": e.to_string() }));
        }
    }

    pub fn save_user_address(&self, url: &Url) -> std::io::Result<()> {
        let mut settings: UserSettings = read_json(&self.paths.settings);
        settings.server_url = Some(url.to_string());
        write_json(&self.paths.settings, &settings)
    }

    pub fn unread(&self) -> u32 {
        self.unread.load(Ordering::Relaxed)
    }

    pub fn page_pending(&self) -> bool {
        self.page_pending.load(Ordering::Relaxed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn retry_backs_off_to_thirty_seconds() {
        let s: Vec<u64> = (1..=8).map(backoff_seconds).collect();
        assert_eq!(s, vec![1, 2, 4, 8, 15, 30, 30, 30]);
    }
}
