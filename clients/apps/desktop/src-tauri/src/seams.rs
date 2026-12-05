//! What the shell does to the desktop, behind seams: native notifications, the system browser, Explorer, a yes/no
//! question. A test run records each call in the log instead (no toast, no browser, no dialog on the owner's
//! machine); the real implementations are exercised in the laboratory.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use serde_json::json;
use url::Url;

use crate::log::Log;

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

// ---- the real desktop ----------------------------------------------------------------------------------------------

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
