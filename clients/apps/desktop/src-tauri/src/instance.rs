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
//!   only in a process that will hand over (the first instance's lock exists, or `--quit`), and a first instance
//!   disarms it when its setup starts.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;

use serde_json::json;

use crate::log::Log;

/// The process could not create its web view.
pub const EXIT_WEBVIEW: i32 = 3;
/// A hand-over to the running shell did not end in time.
pub const EXIT_HANDOFF: i32 = 4;
/// How long the creation of a web view may take before the shell gives up (an ordinary one takes well under a second).
pub const CREATE_BOUND_MS: u64 = 30_000;
/// Below the plugin's own ten seconds: the bound is this program's, and it says so in the log.
pub const HANDOFF_BOUND_MS: u64 = 8_000;

/// The single-instance plugin's lock: a named mutex `<identifier>-sim` (tauri-plugin-single-instance 2.5.5, without
/// its `semver` feature; the identifier is tauri.conf.json's).
const LOCK_NAME: &str = "yanki.desktop-sim";

static DISARMED: AtomicBool = AtomicBool::new(false);

/// Whether another instance holds the single-instance lock now.
pub fn another_instance_runs() -> bool {
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Threading::{OpenMutexW, SYNCHRONIZATION_SYNCHRONIZE};
    match unsafe { OpenMutexW(SYNCHRONIZATION_SYNCHRONIZE, false, &windows::core::HSTRING::from(LOCK_NAME)) } {
        Ok(h) => {
            let _ = unsafe { CloseHandle(h) };
            true
        }
        Err(_) => false,
    }
}

/// Arms the watchdog of a process that will hand its arguments over.
pub fn arm_handoff_watchdog(log: Arc<Log>, quit: bool) {
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(HANDOFF_BOUND_MS));
        if DISARMED.load(Ordering::SeqCst) {
            return;
        }
        log.event("instance.handoff-timeout", json!({ "quit": quit, "boundMs": HANDOFF_BOUND_MS }));
        std::process::exit(EXIT_HANDOFF);
    });
}

/// This process is the first instance (its setup runs): it hands nothing over.
pub fn disarm_handoff_watchdog() {
    DISARMED.store(true, Ordering::SeqCst);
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
}
