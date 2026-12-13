//! The updater (docs/m4-plan.md T5, T6, K3, K4; docs/protocol.md "Güncellemeler (M4; T5, T6)"). The shell's own code,
//! not Tauri's updater plugin. It is the one piece of the shell that runs a downloaded file, so what is installed is
//! decided by two signatures checked here and nowhere else: the manifest's (ECDSA P-256 with a key compiled into the
//! shell, `verify.rs`) and the package's Authenticode signature with a pinned signer (`package.rs`). The server, the
//! network and the page are not trusted with it.
//!
//! - **When it looks**: once soon after start, then every six hours with a random spread (`rules.rs`), and when the
//!   page says "look" (`desktop_update_check`, at most once in ten minutes). The page may only say "look" and read the
//!   state; it never gives a manifest, an address, a file or a version.
//! - **Where from**: `/updates/desktop/manifest` on the node's origin (the pinned one; before the pin, the one pinned
//!   in an earlier run for the same configured address; else the configured address's). The package's address is
//!   that origin and the signed `package.path`, which the verifier only accepts as the fixed prefix and the version.
//! - **How**: through WebView2's network stack (`cdp.rs`, `Network.loadNetworkResource`: the application's proxy, PAC
//!   and certificate behaviour). When that DevTools method is missing or fails, through WinHTTP (`winhttp.rs`: stable,
//!   documented, the machine's proxy configuration). The checks after the bytes arrive are the same for both.
//! - **What it installs**: only on a per-user installation (K4); IT's per-machine copy and a build without pinned
//!   signers only say that a new version exists; a copy that is not installed does nothing. The package goes to the
//!   shell's own folder (`<data>\updates`), is checked for size and SHA-256 against the signed manifest, opened so that
//!   nobody can change it, checked again with Authenticode on that same handle, and handed to `msiexec` by the
//!   installer's contract while the handle is open. The restart waits until the user is away (`rules::quiet`) and,
//!   for four hours at most, while the page has work in hand (`rules::held_by_work`; the page says so over the
//!   bridge, `desktop_set_pending`); the quit after the hand-over is the orderly one (`ui::quit_app`). Just
//!   before the hand-over the manifest is fetched once more, and the package is handed over only if it is still the
//!   offer (a withdrawal or a newer release published in the meantime wins).
//! - **How it ends**: the shell watches the `msiexec` it started for a few seconds (`rules::WATCH_INSTALLER_MS`) with
//!   the package still held. Still running, or a success: the installation is under way and the shell quits. 1618
//!   (another installation is running): nothing happened; the shell stays, keeps the package, does not count the
//!   attempt and tries again at a look fifteen minutes or more later. Any other code: refused before anything was
//!   installed; the shell stays and the state is "failed".
//! - **When it fails**: a package handed over after which the version did not change (refused at once, or failed
//!   after the shell had quit) is not handed over again without the user (`rules::may_attempt`): the tray menu offers
//!   one more try, at most once a day for the same package (`rules::retry_offered`); the note says so and names IT. A
//!   package refused after its download is not downloaded again at every look (`rules::may_download`).

pub mod package;
pub mod rules;
pub mod store;
pub mod verify;
pub(crate) mod winhttp;

use std::collections::VecDeque;
use std::fs::File;
use std::io::Write;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc;
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::json;
use sha2::{Digest, Sha256};
use tauri::{AppHandle, Emitter, Manager};
use url::Url;

use crate::cdp::{self, FetchError};
use crate::log::{now_ms, Log};
use crate::registry::{Hive, Registry};
use crate::shell::{read_json, Shell, ShellState};
use crate::ui::WINDOW;
use package::{Installer, PackageTrust, Refusal, Started};
use rules::{Ending, InstallKind, LastAttempt, LookGate};
use store::{Attempt, FileStore, Refused, Store};
use verify::{Offer, TrustedKey, Verdict};

/// Shell to page: the update state changed (`Status`). The page listens on the pinned origin only (the ACL).
pub const EVENT: &str = "desktop://update";
/// The installer records the folder of `yanki-desktop.exe` here (HKLM per machine, HKCU per user).
pub const INSTALL_DIR_VALUE: &str = "InstallDir";
/// The largest package the shell downloads (the node stores at most 64 MiB; the thin shell is ~15 MB).
pub const MAX_PACKAGE: u64 = 256 * 1024 * 1024;
const MAX_MANIFEST: usize = 64 * 1024;
/// The verified package's name in the shell's folder: fixed, never taken from the server or the manifest.
const PACKAGE_FILE: &str = "yanki-desktop-update.msi";
const PARTIAL_FILE: &str = "download.part";
/// What the updater keeps between runs (`store.rs`), in the shell's data folder.
const STATE_FILE: &str = "update-state.json";

/// The state the page reads.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Status {
    /// `idle`, `checking`, `downloading` (an update is being prepared), `ready` (verified, waiting for a quiet
    /// moment), `restarting`, `available` (a new version exists; this copy does not install it: IT's copy, or a build
    /// without pinned signers), `failed` (the last installation of this version did not happen), `updated` (this run
    /// is the new version, started by the installer).
    pub state: &'static str,
    pub current_version: String,
    /// The new version (`downloading` to `available`, `failed`), or the running one (`updated`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
}

/// Which way the bytes came.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Route {
    DevTools,
    WinHttp,
}

impl Route {
    fn name(self) -> &'static str {
        match self {
            Route::DevTools => "devtools",
            Route::WinHttp => "winhttp",
        }
    }
}

/// The first path, and the second only when the first fails (an error, not an HTTP answer). Returns the result,
/// the route that gave it, and the first path's error when the second was used.
pub fn with_fallback<T>(
    primary: impl FnOnce() -> Result<T, String>,
    fallback: impl FnOnce() -> Result<T, String>,
) -> (Result<T, String>, Route, Option<String>) {
    match primary() {
        Ok(v) => (Ok(v), Route::DevTools, None),
        Err(first) => (fallback(), Route::WinHttp, Some(first)),
    }
}

#[derive(Default)]
struct Wake {
    /// The page said "look".
    requested: bool,
    /// The user allowed one more try from the tray menu (not dropped by a check that was running).
    user: bool,
    busy: bool,
}

/// What the looking thread does next.
#[derive(Debug, PartialEq, Eq)]
enum Next {
    /// The usual schedule.
    Look,
    /// Another installation was running (1618): look again after `rules::busy_retry_ms`.
    Busy,
}

pub struct Updater {
    running: String,
    kind: InstallKind,
    keys: Vec<TrustedKey>,
    trust: PackageTrust,
    store: Box<dyn Store>,
    installer: Box<dyn Installer>,
    folder: PathBuf,
    after_update: bool,
    no_devtools: bool,
    first_look_ms: Option<u64>,
    log: Arc<Log>,
    status: Mutex<Status>,
    wake: (Mutex<Wake>, Condvar),
    gate: Mutex<LookGate>,
    started: Instant,
    /// When (ms since `started`) the installer last answered 1618.
    busy_at: Mutex<Option<u64>>,
    busy_retry_ms: u64,
    /// The tray menu, as last built, offers "try the update again".
    menu_retry: AtomicBool,
    /// This run handed a package to the installer and did not get it back (a refusal or 1618 clear it): the package's
    /// own actions bring the application back, so the run does not register for Restart Manager's restart, and a
    /// start by the installer that reaches it is owed a successor (restart.rs).
    handing_over: AtomicBool,
    /// The restart held by the page's work in hand: how often it looks again, and for how long at most.
    pending_poll_ms: u64,
    pending_bound_ms: u64,
}

/// The manifest keys compiled in: `YANKI_UPDATE_KEYS` at build time, comma-separated SubjectPublicKeyInfo DER in
/// standard base64 (build.rs checks the form). A build without it trusts no key and never looks.
fn built_in_keys() -> Vec<String> {
    split(option_env!("YANKI_UPDATE_KEYS"))
}

/// The package signers compiled in: `YANKI_UPDATE_SIGNERS` at build time, comma-separated SHA-256 (hex) of the signing
/// certificates' SubjectPublicKeyInfo. A build without it never installs.
fn built_in_signers() -> Vec<String> {
    split(option_env!("YANKI_UPDATE_SIGNERS"))
}

fn split(value: Option<&str>) -> Vec<String> {
    value.unwrap_or_default().split(',').map(str::trim).filter(|s| !s.is_empty()).map(String::from).collect()
}

/// Records the hand-over instead of running it: every test run (a test build never starts `msiexec`). Each hand-over
/// ends as `--test-update-installer-exit` says, in order (a code, or `running`); after the list, still running.
struct RecordedInstaller {
    log: Arc<Log>,
    exits: Mutex<VecDeque<Option<i32>>>,
}

/// The recorded installer's run: ended with its code at once, or running for as long as it is watched.
struct RecordedRun(Option<i32>);

impl Started for RecordedRun {
    fn exit_code(&mut self) -> std::io::Result<Option<i32>> {
        Ok(self.0)
    }
}

impl Installer for RecordedInstaller {
    fn start(&self, msi: &std::path::Path) -> Result<Box<dyn Started>, String> {
        let (program, args) = package::command(msi);
        let exit = self.exits.lock().ok().and_then(|mut e| e.pop_front()).flatten();
        self.log.event_with("update.installer-recorded", json!({ "exit": exit }), || {
            json!({ "program": program, "args": args.iter().map(|a| a.to_string_lossy().into_owned()).collect::<Vec<_>>() })
        });
        Ok(Box::new(RecordedRun(exit)))
    }
}

impl Updater {
    pub fn new(shell: &Shell) -> Updater {
        let config = &shell.config;
        let t = &config.test_update;
        let running = t.version.clone().unwrap_or_else(|| env!("CARGO_PKG_VERSION").to_string());
        let mut key_texts = built_in_keys();
        key_texts.extend(t.keys.iter().cloned());
        let keys: Vec<TrustedKey> = key_texts.iter().filter_map(|k| TrustedKey::from_spki_base64(k)).collect();
        if keys.len() != key_texts.len() {
            shell.log.event("update.key-invalid", json!({ "given": key_texts.len(), "usable": keys.len() }));
        }
        let mut signers = built_in_signers();
        signers.extend(t.signers.iter().cloned());
        let signers: Vec<String> = signers.into_iter().map(|s| s.to_ascii_lowercase()).collect();
        #[cfg(feature = "test-run")]
        let trust = if t.trust_package {
            PackageTrust::TestAccept
        } else if signers.is_empty() {
            PackageTrust::Unpinned
        } else {
            PackageTrust::Pinned(signers)
        };
        #[cfg(not(feature = "test-run"))]
        let trust = if signers.is_empty() { PackageTrust::Unpinned } else { PackageTrust::Pinned(signers) };
        let kind = if config.test {
            match t.install_kind.as_deref() {
                Some("user") => InstallKind::User,
                Some("machine") => InstallKind::Machine,
                _ => InstallKind::None,
            }
        } else {
            installed_kind(shell.registry.as_ref(), &shell.exe)
        };
        let installer: Box<dyn Installer> = if config.test {
            Box::new(RecordedInstaller {
                log: shell.log.clone(),
                exits: Mutex::new(t.installer_exits.iter().copied().collect()),
            })
        } else {
            Box::new(package::Msiexec)
        };
        let folder = shell.paths.data.join("updates");
        Updater {
            store: Box::new(FileStore { path: shell.paths.data.join(STATE_FILE) }),
            installer,
            status: Mutex::new(Status { state: "idle", current_version: running.clone(), version: None }),
            running,
            kind,
            keys,
            trust,
            folder,
            after_update: config.after_update,
            no_devtools: t.no_devtools,
            first_look_ms: t.first_look_ms,
            log: shell.log.clone(),
            wake: (Mutex::new(Wake::default()), Condvar::new()),
            gate: Mutex::new(LookGate::default()),
            started: Instant::now(),
            busy_at: Mutex::new(None),
            busy_retry_ms: t.busy_retry_ms.unwrap_or(rules::BUSY_RETRY_MS),
            menu_retry: AtomicBool::new(false),
            handing_over: AtomicBool::new(false),
            pending_poll_ms: t.pending_poll_ms.unwrap_or(rules::PENDING_POLL_MS).max(1),
            pending_bound_ms: t.pending_bound_ms.unwrap_or(rules::PENDING_BOUND_MS),
        }
    }

    /// The tray menu's "try the update again" is offered now (`rules::retry_offered`).
    fn retry_offered(&self) -> bool {
        self.active()
            && rules::retry_offered(self.status().state, self.kind, self.store.load().attempt.as_ref(), now_ms())
    }

    /// Builds the tray menu again when the offer came or went.
    fn sync_menu(&self, app: &AppHandle) {
        let offered = self.retry_offered();
        if self.menu_retry.swap(offered, Ordering::SeqCst) != offered {
            crate::ui::refresh_tray_menu(app);
        }
    }

    pub fn status(&self) -> Status {
        self.status.lock().map(|s| s.clone()).unwrap_or_else(|e| e.into_inner().clone())
    }

    fn active(&self) -> bool {
        self.kind != InstallKind::None && !self.keys.is_empty()
    }

    /// Sets the state, logs it, and tells the page on the pinned origin.
    fn set(&self, app: &AppHandle, state: &'static str, version: Option<String>) {
        let status = {
            let Ok(mut s) = self.status.lock() else { return };
            if s.state == state && s.version == version {
                return;
            }
            s.state = state;
            s.version = version;
            s.clone()
        };
        self.log.event("update.state", json!({ "state": state, "version": status.version }));
        let shell = app.state::<Shell>();
        if shell.on_pinned_origin() {
            let _ = app.emit_to(WINDOW, EVENT, status);
        }
        self.sync_menu(app);
    }

    /// Waits for the schedule, the page or the user; says which.
    fn wait(&self, ms: u64) -> &'static str {
        let (lock, cv) = &self.wake;
        let deadline = Instant::now() + Duration::from_millis(ms);
        let mut w = lock.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            if w.user || w.requested {
                let trigger = if w.user { "user" } else { "page" };
                w.user = false;
                w.requested = false;
                w.busy = true;
                return trigger;
            }
            let now = Instant::now();
            if now >= deadline {
                w.busy = true;
                return "schedule";
            }
            w = cv.wait_timeout(w, deadline - now).map(|(g, _)| g).unwrap_or_else(|e| e.into_inner().0);
        }
    }

    fn done(&self) {
        let mut w = self.wake.0.lock().unwrap_or_else(|e| e.into_inner());
        w.busy = false;
        w.requested = false;
    }
}

/// Started by the installer (`--after-update`) after a hand-over made while the window was hidden in the tray: this
/// run starts in the tray too, as `--background` does, whether the installation succeeded (the new version) or failed
/// (the old one, started by the package's fatal-error action). Restart Manager's restart (`--restarted`) never reads the
/// record: it follows an installation the shell did not start. Read before the window is built.
pub fn starts_in_tray(config: &crate::config::Config, data: &std::path::Path) -> bool {
    if !config.after_update {
        return false;
    }
    let running = config.test_update.version.clone().unwrap_or_else(|| env!("CARGO_PKG_VERSION").to_string());
    let saved = FileStore { path: data.join(STATE_FILE) }.load();
    rules::tray_after_installer(config.restarted, saved.attempt.as_ref(), &running)
}

/// This run handed a package over and the installation is under way or its result is not known yet.
pub fn handed_over(app: &AppHandle) -> bool {
    app.state::<Updater>().handing_over.load(Ordering::SeqCst)
}

/// The installation kind of a real run, from the installer's `InstallDir` values.
fn installed_kind(registry: &dyn Registry, exe: &std::path::Path) -> InstallKind {
    let Some(dir) = exe.parent() else { return InstallKind::None };
    let machine = registry.read_string(Hive::LocalMachine, crate::address::INSTALL_KEY, INSTALL_DIR_VALUE);
    let user = registry.read_string(Hive::CurrentUser, crate::address::INSTALL_KEY, INSTALL_DIR_VALUE);
    rules::install_kind(dir, machine.as_deref(), user.as_deref())
}

pub fn status(app: &AppHandle) -> Status {
    app.state::<Updater>().status()
}

/// The tray menu offers "try the update again" (read when the menu is built).
pub fn retry_offered(app: &AppHandle) -> bool {
    app.state::<Updater>().retry_offered()
}

/// The user chose "try the update again" in the tray menu: one more hand-over of the failed package is allowed
/// (`rules::may_grant`: not twice before it is used, at most once a day), and a look starts at once. The page has no
/// way to this: the bridge stays as it is.
pub fn user_retry(app: &AppHandle) {
    let up = app.state::<Updater>();
    let mut version = None;
    let accepted = up.retry_offered() && {
        let mut saved = up.store.load();
        match saved.attempt.as_mut() {
            Some(a) => {
                a.granted = true;
                a.granted_at = Some(now_ms());
                version = Some(a.version.clone());
                match up.store.save(&saved) {
                    Ok(()) => true,
                    Err(e) => {
                        up.log.event("update.store-failed", json!({ "error": e }));
                        false
                    }
                }
            }
            None => false,
        }
    };
    up.log.event("update.user-retry", json!({ "accepted": accepted, "version": version }));
    if accepted {
        let (lock, cv) = &up.wake;
        lock.lock().unwrap_or_else(|e| e.into_inner()).user = true;
        cv.notify_all();
    }
    up.sync_menu(app);
}

/// The page said "look now". Honoured at most once in ten minutes and never while a check runs; the answer is the
/// state as it is.
pub fn look(app: &AppHandle) -> Status {
    let up = app.state::<Updater>();
    let accepted = up.active() && {
        let now = up.started.elapsed().as_millis() as u64;
        let (lock, cv) = &up.wake;
        let mut w = lock.lock().unwrap_or_else(|e| e.into_inner());
        let ok = !w.busy && !w.requested && up.gate.lock().map(|mut g| g.accept(now)).unwrap_or(false);
        if ok {
            w.requested = true;
            cv.notify_all();
        }
        ok
    };
    up.log.event("update.look", json!({ "accepted": accepted }));
    up.status()
}

/// At start: what the last hand-over became, then the looking thread (only on an installed copy with a trusted key).
pub fn start(app: &AppHandle) {
    let up = app.state::<Updater>();
    let _ = std::fs::remove_file(up.folder.join(PARTIAL_FILE));
    let mut saved = up.store.load();
    let last = rules::last_attempt(saved.attempt.as_ref(), &up.running);
    up.log.event(
        "update.start",
        start_fields(
            up.kind,
            up.keys.len(),
            signer_count(&up.trust),
            up.after_update,
            app.state::<Shell>().config.background,
            &format!("{last:?}"),
        ),
    );
    match last {
        LastAttempt::Applied => {
            saved.attempt = None;
            if let Err(e) = up.store.save(&saved) {
                up.log.event("update.store-failed", json!({ "error": e }));
            }
            let _ = std::fs::remove_dir_all(&up.folder);
            up.log.event("update.applied", json!({ "version": up.running }));
            if up.after_update {
                up.set(app, "updated", Some(up.running.clone()));
            }
        }
        LastAttempt::Failed => {
            let a = saved.attempt.as_ref();
            up.log.event(
                "update.install-failed",
                json!({ "version": a.map(|a| a.version.clone()), "count": a.map(|a| a.count),
                        "code": a.and_then(|a| a.code), "granted": a.map(|a| a.granted) }),
            );
            // Told at once (the look confirms it): the new version could not be installed, this one runs.
            if up.kind == InstallKind::User {
                up.set(app, "failed", a.map(|a| a.version.clone()));
            }
        }
        LastAttempt::None => {}
    }
    if !up.active() {
        up.log.event(
            "update.off",
            json!({ "reason": if up.kind == InstallKind::None { "not installed" } else { "no trusted key" } }),
        );
        return;
    }
    let a = app.clone();
    std::thread::spawn(move || {
        let up = a.state::<Updater>();
        let mut wait = up.first_look_ms.unwrap_or_else(|| rules::first_look_ms(rules::random()));
        loop {
            let trigger = up.wait(wait);
            let next = check(&a, &up, trigger);
            up.done();
            // A day may have passed since the user's last try: the menu follows.
            up.sync_menu(&a);
            wait = match next {
                Next::Busy => rules::busy_retry_ms(up.busy_retry_ms, rules::random()),
                Next::Look => rules::next_look_ms(rules::random()),
            };
        }
    });
}

/// The `update.start` entry. The installation kind is `installKind`: `kind` is the log's own key, the event's name.
fn start_fields(
    kind: InstallKind,
    keys: usize,
    signers: i64,
    after_update: bool,
    background: bool,
    last: &str,
) -> serde_json::Value {
    json!({ "installKind": kind.name(), "keys": keys, "signers": signers, "afterUpdate": after_update,
            "background": background, "last": last })
}

fn signer_count(trust: &PackageTrust) -> i64 {
    match trust {
        PackageTrust::Pinned(p) => p.len() as i64,
        PackageTrust::Unpinned => 0,
        #[cfg(feature = "test-run")]
        PackageTrust::TestAccept => -1,
    }
}

/// The origin the updater asks: the pinned one; before the pin, the one this run's configured address was pinned to
/// in an earlier run; else the configured address's own. Signatures decide what is installed, whichever it is.
fn base_origin(shell: &Shell) -> Option<String> {
    if let Some(pinned) = shell.pinned() {
        return Some(pinned);
    }
    let (address, _) = shell.configured()?;
    let remembered: ShellState = read_json(&shell.paths.state);
    match remembered.pin {
        Some(pin) if pin.address == address.as_str() => Some(pin.origin),
        _ => crate::origin::origin_of(&address),
    }
}

/// One look.
fn check(app: &AppHandle, up: &Updater, trigger: &str) -> Next {
    let shell = app.state::<Shell>();
    let Some(origin) = base_origin(&shell) else {
        up.log.event("update.check", json!({ "trigger": trigger, "skipped": "no address" }));
        return Next::Look;
    };
    let before = up.status();
    if !matches!(before.state, "updated" | "failed" | "available") {
        up.set(app, "checking", None);
    }
    let url = format!("{origin}{}", verify::MANIFEST_PATH);
    let (result, route, first) = with_fallback(|| devtools_small(app, up, &url), || winhttp_small(&url));
    up.log.event(
        "update.manifest",
        json!({ "trigger": trigger, "origin": origin, "route": route.name(), "firstPathError": first,
                "status": result.as_ref().ok().map(|r| r.0), "error": result.as_ref().err() }),
    );
    let back = |state: &'static str, version: Option<String>| {
        up.set(app, state, version);
        Next::Look
    };
    let bytes = match result {
        Ok((200, bytes)) => bytes,
        // 404: nothing published. Anything else: try at the next look.
        _ => return back(idle_or_kept(&before), before.version.clone()),
    };
    let (checked, saved) = match remember(up.store.as_ref(), &bytes, &up.keys, &up.running) {
        Ok(done) => done,
        Err(e) => {
            // Not remembered, so not acted on: the next look tries again.
            up.log.event("update.store-failed", json!({ "error": e }));
            return back("idle", None);
        }
    };
    if let Verdict::Refused(reason) = &checked.verdict {
        up.log.event("update.refused", json!({ "step": "manifest", "reason": reason }));
        return back(idle_or_kept(&before), before.version.clone());
    }
    if let Some(accepted) = &checked.remember {
        up.log.event("update.sequence", json!({ "sequence": accepted.sequence.to_string() }));
    }
    // Remembered like any accepted manifest (a replay of an earlier envelope stays refused), but not "up to date":
    // the one offer that would take this desktop back.
    if let Some(offered) = older_offer(&checked, &up.running) {
        up.log.event("update.refused", older_fields(offered, &up.running));
        return back("idle", None);
    }
    let offer = match checked.verdict {
        Verdict::Install(offer) => offer,
        _ => {
            up.log.event("update.current", json!({ "offered": checked.offered }));
            return back("idle", None);
        }
    };
    let version = Some(offer.version.clone());
    up.log.event("update.offer", json!({ "version": offer.version, "size": offer.size }));
    let pins = match decide(up.kind, &up.trust, &saved, &offer, now_ms()) {
        Action::Announce(reason) => {
            up.log.event("update.not-installing", json!({ "reason": reason }));
            return back("available", version);
        }
        Action::Failed => {
            up.log.event("update.not-installing", json!({ "reason": "earlier attempts failed" }));
            return back("failed", version);
        }
        Action::Refuse(reason) => {
            up.log.event("update.refused", json!({ "step": "package", "reason": reason }));
            return back("idle", None);
        }
        Action::Download(pins) => pins,
    };
    // Another installation answered 1618 not long ago: the package waits (rules::may_hand_over).
    let since_start = up.started.elapsed().as_millis() as u64;
    let busy_at = up.busy_at.lock().map(|b| *b).unwrap_or(None);
    if !rules::may_hand_over(busy_at, since_start, up.busy_retry_ms) {
        up.log.event("update.not-installing", json!({ "reason": "another installation was running" }));
        up.set(app, "ready", version);
        return Next::Busy;
    }

    up.set(app, "downloading", version.clone());
    if let Err(reason) = fetch_package(app, up, &origin, &offer) {
        if other_bytes(&reason) {
            note_refused(up, &offer, false);
        }
        up.log.event("update.refused", json!({ "step": "package", "reason": reason }));
        return back("idle", None);
    }
    let path = up.folder.join(PACKAGE_FILE);
    match checked_package(up, &path, &offer, pins.as_deref()) {
        Ok(file) => drop(file),
        Err(reason) => {
            let _ = std::fs::remove_file(&path);
            if other_bytes(&reason) || signer_refused(&reason) {
                note_refused(up, &offer, signer_refused(&reason));
            }
            up.log.event("update.refused", json!({ "step": "package", "reason": reason }));
            return back("idle", None);
        }
    }
    up.set(app, "ready", version.clone());

    // The restart waits for a quiet moment; the user typing is never interrupted. It also waits while the page has work
    // in hand (an upload, a set of files waiting, an unsent message), looking again each minute, for four hours at
    // most: a page that never says its work ended does not hold updates for ever.
    let mut held_since: Option<Instant> = None;
    let (hidden, file) = 'hand_over: loop {
        let hidden = loop {
            let visible = app.get_webview_window(WINDOW).map(|w| w.is_visible().unwrap_or(true)).unwrap_or(false);
            let quiet = rules::quiet(visible, idle_ms());
            let pending = shell.page_pending();
            let held_ms = held_since.map(|t| t.elapsed().as_millis() as u64);
            let held = rules::held_by_work(pending, held_ms, up.pending_bound_ms);
            if held && held_since.is_none() {
                held_since = Some(Instant::now());
                up.log.event("update.postponed", json!({ "reason": "work in hand", "boundMs": up.pending_bound_ms }));
            }
            if quiet && !held {
                if let Some(ms) = held_ms {
                    let reason = if pending { "bound" } else { "work done" };
                    up.log.event("update.postpone-ended", json!({ "reason": reason, "heldMs": ms }));
                }
                break !visible;
            }
            let wait = if held { up.pending_poll_ms } else { 30_000 };
            std::thread::sleep(Duration::from_millis(wait));
        };
        // The wait can be long: what the server offers now decides, not what it offered then. A withdrawal (a new
        // signed envelope) or a newer release published in the meantime stops this hand-over.
        match still_offered(app, up, &origin, &offer) {
            Ok(true) => {}
            Ok(false) => {
                let _ = std::fs::remove_file(&path);
                up.log.event("update.offer-changed", json!({ "version": offer.version }));
                return back("idle", None);
            }
            Err(e) => {
                // Not confirmed: no hand-over now. The verified file stays; the next look reuses it.
                up.log.event("update.recheck-failed", json!({ "error": e }));
                return back("idle", None);
            }
        }
        up.set(app, "restarting", version.clone());
        // The last check is made on the handle the installer's file is held by, just before the hand-over.
        let file = match checked_package(up, &path, &offer, pins.as_deref()) {
            Ok(f) => f,
            Err(reason) => {
                let _ = std::fs::remove_file(&path);
                up.log.event("update.refused", json!({ "step": "hand-over", "reason": reason }));
                return back("idle", None);
            }
        };
        // Work the page took up while the offer was confirmed and the package checked (seconds) holds the hand-over
        // too: back to the wait, within the same bound.
        let held_ms = held_since.map(|t| t.elapsed().as_millis() as u64);
        if rules::held_by_work(shell.page_pending(), held_ms, up.pending_bound_ms) {
            drop(file);
            if held_since.is_none() {
                held_since = Some(Instant::now());
            }
            up.log.event(
                "update.postponed",
                json!({ "reason": "work in hand", "at": "hand-over", "boundMs": up.pending_bound_ms }),
            );
            up.set(app, "ready", version.clone());
            continue 'hand_over;
        }
        break (hidden, file);
    };
    let mut saved = up.store.load();
    let previous = saved.attempt.clone();
    let same = previous.as_ref().filter(|a| a.sha256 == offer.sha256);
    let count = same.map(|a| a.count).unwrap_or(0) + 1;
    // Recorded before the hand-over (the shell may be gone before the installer ends): a user's permission is used
    // up by it, the day it was given is kept.
    saved.attempt = Some(Attempt {
        count,
        hidden,
        granted_at: same.and_then(|a| a.granted_at),
        ..Attempt::new(&offer.version, &offer.sha256, now_ms())
    });
    if let Err(e) = up.store.save(&saved) {
        // Without the record a failing installation could loop: no hand-over.
        up.log.event("update.store-failed", json!({ "error": e }));
        return back("failed", version);
    }
    // Set before the installer runs: its close request can come within a few hundred milliseconds.
    up.handing_over.store(true, Ordering::SeqCst);
    let mut started = match up.installer.start(&path) {
        Ok(s) => s,
        Err(e) => {
            up.handing_over.store(false, Ordering::SeqCst);
            up.log.event("update.hand-over-failed", json!({ "error": e }));
            return back("failed", version);
        }
    };
    up.log.event("update.handed-over", json!({ "version": offer.version, "attempt": count }));
    // Watched with the package still held: the refusals before anything is installed come back within this wait.
    let watched = Instant::now();
    let exit = package::watch(started.as_mut(), Duration::from_millis(rules::WATCH_INSTALLER_MS));
    let ms = watched.elapsed().as_millis() as u64;
    drop(file);
    let ending = rules::ending(exit);
    if ending != Ending::UnderWay {
        // The run stays: nothing is owed to a start the installer may have made meanwhile.
        up.handing_over.store(false, Ordering::SeqCst);
        crate::restart::forget_successor();
    }
    match ending {
        Ending::UnderWay => {
            up.log.event("update.installer-running", json!({ "code": exit, "ms": ms }));
            let a = app.clone();
            let _ = app.run_on_main_thread(move || crate::ui::quit_app(&a));
            Next::Look
        }
        Ending::Busy => {
            // Nothing was installed and nothing is wrong with the package: not counted, the package is kept.
            saved.attempt = previous;
            if let Err(e) = up.store.save(&saved) {
                up.log.event("update.store-failed", json!({ "error": e }));
            }
            if let Ok(mut b) = up.busy_at.lock() {
                *b = Some(up.started.elapsed().as_millis() as u64);
            }
            up.log.event("update.install-busy", json!({ "code": 1618, "ms": ms, "retryMs": up.busy_retry_ms }));
            up.set(app, "ready", version);
            Next::Busy
        }
        Ending::Refused(code) => {
            // Refused before anything was installed: the application stays, the package is kept for the user's
            // try from the tray menu, and the attempt counts (rule 2).
            if let Some(a) = saved.attempt.as_mut() {
                a.code = Some(code);
            }
            if let Err(e) = up.store.save(&saved) {
                up.log.event("update.store-failed", json!({ "error": e }));
            }
            up.log.event("update.install-refused", json!({ "version": offer.version, "code": code, "ms": ms }));
            back("failed", version)
        }
    }
}

/// Fetches the manifest again just before the hand-over: `Ok(true)` only when it is accepted and still offers exactly
/// this package.
fn still_offered(app: &AppHandle, up: &Updater, origin: &str, offer: &Offer) -> Result<bool, String> {
    let url = format!("{origin}{}", verify::MANIFEST_PATH);
    let (result, route, first) = with_fallback(|| devtools_small(app, up, &url), || winhttp_small(&url));
    up.log.event(
        "update.manifest",
        json!({ "trigger": "hand-over", "origin": origin, "route": route.name(), "firstPathError": first,
                "status": result.as_ref().ok().map(|r| r.0), "error": result.as_ref().err() }),
    );
    let bytes = match result? {
        (200, bytes) => bytes,
        // 404: nothing is published any more.
        (404, _) => return Ok(false),
        (status, _) => return Err(format!("http {status}")),
    };
    let (checked, _) = remember(up.store.as_ref(), &bytes, &up.keys, &up.running)?;
    // Not this package any more (the caller says so); an older version offered meanwhile is also said as what it is.
    if let Some(offered) = older_offer(&checked, &up.running) {
        up.log.event("update.refused", older_fields(offered, &up.running));
    }
    Ok(same_offer(&checked.verdict, offer))
}

/// The reason of a validly signed manifest, with an accepted sequence, that offers a version older than the running
/// one (docs/operations.md 15.7).
const OLDER_REASON: &str = "older than the running version";

/// The offered version when an accepted manifest offers a version lower than the running one: an attempt to take this
/// desktop back, or IT publishing an earlier release again. Neither installed nor "up to date". The order is the
/// verifier's own (`verify::parse_version`, compared as `verify::check` compares "newer"): the running version offered
/// again, a withdrawal (no offer) and a running version that does not parse are not this.
fn older_offer<'a>(checked: &'a verify::Checked, running: &str) -> Option<&'a str> {
    if checked.verdict != Verdict::Nothing {
        return None;
    }
    let offered = checked.offered.as_deref()?;
    match (verify::parse_version(offered), verify::parse_version(running)) {
        (Some(offered_version), Some(running_version)) if offered_version < running_version => Some(offered),
        _ => None,
    }
}

/// The `update.refused` entry of an older version offered: the step, the fixed reason and the two versions.
fn older_fields(offered: &str, running: &str) -> serde_json::Value {
    json!({ "step": "manifest", "reason": OLDER_REASON, "offered": offered, "running": running })
}

/// The verdict still offers exactly this package (version, address, size and hash).
fn same_offer(verdict: &Verdict, offer: &Offer) -> bool {
    matches!(verdict, Verdict::Install(now) if now == offer)
}

/// The reason says the bytes that came were not the signed ones (`Writer`, `checked_package`).
fn other_bytes(reason: &str) -> bool {
    reason == "size" || reason == "sha256"
}

/// The reason says the signed bytes' Authenticode signature or signer was refused (`checked_package`).
fn signer_refused(reason: &str) -> bool {
    reason == "signer" || reason.starts_with("authenticode")
}

/// Remembers a package refused after its download (`rules::may_download`).
fn note_refused(up: &Updater, offer: &Offer, conclusive: bool) {
    let mut saved = up.store.load();
    saved.refused = Some(Refused { sha256: offer.sha256.clone(), conclusive, at: now_ms() });
    if let Err(e) = up.store.save(&saved) {
        up.log.event("update.store-failed", json!({ "error": e }));
    }
}

/// Checks the manifest and, unless it is refused, stores what was accepted before anything acts on it. A store that
/// fails (a full disk) is an error: the verdict is then not acted on.
fn remember(
    store: &dyn Store,
    bytes: &[u8],
    keys: &[TrustedKey],
    running: &str,
) -> Result<(verify::Checked, store::Saved), String> {
    let mut saved = store.load();
    let checked = verify::check(bytes, keys, saved.accepted().as_ref(), running);
    if let Some(accepted) = &checked.remember {
        if saved.accepted().as_ref() != Some(accepted) {
            saved.set_accepted(accepted);
            store.save(&saved)?;
        }
    }
    Ok((checked, saved))
}

/// What the shell does with an offer of a newer version, before anything is downloaded.
#[derive(Debug, PartialEq, Eq)]
enum Action {
    /// Say that a new version exists, download nothing (K4: IT's copy; a build without pinned signers).
    Announce(&'static str),
    /// This package's installation failed and may not be tried again yet.
    Failed,
    Refuse(&'static str),
    /// Download it; the pinned signers (`None`: a test run that trusts the package).
    Download(Option<Vec<String>>),
}

fn decide(kind: InstallKind, trust: &PackageTrust, saved: &store::Saved, offer: &Offer, now: f64) -> Action {
    if kind != InstallKind::User {
        return Action::Announce("installed for the machine");
    }
    let pins = match trust {
        PackageTrust::Unpinned => return Action::Announce("no pinned signer in this build"),
        PackageTrust::Pinned(p) => Some(p.clone()),
        #[cfg(feature = "test-run")]
        PackageTrust::TestAccept => None,
    };
    if !rules::may_attempt(saved.attempt.as_ref(), &offer.sha256) {
        return Action::Failed;
    }
    if !rules::may_download(saved.refused.as_ref(), &offer.sha256, now) {
        return Action::Refuse("refused before");
    }
    if offer.size > MAX_PACKAGE {
        return Action::Refuse("too large");
    }
    Action::Download(pins)
}

/// After a failed look the page keeps what it was told (a version IT must distribute, a failed installation).
fn idle_or_kept(before: &Status) -> &'static str {
    match before.state {
        "available" | "failed" | "updated" => before.state,
        _ => "idle",
    }
}

/// Size, SHA-256 and (unless a test run trusts the package) the Authenticode signer of the shell's package file, on
/// a handle that keeps it from being changed. The handle is returned open.
fn checked_package(
    up: &Updater,
    path: &std::path::Path,
    offer: &Offer,
    pins: Option<&[String]>,
) -> Result<File, String> {
    let mut file = package::open_locked(path).map_err(|e| format!("open {}", e.kind()))?;
    let (size, sha) = package::digest(&mut file).map_err(|e| format!("read {}", e.kind()))?;
    if size != offer.size {
        return Err("size".into());
    }
    if sha != offer.sha256 {
        return Err("sha256".into());
    }
    match pins {
        Some(pins) => match package::authenticode(&file, path, pins) {
            Ok(_) => {}
            Err(Refusal::Signer) => return Err("signer".into()),
            Err(Refusal::Signature(code)) => return Err(format!("authenticode {code:#x}")),
        },
        None => up.log.event("update.authenticode-skipped", json!({ "test": true })),
    }
    Ok(file)
}

/// Milliseconds since the last keyboard or mouse input of this session.
fn idle_ms() -> u64 {
    use windows::Win32::UI::Input::KeyboardAndMouse::{GetLastInputInfo, LASTINPUTINFO};
    let mut info = LASTINPUTINFO { cbSize: std::mem::size_of::<LASTINPUTINFO>() as u32, dwTime: 0 };
    if !unsafe { GetLastInputInfo(&mut info) }.as_bool() {
        return 0;
    }
    let now = unsafe { windows::Win32::System::SystemInformation::GetTickCount64() } as u32;
    now.wrapping_sub(info.dwTime) as u64
}

// ---- the two paths -------------------------------------------------------------------------------------------------

fn devtools_small(app: &AppHandle, up: &Updater, url: &str) -> Result<(u16, Vec<u8>), String> {
    if up.no_devtools {
        return Err("devtools off (test)".into());
    }
    let (tx, rx) = mpsc::channel();
    let url = url.to_string();
    app.run_on_main_thread(move || match crate::webview::core() {
        Some(core) => cdp::fetch(
            core,
            url,
            Box::new(move |r| {
                let _ = tx.send(r);
            }),
        ),
        None => {
            let _ = tx.send(Err(FetchError::Protocol("no webview".into())));
        }
    })
    .map_err(|e| e.to_string())?;
    match rx.recv_timeout(Duration::from_secs(60)) {
        Ok(Ok(answer)) => Ok(answer),
        Ok(Err(FetchError::Network(e) | FetchError::Protocol(e))) => Err(e),
        Err(_) => Err("timeout".into()),
    }
}

fn winhttp_small(url: &str) -> Result<(u16, Vec<u8>), String> {
    let url = Url::parse(url).map_err(|e| e.to_string())?;
    let mut body = Vec::new();
    let outcome = winhttp::get(&url, 60_000, &mut |chunk| {
        body.extend_from_slice(chunk);
        if body.len() > MAX_MANIFEST {
            winhttp::Sink::TooLong
        } else {
            winhttp::Sink::More
        }
    })?;
    match outcome {
        winhttp::Outcome::Status(s) => Ok((s, body)),
        winhttp::Outcome::TooLong => Ok((200, Vec::new())),
    }
}

/// The package file being written: its size and SHA-256 as it grows, refused beyond the signed size.
struct Writer {
    file: File,
    hasher: Sha256,
    written: u64,
    limit: u64,
    error: Option<String>,
}

impl Writer {
    fn create(path: &std::path::Path, limit: u64) -> Result<Writer, String> {
        let file = File::create(path).map_err(|e| format!("create {}", e.kind()))?;
        Ok(Writer { file, hasher: Sha256::new(), written: 0, limit, error: None })
    }

    /// `false` stops the download (too long, or the disk refused).
    fn put(&mut self, bytes: &[u8]) -> bool {
        self.written += bytes.len() as u64;
        if self.written > self.limit {
            self.error = Some("size".into());
            return false;
        }
        if let Err(e) = self.file.write_all(bytes) {
            self.error = Some(format!("write {}", e.kind()));
            return false;
        }
        self.hasher.update(bytes);
        true
    }

    /// Flushes and checks size and hash against the signed manifest.
    fn finish(mut self, offer: &Offer) -> Result<(), String> {
        if let Some(e) = self.error.take() {
            return Err(e);
        }
        self.file.sync_all().map_err(|e| format!("write {}", e.kind()))?;
        if self.written != offer.size {
            return Err("size".into());
        }
        if verify::hex(&self.hasher.finalize()) != offer.sha256 {
            return Err("sha256".into());
        }
        Ok(())
    }
}

enum Piece {
    Data(Vec<u8>),
    Done(Result<u16, FetchError>),
}

/// Downloads `origin + package.path` into the shell's folder, checking size and SHA-256 as it arrives; the verified
/// file is renamed to its fixed name. The address is the origin the shell chose and the signed, verified path.
fn fetch_package(app: &AppHandle, up: &Updater, origin: &str, offer: &Offer) -> Result<(), String> {
    std::fs::create_dir_all(&up.folder).map_err(|e| format!("folder {}", e.kind()))?;
    let final_path = up.folder.join(PACKAGE_FILE);
    // Downloaded by an earlier look and still whole: not again.
    if let Ok(mut f) = package::open_locked(&final_path) {
        if package::digest(&mut f).is_ok_and(|(size, sha)| size == offer.size && sha == offer.sha256) {
            up.log.event("update.package", json!({ "cached": true }));
            return Ok(());
        }
    }
    let _ = std::fs::remove_file(&final_path);
    let partial = up.folder.join(PARTIAL_FILE);
    let url = format!("{origin}{}", offer.path);
    let started = Instant::now();
    let (result, route, first) = with_fallback(
        || {
            let w = Writer::create(&partial, offer.size)?;
            devtools_package(app, up, &url, w)
        },
        || {
            let w = Writer::create(&partial, offer.size)?;
            winhttp_package(&url, w)
        },
    );
    up.log.event(
        "update.package",
        json!({ "route": route.name(), "firstPathError": first, "ms": started.elapsed().as_millis() as u64,
                "error": result.as_ref().err().map(|e| e.to_string()) }),
    );
    let outcome =
        result.and_then(|(status, w)| if status == 200 { w.finish(offer) } else { Err(format!("http {status}")) });
    match outcome {
        Ok(()) => std::fs::rename(&partial, &final_path).map_err(|e| format!("rename {}", e.kind())),
        Err(e) => {
            let _ = std::fs::remove_file(&partial);
            Err(e)
        }
    }
}

/// The first path: WebView2's stack; the pieces come on the UI thread and are written here, on the worker. A refusal
/// of the bytes (too long, the disk) is an answer, not a failure of the path: it is returned as `Ok` and judged by
/// `Writer::finish`.
fn devtools_package(app: &AppHandle, up: &Updater, url: &str, mut w: Writer) -> Result<(u16, Writer), String> {
    if up.no_devtools {
        return Err("devtools off (test)".into());
    }
    let (tx, rx) = mpsc::channel::<Piece>();
    let stop = Arc::new(AtomicBool::new(false));
    let stop_reader = stop.clone();
    let url = url.to_string();
    app.run_on_main_thread(move || {
        let Some(core) = crate::webview::core() else {
            let _ = tx.send(Piece::Done(Err(FetchError::Protocol("no webview".into()))));
            return;
        };
        let data = tx.clone();
        cdp::fetch_stream(
            core,
            url,
            Box::new(move |bytes| {
                !stop_reader.load(Ordering::Relaxed) && data.send(Piece::Data(bytes.to_vec())).is_ok()
            }),
            Box::new(move |r| {
                let _ = tx.send(Piece::Done(r));
            }),
        );
    })
    .map_err(|e| e.to_string())?;
    loop {
        match rx.recv_timeout(Duration::from_secs(120)) {
            Ok(Piece::Data(bytes)) => {
                if !w.put(&bytes) {
                    stop.store(true, Ordering::Relaxed);
                }
            }
            Ok(Piece::Done(Ok(status))) => return Ok((status, w)),
            Ok(Piece::Done(Err(FetchError::Network(e) | FetchError::Protocol(e)))) => return Err(e),
            Err(_) => {
                stop.store(true, Ordering::Relaxed);
                return Err("timeout".into());
            }
        }
    }
}

fn winhttp_package(url: &str, mut w: Writer) -> Result<(u16, Writer), String> {
    let url = Url::parse(url).map_err(|e| e.to_string())?;
    let outcome = winhttp::get(&url, 120_000, &mut |chunk| {
        if w.put(chunk) {
            winhttp::Sink::More
        } else {
            winhttp::Sink::TooLong
        }
    })?;
    match outcome {
        winhttp::Outcome::Status(s) => Ok((s, w)),
        // `put` said no: the writer holds the reason.
        winhttp::Outcome::TooLong => Ok((200, w)),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_start_entry_keeps_the_installation_kind_beside_the_event_name() {
        let line = crate::log::line("update.start", start_fields(InstallKind::User, 1, 1, false, true, "None"));
        let entry: serde_json::Value = serde_json::from_str(&line).unwrap();
        assert_eq!(entry["kind"], "update.start");
        assert_eq!(entry["installKind"], "user");
        assert_eq!((entry["keys"].as_u64(), entry["signers"].as_i64()), (Some(1), Some(1)));
    }

    #[test]
    fn the_second_path_takes_over_only_when_the_first_fails() {
        let mut second_used = false;
        let (r, route, first) = with_fallback(
            || Err::<u16, _>("method not found".into()),
            || {
                second_used = true;
                Ok(200)
            },
        );
        assert_eq!((r, route, first.as_deref()), (Ok(200), Route::WinHttp, Some("method not found")));
        assert!(second_used);
        // An HTTP answer of the first path (a 404 too) is an answer: the second path is not asked.
        let (r, route, _) = with_fallback(|| Ok(404), || -> Result<u16, String> { panic!("second path used") });
        assert_eq!((r, route), (Ok(404), Route::DevTools));
    }

    #[test]
    fn only_a_per_user_installation_with_pinned_signers_downloads() {
        let offer = Offer { version: "1.2.0".into(), path: String::new(), size: 10, sha256: "aa".into() };
        let pinned = PackageTrust::Pinned(vec!["ab".repeat(32)]);
        // IT's copy never downloads, whatever else holds.
        let none = store::Saved::default();
        assert_eq!(
            decide(InstallKind::Machine, &pinned, &none, &offer, 0.0),
            Action::Announce("installed for the machine")
        );
        assert!(matches!(decide(InstallKind::None, &pinned, &none, &offer, 0.0), Action::Announce(_)));
        assert_eq!(
            decide(InstallKind::User, &PackageTrust::Unpinned, &none, &offer, 0.0),
            Action::Announce("no pinned signer in this build")
        );
        assert_eq!(
            decide(InstallKind::User, &pinned, &none, &offer, 0.0),
            Action::Download(Some(vec!["ab".repeat(32)]))
        );
        let failed = store::Saved { attempt: Some(Attempt::new("1.2.0", "aa", 0.0)), ..Default::default() };
        assert_eq!(decide(InstallKind::User, &pinned, &failed, &offer, 1e12), Action::Failed);
        let refused = store::Saved {
            refused: Some(Refused { sha256: "aa".into(), conclusive: true, at: 0.0 }),
            ..Default::default()
        };
        assert_eq!(decide(InstallKind::User, &pinned, &refused, &offer, 1e12), Action::Refuse("refused before"));
        let big = Offer { size: MAX_PACKAGE + 1, ..offer };
        assert_eq!(decide(InstallKind::User, &pinned, &none, &big, 0.0), Action::Refuse("too large"));
    }

    #[test]
    fn the_hand_over_needs_the_same_offer_after_the_wait() {
        let offer = Offer { version: "1.2.0".into(), path: "/p".into(), size: 10, sha256: "aa".into() };
        assert!(same_offer(&Verdict::Install(offer.clone()), &offer));
        // Withdrawn meanwhile (an accepted envelope without an offer, or nothing newer than the running version).
        assert!(!same_offer(&Verdict::Nothing, &offer));
        // A newer release, or the same version with other bytes.
        assert!(!same_offer(&Verdict::Install(Offer { version: "1.3.0".into(), ..offer.clone() }), &offer));
        assert!(!same_offer(&Verdict::Install(Offer { sha256: "bb".into(), ..offer.clone() }), &offer));
    }

    #[test]
    fn an_older_version_offered_is_refused_and_the_running_one_is_current() {
        let key = verify::tests::TestKey::new(11);
        let keys = [key.trusted.clone()];
        let sha = "ab".repeat(32);
        let offering = |sequence: u64, version: &str| {
            let checked = verify::check(
                &key.envelope(&verify::tests::manifest(sequence, Some((version, 10, &sha)))),
                &keys,
                None,
                "1.2.0",
            );
            (older_offer(&checked, "1.2.0").map(str::to_string), checked)
        };
        // Lower in each part, numerically (1.10.0 is not lower than 1.9.x, as in the verifier).
        for version in ["1.1.65535", "0.255.255", "1.1.0"] {
            let (older, checked) = offering(5, version);
            assert_eq!(older.as_deref(), Some(version), "{version}");
            // Accepted all the same: its sequence is remembered, so a replay of an earlier envelope stays refused.
            assert_eq!(checked.remember.map(|a| a.sequence), Some(5));
        }
        // The running version offered again, and a newer one: not this.
        assert_eq!(offering(5, "1.2.0").0, None);
        assert!(matches!(offering(5, "1.10.0").1.verdict, Verdict::Install(_)));
        assert_eq!(offering(5, "1.10.0").0, None);
        // A withdrawal offers nothing; a refused manifest is refused for its own reason.
        let withdrawal = verify::check(&key.envelope(&verify::tests::manifest(6, None)), &keys, None, "1.2.0");
        assert_eq!(older_offer(&withdrawal, "1.2.0"), None);
        let other = verify::tests::TestKey::new(12);
        let unknown = verify::check(
            &other.envelope(&verify::tests::manifest(7, Some(("1.1.0", 10, &sha)))),
            &keys,
            None,
            "1.2.0",
        );
        assert_eq!(older_offer(&unknown, "1.2.0"), None);
        // A running version that does not parse orders nothing.
        let (_, checked) = offering(5, "1.1.0");
        assert_eq!(older_offer(&checked, "not a version"), None);

        let line = crate::log::line("update.refused", older_fields("1.1.0", "1.2.0"));
        let entry: serde_json::Value = serde_json::from_str(&line).unwrap();
        assert_eq!(
            (&entry["kind"], &entry["step"], &entry["reason"], &entry["offered"], &entry["running"]),
            (
                &json!("update.refused"),
                &json!("manifest"),
                &json!("older than the running version"),
                &json!("1.1.0"),
                &json!("1.2.0")
            )
        );
    }

    #[test]
    fn what_was_accepted_is_stored_before_it_is_acted_on() {
        let key = verify::tests::TestKey::new(9);
        let keys = [key.trusted.clone()];
        let store = store::MemoryStore::default();
        let v2 = key.envelope(&verify::tests::manifest(2, Some(("1.2.0", 10, &"ab".repeat(32)))));
        let (checked, saved) = remember(&store, &v2, &keys, "1.0.0").unwrap();
        assert!(matches!(checked.verdict, Verdict::Install(_)));
        assert_eq!(saved.sequence, Some(2));
        // A full disk: the next manifest cannot be remembered, so its verdict is not returned to act on.
        store.fail_saves.store(true, Ordering::Relaxed);
        let v3 = key.envelope(&verify::tests::manifest(3, None));
        assert!(remember(&store, &v3, &keys, "1.0.0").is_err());
        // The same bytes again need no write.
        assert!(remember(&store, &v2, &keys, "1.0.0").is_ok());
        store.fail_saves.store(false, Ordering::Relaxed);
        // Across a restart (the same store), the replayed older envelope is refused.
        remember(&store, &v3, &keys, "1.0.0").unwrap();
        assert_eq!(remember(&store, &v2, &keys, "1.0.0").unwrap().0.verdict, Verdict::Refused("sequence"));
    }

    #[test]
    fn the_writer_refuses_more_than_the_signed_size_and_other_bytes() {
        let dir = std::env::current_exe().unwrap().with_file_name(format!("yanki-writer-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let offer = |size: u64, bytes: &[u8]| Offer {
            version: "1.0.0".into(),
            path: "/updates/desktop/packages/1.0.0".into(),
            size,
            sha256: verify::hex(&Sha256::digest(bytes)),
        };
        let mut w = Writer::create(&dir.join("a"), 4).unwrap();
        assert!(w.put(b"abcd"));
        assert!(w.finish(&offer(4, b"abcd")).is_ok());
        let mut w = Writer::create(&dir.join("b"), 4).unwrap();
        assert!(!w.put(b"abcde"), "one byte more than signed stops the download");
        assert_eq!(w.finish(&offer(4, b"abcd")), Err("size".into()));
        let mut w = Writer::create(&dir.join("c"), 4).unwrap();
        assert!(w.put(b"abce"));
        assert_eq!(w.finish(&offer(4, b"abcd")), Err("sha256".into()));
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
