//! The ring of an incoming call as the CI probe needs it (docs/spike-shell-media.md, part B; test build only, nothing of
//! it is in the product build). A second launch raises it (`--test-ring <call id>`) or withdraws it
//! (`--test-ring-end <call id>`), without a page command: the bridge's ring commands are `m5-shell-call`'s. The toast is
//! recorded in the log like every notice of a test run, unless the run was started with `--test-real-toast` (the probe on
//! a GitHub-hosted runner): then Windows shows it, and a press on one of its buttons is logged (`ring.action`, with the
//! arguments the press carried) when it reaches this running process. Answer and a click on the toast's body show the
//! window as a person's act, as the real ring will (`ui::ShowCause::PersonAct`); Decline only logs.
//!
//! The toast follows the study (`seams::ring_xml` there): the call scenario, two centred lines, Answer and Decline as
//! foreground activations (a desktop application without a COM activator gets only those, in process, while it runs),
//! the looping call sound, tag = call id, group `calls`, an expiry at the ring's deadline. The texts are the probe's own
//! (English, fixed): no person's name reaches the toast or the log.

use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};

use serde_json::json;
use tauri::{AppHandle, Manager};

use crate::log::Log;
use crate::seams::AUMID;
use crate::shell::Shell;

pub const CALLS_GROUP: &str = "calls";
/// How long Windows keeps the probe's ring if nobody withdraws it.
const RING_MS: i64 = 60_000;
const TITLE: &str = "Yanki probe";
const BODY: &str = "Incoming call (probe)";
/// The button names the probe presses through UI Automation.
pub const ANSWER: &str = "Probe Answer";
pub const DECLINE: &str = "Probe Decline";

/// A call id the shell puts into a toast's arguments and tag: 1 to 64 ASCII letters, digits or dashes.
pub fn valid_call_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= 64 && id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
}

/// The arguments a button carries: `call=<id>&action=<answer|decline|open>` (the toast's own launch is `open`).
pub fn ring_arguments(call_id: &str, action: &str) -> String {
    format!("call={call_id}&action={action}")
}

/// The call id and action of a toast's arguments, if they are the shell's own.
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

fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;").replace('"', "&quot;")
}

/// The ring toast's XML for `call_id` (already checked by `valid_call_id`).
pub fn ring_xml(call_id: &str) -> String {
    format!(
        concat!(
            "<toast scenario=\"incomingCall\" useButtonStyle=\"true\" launch=\"{launch}\">",
            "<visual><binding template=\"ToastGeneric\">",
            "<text hint-callScenarioCenterAlign=\"true\">{title}</text>",
            "<text hint-callScenarioCenterAlign=\"true\">{body}</text>",
            "</binding></visual>",
            "<actions>",
            "<action content=\"{answer}\" arguments=\"{a}\" activationType=\"foreground\" hint-buttonStyle=\"Success\"/>",
            "<action content=\"{decline}\" arguments=\"{d}\" activationType=\"foreground\" hint-buttonStyle=\"Critical\"/>",
            "</actions>",
            "<audio src=\"ms-winsoundevent:Notification.Looping.Call\" loop=\"true\"/>",
            "</toast>"
        ),
        launch = xml_escape(&ring_arguments(call_id, "open")),
        title = TITLE,
        body = BODY,
        answer = ANSWER,
        decline = DECLINE,
        a = xml_escape(&ring_arguments(call_id, "answer")),
        d = xml_escape(&ring_arguments(call_id, "decline")),
    )
}

/// Rings on screen, kept so their handlers live as long as they do.
fn toasts() -> &'static Mutex<HashMap<String, windows::UI::Notifications::ToastNotification>> {
    static TOASTS: OnceLock<Mutex<HashMap<String, windows::UI::Notifications::ToastNotification>>> = OnceLock::new();
    TOASTS.get_or_init(|| Mutex::new(HashMap::new()))
}

/// `--test-ring <call id>`, handed to the running test shell.
pub fn ring(app: &AppHandle, call_id: &str) {
    let shell = app.state::<Shell>();
    if !valid_call_id(call_id) {
        shell.log.event("ring.refused", json!({ "reason": "callId" }));
        return;
    }
    if !shell.config.test_media.real_toast {
        shell.log.event(
            "seam.ring",
            json!({ "tag": call_id, "group": CALLS_GROUP, "expiresInMs": RING_MS, "xml": ring_xml(call_id) }),
        );
        return;
    }
    match show(app, call_id, shell.log.clone()) {
        Ok(toast) => {
            shell.log.event("ring.shown", json!({ "tag": call_id }));
            if let Ok(mut map) = toasts().lock() {
                map.insert(call_id.to_string(), toast);
            }
        }
        Err(e) => shell.log.event("ring.failed", json!({ "hresult": format!("{:#x}", e.code().0) })),
    }
}

/// `--test-ring-end <call id>`: the toast is taken away (`History.RemoveGroupedTagWithId`, not `ToastNotifier.Hide`).
pub fn ring_end(app: &AppHandle, call_id: &str) {
    use windows::core::HSTRING;
    use windows::UI::Notifications::ToastNotificationManager;
    let shell = app.state::<Shell>();
    if !valid_call_id(call_id) {
        shell.log.event("ring.refused", json!({ "reason": "callId" }));
        return;
    }
    let present = toasts().lock().map(|mut m| m.remove(call_id).is_some()).unwrap_or(false);
    if !shell.config.test_media.real_toast {
        shell.log.event("seam.ring-withdraw", json!({ "tag": call_id, "present": present }));
        return;
    }
    let result = ToastNotificationManager::History().and_then(|h| {
        h.RemoveGroupedTagWithId(&HSTRING::from(call_id), &HSTRING::from(CALLS_GROUP), &HSTRING::from(AUMID))
    });
    shell.log.event(
        "ring.withdrawn",
        json!({ "present": present, "ok": result.is_ok(),
                "hresult": result.err().map(|e| format!("{:#x}", e.code().0)) }),
    );
}

/// The notifier's own word on whether Windows will show a toast at all (`ToastNotifier.Setting`).
fn setting(notifier: &windows::UI::Notifications::ToastNotifier) -> &'static str {
    use windows::UI::Notifications::NotificationSetting;
    match notifier.Setting() {
        Ok(NotificationSetting::Enabled) => "enabled",
        Ok(NotificationSetting::DisabledForApplication) => "disabled-for-application",
        Ok(NotificationSetting::DisabledForUser) => "disabled-for-user",
        Ok(NotificationSetting::DisabledByGroupPolicy) => "disabled-by-group-policy",
        Ok(NotificationSetting::DisabledByManifest) => "disabled-by-manifest",
        Ok(_) => "other",
        Err(_) => "unknown",
    }
}

fn show(
    app: &AppHandle,
    call_id: &str,
    log: std::sync::Arc<Log>,
) -> windows::core::Result<windows::UI::Notifications::ToastNotification> {
    use windows::core::{Interface, HSTRING};
    use windows::Data::Xml::Dom::XmlDocument;
    use windows::Foundation::{DateTime, IReference, PropertyValue, TypedEventHandler};
    use windows::UI::Notifications::{
        ToastActivatedEventArgs, ToastDismissalReason, ToastDismissedEventArgs, ToastFailedEventArgs,
        ToastNotification, ToastNotificationManager,
    };

    let doc = XmlDocument::new()?;
    doc.LoadXml(&HSTRING::from(ring_xml(call_id)))?;
    let toast = ToastNotification::CreateToastNotification(&doc)?;
    toast.SetTag(&HSTRING::from(call_id))?;
    toast.SetGroup(&HSTRING::from(CALLS_GROUP))?;
    // Windows removes it by itself at the ring's deadline (a shell that died leaves no ringing toast).
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default();
    let ticks = (now.as_millis() as i64 + RING_MS) * 10_000 + 116_444_736_000_000_000;
    let expiry: IReference<DateTime> = PropertyValue::CreateDateTime(DateTime { UniversalTime: ticks })?.cast()?;
    toast.SetExpirationTime(&expiry)?;

    let (a, l) = (app.clone(), log.clone());
    toast.Activated(&TypedEventHandler::new(move |_, args: windows::core::Ref<windows::core::IInspectable>| {
        // On a thread of Windows' own: the arguments the press carried, then the person's act on the UI thread.
        let arguments = args
            .as_ref()
            .and_then(|a| a.cast::<ToastActivatedEventArgs>().ok())
            .and_then(|a| a.Arguments().ok())
            .map(|h| h.to_string())
            .unwrap_or_default();
        let parsed = parse_ring_arguments(&arguments);
        let action = parsed.as_ref().map_or("unknown", |(_, action)| *action);
        l.event(
            "ring.action",
            json!({ "action": action, "callId": parsed.as_ref().map(|(id, _)| id.clone()), "arguments": arguments }),
        );
        if matches!(action, "answer" | "open") {
            let b = a.clone();
            let _ = a.run_on_main_thread(move || crate::ui::show_window(&b, crate::ui::ShowCause::PersonAct));
        }
        Ok(())
    }))?;
    let l = log.clone();
    toast.Dismissed(&TypedEventHandler::new(move |_, args: windows::core::Ref<ToastDismissedEventArgs>| {
        let reason = match args.as_ref().and_then(|a| a.Reason().ok()) {
            Some(ToastDismissalReason::UserCanceled) => "user",
            Some(ToastDismissalReason::TimedOut) => "timeout",
            Some(ToastDismissalReason::ApplicationHidden) => "hidden",
            _ => "other",
        };
        l.event("ring.dismissed", json!({ "reason": reason }));
        Ok(())
    }))?;
    let l = log.clone();
    toast.Failed(&TypedEventHandler::new(move |_, args: windows::core::Ref<ToastFailedEventArgs>| {
        let code = args.as_ref().and_then(|a| a.ErrorCode().ok()).map(|e| format!("{:#x}", e.0)).unwrap_or_default();
        l.event("ring.not-shown", json!({ "hresult": code }));
        Ok(())
    }))?;
    let notifier = ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(AUMID))?;
    log.event("ring.setting", json!({ "setting": setting(&notifier) }));
    notifier.Show(&toast)?;
    Ok(toast)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_ring_toast() {
        let id = "0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
        let xml = ring_xml(id);
        assert!(xml.starts_with("<toast scenario=\"incomingCall\""));
        assert!(xml.contains("arguments=\"call=0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b&amp;action=answer\""));
        assert_eq!(xml.matches("activationType=\"foreground\"").count(), 2);
        assert!(xml.contains(ANSWER) && xml.contains(DECLINE) && xml.contains("Notification.Looping.Call"));
        assert_eq!(parse_ring_arguments(&ring_arguments(id, "decline")), Some((id.to_string(), "decline")));
        assert!(parse_ring_arguments("call=x&action=answer&more=1").is_none());
        assert!(parse_ring_arguments("call=a b&action=answer").is_none());
        assert!(!valid_call_id("a&action=answer") && !valid_call_id("") && !valid_call_id(&"a".repeat(65)));
    }
}
