//! What the shell does to the desktop, behind seams: native notifications, the system browser, Explorer, a yes/no
//! question. A test run records each call in the log instead (no toast, no browser, no dialog on the owner's
//! machine); the real implementations are exercised in the laboratory.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use serde_json::json;
use url::Url;

use crate::log::Log;
use crate::ring::{OnToastEvent, RaiseFailure, RingToast};

/// The application user model id: the process sets it, and the Start menu shortcut the MSI writes must carry the
/// same one, or Windows shows no toast for an unpackaged application.
pub const AUMID: &str = "Yanki.Desktop";

/// Which notifications a removal reaches.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Group {
    Messages,
    Downloads,
}

impl Group {
    fn name(self) -> &'static str {
        match self {
            Group::Messages => "messages",
            Group::Downloads => "downloads",
        }
    }
}

#[derive(Debug, Clone)]
pub struct Notice {
    pub group: Group,
    /// A newer notice with the same tag replaces the older one.
    pub tag: String,
    pub title: String,
    pub body: String,
}

/// Called when the user clicks a notice.
pub type OnActivate = Arc<dyn Fn() + Send + Sync>;

pub trait Notifier: Send + Sync {
    fn show(&self, notice: Notice, on_activate: OnActivate);
    fn clear(&self, group: Group);
}

pub trait Opener: Send + Sync {
    /// Opens an http(s) or mailto address in the user's default program.
    fn open_url(&self, url: &Url);
    /// Shows a saved file in Explorer.
    fn reveal(&self, path: &Path);
}

pub trait Prompter: Send + Sync {
    /// Asks a yes/no question; blocks the calling thread (never the UI thread).
    fn ask(&self, owner: Option<isize>, title: &str, body: &str) -> bool;
}

/// The ring of an incoming call (ring.rs): Windows' incoming-call notification, or a test run's record of it.
pub trait Ringer: Send + Sync {
    /// Raises the ring's notification; what Windows says about it later goes to `on_event` (on a thread of Windows').
    /// An error: Windows will not or could not show it, and the page rings instead.
    fn raise(&self, toast: &RingToast, on_event: OnToastEvent) -> Result<(), RaiseFailure>;
    /// Takes the ring's notification away (tag and group, `History.RemoveGroupedTagWithId`).
    fn withdraw(&self, call_id: &str);
}

/// Whether the shell may hand `url` to the system: http, https or mailto, nothing else.
pub fn is_external_address(url: &Url) -> bool {
    match url.scheme() {
        "https" | "http" => url.host().is_some() && url.username().is_empty() && url.password().is_none(),
        "mailto" => true,
        _ => false,
    }
}

// ---- test run: recorded --------------------------------------------------------------------------------------------

pub struct Recorded {
    pub log: Arc<Log>,
    pub answer: Option<bool>,
}

impl Notifier for Recorded {
    fn show(&self, notice: Notice, _on_activate: OnActivate) {
        self.log.event(
            "seam.notify",
            json!({ "group": notice.group.name(), "tag": notice.tag, "titleChars": notice.title.chars().count(),
                    "bodyChars": notice.body.chars().count() }),
        );
    }
    fn clear(&self, group: Group) {
        self.log.event("seam.notify-clear", json!({ "group": group.name() }));
    }
}

impl Opener for Recorded {
    fn open_url(&self, url: &Url) {
        self.log.event("seam.open-url", json!({ "url": url.as_str() }));
    }
    fn reveal(&self, path: &Path) {
        self.log.event("seam.reveal", json!({ "path": path }));
    }
}

impl Prompter for Recorded {
    fn ask(&self, _owner: Option<isize>, _title: &str, _body: &str) -> bool {
        let answer = self.answer.unwrap_or(false);
        self.log.event("seam.prompt", json!({ "answer": answer }));
        answer
    }
}

/// A test run's ring (test build only): the notification is recorded in the log, with its XML (the page's texts: a test
/// run's log is the harness's, in its scratch folder); a second launch stands for Windows: a press
/// (`--test-toast-activate <arguments>`), a dismissal (`--test-toast-dismiss <call id>:<user|timeout|hidden>`) or a
/// notification Windows did not show (`--test-toast-not-shown <call id>`). `--test-toast-fail` makes every raise fail,
/// as Windows' `Show` does in a session without the notification platform (the CI probe, 2026-12-14).
#[cfg(feature = "test-run")]
pub struct RecordedRinger {
    pub log: Arc<Log>,
    pub fail: bool,
    /// Each ring's handler, and whether it was withdrawn: a withdrawn notification's handler is kept, as Windows may
    /// still send its last word (`ApplicationHidden`) after the withdrawal.
    rings: Mutex<HashMap<String, (OnToastEvent, bool)>>,
}

#[cfg(feature = "test-run")]
impl RecordedRinger {
    pub fn new(log: Arc<Log>, fail: bool) -> Self {
        RecordedRinger { log, fail, rings: Mutex::new(HashMap::new()) }
    }

    /// What Windows would send for the recorded ring of `call_id`; false when it never had one.
    pub fn simulate(&self, call_id: &str, event: crate::ring::ToastEvent) -> bool {
        let handler = self.rings.lock().ok().and_then(|m| m.get(call_id).cloned());
        self.log.event(
            "seam.ring-simulated",
            json!({ "tag": call_id, "present": handler.is_some(), "withdrawn": handler.as_ref().map(|h| h.1) }),
        );
        match handler {
            Some((h, _)) => {
                h(event);
                true
            }
            None => false,
        }
    }
}

#[cfg(feature = "test-run")]
impl Ringer for RecordedRinger {
    fn raise(&self, toast: &RingToast, on_event: OnToastEvent) -> Result<(), RaiseFailure> {
        if self.fail {
            self.log.event("seam.ring-failed", json!({ "tag": toast.call_id }));
            return Err(RaiseFailure { reason: "failed", hresult: Some("test".into()) });
        }
        let xml = crate::ring::ring_xml(toast);
        self.log.event_with(
            "seam.ring",
            json!({ "tag": toast.call_id, "group": crate::ring::CALLS_GROUP, "buttons": xml.matches("<action ").count(),
                    "expiresInMs": (toast.expires_at_ms - crate::log::now_ms()).round() }),
            || json!({ "xml": xml }),
        );
        if let Ok(mut m) = self.rings.lock() {
            m.insert(toast.call_id.clone(), (on_event, false));
        }
        Ok(())
    }

    fn withdraw(&self, call_id: &str) {
        let present = self
            .rings
            .lock()
            .map(|mut m| m.get_mut(call_id).map(|r| !std::mem::replace(&mut r.1, true)).unwrap_or(false))
            .unwrap_or(false);
        self.log.event("seam.ring-withdraw", json!({ "tag": call_id, "present": present }));
    }
}

// ---- the real desktop ----------------------------------------------------------------------------------------------

/// Windows' incoming-call notification (docs/spike-shell-media.md, 7): `ToastNotifier.Setting` first (a notification
/// the application, the person or a policy turned off is not raised: the page rings), then `Show`; `Activated`,
/// `Dismissed` and `Failed` go to the ring. The notifications are kept while they may ring, so their handlers live.
pub struct DesktopRinger {
    pub log: Arc<Log>,
    toasts: Mutex<HashMap<String, windows::UI::Notifications::ToastNotification>>,
}

impl DesktopRinger {
    pub fn new(log: Arc<Log>) -> Self {
        DesktopRinger { log, toasts: Mutex::new(HashMap::new()) }
    }
}

/// The notifier's own word on whether Windows will show a notification at all.
fn setting_name(notifier: &windows::UI::Notifications::ToastNotifier) -> &'static str {
    use windows::UI::Notifications::NotificationSetting;
    match notifier.Setting() {
        Ok(NotificationSetting::Enabled) => "enabled",
        Ok(NotificationSetting::DisabledForApplication) => "disabled-for-application",
        Ok(NotificationSetting::DisabledForUser) => "disabled-for-user",
        Ok(NotificationSetting::DisabledByGroupPolicy) => "disabled-by-group-policy",
        Ok(NotificationSetting::DisabledByManifest) => "disabled-by-manifest",
        Ok(_) | Err(_) => "unknown",
    }
}

fn hresult(e: &windows::core::Error) -> String {
    format!("{:#x}", e.code().0)
}

/// Builds and shows the notification; `Err` with the reason when Windows will not or could not.
fn raise_ring(
    toast: &RingToast,
    on_event: OnToastEvent,
    log: &Log,
) -> Result<windows::UI::Notifications::ToastNotification, RaiseFailure> {
    use windows::core::{Interface, HSTRING};
    use windows::Data::Xml::Dom::XmlDocument;
    use windows::Foundation::{DateTime, IReference, PropertyValue, TypedEventHandler};
    use windows::UI::Notifications::{
        ToastActivatedEventArgs, ToastDismissalReason, ToastDismissedEventArgs, ToastFailedEventArgs,
        ToastNotification, ToastNotificationManager,
    };
    let failed = |e: windows::core::Error| RaiseFailure { reason: "failed", hresult: Some(hresult(&e)) };

    let notifier = ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(AUMID)).map_err(failed)?;
    let setting = setting_name(&notifier);
    log.event("ring.setting", json!({ "setting": setting }));
    if setting != "enabled" {
        return Err(RaiseFailure { reason: setting, hresult: None });
    }
    let doc = XmlDocument::new().map_err(failed)?;
    doc.LoadXml(&HSTRING::from(crate::ring::ring_xml(toast))).map_err(failed)?;
    let notification = ToastNotification::CreateToastNotification(&doc).map_err(failed)?;
    notification.SetTag(&HSTRING::from(toast.call_id.as_str())).map_err(failed)?;
    notification.SetGroup(&HSTRING::from(crate::ring::CALLS_GROUP)).map_err(failed)?;
    // Windows removes it by itself after the ring's end (a shell that died leaves no ringing notification).
    let ticks = (toast.expires_at_ms as i64) * 10_000 + 116_444_736_000_000_000;
    let expiry: IReference<DateTime> =
        PropertyValue::CreateDateTime(DateTime { UniversalTime: ticks }).and_then(|v| v.cast()).map_err(failed)?;
    notification.SetExpirationTime(&expiry).map_err(failed)?;

    let on = on_event.clone();
    notification
        .Activated(&TypedEventHandler::new(move |_, args: windows::core::Ref<windows::core::IInspectable>| {
            let arguments = args
                .as_ref()
                .and_then(|a| a.cast::<ToastActivatedEventArgs>().ok())
                .and_then(|a| a.Arguments().ok())
                .map(|h| h.to_string())
                .unwrap_or_default();
            on(crate::ring::ToastEvent::Activated(arguments));
            Ok(())
        }))
        .map_err(failed)?;
    let on = on_event.clone();
    notification
        .Dismissed(&TypedEventHandler::new(move |_, args: windows::core::Ref<ToastDismissedEventArgs>| {
            let reason = match args.as_ref().and_then(|a| a.Reason().ok()) {
                Some(ToastDismissalReason::UserCanceled) => "user",
                Some(ToastDismissalReason::TimedOut) => "timeout",
                Some(ToastDismissalReason::ApplicationHidden) => "hidden",
                _ => "other",
            };
            on(crate::ring::ToastEvent::Dismissed(reason));
            Ok(())
        }))
        .map_err(failed)?;
    let on = on_event;
    notification
        .Failed(&TypedEventHandler::new(move |_, args: windows::core::Ref<ToastFailedEventArgs>| {
            let code =
                args.as_ref().and_then(|a| a.ErrorCode().ok()).map(|e| format!("{:#x}", e.0)).unwrap_or_default();
            on(crate::ring::ToastEvent::NotShown(code));
            Ok(())
        }))
        .map_err(failed)?;
    notifier.Show(&notification).map_err(failed)?;
    Ok(notification)
}

impl Ringer for DesktopRinger {
    fn raise(&self, toast: &RingToast, on_event: OnToastEvent) -> Result<(), RaiseFailure> {
        match raise_ring(toast, on_event, &self.log) {
            Ok(notification) => {
                self.log.event("ring.shown", json!({ "tag": toast.call_id }));
                if let Ok(mut map) = self.toasts.lock() {
                    // Rings end and are withdrawn; this bounds a page that never ends them.
                    if map.len() > 32 {
                        map.clear();
                    }
                    map.insert(toast.call_id.clone(), notification);
                }
                Ok(())
            }
            Err(f) => {
                self.log.event("ring.failed", json!({ "reason": f.reason, "hresult": f.hresult }));
                Err(f)
            }
        }
    }

    fn withdraw(&self, call_id: &str) {
        use windows::core::HSTRING;
        use windows::UI::Notifications::ToastNotificationManager;
        let present = self.toasts.lock().map(|mut m| m.remove(call_id).is_some()).unwrap_or(false);
        // Not `ToastNotifier.Hide`: reported to hang for minutes (docs/spike-shell-media.md, "Gerçeğini yazacak").
        let result = ToastNotificationManager::History().and_then(|h| {
            h.RemoveGroupedTagWithId(
                &HSTRING::from(call_id),
                &HSTRING::from(crate::ring::CALLS_GROUP),
                &HSTRING::from(AUMID),
            )
        });
        self.log.event(
            "ring.withdrawn",
            json!({ "tag": call_id, "present": present, "ok": result.is_ok(), "hresult": result.err().map(|e| hresult(&e)) }),
        );
    }
}

pub struct Desktop {
    pub log: Arc<Log>,
    /// Toasts still on screen, kept so their click handler lives as long as they do.
    toasts: Mutex<HashMap<String, windows::UI::Notifications::ToastNotification>>,
}

impl Desktop {
    pub fn new(log: Arc<Log>) -> Self {
        Desktop { log, toasts: Mutex::new(HashMap::new()) }
    }
}

fn xml_escape(s: &str) -> String {
    s.chars()
        .filter(|c| !c.is_control() || *c == '\n')
        .map(|c| match c {
            '&' => "&amp;".to_string(),
            '<' => "&lt;".to_string(),
            '>' => "&gt;".to_string(),
            '"' => "&quot;".to_string(),
            '\'' => "&apos;".to_string(),
            c => c.to_string(),
        })
        .collect()
}

fn show_toast(
    notice: &Notice,
    on_activate: OnActivate,
) -> windows::core::Result<windows::UI::Notifications::ToastNotification> {
    use windows::core::HSTRING;
    use windows::Data::Xml::Dom::XmlDocument;
    use windows::Foundation::TypedEventHandler;
    use windows::UI::Notifications::{ToastNotification, ToastNotificationManager};

    let xml = format!(
        "<toast><visual><binding template=\"ToastGeneric\"><text>{}</text><text>{}</text></binding></visual></toast>",
        xml_escape(&notice.title),
        xml_escape(&notice.body)
    );
    let doc = XmlDocument::new()?;
    doc.LoadXml(&HSTRING::from(xml))?;
    let toast = ToastNotification::CreateToastNotification(&doc)?;
    toast.SetTag(&HSTRING::from(notice.tag.as_str()))?;
    toast.SetGroup(&HSTRING::from(notice.group.name()))?;
    toast.Activated(&TypedEventHandler::new(move |_, _| {
        on_activate();
        Ok(())
    }))?;
    ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(AUMID))?.Show(&toast)?;
    Ok(toast)
}

impl Notifier for Desktop {
    fn show(&self, notice: Notice, on_activate: OnActivate) {
        match show_toast(&notice, on_activate) {
            Ok(toast) => {
                if let Ok(mut map) = self.toasts.lock() {
                    if map.len() > 64 {
                        map.clear();
                    }
                    map.insert(format!("{}/{}", notice.group.name(), notice.tag), toast);
                }
            }
            Err(e) => self.log.event("notify.failed", json!({ "hresult": format!("{:#x}", e.code().0) })),
        }
    }

    fn clear(&self, group: Group) {
        use windows::core::HSTRING;
        use windows::UI::Notifications::ToastNotificationManager;
        let result = ToastNotificationManager::History()
            .and_then(|h| h.RemoveGroupWithId(&HSTRING::from(group.name()), &HSTRING::from(AUMID)));
        if let Ok(mut map) = self.toasts.lock() {
            map.retain(|k, _| !k.starts_with(&format!("{}/", group.name())));
        }
        if let Err(e) = result {
            self.log.event("notify.clear-failed", json!({ "hresult": format!("{:#x}", e.code().0) }));
        }
    }
}

fn shell_execute(file: &str, params: Option<&str>) -> bool {
    use windows::core::{HSTRING, PCWSTR};
    use windows::Win32::UI::Shell::ShellExecuteW;
    use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
    let params = params.map(HSTRING::from);
    let result = unsafe {
        ShellExecuteW(
            None,
            &HSTRING::from("open"),
            &HSTRING::from(file),
            params.as_ref().map_or(PCWSTR::null(), |p| PCWSTR(p.as_ptr())),
            PCWSTR::null(),
            SW_SHOWNORMAL,
        )
    };
    // ShellExecute returns a value above 32 on success.
    result.0 as isize > 32
}

impl Opener for Desktop {
    fn open_url(&self, url: &Url) {
        if !is_external_address(url) {
            return;
        }
        let ok = shell_execute(url.as_str(), None);
        self.log.event("external.opened", json!({ "scheme": url.scheme(), "ok": ok }));
    }

    fn reveal(&self, path: &Path) {
        let arg = format!("/select,\"{}\"", path.display());
        let ok = shell_execute("explorer.exe", Some(&arg));
        self.log.event("download.revealed", json!({ "ok": ok }));
    }
}

impl Prompter for Desktop {
    fn ask(&self, owner: Option<isize>, title: &str, body: &str) -> bool {
        use windows::core::HSTRING;
        use windows::Win32::Foundation::HWND;
        use windows::Win32::UI::WindowsAndMessaging::{
            MessageBoxW, IDYES, MB_DEFBUTTON2, MB_ICONWARNING, MB_SETFOREGROUND, MB_YESNO,
        };
        let hwnd = owner.map(|h| HWND(h as *mut _));
        let answer = unsafe {
            MessageBoxW(
                hwnd,
                &HSTRING::from(body),
                &HSTRING::from(title),
                MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND,
            )
        };
        answer == IDYES
    }
}

/// The user's Downloads folder (FOLDERID_Downloads).
pub fn downloads_folder() -> Option<PathBuf> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::{FOLDERID_Downloads, SHGetKnownFolderPath, KF_FLAG_DEFAULT};
    unsafe {
        let p = SHGetKnownFolderPath(&FOLDERID_Downloads, KF_FLAG_DEFAULT, None).ok()?;
        let path = p.to_string().ok().map(PathBuf::from);
        CoTaskMemFree(Some(p.0 as *const _));
        path
    }
}

/// Sets the process's application user model id (taskbar grouping and toasts; see `AUMID`).
pub fn set_process_aumid() {
    use windows::core::HSTRING;
    use windows::Win32::UI::Shell::SetCurrentProcessExplicitAppUserModelID;
    let _ = unsafe { SetCurrentProcessExplicitAppUserModelID(&HSTRING::from(AUMID)) };
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_web_and_mail_addresses_go_to_the_system() {
        for ok in ["https://example.org/a", "http://example.org", "mailto:someone@corp.example"] {
            assert!(is_external_address(&Url::parse(ok).unwrap()), "{ok}");
        }
        for bad in [
            "file:///C:/Windows/System32/calc.exe",
            "ms-settings:privacy",
            "yanki://open",
            "javascript:x",
            "https://u:p@example.org/",
        ] {
            assert!(!is_external_address(&Url::parse(bad).unwrap()), "{bad}");
        }
    }

    #[test]
    fn toast_text_is_escaped() {
        assert_eq!(xml_escape("<a href=\"x\">&'\u{7}"), "&lt;a href=&quot;x&quot;&gt;&amp;&apos;");
    }
}
