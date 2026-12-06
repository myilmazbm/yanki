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
        "open" => show_window(app, true),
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
            show_window(app, true);
        }
        "update-retry" => crate::update::user_retry(app),
        "quit" => quit_app(app),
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
                show_window(tray.app_handle(), true);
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

/// Shows the window. `activate`: the user asked (tray, notice, a second launch) and it may take the focus; the shell
/// showing it on its own (first paint) never takes it.
pub fn show_window(app: &AppHandle, activate: bool) {
    let shell = app.state::<Shell>();
    if shell.config.test_hidden {
        shell.log.event("window.show-suppressed", json!({ "activate": activate }));
        return;
    }
    let Some(window) = app.get_webview_window(WINDOW) else {
        return;
    };
    let maximize = shell.maximize_on_show.swap(false, Ordering::Relaxed);
    // Built with focused(false) and never maximized while hidden: show() uses SW_SHOWNOACTIVATE.
    let _ = window.show();
    if window.is_minimized().unwrap_or(false) && activate {
        let _ = window.unminimize();
    }
    let mut maximized = false;
    if maximize {
        if activate {
            // SW_MAXIMIZE activates, which is what the user asked for here.
            maximized = window.maximize().is_ok();
        } else {
            maximized = maximize_without_activation(&window);
        }
    }
    if activate {
        let _ = window.set_focus();
    }
    shell.shown.store(true, Ordering::Relaxed);
    shell.log.event("window.shown", json!({ "activate": activate, "maximized": maximized }));
}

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

/// Ends the application in order (tray "Quit", a second launch's `--quit`, the updater's restart): the window goes, the
/// WebView is made invisible so the page stores what it holds (its drafts), the page gets `LEAVE_GRACE_MS`, then the
/// process exits. No question is asked: the person chose it. The bound is the shell's own timer, so a busy or broken
/// page cannot hold the exit; a second quit while leaving changes nothing.
pub fn quit_app(app: &AppHandle) {
    let shell = app.state::<Shell>();
    if shell.presence.leaving() {
        return;
    }
    if let Some(window) = app.get_webview_window(WINDOW) {
        save_window_state(&window);
        let _ = window.hide();
    }
    let grace = shell.config.test_leave_grace_ms.unwrap_or(LEAVE_GRACE_MS).min(LEAVE_HARD_STOP_MS);
    shell.log.event("process.quit", json!({ "graceMs": grace }));
    crate::presence::leave(app);
    let a = app.clone();
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_millis(grace));
        let b = a.clone();
        if a.run_on_main_thread(move || b.exit(0)).is_err() {
            std::process::exit(0);
        }
        std::thread::sleep(std::time::Duration::from_millis(LEAVE_HARD_STOP_MS));
        a.state::<Shell>().log.event("process.exit-forced", json!({}));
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

    #[test]
    fn the_badge_marks_more_than_nine() {
        let nine = badge_pixels(9);
        let many = badge_pixels(12);
        assert_ne!(nine, many);
        assert_eq!(nine.len(), 16 * 16 * 4);
    }
}
