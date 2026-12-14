//! Whether the person can see and use the window (docs/m4-plan.md, "Kabukta bulunan kusur", `m4-desktop-leave`): the
//! shell decides, the page obeys. WebView2 does not follow the window on its own: hidden to the tray, the page stayed
//! `visible` and believed it had the focus, and a window shown without activation gave the page `focus` events. So:
//!
//! - **The WebView's visibility follows the window**: hidden or minimized, the WebView is made invisible
//!   (`ICoreWebView2Controller::put_IsVisible`), so the page becomes `hidden`, stores what it holds and is treated like a
//!   background tab; shown again, visible. Until the window has been shown once the WebView stays visible (the first
//!   paint shows the window; a hidden page paints nothing), except in a start for the tray (`--background`, after an
//!   update), which waits for the user's first "open".
//! - **Active**: shown, not minimized, the foreground window (or the root owner of the foreground window, a question
//!   the shell asked), in an unlocked and connected session, and not quitting. The shell tells the page every change
//!   (`desktop://presence { active, seq }`, bridge.rs); the page counts as "looked at" only while it is visible AND
//!   active. `seq` numbers the decisions: the event and the answers to `desktop_hello` and `desktop_set_pending` carry
//!   it, and the page ignores a word older than the last one it applied (an answer computed before a change can reach
//!   the page after the change's event).
//!
//! What is read: the window's own state (`IsWindowVisible`, `IsIconic`, `GetForegroundWindow`) and the session's
//! (`WM_WTSSESSION_CHANGE` after `WTSRegisterSessionNotification`, and `WTSQuerySessionInformationW` at the start and
//! while the session is believed locked or disconnected, so a missed notification cannot leave the page "not active"
//! for good). It is looked at again on every message that can change it (activation, size, show, session, power) and
//! once a second besides: the decision is a few calls, never a cost the user feels.
//!
//! **Windows sign-out and shutdown, and an installer's close request** (Restart Manager sends the same two messages
//! with `ENDSESSION_CLOSEAPP` in `lParam`) take the orderly quit's steps: when Windows asks whether the session may end
//! (`WM_QUERYENDSESSION`) and when it says it ends (`WM_ENDSESSION`, `wParam` true), the page is told it is not looked
//! at and the WebView goes invisible, so the page stores what it holds; before the shell passes the true
//! `WM_ENDSESSION` on (after which the process may end at any moment), the page has had the same bounded moment as the
//! shell's own quit, counted from the first of the two messages (`ui::session_grace_ms`: at most `LEAVE_GRACE_MS`,
//! never more than a second; Windows allows five seconds for each message, Restart Manager thirty before it forces an
//! application). The shell never refuses the end and shows nothing. An installer's close request is also when the shell
//! registers for restart (restart.rs). An end called off (`WM_ENDSESSION`, `wParam` false) gives the page back:
//! visible, and active again if the window is; a registration made for it is removed.

use std::sync::{Mutex, OnceLock};
use std::time::Instant;

use serde_json::json;
use tauri::{AppHandle, Emitter, Manager, WebviewWindow};
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::UI::Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass};
use windows::Win32::UI::WindowsAndMessaging::{
    GetAncestor, GetForegroundWindow, IsIconic, IsWindowVisible, KillTimer, SetTimer, ENDSESSION_CLOSEAPP,
    GA_ROOTOWNER, WM_ACTIVATE, WM_ACTIVATEAPP, WM_DESTROY, WM_ENDSESSION, WM_POWERBROADCAST, WM_QUERYENDSESSION,
    WM_SHOWWINDOW, WM_SIZE, WM_TIMER, WM_WTSSESSION_CHANGE, WTS_CONSOLE_CONNECT, WTS_CONSOLE_DISCONNECT,
    WTS_REMOTE_CONNECT, WTS_REMOTE_DISCONNECT, WTS_SESSION_LOCK, WTS_SESSION_UNLOCK,
};

use crate::shell::Shell;
use crate::ui::WINDOW;

/// Shell to page: `{ active, seq }`, on the pinned origin only (the ACL).
pub const EVENT: &str = "desktop://presence";

/// The subclass and the timer of the main window (any value no other code of the window uses).
const SUBCLASS_ID: usize = 0x5941_4E4B;
const TIMER_ID: usize = 0x5941_4E4B;
/// The second look besides the messages.
const RECHECK_MS: u32 = 1_000;

/// What the decision is made from, as it was read.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct Facts {
    pub visible: bool,
    pub minimized: bool,
    pub foreground: bool,
    pub locked: bool,
    pub disconnected: bool,
    /// The application is quitting (`leave`).
    pub leaving: bool,
    /// Windows asked whether the session may end, or said it ends, and has not called it off (`SessionEnd`).
    pub session_ending: bool,
    /// The window has been shown at least once in this run.
    pub ever_visible: bool,
    /// This run started for the tray (`--background`, or after an update handed over in the tray).
    pub tray_start: bool,
}

/// The person can see and use the window.
pub fn active(f: &Facts) -> bool {
    f.visible && !f.minimized && f.foreground && !f.locked && !f.disconnected && !f.leaving && !f.session_ending
}

/// The WebView is visible (the page's `visibilityState`).
pub fn webview_visible(f: &Facts) -> bool {
    if f.leaving || f.session_ending {
        false
    } else if f.ever_visible {
        f.visible && !f.minimized
    } else {
        !f.tray_start
    }
}

/// The session's state after a `WM_WTSSESSION_CHANGE` code (`None`: the code says nothing about it).
pub fn after_session_event(code: u32, locked: bool, disconnected: bool) -> Option<(bool, bool)> {
    match code {
        WTS_SESSION_LOCK => Some((true, disconnected)),
        WTS_SESSION_UNLOCK => Some((false, disconnected)),
        WTS_CONSOLE_DISCONNECT | WTS_REMOTE_DISCONNECT => Some((locked, true)),
        WTS_CONSOLE_CONNECT | WTS_REMOTE_CONNECT => Some((locked, false)),
        _ => None,
    }
}

/// What Windows says about the end of the session.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SessionEnd {
    /// `WM_QUERYENDSESSION`: may the session end (sign-out, shutdown, restart)?
    Query,
    /// `WM_ENDSESSION` with a true `wParam`: it ends.
    Ends,
    /// `WM_ENDSESSION` with a false `wParam`: the end was called off.
    CalledOff,
}

impl SessionEnd {
    pub fn from_message(msg: u32, wparam: usize) -> Option<Self> {
        match msg {
            WM_QUERYENDSESSION => Some(Self::Query),
            WM_ENDSESSION if wparam != 0 => Some(Self::Ends),
            WM_ENDSESSION => Some(Self::CalledOff),
            _ => None,
        }
    }

    /// The name a test run gives it (`--test-presence session-query|session-end|session-called-off`) and the log's.
    pub fn name(self) -> &'static str {
        match self {
            Self::Query => "session-query",
            Self::Ends => "session-end",
            Self::CalledOff => "session-called-off",
        }
    }

    pub fn from_name(name: &str) -> Option<Self> {
        [Self::Query, Self::Ends, Self::CalledOff].into_iter().find(|w| w.name() == name)
    }
}

fn session_event_name(code: u32) -> &'static str {
    match code {
        WTS_SESSION_LOCK => "lock",
        WTS_SESSION_UNLOCK => "unlock",
        WTS_CONSOLE_DISCONNECT => "console-disconnect",
        WTS_REMOTE_DISCONNECT => "remote-disconnect",
        WTS_CONSOLE_CONNECT => "console-connect",
        WTS_REMOTE_CONNECT => "remote-connect",
        _ => "other",
    }
}

#[derive(Default)]
struct State {
    locked: bool,
    disconnected: bool,
    leaving: bool,
    session_ending: bool,
    /// When the first word of the end that is under way came (the page's moment is counted from it).
    first_notice: Option<Instant>,
    ever_visible: bool,
    /// The session notifications are registered (else the session is read on every look).
    registered: bool,
    /// A test run said what the session is (`--test-presence`): the session is not read from Windows any more.
    test_session: bool,
    /// A test run stands for the foreground window (`--test-presence foreground|background|auto`).
    test_foreground: Option<bool>,
    last: Option<Facts>,
    /// What the page was last told, and what the WebView was last set to.
    told: Option<bool>,
    /// Counts the decisions told: the page applies a word only if it is not older than the last one it applied (the
    /// event and a command's answer travel by different ways and can overtake each other).
    seq: u64,
    webview: Option<bool>,
}

/// One decision: the facts, whether they changed, what the page is told (`(active, seq)`) and what the WebView is set
/// to, each only when it changed.
struct Decision {
    facts: Facts,
    changed: bool,
    tell: Option<(bool, u64)>,
    show: Option<bool>,
}

impl State {
    /// Windows's word on the end of the session. Called off, only the session's end is undone: a quit under way stays.
    fn session_end(&mut self, what: SessionEnd) {
        self.session_ending = what != SessionEnd::CalledOff;
        if self.session_ending {
            self.first_notice.get_or_insert_with(Instant::now);
        } else {
            self.first_notice = None;
        }
    }

    /// Decides from the window as read (`visible`, `minimized`, `foreground`) and the state held.
    fn decide(&mut self, visible: bool, minimized: bool, foreground: bool, tray_start: bool) -> Decision {
        self.ever_visible |= visible;
        let facts = Facts {
            visible,
            minimized,
            foreground: self.test_foreground.unwrap_or(foreground),
            locked: self.locked,
            disconnected: self.disconnected,
            leaving: self.leaving,
            session_ending: self.session_ending,
            ever_visible: self.ever_visible,
            tray_start,
        };
        let changed = self.last != Some(facts);
        self.last = Some(facts);
        let now_active = active(&facts);
        let now_shown = webview_visible(&facts);
        let tell = (self.told != Some(now_active)).then(|| {
            self.seq += 1;
            (now_active, self.seq)
        });
        self.told = Some(now_active);
        let show = (self.webview != Some(now_shown)).then_some(now_shown);
        self.webview = Some(now_shown);
        Decision { facts, changed, tell, show }
    }
}

/// The shell's part of one run (held by `Shell`).
#[derive(Default)]
pub struct Presence {
    state: Mutex<State>,
}

impl Presence {
    fn with<T>(&self, f: impl FnOnce(&mut State) -> T) -> T {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        f(&mut s)
    }

    /// Whether the page counts as looked at now (as last decided).
    pub fn is_active(&self) -> bool {
        self.word().0
    }

    /// The last decision and its number, read together (`desktop_hello`, `desktop_set_pending`).
    pub fn word(&self) -> (bool, u64) {
        self.with(|s| (s.told.unwrap_or(false), s.seq))
    }

    pub fn leaving(&self) -> bool {
        self.with(|s| s.leaving)
    }
}

static APP: OnceLock<AppHandle> = OnceLock::new();

fn hwnd_of(window: &WebviewWindow) -> Option<HWND> {
    window.hwnd().ok().map(|h| HWND(h.0 as _))
}

/// Starts following the main window: its subclass, the session notifications, the second look, the first decision.
/// On the main thread, once the window is built.
pub fn install(app: &AppHandle) {
    let _ = APP.set(app.clone());
    let shell = app.state::<Shell>();
    let Some(hwnd) = app.get_webview_window(WINDOW).as_ref().and_then(hwnd_of) else {
        return;
    };
    let subclassed = unsafe { SetWindowSubclass(hwnd, Some(subclass), SUBCLASS_ID, 0) }.as_bool();
    let registered = register_session(hwnd);
    let timer = unsafe { SetTimer(Some(hwnd), TIMER_ID, RECHECK_MS, None) } != 0;
    let session = read_session();
    shell.presence.with(|s| {
        s.registered = registered;
        if let Some((locked, disconnected)) = session {
            s.locked = locked;
            s.disconnected = disconnected;
        }
    });
    shell.log.event(
        "presence.installed",
        json!({ "subclassed": subclassed, "sessionNotifications": registered, "timer": timer,
                "locked": session.map(|s| s.0), "disconnected": session.map(|s| s.1) }),
    );
    update(app);
}

fn register_session(hwnd: HWND) -> bool {
    use windows::Win32::System::RemoteDesktop::{WTSRegisterSessionNotification, NOTIFY_FOR_THIS_SESSION};
    unsafe { WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION) }.is_ok()
}

/// The session's lock and connection state from Windows (`None`: not known).
fn read_session() -> Option<(bool, bool)> {
    use windows::core::PWSTR;
    use windows::Win32::System::RemoteDesktop::{
        WTSDisconnected, WTSFreeMemory, WTSQuerySessionInformationW, WTSSessionInfoEx, WTSINFOEXW,
        WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION, WTS_SESSIONSTATE_LOCK,
    };
    let mut buffer = PWSTR::null();
    let mut bytes = 0u32;
    unsafe {
        WTSQuerySessionInformationW(
            Some(WTS_CURRENT_SERVER_HANDLE),
            WTS_CURRENT_SESSION,
            WTSSessionInfoEx,
            &mut buffer,
            &mut bytes,
        )
        .ok()?;
        let result = (bytes as usize >= std::mem::size_of::<WTSINFOEXW>())
            .then(|| &*(buffer.0 as *const WTSINFOEXW))
            .filter(|info| info.Level == 1)
            .map(|info| {
                let level = info.Data.WTSInfoExLevel1;
                // SessionFlags: WTS_SESSIONSTATE_LOCK (0), _UNLOCK (1) or _UNKNOWN (-1); unknown is taken as unlocked.
                (level.SessionFlags == WTS_SESSIONSTATE_LOCK as i32, level.SessionState == WTSDisconnected)
            });
        WTSFreeMemory(buffer.0 as *mut _);
        result
    }
}

unsafe extern "system" fn subclass(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
    _id: usize,
    _data: usize,
) -> LRESULT {
    match msg {
        WM_TIMER if wparam.0 == TIMER_ID => {
            later(None);
            return LRESULT(0);
        }
        WM_WTSSESSION_CHANGE => later(Some(wparam.0 as u32)),
        // At once, before the message is passed on: after a true WM_ENDSESSION returns, the process may end at any
        // moment (tao ends it itself). Nothing here waits; the answer is DefSubclassProc's, as before.
        WM_QUERYENDSESSION | WM_ENDSESSION => {
            if let (Some(app), Some(what)) = (APP.get(), SessionEnd::from_message(msg, wparam.0)) {
                // A bit mask: ENDSESSION_CLOSEAPP is Restart Manager's close request (an installation).
                let close_app = (lparam.0 as u32) & ENDSESSION_CLOSEAPP != 0;
                on_session_end(app, what, close_app, false);
            }
        }
        WM_ACTIVATE | WM_ACTIVATEAPP | WM_SIZE | WM_SHOWWINDOW | WM_POWERBROADCAST => later(None),
        WM_DESTROY => unsafe {
            let _ = KillTimer(Some(hwnd), TIMER_ID);
            let _ = windows::Win32::System::RemoteDesktop::WTSUnRegisterSessionNotification(hwnd);
            let _ = RemoveWindowSubclass(hwnd, Some(subclass), SUBCLASS_ID);
        },
        _ => {}
    }
    unsafe { DefSubclassProc(hwnd, msg, wparam, lparam) }
}

/// Looks again once the message that triggered it is handled (a window shown is visible only after `WM_SHOWWINDOW`).
fn later(session_event: Option<u32>) {
    let Some(app) = APP.get() else { return };
    let a = app.clone();
    let _ = app.run_on_main_thread(move || match session_event {
        Some(code) => on_session_event(&a, code, false),
        None => update(&a),
    });
}

/// A session event: Windows's, or a test run's (`test`: the session is the test's from now on).
pub fn on_session_event(app: &AppHandle, code: u32, test: bool) {
    let shell = app.state::<Shell>();
    let changed = shell.presence.with(|s| {
        if test {
            s.test_session = true;
        }
        let next = after_session_event(code, s.locked, s.disconnected);
        if let Some((locked, disconnected)) = next {
            s.locked = locked;
            s.disconnected = disconnected;
        }
        next.is_some()
    });
    if changed {
        shell.log.event("presence.session", json!({ "event": session_event_name(code), "test": test }));
    }
    update(app);
}

/// The session ends, or its end was called off: Windows's word (the window's messages; `close_app`: Restart Manager's
/// close request for an installation), or a test run's (`test`, the same handler). On the main thread. The WebView's
/// visibility is set and the word to the page is sent (ExecuteScript) at the first word; the page acts on both in its
/// own processes. At the end itself (`Ends`) this returns only when the page's moment, counted from the first word, is
/// over: after that the message is passed on and the process may end at once.
pub fn on_session_end(app: &AppHandle, what: SessionEnd, close_app: bool, test: bool) {
    let shell = app.state::<Shell>();
    // Read before the end hides the WebView: the restart comes back as the person left the window.
    let shown = app
        .get_webview_window(WINDOW)
        .is_some_and(|w| w.is_visible().unwrap_or(false) && !w.is_minimized().unwrap_or(false));
    shell.presence.with(|s| s.session_end(what));
    shell.log.event("presence.session-end", json!({ "what": what.name(), "test": test, "closeApp": close_app }));
    // A page in a call is told to leave it (ring.rs): when the session ends, and already at an installer's question (an
    // installation that closes the application goes on; a sign-out another program may still call off does not cut it).
    if what == SessionEnd::Ends || (what == SessionEnd::Query && close_app) {
        crate::ring::leaving(app, "session-end");
    }
    match what {
        SessionEnd::Query => crate::restart::on_close_request(app, close_app, shown),
        SessionEnd::CalledOff => crate::restart::on_called_off(app),
        SessionEnd::Ends => {}
    }
    update(app);
    if what == SessionEnd::Ends {
        let bound = shell.config.test_leave_grace_ms.unwrap_or(crate::ui::LEAVE_GRACE_MS);
        let since = shell.presence.with(|s| s.first_notice.map(|t| t.elapsed().as_millis() as u64)).unwrap_or(0);
        let wait = crate::ui::session_grace_ms(bound, since);
        if wait > 0 {
            std::thread::sleep(std::time::Duration::from_millis(wait));
        }
        shell.log.event("presence.session-grace", json!({ "waitedMs": wait, "sinceFirstMs": since, "test": test }));
    }
}

/// A test run stands for the foreground window (`Some`), or gives it back to Windows (`None`).
pub fn set_test_foreground(app: &AppHandle, foreground: Option<bool>) {
    app.state::<Shell>().presence.with(|s| s.test_foreground = foreground);
    update(app);
}

/// The application quits: the page is told it is not looked at and the WebView goes invisible, so the page stores
/// what it holds (ui::quit_app gives it a bounded moment).
pub fn leave(app: &AppHandle) {
    app.state::<Shell>().presence.with(|s| s.leaving = true);
    update(app);
}

/// Reads the facts, and when the decision changed, sets the WebView and tells the page. On the main thread.
pub fn update(app: &AppHandle) {
    let shell = app.state::<Shell>();
    let Some(window) = app.get_webview_window(WINDOW) else {
        return;
    };
    let Some(hwnd) = hwnd_of(&window) else { return };
    let (visible, minimized, foreground) = unsafe {
        let fg = GetForegroundWindow();
        let ours = !fg.is_invalid() && (fg == hwnd || GetAncestor(fg, GA_ROOTOWNER) == hwnd);
        (IsWindowVisible(hwnd).as_bool(), IsIconic(hwnd).as_bool(), ours)
    };
    // While the session is believed locked or disconnected (or its notifications are missing), it is read again: a
    // notification that never came cannot keep the page "not active".
    let reread = shell.presence.with(|s| !s.test_session && (s.locked || s.disconnected || !s.registered));
    let session = if reread { read_session() } else { None };
    let tray_start = shell.config.background;
    let Decision { facts, changed, tell, show } = shell.presence.with(|s| {
        if let Some((locked, disconnected)) = session {
            s.locked = locked;
            s.disconnected = disconnected;
        }
        s.decide(visible, minimized, foreground, tray_start)
    });
    if changed {
        shell.log.event(
            "presence",
            json!({ "active": active(&facts), "webviewVisible": webview_visible(&facts), "visible": facts.visible,
                    "minimized": facts.minimized, "foreground": facts.foreground, "locked": facts.locked,
                    "disconnected": facts.disconnected, "leaving": facts.leaving,
                    "sessionEnding": facts.session_ending }),
        );
    }
    if let Some(shown) = show {
        let a = app.clone();
        let result = window.with_webview(move |wv| unsafe {
            let ok = wv.controller().SetIsVisible(shown).is_ok();
            a.state::<Shell>().log.event("webview.visible", json!({ "visible": shown, "ok": ok }));
        });
        if let Err(e) = result {
            shell.log.event("webview.visible-failed", json!({ "error": e.to_string() }));
        }
    }
    if let Some((now_active, seq)) = tell {
        if shell.on_pinned_origin() {
            let _ = app.emit_to(WINDOW, EVENT, json!({ "active": now_active, "seq": seq }));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn shown() -> Facts {
        Facts { visible: true, foreground: true, ever_visible: true, ..Default::default() }
    }

    #[test]
    fn active_needs_every_fact() {
        assert!(active(&shown()));
        for f in [
            Facts { visible: false, ..shown() },
            Facts { minimized: true, ..shown() },
            Facts { foreground: false, ..shown() },
            Facts { locked: true, ..shown() },
            Facts { disconnected: true, ..shown() },
            Facts { leaving: true, ..shown() },
        ] {
            assert!(!active(&f), "{f:?}");
        }
    }

    #[test]
    fn the_webview_follows_the_window_once_it_was_shown() {
        // Before the first show: visible (the first paint shows the window), unless the run started for the tray.
        let fresh = Facts::default();
        assert!(webview_visible(&fresh));
        assert!(!webview_visible(&Facts { tray_start: true, ..fresh }));
        // Shown, then hidden to the tray or minimized: invisible; a window behind another stays visible.
        assert!(webview_visible(&Facts { foreground: false, ..shown() }));
        assert!(!webview_visible(&Facts { visible: false, ..shown() }));
        assert!(!webview_visible(&Facts { minimized: true, ..shown() }));
        // Quitting: invisible, whatever else holds (the page stores what it holds).
        assert!(!webview_visible(&Facts { leaving: true, ..fresh }));
    }

    #[test]
    fn session_events_set_lock_and_connection() {
        assert_eq!(after_session_event(WTS_SESSION_LOCK, false, false), Some((true, false)));
        assert_eq!(after_session_event(WTS_SESSION_UNLOCK, true, false), Some((false, false)));
        assert_eq!(after_session_event(WTS_REMOTE_DISCONNECT, true, false), Some((true, true)));
        // A remote session taken again (console disconnect, then remote connect): connected.
        assert_eq!(after_session_event(WTS_REMOTE_CONNECT, false, true), Some((false, false)));
        assert_eq!(after_session_event(WTS_CONSOLE_CONNECT, false, true), Some((false, false)));
        assert_eq!(after_session_event(5, true, true), None);
    }

    #[test]
    fn session_end_messages() {
        assert_eq!(SessionEnd::from_message(WM_QUERYENDSESSION, 0), Some(SessionEnd::Query));
        assert_eq!(SessionEnd::from_message(WM_ENDSESSION, 1), Some(SessionEnd::Ends));
        assert_eq!(SessionEnd::from_message(WM_ENDSESSION, 0), Some(SessionEnd::CalledOff));
        assert_eq!(SessionEnd::from_message(WM_SIZE, 1), None);
        for what in [SessionEnd::Query, SessionEnd::Ends, SessionEnd::CalledOff] {
            assert_eq!(SessionEnd::from_name(what.name()), Some(what));
        }
    }

    #[test]
    fn a_session_end_called_off_gives_the_page_back() {
        // The window shown and in front, as read on every look.
        let look = |s: &mut State| {
            let d = s.decide(true, false, true, false);
            (active(&d.facts), d.tell, d.show)
        };
        let mut s = State::default();
        assert_eq!(look(&mut s), (true, Some((true, 1)), Some(true)));
        // Windows asks, then says it ends: not active and invisible at the first word, nothing more at the second.
        s.session_end(SessionEnd::Query);
        assert_eq!(look(&mut s), (false, Some((false, 2)), Some(false)));
        s.session_end(SessionEnd::Ends);
        assert_eq!(look(&mut s), (false, None, None));
        // Called off: visible and active again, under a newer number.
        s.session_end(SessionEnd::CalledOff);
        assert_eq!(look(&mut s), (true, Some((true, 3)), Some(true)));
        // Asked and called off while the person quits: the quit stays.
        s.session_end(SessionEnd::Query);
        s.leaving = true;
        s.session_end(SessionEnd::CalledOff);
        assert_eq!(look(&mut s), (false, Some((false, 4)), Some(false)));
    }
}
