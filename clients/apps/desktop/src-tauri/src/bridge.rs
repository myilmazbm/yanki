//! The bridge (T7; version 2 since M5, docs/m5-plan.md T14 (e)): the whole set of commands the pinned origin is given,
//! and the commands of the shell's own local pages. Tauri's ACL refuses every command on any other origin (the
//! capability names one origin, at run time, after the confirmation); each command checks the origin again and trusts
//! nothing else a page says.
//!
//! Page to shell (pinned origin only), version 1:
//! - `desktop_hello` → `{ version, appVersion, active, seq, screenShare }`: the page uses the bridge from now on (and
//!   handles `desktop://open`); `active` is whether the person can see and use the window now, `seq` the number of that
//!   decision (presence.rs: the page applies no word older than the last one it applied). `version` says what the
//!   shell can do: 2 has the commands and the event below; a shell of version 1 (M4) answers 1 and has neither.
//!   `screenShare` (version 2): false when the WebView2 runtime is older than the media rules need, so the shell cannot
//!   keep a screen capture to the page's main frame (webview.rs, `MEDIA_MIN_RUNTIME`): the page offers no screen
//!   sharing then. A page of version 1 ignores both.
//! - `desktop_set_pending { pending }` → `{ active, seq }`: the page has work in hand (an upload running, a set of files
//!   waiting, an unsent message, a call) or none; the updater's restart waits while it has (update.rs). Sent at the
//!   start and on every change; the answer gives the presence again, so a page that started listening late is not left
//!   behind.
//! - `desktop_notify { tag, title, body, conversationId? }` / `desktop_clear_notifications`: native notifications;
//!   a click brings the window up and opens the conversation.
//! - `desktop_set_unread { count }`: the tray counter and the taskbar mark.
//! - `desktop_open_external { url }`: an http(s) or mailto address in the system's browser or mail program.
//! - `desktop_update_status` / `desktop_update_check`: the updater's state, and "look now" (T5: the page may only
//!   say "look"; the shell honours it at most once in ten minutes, update.rs).
//!
//! Version 2 (ring.rs):
//! - `desktop_ring { ring: { callId, title, body, answer, decline, video, remainingMs } }` → `{ owner, reason }`: who
//!   rings this call, decided once by the shell: `page` (the window is in front and active, or Windows' notification
//!   cannot be raised) or `shell` (Windows' incoming-call notification with the page's texts and two buttons). A repeat
//!   for a known call raises nothing and answers who rings now: `shell` only while its notification still rings.
//! - `desktop_ring_end { callId, reason }` → `{ rang }`: the page ends a ring (answered, elsewhere, cancelled, time
//!   over); the notification is withdrawn.
//! - `desktop_set_in_call { callId }` (`null`: none): the call this device is in; the tray's Quit asks while there is
//!   one, and every way out tells the page to leave it first.
//!
//! Shell to page: the events `desktop://open { path }`, `desktop://update { state, currentVersion, version? }`,
//! `desktop://presence { active, seq }` and (version 2) `desktop://call { callId, action, reason? }` (ring.rs), and the
//! DOM event `yanki-desktop-ready`.
//!
//! No file system, no process, no drag and drop, nothing else.

use std::sync::atomic::Ordering;
use std::sync::Arc;

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use tauri::{AppHandle, Webview};
use url::Url;

use crate::address::{self, Source};
use crate::links;
use crate::origin::{self, LOCAL_ORIGIN};
use crate::seams::{self, Group, Notice};
use crate::shell::{AddressState, Shell};
use crate::{ring, ui, update, webview};

pub const BRIDGE_VERSION: u32 = 2;

const MAX_TITLE: usize = 256;
const MAX_BODY: usize = 1024;
const MAX_UNREAD: u32 = 99_999;

/// The document that sent the command, by the address WebView2 reports for the webview.
fn sender_origin(webview: &Webview) -> Option<String> {
    webview.url().ok().and_then(|u| origin::origin_of(&u))
}

/// The command came from the pinned origin (Tauri's ACL already said so; this is the second lock).
fn require_pinned(webview: &Webview, shell: &Shell) -> Result<(), String> {
    match (sender_origin(webview), shell.pinned()) {
        (Some(sender), Some(pinned)) if sender == pinned => Ok(()),
        _ => {
            shell.log.event("bridge.refused", json!({}));
            Err("not allowed".into())
        }
    }
}

fn require_local(webview: &Webview) -> Result<(), String> {
    if sender_origin(webview).as_deref() == Some(LOCAL_ORIGIN) {
        Ok(())
    } else {
        Err("not allowed".into())
    }
}

fn clip(s: &str, max: usize) -> String {
    s.chars().filter(|c| !c.is_control() || *c == '\n').take(max).collect()
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Hello {
    version: u32,
    app_version: &'static str,
    active: bool,
    seq: u64,
    screen_share: bool,
}

#[tauri::command]
pub fn desktop_hello(webview: Webview, shell: tauri::State<'_, Shell>) -> Result<Hello, String> {
    require_pinned(&webview, &shell)?;
    shell.page_ready.store(true, Ordering::Relaxed);
    let (active, seq) = shell.presence.word();
    shell.log.event("bridge.hello", json!({ "active": active }));
    Ok(Hello {
        version: BRIDGE_VERSION,
        app_version: env!("CARGO_PKG_VERSION"),
        active,
        seq,
        screen_share: webview::screen_share_guarded(),
    })
}

#[derive(Serialize)]
pub struct PresenceAnswer {
    active: bool,
    seq: u64,
}

#[tauri::command]
pub fn desktop_set_pending(
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    pending: bool,
) -> Result<PresenceAnswer, String> {
    require_pinned(&webview, &shell)?;
    if shell.page_pending.swap(pending, Ordering::Relaxed) != pending {
        shell.log.event("page.pending", json!({ "pending": pending }));
    }
    let (active, seq) = shell.presence.word();
    Ok(PresenceAnswer { active, seq })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NotifyArgs {
    tag: String,
    title: String,
    body: String,
    #[serde(default)]
    conversation_id: Option<String>,
}

#[tauri::command]
pub fn desktop_notify(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    notice: NotifyArgs,
) -> Result<(), String> {
    require_pinned(&webview, &shell)?;
    let tag_ok = !notice.tag.is_empty()
        && notice.tag.len() <= 64
        && notice.tag.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_');
    if !tag_ok {
        return Err("tag".into());
    }
    // The click opens the conversation only by an id the shell turns into a path itself.
    let path = match notice.conversation_id.as_deref() {
        Some(id) => Some(links::chat_path(id).ok_or("conversationId")?),
        None => None,
    };
    let a = app.clone();
    let on_activate: seams::OnActivate = Arc::new(move || {
        let b = a.clone();
        let path = path.clone();
        let _ = a.run_on_main_thread(move || {
            ui::show_window(&b, ui::ShowCause::PersonAct);
            if let Some(path) = path {
                webview::open_path(&b, path);
            }
        });
    });
    shell.notifier.show(
        Notice {
            group: Group::Messages,
            tag: notice.tag,
            title: clip(&notice.title, MAX_TITLE),
            body: clip(&notice.body, MAX_BODY),
        },
        on_activate,
    );
    Ok(())
}

#[tauri::command]
pub fn desktop_clear_notifications(webview: Webview, shell: tauri::State<'_, Shell>) -> Result<(), String> {
    require_pinned(&webview, &shell)?;
    shell.notifier.clear(Group::Messages);
    Ok(())
}

#[tauri::command]
pub fn desktop_set_unread(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    count: u32,
) -> Result<(), String> {
    require_pinned(&webview, &shell)?;
    ui::set_unread(&app, count.min(MAX_UNREAD)).map_err(|e| e.to_string())
}

#[tauri::command]
pub fn desktop_open_external(webview: Webview, shell: tauri::State<'_, Shell>, url: String) -> Result<(), String> {
    require_pinned(&webview, &shell)?;
    let parsed = Url::parse(&url).map_err(|_| "url")?;
    if url.len() > 4096 || !seams::is_external_address(&parsed) {
        return Err("url".into());
    }
    shell.opener.open_url(&parsed);
    Ok(())
}

#[tauri::command]
pub fn desktop_update_status(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
) -> Result<update::Status, String> {
    require_pinned(&webview, &shell)?;
    Ok(update::status(&app))
}

#[tauri::command]
pub fn desktop_update_check(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
) -> Result<update::Status, String> {
    require_pinned(&webview, &shell)?;
    Ok(update::look(&app))
}

// ---- version 2: a call (ring.rs) ------------------------------------------------------------------------------------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct RingArgs {
    call_id: String,
    title: String,
    #[serde(default)]
    body: String,
    answer: String,
    decline: String,
    #[serde(default)]
    video: bool,
    remaining_ms: u64,
}

#[tauri::command]
pub fn desktop_ring(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    ring: RingArgs,
) -> Result<ring::Answer, String> {
    require_pinned(&webview, &shell)?;
    let request = ring::request(
        ring.call_id,
        &ring.title,
        &ring.body,
        &ring.answer,
        &ring.decline,
        ring.video,
        ring.remaining_ms,
    )
    .map_err(|reason| {
        shell.log.event("ring.refused", json!({ "reason": reason }));
        reason.to_string()
    })?;
    Ok(ring::start(&app, request))
}

#[derive(Serialize)]
pub struct RingEnded {
    rang: bool,
}

#[tauri::command]
pub fn desktop_ring_end(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    call_id: String,
    reason: String,
) -> Result<RingEnded, String> {
    require_pinned(&webview, &shell)?;
    if !ring::valid_call_id(&call_id) {
        return Err("callId".into());
    }
    // Only a closed set reaches the log.
    let reason = match reason.as_str() {
        "answered" | "answered-elsewhere" | "declined" | "cancelled" | "timeout" | "ended" => reason.as_str(),
        _ => "other",
    };
    Ok(RingEnded { rang: ring::end(&app, &call_id, reason) })
}

#[tauri::command]
pub fn desktop_set_in_call(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    call_id: Option<String>,
) -> Result<(), String> {
    require_pinned(&webview, &shell)?;
    if call_id.as_deref().is_some_and(|id| !ring::valid_call_id(id)) {
        return Err("callId".into());
    }
    ring::set_in_call(&app, call_id);
    Ok(())
}

// ---- the shell's own pages -----------------------------------------------------------------------------------------

#[tauri::command]
pub fn local_state(webview: Webview, shell: tauri::State<'_, Shell>) -> Result<Value, String> {
    require_local(&webview)?;
    let (address, source, invalid_policy) = match &*shell.address.lock().map_err(|e| e.to_string())? {
        AddressState::Configured(url, source) => (Some(url.to_string()), Some(*source), false),
        AddressState::InvalidPolicy => (None, Some(Source::Policy), true),
        AddressState::Missing => (None, None, false),
    };
    let retry = shell.retry.lock().map_err(|e| e.to_string())?.clone();
    let next_in = retry.next_at.map(|t| ((t - crate::log::now_ms()) / 1000.0).ceil().max(0.0) as u64);
    Ok(json!({
        "language": shell.language,
        "address": address,
        "source": source,
        "invalidPolicy": invalid_policy,
        "canChange": matches!(source, None | Some(Source::User)),
        "attempt": retry.attempt,
        "nextRetrySeconds": next_in,
        // The shell stopped loading a page whose process kept failing (crash.rs): the page offers only its retry.
        "crashed": shell.crash.lock().map(|b| b.gave_up()).unwrap_or(false),
    }))
}

#[tauri::command]
pub fn local_set_address(
    app: AppHandle,
    webview: Webview,
    shell: tauri::State<'_, Shell>,
    address: String,
) -> Result<Value, String> {
    require_local(&webview)?;
    // An address an administrator set (policy, installation) is not replaced from the page.
    if matches!(
        &*shell.address.lock().map_err(|e| e.to_string())?,
        AddressState::Configured(_, Source::Policy | Source::Installed) | AddressState::InvalidPolicy
    ) {
        return Err("managed".into());
    }
    let url = match address::normalize(&address) {
        Ok(u) => u,
        Err(e) => return Ok(json!({ "ok": false, "error": e })),
    };
    shell.save_user_address(&url).map_err(|e| e.to_string())?;
    shell.resolve_address();
    let new_origin = origin::origin_of(&url);
    shell.log.event("address.user-set", json!({ "origin": new_origin }));
    // Another origin than the pinned one: the pin goes, and the new address goes through the same confirmation
    // (docs/protocol.md, "Düğümün kendi kökeni"); otherwise the new node would never get the bridge in this run.
    if let Ok(mut nav) = shell.nav.lock() {
        if nav.pinned().is_some() && nav.pinned() != new_origin.as_deref() {
            let previous = nav.reset_pin();
            shell.log.event("origin.reset", json!({ "previous": previous }));
        }
    }
    // The unreachable page's schedule belongs to the old address.
    if let Ok(mut r) = shell.retry.lock() {
        r.attempt = 0;
        r.next_at = None;
        r.generation += 1;
    }
    webview::navigate(&app, url);
    Ok(json!({ "ok": true }))
}

#[tauri::command]
pub fn local_retry_now(app: AppHandle, webview: Webview, shell: tauri::State<'_, Shell>) -> Result<(), String> {
    require_local(&webview)?;
    if shell.crash.lock().map(|b| b.gave_up()).unwrap_or(false) {
        webview::retry_after_crash(&app);
        return Ok(());
    }
    webview::show_unreachable(&app, true);
    Ok(())
}

#[tauri::command]
pub fn local_change_address(app: AppHandle, webview: Webview, shell: tauri::State<'_, Shell>) -> Result<(), String> {
    require_local(&webview)?;
    if !matches!(
        &*shell.address.lock().map_err(|e| e.to_string())?,
        AddressState::Configured(_, Source::User) | AddressState::Missing
    ) {
        return Err("managed".into());
    }
    if let Ok(mut r) = shell.retry.lock() {
        r.generation += 1;
        r.next_at = None;
    }
    webview::navigate(&app, webview::local_page("setup.html"));
    Ok(())
}
