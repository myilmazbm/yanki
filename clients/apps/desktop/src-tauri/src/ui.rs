//! The tray icon with the unread counter, the taskbar overlay mark, the tray menu, and the window's placement.

use std::sync::atomic::Ordering;
use std::sync::Mutex;

use serde::{Deserialize, Serialize};
use serde_json::json;
use tauri::image::Image;
use tauri::menu::{CheckMenuItem, Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Manager, WebviewWindow};

use crate::address::Source;
use crate::autostart;
use crate::i18n::fill;
use crate::shell::{read_json, write_json, AddressState, Shell};
use crate::webview;

pub const TRAY_ID: &str = "main";
pub const WINDOW: &str = "main";

const SIZE: u32 = 16;

/// 3x5 digits, one row per byte (bits 2..0 = columns left to right).
const DIGITS: [[u8; 5]; 10] = [
    [7, 5, 5, 5, 7],
    [2, 6, 2, 2, 7],
    [7, 1, 7, 4, 7],
    [7, 1, 7, 1, 7],
    [5, 5, 7, 1, 1],
    [7, 4, 7, 1, 7],
    [7, 4, 7, 5, 7],
    [7, 1, 1, 1, 1],
    [7, 5, 7, 5, 7],
    [7, 5, 7, 1, 7],
];

fn put(px: &mut [u8], x: u32, y: u32, rgba: [u8; 4]) {
    if x < SIZE && y < SIZE {
        let i = ((y * SIZE + x) * 4) as usize;
        px[i..i + 4].copy_from_slice(&rgba);
    }
}

/// A red disc with the count (one digit; a plus mark above nine), 16x16 RGBA.
pub fn badge_pixels(count: u32) -> Vec<u8> {
    let mut px = vec![0u8; (SIZE * SIZE * 4) as usize];
    let c = (SIZE as f32 - 1.0) / 2.0;
    for y in 0..SIZE {
        for x in 0..SIZE {
            let (dx, dy) = (x as f32 - c, y as f32 - c);
            if dx * dx + dy * dy <= c * c + 1.0 {
                put(&mut px, x, y, [0xc4, 0x1e, 0x1e, 0xff]);
            }
        }
    }
    let digit = count.min(9) as usize;
    for (row, bits) in DIGITS[digit].iter().enumerate() {
        for col in 0..3u32 {
            if bits & (4 >> col) != 0 {
                for sy in 0..2 {
                    for sx in 0..2 {
                        put(&mut px, 4 + col * 2 + sx, 3 + row as u32 * 2 + sy, [0xff; 4]);
                    }
                }
            }
        }
    }
    if count > 9 {
        for (x, y) in [(13, 2), (12, 3), (13, 3), (14, 3), (13, 4)] {
            put(&mut px, x, y, [0xff; 4]);
        }
    }
    px
}

/// The ids of the tray menu's items as it was last built (a test run chooses an item only if the menu has it).
static MENU_IDS: Mutex<Vec<&'static str>> = Mutex::new(Vec::new());

/// The tray menu as things are now. Built again (`refresh_tray_menu`) when an item comes or goes.
fn build_menu(app: &AppHandle) -> tauri::Result<Menu<tauri::Wry>> {
    let shell = app.state::<Shell>();
    let s = shell.strings;
    let open = MenuItem::with_id(app, "open", s.menu_open, true, None::<&str>)?;
    let autostart_on = autostart::is_enabled(shell.registry.as_ref(), &shell.exe);
    let autostart = CheckMenuItem::with_id(app, "autostart", s.menu_autostart, true, autostart_on, None::<&str>)?;
    let quit = MenuItem::with_id(app, "quit", s.menu_quit, true, None::<&str>)?;
    // Only an address the user gave can be changed from the shell (an administrator's stays as it is); the item is
    // the way back to the setup page from any page, a wrong address included.
    let changeable = shell
        .address
        .lock()
        .map(|a| matches!(&*a, AddressState::Configured(_, Source::User) | AddressState::Missing))
        .unwrap_or(false);
    let change = MenuItem::with_id(app, "change-address", s.menu_change_address, true, None::<&str>)?;
    // Only while the update of this per-user copy has failed, and at most once a day for the same package
    // (update::retry_offered): one more hand-over of that package.
    let retry_offered = crate::update::retry_offered(app);
    let retry = MenuItem::with_id(app, "update-retry", s.menu_update_retry, true, None::<&str>)?;
    let separator = PredefinedMenuItem::separator(app)?;
    let mut items: Vec<&dyn tauri::menu::IsMenuItem<tauri::Wry>> = vec![&open];
    let mut ids = vec!["open"];
    if changeable {
        items.push(&change);
        ids.push("change-address");
    }
    if retry_offered {
        items.push(&retry);
        ids.push("update-retry");
    }
    items.extend([&autostart as &dyn tauri::menu::IsMenuItem<tauri::Wry>, &separator, &quit]);
    ids.extend(["autostart", "quit"]);
    shell.log.event("tray.menu", json!({ "items": ids }));
    if let Ok(mut m) = MENU_IDS.lock() {
        *m = ids;
    }
    Menu::with_items(app, &items)
}

/// Builds the tray menu again (an item came or went, a check mark changed). On the main thread.
pub fn refresh_tray_menu(app: &AppHandle) {
    let a = app.clone();
    let _ = app.run_on_main_thread(move || {
        if let (Some(tray), Ok(menu)) = (a.tray_by_id(TRAY_ID), build_menu(&a)) {
            let _ = tray.set_menu(Some(menu));
        }
    });
}

/// What a tray menu item does (the user's click, or a test run's `--test-tray-item` when the menu has the item).
pub fn on_menu(app: &AppHandle, id: &str) {
    match id {
        "open" => show_window(app, ShowCause::PersonAct),
        "autostart" => {
            let shell = app.state::<Shell>();
            let on = !autostart::is_enabled(shell.registry.as_ref(), &shell.exe);
            let result = autostart::set_enabled(shell.registry.as_ref(), &shell.exe, on);
            shell.log.event("autostart.set", json!({ "on": on, "ok": result.is_ok() }));
            refresh_tray_menu(app);
        }
        "change-address" => {
            let shell = app.state::<Shell>();
            if let Ok(mut r) = shell.retry.lock() {
                r.generation += 1;
                r.next_at = None;
            }
            shell.log.event("tray.change-address", json!({}));
            webview::navigate(app, webview::local_page("setup.html"));
            show_window(app, ShowCause::PersonAct);
        }
        "update-retry" => crate::update::user_retry(app),
        // With a call, asked once first (K7, ring.rs).
        "quit" => crate::ring::tray_quit(app),
        _ => {}
    }
}

/// Whether the tray menu, as last built, has this item.
pub fn menu_has(id: &str) -> bool {
    MENU_IDS.lock().map(|m| m.contains(&id)).unwrap_or(false)
}

pub fn create_tray(app: &AppHandle) -> tauri::Result<()> {
    let s = app.state::<Shell>().strings;
    let menu = build_menu(app)?;
    let mut builder = TrayIconBuilder::with_id(TRAY_ID)
        .tooltip(s.app_name)
        .menu(&menu)
        .show_menu_on_left_click(false)
        .on_menu_event(move |app, event| on_menu(app, event.id().as_ref()))
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
                show_window(tray.app_handle(), ShowCause::PersonAct);
            }
        });
    if let Some(icon) = app.default_window_icon() {
        builder = builder.icon(icon.clone());
    }
    builder.build(app)?;
    Ok(())
}

/// The unread counter: the tray icon's mark and tooltip, and the taskbar button's overlay.
pub fn set_unread(app: &AppHandle, count: u32) -> tauri::Result<()> {
    let shell = app.state::<Shell>();
    shell.unread.store(count, Ordering::Relaxed);
    let badge = (count > 0).then(|| Image::new_owned(badge_pixels(count), SIZE, SIZE));
    if let Some(tray) = app.tray_by_id(TRAY_ID) {
        match &badge {
            Some(b) => tray.set_icon(Some(b.clone()))?,
            None => tray.set_icon(app.default_window_icon().cloned())?,
        }
        let tip = if count == 0 {
            shell.strings.app_name.to_string()
        } else {
            fill(shell.strings.tray_unread, "n", &count.to_string())
        };
        tray.set_tooltip(Some(tip))?;
    }
    if let Some(window) = app.get_webview_window(WINDOW) {
        window.set_overlay_icon(badge)?;
    }
    shell.log.event("tray.unread", json!({ "count": count }));
    Ok(())
}

/// One step of bringing the window up (`show_plan`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ShowStep {
    /// tao's `show()`: `ShowWindow(SW_SHOW)` while tao believes the window hidden, nothing otherwise (see `show_plan`).
    TaoShow,
    /// Restored from the taskbar if the person had minimized it (tao's `unminimize()`, `SW_RESTORE`).
    Unminimize,
    /// The one request for the foreground of a person's act: the ordinary `SetForegroundWindow`, once
    /// (`ask_foreground`). Windows decides; nothing retries it.
    Foreground,
    /// The shell's own `ShowWindow(SW_SHOWNOACTIVATE)` (`show_without_activation`).
    ShowNoActivate,
    /// `maximize_without_activation`.
    MaximizeNoActivate,
}

/// Why the window is shown: who asked for it (`show_plan` turns it into steps).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ShowCause {
    /// The first paint of a start a person made: the Start menu or another shortcut, a `yanki://` link clicked while
    /// the shell was not running (the protocol's command line, `--open-link`). The person expects to type in it.
    PersonStart,
    /// The first paint of the updater's relaunch (`--after-update`, the installer's `LaunchAfterUpdate`): nobody asked
    /// for this window, and the person may be working in another program.
    UpdaterRelaunch,
    /// A person asked the running shell: the tray icon or its "open" or "change address" item, a notice, a second
    /// launch and the `yanki://` link it hands over.
    PersonAct,
}

impl ShowCause {
    /// Whether this show asks Windows for the foreground (the log's `activate`).
    pub fn activates(self) -> bool {
        self != ShowCause::UpdaterRelaunch
    }
}

/// The first paint's show for a start with this command line: `None` for a start in the tray (`--background`, the
/// sign-in start, or `--after-update` after a hand-over made in the tray: `update::starts_in_tray` sets `background`
/// before this is read). A start without `--after-update` is a person's (decision of the lead, after the
/// `m4-desktop-focus` review): the shell asks once and Windows decides.
pub fn first_paint_cause(config: &crate::config::Config) -> Option<ShowCause> {
    if config.background {
        None
    } else if config.after_update {
        Some(ShowCause::UpdaterRelaunch)
    } else {
        Some(ShowCause::PersonStart)
    }
}

/// What showing the window does. The shell never forces the foreground and never sends input (lead's decision after the
/// `m4-desktop-focus` decisions round): only ordinary calls ask Windows, and Windows decides each of them. The show or
/// restore of a hidden or minimized window activates as Windows allows (`SW_SHOW`, `SW_RESTORE`); a person's act adds
/// one explicit `SetForegroundWindow`, last. When Windows refuses, the window stays where it is and Windows flashes its
/// taskbar button (`SetForegroundWindow`, "Remarks"); the shell does not retry a refused request, attach to another
/// thread's input, change the foreground lock or send a key.
/// tao's `set_focus()` is never called (clippy.toml names it): when `SetForegroundWindow` fails it presses a synthetic
/// Alt key (`SendInput`) and asks again (tao 0.38 `force_window_active`, platform_impl/windows/window.rs).
/// - `PersonStart`: tao's `show()`, which asks Windows for the foreground once (`SW_SHOW`), as the first paint did
///   before the quiet show existed (a person who started Yankı and went on to another window keeps the keyboard by
///   Windows' own foreground rule). A saved maximized state is applied without a second activation.
/// - `UpdaterRelaunch`: shown without asking for the foreground (`show_without_activation`), maximized the same way.
/// - `PersonAct`: brought up through tao (`show()`, which brings tao back in step after a quiet show), restored if the
///   person had minimized it, maximized as saved without activation, then the one `SetForegroundWindow`
///   (`ShowStep::Foreground`): what the vendor's own samples do for a notification area click and a notice click. The
///   person's act gives the shell's process the right to it (README, "Pencerenin gösterilmesi ve ön plan").
///
/// The quiet plan never goes through tao: tao 0.38 builds a window with `focused(false)` with its "do not focus"
/// marker set, but clears the marker at the end of creating it (platform_impl/windows/window.rs, the `!focused` branch
/// at the end of `init`), so every later `show()` is `ShowWindow(SW_SHOW)` ("activates the window",
/// window_state.rs, the last step of `apply_diff`). Windows grants that activation whenever the foreground lock lets
/// it: always on a desktop without recent input (the foreground lock time-out has expired), which is a CI runner, and a
/// person who has not touched the keyboard or mouse for a few minutes.
///
/// The keyboard follows the activation without any focus call of the shell: `DefWindowProc` gives the activated,
/// not minimized window the keyboard focus (`WM_ACTIVATE`, "Remarks"; tao handles no `WM_ACTIVATE`), and wry's subclass
/// of the window moves it into the WebView on that `WM_SETFOCUS` (wry 0.58 webview2/mod.rs, `parent_subclass_proc`:
/// `MoveFocus(PROGRAMMATIC)`), where the page's own focused element (the composer) takes it.
pub fn show_plan(cause: ShowCause, minimized: bool, maximize: bool) -> Vec<ShowStep> {
    let mut steps = Vec::new();
    match cause {
        ShowCause::PersonAct => {
            steps.push(ShowStep::TaoShow);
            if minimized {
                steps.push(ShowStep::Unminimize);
            }
            if maximize {
                steps.push(ShowStep::MaximizeNoActivate);
            }
            steps.push(ShowStep::Foreground);
        }
        ShowCause::PersonStart => {
            steps.push(ShowStep::TaoShow);
            if maximize {
                steps.push(ShowStep::MaximizeNoActivate);
            }
        }
        ShowCause::UpdaterRelaunch => {
            steps.push(ShowStep::ShowNoActivate);
            if maximize {
                steps.push(ShowStep::MaximizeNoActivate);
            }
        }
    }
    steps
}

/// Shows the window (`show_plan` says how).
pub fn show_window(app: &AppHandle, cause: ShowCause) {
    let activate = cause.activates();
    let shell = app.state::<Shell>();
    if shell.config.test_hidden {
        shell.log.event("window.show-suppressed", json!({ "activate": activate }));
        return;
    }
    let Some(window) = app.get_webview_window(WINDOW) else {
        return;
    };
    trace_focus(app, "before-show");
    if !test_show_allowed(&window, "show", shell.maximize_on_show.load(Ordering::Relaxed)) {
        return;
    }
    let maximize = shell.maximize_on_show.swap(false, Ordering::Relaxed);
    let minimized = window.is_minimized().unwrap_or(false);
    let mut maximized = false;
    let mut granted = None;
    for step in show_plan(cause, minimized, maximize) {
        match step {
            ShowStep::TaoShow => {
                let _ = window.show();
            }
            ShowStep::Unminimize => {
                let _ = window.unminimize();
            }
            ShowStep::Foreground => granted = Some(ask_foreground(&window)),
            ShowStep::ShowNoActivate => {
                show_without_activation(&window);
            }
            ShowStep::MaximizeNoActivate => maximized = maximize_without_activation(&window),
        }
    }
    shell.shown.store(true, Ordering::Relaxed);
    shell.log.event(
        "window.shown",
        json!({
            "activate": activate,
            "cause": format!("{cause:?}"),
            "maximized": maximized,
            "foregroundGranted": granted,
        }),
    );
    trace_focus(app, "after-show");
    trace_focus_later(app, "after-show-1s", 1_000);
}

/// The one request for the foreground a person's act makes (`ShowStep::Foreground`): the ordinary
/// `SetForegroundWindow`, once. True: Windows granted it. When Windows refuses, nothing more is done: no retry, no
/// attached input, no change of the foreground lock, no key; Windows flashes the taskbar button. The only call of
/// `SetForegroundWindow` in the shell (clippy.toml names it, with tao's `set_focus()` and the input calls).
#[allow(clippy::disallowed_methods)]
fn ask_foreground(window: &WebviewWindow) -> bool {
    use windows::Win32::UI::WindowsAndMessaging::SetForegroundWindow;
    let Ok(h) = window.hwnd() else {
        return false;
    };
    unsafe { SetForegroundWindow(windows::Win32::Foundation::HWND(h.0 as _)).as_bool() }
}

/// Shows the window without activating it: `ShowWindow(SW_SHOWNOACTIVATE)`, not tao's `show()` (`show_plan`). False:
/// it was shown already, or it has no handle. Reached by the updater's relaunch (`ShowCause::UpdaterRelaunch`) and a
/// test run's `--test-show`, nothing else.
///
/// tao keeps believing the window hidden until the next `show()` or `hide()` through it (tao 0.38 learns "maximized"
/// and "minimized" from WM_SIZE, never "visible"). The rule that keeps this safe: tao acts on its flags only when a
/// call changes one (`WindowFlags::apply_diff` returns at once when old and new flags are equal, window_state.rs), and
/// then, with "visible" unset, it hides the window (`SW_HIDE`). So while the window is shown this way, no tao call may
/// change a flag. What the shell and tao do in that state:
/// - tao's DPI handler (event_loop.rs, WM_DPICHANGED) unsets "maximized" when the inner size changes: for a window that
///   is not maximized the flag is already unset (no change, nothing happens); for a maximized one it keeps the size
///   (`allow_resize` is false) and makes no call. A scale change, a move to another monitor, docking or a remote
///   session's reconnect therefore leave the window shown.
/// - `set_position` and `set_size` unset "maximized" the same way: they change a flag only on a maximized window. The
///   shell calls them before the first show (`restore_window_state`) and in test runs (`--test-bounds`, never on a
///   maximized window in the flows).
/// - Every other tao setter that changes a flag (resizable, always on top, decorations, focusable, ...) would hide
///   the window: the shell calls none, and the pages have no window permission (`capabilities`).
/// - `hide()` through tao alone would change nothing: `hide_window` hides it itself first.
/// - The person's next show (`ShowCause::PersonAct`) goes through tao's `show()`, which brings tao back in step;
///   its one `SetForegroundWindow` follows. On that first `show()` tao writes the style without
///   `WS_VISIBLE` (it believes the window hidden), refreshes the frame, then `SW_SHOW`s it: on a window already on
///   screen this works like `WM_SETREDRAW` off and on, a repaint at most; not yet seen on a real desktop (the presence
///   `focus` flow passes this path; a person's tray click on a window the shell showed on its own is the check).
pub fn show_without_activation(window: &WebviewWindow) -> bool {
    use windows::Win32::UI::WindowsAndMessaging::{IsWindowVisible, ShowWindow, SW_SHOWNOACTIVATE};
    let Ok(h) = window.hwnd() else {
        return false;
    };
    let hwnd = windows::Win32::Foundation::HWND(h.0 as _);
    unsafe {
        if IsWindowVisible(hwnd).as_bool() {
            return false;
        }
        if !test_show_allowed(window, "show-no-activate", false) {
            return false;
        }
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    }
    true
}

/// Test runs with `--test-offscreen-only` (the harness gives it on a machine that is not a desktop of its own): a show
/// goes on only if the window lies off every monitor and is not about to be maximized onto one; otherwise it is refused
/// and the log says so (`window.show-refused`, which stops the harness). Nothing of it is in the product build.
#[cfg(feature = "test-run")]
pub fn test_show_allowed(window: &WebviewWindow, what: &str, maximize: bool) -> bool {
    let shell = window.app_handle().state::<Shell>();
    if !shell.config.test_offscreen_only {
        return true;
    }
    let (Ok(pos), Ok(size)) = (window.outer_position(), window.outer_size()) else {
        shell.log.event("window.show-refused", json!({ "what": what, "reason": "no-bounds" }));
        return false;
    };
    let monitors: Vec<(i32, i32, u32, u32)> = window
        .available_monitors()
        .unwrap_or_default()
        .iter()
        .map(|m| (m.position().x, m.position().y, m.size().width, m.size().height))
        .collect();
    let rect = (pos.x, pos.y, size.width, size.height);
    let reason = if monitors.is_empty() {
        Some("no-monitors")
    } else if maximize {
        Some("maximized")
    } else if monitors.iter().any(|m| overlaps(rect, *m)) {
        Some("on-screen")
    } else {
        None
    };
    if let Some(reason) = reason {
        shell.log.event(
            "window.show-refused",
            json!({ "what": what, "reason": reason, "x": rect.0, "y": rect.1, "w": rect.2, "h": rect.3 }),
        );
        return false;
    }
    true
}

#[cfg(not(feature = "test-run"))]
#[inline(always)]
pub fn test_show_allowed(_window: &WebviewWindow, _what: &str, _maximize: bool) -> bool {
    true
}

/// Whether two rectangles (x, y, width, height) share any pixel.
#[cfg(any(test, feature = "test-run"))]
pub fn overlaps(a: (i32, i32, u32, u32), b: (i32, i32, u32, u32)) -> bool {
    let (ax, ay, aw, ah) = (a.0 as i64, a.1 as i64, a.2 as i64, a.3 as i64);
    let (bx, by, bw, bh) = (b.0 as i64, b.1 as i64, b.2 as i64, b.3 as i64);
    ax < bx + bw && bx < ax + aw && ay < by + bh && by < ay + ah
}

/// Hides the window: itself first (a window shown by `show_without_activation` is hidden in tao's eyes, and tao's
/// `hide()` would do nothing), then through tao, so that tao's state says hidden either way.
pub fn hide_window(window: &WebviewWindow) {
    use windows::Win32::UI::WindowsAndMessaging::{ShowWindow, SW_HIDE};
    if let Ok(h) = window.hwnd() {
        let _ = unsafe { ShowWindow(windows::Win32::Foundation::HWND(h.0 as _), SW_HIDE) };
    }
    let _ = window.hide();
}

/// Test runs only (nothing of it is in the product build): who holds the foreground at a step around showing the
/// window, so that a run where the window took it names the step at which it moved. `threadActive`: the window is the
/// UI thread's active window (an activation Windows did not turn into the foreground still shows there).
#[cfg(feature = "test-run")]
pub fn trace_focus(app: &AppHandle, step: &str) {
    use windows::Win32::UI::Input::KeyboardAndMouse::GetActiveWindow;
    use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId, IsWindowVisible};
    let shell = app.state::<Shell>();
    if !shell.config.test {
        return;
    }
    let hwnd =
        app.get_webview_window(WINDOW).and_then(|w| w.hwnd().ok()).map(|h| windows::Win32::Foundation::HWND(h.0 as _));
    let (foreground, foreground_pid, thread_active, visible) = unsafe {
        let fg = GetForegroundWindow();
        let mut pid = 0u32;
        if !fg.is_invalid() {
            GetWindowThreadProcessId(fg, Some(&mut pid));
        }
        let active = GetActiveWindow();
        (
            hwnd.is_some_and(|h| h == fg),
            pid,
            hwnd.is_some_and(|h| h == active),
            hwnd.is_some_and(|h| IsWindowVisible(h).as_bool()),
        )
    };
    shell.log.event(
        "focus.trace",
        json!({ "step": step, "foreground": foreground, "foregroundPid": foreground_pid, "pid": std::process::id(),
                "threadActive": thread_active, "visible": visible }),
    );
}

#[cfg(not(feature = "test-run"))]
#[inline(always)]
pub fn trace_focus(_app: &AppHandle, _step: &str) {}

/// `trace_focus` once more after a moment, on the UI thread (test runs only).
#[cfg(feature = "test-run")]
pub fn trace_focus_later(app: &AppHandle, step: &'static str, ms: u64) {
    if !app.state::<Shell>().config.test {
        return;
    }
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_millis(ms));
        let b = a.clone();
        let _ = a.run_on_main_thread(move || trace_focus(&b, step));
    });
}

#[cfg(not(feature = "test-run"))]
#[inline(always)]
pub fn trace_focus_later(_app: &AppHandle, _step: &'static str, _ms: u64) {}

/// Whether Windows itself has the window maximized (tao learns it from the WM_SIZE that follows, which a handler
/// running in between would not see yet).
fn is_zoomed(window: &WebviewWindow) -> bool {
    window
        .hwnd()
        .map(|h| unsafe {
            windows::Win32::UI::WindowsAndMessaging::IsZoomed(windows::Win32::Foundation::HWND(h.0 as _)).as_bool()
        })
        .unwrap_or(false)
}

/// Maximizes the shown window without activating it. Windows has no "show maximized, not activated" command
/// (SW_MAXIMIZE activates, and tao uses it for a window whose saved state is maximized), so this does what
/// SW_MAXIMIZE does to the placement, minus the activation: the restored rectangle is recorded as it is now, the
/// window takes the maximized style and the work area of its monitor, its resize borders outside it. tao and the
/// window-state file learn the state from the WM_SIZE (SIZE_MAXIMIZED) that follows. False: nothing was changed.
fn maximize_without_activation(window: &WebviewWindow) -> bool {
    use windows::Win32::Foundation::{HWND, POINT, RECT};
    use windows::Win32::Graphics::Gdi::{
        ClientToScreen, GetMonitorInfoW, MonitorFromWindow, MONITORINFO, MONITOR_DEFAULTTONEAREST,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        GetClientRect, GetWindowLongPtrW, GetWindowPlacement, GetWindowRect, SetWindowLongPtrW, SetWindowPlacement,
        SetWindowPos, GWL_STYLE, SWP_FRAMECHANGED, SWP_NOACTIVATE, SWP_NOZORDER, SW_SHOWNA, WINDOWPLACEMENT,
        WS_MAXIMIZE,
    };
    let Ok(h) = window.hwnd() else {
        return false;
    };
    let hwnd = HWND(h.0 as _);
    unsafe {
        let mut placement =
            WINDOWPLACEMENT { length: std::mem::size_of::<WINDOWPLACEMENT>() as u32, ..Default::default() };
        if GetWindowPlacement(hwnd, &mut placement).is_err() {
            return false;
        }
        // The rectangle "restore" returns to: the one the window is shown in now. SW_SHOWNA neither activates nor
        // changes the visible state.
        placement.showCmd = SW_SHOWNA.0 as u32;
        if SetWindowPlacement(hwnd, &placement).is_err() {
            return false;
        }
        let (mut outer, mut client) = (RECT::default(), RECT::default());
        let mut origin = POINT { x: 0, y: 0 };
        if GetWindowRect(hwnd, &mut outer).is_err()
            || GetClientRect(hwnd, &mut client).is_err()
            || !ClientToScreen(hwnd, &mut origin).as_bool()
        {
            return false;
        }
        // The (DWM-invisible) resize border, as wide on the left as at the bottom; a maximized window has it
        // outside the work area on every side.
        let border_x = (origin.x - outer.left).max(0);
        let border_y = (outer.bottom - (origin.y + client.bottom)).max(0);
        let mut info = MONITORINFO { cbSize: std::mem::size_of::<MONITORINFO>() as u32, ..Default::default() };
        if !GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mut info).as_bool() {
            return false;
        }
        let work = info.rcWork;
        let style = GetWindowLongPtrW(hwnd, GWL_STYLE);
        SetWindowLongPtrW(hwnd, GWL_STYLE, style | WS_MAXIMIZE.0 as isize);
        SetWindowPos(
            hwnd,
            None,
            work.left - border_x,
            work.top - border_y,
            work.right - work.left + 2 * border_x,
            work.bottom - work.top + 2 * border_y,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED,
        )
        .is_ok()
    }
}

/// The moment the page is given between becoming hidden and the end of the process (`quit_app`). What it needs was
/// measured (README, "Çıkış"): an idle page learns it is hidden ~40 ms after the quit and starts the drafts' write at
/// once (WebView2's browser process finishes the write after the shell); what matters is that the page's script lives
/// until it starts the write, so the bound leaves room for a page busy on its way out and stays under half a second.
pub const LEAVE_GRACE_MS: u64 = 300;
/// The process ends this long after the bound even if the main thread does not get to it (a hung event loop).
const LEAVE_HARD_STOP_MS: u64 = 5_000;
/// The most the page is given when Windows ends the session or an installer closes the application, whatever a test
/// run asks: Windows allows an application five seconds to answer each of the two messages before it offers to end it
/// or ends it ("Shutdown Changes for Windows Vista"), Restart Manager thirty before it forces it (`RmShutdown`,
/// `RmForceShutdown`). A fifth of the shorter one.
pub const SESSION_GRACE_MAX_MS: u64 = 1_000;

/// How long the true `WM_ENDSESSION` still waits before it is passed on: what is left of the page's moment (`bound`,
/// `LEAVE_GRACE_MS` or a test run's, never above `SESSION_GRACE_MAX_MS`) since the first word of the end
/// (`since_first_ms`). Windows sends the end at once after the question when every program answered (0.3 ms apart on
/// the runner, 2026-12-08), so the moment is usually spent here; when the two came further apart it is partly or
/// wholly spent already and nothing more is added.
pub fn session_grace_ms(bound: u64, since_first_ms: u64) -> u64 {
    bound.min(SESSION_GRACE_MAX_MS).saturating_sub(since_first_ms)
}

/// Ends the application in order (tray "Quit", a second launch's `--quit`, the updater's restart): a page in a call is
/// told to leave it and no ring's notification stays behind (ring.rs), the window goes, the WebView is made invisible so
/// the page stores what it holds (its drafts), the page gets `LEAVE_GRACE_MS`, then the process exits. No question is
/// asked here: the person chose it (the tray's Quit asked before, with a call: `ring::tray_quit`), or nobody can be asked.
/// The bound is the shell's own timer, so a busy or broken page cannot hold the exit; a second quit while leaving
/// changes nothing. Windows's end of the session and an installer's close request give the page the same moment in their
/// own handler (`presence::on_session_end`). A successor owed to a start by the installer (restart.rs) is started on every
/// way out.
pub fn quit_app(app: &AppHandle) {
    let shell = app.state::<Shell>();
    if shell.presence.leaving() {
        return;
    }
    // First, while the page still runs as it was: its moment below is the same for the call's leave and its drafts.
    crate::ring::leaving(app, "quit");
    if let Some(window) = app.get_webview_window(WINDOW) {
        save_window_state(&window);
        hide_window(&window);
    }
    let grace = shell.config.test_leave_grace_ms.unwrap_or(LEAVE_GRACE_MS).min(LEAVE_HARD_STOP_MS);
    shell.log.event("process.quit", json!({ "graceMs": grace }));
    crate::presence::leave(app);
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_millis(grace));
        let b = a.clone();
        if a.run_on_main_thread(move || b.exit(0)).is_err() {
            crate::restart::start_successor_if_owed(&a);
            std::process::exit(0);
        }
        std::thread::sleep(std::time::Duration::from_millis(LEAVE_HARD_STOP_MS));
        a.state::<Shell>().log.event("process.exit-forced", json!({}));
        crate::restart::start_successor_if_owed(&a);
        std::process::exit(0);
    });
}

#[derive(Serialize, Deserialize, Default, Clone, Copy, Debug, PartialEq)]
pub struct WindowState {
    pub x: i32,
    pub y: i32,
    pub w: u32,
    pub h: u32,
    pub maximized: bool,
}

/// Whether a saved rectangle still lands on a monitor (its centre inside one, and not absurdly small).
pub fn on_some_monitor(state: &WindowState, monitors: &[(i32, i32, u32, u32)]) -> bool {
    if state.w < 200 || state.h < 150 {
        return false;
    }
    let cx = state.x as i64 + state.w as i64 / 2;
    let cy = state.y as i64 + state.h as i64 / 2;
    monitors
        .iter()
        .any(|&(x, y, w, h)| cx >= x as i64 && cx < x as i64 + w as i64 && cy >= y as i64 && cy < y as i64 + h as i64)
}

pub fn save_window_state(window: &WebviewWindow) {
    let shell = window.app_handle().state::<Shell>();
    if window.is_minimized().unwrap_or(false) {
        return;
    }
    let maximized = window.is_maximized().unwrap_or(false) || is_zoomed(window);
    let previous: WindowState = read_json(&shell.paths.window_state);
    // A maximized window keeps the restored rectangle it had.
    let state = if maximized {
        WindowState { maximized: true, ..previous }
    } else {
        let (Ok(pos), Ok(size)) = (window.outer_position(), window.inner_size()) else {
            return;
        };
        WindowState { x: pos.x, y: pos.y, w: size.width, h: size.height, maximized: false }
    };
    if state != previous {
        let _ = write_json(&shell.paths.window_state, &state);
    }
}

pub fn restore_window_state(window: &WebviewWindow) {
    let shell = window.app_handle().state::<Shell>();
    let state: WindowState = read_json(&shell.paths.window_state);
    if state.w == 0 {
        return;
    }
    let monitors: Vec<(i32, i32, u32, u32)> = window
        .available_monitors()
        .unwrap_or_default()
        .iter()
        .map(|m| (m.position().x, m.position().y, m.size().width, m.size().height))
        .collect();
    if !on_some_monitor(&state, &monitors) {
        shell.log.event("window.state-ignored", json!({}));
        return;
    }
    let _ = window.set_position(tauri::PhysicalPosition::new(state.x, state.y));
    let _ = window.set_size(tauri::PhysicalSize::new(state.w, state.h));
    // Never maximized while hidden: tao would apply it with SW_MAXIMIZE when the window is shown, which activates
    // it. `show_window` maximizes it then, without activation when the shell shows it on its own.
    shell.maximize_on_show.store(state.maximized, Ordering::Relaxed);
    shell.log.event(
        "window.restored",
        json!({ "x": state.x, "y": state.y, "w": state.w, "h": state.h, "maximized": state.maximized }),
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_window_off_every_monitor_is_not_restored() {
        let monitors = [(0, 0, 1920, 1080), (1920, 0, 2560, 1440)];
        let on = WindowState { x: 100, y: 100, w: 1200, h: 800, maximized: false };
        assert!(on_some_monitor(&on, &monitors));
        assert!(on_some_monitor(&WindowState { x: 2500, ..on }, &monitors));
        assert!(!on_some_monitor(&WindowState { x: -5000, ..on }, &monitors));
        assert!(!on_some_monitor(&WindowState { w: 10, ..on }, &monitors));
    }

    /// The first paint of a start with this command line (`None`: no show), as `main` and `webview.rs` reach it.
    fn first_paint(args: &[&str], in_tray_after_update: bool) -> Option<(ShowCause, Vec<ShowStep>)> {
        let mut argv = vec!["yanki-desktop.exe".to_string()];
        argv.extend(args.iter().map(|s| s.to_string()));
        let mut config = crate::config::parse(&argv);
        // `update::starts_in_tray`: the installer's relaunch after a hand-over made while the window was in the tray.
        if in_tray_after_update && config.after_update {
            config.background = true;
        }
        first_paint_cause(&config).map(|c| (c, show_plan(c, false, true)))
    }

    /// Whether a plan asks Windows for the foreground (`SW_SHOW`, `SW_RESTORE`, `SetForegroundWindow`).
    fn asks(steps: &[ShowStep]) -> bool {
        steps.iter().any(|s| matches!(s, ShowStep::TaoShow | ShowStep::Unminimize | ShowStep::Foreground))
    }

    /// How many explicit requests for the foreground a plan makes (`SetForegroundWindow`).
    fn requests(steps: &[ShowStep]) -> usize {
        steps.iter().filter(|s| **s == ShowStep::Foreground).count()
    }

    #[test]
    fn a_person_s_start_and_act_ask_for_the_foreground_the_updater_s_relaunch_does_not() {
        use ShowStep::*;
        // A person's cold start: the Start-menu shortcut (no switch) and the protocol's command line (`--open-link`).
        // Shown through tao's activating show, once: no further request.
        for args in [&[][..], &["--open-link", "yanki://chat/0190f3a2-0000-7000-8000-000000000001"][..]] {
            let (cause, steps) = first_paint(args, false).expect("shown");
            assert_eq!(cause, ShowCause::PersonStart, "{args:?}");
            assert_eq!(steps, vec![TaoShow, MaximizeNoActivate], "{args:?}");
            assert!(cause.activates() && asks(&steps) && requests(&steps) == 0);
        }
        // The updater's relaunch with the window shown at the hand-over: never asks.
        let (cause, steps) = first_paint(&["--after-update"], false).expect("shown");
        assert_eq!(cause, ShowCause::UpdaterRelaunch);
        assert_eq!(steps, vec![ShowNoActivate, MaximizeNoActivate]);
        assert!(!cause.activates() && !asks(&steps));
        assert_eq!(show_plan(cause, false, false), vec![ShowNoActivate]);
        // Starts in the tray show nothing: the sign-in start (`--background`) and the relaunch after a hand-over made
        // in the tray.
        assert_eq!(first_paint(&["--background"], false), None);
        assert_eq!(first_paint(&["--after-update"], true), None);
        // A person asked the running shell (tray, menu, notice, second launch): brought up, restored if minimized,
        // maximized as saved without activation, and the foreground asked for once, last, by the ordinary call.
        assert_eq!(show_plan(ShowCause::PersonAct, false, false), vec![TaoShow, Foreground]);
        assert_eq!(
            show_plan(ShowCause::PersonAct, true, true),
            vec![TaoShow, Unminimize, MaximizeNoActivate, Foreground]
        );
        // No cause ends in a forced foreground: the plan has no step for tao's `set_focus()` (clippy.toml forbids the
        // call). The activating show and restore (`SW_SHOW`, `SW_RESTORE`) are ordinary requests Windows decides; a
        // person's act adds exactly one explicit request, as the last step, and nothing asks again after it. A
        // window hidden in the tray while minimized therefore meets three ordinary requests, none repeated.
        for cause in [ShowCause::PersonStart, ShowCause::UpdaterRelaunch, ShowCause::PersonAct] {
            for (minimized, maximize) in [(false, false), (true, false), (false, true), (true, true)] {
                let steps = show_plan(cause, minimized, maximize);
                let want = usize::from(cause == ShowCause::PersonAct);
                assert_eq!(requests(&steps), want, "{cause:?} {minimized} {maximize}");
                if want == 1 {
                    assert_eq!(steps.last(), Some(&Foreground), "{cause:?} {minimized} {maximize}");
                }
                // Each kind of activating step at most once.
                for kind in [TaoShow, Unminimize, Foreground] {
                    let n = steps.iter().filter(|s| **s == kind).count();
                    assert!(n <= 1, "{cause:?} {minimized} {maximize} {kind:?}");
                }
            }
        }
    }

    #[test]
    fn the_page_s_moment_at_a_session_end_is_bounded_and_counted_from_the_first_word() {
        // The runner's installer close: the end 0.3 ms after the question; the whole moment is given at the end.
        assert_eq!(session_grace_ms(LEAVE_GRACE_MS, 0), LEAVE_GRACE_MS);
        // A sign-out where the end came later: only what is left, nothing once it is spent.
        assert_eq!(session_grace_ms(LEAVE_GRACE_MS, 120), LEAVE_GRACE_MS - 120);
        assert_eq!(session_grace_ms(LEAVE_GRACE_MS, 4_000), 0);
        // Never more than a second, whatever a test run asks: Windows allows five for each message.
        assert_eq!(session_grace_ms(60_000, 0), SESSION_GRACE_MAX_MS);
        const { assert!(LEAVE_GRACE_MS <= SESSION_GRACE_MAX_MS && SESSION_GRACE_MAX_MS * 5 <= 5_000) };
    }

    #[test]
    fn a_window_off_every_monitor_does_not_overlap_one() {
        let screen = (0, 0, 2560, 1440);
        assert!(overlaps((120, 140, 900, 640), screen));
        assert!(overlaps((-899, 0, 900, 640), screen), "one column on screen");
        assert!(!overlaps((-900, 0, 900, 640), screen));
        assert!(!overlaps((20000, 20000, 1200, 800), screen));
        assert!(!overlaps((2560, 0, 100, 100), screen));
    }

    #[test]
    fn the_badge_marks_more_than_nine() {
        let nine = badge_pixels(9);
        let many = badge_pixels(12);
        assert_ne!(nine, many);
        assert_eq!(nine.len(), 16 * 16 * 4);
    }
}
