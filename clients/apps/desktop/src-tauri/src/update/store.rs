//! What the updater keeps between runs: the highest accepted sequence with the manifest bytes accepted at it, the
//! last installation attempt (with the installer's code and the user's permission to try it once more), and the
//! last package refused after its download.
//!
//! Where: `update-state.json` in the shell's own data folder (`%LOCALAPPDATA%\Yanki\Desktop`, beside `state.json`).
//! Why there: nothing but the shell writes it. The page has no file system (the bridge has none, and the WebView2
//! profile is a separate folder the page's storage cannot leave); the server only answers requests. Lowering the
//! sequence therefore takes code running as the user, which can equally replace the per-user installation's own
//! files; a place above the user (HKLM, ProgramData) would need rights the shell does not have and the per-user
//! installation could not write. For an installation IT made for the machine the shell installs nothing, so there the
//! sequence only keeps a replayed old manifest from showing "a new version exists". The registry is not used: a test
//! run must not write it, and one file keeps the two values consistent with each other.

use std::path::PathBuf;

use serde::{Deserialize, Serialize};

use super::verify::Accepted;

/// One handing-over of a package to the installer.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Attempt {
    pub version: String,
    pub sha256: String,
    /// How many times this package was handed over.
    pub count: u32,
    /// When it was last handed over (ms since the epoch).
    pub last_at: f64,
    /// The window was hidden (in the tray) at the hand-over: the new version starts in the tray as well.
    #[serde(default)]
    pub hidden: bool,
    /// The installer's exit code when it ended while the shell still watched it (a refusal before anything was
    /// installed); absent when the shell quit with the installer still running.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub code: Option<i32>,
    /// The user allowed one more hand-over of this package from the tray menu, not used yet.
    #[serde(default)]
    pub granted: bool,
    /// When the user last allowed one (ms since the epoch): at most once a day for the same package.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub granted_at: Option<f64>,
}

impl Attempt {
    /// A new record of a hand-over of this package (count 1, nothing granted).
    pub fn new(version: &str, sha256: &str, at: f64) -> Attempt {
        Attempt {
            version: version.into(),
            sha256: sha256.into(),
            count: 1,
            last_at: at,
            hidden: false,
            code: None,
            granted: false,
            granted_at: None,
        }
    }
}

/// A downloaded package the shell refused, so that the next looks do not download the same bytes again.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Refused {
    /// The signed SHA-256 of the package that was refused.
    pub sha256: String,
    /// The bytes had that SHA-256 and their signer was refused (Authenticode): the same bytes are refused again,
    /// always. Otherwise (the bytes that came were not the signed ones) they may be downloaded again a day later.
    pub conclusive: bool,
    /// When (ms since the epoch).
    pub at: f64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Saved {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sequence: Option<i64>,
    /// The accepted manifest bytes, standard base64.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub manifest: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub attempt: Option<Attempt>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub refused: Option<Refused>,
}

impl Saved {
    pub fn accepted(&self) -> Option<Accepted> {
        use base64::Engine;
        let manifest = base64::engine::general_purpose::STANDARD.decode(self.manifest.as_deref()?).ok()?;
        Some(Accepted { sequence: self.sequence?, manifest })
    }

    pub fn set_accepted(&mut self, a: &Accepted) {
        use base64::Engine;
        self.sequence = Some(a.sequence);
        self.manifest = Some(base64::engine::general_purpose::STANDARD.encode(&a.manifest));
    }
}

pub trait Store: Send + Sync {
    fn load(&self) -> Saved;
    /// Durable when it returns `Ok`.
    fn save(&self, saved: &Saved) -> Result<(), String>;
}

/// The file of a real run (and of a test run, in its own data folder).
pub struct FileStore {
    pub path: PathBuf,
}

impl Store for FileStore {
    fn load(&self) -> Saved {
        // An unreadable or damaged file reads as empty: the user (the only one who can write it) has reset it.
        crate::shell::read_json(&self.path)
    }

    fn save(&self, saved: &Saved) -> Result<(), String> {
        // Written to a temporary file, flushed to the disk, then renamed over the old one: a crash never leaves half
        // a file, and a full disk fails here, before the shell acts on what it could not remember.
        use std::io::Write;
        let tmp = self.path.with_extension("tmp");
        let bytes = serde_json::to_vec_pretty(saved).map_err(|e| e.to_string())?;
        let mut file = std::fs::File::create(&tmp).map_err(|e| e.to_string())?;
        file.write_all(&bytes).and_then(|_| file.sync_all()).map_err(|e| e.to_string())?;
        drop(file);
        std::fs::rename(&tmp, &self.path).map_err(|e| e.to_string())
    }
}

/// Unit tests.
#[cfg(test)]
#[derive(Default)]
pub struct MemoryStore {
    pub saved: std::sync::Mutex<Saved>,
    pub fail_saves: std::sync::atomic::AtomicBool,
}

#[cfg(test)]
impl Store for MemoryStore {
    fn load(&self) -> Saved {
        self.saved.lock().map(|s| s.clone()).unwrap_or_default()
    }

    fn save(&self, saved: &Saved) -> Result<(), String> {
        if self.fail_saves.load(std::sync::atomic::Ordering::Relaxed) {
            return Err("disk full".into());
        }
        *self.saved.lock().map_err(|e| e.to_string())? = saved.clone();
        Ok(())
    }
}
