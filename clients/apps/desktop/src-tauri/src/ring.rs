//! A call on the desktop (bridge version 2; docs/m5-plan.md K7, K8, T14 (a), (c), (d), (e)): the ring of an incoming
//! call and the call this device is in.
//!
//! **Who rings** is decided by the shell, once, at the start of a ring (`desktop_ring`), and told to the page in the
//! answer: the page when the window is in front and active (presence.rs), or when Windows' notification cannot be raised
//! (notifications off for the application or by policy, or the call to Windows failed); otherwise the shell, which raises
//! Windows' incoming-call notification with its own looping sound and the page's two buttons. The decision does not
//! change while it rings and the two never ring together. When Windows says later that the notification was not shown,
//! or the person dismissed it, or it timed out, the page is told (`desktop://call`) and decides what follows: the ring's
//! remaining time belongs to the page and the server, never to Windows or the shell.
//!
//! **What a press does**: Answer, or a click on the notification's body (`open`), is the person's act: the window is
//! shown (`ui::ShowCause::PersonAct`) and the page is told. Decline tells the page and leaves the window where it is.
//! The shell never takes the foreground for a ring.
//!
//! **Several rings**: a ring is keyed by the call's id and numbered (`serial`); a notification's handlers carry both and
//! act only while their ring is the current one for that id. The page ends a ring with `desktop_ring_end` (answered here
//! or elsewhere, cancelled, time over): the ring is forgotten first, then its notification is withdrawn (also one that
//! no longer rings: dismissed or pressed, it may sit in the notification centre), so a late event of a withdrawn
//! notification reaches nobody. A second ring of the same id while the first is known raises nothing (the page cannot
//! make it ring twice) and answers who rings now: `shell` only while the shell's notification still rings, `page` once
//! it was not shown, dismissed or pressed (the page was told which), so a repeat never answers `shell` over a silence.
//! A new document forgets every ring and withdraws its notifications (the page that asked is gone; the next one rings
//! again if the call still rings), and so does quitting.
//!
//! **The call**: the page reports the call this device is in (`desktop_set_in_call`). With a call, the tray's Quit asks
//! once ("you are in a call; leave it and quit?") and quits only on yes; a second start's `--quit`, the updater's restart,
//! Windows' end of the session and an installer's close request cannot ask and keep the orderly leaving, in which the
//! page is told first (`desktop://call { action: "leave" }`) and then given its moment (`ui::LEAVE_GRACE_MS`). The
//! update's restart is held by the page's existing "work in hand" (`desktop_set_pending`), which the page sets for a call
//! too: nothing of the update rules depends on this module.
//!
//! Nothing the notification shows is the shell's own: every text comes from the page's request, and none of it is
//! logged (a caller's name is personal data). The log carries the call's id, kinds and decisions.

use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use serde::Serialize;
use serde_json::json;
use tauri::{AppHandle, Emitter, Manager};

use crate::shell::Shell;
use crate::ui::WINDOW;

/// Shell to page: `{ callId, action, reason? }`, on the pinned origin only (the ACL). `action`: `answer`, `open` (the
/// notification's body), `decline`, `dismissed` (`reason`: `user`, `timeout`, `hidden`, `other`), `not-shown`, `leave`
/// (`reason`: `quit`, `session-end`).
pub const CALL_EVENT: &str = "desktop://call";
/// The notifications of rings share this group (a withdrawal names tag and group).
pub const CALLS_GROUP: &str = "calls";

const MAX_TITLE: usize = 256;
const MAX_BODY: usize = 1024;
const MAX_BUTTON: usize = 64;
/// The longest ring the shell accepts (the server's ring lasts well under this).
const MAX_REMAINING_MS: u64 = 10 * 60_000;
/// Windows removes a ring's notification by itself this long after the ring's end (a shell that died leaves no ringing
/// notification behind); the page ends it before.
const EXPIRY_MARGIN_MS: u64 = 5_000;
/// Rings known at once; a page ends its rings, so this is only a bound.
const MAX_RINGS: usize = 16;

/// A call id the shell puts into a notification's arguments and tag: 1 to 64 ASCII letters, digits or dashes.
pub fn valid_call_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= 64 && id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
}

/// The arguments a button carries: `call=<id>&action=<answer|decline|open>` (the notification's own launch is `open`).
pub fn ring_arguments(call_id: &str, action: &str) -> String {
    format!("call={call_id}&action={action}")
}

/// The call id and action of a notification's arguments, if they are the shell's own.
pub fn parse_ring_arguments(args: &str) -> Option<(String, &'static str)> {
    let mut call = None;
    let mut action = None;
    for part in args.split('&') {
        match part.split_once('=') {
            Some(("call", v)) if valid_call_id(v) => call = Some(v.to_string()),
            Some(("action", "answer")) => action = Some("answer"),
            Some(("action", "decline")) => action = Some("decline"),
            Some(("action", "open")) => action = Some("open"),
            _ => return None,
        }
    }
    Some((call?, action?))
}

/// What the notification of one ring shows, all of it from the page (`clip`ped), and when Windows removes it.
#[derive(Debug, Clone)]
pub struct RingToast {
    pub call_id: String,
    pub title: String,
    pub body: String,
    pub answer: String,
    pub decline: String,
    /// When Windows removes the notification by itself (ms since the epoch).
    pub expires_at_ms: f64,
}

fn clip(s: &str, max: usize) -> String {
    s.chars().filter(|c| !c.is_control() || *c == '\n').take(max).collect()
}

fn xml_escape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&apos;"),
            c if c.is_control() && c != '\n' => {}
            c => out.push(c),
        }
    }
    out
}

/// The ring's notification (docs/spike-shell-media.md, 7): the call scenario (stays until a press or a dismissal), two
/// centred lines, Answer and Decline as foreground activations (an unpackaged application without a COM activator gets
/// only those, in process, while it runs), the looping call sound. The body may be empty.
pub fn ring_xml(t: &RingToast) -> String {
    let body = if t.body.is_empty() {
        String::new()
    } else {
        format!("<text hint-callScenarioCenterAlign=\"true\">{}</text>", xml_escape(&t.body))
    };
    format!(
        concat!(
            "<toast scenario=\"incomingCall\" useButtonStyle=\"true\" launch=\"{launch}\">",
            "<visual><binding template=\"ToastGeneric\">",
            "<text hint-callScenarioCenterAlign=\"true\">{title}</text>{body}",
            "</binding></visual>",
            "<actions>",
            "<action content=\"{answer}\" arguments=\"{a}\" activationType=\"foreground\" hint-buttonStyle=\"Success\"/>",
            "<action content=\"{decline}\" arguments=\"{d}\" activationType=\"foreground\" hint-buttonStyle=\"Critical\"/>",
            "</actions>",
            "<audio src=\"ms-winsoundevent:Notification.Looping.Call\" loop=\"true\"/>",
            "</toast>"
        ),
        launch = xml_escape(&ring_arguments(&t.call_id, "open")),
        title = xml_escape(&t.title),
        body = body,
        answer = xml_escape(&t.answer),
        decline = xml_escape(&t.decline),
        a = xml_escape(&ring_arguments(&t.call_id, "answer")),
        d = xml_escape(&ring_arguments(&t.call_id, "decline")),
    )
}

/// Who rings.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Owner {
    Shell,
    Page,
}

/// Why a notification could not be raised: a reason from a closed set and Windows' code, if any.
#[derive(Debug, Clone)]
pub struct RaiseFailure {
    pub reason: &'static str,
    pub hresult: Option<String>,
}

/// What Windows said about a raised notification (on a thread of its own).
#[derive(Debug, Clone)]
pub enum ToastEvent {
    /// A button or the body: the arguments the press carried.
    Activated(String),
    /// `user`, `timeout`, `hidden` (the application's own withdrawal or the expiry) or `other`.
    Dismissed(&'static str),
    /// Windows did not show it (its error code).
    NotShown(String),
}

pub type OnToastEvent = Arc<dyn Fn(ToastEvent) + Send + Sync>;

/// The decision at the start of a ring: the page when the window is in front and active, else the shell if Windows
/// takes the notification, else the page with the reason. `raise` is called only when the shell would ring.
pub fn decide(active: bool, raise: impl FnOnce() -> Result<(), RaiseFailure>) -> (Owner, &'static str) {
    if active {
        return (Owner::Page, "active");
    }
    match raise() {
        Ok(()) => (Owner::Shell, "raised"),
        Err(f) => (Owner::Page, f.reason),
    }
}

struct Entry {
    serial: u64,
    /// The decision at the start of the ring: `Shell` means a notification was raised (it may sit in the notification
    /// centre after a dismissal: it is withdrawn when the ring ends).
    owner: Owner,
    /// The shell's notification still rings (not pressed, dismissed, failed or withdrawn).
    live: bool,
}

impl Entry {
    /// Who rings now: the shell only while its notification still rings; once it was pressed, dismissed or not shown
    /// (the page was told which), nothing of the shell's rings and a repeat says so.
    fn rings_now(&self) -> Owner {
        if self.owner == Owner::Shell && self.live {
            Owner::Shell
        } else {
            Owner::Page
        }
    }
}

/// A ring the page ended or that was forgotten: whether its notification still rang, and whether one was raised at all
/// (then it is withdrawn, live or not).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct Gone {
    rang: bool,
    raised: bool,
}

#[derive(Default)]
struct State {
    rings: HashMap<String, Entry>,
    next: u64,
    /// The call this device is in, as the page reported it.
    in_call: Option<String>,
    /// The page was told to leave its call (once per call).
    leave_told: bool,
}

/// The rings and the call of one run (held by `Shell`).
#[derive(Default)]
pub struct Calls {
    state: Mutex<State>,
    /// The tray's question is open: a second Quit does not ask again.
    asking: AtomicBool,
}

impl Calls {
    fn with<T>(&self, f: impl FnOnce(&mut State) -> T) -> T {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        f(&mut s)
    }

    /// Who rings a call still known for `id`, now (`Entry::rings_now`).
    fn known(&self, id: &str) -> Option<Owner> {
        self.with(|s| s.rings.get(id).map(Entry::rings_now))
    }

    /// A new ring for `id`, ringing in the shell until said otherwise: its serial, and the id of an older ring that made
    /// room and whose raised notification is to be withdrawn. `None`: too many rings ring at once.
    fn add(&self, id: &str) -> Option<(u64, Option<String>)> {
        self.with(|s| {
            let mut evicted = None;
            if s.rings.len() >= MAX_RINGS {
                // The oldest ring that no longer rings makes room; a page that ends its rings never gets here.
                let oldest =
                    s.rings.iter().filter(|(_, e)| !e.live).min_by_key(|(_, e)| e.serial).map(|(k, _)| k.clone())?;
                if s.rings.remove(&oldest).is_some_and(|e| e.owner == Owner::Shell) {
                    evicted = Some(oldest);
                }
            }
            s.next += 1;
            let serial = s.next;
            s.rings.insert(id.to_string(), Entry { serial, owner: Owner::Shell, live: true });
            Some((serial, evicted))
        })
    }

    /// The ring `(id, serial)` turned out to be the page's (the notification was not raised).
    fn to_page(&self, id: &str, serial: u64) {
        self.with(|s| {
            if let Some(e) = s.rings.get_mut(id).filter(|e| e.serial == serial) {
                e.owner = Owner::Page;
                e.live = false;
            }
        })
    }

    /// The notification of `(id, serial)` stops ringing: true if it was the current ring's and still rang (its event
    /// goes to the page), false for a late event of a ring the page ended or another ring of the same id.
    fn stop(&self, id: &str, serial: u64) -> bool {
        self.with(|s| match s.rings.get_mut(id) {
            Some(e) if e.serial == serial && e.live => {
                e.live = false;
                true
            }
            _ => false,
        })
    }

    /// Forgets the ring of `id`.
    fn forget(&self, id: &str) -> Option<Gone> {
        self.with(|s| {
            s.rings.remove(id).map(|e| Gone { rang: e.rings_now() == Owner::Shell, raised: e.owner == Owner::Shell })
        })
    }

    /// Forgets every ring: the ids whose notification was raised (ringing or not: it may sit in the notification centre).
    fn forget_all(&self) -> Vec<String> {
        self.with(|s| s.rings.drain().filter(|(_, e)| e.owner == Owner::Shell).map(|(k, _)| k).collect())
    }

    /// The call this device is in, as the page reported it.
    pub fn in_call(&self) -> Option<String> {
        self.with(|s| s.in_call.clone())
    }

    fn set_in_call(&self, call: Option<String>) -> bool {
        self.with(|s| {
            let changed = s.in_call != call;
            if changed {
                s.leave_told = false;
            }
            s.in_call = call;
            changed
        })
    }

    /// The call to tell the page to leave, once.
    fn leave_once(&self) -> Option<String> {
        self.with(|s| {
            if s.leave_told {
                return None;
            }
            let call = s.in_call.clone()?;
            s.leave_told = true;
            Some(call)
        })
    }
}

/// A page's ring request, as checked.
pub struct Request {
    pub toast: RingToast,
    pub video: bool,
    pub remaining_ms: u64,
}

/// Checks a page's request: the reason it is refused, or the request with its texts clipped.
pub fn request(
    call_id: String,
    title: &str,
    body: &str,
    answer: &str,
    decline: &str,
    video: bool,
    remaining_ms: u64,
) -> Result<Request, &'static str> {
    if !valid_call_id(&call_id) {
        return Err("callId");
    }
    let (title, answer, decline) = (clip(title, MAX_TITLE), clip(answer, MAX_BUTTON), clip(decline, MAX_BUTTON));
    if title.trim().is_empty() || answer.trim().is_empty() || decline.trim().is_empty() {
        return Err("text");
    }
    if remaining_ms == 0 || remaining_ms > MAX_REMAINING_MS {
        return Err("remainingMs");
    }
    let expires_at_ms = crate::log::now_ms() + (remaining_ms + EXPIRY_MARGIN_MS) as f64;
    Ok(Request {
        toast: RingToast { call_id, title, body: clip(body, MAX_BODY), answer, decline, expires_at_ms },
        video,
        remaining_ms,
    })
}

/// The answer to a ring request.
#[derive(Debug, Serialize)]
pub struct Answer {
    pub owner: Owner,
    /// `active`, `raised`, `repeat` (this call is known: `shell` only while its notification still rings), or why Windows
    /// will not show it
    /// (`failed`, `disabled-for-application`, `disabled-for-user`, `disabled-by-group-policy`, `disabled-by-manifest`,
    /// `unknown`), or `busy` (too many rings at once).
    pub reason: &'static str,
}

/// Starts a ring: decides who rings, once.
pub fn start(app: &AppHandle, req: Request) -> Answer {
    let shell = app.state::<Shell>();
    let id = req.toast.call_id.clone();
    if let Some(owner) = shell.calls.known(&id) {
        shell.log.event("ring.repeat", json!({ "callId": id, "owner": owner }));
        return Answer { owner, reason: "repeat" };
    }
    // The window as it is now, not as the last look found it (the look runs on the main thread, as this command).
    crate::presence::update(app);
    let active = shell.presence.is_active();
    // Known (as the shell's) before the notification exists: an event Windows sends at once finds its ring. A ring the
    // page takes is known too, so that a repeat answers the same decision.
    let (owner, reason) = match shell.calls.add(&id) {
        None => (Owner::Page, "busy"),
        Some((serial, evicted)) => {
            if let Some(old) = evicted {
                shell.ringer.withdraw(&old);
            }
            let decision = decide(active, || {
                let a = app.clone();
                let event_id = id.clone();
                let on_event: OnToastEvent = Arc::new(move |event| on_toast_event(&a, &event_id, serial, event));
                shell.ringer.raise(&req.toast, on_event)
            });
            if decision.0 == Owner::Page {
                shell.calls.to_page(&id, serial);
            }
            decision
        }
    };
    shell.log.event(
        "ring.decided",
        json!({ "callId": id, "owner": owner, "reason": reason, "video": req.video, "remainingMs": req.remaining_ms }),
    );
    Answer { owner, reason }
}

/// The page ends a ring (`reason`: why, for the log only): forgotten, then its notification withdrawn, whether it still
/// rang or not (one dismissed or pressed may sit in the notification centre with live buttons; a removal of nothing is
/// harmless). Whether the shell's notification still rang.
pub fn end(app: &AppHandle, id: &str, reason: &str) -> bool {
    let shell = app.state::<Shell>();
    let known = shell.calls.forget(id);
    let rang = known.is_some_and(|g| g.rang);
    if known.is_some_and(|g| g.raised) {
        shell.ringer.withdraw(id);
    }
    shell.log.event("ring.ended", json!({ "callId": id, "known": known.is_some(), "rang": rang, "reason": reason }));
    rang
}

/// Every raised ring's notification is withdrawn, ringing or not (a new document, quitting).
fn withdraw_all(app: &AppHandle, why: &str) {
    let shell = app.state::<Shell>();
    let ids = shell.calls.forget_all();
    for id in &ids {
        shell.ringer.withdraw(id);
    }
    if !ids.is_empty() {
        shell.log.event("ring.withdrawn-all", json!({ "count": ids.len(), "why": why }));
    }
}

/// What Windows said about the notification of ring `(id, serial)`.
fn on_toast_event(app: &AppHandle, id: &str, serial: u64, event: ToastEvent) {
    let shell = app.state::<Shell>();
    let (action, reason, show) = match &event {
        ToastEvent::Activated(arguments) => {
            let parsed = parse_ring_arguments(arguments);
            let action = match &parsed {
                Some((call, action)) if call == id => *action,
                _ => "unknown",
            };
            shell.log.event("ring.action", json!({ "action": action, "callId": id, "arguments": arguments }));
            (action, None, matches!(action, "answer" | "open"))
        }
        ToastEvent::Dismissed(why) => {
            shell.log.event("ring.dismissed", json!({ "callId": id, "reason": why }));
            ("dismissed", Some(*why), false)
        }
        ToastEvent::NotShown(hresult) => {
            shell.log.event("ring.not-shown", json!({ "callId": id, "hresult": hresult }));
            ("not-shown", None, false)
        }
    };
    if action == "unknown" {
        return;
    }
    // Answer and the body are the person's act: the window comes up whatever became of the ring since.
    if show {
        let a = app.clone();
        let _ = app.run_on_main_thread(move || crate::ui::show_window(&a, crate::ui::ShowCause::PersonAct));
    }
    if !shell.calls.stop(id, serial) {
        shell.log.event("ring.event-stale", json!({ "callId": id, "action": action }));
        return;
    }
    tell(app, json!({ "callId": id, "action": action, "reason": reason }));
}

fn tell(app: &AppHandle, payload: serde_json::Value) {
    let shell = app.state::<Shell>();
    if shell.on_pinned_origin() {
        let _ = app.emit_to(WINDOW, CALL_EVENT, payload);
    } else {
        shell.log.event("call.event-dropped", json!({ "reason": "origin" }));
    }
}

/// The page reports the call this device is in (`None`: none).
pub fn set_in_call(app: &AppHandle, call: Option<String>) {
    let shell = app.state::<Shell>();
    let in_call = call.is_some();
    if shell.calls.set_in_call(call) {
        shell.log.event("call.in-call", json!({ "inCall": in_call }));
    }
}

/// A new document in the window: the page that asked is gone. Its rings are withdrawn and its call forgotten; the next
/// page reports its own.
pub fn document_gone(app: &AppHandle) {
    withdraw_all(app, "document");
    app.state::<Shell>().calls.set_in_call(None);
}

/// The application leaves without a question (the orderly quit, Windows' end of the session, an installer's close):
/// the page is told to leave its call before its moment starts, and no ring's notification stays behind.
pub fn leaving(app: &AppHandle, reason: &'static str) {
    withdraw_all(app, reason);
    let shell = app.state::<Shell>();
    if let Some(call) = shell.calls.leave_once() {
        shell.log.event("call.leave-told", json!({ "reason": reason }));
        tell(app, json!({ "callId": call, "action": "leave", "reason": reason }));
    }
}

/// The tray's Quit: with a call, asked once, and the application quits only on yes; without one, at once. The question
/// blocks its own thread, never the UI thread.
pub fn tray_quit(app: &AppHandle) {
    let shell = app.state::<Shell>();
    if shell.calls.in_call().is_none() {
        crate::ui::quit_app(app);
        return;
    }
    if shell.calls.asking.swap(true, Ordering::Relaxed) {
        shell.log.event("quit.question-open", json!({}));
        return;
    }
    let owner = app
        .get_webview_window(WINDOW)
        .filter(|w| w.is_visible().unwrap_or(false))
        .and_then(|w| w.hwnd().ok())
        .map(|h| h.0 as isize);
    shell.log.event("quit.asked", json!({}));
    let a = app.clone();
    std::thread::spawn(move || {
        let shell = a.state::<Shell>();
        let yes = ask_quit(&a, owner);
        shell.calls.asking.store(false, Ordering::Relaxed);
        shell.log.event("quit.answered", json!({ "leave": yes }));
        if yes {
            let b = a.clone();
            let _ = a.run_on_main_thread(move || crate::ui::quit_app(&b));
        }
    });
}

fn ask_quit(app: &AppHandle, owner: Option<isize>) -> bool {
    let shell = app.state::<Shell>();
    #[cfg(feature = "test-run")]
    if shell.config.test {
        // A test run never shows the question: the answer a launch gave (`--test-quit-answer`), recorded.
        let answer = TEST_QUIT_ANSWER.load(Ordering::Relaxed);
        shell.log.event("seam.prompt", json!({ "question": "quit-in-call", "answer": answer }));
        return answer;
    }
    let s = shell.strings;
    shell.prompter.ask(owner, s.quit_in_call_title, s.quit_in_call_body)
}

/// The tray question's recorded answer in a test run: `--test-quit-answer yes|no` (first or second launch).
#[cfg(feature = "test-run")]
pub static TEST_QUIT_ANSWER: AtomicBool = AtomicBool::new(false);

/// The CI probe's ring, raised by a second launch without a page (`--test-ring <call id>`, test build only): the same
/// path as the page's request, with the probe's own fixed English texts (no person's name).
#[cfg(feature = "test-run")]
pub fn test_ring(app: &AppHandle, call_id: &str) {
    const RING_MS: u64 = 60_000;
    match request(
        call_id.to_string(),
        "Yanki probe",
        "Incoming call (probe)",
        PROBE_ANSWER,
        PROBE_DECLINE,
        false,
        RING_MS,
    ) {
        Ok(req) => {
            start(app, req);
        }
        Err(reason) => app.state::<Shell>().log.event("ring.refused", json!({ "reason": reason })),
    }
}

/// The button names the CI probe presses through UI Automation.
#[cfg(feature = "test-run")]
pub const PROBE_ANSWER: &str = "Probe Answer";
#[cfg(feature = "test-run")]
pub const PROBE_DECLINE: &str = "Probe Decline";

#[cfg(test)]
mod tests {
    use super::*;

    fn toast(id: &str) -> RingToast {
        request(id.into(), "Ayşe <Yılmaz> & co", "Görüntülü arama", "Yanıtla", "Reddet", true, 45_000).unwrap().toast
    }

    #[test]
    fn the_ring_notification_carries_the_page_s_texts_and_two_foreground_buttons() {
        let id = "0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
        let xml = ring_xml(&toast(id));
        assert!(xml.starts_with("<toast scenario=\"incomingCall\""));
        assert!(xml.contains("Ayşe &lt;Yılmaz&gt; &amp; co") && xml.contains("Görüntülü arama"));
        assert!(xml.contains("content=\"Yanıtla\"") && xml.contains("content=\"Reddet\""));
        assert!(xml.contains(&format!("arguments=\"call={id}&amp;action=answer\"")));
        assert!(xml.contains(&format!("launch=\"call={id}&amp;action=open\"")));
        assert_eq!(xml.matches("activationType=\"foreground\"").count(), 2);
        assert!(xml.contains("Notification.Looping.Call") && xml.contains("loop=\"true\""));
        // An empty body is no empty line.
        let mut t = toast(id);
        t.body.clear();
        assert_eq!(ring_xml(&t).matches("<text").count(), 1);
    }

    #[test]
    fn a_press_s_arguments_name_one_call_and_one_action() {
        let id = "0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
        assert_eq!(parse_ring_arguments(&ring_arguments(id, "decline")), Some((id.to_string(), "decline")));
        assert!(parse_ring_arguments("call=x&action=answer&more=1").is_none());
        assert!(parse_ring_arguments("call=a b&action=answer").is_none());
        assert!(parse_ring_arguments("call=x&action=hangup").is_none());
        assert!(!valid_call_id("a&action=answer") && !valid_call_id("") && !valid_call_id(&"a".repeat(65)));
    }

    #[test]
    fn a_request_is_checked_and_its_texts_clipped() {
        let ok = |t: &str, a: &str, ms: u64| request("c-1".into(), t, "", a, "Reddet", false, ms);
        assert_eq!(ok("", "Yanıtla", 1000).err(), Some("text"));
        assert_eq!(ok("Ali", " ", 1000).err(), Some("text"));
        assert_eq!(ok("Ali", "Yanıtla", 0).err(), Some("remainingMs"));
        assert_eq!(ok("Ali", "Yanıtla", MAX_REMAINING_MS + 1).err(), Some("remainingMs"));
        assert_eq!(request("a&b".into(), "Ali", "", "Y", "R", false, 1000).err(), Some("callId"));
        let r = ok(&"x".repeat(1000), &"y\u{7}".repeat(100), 1000).unwrap();
        assert_eq!(r.toast.title.chars().count(), MAX_TITLE);
        assert_eq!(r.toast.answer, "y".repeat(MAX_BUTTON));
    }

    #[test]
    fn the_page_rings_when_the_window_is_active_or_the_notification_cannot_be_raised() {
        let mut raised = false;
        assert_eq!(decide(true, || panic!("no notification for an active window")), (Owner::Page, "active"));
        assert_eq!(
            decide(false, || {
                raised = true;
                Ok(())
            }),
            (Owner::Shell, "raised")
        );
        assert!(raised);
        let fail = |reason| move || Err(RaiseFailure { reason, hresult: None });
        assert_eq!(decide(false, fail("failed")), (Owner::Page, "failed"));
        assert_eq!(decide(false, fail("disabled-for-user")), (Owner::Page, "disabled-for-user"));
    }

    #[test]
    fn a_late_event_of_an_ended_ring_reaches_nobody() {
        let calls = Calls::default();
        let add = |id: &str| calls.add(id).unwrap().0;
        let first = add("c-1");
        assert_eq!(calls.known("c-1"), Some(Owner::Shell));
        // Answered elsewhere: forgotten, then withdrawn; Windows' late "hidden" finds no current ring.
        assert_eq!(calls.forget("c-1"), Some(Gone { rang: true, raised: true }));
        assert!(!calls.stop("c-1", first));
        // The same call rung again: the first ring's late event does not stop the second.
        let second = add("c-1");
        assert!(!calls.stop("c-1", first));
        assert!(calls.stop("c-1", second));
        assert!(!calls.stop("c-1", second), "one event per ring");
        // Two calls apart: ending one leaves the other ringing.
        let other = add("c-2");
        calls.forget("c-1");
        assert!(calls.stop("c-2", other));
        // A ring that went to the page has no notification to withdraw.
        let third = add("c-3");
        calls.to_page("c-3", third);
        assert_eq!(calls.known("c-3"), Some(Owner::Page));
        assert_eq!(calls.forget("c-3"), Some(Gone { rang: false, raised: false }));
    }

    #[test]
    fn a_notification_that_stopped_ringing_hands_a_repeat_to_the_page_and_is_still_withdrawn() {
        let calls = Calls::default();
        // Windows did not show it (or the person dismissed it): nothing of the shell's rings, so a repeat (a page that
        // reads its ringing calls again) is told to ring itself, never "shell" over a silence.
        let serial = calls.add("c-1").unwrap().0;
        assert!(calls.stop("c-1", serial));
        assert_eq!(calls.known("c-1"), Some(Owner::Page));
        // The page ends it: the raised notification is withdrawn although it no longer rang (it may sit in the
        // notification centre with live buttons), and so is every raised one on leaving.
        assert_eq!(calls.forget("c-1"), Some(Gone { rang: false, raised: true }));
        let serial = calls.add("c-2").unwrap().0;
        calls.stop("c-2", serial);
        let page = calls.add("c-3").unwrap().0;
        calls.to_page("c-3", page);
        calls.add("c-4").unwrap();
        let mut raised = calls.forget_all();
        raised.sort();
        assert_eq!(raised, ["c-2", "c-4"]);
    }

    #[test]
    fn rings_are_bounded_by_the_ones_that_still_ring() {
        let calls = Calls::default();
        for i in 0..MAX_RINGS {
            calls.add(&format!("c-{i}")).unwrap();
        }
        assert!(calls.add("c-x").is_none(), "every ring still rings");
        let s = calls.with(|s| s.rings["c-3"].serial);
        calls.stop("c-3", s);
        // The ring that made room had a notification: it is withdrawn.
        assert_eq!(calls.add("c-x").map(|a| a.1), Some(Some("c-3".to_string())));
        assert!(calls.known("c-3").is_none());
    }

    #[test]
    fn the_page_is_told_to_leave_once_per_call() {
        let calls = Calls::default();
        assert_eq!(calls.leave_once(), None);
        calls.set_in_call(Some("c-1".into()));
        assert_eq!(calls.leave_once().as_deref(), Some("c-1"));
        assert_eq!(calls.leave_once(), None);
        calls.set_in_call(Some("c-2".into()));
        assert_eq!(calls.leave_once().as_deref(), Some("c-2"));
    }
}
