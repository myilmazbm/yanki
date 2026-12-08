//! The updater's decisions that are not signatures, as pure functions: which installation this is, when the shell
//! looks, how often the page may make it look, how a hand-over ended, when a package may be handed to the installer
//! again (after another installation, or when the user allows it from the tray menu), and when the user is away
//! enough for the restart.

use std::path::Path;

use super::store::{Attempt, Refused};

/// Who installed the running shell (K4), from the installer's `InstallDir` values.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstallKind {
    /// In the folder of the per-user installation (HKCU), and no per-machine installation on the machine: it updates
    /// itself.
    User,
    /// IT installed for the machine (HKLM has an `InstallDir`): whatever folder this copy runs from, it only says that
    /// a new version exists (the lead's rule 1, docs/operations.md 17.1).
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

/// From the running executable's folder and the two recorded installation folders. A per-machine installation on the
/// machine decides first, whichever copy is running: a per-user `msiexec /i` of the same package would go into the
/// machine product's maintenance mode, exit 0, install nothing and start nothing, and the user's application, which
/// quit for the hand-over, would not come back (docs/operations.md 17.1). Only then does the user's own folder count.
pub fn install_kind(exe_dir: &Path, machine_dir: Option<&str>, user_dir: Option<&str>) -> InstallKind {
    let same = |recorded: Option<&str>| recorded.is_some_and(|d| same_folder(exe_dir, Path::new(d)));
    if machine_dir.is_some_and(|d| !d.trim().is_empty()) {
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

/// May this package be handed to the installer? A different package (another hash: a fixed release) always may; the
/// one already handed over, after which the version did not change, is not handed over again without the user (the
/// lead's rule 2, docs/operations.md 17.1): only once more each time the user allows it from the tray menu
/// (`may_grant`). Every installer code but a success and 1618 is a permanent failure for that package (1625,
/// installations forbidden by policy, is common): retrying on its own would close the user's application again each
/// time.
pub fn may_attempt(previous: Option<&Attempt>, sha256: &str) -> bool {
    previous.is_none_or(|a| a.sha256 != sha256 || a.granted)
}

/// How long the shell watches the installer it started before it quits (`ending`). The refusals that happen before
/// anything is installed come back at the start of the installation: 1625 (forbidden by policy) when the package is
/// opened, 1618 when the execute sequence cannot take the `_MSIExecute` mutex, its first step under `/qn`. On a warm
/// machine that is well under a second; starting the Windows Installer service (demand-start) adds a second or two.
/// Five seconds cover both. Longer would only delay the hand-over of an installation that is under way, and the
/// package's Restart Manager (`MSIRMSHUTDOWN=1`, at `InstallValidate`) would then close a shell still waiting. Nobody
/// waits for it: the hand-over happens with the window hidden or after ten minutes without input (`quiet`).
pub const WATCH_INSTALLER_MS: u64 = 5_000;

/// How the hand-over ended, from the installer's exit code while the shell watched (`None`: still running).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Ending {
    /// Still running, or ended with a success (0, 3010, 1641; Windows Installer's "MsiExec.exe error messages" page
    /// lists the three as success): the installation is under way, the shell quits and the installer starts the new
    /// version.
    UnderWay,
    /// 1618, another installation is in progress: nothing was installed and nothing is wrong with the package. The
    /// shell stays, keeps the verified package, does not count the attempt and tries again later (`may_hand_over`).
    Busy,
    /// Any other code: refused before anything was installed. The shell stays; the state is "failed".
    Refused(i32),
}

pub fn ending(exit: Option<i32>) -> Ending {
    match exit {
        None | Some(0) | Some(3010) | Some(1641) => Ending::UnderWay,
        Some(1618) => Ending::Busy,
        Some(code) => Ending::Refused(code),
    }
}

/// After a 1618 the package is handed over again no sooner than this (and the shell's next look is scheduled then,
/// with a spread, `busy_retry_ms`), never in a loop: each try also waits for a quiet moment and confirms the manifest.
pub const BUSY_RETRY_MS: u64 = 15 * 60 * 1000;

/// The next look after a 1618: the retry interval plus up to a third of it drawn at random (five minutes).
pub fn busy_retry_ms(interval: u64, random: u64) -> u64 {
    interval + random % (interval / 3).max(1)
}

/// May the package be handed over now, `busy_at` being when (ms, monotonic) the installer last answered 1618?
pub fn may_hand_over(busy_at: Option<u64>, now: u64, interval: u64) -> bool {
    busy_at.is_none_or(|b| now.saturating_sub(b) >= interval)
}

/// The user may allow one more hand-over of the same package at most this often.
pub const USER_RETRY_INTERVAL_MS: f64 = 24.0 * 3_600_000.0;

/// May the user allow one more hand-over of the failed package now? Not twice before it is used, and not more than
/// once a day for the same package (a machine where it can never work does not close the application over and over).
pub fn may_grant(attempt: Option<&Attempt>, now_ms: f64) -> bool {
    attempt.is_some_and(|a| !a.granted && a.granted_at.is_none_or(|t| now_ms - t >= USER_RETRY_INTERVAL_MS))
}

/// The tray menu offers "try the update again" only on a per-user copy whose state is "failed" and when `may_grant`.
pub fn retry_offered(state: &str, kind: InstallKind, attempt: Option<&Attempt>, now_ms: f64) -> bool {
    state == "failed" && kind == InstallKind::User && may_grant(attempt, now_ms)
}

/// A package refused after its download whose bytes did not match the signed manifest is downloaded again this long
/// after (a damaged transfer passes; a release published with the wrong file does not cost every desktop a download
/// at every look).
pub const REDOWNLOAD_AFTER_MS: f64 = 24.0 * 3_600_000.0;

/// May the package with this signed SHA-256 be downloaded? Not when the same bytes were refused for their signer
/// (always the same answer), nor within a day of a refusal of the bytes that came for it. Another hash (a new
/// envelope) always may.
pub fn may_download(refused: Option<&Refused>, sha256: &str, now_ms: f64) -> bool {
    refused.is_none_or(|r| r.sha256 != sha256 || (!r.conclusive && now_ms - r.at >= REDOWNLOAD_AFTER_MS))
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

/// A start by the installer (`--after-update`) comes up in the tray when the window was hidden at the hand-over, after
/// a success (the new version) and after a failure (the old version, started by the package's fatal-error action) alike.
/// Restart Manager's restart (`restarted`: after an installation the shell did not start) is decided by its own command
/// line (`--background`, restart.rs), never by a record of the shell's own: a failed attempt stays on record until the
/// next hand-over, and an installation days later by IT or the person has nothing to do with it.
pub fn tray_after_installer(restarted: bool, attempt: Option<&Attempt>, running: &str) -> bool {
    !restarted && attempt.is_some_and(|a| a.hidden) && last_attempt(attempt, running) != LastAttempt::None
}

/// The user is away enough for the restart: the window is not shown (in the tray), or there was no input for ten
/// minutes. A user in the middle of typing is never interrupted.
pub const IDLE_FOR_RESTART_MS: u64 = 10 * 60 * 1000;

pub fn quiet(window_visible: bool, idle_ms: u64) -> bool {
    !window_visible || idle_ms >= IDLE_FOR_RESTART_MS
}

/// While the page has work in hand (an upload running, a set of files waiting, an unsent message) the restart is
/// postponed, and looked at again this often.
pub const PENDING_POLL_MS: u64 = 60 * 1000;
/// At most this long: a stuck item does not hold updates for ever (the next start names the files to add again).
pub const PENDING_BOUND_MS: u64 = 4 * HOUR_MS;

/// Does the page's work in hand hold the restart now? `held_ms`: how long it has held it so far (`None`: not yet).
pub fn held_by_work(pending: bool, held_ms: Option<u64>, bound_ms: u64) -> bool {
    pending && held_ms.is_none_or(|ms| ms < bound_ms)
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
        // A per-user copy on a machine that IT installed for as well: it only announces (rule 1).
        assert_eq!(install_kind(&dir, Some(r"C:\Program Files\Yanki"), Some(&d)), InstallKind::Machine);
        assert_eq!(install_kind(&dir, Some(r"C:\Program Files\Yanki"), None), InstallKind::Machine);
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
        let a = Attempt::new("1.2.0", "aa", 0.0);
        assert!(may_attempt(None, "aa"));
        // Handed over once and the version did not change: never again on its own, however long ago.
        assert!(!may_attempt(Some(&a), "aa"));
        // A new package (a fixed release) is tried at once.
        assert!(may_attempt(Some(&a), "bb"));
    }

    #[test]
    fn after_another_installation_the_package_waits() {
        // After a 1618: not again before the interval, at once after it (the endings: package.rs).
        assert!(!may_hand_over(Some(1_000), 1_000 + BUSY_RETRY_MS - 1, BUSY_RETRY_MS));
        assert!(may_hand_over(Some(1_000), 1_000 + BUSY_RETRY_MS, BUSY_RETRY_MS));
        assert!((BUSY_RETRY_MS..BUSY_RETRY_MS + 5 * 60 * 1000).contains(&busy_retry_ms(BUSY_RETRY_MS, u64::MAX)));
    }

    #[test]
    fn the_user_may_try_a_failed_package_once_a_day() {
        let day = USER_RETRY_INTERVAL_MS;
        let mut a = Attempt::new("1.2.0", "aa", 0.0);
        // Only in "failed", only on the user's own copy.
        assert!(!retry_offered("ready", InstallKind::User, Some(&a), 0.0));
        assert!(!retry_offered("failed", InstallKind::Machine, Some(&a), 0.0));
        assert!(!retry_offered("failed", InstallKind::User, None, 0.0));
        assert!(retry_offered("failed", InstallKind::User, Some(&a), 0.0));
        // The user allows it: one more hand-over, and the item is gone until it is used.
        a.granted = true;
        a.granted_at = Some(10.0);
        assert!(may_attempt(Some(&a), "aa"));
        assert!(!retry_offered("failed", InstallKind::User, Some(&a), 10.0 + 2.0 * day));
        // Used (the hand-over records the package again, without the grant) and failed again: not the same day.
        a.granted = false;
        a.count = 2;
        assert!(!may_attempt(Some(&a), "aa"));
        assert!(!retry_offered("failed", InstallKind::User, Some(&a), 10.0 + day - 1.0));
        assert!(retry_offered("failed", InstallKind::User, Some(&a), 10.0 + day));
    }

    #[test]
    fn a_refused_package_is_not_downloaded_at_every_look() {
        let r = |conclusive| Refused { sha256: "aa".into(), conclusive, at: 0.0 };
        assert!(may_download(None, "aa", 0.0));
        // Refused for its signer: the same bytes never again; another envelope's package at once.
        assert!(!may_download(Some(&r(true)), "aa", 10.0 * REDOWNLOAD_AFTER_MS));
        assert!(may_download(Some(&r(true)), "bb", 0.0));
        // Other bytes than the signed ones came: again a day later, not before.
        assert!(!may_download(Some(&r(false)), "aa", REDOWNLOAD_AFTER_MS - 1.0));
        assert!(may_download(Some(&r(false)), "aa", REDOWNLOAD_AFTER_MS));
    }

    #[test]
    fn a_start_tells_how_the_hand_over_ended() {
        let a = Attempt::new("1.2.0", "aa", 0.0);
        assert_eq!(last_attempt(None, "1.0.0"), LastAttempt::None);
        assert_eq!(last_attempt(Some(&a), "1.2.0"), LastAttempt::Applied);
        assert_eq!(last_attempt(Some(&a), "1.1.9"), LastAttempt::Failed);
    }

    #[test]
    fn a_start_by_the_installer_after_a_failed_installation_shows_the_failure_and_does_not_loop() {
        // Handed over from the tray; the package's fatal-error action starts the old version (1.1.9) afterwards.
        let a = Attempt { hidden: true, ..Attempt::new("1.2.0", "aa", 0.0) };
        assert!(tray_after_installer(false, Some(&a), "1.1.9"), "back in the tray, as it was");
        assert_eq!(last_attempt(Some(&a), "1.1.9"), LastAttempt::Failed);
        // The failure is shown, the same package is not handed over again on its own, the person may try once.
        assert!(!may_attempt(Some(&a), "aa"));
        assert!(retry_offered("failed", InstallKind::User, Some(&a), 1.0));
        // After a success the new version comes up in the tray too; a window shown at the hand-over comes back shown.
        assert!(tray_after_installer(false, Some(&a), "1.2.0"));
        assert!(!tray_after_installer(false, Some(&Attempt { hidden: false, ..a.clone() }), "1.1.9"));
        // Restart Manager's restart after an installation the shell did not start: its command line decides, also when
        // a failed attempt of the shell's own, handed over from the tray, is still on record.
        assert!(!tray_after_installer(true, None, "1.2.0"));
        assert!(!tray_after_installer(true, Some(&a), "1.1.9"));
        assert!(!tray_after_installer(true, Some(&a), "1.3.0"));
    }

    #[test]
    fn the_restart_waits_for_a_quiet_moment() {
        assert!(quiet(false, 0));
        assert!(!quiet(true, 60_000));
        assert!(quiet(true, IDLE_FOR_RESTART_MS));
    }

    #[test]
    fn work_in_hand_holds_the_restart_for_four_hours_at_most() {
        assert!(!held_by_work(false, None, PENDING_BOUND_MS));
        assert!(held_by_work(true, None, PENDING_BOUND_MS));
        assert!(held_by_work(true, Some(PENDING_BOUND_MS - 1), PENDING_BOUND_MS));
        // A page that never reports the end of its work: the restart goes ahead after the bound.
        assert!(!held_by_work(true, Some(PENDING_BOUND_MS), PENDING_BOUND_MS));
    }
}
