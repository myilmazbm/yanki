//! Yankı comes back after an installation closed it (docs/operations.md 17.5; README, "Kurulum uygulamayı kapatınca").
//! Three ways bring it back, and they never meet:
//!
//! - **The shell's own update** (it handed a package to `msiexec` in this run): only the package's own actions. A
//!   success starts the new version (`LaunchAfterUpdate`, after `InstallFinalize`); a failure starts the installed
//!   version, the old one after the rollback (`LaunchAfterFailedUpdate`, the fatal-error termination action). Both
//!   run `--after-update` and only in a per-user installation with `RELAUNCH=1`, which only the shell passes. This run
//!   does not register with Restart Manager, so Windows Installer restarts nothing of it.
//! - **An installation the shell did not start** (IT's deployment tool, a person running a package): when Restart
//!   Manager asks this run to close (`WM_QUERYENDSESSION` with `ENDSESSION_CLOSEAPP`), the shell registers for restart
//!   at that moment (`RegisterApplicationRestart`: "the last opportunity ... is while processing WM_QUERYENDSESSION"),
//!   with `RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT`, so the registration serves an installation's close
//!   only, and with its own switch (`--restarted`, which is a start by an installer as `--after-update` is, but never
//!   reads the record of an earlier update of the shell's: `update::starts_in_tray`). Windows Installer restarts registered applications after the installation ("Using Windows Installer with
//!   Restart Manager"). It never registers at any other time: a sign-out or a shutdown (no `ENDSESSION_CLOSEAPP`) leaves
//!   nothing registered, so Windows's "restart apps after sign-in" has nothing of the shell to restart, and start at
//!   sign-in stays the person's own setting (autostart.rs). An end called off removes the registration.
//! - **A start by the installer that reaches a run still going** (`--after-update` or `--restarted` handed over by the
//!   single-instance
//!   channel): it changes nothing and shows nothing. If this run is itself on its way out (it handed a package over and
//!   is watching or leaving), it owes one successor: when it exits it starts `--after-update --wait-pid <its pid>`,
//!   which waits for this process to be gone before it takes the single-instance lock. Once, whatever arrives.
//!
//! Nothing here is persistent: the registration belongs to the running process and ends with it, and the successor is a
//! plain start of the same executable. A test run never registers and never starts a successor (it would start without
//! its test switches and write the real profile): it logs what it would have done.

use std::sync::atomic::{AtomicBool, Ordering};

use serde_json::json;
use tauri::{AppHandle, Manager};

use crate::shell::Shell;

/// The arguments Restart Manager starts the shell with after an installation closed it (the executable's name is
/// added by Windows): a start by an installer, shown without taking the foreground (`ui::ShowCause::UpdaterRelaunch`),
/// in the tray if the window was not shown. `--restarted`, not `--after-update`: the window is decided by this command line
/// alone (a failed attempt of the shell's own stays on record and would otherwise put a shown window in the tray).
pub fn restart_arguments(window_shown: bool) -> &'static str {
    if window_shown {
        "--restarted"
    } else {
        "--restarted --background"
    }
}

/// Why a close request is, or is not, answered by a registration for restart.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Registration {
    Register,
    /// Not Restart Manager's close request (a sign-out, a shutdown): nothing to come back to.
    NotAnInstallersClose,
    /// This run handed a package to the installer itself: the package's actions bring Yankı back, not Restart Manager.
    OwnUpdate,
    /// A test run (the window's messages of a test run are not Windows's).
    TestRun,
}

pub fn registration(close_app: bool, handed_over: bool, test: bool) -> Registration {
    if !close_app {
        Registration::NotAnInstallersClose
    } else if test {
        Registration::TestRun
    } else if handed_over {
        Registration::OwnUpdate
    } else {
        Registration::Register
    }
}

/// What a start by the installer (`--after-update`) that reaches this run does.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstallerStart {
    /// This run goes on: the start changes nothing (no window, no foreground).
    Nothing,
    /// This run is on its way out: it starts one successor when it exits.
    Successor,
}

pub fn installer_start(ending: bool) -> InstallerStart {
    if ending {
        InstallerStart::Successor
    } else {
        InstallerStart::Nothing
    }
}

/// The installer's close request (`WM_QUERYENDSESSION`). On the main thread, while the message is handled.
pub fn on_close_request(app: &AppHandle, close_app: bool, window_shown: bool) {
    let shell = app.state::<Shell>();
    let handed_over = crate::update::handed_over(app);
    match registration(close_app, handed_over, shell.config.test) {
        Registration::Register => {
            use windows::Win32::System::Recovery::{
                RegisterApplicationRestart, RESTART_NO_CRASH, RESTART_NO_HANG, RESTART_NO_REBOOT,
            };
            let arguments = windows::core::HSTRING::from(restart_arguments(window_shown));
            let ok = unsafe {
                RegisterApplicationRestart(&arguments, RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT)
            }
            .is_ok();
            shell.log.event("restart.registered", json!({ "ok": ok, "background": !window_shown }));
        }
        Registration::NotAnInstallersClose => {}
        other => shell.log.event("restart.not-registered", json!({ "reason": format!("{other:?}") })),
    }
}

/// The end was called off: a registration made for it is removed.
pub fn on_called_off(app: &AppHandle) {
    if app.state::<Shell>().config.test {
        return;
    }
    let _ = unsafe { windows::Win32::System::Recovery::UnregisterApplicationRestart() };
}

/// This run owes a successor (a start by the installer reached it on its way out).
static SUCCESSOR: AtomicBool = AtomicBool::new(false);

/// A second launch with `--after-update` reached this run. `ending`: it handed a package over and is watching the
/// installer, or it is leaving.
pub fn on_installer_start(app: &AppHandle, ending: bool) {
    let what = installer_start(ending);
    if what == InstallerStart::Successor {
        SUCCESSOR.store(true, Ordering::SeqCst);
    }
    app.state::<Shell>().log.event("instance.after-update", json!({ "successor": what == InstallerStart::Successor }));
}

/// The hand-over ended without the installation going ahead (a refusal, another installation running): this run stays,
/// so a start that reached it during the watch is not owed a successor.
pub fn forget_successor() {
    SUCCESSOR.store(false, Ordering::SeqCst);
}

/// At the exit: starts the owed successor, once.
pub fn start_successor_if_owed(app: &AppHandle) {
    if !SUCCESSOR.swap(false, Ordering::SeqCst) {
        return;
    }
    let shell = app.state::<Shell>();
    let pid = std::process::id().to_string();
    if shell.config.test {
        shell.log.event("restart.successor-recorded", json!({ "args": ["--after-update", "--wait-pid", pid] }));
        return;
    }
    let ok = std::process::Command::new(&shell.exe).args(["--after-update", "--wait-pid", &pid]).spawn().is_ok();
    shell.log.event("restart.successor", json!({ "ok": ok }));
}

/// How long a successor waits for the run that started it to be gone.
pub const PREDECESSOR_WAIT_MS: u32 = 10_000;

/// A successor (`--wait-pid`) waits for its predecessor before anything else (the single-instance lock is the
/// predecessor's until it exits). Bounded: a process that does not end does not keep the successor waiting for ever
/// (it then hands its arguments over and changes nothing, as any second start).
pub fn wait_for_predecessor(pid: u32) {
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Threading::{OpenProcess, WaitForSingleObject, PROCESS_SYNCHRONIZE};
    if pid == 0 || pid == std::process::id() {
        return;
    }
    if let Ok(handle) = unsafe { OpenProcess(PROCESS_SYNCHRONIZE, false, pid) } {
        unsafe {
            let _ = WaitForSingleObject(handle, PREDECESSOR_WAIT_MS);
            let _ = CloseHandle(handle);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_an_installers_close_of_a_run_that_did_not_hand_over_registers() {
        assert_eq!(registration(true, false, false), Registration::Register);
        // A sign-out or a shutdown: never (nothing for "restart apps after sign-in" to find).
        assert_eq!(registration(false, false, false), Registration::NotAnInstallersClose);
        // The shell's own update: the package's actions bring it back, so Restart Manager must not as well.
        assert_eq!(registration(true, true, false), Registration::OwnUpdate);
        assert_eq!(registration(true, false, true), Registration::TestRun);
        // A test run's session words carry no close request: nothing is logged for them.
        assert_eq!(registration(false, false, true), Registration::NotAnInstallersClose);
    }

    #[test]
    fn the_restart_comes_back_as_it_was_left_and_quietly() {
        assert_eq!(restart_arguments(true), "--restarted");
        assert_eq!(restart_arguments(false), "--restarted --background");
        // Both are a start by an installer: shown without asking for the foreground, or in the tray.
        for (shown, tray) in [(true, false), (false, true)] {
            let mut argv = vec!["yanki-desktop.exe".to_string()];
            argv.extend(restart_arguments(shown).split(' ').map(String::from));
            let config = crate::config::parse(&argv);
            assert!(config.after_update && config.restarted && config.background == tray);
            let cause = crate::ui::first_paint_cause(&config);
            assert!(cause.is_none_or(|c| !c.activates()), "{shown}: {cause:?}");
        }
    }

    #[test]
    fn a_start_by_the_installer_changes_nothing_unless_this_run_is_ending() {
        assert_eq!(installer_start(false), InstallerStart::Nothing);
        assert_eq!(installer_start(true), InstallerStart::Successor);
    }
}
