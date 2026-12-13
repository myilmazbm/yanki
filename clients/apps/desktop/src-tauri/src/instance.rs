//! A shell that cannot do what it was started for says so and ends (docs/m4-plan.md, the lead's decision 2 after
//! `m4-lab-desktop2`; docs/m4-measurements.md 14.5, item 2).
//!
//! - **The web view cannot be created** (an elevated shell in a session without a person ended with `0x8000401A`, its
//!   error on standard error only): a `webview.create-failed` line with the step and the code, then the process ends
//!   with `EXIT_WEBVIEW`. No dialog and no window of the shell's. A creation that never ends is the same failure: on
//!   this machine a profile folder that cannot be made (a file in its place) leaves WebView2's creation waiting for
//!   ever (seen, WebView2 158); after `CREATE_BOUND_MS` the line says `timeout` and the process ends the same way.
//! - **A command for a running shell** (`--quit`, a link, a second start) is handed over by the single-instance plugin,
//!   which waits at most ten seconds for the first instance to take it (`SendMessageTimeoutW`,
//!   tauri-plugin-single-instance 2.5.5). Whatever else could hold such a process (the first instance in any state), a
//!   watchdog ends it after `HANDOFF_BOUND_MS` with an `instance.handoff-timeout` line and `EXIT_HANDOFF`. It is armed
//!   only in a process that will hand over (the first instance's lock exists and opens), and a first instance disarms
//!   it when its setup starts.
//! - **`--quit` with no shell running** has nothing to do: an `instance.quit-none` line, then the process ends with 0
//!   before anything of Tauri starts (no event loop, no window, no web view). The application's own exit
//!   (`AppHandle::exit`) is not used for it: it puts the request in a channel and wakes the event loop with a message
//!   to tao's hidden target window, and neither the window's creation nor that message's delivery is checked
//!   (tao 0.38 `create_event_target_window`, `EventLoopProxy::send_event`), so a process whose message never arrives
//!   lives on while Tauri reports the exit as sent. In the laboratory, in a session without a person, such a process
//!   lived until the watchdog's code 4 after 8 s; which link failed there is not known without that machine.
//!   The check reads the lock once and takes nothing: a shell that takes the lock after it was read is started after
//!   this `--quit` and keeps running; one whose lock was read gets the command handed over. A `--quit` that saw the
//!   lock but whose plugin then took it itself (the shell ended in between) ends the same way from its setup, before
//!   any window (`before: setup`, `lockSeen: true`).
//! - **A lock that exists but does not open** (`LockState::Denied`: a shell of the same session running with another
//!   token, for example an elevated shell and a standard user's `--quit`): nothing can be handed to that shell. The
//!   plugin's own `CreateMutexW` fails there with `ERROR_ACCESS_DENIED`, not `ERROR_ALREADY_EXISTS`, so a process that
//!   went on would become a first instance of its own. An ordinary start does so, as before (a second shell; it is
//!   not a hand-over, so no watchdog and its policy lines are written). A `--quit` ends at once instead, before Tauri,
//!   with an `instance.quit-denied` line and `EXIT_QUIT_DENIED`: never a line saying no shell runs, never a silent 0.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;

use serde_json::json;

use crate::log::Log;

/// The process could not create its web view.
pub const EXIT_WEBVIEW: i32 = 3;
/// A hand-over to the running shell did not end in time.
pub const EXIT_HANDOFF: i32 = 4;
/// `--quit` found a running shell it cannot reach (`LockState::Denied`): a code of its own (the lead's decision,
/// docs/m4-plan.md). Not 0, because the shell still runs; not the hand-over's 4, because nothing was handed over and
/// waiting longer would not help: the caller has to ask again with the token the shell runs under.
pub const EXIT_QUIT_DENIED: i32 = 5;
/// How long the creation of a web view may take before the shell gives up (an ordinary one takes well under a second).
pub const CREATE_BOUND_MS: u64 = 30_000;
/// Below the plugin's own ten seconds: the bound is this program's, and it says so in the log.
pub const HANDOFF_BOUND_MS: u64 = 8_000;

/// The single-instance plugin's lock: a named mutex `<identifier>-sim` (tauri-plugin-single-instance 2.5.5, without
/// its `semver` feature; the identifier is tauri.conf.json's).
const LOCK_NAME: &str = "yanki.desktop-sim";

static DISARMED: AtomicBool = AtomicBool::new(false);
static ARMED: AtomicBool = AtomicBool::new(false);

/// What this process finds of the single-instance lock.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LockState {
    /// No such object: no shell runs.
    None,
    /// The lock exists and opens: the plugin will hand this process's arguments over.
    Held,
    /// The lock exists and this process may not open it (any error but "no such object"): nothing can be handed over.
    Denied,
}

/// Reads the single-instance lock once; takes nothing.
pub fn lock_state() -> LockState {
    lock_state_of(LOCK_NAME)
}

fn lock_state_of(name: &str) -> LockState {
    use windows::Win32::Foundation::{CloseHandle, ERROR_FILE_NOT_FOUND};
    use windows::Win32::System::Threading::{OpenMutexW, SYNCHRONIZATION_SYNCHRONIZE};
    match unsafe { OpenMutexW(SYNCHRONIZATION_SYNCHRONIZE, false, &windows::core::HSTRING::from(name)) } {
        Ok(h) => {
            let _ = unsafe { CloseHandle(h) };
            LockState::Held
        }
        Err(e) if e.code() == ERROR_FILE_NOT_FOUND.to_hresult() => LockState::None,
        Err(_) => LockState::Denied,
    }
}

/// `--quit` found no shell to hand over to: one line, then the process ends with 0 (the log is written and flushed
/// before `exit`; nothing else of this process holds anything to save). `lock_seen`: the lock was there when the
/// process started and gone when the plugin looked (the shell ended in between).
pub fn quit_with_nothing_running(log: &Log, before: &str, lock_seen: bool) -> ! {
    log.event("instance.quit-none", json!({ "before": before, "lockSeen": lock_seen, "exitCode": 0 }));
    std::process::exit(0);
}

/// `--quit` found a shell's lock it may not open: that shell runs and cannot be asked to leave from here. One line,
/// then the process ends with `EXIT_QUIT_DENIED`.
pub fn quit_denied(log: &Log) -> ! {
    log.event("instance.quit-denied", json!({ "exitCode": EXIT_QUIT_DENIED }));
    std::process::exit(EXIT_QUIT_DENIED);
}

/// Arms the watchdog of a process that will hand its arguments over.
pub fn arm_handoff_watchdog(log: Arc<Log>, quit: bool) {
    ARMED.store(true, Ordering::SeqCst);
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(HANDOFF_BOUND_MS));
        if DISARMED.load(Ordering::SeqCst) {
            return;
        }
        log.event("instance.handoff-timeout", json!({ "quit": quit, "boundMs": HANDOFF_BOUND_MS }));
        std::process::exit(EXIT_HANDOFF);
    });
}

/// This process is the first instance (its setup runs): it hands nothing over. Returns whether the watchdog was armed,
/// that is whether the process expected to hand over when it started.
pub fn disarm_handoff_watchdog() -> bool {
    DISARMED.store(true, Ordering::SeqCst);
    ARMED.load(Ordering::SeqCst)
}

/// The HRESULT a web view creation failed with, from the error's text (wry keeps WebView2's `windows::core::Error` in
/// its message only: `... HRESULT(0x8000401A) ...`). Nothing else of the text is logged.
pub fn hresult_of(error: &dyn std::fmt::Display) -> Option<String> {
    let text = error.to_string();
    let start = text.find("HRESULT(")? + "HRESULT(".len();
    let code: String = text[start..].chars().take_while(|c| *c != ')').collect();
    let hex = code.strip_prefix("0x").or_else(|| code.strip_prefix("0X"))?;
    (!hex.is_empty() && hex.len() <= 8 && hex.chars().all(|c| c.is_ascii_hexdigit()))
        .then(|| format!("0x{}", hex.to_ascii_lowercase()))
}

/// Watches one creation of the web view (`step`): unless `done` is called within `CREATE_BOUND_MS` (a test run's
/// `--test-create-bound-ms`), the process ends with a `webview.create-failed` line (`timeout`).
pub struct CreationWatch(Arc<AtomicBool>);

impl CreationWatch {
    pub fn start(log: Arc<Log>, step: &'static str, bound_ms: Option<u64>) -> CreationWatch {
        let bound = bound_ms.unwrap_or(CREATE_BOUND_MS);
        let done = Arc::new(AtomicBool::new(false));
        let flag = done.clone();
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(bound));
            if flag.load(Ordering::SeqCst) {
                return;
            }
            log.event(
                "webview.create-failed",
                json!({ "step": step, "hresult": null, "timeout": true, "boundMs": bound,
                        "exitCode": EXIT_WEBVIEW }),
            );
            std::process::exit(EXIT_WEBVIEW);
        });
        CreationWatch(done)
    }

    pub fn done(self) {
        self.0.store(true, Ordering::SeqCst);
    }
}

/// The web view could not be created (`step`: `startup` or `fall-back`): one line, then the process ends.
pub fn creation_failed(log: &Log, step: &str, error: &dyn std::fmt::Display) -> ! {
    log.event("webview.create-failed", json!({ "step": step, "hresult": hresult_of(error), "exitCode": EXIT_WEBVIEW }));
    std::process::exit(EXIT_WEBVIEW);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_code_is_read_and_nothing_else() {
        let wry = "failed to create webview: WebView2 error: WindowsError(Error { code: HRESULT(0x8000401A), message: \"The server process could not be started because the configured identity is incorrect.\" })";
        assert_eq!(hresult_of(&wry).as_deref(), Some("0x8000401a"));
        assert_eq!(hresult_of(&"HRESULT(0x80070002)").as_deref(), Some("0x80070002"));
        assert_eq!(hresult_of(&"a window with label `main` already exists"), None);
        assert_eq!(hresult_of(&"HRESULT(C:\\Users\\someone)"), None);
    }

    /// A lock this process may not open reads as `Denied`, never as no shell (the `--quit` that would say "nothing
    /// running" while a shell of another token runs). The lock here has an empty DACL: it exists and grants nothing.
    #[test]
    fn a_lock_that_does_not_open_is_not_nothing_running() {
        use windows::Win32::Foundation::CloseHandle;
        use windows::Win32::Security::{
            InitializeAcl, InitializeSecurityDescriptor, SetSecurityDescriptorDacl, ACL, ACL_REVISION,
            PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES, SECURITY_DESCRIPTOR,
        };
        use windows::Win32::System::Threading::CreateMutexW;
        let name = format!("yanki.desktop-test-{}", std::process::id());
        assert_eq!(lock_state_of(&name), LockState::None);
        let mut acl = ACL::default();
        let mut sd = SECURITY_DESCRIPTOR::default();
        let psd = PSECURITY_DESCRIPTOR(&mut sd as *mut _ as *mut _);
        unsafe {
            InitializeAcl(&mut acl, std::mem::size_of::<ACL>() as u32, ACL_REVISION).unwrap();
            InitializeSecurityDescriptor(psd, 1).unwrap();
            SetSecurityDescriptorDacl(psd, true, Some(&acl), false).unwrap();
        }
        let sa = SECURITY_ATTRIBUTES {
            nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: psd.0,
            bInheritHandle: false.into(),
        };
        let held = unsafe { CreateMutexW(Some(&sa), true, &windows::core::HSTRING::from(name.as_str())) }.unwrap();
        assert_eq!(lock_state_of(&name), LockState::Denied);
        let _ = unsafe { CloseHandle(held) };
        assert_eq!(lock_state_of(&name), LockState::None);
    }
}
