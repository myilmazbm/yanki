//! Yankı desktop shell (docs/m4-plan.md T1, T2, T7; docs/protocol.md "Düğümün kendi kökeni"): one window that loads
//! the web application from the customer's own node, a tray icon, and the small bridge of `bridge.rs`. The README of
//! this package lists the modules, the switches and how the shell is checked.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod address;
mod autostart;
mod bridge;
mod cdp;
mod config;
mod crash;
mod downloads;
mod i18n;
mod instance;
mod links;
mod log;
mod media;
mod origin;
mod policy;
mod presence;
mod registry;
mod resolver;
mod restart;
mod ring;
mod seams;
mod shell;
mod ui;
mod update;
mod webview;

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64};
use std::sync::{Arc, Mutex};

use serde_json::json;
use tauri::{AppHandle, Manager, RunEvent, WebviewUrl, WebviewWindowBuilder, WindowEvent};

use crate::config::Config;
use crate::origin::NavPolicy;
use crate::registry::{Hive, MemoryRegistry, Registry, WindowsRegistry};
use crate::shell::{AddressState, Paths, Retry, Shell};
use crate::ui::WINDOW;

/// Runs in every top-level document before the page's own scripts. Tauri's IPC first tries `fetch` to
/// `http://ipc.localhost`, which the node's CSP (`connect-src 'self'`) reports as a violation; refusing that one
/// attempt before any request is made sends every call down the `postMessage` path, which raises none (spike, 3).
/// It hides nothing and is not a security boundary: Tauri's ACL is.
const INIT_SCRIPT: &str = r#"(() => {
  const original = window.fetch;
  window.fetch = function (input, init) {
    const target = typeof input === 'string' ? input : input instanceof URL ? input.href : input && input.url;
    if (typeof target === 'string' && /^https?:\/\/ipc\.localhost\//.test(target))
      return Promise.reject(new TypeError('custom-protocol IPC is not used by this shell'));
    return original.apply(this, arguments);
  };
})();"#;

/// Test runs only: the times the first message row of the timeline entered the DOM and was painted (two frames
/// later), read by the harness over the DevTools port.
const TEST_MEASURE_SCRIPT: &str = r#"(() => {
  if (!location.protocol.startsWith('http')) return;
  const m = { firstRow: null };
  Object.defineProperty(window, '__yankiShellTest', { value: m });
  const seen = () => document.querySelector('[role="feed"] [data-row]');
  const o = new MutationObserver(() => {
    if (m.firstRow || !seen()) return;
    m.firstRow = { dom: performance.timeOrigin + performance.now(), visibility: document.visibilityState };
    o.disconnect();
    requestAnimationFrame(() => requestAnimationFrame(() => { m.firstRow.paint = performance.timeOrigin + performance.now(); }));
  });
  o.observe(document, { childList: true, subtree: true });
})();"#;

fn data_dir(config: &Config) -> PathBuf {
    if let Some(d) = &config.test_data_dir {
        return d.clone();
    }
    let base = std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
    base.join("Yanki").join("Desktop")
}

/// A second launch hands its arguments to the running shell.
fn second_instance(app: &AppHandle, argv: Vec<String>) {
    let shell = app.state::<Shell>();
    let other = config::parse(&argv);
    shell.log.event("instance.second", json!({ "quit": other.quit, "link": other.open_link.is_some() }));
    if other.quit {
        ui::quit_app(app);
        return;
    }
    // A start by an installer (the package's own start after an installation, Restart Manager's restart) that finds
    // this run still going: no window, no foreground. A run on its way out owes one successor (restart.rs).
    if other.after_update {
        let ending = shell.presence.leaving() || update::handed_over(app);
        restart::on_installer_start(app, ending);
        return;
    }
    // Test commands are honoured only by a shell that is itself a test run.
    if shell.config.test && other.test {
        if let (Some((x, y, w, h)), Some(window)) = (other.test_bounds, app.get_webview_window(WINDOW)) {
            let _ = window.set_position(tauri::PhysicalPosition::new(x, y));
            let _ = window.set_size(tauri::PhysicalSize::new(w, h));
            shell.log.event("test.bounds", json!({ "x": x, "y": y, "w": w, "h": h }));
        }
        if other.test_show {
            // Shown the way the shell shows it on its own: no activation (also in a `--test-hidden` run).
            if let Some(window) = app.get_webview_window(WINDOW) {
                ui::show_without_activation(&window);
                shell.log.event("test.shown", json!({}));
            }
        }
        if other.test_probe {
            webview::probe_state(app);
        }
        if let Some(id) = other.test_tray_item.as_deref() {
            // As the user's click: only an item the menu has now.
            let present = ui::menu_has(id);
            shell.log.event("test.tray-item", json!({ "id": id, "present": present }));
            if present {
                ui::on_menu(app, id);
            }
        }
        if let Some(what) = other.test_presence.as_deref() {
            test_presence(app, what);
        }
        // The ring without a page (the CI probe) and what Windows would say about a recorded one (ring.rs).
        #[cfg(feature = "test-run")]
        if test_call(app, &other) {
            return;
        }
        if other.test_bounds.is_some()
            || other.test_show
            || other.test_probe
            || other.test_tray_item.is_some()
            || other.test_presence.is_some()
        {
            return;
        }
    }
    match other.open_link.as_deref().map(links::parse) {
        Some(Ok(links::Route::Path(path))) => {
            ui::show_window(app, ui::ShowCause::PersonAct);
            webview::open_path(app, path);
        }
        Some(Err(reason)) => shell.log.event("link.refused", json!({ "reason": reason })),
        _ => ui::show_window(app, ui::ShowCause::PersonAct),
    }
}

/// A second test launch's ring commands (test build only): the CI probe's ring raised and ended without a page
/// (`--test-ring`, `--test-ring-end`), Windows' press, dismissal or failure for a recorded ring (`--test-toast-*`), and
/// the tray question's recorded answer (`--test-quit-answer`). True: the launch was one of these.
#[cfg(feature = "test-run")]
fn test_call(app: &AppHandle, other: &Config) -> bool {
    use std::sync::atomic::Ordering;
    let shell = app.state::<Shell>();
    let (media, call) = (&other.test_media, &other.test_call);
    if let Some(answer) = call.quit_answer {
        ring::TEST_QUIT_ANSWER.store(answer, Ordering::Relaxed);
        shell.log.event("test.quit-answer", json!({ "answer": answer }));
    }
    if let Some(id) = media.ring.as_deref() {
        ring::test_ring(app, id);
    }
    if let Some(id) = media.ring_end.as_deref() {
        if ring::valid_call_id(id) {
            ring::end(app, id, "test");
        } else {
            shell.log.event("ring.refused", json!({ "reason": "callId" }));
        }
    }
    let recorded = RECORDED_RINGER.get();
    let simulate = |id: &str, event: ring::ToastEvent| match recorded {
        Some(r) => {
            r.simulate(id, event);
        }
        None => shell.log.event("test.toast-ignored", json!({ "reason": "real-toast" })),
    };
    if let Some(arguments) = call.toast_activate.as_deref() {
        let id = arguments.split('&').find_map(|p| p.strip_prefix("call=")).unwrap_or_default();
        simulate(id, ring::ToastEvent::Activated(arguments.to_string()));
    }
    if let Some((id, reason)) = call.toast_dismiss.as_deref().and_then(|v| v.split_once(':')) {
        let reason = match reason {
            "user" => "user",
            "timeout" => "timeout",
            "hidden" => "hidden",
            _ => "other",
        };
        simulate(id, ring::ToastEvent::Dismissed(reason));
    }
    if let Some(id) = call.toast_not_shown.as_deref() {
        simulate(id, ring::ToastEvent::NotShown("0x80070490".into()));
    }
    media.ring.is_some()
        || media.ring_end.is_some()
        || call.quit_answer.is_some()
        || call.toast_activate.is_some()
        || call.toast_dismiss.is_some()
        || call.toast_not_shown.is_some()
}

/// The recorded ring of a test run, for the second launch's `--test-toast-*` (test build only).
#[cfg(feature = "test-run")]
static RECORDED_RINGER: std::sync::OnceLock<Arc<seams::RecordedRinger>> = std::sync::OnceLock::new();

/// The ring's seam: Windows' notification, or (a test run that does not ask for the real one) its record.
fn ringer(config: &Config, log: &Arc<log::Log>) -> Arc<dyn seams::Ringer> {
    #[cfg(feature = "test-run")]
    if config.test && !config.test_media.real_toast {
        ring::TEST_QUIT_ANSWER
            .store(config.test_call.quit_answer.unwrap_or(false), std::sync::atomic::Ordering::Relaxed);
        let recorded = Arc::new(seams::RecordedRinger::new(log.clone(), config.test_call.toast_fail));
        let _ = RECORDED_RINGER.set(recorded.clone());
        return recorded;
    }
    #[cfg(not(feature = "test-run"))]
    let _ = config;
    Arc::new(seams::DesktopRinger::new(log.clone()))
}

/// A test run's word about the window and the session (`--test-presence`): the window of a test run never takes the
/// foreground and the owner's session is not locked for a test, so a flow says it here. A session event goes through
/// the same handler as Windows's.
fn test_presence(app: &AppHandle, what: &str) {
    use windows::Win32::UI::WindowsAndMessaging::{
        WTS_REMOTE_CONNECT, WTS_REMOTE_DISCONNECT, WTS_SESSION_LOCK, WTS_SESSION_UNLOCK,
    };
    app.state::<Shell>().log.event("test.presence", json!({ "what": what }));
    match what {
        "foreground" => presence::set_test_foreground(app, Some(true)),
        "background" => presence::set_test_foreground(app, Some(false)),
        "auto" => presence::set_test_foreground(app, None),
        "lock" => presence::on_session_event(app, WTS_SESSION_LOCK, true),
        "unlock" => presence::on_session_event(app, WTS_SESSION_UNLOCK, true),
        "disconnect" => presence::on_session_event(app, WTS_REMOTE_DISCONNECT, true),
        "connect" => presence::on_session_event(app, WTS_REMOTE_CONNECT, true),
        // Minimized and restored without activation (the window never takes the focus in a test run).
        "minimize" | "restore" => {
            use windows::Win32::UI::WindowsAndMessaging::{ShowWindow, SW_SHOWMINNOACTIVE, SW_SHOWNOACTIVATE};
            if let Some(w) = app.get_webview_window(ui::WINDOW) {
                // A restore shows the window where it lies: off every monitor only, in an `--test-offscreen-only` run.
                if what == "restore" && !ui::test_show_allowed(&w, "restore", false) {
                    return;
                }
                if let Ok(h) = w.hwnd() {
                    let command = if what == "minimize" { SW_SHOWMINNOACTIVE } else { SW_SHOWNOACTIVATE };
                    let _ = unsafe { ShowWindow(windows::Win32::Foundation::HWND(h.0 as _), command) };
                }
            }
        }
        // The end of the session (`session-query`, `session-end`, `session-called-off`), through the handler the
        // window's messages call: nothing is sent to Windows and nothing system-wide happens.
        other => {
            if let Some(end) = presence::SessionEnd::from_name(other) {
                presence::on_session_end(app, end, false, true);
            }
        }
    }
}

/// The proxy resolver switch the last web view was built with (`build_window`).
static LAST_SWITCH: AtomicBool = AtomicBool::new(false);

fn build_window(app: &AppHandle) -> tauri::Result<()> {
    let shell = app.state::<Shell>();
    let state = shell.resolve_address();
    let allowlist = if shell.config.test {
        None
    } else {
        shell.registry.read_string(Hive::LocalMachine, address::POLICY_KEY, policy::AUTH_ALLOWLIST_VALUE).and_then(
            |v| match policy::parse_allowlist(&v) {
                Ok(list) => Some(list),
                Err(e) => {
                    shell.log.event("policy.allowlist-invalid", json!({ "error": format!("{e:?}") }));
                    None
                }
            },
        )
    };
    if let Some(list) = &allowlist {
        if let Ok(mut nav) = shell.nav.lock() {
            *nav = NavPolicy::new(policy::allowlist_origins(list));
        }
        shell.log.event("policy.allowlist", json!({ "entries": list.len() }));
    }
    // The system proxy resolver: decided at the start (resolver.rs); a web view built again by a fall-back has it only
    // as the last resort, when the one without it cannot be built.
    // A web view built again after its browser process failed keeps the switch the one before it had.
    let system_resolver = if webview::recreating() {
        LAST_SWITCH.load(std::sync::atomic::Ordering::Relaxed)
    } else {
        shell.resolver.switch_for_build()
    };
    LAST_SWITCH.store(system_resolver, std::sync::atomic::Ordering::Relaxed);
    let args = policy::browser_args(allowlist.as_deref(), system_resolver, &shell.config.test_args);
    #[cfg(feature = "test-run")]
    for reason in &shell.config.refused_browser_args {
        shell.log.event("test.browser-arg-refused", json!({ "reason": reason }));
    }
    // K6: camera and microphone for the pinned origin without a question, unless the policy says otherwise.
    let media = media::read_auto_grant(shell.registry.as_ref());
    for (hive, reason) in &media.ignored {
        shell.log.event("policy.media-invalid", json!({ "hive": hive, "reason": reason }));
    }
    shell.log.event("policy.media", json!({ "autoGrant": media.grant, "source": media.source }));
    webview::set_media_auto_grant(media.grant);

    // The first page (the address, or the setup or unreachable page) is loaded by the shell itself once its
    // navigation handlers are in place (webview::install); until then the window holds a blank page. The local pages
    // too: wry starts the builder's url only after the handlers are registered, and the policy refuses a local page
    // the shell did not navigate to itself (a blank window that was never shown).
    let initial = WebviewUrl::External("about:blank".parse().expect("about:blank"));
    let first = Some(webview::first_url(&shell));
    let title = shell.strings.app_name;
    // The CI probe picks the shell's own window in WebView2's picker by a title of its own (test build only).
    #[cfg(feature = "test-run")]
    let title = shell.config.test_media.title.as_deref().unwrap_or(title);
    let mut builder = WebviewWindowBuilder::new(app, WINDOW, initial)
        .title(title)
        .inner_size(1200.0, 800.0)
        .min_inner_size(480.0, 360.0)
        .visible(false)
        .focused(false)
        .data_directory(shell.paths.profile.clone())
        .additional_browser_args(&args)
        // T1 (c): extensions off, said explicitly rather than left to WebView2's default.
        .browser_extensions_enabled(false)
        .initialization_script(INIT_SCRIPT)
        // T7: no drag and drop in the bridge; the web application's HTML5 path is used as it is.
        .disable_drag_drop_handler()
        .on_new_window(|url, _features| {
            // `target=_blank` and `window.open`: never a second window. From the pinned origin an http(s) or mailto
            // address goes to the system's program (the web module normally sends it through the bridge first).
            NewWindowDecision::decide(url)
        });
    if shell.config.test {
        builder = builder.initialization_script(TEST_MEASURE_SCRIPT);
    }
    let window = builder.build()?;
    let _ = &window;
    ui::restore_window_state(&window);
    // A first start's window position (test build): applied here, before anything can show the window. Until
    // m5-shell-media only a second launch's `--test-bounds` was read, and a study run's window appeared on screen.
    #[cfg(feature = "test-run")]
    if let Some((x, y, w, h)) = shell.config.test_bounds {
        let _ = window.set_position(tauri::PhysicalPosition::new(x, y));
        let _ = window.set_size(tauri::PhysicalSize::new(w, h));
        // A saved maximized state would put the window back onto a monitor at its first show.
        shell.maximize_on_show.store(false, std::sync::atomic::Ordering::Relaxed);
        shell.log.event("test.bounds", json!({ "x": x, "y": y, "w": w, "h": h, "first": true }));
    }
    webview::install(app, first);
    presence::install(app);
    shell.log.event(
        "window.built",
        json!({ "address": matches!(state, AddressState::Configured(..)), "systemProxyResolver": system_resolver }),
    );
    Ok(())
}

/// The new-window rule needs the app; Tauri's callback gives none, so it reaches the one instance through a cell.
struct NewWindowDecision;

static APP: std::sync::OnceLock<AppHandle> = std::sync::OnceLock::new();

impl NewWindowDecision {
    fn decide(url: url::Url) -> tauri::webview::NewWindowResponse<tauri::Wry> {
        if let Some(app) = APP.get() {
            let shell = app.state::<Shell>();
            let external = seams::is_external_address(&url);
            let from_pinned = shell.on_pinned_origin();
            shell.log.event_with(
                "window.new-refused",
                json!({ "external": external, "fromPinned": from_pinned }),
                || json!({ "url": url.as_str() }),
            );
            if external && from_pinned {
                shell.opener.open_url(&url);
            }
        }
        tauri::webview::NewWindowResponse::Deny
    }
}

/// The switch for this run (resolver.rs) and the runtime version it was decided with; logs what an administrator needs
/// to see why a start runs without it.
fn proxy_resolver_start(
    config: &Config,
    registry: &dyn Registry,
    data: &std::path::Path,
    log: &log::Log,
    logged: bool,
) -> (resolver::Start, Option<String>) {
    let policy = policy::ProxyResolverPolicy::read(registry);
    let event = |kind: &str, fields: serde_json::Value| {
        if logged {
            log.event(kind, fields);
        }
    };
    match policy {
        policy::ProxyResolverPolicy::Off => event("policy.proxy-resolver", json!({ "system": false })),
        policy::ProxyResolverPolicy::Invalid => event("policy.proxy-resolver-invalid", json!({})),
        _ => {}
    }
    if !policy.enabled() {
        return (resolver::start_decision(policy, false, None, None), None);
    }
    let record = resolver::read_record(data);
    // The version is read only when a record asks for it (the ordinary start does not pay for it).
    let runtime = record.as_ref().and_then(|_| resolver::runtime_version());
    let start =
        resolver::start_decision(policy, config.test_args.own_proxy_resolver, record.as_ref(), runtime.as_deref());
    match &start.reason {
        resolver::StartReason::Record => event(
            "proxy-resolver.skipped",
            json!({ "reason": "record", "runtime": runtime, "since": record.as_ref().map(|r| r.at) }),
        ),
        resolver::StartReason::RuntimeChanged { recorded } => {
            event("proxy-resolver.retry", json!({ "recorded": recorded, "runtime": runtime }))
        }
        resolver::StartReason::RecordIgnored => event(
            "proxy-resolver.record-ignored",
            json!({ "policy": 1, "recorded": record.as_ref().map(|r| r.runtime.clone()) }),
        ),
        _ => {}
    }
    (start, runtime)
}

fn main() {
    let argv: Vec<String> = std::env::args().collect();
    let mut config = config::parse(&argv);
    if config.refused_test_switch {
        // A product build given a test switch: start nothing, write nothing (not even the log).
        std::process::exit(2);
    }
    // A successor started by a run on its way out waits for it to be gone: the single-instance lock is still that run's.
    if let Some(pid) = config.wait_pid.filter(|_| config.after_update) {
        restart::wait_for_predecessor(pid);
    }
    // Read before anything else of this process can wait: a process that will hand over to a running shell. A lock
    // that does not open is no hand-over: the plugin makes such a process a first instance (instance.rs).
    let lock = instance::lock_state();
    let hands_over = lock == instance::LockState::Held;
    let paths = Paths::new(data_dir(&config));
    let _ = std::fs::create_dir_all(&paths.data);
    let log = Arc::new(log::Log::open(&paths.logs, config.test));
    log.event(
        "process.start",
        json!({ "pid": std::process::id(), "version": env!("CARGO_PKG_VERSION"), "test": config.test }),
    );
    if config.quit {
        // Nothing to ask to leave, or a shell this process cannot reach: ends here, before Tauri (instance.rs).
        match lock {
            instance::LockState::None => instance::quit_with_nothing_running(&log, "start", false),
            instance::LockState::Denied => instance::quit_denied(&log),
            instance::LockState::Held => {}
        }
    }
    // Restarted by the installer after an update handed over while the window was in the tray: stay in the tray.
    if update::starts_in_tray(&config, &paths.data) {
        config.background = true;
    }
    seams::set_process_aumid();
    if hands_over {
        instance::arm_handoff_watchdog(log.clone(), config.quit);
    }

    let language = i18n::language();
    let registry: Box<dyn Registry> = if config.test {
        let memory = MemoryRegistry::default();
        #[cfg(feature = "test-run")]
        if let Some(v) = config.test_proxy_resolver_policy {
            memory.set_dword(Hive::LocalMachine, address::POLICY_KEY, policy::PROXY_RESOLVER_POLICY_VALUE, v);
        }
        #[cfg(feature = "test-run")]
        if let Some(v) = config.test_media.policy {
            memory.set_dword(Hive::LocalMachine, address::POLICY_KEY, media::AUTO_GRANT_VALUE, v);
        }
        Box::new(memory)
    } else {
        Box::new(WindowsRegistry)
    };
    // The system proxy resolver switch for this run: the policy, then the record of an earlier fall-back (resolver.rs).
    // Decided in every process (one that expected to hand over may still become the first instance), logged only by
    // one that does not expect to; one that expected to and became the first instance logs it from its setup.
    let (start, runtime) = proxy_resolver_start(&config, registry.as_ref(), &paths.data, &log, !hands_over);
    let (notifier, opener, prompter): (Box<dyn seams::Notifier>, Box<dyn seams::Opener>, Arc<dyn seams::Prompter>) =
        if config.test {
            let answer = config.test_download_answer.as_deref().map(|a| a == "yes");
            (
                Box::new(seams::Recorded { log: log.clone(), answer }),
                Box::new(seams::Recorded { log: log.clone(), answer }),
                Arc::new(seams::Recorded { log: log.clone(), answer }),
            )
        } else {
            (
                Box::new(seams::Desktop::new(log.clone())),
                Box::new(seams::Desktop::new(log.clone())),
                Arc::new(seams::Desktop::new(log.clone())),
            )
        };
    let ringer = ringer(&config, &log);
    let shell = Shell {
        exe: std::env::current_exe().unwrap_or_default(),
        language,
        strings: i18n::strings(language),
        log: log.clone(),
        registry,
        notifier,
        opener,
        prompter,
        ringer,
        calls: ring::Calls::default(),
        nav: Mutex::new(NavPolicy::new([])),
        address: Mutex::new(AddressState::Missing),
        retry: Mutex::new(Retry::default()),
        current_origin: Mutex::new(None),
        page_ready: AtomicBool::new(false),
        pending_path: Mutex::new(None),
        shown: AtomicBool::new(false),
        maximize_on_show: AtomicBool::new(false),
        unread: AtomicU32::new(0),
        next_download: AtomicU64::new(1),
        presence: presence::Presence::default(),
        page_pending: AtomicBool::new(false),
        resolver: resolver::Run::new(start.switch),
        resolver_runtime: runtime,
        crash: Mutex::new(crash::Budget::default()),
        paths,
        config,
    };
    let updater = update::Updater::new(&shell);

    let app = tauri::Builder::default()
        // First: a second launch hands its arguments over and exits before anything else starts.
        .plugin(tauri_plugin_single_instance::init(|app, argv, _cwd| second_instance(app, argv)))
        .manage(shell)
        .manage(updater)
        .invoke_handler(tauri::generate_handler![
            bridge::desktop_hello,
            bridge::desktop_notify,
            bridge::desktop_clear_notifications,
            bridge::desktop_set_unread,
            bridge::desktop_open_external,
            bridge::desktop_update_status,
            bridge::desktop_update_check,
            bridge::desktop_set_pending,
            bridge::desktop_ring,
            bridge::desktop_ring_end,
            bridge::desktop_set_in_call,
            bridge::local_state,
            bridge::local_set_address,
            bridge::local_retry_now,
            bridge::local_change_address,
        ])
        .setup(|app| {
            let handle = app.handle().clone();
            let _ = APP.set(handle.clone());
            if handle.state::<Shell>().config.quit {
                // `--quit` whose shell was gone by the time the plugin looked: this process took the lock itself, so
                // there is nothing to hand over. Not through `handle.exit` (instance.rs).
                instance::quit_with_nothing_running(&handle.state::<Shell>().log, "setup", true);
            }
            // This process is the first instance: nothing is handed over.
            if instance::disarm_handoff_watchdog() {
                // It expected to hand over (the lock was there at its start) and the shell ended before the plugin
                // looked: the policy lines it did not write at the start are written now.
                let shell = handle.state::<Shell>();
                let _ =
                    proxy_resolver_start(&shell.config, shell.registry.as_ref(), &shell.paths.data, &shell.log, true);
            }
            if let Some(ms) = handle.state::<Shell>().config.test_hang_ui_ms {
                // Test runs only: a first instance whose UI thread answers nothing for a while.
                handle.state::<Shell>().log.event("test.hang", json!({ "ms": ms }));
                std::thread::sleep(std::time::Duration::from_millis(ms));
            }
            // The window first: it resolves the address, which the tray menu needs. A shell without a web view ends
            // with a line that says why (instance.rs).
            let watch = instance::CreationWatch::start(
                handle.state::<Shell>().log.clone(),
                "startup",
                handle.state::<Shell>().config.test_create_bound_ms,
            );
            if let Err(e) = build_window(&handle) {
                instance::creation_failed(&handle.state::<Shell>().log, "startup", &e);
            }
            watch.done();
            ui::create_tray(&handle)?;
            let link = handle.state::<Shell>().config.open_link.clone();
            if let Some(Ok(links::Route::Path(path))) = link.as_deref().map(links::parse) {
                webview::open_path(&handle, path);
            }
            update::start(&handle);
            Ok(())
        })
        .build(tauri::generate_context!())
        .expect("tauri application");

    app.run(|app, event| match event {
        RunEvent::WindowEvent { label, event, .. } if label == WINDOW => match event {
            WindowEvent::Moved(_) | WindowEvent::Resized(_) => {
                if let Some(w) = app.get_webview_window(WINDOW) {
                    ui::save_window_state(&w);
                }
            }
            WindowEvent::CloseRequested { api, .. } => {
                // Closing the window keeps the application in the tray; the tray menu's "Quit" ends it.
                api.prevent_close();
                if let Some(w) = app.get_webview_window(WINDOW) {
                    ui::save_window_state(&w);
                    ui::hide_window(&w);
                }
                app.state::<Shell>().log.event("window.hidden", json!({}));
                // At once, not at the next look: the page stops counting as looked at with the window.
                presence::update(app);
            }
            _ => {}
        },
        // The fall-back, and the recreation after a failed browser process (webview.rs), close the only window before
        // they build the next one: the process stays.
        RunEvent::ExitRequested { code: None, api, .. }
            if app.state::<Shell>().resolver.falling_back() || webview::recreating() =>
        {
            api.prevent_exit();
        }
        RunEvent::Exit => {
            app.state::<Shell>().log.event("process.exit", json!({}));
            restart::start_successor_if_owed(app);
        }
        _ => {}
    });
}
