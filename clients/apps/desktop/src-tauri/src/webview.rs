//! The WebView2 side of the shell: navigation policy, the origin confirmation and the pin, the local pages and their
//! retry, downloads, permissions and the first-paint signal. Everything here runs on the UI thread; the WebView2
//! objects live in thread-locals of that thread.

use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Duration;

use serde_json::json;
use tauri::ipc::CapabilityBuilder;
use tauri::{AppHandle, Emitter, Manager};
use url::Url;
use webview2_com::Microsoft::Web::WebView2::Win32::*;
use webview2_com::*;
use windows::core::{Interface, BOOL, HSTRING, PWSTR};

use crate::cdp::{self, FetchError};
use crate::crash;
use crate::downloads;
use crate::i18n::fill;
use crate::links;
use crate::log::now_ms;
use crate::media;
use crate::origin::{self, classify_completion, Completion, NavDecision, NavRequest, PinOutcome, LOCAL_ORIGIN};
use crate::resolver::{self, EngineAnswer, EventAction, Verdict, WindowsAnswer};
use crate::seams::{Group, Notice};
use crate::shell::{backoff_seconds, AddressState, Shell};
use crate::ui::{self, WINDOW};

/// The DOM event the shell dispatches on the page once the bridge is granted (the web module waits for it).
pub const READY_EVENT: &str = "yanki-desktop-ready";
/// Shell to page: open an application path (a notice was clicked, a link was opened).
pub const OPEN_EVENT: &str = "desktop://open";

pub const PING_PATH: &str = "/api/v1/ping";

struct Download {
    path: PathBuf,
    /// The file name for the user's notices (never logged).
    name: String,
    needs_consent: bool,
    held_watch: bool,
    op: ICoreWebView2DownloadOperation,
}

thread_local! {
    /// The top-level navigation in flight (allowed, not completed yet), and the one that turned into a download.
    static NAV_IN_FLIGHT: RefCell<Option<u64>> = const { RefCell::new(None) };
    static NAV_DOWNLOADED: RefCell<Option<u64>> = const { RefCell::new(None) };
    static CORE: RefCell<Option<ICoreWebView2>> = const { RefCell::new(None) };
    static DOWNLOADS: RefCell<HashMap<u64, Download>> = RefCell::new(HashMap::new());
    /// Bumped by every top-level navigation the policy allows and every new confirmation: a confirmation retry
    /// scheduled under an older value does nothing.
    static CONFIRM_GEN: Cell<u64> = const { Cell::new(0) };
    /// The first page of the run finished loading (test runs trace the foreground then, `ui::trace_focus`).
    static FIRST_LOADED: Cell<bool> = const { Cell::new(false) };
    static CHECKS: RefCell<HashMap<u64, (ICoreWebView2SaveFileSecurityCheckStartingEventArgs, ICoreWebView2Deferral)>> =
        RefCell::new(HashMap::new());
    /// When the run's first navigation to the node started (resolver.rs watches it), ms since the epoch.
    static WATCH_AT: Cell<f64> = const { Cell::new(0.0) };
    /// Counts the web views whose first navigation is watched: a check scheduled for a web view that went (its browser
    /// process failed) does nothing to the next one's watch, whose navigation ids start again.
    static WATCH_EPOCH: Cell<u64> = const { Cell::new(0) };
    /// While the first navigation is watched (resolver.rs): the engine put a request on the wire, and whether DevTools
    /// refused the watch.
    static NET_SENT: Cell<bool> = const { Cell::new(false) };
    static NET_UNKNOWN: Cell<bool> = const { Cell::new(false) };
    /// The run's first navigation while it waits for `Network.enable` (or for `ENABLE_BOUND_MS`, whichever is first).
    static PENDING_NAV: RefCell<Option<Box<dyn FnOnce()>>> = const { RefCell::new(None) };
    /// The first web view's environment during a fall-back (its `BrowserProcessExited` brings the second).
    static OLD_ENV: RefCell<Option<ICoreWebView2Environment5>> = const { RefCell::new(None) };
    /// Every frame of this web view has the shell's own permission handler (media.rs): set once `FrameCreated` is
    /// registered, cleared for good when a frame's handler cannot be added. Without it no camera or microphone is given.
    static FRAMES_GUARDED: Cell<bool> = const { Cell::new(false) };
    /// The first navigation while the saved camera and microphone answers are cleared (`clear_saved_media`), with the
    /// clear's generation: a timer or a late completion of an earlier web view's clear never opens a later one's gate.
    static CLEAR_GATE: RefCell<Option<(u64, Deferred)>> = const { RefCell::new(None) };
    /// The generation of the current web view's clear (`clear_saved_media` counts it up).
    static CLEAR_GEN: Cell<u64> = const { Cell::new(0) };
    /// The current web view's clear completed and every saved camera and microphone answer was reset. Until then (and
    /// for good when the clear failed, could not run or was not supported) camera and microphone are refused (media.rs).
    static MEDIA_CLEARED: Cell<bool> = const { Cell::new(false) };
}

/// Work held back until an event (`CLEAR_GATE`).
type Deferred = Box<dyn FnOnce()>;

/// The policy `AutoGrantCameraMicrophone` as read when the window was built (media.rs).
static MEDIA_AUTO_GRANT: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(true);

pub fn set_media_auto_grant(grant: bool) {
    MEDIA_AUTO_GRANT.store(grant, Ordering::Relaxed);
}

/// How long the first navigation waits for the saved camera and microphone answers to be cleared.
const CLEAR_BOUND_MS: u64 = 2_000;

pub(crate) fn core() -> Option<ICoreWebView2> {
    CORE.with(|c| c.borrow().clone())
}

fn take(p: PWSTR) -> String {
    take_pwstr(p)
}

fn read_str(f: impl FnOnce(*mut PWSTR) -> windows::core::Result<()>) -> String {
    let mut p = PWSTR::null();
    if f(&mut p).is_ok() {
        take(p)
    } else {
        String::new()
    }
}

/// Registers every handler, then starts the first navigation (`first`), so no navigation escapes the policy.
pub fn install(app: &AppHandle, first: Option<Url>) {
    let Some(window) = app.get_webview_window(WINDOW) else {
        return;
    };
    let app = app.clone();
    let result = window.with_webview(move |wv| unsafe {
        let shell = app.state::<Shell>();
        let core = match wv.controller().CoreWebView2() {
            Ok(c) => c,
            Err(e) => {
                shell.log.event("webview.unavailable", json!({ "hresult": format!("{:#x}", e.code().0) }));
                return;
            }
        };
        CORE.with(|c| *c.borrow_mut() = Some(core.clone()));
        ui::trace_focus(&app, "webview-created");
        if let Err(e) = register(&app, &core) {
            shell.log.event("webview.register-failed", json!({ "hresult": format!("{:#x}", e.code().0) }));
        }
        lifecycle(&app, &core);
        // The first navigation waits for the saved camera and microphone answers to be cleared (media.rs): a page that
        // loaded before would find an older "allow" and never ask the shell.
        let a = app.clone();
        clear_saved_media(&app, &core, move |core| {
            let shell = a.state::<Shell>();
            match first {
                // With the switch, the first navigation starts once the engine's network is watched (no event missed).
                Some(url) if shell.resolver.phase() == resolver::Phase::Armed => {
                    let b = a.clone();
                    watch_network(&a, core, move |core| navigate_now(&b, core, &url));
                }
                Some(url) => navigate_now(&a, core, &url),
                None => {}
            }
        });
    });
    if let Err(e) = result {
        app_log(&window.app_handle().clone(), "webview.with-failed", json!({ "error": e.to_string() }));
    }
}

fn app_log(app: &AppHandle, kind: &str, fields: serde_json::Value) {
    app.state::<Shell>().log.event(kind, fields);
}

unsafe fn register(app: &AppHandle, core: &ICoreWebView2) -> windows::core::Result<()> {
    let mut token = 0i64;

    // SmartScreen reputation checks call a Microsoft service; T1 (c) turns off what a shell can (documented API).
    if let Ok(settings) = core.Settings().and_then(|s| s.cast::<ICoreWebView2Settings8>()) {
        let _ = settings.SetIsReputationCheckingRequired(false);
    }

    let a = app.clone();
    core.add_NavigationStarting(
        &NavigationStartingEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            on_navigation_starting(&a, &args)
        })),
        &mut token,
    )?;

    let a = app.clone();
    core.add_ContentLoading(
        &ContentLoadingEventHandler::create(Box::new(move |sender, args| {
            let Some(sender) = sender else { return Ok(()) };
            let source = read_str(|p| sender.Source(p));
            let shell = a.state::<Shell>();
            if let Some(args) = args {
                let mut id = 0u64;
                if args.NavigationId(&mut id).is_ok() {
                    answered(&sender, &shell, id);
                }
            }
            let current = Url::parse(&source).ok().and_then(|u| origin::origin_of(&u));
            shell.log.event_with("page.content", json!({ "origin": current }), || json!({ "url": source }));
            if let Ok(mut c) = shell.current_origin.lock() {
                *c = current;
            }
            // The page that rang or reported a call is gone (ring.rs).
            crate::ring::document_gone(&a);
            Ok(())
        })),
        &mut token,
    )?;

    let a = app.clone();
    core.add_NavigationCompleted(
        &NavigationCompletedEventHandler::create(Box::new(move |sender, args| {
            let (Some(sender), Some(args)) = (sender, args) else {
                return Ok(());
            };
            on_navigation_completed(&a, &sender, &args)
        })),
        &mut token,
    )?;

    let a = app.clone();
    core.add_PermissionRequested(
        &PermissionRequestedEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            on_permission(&a, &args)
        })),
        &mut token,
    )?;

    let a = app.clone();
    core.cast::<ICoreWebView2_4>()?.add_DownloadStarting(
        &DownloadStartingEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            on_download_starting(&a, &args)
        })),
        &mut token,
    )?;

    let a = app.clone();
    core.add_ProcessFailed(
        &ProcessFailedEventHandler::create(Box::new(move |_, args| {
            if let Some(args) = args {
                on_process_failed(&a, &args);
            }
            Ok(())
        })),
        &mut token,
    )?;

    match core.cast::<ICoreWebView2_26>() {
        Ok(core26) => {
            let a = app.clone();
            core26.add_SaveFileSecurityCheckStarting(
                &SaveFileSecurityCheckStartingEventHandler::create(Box::new(move |_, args| {
                    let Some(args) = args else { return Ok(()) };
                    on_save_check(&a, args)
                })),
                &mut token,
            )?;
        }
        Err(_) => app_log(app, "download.save-check-unsupported", json!({})),
    }

    // T14 (a): every frame's own permission event refuses camera and microphone (media.rs). Registered before the first
    // navigation, so no frame exists yet; a frame whose handler cannot be added ends the automatic grant of this web view.
    FRAMES_GUARDED.with(|g| g.set(false));
    let a = app.clone();
    let frames = core.cast::<ICoreWebView2_4>()?.add_FrameCreated(
        &FrameCreatedEventHandler::create(Box::new(move |_, args| {
            match args.map(|a| a.Frame()) {
                Some(Ok(frame)) => guard_frame(&a, &frame),
                _ => unguarded(&a, "frame"),
            }
            Ok(())
        })),
        &mut token,
    );
    match frames {
        Ok(()) => FRAMES_GUARDED.with(|g| g.set(true)),
        Err(e) => app_log(app, "permission.frames-unguarded", json!({ "hresult": format!("{:#x}", e.code().0) })),
    }

    // T14 (b): the start of a screen capture, before WebView2's picker.
    match core.cast::<ICoreWebView2_27>() {
        Ok(core27) => {
            let a = app.clone();
            core27.add_ScreenCaptureStarting(
                &ScreenCaptureStartingEventHandler::create(Box::new(move |_, args| {
                    let Some(args) = args else { return Ok(()) };
                    on_capture(&a, &args)
                })),
                &mut token,
            )?;
        }
        Err(_) => app_log(app, "capture.unsupported", json!({})),
    }
    media_runtime_check(app, core);
    Ok(())
}

/// First contentful paint of the top-level document: the window is shown then (hidden until something is painted).
unsafe fn lifecycle(app: &AppHandle, core: &ICoreWebView2) {
    cdp::call(core, "Page.enable", json!({}), Box::new(|_| {}));
    cdp::call(core, "Page.setLifecycleEventsEnabled", json!({ "enabled": true }), Box::new(|_| {}));
    let Ok(receiver) = core.GetDevToolsProtocolEventReceiver(&HSTRING::from("Page.lifecycleEvent")) else {
        app_log(app, "lifecycle.unavailable", json!({}));
        return;
    };
    let a = app.clone();
    let mut token = 0i64;
    let _ = receiver.add_DevToolsProtocolEventReceived(
        &DevToolsProtocolEventReceivedEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            let text = read_str(|p| args.ParameterObjectAsJson(p));
            let Ok(v) = serde_json::from_str::<serde_json::Value>(&text) else {
                return Ok(());
            };
            if v["name"].as_str() == Some("firstContentfulPaint") {
                let shell = a.state::<Shell>();
                shell.log.event(
                    "page.first-paint",
                    json!({ "origin": shell.current_origin.lock().ok().and_then(|c| c.clone()) }),
                );
                if !shell.shown.load(Ordering::Relaxed) {
                    // The window a person had brought up before a fall-back comes back, without asking for the
                    // foreground; otherwise the start's own rule.
                    let cause = if shell.resolver.take_reshow() {
                        Some(ui::ShowCause::UpdaterRelaunch)
                    } else {
                        ui::first_paint_cause(&shell.config)
                    };
                    if let Some(cause) = cause {
                        ui::show_window(&a, cause);
                    }
                }
            }
            Ok(())
        })),
        &mut token,
    );
}

// ---- navigation ----------------------------------------------------------------------------------------------------

unsafe fn on_navigation_starting(
    app: &AppHandle,
    args: &ICoreWebView2NavigationStartingEventArgs,
) -> windows::core::Result<()> {
    let shell = app.state::<Shell>();
    let uri = read_str(|p| args.Uri(p));
    let mut id = 0u64;
    args.NavigationId(&mut id)?;
    let mut redirected = BOOL(0);
    args.IsRedirected(&mut redirected)?;
    let decision = match Url::parse(&uri) {
        Ok(url) => {
            let nav = NavRequest { url: &url, id, is_redirected: redirected.as_bool() };
            shell.nav.lock().map(|mut p| p.decide(&nav)).unwrap_or(NavDecision::DenyOrigin)
        }
        Err(_) => NavDecision::DenyAddress,
    };
    let origin = Url::parse(&uri).ok().and_then(|u| origin::origin_of(&u));
    shell.log.event_with(
        "nav.start",
        json!({ "id": id, "redirected": redirected.as_bool(), "origin": origin, "decision": format!("{decision:?}") }),
        || json!({ "url": uri }),
    );
    if decision != NavDecision::Allow {
        args.SetCancel(true)?;
        return Ok(());
    }
    // A reload scheduled after a failed process is stale now; a navigation of the application ends the shell's rest.
    if let Ok(mut b) = shell.crash.lock() {
        b.navigation_started(Url::parse(&uri).is_ok_and(|u| origin::is_local(&u)));
    }
    if redirected.as_bool() {
        // The engine had an answer for this navigation: a redirect.
        if let Some(core) = core() {
            answered(&core, &shell, id);
        }
    } else if origin.is_some() && origin == shell.configured().and_then(|(a, _)| origin::origin_of(&a)) {
        watch_first_navigation(app, id);
    }
    shell.page_ready.store(false, Ordering::Relaxed);
    // The document that said it had work in hand goes; the next one says its own after its hello.
    if shell.page_pending.swap(false, Ordering::Relaxed) {
        shell.log.event("page.pending", json!({ "pending": false, "navigation": true }));
    }
    CONFIRM_GEN.with(|g| g.set(g.get() + 1));
    NAV_IN_FLIGHT.with(|n| *n.borrow_mut() = Some(id));
    Ok(())
}

unsafe fn on_navigation_completed(
    app: &AppHandle,
    sender: &ICoreWebView2,
    args: &ICoreWebView2NavigationCompletedEventArgs,
) -> windows::core::Result<()> {
    let shell = app.state::<Shell>();
    let mut success = BOOL(0);
    args.IsSuccess(&mut success)?;
    let mut web_error = COREWEBVIEW2_WEB_ERROR_STATUS(0);
    args.WebErrorStatus(&mut web_error)?;
    let mut status = 0i32;
    if let Ok(a2) = args.cast::<ICoreWebView2NavigationCompletedEventArgs2>() {
        let _ = a2.HttpStatusCode(&mut status);
    }
    let mut id = 0u64;
    args.NavigationId(&mut id)?;
    let source = read_str(|p| sender.Source(p));
    let url = Url::parse(&source).ok();
    let downloaded = NAV_DOWNLOADED.with(|d| d.borrow_mut().take_if(|d| *d == id).is_some());
    NAV_IN_FLIGHT.with(|n| {
        n.borrow_mut().take_if(|n| *n == id);
    });
    answered(sender, &shell, id);
    let completion =
        if downloaded { Completion::Ignore } else { classify_completion(success.as_bool(), status, web_error.0) };
    let origin = url.as_ref().and_then(origin::origin_of);
    shell.log.event_with(
        "nav.done",
        json!({ "id": id, "success": success.as_bool(), "status": status, "webError": web_error.0,
                "completion": format!("{completion:?}"), "origin": origin }),
        || json!({ "url": source }),
    );
    let Some(url) = url else { return Ok(()) };
    let shell_nav = shell.nav.lock().map(|p| p.is_shell_navigation(id)).unwrap_or(false);
    match completion {
        Completion::Loaded => {
            // The builder's blank page does not count.
            if url.scheme() != "about" && !FIRST_LOADED.with(|f| f.replace(true)) {
                ui::trace_focus(app, "page-loaded");
            }
            if origin::is_local(&url) {
                return Ok(());
            }
            let may = shell.nav.lock().map(|p| p.may_confirm(&url)).unwrap_or(false);
            if let (true, Some(origin)) = (may, origin) {
                let generation = CONFIRM_GEN.with(|g| {
                    g.set(g.get() + 1);
                    g.get()
                });
                confirm(app, sender.clone(), origin, ConfirmRun { attempt: 0, generation, shell_nav });
            }
        }
        Completion::Failed => {
            // The network, a certificate or a 5xx means the server cannot be reached. A 4xx on a navigation the
            // page started (a link to a missing or forbidden resource) stays as it is; on the shell's own
            // navigation (the configured address) it means the address leads nowhere, and the unreachable page
            // retries and, for an address the user gave, offers to change it. 401 and 407 are sign-in challenges
            // WebView2 answers or shows itself.
            let shell_refused = shell_nav && status >= 400 && status != 401 && status != 407;
            if !origin::is_local(&url) && (status == 0 || status >= 500 || shell_refused) {
                show_unreachable(app, false);
            }
        }
        Completion::Ignore => {}
    }
    Ok(())
}

/// One confirmation attempt for a loaded page.
#[derive(Clone, Copy)]
struct ConfirmRun {
    /// Attempts before this one (retries after a failed ping).
    attempt: u32,
    /// `CONFIRM_GEN` when the page loaded: a later navigation stops the retries.
    generation: u64,
    /// The page is the end of the shell's own navigation (the configured address and its server redirects).
    shell_nav: bool,
}

/// A ping that failed for a reason that may pass (network, a 5xx of a front proxy while the node restarts, a
/// timeout, too many requests). A 200 that does not confirm, or another 4xx, is an answer.
fn transient(result: &std::result::Result<(u16, Vec<u8>), FetchError>) -> bool {
    match result {
        Err(_) => true,
        Ok((status, _)) => *status >= 500 || *status == 408 || *status == 429,
    }
}

/// The confirmation of T1 (a): the shell itself fetches `<origin>/api/v1/ping` through WebView2's network stack and
/// pins the origin only if the node names it as its own `publicOrigin`. A ping that fails for a reason that may pass
/// is tried again with the unreachable page's back-off while the page stays on that origin (the web application
/// is a single page: another full load may not come for hours).
fn confirm(app: &AppHandle, core: ICoreWebView2, origin: String, run: ConfirmRun) {
    let a = app.clone();
    let url = format!("{origin}{PING_PATH}");
    let started = now_ms();
    cdp::fetch(
        core,
        url,
        Box::new(move |result| {
            let shell = a.state::<Shell>();
            let ms = (now_ms() - started).round();
            let retry = transient(&result);
            let outcome = match result {
                Ok((status, body)) => shell
                    .nav
                    .lock()
                    .map(|mut p| p.confirm(&origin, status, &body))
                    .unwrap_or(PinOutcome::NotConfirmed("lock")),
                Err(FetchError::Network(e)) | Err(FetchError::Protocol(e)) => {
                    shell.log.event("origin.ping-failed", json!({ "origin": origin, "error": e, "ms": ms }));
                    PinOutcome::NotConfirmed("fetch")
                }
            };
            shell.log.event(
                "origin.confirm",
                json!({ "origin": origin, "outcome": format!("{outcome:?}"), "ms": ms, "attempt": run.attempt }),
            );
            match outcome {
                PinOutcome::Pinned(pinned) => grant_bridge(&a, &pinned),
                PinOutcome::AlreadyPinned => {
                    // The node answers again: the next outage starts the back-off from the beginning.
                    if let Ok(mut r) = shell.retry.lock() {
                        r.attempt = 0;
                        r.next_at = None;
                        r.generation += 1;
                    }
                }
                PinOutcome::NotConfirmed(_) if retry => schedule_confirm(&a, origin, run),
                PinOutcome::NotConfirmed(reason) => not_a_node(&a, &origin, reason, run),
                PinOutcome::SecondOrigin => {}
            }
        }),
    );
}

fn current_generation() -> u64 {
    CONFIRM_GEN.with(|g| g.get())
}

fn schedule_confirm(app: &AppHandle, origin: String, run: ConfirmRun) {
    let next = ConfirmRun { attempt: run.attempt + 1, ..run };
    let delay = backoff_seconds(next.attempt);
    app.state::<Shell>().log.event("origin.confirm-retry", json!({ "origin": origin, "delayS": delay }));
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_secs(delay));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || {
            let shell = b.state::<Shell>();
            let current = shell.current_origin.lock().ok().and_then(|c| c.clone());
            let still_there = next.generation == current_generation() && current.as_deref() == Some(origin.as_str());
            if let (true, Some(core)) = (still_there, core()) {
                confirm(&b, core, origin, next);
            }
        });
    });
}

/// The ping answered and does not confirm the origin. When that is the address the user typed (the shell's own
/// navigation, on the configured origin, nothing pinned), the address leads to something that is not a Yankı
/// node: the unreachable page says so much and offers to change it. An identity provider reached by redirect, a
/// node an administrator configured, or a node that names another public origin keeps its page.
fn not_a_node(app: &AppHandle, origin: &str, reason: &'static str, run: ConfirmRun) {
    let shell = app.state::<Shell>();
    let Some((address, source)) = shell.configured() else {
        return;
    };
    let configured_origin = origin::origin_of(&address);
    let applies = run.shell_nav
        && run.generation == current_generation()
        && source == crate::address::Source::User
        && shell.pinned().is_none()
        && configured_origin.as_deref() == Some(origin)
        && matches!(reason, "absent" | "json" | "status");
    if applies {
        shell.log.event("origin.not-a-node", json!({ "origin": origin, "reason": reason }));
        show_unreachable(app, false);
    }
}

/// Counts the grants of a run: Tauri 2 adds capabilities but cannot take one back, so a grant after the user changed
/// the address (`reset_pin`) is a new capability beside the earlier one. The earlier origin keeps an ACL entry that
/// is not used: every bridge command checks the pinned origin again, the shell emits its events only to a page on
/// the pinned origin, and the window can no longer navigate there unless the new node sends it.
static GRANTS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

/// Exactly the bridge's commands (and listening to the shell's events), for the pinned origin only.
fn grant_bridge(app: &AppHandle, origin: &str) {
    let shell = app.state::<Shell>();
    let pattern = format!("{origin}/*");
    let n = GRANTS.fetch_add(1, Ordering::Relaxed);
    let id = if n == 0 { "node-origin".to_string() } else { format!("node-origin-{n}") };
    let capability = CapabilityBuilder::new(id)
        .remote(pattern.clone())
        .local(false)
        .window(WINDOW)
        .permission("core:event:allow-listen")
        .permission("core:event:allow-unlisten")
        .permission("allow-desktop-hello")
        .permission("allow-desktop-notify")
        .permission("allow-desktop-clear-notifications")
        .permission("allow-desktop-set-unread")
        .permission("allow-desktop-open-external")
        .permission("allow-desktop-update-status")
        .permission("allow-desktop-update-check")
        .permission("allow-desktop-set-pending")
        // Version 2 (ring.rs).
        .permission("allow-desktop-ring")
        .permission("allow-desktop-ring-end")
        .permission("allow-desktop-set-in-call");
    match app.add_capability(capability) {
        Ok(()) => shell.log.event("bridge.granted", json!({ "origin": origin })),
        Err(e) => {
            shell.log.event("bridge.grant-failed", json!({ "error": e.to_string() }));
            return;
        }
    }
    if let Some((address, _)) = shell.configured() {
        shell.remember_pin(&address, origin);
    }
    if let Ok(mut r) = shell.retry.lock() {
        r.attempt = 0;
        r.next_at = None;
        r.generation += 1;
    }
    if let Some(window) = app.get_webview_window(WINDOW) {
        let _ = window.eval(format!("dispatchEvent(new Event('{READY_EVENT}'))"));
    }
    let pending = shell.pending_path.lock().ok().and_then(|mut p| p.take());
    if let Some(path) = pending {
        open_path(app, path);
    }
}

/// Starts a navigation of the shell itself (allowed by the policy once).
pub fn navigate(app: &AppHandle, url: Url) {
    let a = app.clone();
    let _ = app.run_on_main_thread(move || {
        if let Some(core) = core() {
            navigate_now(&a, &core, &url);
        }
    });
}

fn navigate_now(app: &AppHandle, core: &ICoreWebView2, url: &Url) {
    let shell = app.state::<Shell>();
    if let Ok(mut p) = shell.nav.lock() {
        p.expect_shell_navigation(url);
    }
    if let Err(e) = unsafe { core.Navigate(&HSTRING::from(url.as_str())) } {
        shell.log.event("nav.shell-failed", json!({ "hresult": format!("{:#x}", e.code().0) }));
    }
}

pub fn local_page(name: &str) -> Url {
    Url::parse(&format!("{LOCAL_ORIGIN}/{name}")).expect("local page url")
}

/// The configured address, or the setup page when there is none.
pub fn start_url(shell: &Shell) -> Url {
    match &*shell.address.lock().expect("address lock") {
        AddressState::Configured(url, _) => url.clone(),
        AddressState::InvalidPolicy => local_page("unreachable.html"),
        AddressState::Missing => local_page("setup.html"),
    }
}

/// Shows the "server cannot be reached" page and schedules the next attempt (`now`: try at once).
pub fn show_unreachable(app: &AppHandle, now: bool) {
    let shell = app.state::<Shell>();
    let (generation, delay) = {
        let mut r = shell.retry.lock().expect("retry lock");
        r.attempt += 1;
        r.generation += 1;
        let delay = if now { 0 } else { backoff_seconds(r.attempt) * 1000 };
        r.next_at = Some(now_ms() + delay as f64);
        (r.generation, delay)
    };
    shell.log.event("unreachable.scheduled", json!({ "delayMs": delay }));
    let on_page = shell.current_origin.lock().ok().and_then(|c| c.clone()).as_deref() == Some(LOCAL_ORIGIN);
    if !on_page || !now {
        navigate(app, local_page("unreachable.html"));
    }
    schedule_probe(app, generation, delay);
}

fn schedule_probe(app: &AppHandle, generation: u64, delay_ms: u64) {
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(delay_ms));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || probe(&b, generation));
    });
}

/// One attempt: is the configured address answering at all (any HTTP status)? Then load it; otherwise wait longer.
fn probe(app: &AppHandle, generation: u64) {
    let shell = app.state::<Shell>();
    if shell.retry.lock().map(|r| r.generation != generation).unwrap_or(true) {
        return;
    }
    let Some((address, _)) = shell.configured() else {
        return;
    };
    let Some(core) = core() else { return };
    let Some(origin) = origin::origin_of(&address) else {
        return;
    };
    let a = app.clone();
    cdp::fetch(
        core,
        format!("{origin}{PING_PATH}"),
        Box::new(move |result| {
            let shell = a.state::<Shell>();
            if shell.retry.lock().map(|r| r.generation != generation).unwrap_or(true) {
                return;
            }
            // A 5xx (a front proxy without its node) is no node yet: wait longer, as for a network failure.
            let failure = match &result {
                Err(FetchError::Network(e)) => Some(e.clone()),
                Ok((status, _)) if *status >= 500 => Some(format!("http {status}")),
                _ => None,
            };
            match failure {
                Some(e) => {
                    shell.log.event("unreachable.probe", json!({ "reachable": false, "error": e }));
                    let (next_generation, delay) = {
                        let mut r = shell.retry.lock().expect("retry lock");
                        r.attempt += 1;
                        r.generation += 1;
                        let delay = backoff_seconds(r.attempt) * 1000;
                        r.next_at = Some(now_ms() + delay as f64);
                        (r.generation, delay)
                    };
                    schedule_probe(&a, next_generation, delay);
                }
                None => {
                    // An answer, or a protocol failure that says nothing about the server: try the page itself.
                    shell
                        .log
                        .event("unreachable.probe", json!({ "reachable": true, "protocolError": result.is_err() }));
                    if let Ok(mut r) = shell.retry.lock() {
                        r.next_at = None;
                    }
                    navigate(&a, address);
                }
            }
        }),
    );
}

// ---- shell to page ---------------------------------------------------------------------------------------------------

/// Opens an application path (`links::is_app_path`): through the page when it listens, else by navigating the
/// pinned origin, else once the origin is pinned.
pub fn open_path(app: &AppHandle, path: String) {
    let shell = app.state::<Shell>();
    if !links::is_app_path(&path) {
        return;
    }
    let pinned = shell.pinned();
    if shell.page_ready.load(Ordering::Relaxed) && shell.on_pinned_origin() {
        let _ = app.emit_to(WINDOW, OPEN_EVENT, json!({ "path": path }));
        shell.log.event("open.page", json!({}));
    } else if let Some(origin) = pinned {
        if let Ok(url) = Url::parse(&format!("{origin}{path}")) {
            shell.log.event("open.navigate", json!({}));
            navigate(app, url);
        }
    } else if let Ok(mut p) = shell.pending_path.lock() {
        *p = Some(path);
        shell.log.event("open.pending", json!({}));
    }
}

// ---- permissions -----------------------------------------------------------------------------------------------------

/// The oldest WebView2 runtime that has every interface the media rules use: `ICoreWebView2_27` (the start of a screen
/// capture) came last, with SDK 1.0.2903.40; `ICoreWebView2Frame3`, `ICoreWebView2Profile4` and
/// `ICoreWebView2PermissionRequestedEventArgs3` are older (docs/operations.md 16).
const MEDIA_MIN_RUNTIME: &str = "130.0.2903.40";

/// One line at start when the runtime lacks an interface the media rules need. Camera and microphone then fail closed
/// (media.rs); a screen capture is not watched at all (`capture.unsupported`): any frame reaches WebView2's picker.
unsafe fn media_runtime_check(app: &AppHandle, core: &ICoreWebView2) {
    let mut missing = Vec::new();
    if core.cast::<ICoreWebView2_4>().is_err() {
        missing.push("ICoreWebView2_4");
    }
    if core
        .cast::<ICoreWebView2_13>()
        .and_then(|c| c.Profile())
        .and_then(|p| p.cast::<ICoreWebView2Profile4>())
        .is_err()
    {
        missing.push("ICoreWebView2Profile4");
    }
    if core.cast::<ICoreWebView2_27>().is_err() {
        missing.push("ICoreWebView2_27");
    }
    // The page offers screen sharing only where the shell keeps it to the main frame (bridge.rs, `screenShare`).
    SCREEN_SHARE_GUARDED.store(missing.is_empty(), Ordering::Relaxed);
    if !missing.is_empty() {
        app_log(
            app,
            "media.runtime-too-old",
            json!({ "severity": "warning", "missing": missing, "needs": MEDIA_MIN_RUNTIME }),
        );
    }
}

/// Whether this run's runtime has every interface the media rules use (`media_runtime_check`): a screen capture is
/// kept to the pinned main frame. False until the check ran, and on an older runtime.
static SCREEN_SHARE_GUARDED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// Whether the page may offer screen sharing here (the hello's `screenShare`).
pub fn screen_share_guarded() -> bool {
    SCREEN_SHARE_GUARDED.load(Ordering::Relaxed)
}

fn media_kind(kind: COREWEBVIEW2_PERMISSION_KIND) -> Option<&'static str> {
    match kind {
        COREWEBVIEW2_PERMISSION_KIND_CAMERA => Some("camera"),
        COREWEBVIEW2_PERMISSION_KIND_MICROPHONE => Some("microphone"),
        _ => None,
    }
}

/// The answer is for this request only: WebView2 would otherwise save it in the profile, and the event would not come
/// again (media.rs). False: the runtime cannot be told, and camera and microphone are refused (`unsaved`).
unsafe fn not_saved(args: &ICoreWebView2PermissionRequestedEventArgs) -> bool {
    args.cast::<ICoreWebView2PermissionRequestedEventArgs3>().and_then(|a3| a3.SetSavesInProfile(false)).is_ok()
}

/// The web view's event. For a frame's request it reports the top-level document's origin, so camera and microphone
/// reach it only from the main frame once every frame's own event is guarded (`guard_frame`).
unsafe fn on_permission(
    app: &AppHandle,
    args: &ICoreWebView2PermissionRequestedEventArgs,
) -> windows::core::Result<()> {
    let shell = app.state::<Shell>();
    let uri = read_str(|p| args.Uri(p));
    let mut kind = COREWEBVIEW2_PERMISSION_KIND(0);
    args.PermissionKind(&mut kind)?;
    let origin = Url::parse(&uri).ok().and_then(|u| origin::origin_of(&u));
    let pinned = shell.pinned();
    let on_pinned = origin.is_some() && origin == pinned;
    if let Some(name) = media_kind(kind) {
        let not_saved = not_saved(args);
        let (answer, reason) = media::media_answer(media::MediaRequest {
            on_pinned,
            frames_guarded: FRAMES_GUARDED.with(|g| g.get()),
            cleared: MEDIA_CLEARED.with(|c| c.get()),
            not_saved,
            auto_grant: MEDIA_AUTO_GRANT.load(Ordering::Relaxed),
        });
        match answer {
            media::MediaAnswer::Grant => args.SetState(COREWEBVIEW2_PERMISSION_STATE_ALLOW)?,
            media::MediaAnswer::Deny => args.SetState(COREWEBVIEW2_PERMISSION_STATE_DENY)?,
            // WebView2's own question, as in a browser. `SavesInProfile(false)` is set for it too; whether WebView2
            // keeps the person's answer to its own question is what the CI probe's `ask` step settles. Until then the
            // clear at every start is what is shown to hold.
            media::MediaAnswer::Ask => {}
        }
        shell.log.event(
            "permission",
            json!({ "device": name, "level": "webview", "answer": answer.name(), "reason": reason, "origin": origin,
                    "notSaved": not_saved }),
        );
        return Ok(());
    }
    // Notifications go through the bridge; nothing is granted to any other origin.
    let deny = !on_pinned || kind == COREWEBVIEW2_PERMISSION_KIND_NOTIFICATIONS;
    if deny {
        args.SetState(COREWEBVIEW2_PERMISSION_STATE_DENY)?;
    }
    shell.log.event("permission", json!({ "kind": kind.0, "denied": deny, "origin": origin }));
    Ok(())
}

/// A frame of the main document (and, through its event, every frame inside it): camera and microphone are refused
/// here, whatever the frame's origin, before the web view's event can see the request.
unsafe fn guard_frame(app: &AppHandle, frame: &ICoreWebView2Frame) {
    let Ok(f3) = frame.cast::<ICoreWebView2Frame3>() else {
        unguarded(app, "frame3");
        return;
    };
    let a = app.clone();
    let mut token = 0i64;
    let added = f3.add_PermissionRequested(
        &FramePermissionRequestedEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            on_frame_permission(&a, &args)
        })),
        &mut token,
    );
    if added.is_err() {
        unguarded(app, "add");
    }
}

/// A frame whose requests the shell cannot see first: from now on this web view gives camera and microphone to nobody.
fn unguarded(app: &AppHandle, reason: &str) {
    FRAMES_GUARDED.with(|g| g.set(false));
    app_log(app, "permission.frames-unguarded", json!({ "reason": reason }));
}

unsafe fn on_frame_permission(
    app: &AppHandle,
    args: &ICoreWebView2PermissionRequestedEventArgs2,
) -> windows::core::Result<()> {
    let mut kind = COREWEBVIEW2_PERMISSION_KIND(0);
    args.PermissionKind(&mut kind)?;
    let Some(name) = media_kind(kind) else {
        // Anything else goes on to the web view's event, as before.
        return Ok(());
    };
    let uri = read_str(|p| args.Uri(p));
    let origin = Url::parse(&uri).ok().and_then(|u| origin::origin_of(&u));
    let not_saved = not_saved(args);
    args.SetState(COREWEBVIEW2_PERMISSION_STATE_DENY)?;
    // The web view's event is not raised for it any more (its origin there would be the page's).
    args.SetHandled(true)?;
    app_log(
        app,
        "permission",
        json!({ "device": name, "level": "frame", "answer": "deny", "reason": "frame", "origin": origin,
                "notSaved": not_saved }),
    );
    Ok(())
}

/// Clears the camera and microphone answers the profile holds (an older build, WebView2's own question), then runs
/// `then` (the first navigation): once every clear completed, or after `CLEAR_BOUND_MS` whatever happened. Camera and
/// microphone are refused until the clear completed with every answer reset, and for good in this web view when it
/// failed, could not be listed or is not supported (`permission.clear-failed`): a saved "allow" that may still be there
/// would otherwise let the page and its frames past the shell's rule.
unsafe fn clear_saved_media(app: &AppHandle, core: &ICoreWebView2, then: impl FnOnce(&ICoreWebView2) + 'static) {
    let gen = CLEAR_GEN.with(|g| {
        g.set(g.get() + 1);
        g.get()
    });
    MEDIA_CLEARED.with(|c| c.set(false));
    let c = core.clone();
    CLEAR_GATE.with(|g| *g.borrow_mut() = Some((gen, Box::new(move || then(&c)))));
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(CLEAR_BOUND_MS));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || {
            if CLEAR_GATE.with(|g| g.borrow().as_ref().is_some_and(|(g, _)| *g == gen)) {
                // The navigation goes on; camera and microphone wait for the clear (MEDIA_CLEARED).
                app_log(&b, "permission.clear-timeout", json!({ "boundMs": CLEAR_BOUND_MS }));
                open_clear_gate(gen);
            }
        });
    });
    let profile =
        core.cast::<ICoreWebView2_13>().and_then(|c| c.Profile()).and_then(|p| p.cast::<ICoreWebView2Profile4>());
    let Ok(profile) = profile else {
        app_log(app, "permission.clear-unsupported", json!({}));
        clear_failed(app, gen, "unsupported");
        return;
    };
    if test_saved_allow(app, &profile, gen) {
        return;
    }
    let a = app.clone();
    let p = profile.clone();
    let listed = profile.GetNonDefaultPermissionSettings(&GetNonDefaultPermissionSettingsCompletedHandler::create(
        Box::new(move |hr, list| {
            let list = match (hr, list) {
                (Ok(()), Some(list)) => list,
                _ => {
                    app_log(&a, "permission.saved", json!({ "error": "list" }));
                    clear_failed(&a, gen, "list");
                    return Ok(());
                }
            };
            let mut found = Vec::new();
            let mut n = 0u32;
            let mut whole = list.Count(&mut n).is_ok();
            for i in 0..n {
                let Ok(item) = list.GetValueAtIndex(i) else {
                    whole = false;
                    continue;
                };
                let mut kind = COREWEBVIEW2_PERMISSION_KIND(0);
                if item.PermissionKind(&mut kind).is_err() {
                    whole = false;
                    continue;
                }
                if media_kind(kind).is_some() {
                    found.push((kind, read_str(|p| item.PermissionOrigin(p))));
                }
            }
            app_log(&a, "permission.saved", json!({ "media": found.len() }));
            if !whole {
                // An entry that could not be read may be a saved camera or microphone answer.
                clear_failed(&a, gen, "list");
                return Ok(());
            }
            if found.is_empty() {
                clear_done(gen);
                return Ok(());
            }
            let left = std::rc::Rc::new(Cell::new(found.len()));
            let failed = std::rc::Rc::new(Cell::new(false));
            let finish = {
                let (a, left, failed) = (a.clone(), left.clone(), failed.clone());
                move |ok: bool| {
                    if !ok {
                        failed.set(true);
                    }
                    left.set(left.get() - 1);
                    if left.get() == 0 {
                        if failed.get() {
                            clear_failed(&a, gen, "cleared");
                        } else {
                            clear_done(gen);
                        }
                    }
                }
            };
            let finish = std::rc::Rc::new(finish);
            for (kind, origin) in found {
                let (b, f) = (a.clone(), finish.clone());
                let started = p.SetPermissionState(
                    kind,
                    &HSTRING::from(origin.as_str()),
                    COREWEBVIEW2_PERMISSION_STATE_DEFAULT,
                    &SetPermissionStateCompletedHandler::create(Box::new(move |hr| {
                        app_log(&b, "permission.cleared", json!({ "device": media_kind(kind), "ok": hr.is_ok() }));
                        f(hr.is_ok());
                        Ok(())
                    })),
                );
                if started.is_err() {
                    app_log(&a, "permission.cleared", json!({ "device": media_kind(kind), "ok": false }));
                    finish(false);
                }
            }
            Ok(())
        }),
    ));
    if listed.is_err() {
        app_log(app, "permission.saved", json!({ "error": "list" }));
        clear_failed(app, gen, "list");
    }
}

/// The clear of generation `gen` completed and nothing saved is left: camera and microphone follow the rule again.
fn clear_done(gen: u64) {
    if CLEAR_GEN.with(|g| g.get()) == gen {
        MEDIA_CLEARED.with(|c| c.set(true));
    }
    open_clear_gate(gen);
}

/// The clear of generation `gen` did not complete: this web view gives camera and microphone to nobody.
fn clear_failed(app: &AppHandle, gen: u64, reason: &str) {
    if CLEAR_GEN.with(|g| g.get()) == gen {
        app_log(app, "permission.clear-failed", json!({ "reason": reason, "media": "refused" }));
    }
    open_clear_gate(gen);
}

/// Starts what `clear_saved_media` of generation `gen` held back, once; a later web view's gate is left alone.
fn open_clear_gate(gen: u64) {
    let go = CLEAR_GATE.with(|g| {
        let mut g = g.borrow_mut();
        if g.as_ref().is_some_and(|(held, _)| *held == gen) {
            g.take()
        } else {
            None
        }
    });
    if let Some((_, go)) = go {
        go();
    }
}

/// A test run's older build (`--test-media-saved-allow`): instead of clearing, camera and microphone are saved as
/// allowed for the configured address's origin, as WebView2 saved a person's "allow" before m5-shell-media. True: the
/// gate opens when that is done (the run then counts as cleared: the scenario shows that no event comes at all).
#[cfg(feature = "test-run")]
unsafe fn test_saved_allow(app: &AppHandle, profile: &ICoreWebView2Profile4, gen: u64) -> bool {
    let shell = app.state::<Shell>();
    if !shell.config.test_media.saved_allow {
        return false;
    }
    let Some(origin) = shell.configured().and_then(|(a, _)| origin::origin_of(&a)) else {
        clear_done(gen);
        return true;
    };
    let left = std::rc::Rc::new(Cell::new(2usize));
    for kind in [COREWEBVIEW2_PERMISSION_KIND_CAMERA, COREWEBVIEW2_PERMISSION_KIND_MICROPHONE] {
        let (b, n) = (app.clone(), left.clone());
        let started = profile.SetPermissionState(
            kind,
            &HSTRING::from(origin.as_str()),
            COREWEBVIEW2_PERMISSION_STATE_ALLOW,
            &SetPermissionStateCompletedHandler::create(Box::new(move |hr| {
                app_log(&b, "test.media-saved", json!({ "device": media_kind(kind), "ok": hr.is_ok() }));
                n.set(n.get() - 1);
                if n.get() == 0 {
                    clear_done(gen);
                }
                Ok(())
            })),
        );
        if started.is_err() {
            left.set(left.get() - 1);
        }
    }
    if left.get() == 0 {
        clear_done(gen);
    }
    true
}

#[cfg(not(feature = "test-run"))]
#[inline(always)]
unsafe fn test_saved_allow(_app: &AppHandle, _profile: &ICoreWebView2Profile4, _gen: u64) -> bool {
    false
}

// ---- screen capture --------------------------------------------------------------------------------------------------

/// T14 (b): a capture goes on to WebView2's picker only from the pinned origin's main frame; everything else is
/// cancelled before the picker opens. `OriginalSourceFrameInfo` names the frame that asked (unlike the permission
/// event), so the web view's one handler is enough.
unsafe fn on_capture(app: &AppHandle, args: &ICoreWebView2ScreenCaptureStartingEventArgs) -> windows::core::Result<()> {
    let shell = app.state::<Shell>();
    let (source, kind) = match args.OriginalSourceFrameInfo() {
        Ok(info) => {
            let source = read_str(|p| info.Source(p));
            let mut kind = COREWEBVIEW2_FRAME_KIND_UNKNOWN;
            if let Ok(info2) = info.cast::<ICoreWebView2FrameInfo2>() {
                let _ = info2.FrameKind(&mut kind);
            }
            (source, kind)
        }
        Err(_) => (String::new(), COREWEBVIEW2_FRAME_KIND_UNKNOWN),
    };
    let origin = Url::parse(&source).ok().and_then(|u| origin::origin_of(&u));
    let main = kind == COREWEBVIEW2_FRAME_KIND_MAIN_FRAME;
    let on_pinned = origin.is_some() && origin == shell.pinned();
    let refusal = media::capture_refusal(main, on_pinned);
    let held = refusal.is_none() && capture_held(&shell);
    args.SetCancel(refusal.is_some() || held)?;
    shell.log.event(
        "capture.starting",
        json!({ "frameKind": kind.0, "mainFrame": main, "origin": origin,
                "decision": if refusal.is_some() { "cancel" } else { "proceed" }, "reason": refusal, "held": held }),
    );
    Ok(())
}

/// A test run stops a capture that would go on at the event (no picker opens on a person's machine), unless it was
/// started with `--test-capture-picker` (the CI probe).
#[cfg(feature = "test-run")]
fn capture_held(shell: &Shell) -> bool {
    shell.config.test && !shell.config.test_media.capture_picker
}

#[cfg(not(feature = "test-run"))]
#[inline(always)]
fn capture_held(_shell: &Shell) -> bool {
    false
}

// ---- downloads -------------------------------------------------------------------------------------------------------

unsafe fn on_download_starting(
    app: &AppHandle,
    args: &ICoreWebView2DownloadStartingEventArgs,
) -> windows::core::Result<()> {
    let shell = app.state::<Shell>();
    let op = args.DownloadOperation()?;
    // A navigation that became this download ends "failed"; it is not the server failing.
    if let Some(id) = NAV_IN_FLIGHT.with(|n| *n.borrow()) {
        NAV_DOWNLOADED.with(|d| *d.borrow_mut() = Some(id));
    }
    let uri = read_str(|p| op.Uri(p));
    let proposed = read_str(|p| args.ResultFilePath(p));
    let proposed_name =
        PathBuf::from(&proposed).file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    let name = downloads::safe_name(&proposed_name);
    let dir = shell
        .config
        .test_download_dir
        .clone()
        .or_else(crate::seams::downloads_folder)
        .unwrap_or_else(|| shell.paths.data.join("Downloads"));
    let _ = std::fs::create_dir_all(&dir);
    // A path is taken when it is on disk or held by a download still in flight (WebView2 writes to a temporary
    // file and creates the final one only at the end).
    let path = downloads::free_path(&dir, &name, |p| {
        p.exists() || DOWNLOADS.with(|d| d.borrow().values().any(|dl| dl.path.as_path() == p))
    });
    args.SetResultFilePath(&HSTRING::from(path.as_os_str()))?;
    // Handled: WebView2's own download window stays closed; the shell shows the progress.
    args.SetHandled(true)?;
    let url_path = Url::parse(&uri).map(|u| u.path().to_string()).unwrap_or_default();
    let needs_consent = downloads::needs_consent(&proposed_name, &url_path);
    let id = shell.next_download.fetch_add(1, Ordering::Relaxed);
    shell.log.event_with(
        "download.start",
        json!({ "id": id, "needsConsent": needs_consent }),
        || json!({ "path": path, "url": uri }),
    );

    let mut token = 0i64;
    let a = app.clone();
    op.add_BytesReceivedChanged(
        &BytesReceivedChangedEventHandler::create(Box::new(move |_, _| {
            on_download_progress(&a, id);
            Ok(())
        })),
        &mut token,
    )?;
    let a = app.clone();
    op.add_StateChanged(
        &StateChangedEventHandler::create(Box::new(move |_, _| {
            on_download_state(&a, id);
            Ok(())
        })),
        &mut token,
    )?;
    DOWNLOADS.with(|d| {
        d.borrow_mut().insert(id, Download { path, name, needs_consent, held_watch: false, op });
    });
    update_progress(app);
    Ok(())
}

fn update_progress(app: &AppHandle) {
    let (received, total, active) = DOWNLOADS.with(|d| {
        d.borrow().values().fold((0i64, 0i64, 0usize), |(r, t, n), dl| unsafe {
            let (mut got, mut size) = (0i64, 0i64);
            let _ = dl.op.BytesReceived(&mut got);
            let _ = dl.op.TotalBytesToReceive(&mut size);
            (r + got, t + size.max(0), n + 1)
        })
    });
    let Some(window) = app.get_webview_window(WINDOW) else {
        return;
    };
    let state = if active == 0 {
        tauri::window::ProgressBarState { status: Some(tauri::window::ProgressBarStatus::None), progress: None }
    } else if total > 0 {
        let pct = ((received.min(total) * 100) / total) as u64;
        tauri::window::ProgressBarState { status: Some(tauri::window::ProgressBarStatus::Normal), progress: Some(pct) }
    } else {
        tauri::window::ProgressBarState {
            status: Some(tauri::window::ProgressBarStatus::Indeterminate),
            progress: None,
        }
    };
    let _ = window.set_progress_bar(state);
}

fn on_download_progress(app: &AppHandle, id: u64) {
    update_progress(app);
    // All bytes are in but the download does not finish: WebView2's file check is holding it. Watch it once.
    let complete_bytes = DOWNLOADS.with(|d| {
        let mut d = d.borrow_mut();
        let Some(dl) = d.get_mut(&id) else {
            return false;
        };
        let (mut got, mut size) = (0i64, 0i64);
        unsafe {
            let _ = dl.op.BytesReceived(&mut got);
            let _ = dl.op.TotalBytesToReceive(&mut size);
        }
        if size > 0 && got >= size && !dl.held_watch {
            dl.held_watch = true;
            true
        } else {
            false
        }
    });
    if complete_bytes {
        let a = app.clone();
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_secs(15));
            let b = a.clone();
            let _ = a.run_on_main_thread(move || cancel_if_held(&b, id));
        });
    }
}

fn cancel_if_held(app: &AppHandle, id: u64) {
    let held = DOWNLOADS.with(|d| {
        d.borrow().get(&id).is_some_and(|dl| unsafe {
            let mut state = COREWEBVIEW2_DOWNLOAD_STATE(0);
            let _ = dl.op.State(&mut state);
            state == COREWEBVIEW2_DOWNLOAD_STATE_IN_PROGRESS && CHECKS.with(|c| !c.borrow().contains_key(&id))
        })
    });
    if !held {
        return;
    }
    let shell = app.state::<Shell>();
    shell.log.event("download.held", json!({ "id": id }));
    let name = DOWNLOADS.with(|d| d.borrow().get(&id).map(|dl| dl.name.clone())).unwrap_or_default();
    DOWNLOADS.with(|d| {
        if let Some(dl) = d.borrow().get(&id) {
            let _ = unsafe { dl.op.Cancel() };
        }
    });
    let s = shell.strings;
    shell.notifier.show(
        Notice {
            group: Group::Downloads,
            tag: format!("d{id}"),
            title: s.download_failed_title.to_string(),
            body: fill(s.download_held_body, "name", &name),
        },
        activate_window(app),
    );
}

fn on_download_state(app: &AppHandle, id: u64) {
    let shell = app.state::<Shell>();
    let finished = DOWNLOADS.with(|d| {
        let d = d.borrow();
        let dl = d.get(&id)?;
        let mut state = COREWEBVIEW2_DOWNLOAD_STATE(0);
        let mut reason = COREWEBVIEW2_DOWNLOAD_INTERRUPT_REASON(0);
        unsafe {
            let _ = dl.op.State(&mut state);
            let _ = dl.op.InterruptReason(&mut reason);
        }
        (state != COREWEBVIEW2_DOWNLOAD_STATE_IN_PROGRESS).then(|| (state, reason, dl.path.clone(), dl.name.clone()))
    });
    let Some((state, reason, path, name)) = finished else {
        update_progress(app);
        return;
    };
    DOWNLOADS.with(|d| d.borrow_mut().remove(&id));
    update_progress(app);
    let completed = state == COREWEBVIEW2_DOWNLOAD_STATE_COMPLETED;
    shell.log.event_with(
        "download.finished",
        json!({ "id": id, "completed": completed, "interruptReason": reason.0 }),
        || json!({ "path": path }),
    );
    let s = shell.strings;
    if completed {
        let opener_app = app.clone();
        let reveal_path = path.clone();
        shell.notifier.show(
            Notice {
                group: Group::Downloads,
                tag: format!("d{id}"),
                title: s.download_done_title.to_string(),
                body: fill(s.download_done_body, "name", &name),
            },
            Arc::new(move || opener_app.state::<Shell>().opener.reveal(&reveal_path)),
        );
    } else if reason != COREWEBVIEW2_DOWNLOAD_INTERRUPT_REASON_USER_CANCELED {
        shell.notifier.show(
            Notice {
                group: Group::Downloads,
                tag: format!("d{id}"),
                title: s.download_failed_title.to_string(),
                body: name,
            },
            activate_window(app),
        );
    }
}

/// WebView2's file-type check: for a type that can run code the user decides; for the rest WebView2's own policy.
unsafe fn on_save_check(
    app: &AppHandle,
    args: ICoreWebView2SaveFileSecurityCheckStartingEventArgs,
) -> windows::core::Result<()> {
    let shell = app.state::<Shell>();
    let file = read_str(|p| args.FilePath(p));
    let found = DOWNLOADS.with(|d| {
        d.borrow()
            .iter()
            .find(|(_, dl)| dl.path.to_string_lossy().eq_ignore_ascii_case(&file))
            .map(|(id, dl)| (*id, dl.needs_consent, dl.name.clone()))
    });
    let Some((id, true, name)) = found else {
        shell.log.event("download.check", json!({ "known": found.is_some(), "asked": false }));
        return Ok(());
    };
    let deferral = args.GetDeferral()?;
    CHECKS.with(|c| c.borrow_mut().insert(id, (args, deferral)));
    let owner = app
        .get_webview_window(WINDOW)
        .filter(|w| w.is_visible().unwrap_or(false))
        .and_then(|w| w.hwnd().ok())
        .map(|h| h.0 as isize);
    let prompter = shell.prompter.clone();
    let title = shell.strings.download_prompt_title.to_string();
    let body = fill(shell.strings.download_prompt_body, "name", &name);
    let a = app.clone();
    // The question blocks its own thread, never the UI thread; the answer is applied back on the UI thread.
    std::thread::spawn(move || {
        let yes = prompter.ask(owner, &title, &body);
        let b = a.clone();
        let _ = a.run_on_main_thread(move || {
            let shell = b.state::<Shell>();
            if let Some((args, deferral)) = CHECKS.with(|c| c.borrow_mut().remove(&id)) {
                unsafe {
                    if yes {
                        let _ = args.SetSuppressDefaultPolicy(true);
                    } else {
                        let _ = args.SetCancelSave(true);
                    }
                    let _ = deferral.Complete();
                }
            }
            shell.log.event("download.check", json!({ "id": id, "known": true, "asked": true, "saved": yes }));
        });
    });
    Ok(())
}

/// A notice click that only brings the window up.
pub fn activate_window(app: &AppHandle) -> crate::seams::OnActivate {
    let a = app.clone();
    Arc::new(move || {
        let b = a.clone();
        let _ = a.run_on_main_thread(move || ui::show_window(&b, ui::ShowCause::PersonAct));
    })
}

/// Logs what the shell's WebView2 says about itself (test runs only): outside drops, the default download window,
/// the window's bounds, whether it is shown and whether it holds the focus (and which process does).
pub fn probe_state(app: &AppHandle) {
    let Some(window) = app.get_webview_window(WINDOW) else {
        return;
    };
    let a = app.clone();
    let position = window.outer_position().ok().map(|p| (p.x, p.y));
    let size = window.inner_size().ok().map(|s| (s.width, s.height));
    let visible = window.is_visible().unwrap_or(false);
    let maximized = window.is_maximized().unwrap_or(false);
    let hwnd = window.hwnd().ok().map(|h| h.0 as isize);
    let _ = window.with_webview(move |wv| unsafe {
        use webview2_com::Microsoft::Web::WebView2::Win32::{ICoreWebView2Controller4, ICoreWebView2_9};
        let mut external_drop = BOOL(-1);
        if let Ok(c4) = wv.controller().cast::<ICoreWebView2Controller4>() {
            let _ = c4.AllowExternalDrop(&mut external_drop);
        }
        let mut dialog = BOOL(-1);
        if let Ok(w9) = wv.controller().CoreWebView2().and_then(|c| c.cast::<ICoreWebView2_9>()) {
            let _ = w9.IsDefaultDownloadDialogOpen(&mut dialog);
        }
        use windows::Win32::UI::WindowsAndMessaging::{
            GetForegroundWindow, GetWindowPlacement, GetWindowThreadProcessId, IsZoomed, WINDOWPLACEMENT,
        };
        let fg = GetForegroundWindow();
        let foreground = fg.0 as isize;
        // Which process holds the foreground (0: none): tells a hand-off Windows refused from a fault of the shell.
        let mut foreground_pid = 0u32;
        if !fg.is_invalid() {
            GetWindowThreadProcessId(fg, Some(&mut foreground_pid));
        }
        let raw = windows::Win32::Foundation::HWND(hwnd.unwrap_or(0) as _);
        let zoomed = IsZoomed(raw).as_bool();
        let mut placement =
            WINDOWPLACEMENT { length: std::mem::size_of::<WINDOWPLACEMENT>() as u32, ..Default::default() };
        let normal = GetWindowPlacement(raw, &mut placement).is_ok().then(|| {
            let r = placement.rcNormalPosition;
            (r.left, r.top, r.right - r.left, r.bottom - r.top)
        });
        let shell = a.state::<Shell>();
        shell.log.event(
            "probe",
            json!({ "allowExternalDrop": external_drop.0, "defaultDownloadDialogOpen": dialog.0, "position": position,
                    "size": size, "visible": visible, "foreground": hwnd == Some(foreground),
                    "foregroundPid": foreground_pid, "pid": std::process::id(),
                    "maximized": maximized, "zoomed": zoomed, "normal": normal,
                    "pinned": shell.pinned(), "unread": shell.unread(), "active": shell.presence.is_active(),
                    "pending": shell.page_pending(), "inCall": shell.calls.in_call().is_some() }),
        );
    });
}

// ---- the proxy resolver's fall-back (resolver.rs) ---------------------------------------------------------------------

/// The run's first navigation to the node started: in a run with the switch, the deadline starts.
fn watch_first_navigation(app: &AppHandle, id: u64) {
    let shell = app.state::<Shell>();
    if !shell.resolver.on_nav_start(id) {
        return;
    }
    WATCH_AT.with(|w| w.set(now_ms()));
    schedule_resolver_check(app, id);
}

fn watch_epoch() -> u64 {
    WATCH_EPOCH.with(|e| e.get())
}

fn schedule_resolver_check(app: &AppHandle, id: u64) {
    let delay = app.state::<Shell>().resolver.next_check();
    let epoch = watch_epoch();
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(delay));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || {
            if epoch == watch_epoch() && b.state::<Shell>().resolver.waiting() == Some(id) {
                resolver_check(&b, id, "deadline");
            }
        });
    });
}

fn waited_ms() -> f64 {
    (now_ms() - WATCH_AT.with(|w| w.get())).round()
}

/// Watches the engine's network from before the first navigation until its answer (resolver.rs, "Nothing came back");
/// `then` runs once `Network.enable` answered, or failed, or did not answer within `ENABLE_BOUND_MS` (the watch is then
/// unknown and the navigation goes on: a DevTools call that never completes must not hold the first page).
unsafe fn watch_network(app: &AppHandle, core: &ICoreWebView2, then: impl FnOnce(&ICoreWebView2) + 'static) {
    NET_SENT.with(|s| s.set(false));
    NET_UNKNOWN.with(|u| u.set(false));
    match core.GetDevToolsProtocolEventReceiver(&HSTRING::from("Network.requestWillBeSentExtraInfo")) {
        Ok(receiver) => {
            let mut token = 0i64;
            let added = receiver.add_DevToolsProtocolEventReceived(
                &DevToolsProtocolEventReceivedEventHandler::create(Box::new(|_, _| {
                    NET_SENT.with(|s| s.set(true));
                    Ok(())
                })),
                &mut token,
            );
            if added.is_err() {
                NET_UNKNOWN.with(|u| u.set(true));
            }
        }
        Err(_) => NET_UNKNOWN.with(|u| u.set(true)),
    }
    let c = core.clone();
    PENDING_NAV.with(|p| *p.borrow_mut() = Some(Box::new(move || then(&c))));
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(resolver::ENABLE_BOUND_MS));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || {
            if PENDING_NAV.with(|p| p.borrow().is_some()) {
                NET_UNKNOWN.with(|u| u.set(true));
                b.state::<Shell>().log.event(
                    "proxy-resolver.watch-failed",
                    json!({ "error": "timeout", "boundMs": resolver::ENABLE_BOUND_MS }),
                );
                start_pending_nav();
            }
        });
    });
    let a = app.clone();
    cdp::call(
        core,
        "Network.enable",
        json!({}),
        Box::new(move |r| {
            if let Err(e) = r {
                NET_UNKNOWN.with(|u| u.set(true));
                a.state::<Shell>().log.event("proxy-resolver.watch-failed", json!({ "error": e }));
            }
            start_pending_nav();
        }),
    );
}

/// Starts the first navigation held by `watch_network`, once.
fn start_pending_nav() {
    let go = PENDING_NAV.with(|p| p.borrow_mut().take());
    if let Some(go) = go {
        go();
    }
}

/// What the engine did with the watched navigation's request so far.
fn engine_answer() -> EngineAnswer {
    if NET_SENT.with(|s| s.get()) {
        EngineAnswer::Sent
    } else if NET_UNKNOWN.with(|u| u.get()) {
        EngineAnswer::Unknown
    } else {
        EngineAnswer::Silent
    }
}

/// The engine answered navigation `id`: the watch ends (and the network events with it).
fn answered(core: &ICoreWebView2, shell: &Shell, id: u64) {
    if shell.resolver.on_answer(id) {
        cdp::call(core, "Network.disable", json!({}), Box::new(|_| {}));
    }
}

/// Asks Windows for the node's ping (resolver.rs, "Nothing came back"); the engine's side is what it has sent so far.
fn resolver_check(app: &AppHandle, id: u64, trigger: &'static str) {
    let shell = app.state::<Shell>();
    let Some(origin) = shell.configured().and_then(|(a, _)| origin::origin_of(&a)) else {
        return;
    };
    let url = format!("{origin}{PING_PATH}");
    let check = Check { id, trigger, epoch: watch_epoch() };
    let a = app.clone();
    std::thread::spawn(move || {
        let started = std::time::Instant::now();
        let windows = match Url::parse(&url) {
            Ok(u) => match crate::update::winhttp::get(&u, resolver::WINDOWS_TIMEOUT_MS, &mut |_| {
                crate::update::winhttp::Sink::More
            }) {
                Ok(crate::update::winhttp::Outcome::Status(s)) => WindowsAnswer::Status(s),
                Ok(crate::update::winhttp::Outcome::TooLong) => WindowsAnswer::Status(200),
                Err(e) => WindowsAnswer::Failed(e),
            },
            Err(e) => WindowsAnswer::Failed(e.to_string()),
        };
        let windows_ms = started.elapsed().as_millis() as u64;
        let b = a.clone();
        let _ = a.run_on_main_thread(move || conclude_check(&b, check, windows, windows_ms, false));
    });
}

/// One check of the watched navigation: its id, what started it, and the web view it belongs to (`WATCH_EPOCH`).
#[derive(Clone, Copy)]
struct Check {
    id: u64,
    trigger: &'static str,
    epoch: u64,
}

/// `confirmed`: this is the second read of the engine, `CONFIRM_MS` after a first one that said fall back.
fn conclude_check(app: &AppHandle, check: Check, windows: WindowsAnswer, windows_ms: u64, confirmed: bool) {
    let Check { id, trigger, epoch } = check;
    let shell = app.state::<Shell>();
    if epoch != watch_epoch() {
        // The web view this check belonged to went (webview.rs, `recreate`).
        return;
    }
    if !matches!(shell.resolver.phase(), resolver::Phase::Waiting(_) | resolver::Phase::Answered) {
        // Another trigger fell back already.
        return;
    }
    let engine = engine_answer();
    let answered = shell.resolver.waiting() != Some(id);
    let verdict = resolver::verdict(answered, &windows, engine);
    let windows_fields = match &windows {
        WindowsAnswer::Status(s) => json!({ "status": s, "ms": windows_ms }),
        WindowsAnswer::Failed(e) => json!({ "error": e, "ms": windows_ms }),
    };
    let fields = json!({ "trigger": trigger, "waitedMs": waited_ms(), "windows": windows_fields,
                         "engine": format!("{engine:?}"), "confirmMs": resolver::CONFIRM_MS });
    match verdict {
        // Read once more a moment later: an error or a request of the engine just after Windows' answer is not a
        // stuck resolver (resolver.rs).
        Verdict::FallBack if !confirmed => {
            let a = app.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(resolver::CONFIRM_MS));
                let b = a.clone();
                let _ = a.run_on_main_thread(move || conclude_check(&b, check, windows, windows_ms, true));
            });
        }
        Verdict::FallBack => fall_back(app, trigger, fields),
        other => {
            let mut f = fields;
            f["verdict"] = json!(format!("{other:?}"));
            shell.log.event("proxy-resolver.check", f);
            // Only the deadline's own chain looks again (an event's check does not start a second chain).
            if other != Verdict::Answered && trigger == "deadline" && shell.resolver.waiting() == Some(id) {
                schedule_resolver_check(app, id);
            }
        }
    }
}

unsafe fn on_process_failed(app: &AppHandle, args: &ICoreWebView2ProcessFailedEventArgs) {
    let shell = app.state::<Shell>();
    let mut kind = COREWEBVIEW2_PROCESS_FAILED_KIND(0);
    let _ = args.ProcessFailedKind(&mut kind);
    let (mut reason, mut exit_code, mut description) = (COREWEBVIEW2_PROCESS_FAILED_REASON(0), 0i32, String::new());
    if let Ok(a2) = args.cast::<ICoreWebView2ProcessFailedEventArgs2>() {
        let _ = a2.Reason(&mut reason);
        let _ = a2.ExitCode(&mut exit_code);
        description = read_str(|p| a2.ProcessDescription(p));
    }
    let failed = crash::classify(kind.0);
    // The description is the runtime's name for the process (no address, no person).
    shell.log.event(
        "webview.process-failed",
        json!({ "processKind": kind.0, "reason": reason.0, "exitCode": exit_code, "description": description,
                "phase": format!("{:?}", shell.resolver.phase()), "page": failed.name() }),
    );
    if failed != crash::Failed::Survived {
        // Out of WebView2's own event first: a recreation closes this web view.
        from_event_loop(app, move |a| page_failed(a, failed));
        return;
    }
    let utility = kind == COREWEBVIEW2_PROCESS_FAILED_KIND_UTILITY_PROCESS_EXITED;
    let action = resolver::event_action(utility, &description);
    if action == EventAction::Ignore {
        return;
    }
    // Out of WebView2's own event first: the fall-back closes this web view.
    from_event_loop(app, move |a| {
        let shell = a.state::<Shell>();
        match action {
            EventAction::FallBack => fall_back(
                a,
                "event",
                json!({ "trigger": "event", "waitedMs": waited_ms(), "description": description }),
            ),
            EventAction::Check => {
                if let Some(id) = shell.resolver.waiting() {
                    resolver_check(a, id, "event-check");
                }
            }
            EventAction::Ignore => {}
        }
    });
}

// ---- the page's process failed (crash.rs) ----------------------------------------------------------------------------

// crash.rs reads the kinds as numbers; they are WebView2's.
const _: () = assert!(COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED.0 == crash::kind::BROWSER_PROCESS_EXITED);
const _: () = assert!(COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED.0 == crash::kind::RENDER_PROCESS_EXITED);
const _: () =
    assert!(COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_UNRESPONSIVE.0 == crash::kind::RENDER_PROCESS_UNRESPONSIVE);

/// The page's own process failed (`failed` is never `Survived`): the loop guard decides, then the page is loaded again
/// (the renderer), or the window is built again (the browser process), or the shell's own page is shown.
fn page_failed(app: &AppHandle, failed: crash::Failed) {
    let shell = app.state::<Shell>();
    let now = now_ms();
    let decision = match shell.crash.lock() {
        Ok(mut b) if failed == crash::Failed::Unresponsive => b.on_unresponsive(now),
        Ok(mut b) => b.on_dead(now),
        Err(_) => return,
    };
    let (attempt, delay) = match decision {
        crash::Decision::Reload { delay_ms, attempt } => (attempt, delay_ms),
        _ => (0, 0),
    };
    shell.log.event(
        "page.recovery",
        json!({ "page": failed.name(), "decision": decision.name(), "attempt": attempt, "delayMs": delay,
                "windowS": crash::WINDOW_MS / 1000.0 }),
    );
    if decision == crash::Decision::Wait {
        return;
    }
    // The page is gone (or, unresponsive twice, given up for gone): what it said goes with it.
    page_gone(app);
    // Resting, a failed renderer is left alone (the shell's own page in its crashed form stays). A failed browser process
    // has closed the web view and that page with it: the window is built again with that page, still resting.
    let browser_resting = decision == crash::Decision::Resting && failed == crash::Failed::Browser;
    if decision == crash::Decision::Resting && !browser_resting {
        return;
    }
    if shell.presence.leaving() {
        shell.log.event("page.reload-skipped", json!({ "reason": "leaving" }));
        return;
    }
    let gave_up = matches!(decision, crash::Decision::GiveUp { .. }) || browser_resting;
    if let crash::Decision::GiveUp { failures } = decision {
        shell.log.event(
            "page.gave-up",
            json!({ "failures": failures, "windowS": crash::WINDOW_MS / 1000.0, "page": failed.name() }),
        );
        stop_unreachable_retry(&shell);
    }
    let target = if gave_up { local_page("unreachable.html") } else { reload_target(&shell) };
    let generation = shell.crash.lock().map(|b| b.generation()).unwrap_or(0);
    schedule_recovery(app, Recovery { failed, target, attempt, gave_up, generation, held: false }, delay);
}

/// A reload or a recreation decided after a failure, waiting for its time.
struct Recovery {
    failed: crash::Failed,
    target: Url,
    attempt: usize,
    /// The shell's own page in its crashed form is loaded (the shell gave up, or rests).
    gave_up: bool,
    /// `crash::Budget::generation` when it was decided: a navigation since makes it stale.
    generation: u64,
    /// Held already for a hand-over to an update (logged once).
    held: bool,
}

/// How often a recovery held for a hand-over to an update looks again whether the hand-over came back (the installer
/// ended busy or failed and the run goes on: update.rs) or the application quits.
const HAND_OVER_POLL_MS: u64 = 2_000;

fn schedule_recovery(app: &AppHandle, r: Recovery, delay_ms: u64) {
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(delay_ms));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || recover(&b, r));
    });
}

fn recover(app: &AppHandle, mut r: Recovery) {
    let shell = app.state::<Shell>();
    if shell.crash.lock().map(|c| c.generation() != r.generation).unwrap_or(true) {
        shell.log.event("page.reload-skipped", json!({ "reason": "navigated" }));
        return;
    }
    match ending(app) {
        Some(End::Leaving) => {
            shell.log.event("page.reload-skipped", json!({ "reason": "leaving" }));
            return;
        }
        Some(End::Update) => {
            // The hand-over may come back (busy, failed): looked at again until it does or the application quits.
            if !std::mem::replace(&mut r.held, true) {
                shell.log.event("page.reload-held", json!({ "reason": "update", "pollMs": HAND_OVER_POLL_MS }));
            }
            schedule_recovery(app, r, HAND_OVER_POLL_MS);
            return;
        }
        None => {}
    }
    if r.failed == crash::Failed::Browser {
        recreate(app, r.target, r.attempt);
        return;
    }
    if r.gave_up {
        shell.log.event("page.crashed-shown", json!({ "page": r.failed.name() }));
    } else {
        shell.log.event(
            "page.reload",
            json!({ "page": r.failed.name(), "attempt": r.attempt, "local": origin::is_local(&r.target) }),
        );
    }
    if let Some(core) = core() {
        navigate_now(app, &core, &r.target);
    }
}

/// Why nothing may be loaded now.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum End {
    /// The application quits: for good.
    Leaving,
    /// The application hands over to an update: until the hand-over ends or comes back.
    Update,
}

fn ending(app: &AppHandle) -> Option<End> {
    if app.state::<Shell>().presence.leaving() {
        Some(End::Leaving)
    } else if crate::update::handed_over(app) {
        Some(End::Update)
    } else {
        None
    }
}

/// The page's process is gone: its rings and its call (the tray's question), its work in hand (the updater's hold) and
/// its hello are forgotten, as for a new document; the page that comes back reports its own.
fn page_gone(app: &AppHandle) {
    let shell = app.state::<Shell>();
    crate::ring::document_gone(app);
    shell.page_ready.store(false, Ordering::Relaxed);
    let pending = shell.page_pending.swap(false, Ordering::Relaxed);
    shell.log.event("page.gone", json!({ "pending": pending }));
}

/// The unreachable page's own schedule stops: the shell's page in its `crashed` form loads nothing by itself.
fn stop_unreachable_retry(shell: &Shell) {
    if let Ok(mut r) = shell.retry.lock() {
        r.generation += 1;
        r.next_at = None;
    }
}

/// What a reload loads: the dead page's address on the pinned origin or one of the shell's own pages (the person's
/// place in the application stays); anything else (an identity provider's page, a page not confirmed) is left for the
/// configured address, as at the start.
fn reload_target(shell: &Shell) -> Url {
    let source = core().map(|c| read_str(|p| unsafe { c.Source(p) })).unwrap_or_default();
    let pinned = shell.pinned();
    match Url::parse(&source) {
        Ok(url) if origin::is_local(&url) => url,
        Ok(url) if pinned.is_some() && origin::origin_of(&url) == pinned => url,
        _ => start_url(shell),
    }
}

/// The person's retry on the shell's page after it gave up: a fresh budget, and the configured address.
pub fn retry_after_crash(app: &AppHandle) {
    let shell = app.state::<Shell>();
    if let Ok(mut b) = shell.crash.lock() {
        b.retry();
    }
    shell.log.event("page.retry", json!({}));
    navigate(app, start_url(&shell));
}

thread_local! {
    /// The first page of a web view built again after its browser process failed (`first_url`).
    static NEXT_FIRST: RefCell<Option<Url>> = const { RefCell::new(None) };
}

/// The first page of a web view being built: the start's (`start_url`), or the one a recreation asked for.
pub fn first_url(shell: &Shell) -> Url {
    NEXT_FIRST.with(|n| n.borrow_mut().take()).unwrap_or_else(|| start_url(shell))
}

/// The window is gone and its successor not yet built after the browser process failed (the process must not end with
/// its last window: main.rs).
static RECREATING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub fn recreating() -> bool {
    RECREATING.load(Ordering::SeqCst)
}

/// How often, and how far apart, the window is built again after its browser process failed (the process may still be
/// on its way out: WebView2 refuses a second browser process on the profile).
const RECREATE_ATTEMPTS: u32 = 10;
const RECREATE_PAUSE_MS: u64 = 500;

/// Forgets the web view that goes (its window is destroyed by the caller): its objects, the navigation in flight, the
/// first navigation still held for the proxy resolver's watch, the page and its downloads.
fn forget_web_view(shell: &Shell) {
    CORE.with(|c| *c.borrow_mut() = None);
    NAV_IN_FLIGHT.with(|n| *n.borrow_mut() = None);
    PENDING_NAV.with(|p| *p.borrow_mut() = None);
    shell.page_ready.store(false, Ordering::Relaxed);
    if let Ok(mut c) = shell.current_origin.lock() {
        *c = None;
    }
}

/// WebView2's answer to a failed browser process: the web view is closed and must be built again. The window goes and
/// is built again as at the start, with the proxy resolver switch the web view before it had (main.rs, `LAST_SWITCH`)
/// and the resolver's watch re-armed if that one's first navigation had no answer yet, on the same profile, loading
/// `target`; nothing is shown and nothing asks for the foreground (a window a person had up comes back at the first
/// paint without activation). The tray, the single-instance lock, the updater and the log are the process's and stay.
fn recreate(app: &AppHandle, target: Url, attempt: usize) {
    let shell = app.state::<Shell>();
    if shell.resolver.falling_back() || RECREATING.swap(true, Ordering::SeqCst) {
        // The proxy resolver's fall-back is building the window already, or a recreation is under way.
        shell.log.event("webview.recreate-skipped", json!({ "reason": "building" }));
        return;
    }
    // The resolver's checks belonged to the web view that goes; a first navigation it had not answered yet is watched
    // again in the next one, as at the start (the fall-back is for exactly that hang, M4).
    WATCH_EPOCH.with(|e| e.set(e.get() + 1));
    if shell.resolver.rearm() {
        shell.log.event("proxy-resolver.rearmed", json!({}));
    }
    shell.log.event("webview.recreate", json!({ "attempt": attempt, "local": origin::is_local(&target) }));
    forget_web_view(&shell);
    DOWNLOADS.with(|d| d.borrow_mut().clear());
    CHECKS.with(|c| c.borrow_mut().clear());
    if let Some(window) = app.get_webview_window(WINDOW) {
        // A window a person has up comes back at the new first paint without activation; a window in the tray stays
        // there (`shown` is left as it was, so the first paint does not show it as a start would).
        if window.is_visible().unwrap_or(false) {
            shell.resolver.set_reshow(true);
            shell.shown.store(false, Ordering::Relaxed);
        }
        if let Err(e) = window.destroy() {
            shell.log.event("webview.destroy-failed", json!({ "error": e.to_string() }));
        }
    }
    // From the event loop: the window's destruction is handled there first (its label is free then).
    let since = now_ms();
    from_event_loop(app, move |b| recreate_attempt(b, target, since, 1, false));
}

/// `held`: this attempt waited for a hand-over to an update already (logged once).
fn recreate_attempt(app: &AppHandle, target: Url, since: f64, n: u32, held: bool) {
    let shell = app.state::<Shell>();
    match ending(app) {
        Some(End::Leaving) => {
            RECREATING.store(false, Ordering::SeqCst);
            shell.log.event("webview.recreate-skipped", json!({ "reason": "leaving" }));
            // Nothing holds the process any more: the quit ends it.
            return;
        }
        Some(End::Update) => {
            // The window is gone already. The process stays (`RECREATING`) and the window is built once the hand-over
            // came back (the installer ended busy or failed and the run goes on); an installer under way quits the
            // application, and the next look sees it leaving.
            if !held {
                shell.log.event("webview.recreate-held", json!({ "reason": "update", "pollMs": HAND_OVER_POLL_MS }));
            }
            let a = app.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(HAND_OVER_POLL_MS));
                let b = a.clone();
                let _ = a.run_on_main_thread(move || recreate_attempt(&b, target, since, n, true));
            });
            return;
        }
        None => {}
    }
    NEXT_FIRST.with(|f| *f.borrow_mut() = Some(target.clone()));
    let watch = crate::instance::CreationWatch::start(shell.log.clone(), "recreate", shell.config.test_create_bound_ms);
    let built = crate::build_window(app);
    watch.done();
    match built {
        Ok(()) => {
            RECREATING.store(false, Ordering::SeqCst);
            shell.log.event("webview.recreated", json!({ "attempt": n, "ms": (now_ms() - since).round() }));
        }
        Err(e) if n < RECREATE_ATTEMPTS => {
            NEXT_FIRST.with(|f| *f.borrow_mut() = None);
            shell
                .log
                .event("webview.recreate-retry", json!({ "attempt": n, "hresult": crate::instance::hresult_of(&e) }));
            let a = app.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(RECREATE_PAUSE_MS));
                let b = a.clone();
                let _ = a.run_on_main_thread(move || recreate_attempt(&b, target, since, n + 1, held));
            });
        }
        // As a web view that cannot be built at the start: a line that says why, exit code 3 (instance.rs).
        Err(e) => crate::instance::creation_failed(&shell.log, "recreate", &e),
    }
}

/// Runs `f` on the main thread from the event loop, never inside the caller's stack (`run_on_main_thread` called on
/// the main thread runs at once).
fn from_event_loop(app: &AppHandle, f: impl FnOnce(&AppHandle) + Send + 'static) {
    let a = app.clone();
    std::thread::spawn(move || {
        let b = a.clone();
        let _ = a.run_on_main_thread(move || f(&b));
    });
}

/// Brings the web view up again without the switch, on the same profile, once in a run (resolver.rs). The first web
/// view's window goes (hidden as it is: it has painted nothing), the first browser process ends, then the window is
/// built again exactly as at the start, without the switch. Nothing is shown and nothing asks for the foreground on the
/// way; the tray, the single-instance lock, the updater and the log are the process's and stay.
fn fall_back(app: &AppHandle, trigger: &str, fields: serde_json::Value) {
    let shell = app.state::<Shell>();
    if shell.presence.leaving() || !shell.resolver.begin_fall_back() {
        return;
    }
    let old = core();
    let env = old.as_ref().and_then(|c| unsafe { c.cast::<ICoreWebView2_2>().and_then(|c| c.Environment()).ok() });
    let runtime = env
        .as_ref()
        .map(|e| read_str(|p| unsafe { e.BrowserVersionString(p) }))
        .filter(|v| !v.is_empty())
        .or_else(|| shell.resolver_runtime.clone())
        .unwrap_or_default();
    let mut f = fields;
    f["runtime"] = json!(runtime);
    shell.log.event("proxy-resolver.fallback", f);
    let record = resolver::Record { runtime, trigger: trigger.into(), at: now_ms() };
    match resolver::write_record(&shell.paths.data, &record) {
        Ok(()) => shell.log.event("proxy-resolver.recorded", json!({ "runtime": record.runtime })),
        Err(e) => shell.log.event("proxy-resolver.record-failed", json!({ "error": e.kind().to_string() })),
    }
    let at = now_ms();
    // The second web view starts once the first browser process is gone (WebView2 refuses other browser arguments on
    // a user data folder whose browser process lives); bounded, in case that event never comes.
    let a = app.clone();
    if let Some(env5) = env.and_then(|e| e.cast::<ICoreWebView2Environment5>().ok()) {
        let mut token = 0i64;
        let registered = unsafe {
            env5.add_BrowserProcessExited(
                &BrowserProcessExitedEventHandler::create(Box::new(move |_, _| {
                    // Never inside the old environment's own event: creating the new one there never completes (seen).
                    from_event_loop(&a, move |b| rebuild(b, "browser-exited", at));
                    Ok(())
                })),
                &mut token,
            )
        };
        if registered.is_ok() {
            OLD_ENV.with(|o| *o.borrow_mut() = Some(env5));
        }
    }
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(resolver::BROWSER_EXIT_BOUND_MS));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || rebuild(&b, "bound", at));
    });
    // A first navigation still held for the watch belongs to the web view that goes.
    forget_web_view(&shell);
    if let Some(window) = app.get_webview_window(WINDOW) {
        // A window a person brought up meanwhile (the tray) comes back at the new first paint.
        let visible = window.is_visible().unwrap_or(false);
        shell.resolver.set_reshow(visible);
        shell.shown.store(false, Ordering::Relaxed);
        if let Err(e) = window.destroy() {
            shell.log.event("proxy-resolver.destroy-failed", json!({ "error": e.to_string() }));
        }
    }
}

static REBUILDING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

fn rebuild(app: &AppHandle, cause: &'static str, since: f64) {
    let shell = app.state::<Shell>();
    if !shell.resolver.falling_back() || REBUILDING.swap(true, Ordering::SeqCst) {
        return;
    }
    if shell.presence.leaving() {
        return;
    }
    OLD_ENV.with(|o| *o.borrow_mut() = None);
    rebuild_attempt(app, cause, since, 1);
}

/// Attempts at the second web view: the first browser process may still be on its way out after the bound.
const REBUILD_ATTEMPTS: u32 = 10;

fn rebuild_attempt(app: &AppHandle, cause: &'static str, since: f64, attempt: u32) {
    let shell = app.state::<Shell>();
    if shell.presence.leaving() {
        return;
    }
    let watch =
        crate::instance::CreationWatch::start(shell.log.clone(), "fall-back", shell.config.test_create_bound_ms);
    let built = crate::build_window(app);
    watch.done();
    match built {
        Ok(()) => {
            shell.resolver.fell_back();
            shell.log.event(
                "proxy-resolver.rebuilt",
                json!({ "cause": cause, "attempt": attempt, "ms": (now_ms() - since).round() }),
            );
        }
        Err(e) if attempt < REBUILD_ATTEMPTS => {
            shell.log.event(
                "proxy-resolver.rebuild-retry",
                json!({ "attempt": attempt, "hresult": crate::instance::hresult_of(&e) }),
            );
            let a = app.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(500));
                let b = a.clone();
                let _ = a.run_on_main_thread(move || rebuild_attempt(&b, cause, since, attempt + 1));
            });
        }
        Err(e) => {
            // The web view without the switch cannot be built (the first browser process lives on, or its exit was
            // never seen): the last attempt builds it as the first was built, with the switch, which that browser
            // process shares. Today's behaviour, the process and the tray stay; the record is written and the next
            // start goes without the switch.
            shell.log.event(
                "proxy-resolver.rebuild-failed",
                json!({ "attempts": attempt, "hresult": crate::instance::hresult_of(&e), "then": "switch" }),
            );
            shell.resolver.restore();
            let watch = crate::instance::CreationWatch::start(
                shell.log.clone(),
                "fall-back",
                shell.config.test_create_bound_ms,
            );
            let built = crate::build_window(app);
            watch.done();
            match built {
                Ok(()) => {
                    shell.resolver.fell_back();
                    shell
                        .log
                        .event("proxy-resolver.restored", json!({ "cause": cause, "ms": (now_ms() - since).round() }));
                }
                Err(e) => crate::instance::creation_failed(&shell.log, "fall-back", &e),
            }
        }
    }
}
