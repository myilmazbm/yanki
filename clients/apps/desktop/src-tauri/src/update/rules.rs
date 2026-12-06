//! The updater's decisions that are not signatures, as pure functions: which installation this is, when the shell
//! looks, how often the page may make it look, when a package may be handed to the installer again, and when the
//! user is away enough for the restart.

use std::path::Path;

use super::store::Attempt;

/// Who installed the running shell (K4), from the installer's `InstallDir` values.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstallKind {
    /// In the folder of the per-user installation (HKCU): it updates itself.
    User,
    /// In the folder of the per-machine installation (HKLM): it only says that a new version exists.
    Machine,
    /// Neither (a developer's run, a copied folder): no update action at all.
    None,
}

impl InstallKind {
    pub fn name(self) -> &'static str {
        match self {
            InstallKind::User => "user",
            InstallKind::Machine => "machine",
            InstallKind::None => "none",
        }
    }
}

/// Compares the running executable's folder with the two recorded installation folders. The machine's is looked at
/// first: a copy in IT's folder never installs, whatever HKCU says.
pub fn install_kind(exe_dir: &Path, machine_dir: Option<&str>, user_dir: Option<&str>) -> InstallKind {
    let same = |recorded: Option<&str>| recorded.is_some_and(|d| same_folder(exe_dir, Path::new(d)));
    if same(machine_dir) {
        InstallKind::Machine
    } else if same(user_dir) {
        InstallKind::User
    } else {
        InstallKind::None
    }
}

/// Two folders are the same when their canonical forms are (case-insensitive, as NTFS names are); without a
/// canonical form (a folder that does not exist), their written forms without a trailing separator.
fn same_folder(a: &Path, b: &Path) -> bool {
    let norm = |p: &Path| {
        let p = std::fs::canonicalize(p).unwrap_or_else(|_| p.to_path_buf());
        p.to_string_lossy().trim_end_matches(['\\', '/']).to_lowercase()
    };
    !b.as_os_str().is_empty() && norm(a) == norm(b)
}

pub const HOUR_MS: u64 = 60 * 60 * 1000;
/// Between two looks of the shell's own schedule: six hours, plus up to one hour drawn at random, so that ten thousand
/// desktops started together do not keep asking in the same minute (docs/protocol.md: "6 saatte bir, rastgele
/// sapmayla").
pub fn next_look_ms(random: u64) -> u64 {
    6 * HOUR_MS + random % HOUR_MS
}

/// The first look after start: between 20 s and 3 min, drawn at random (the morning's ten thousand starts are spread,
/// and the page's own first load goes first).
pub fn first_look_ms(random: u64) -> u64 {
    20_000 + random % 160_000
}

/// The page's "look" is honoured at most once in this time (the page is not trusted to be polite).
pub const PAGE_LOOK_INTERVAL_MS: u64 = 10 * 60 * 1000;

/// The rate limit of the page's "look".
#[derive(Debug, Default)]
pub struct LookGate {
    last: Option<u64>,
}

impl LookGate {
    /// Whether a look the page asked for at `now` (ms, monotonic) starts a check.
    pub fn accept(&mut self, now: u64) -> bool {
        match self.last {
            Some(last) if now.saturating_sub(last) < PAGE_LOOK_INTERVAL_MS => false,
            _ => {
                self.last = Some(now);
                true
            }
        }
    }
}

/// A package handed over this many times without the new version starting is not handed over again.
pub const MAX_ATTEMPTS: u32 = 3;
/// After a failed hand-over the same package waits this long.
pub const RETRY_AFTER_MS: f64 = 24.0 * 3_600_000.0;

/// May this package be handed to the installer now? A different package (another hash) always may; the same one
/// at most `MAX_ATTEMPTS` times, a day apart. So a failing installation never loops, and a passing failure (a full
/// disk, a file that was in use) is tried again the next day.
pub fn may_attempt(previous: Option<&Attempt>, sha256: &str, now_ms: f64) -> bool {
    match previous {
        Some(a) if a.sha256 == sha256 => a.count < MAX_ATTEMPTS && now_ms - a.last_at >= RETRY_AFTER_MS,
        _ => true,
    }
}

/// What a start says about the last hand-over.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum LastAttempt {
    /// No hand-over pending.
    None,
    /// The version handed over is running (or a later one): the update happened.
    Applied,
    /// An older version than the one handed over is running: the installation did not happen.
    Failed,
}

pub fn last_attempt(attempt: Option<&Attempt>, running: &str) -> LastAttempt {
    let Some(a) = attempt else { return LastAttempt::None };
    match (super::verify::parse_version(&a.version), super::verify::parse_version(running)) {
        (Some(wanted), Some(now)) if now >= wanted => LastAttempt::Applied,
        _ => LastAttempt::Failed,
    }
}

/// The user is away enough for the restart: the window is not shown (in the tray), or there was no input for ten
/// minutes. A user in the middle of typing is never interrupted.
pub const IDLE_FOR_RESTART_MS: u64 = 10 * 60 * 1000;

pub fn quiet(window_visible: bool, idle_ms: u64) -> bool {
    !window_visible || idle_ms >= IDLE_FOR_RESTART_MS
}

/// A random number for the spread (the process's randomly keyed hasher; nothing here needs more than that).
pub fn random() -> u64 {
    use std::hash::{BuildHasher, Hasher};
    let mut h = std::collections::hash_map::RandomState::new().build_hasher();
    h.write_u128(std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0));
    h.finish()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_installation_kind() {
        // The test executable's own folder (in the build's target folder).
        let dir = std::env::current_exe().unwrap().parent().unwrap().to_path_buf();
        let d = dir.to_string_lossy().to_string();
        let upper = d.to_uppercase();
        assert_eq!(install_kind(&dir, None, Some(&upper)), InstallKind::User);
        assert_eq!(install_kind(&dir, Some(&format!("{d}\\")), Some(&d)), InstallKind::Machine);
        assert_eq!(install_kind(&dir, Some(r"C:\Program Files\Yanki"), None), InstallKind::None);
        assert_eq!(install_kind(&dir, Some(""), Some("")), InstallKind::None);
        assert_eq!(install_kind(&dir.join("sub"), None, Some(&d)), InstallKind::None);
    }

    #[test]
    fn the_page_saying_look_a_thousand_times_starts_one_check() {
        let mut gate = LookGate::default();
        let accepted = (0..1000u64).filter(|i| gate.accept(1_000 + i * 10)).count();
        assert_eq!(accepted, 1);
        assert!(gate.accept(1_000 + PAGE_LOOK_INTERVAL_MS));
    }

    #[test]
    fn looks_are_spread() {
        assert_eq!(next_look_ms(0), 6 * HOUR_MS);
        assert!(next_look_ms(u64::MAX) < 7 * HOUR_MS);
        assert!((20_000..180_000).contains(&first_look_ms(u64::MAX)));
    }

    #[test]
    fn a_failed_installation_does_not_loop() {
        let a = |count, last_at| Attempt { version: "1.2.0".into(), sha256: "aa".into(), count, last_at };
        let now = 10.0 * RETRY_AFTER_MS;
        assert!(may_attempt(None, "aa", now));
        // Failed a moment ago: not again today, whatever the page or the schedule says.
        assert!(!may_attempt(Some(&a(1, now - 60_000.0)), "aa", now));
        // A day later, again; after three hand-overs, never for this package.
        assert!(may_attempt(Some(&a(1, now - RETRY_AFTER_MS)), "aa", now));
        assert!(!may_attempt(Some(&a(MAX_ATTEMPTS, 0.0)), "aa", now));
        // A new package (a fixed release) is tried at once.
        assert!(may_attempt(Some(&a(MAX_ATTEMPTS, now)), "bb", now));
    }

    #[test]
    fn a_start_tells_how_the_hand_over_ended() {
        let a = Attempt { version: "1.2.0".into(), sha256: "aa".into(), count: 1, last_at: 0.0 };
        assert_eq!(last_attempt(None, "1.0.0"), LastAttempt::None);
        assert_eq!(last_attempt(Some(&a), "1.2.0"), LastAttempt::Applied);
        assert_eq!(last_attempt(Some(&a), "1.1.9"), LastAttempt::Failed);
    }

    #[test]
    fn the_restart_waits_for_a_quiet_moment() {
        assert!(quiet(false, 0));
        assert!(!quiet(true, 60_000));
        assert!(quiet(true, IDLE_FOR_RESTART_MS));
    }
}
