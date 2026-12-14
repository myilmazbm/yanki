//! Command line. Product switches: `--background` (start at sign-in: tray only), `--open-link <yanki://…>`, `--quit`
//! (asks a running shell to exit), `--after-update` (the package started the application after the shell's own update,
//! success or failure), `--restarted` (Restart Manager restarted it after an installation the shell did not start,
//! restart.rs; a start by an installer as `--after-update` is, but its window is decided by its own command line, never
//! by the record of an earlier update of the shell's), `--wait-pid <pid>` (a successor waits for the run that started it
//! to be gone, restart.rs).
//!
//! `--open-link` is the last switch read: everything after its value is ignored. The installer registers the
//! protocol as `"<exe>" --open-link "%1"`, so whatever a link smuggles past `%1` (a quote, more switches) lands
//! there and is dropped.
//!
//! The `--test-*` switches exist only in a test build (cargo feature `test-run`, which the scenario harness builds
//! into its own target folder). There they make the run a test run: its data folder is the one given, the registry
//! is an in-memory stand-in, notifications, external links and the download prompt are recorded instead of shown,
//! and the log carries addresses. None of them grants a page anything. A product build that is given one does not
//! start at all (`refused_test_switch`), so a harness pointed at the wrong binary can never touch the real profile.

use std::path::PathBuf;

use crate::policy::TestArgs;

#[derive(Debug, Default, Clone)]
pub struct Config {
    pub background: bool,
    pub quit: bool,
    pub after_update: bool,
    /// Restart Manager's restart (`--restarted`; `after_update` is set too).
    pub restarted: bool,
    /// The run this start waits for before anything else (`restart::wait_for_predecessor`).
    pub wait_pid: Option<u32>,
    pub open_link: Option<String>,
    /// Any `--test-*` switch was given.
    pub test: bool,
    pub test_data_dir: Option<PathBuf>,
    /// Never show the window (scenarios run hidden).
    pub test_hidden: bool,
    pub test_args: TestArgs,
    pub test_download_dir: Option<PathBuf>,
    /// The answer the download prompt records instead of asking: `yes` or `no`.
    pub test_download_answer: Option<String>,
    /// Stand-ins for the two registry values of `address.rs`.
    pub test_policy_url: Option<String>,
    pub test_installed_url: Option<String>,
    /// Commands a second test launch hands to the running one.
    pub test_bounds: Option<(i32, i32, u32, u32)>,
    pub test_probe: bool,
    pub test_show: bool,
    /// A tray menu item's id: chosen as if the user had clicked it, if the menu has it now (a second test launch).
    pub test_tray_item: Option<String>,
    /// What a second test launch says about the window and the session (presence.rs): `foreground`, `background` or
    /// `auto` (the foreground window, as Windows says again), `lock`, `unlock`, `disconnect`, `connect` (a session
    /// event, as Windows sends it), `minimize`, `restore` (the window, without activation), `session-query`,
    /// `session-end`, `session-called-off` (the end of the session, through the handler the window's messages call).
    pub test_presence: Option<String>,
    /// The moment the page is given before the process ends (ms), in place of `ui::LEAVE_GRACE_MS`.
    pub test_leave_grace_ms: Option<u64>,
    /// The updater's test switches (update.rs).
    pub test_update: TestUpdate,
    /// The policy value `UseSystemProxyResolver` in the test run's in-memory registry (`--test-proxy-resolver-policy`).
    /// Read only in a test build.
    #[cfg_attr(not(feature = "test-run"), allow(dead_code))]
    pub test_proxy_resolver_policy: Option<u32>,
    /// The UI thread sleeps this long at the start of the run's setup (`--test-hang-ui-ms`): a first instance that
    /// answers nothing, for the bound of a hand-over (instance.rs).
    pub test_hang_ui_ms: Option<u64>,
    /// How long a web view's creation may take (ms), in place of `instance::CREATE_BOUND_MS`.
    pub test_create_bound_ms: Option<u64>,
    /// A product build was given a `--test-*` switch before `--open-link`: the process exits at once.
    pub refused_test_switch: bool,
    /// `--test-browser-arg` values that were not passed on, each with the reason (logged at the start).
    #[cfg_attr(not(feature = "test-run"), allow(dead_code))]
    pub refused_browser_args: Vec<&'static str>,
    /// Every show of the window is refused unless the window lies off every monitor (`--test-offscreen-only`, which the
    /// harness gives on a machine that is not a desktop of its own): a test window never appears on a person's screen.
    #[cfg_attr(not(feature = "test-run"), allow(dead_code))]
    pub test_offscreen_only: bool,
    /// The media switches (m5-shell-media).
    #[cfg_attr(not(feature = "test-run"), allow(dead_code))]
    pub test_media: TestMedia,
    /// The ring's and the tray question's switches (m5-shell-call).
    #[cfg_attr(not(feature = "test-run"), allow(dead_code))]
    pub test_call: TestCall,
}

/// The test build's switches for camera, microphone, screen capture and the CI probe's ring (README, "Kamera, mikrofon
/// ve ekran paylaşımı"). Read only in a test build.
#[cfg_attr(not(feature = "test-run"), allow(dead_code))]
#[derive(Debug, Default, Clone)]
pub struct TestMedia {
    /// The policy value `AutoGrantCameraMicrophone` in the test run's in-memory registry (machine).
    pub policy: Option<u32>,
    /// An older build's saved answer: at the start, camera and microphone are saved as allowed for the configured
    /// address's origin instead of the saved answers being cleared.
    pub saved_allow: bool,
    /// A capture the pinned main frame starts goes on to WebView2's picker. Without it a test build records that the
    /// capture would have gone on and cancels it, so no picker opens (the CI probe alone gives it).
    pub capture_picker: bool,
    /// The window's title in place of the application's name (the probe picks the shell's window by it).
    pub title: Option<String>,
    /// The ring's notification is shown by Windows instead of being recorded (the CI probe only).
    pub real_toast: bool,
    /// A second launch: raise the ring for this call id without a page, with the probe's texts (`ring::test_ring`).
    pub ring: Option<String>,
    /// A second launch: end the ring of this call id, as the page's `desktop_ring_end` does.
    pub ring_end: Option<String>,
}

/// The test build's switches for the ring and the tray's question during a call (ring.rs; README, "Arama"). Read only in
/// a test build.
#[cfg_attr(not(feature = "test-run"), allow(dead_code))]
#[derive(Debug, Default, Clone)]
pub struct TestCall {
    /// Every raise of a recorded ring fails, as `Show` does without the notification platform.
    pub toast_fail: bool,
    /// A second launch: a press on a recorded ring (its arguments, `call=<id>&action=<answer|decline|open>`).
    pub toast_activate: Option<String>,
    /// A second launch: a recorded ring dismissed (`<call id>:<user|timeout|hidden>`).
    pub toast_dismiss: Option<String>,
    /// A second launch: a recorded ring Windows did not show (its call id).
    pub toast_not_shown: Option<String>,
    /// The tray question's recorded answer (first or second launch).
    pub quit_answer: Option<bool>,
}

/// Chromium's fake media dialog switch: it grants camera and microphone without ever asking the shell's permission
/// handler, so a run with it proves nothing about the handler (docs/spike-shell-media.md, 1). Never passed.
#[cfg(any(test, feature = "test-run"))]
pub const FAKE_UI_SWITCH: &str = "--use-fake-ui-for-media-stream";

/// One Chromium switch for WebView2's argument string, from a `--test-browser-arg` value: `--name` or `--name=value`. The
/// name is letters, digits and dashes; the value carries no quote and no control character. WebView2 splits its
/// argument string by the Windows command-line rules, so a value with a space is quoted here (`--name="a b"`, trailing
/// backslashes doubled so the closing quote stays a quote) and arrives whole; nothing in a value can become a second
/// switch.
#[cfg(any(test, feature = "test-run"))]
pub fn browser_switch(arg: &str) -> Result<String, &'static str> {
    let Some(rest) = arg.strip_prefix("--") else {
        return Err("form");
    };
    let (name, value) = match rest.split_once('=') {
        Some((n, v)) => (n, Some(v)),
        None => (rest, None),
    };
    if name.is_empty() || !name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-') {
        return Err("name");
    }
    if arg == FAKE_UI_SWITCH || name == &FAKE_UI_SWITCH[2..] {
        return Err("fake-ui");
    }
    let Some(value) = value else {
        return Ok(arg.to_string());
    };
    if value.chars().any(|c| c == '"' || c.is_control()) {
        return Err("value");
    }
    if !value.contains(' ') {
        return Ok(arg.to_string());
    }
    let trailing = value.len() - value.trim_end_matches('\\').len();
    Ok(format!("--{name}=\"{value}{}\"", "\\".repeat(trailing)))
}

/// The updater's test switches (test build only; each one is named in update.rs where it is read).
#[derive(Debug, Default, Clone)]
pub struct TestUpdate {
    /// More trusted manifest keys (SubjectPublicKeyInfo DER, standard base64): the scenario's key made in memory.
    pub keys: Vec<String>,
    /// More pinned package signers (SHA-256 of the certificate's SubjectPublicKeyInfo, hex).
    pub signers: Vec<String>,
    /// The package's Authenticode check is not made (the round's positive case; a signed package is the CI's). Read
    /// only in a test build: the product build has no variant it could select (`package::PackageTrust`).
    #[cfg_attr(not(feature = "test-run"), allow(dead_code))]
    pub trust_package: bool,
    /// `user`, `machine` or `none` in place of the installer's registry values.
    pub install_kind: Option<String>,
    /// The first path (`Network.loadNetworkResource`) fails at once: the second path takes over.
    pub no_devtools: bool,
    pub first_look_ms: Option<u64>,
    /// The running version, in place of the build's (the start after an update).
    pub version: Option<String>,
    /// How the recorded installer's successive hand-overs end: an exit code each, `None` (`running`) still running
    /// at the end of the watch; after the list, still running.
    pub installer_exits: Vec<Option<i32>>,
    /// The wait after a 1618 (ms), in place of fifteen minutes.
    pub busy_retry_ms: Option<u64>,
    /// How often the restart held by the page's work in hand looks again (ms), in place of a minute.
    pub pending_poll_ms: Option<u64>,
    /// How long the page's work in hand may hold the restart (ms), in place of four hours.
    pub pending_bound_ms: Option<u64>,
}

pub fn parse(args: &[String]) -> Config {
    let mut c = Config::default();
    let mut i = 1;
    while i < args.len() {
        let a = args[i].as_str();
        let mut value = || {
            i += 1;
            args.get(i).cloned().unwrap_or_default()
        };
        match a {
            "--background" => c.background = true,
            "--quit" => c.quit = true,
            "--after-update" => c.after_update = true,
            "--restarted" => {
                c.after_update = true;
                c.restarted = true;
            }
            "--wait-pid" => c.wait_pid = value().parse().ok(),
            "--open-link" => {
                c.open_link = Some(value());
                // Terminal: nothing after the link is read.
                break;
            }
            _ if a.starts_with("--test-") => {
                #[cfg(feature = "test-run")]
                {
                    test_switch(&mut c, a, &mut value);
                    c.test = true;
                }
                #[cfg(not(feature = "test-run"))]
                {
                    c.refused_test_switch = true;
                }
            }
            _ => {}
        }
        i += 1;
    }
    c
}

#[cfg(feature = "test-run")]
fn test_switch(c: &mut Config, a: &str, value: &mut impl FnMut() -> String) {
    match a {
        "--test-data-dir" => c.test_data_dir = Some(PathBuf::from(value())),
        "--test-hidden" => c.test_hidden = true,
        "--test-debug-port" => c.test_args.debug_port = value().parse().ok(),
        "--test-proxy-server" => c.test_args.proxy_server = Some(value()),
        "--test-proxy-bypass" => c.test_args.proxy_bypass = Some(value()),
        "--test-browser-arg" => match browser_switch(&value()) {
            Ok(switch) => c.test_args.extra.push(switch),
            Err(reason) => c.refused_browser_args.push(reason),
        },
        "--test-offscreen-only" => c.test_offscreen_only = true,
        "--test-media-policy" => c.test_media.policy = value().parse().ok(),
        "--test-media-saved-allow" => c.test_media.saved_allow = true,
        "--test-capture-picker" => c.test_media.capture_picker = true,
        "--test-title" => c.test_media.title = Some(value()),
        "--test-real-toast" => c.test_media.real_toast = true,
        "--test-ring" => c.test_media.ring = Some(value()),
        "--test-ring-end" => c.test_media.ring_end = Some(value()),
        "--test-toast-fail" => c.test_call.toast_fail = true,
        "--test-toast-activate" => c.test_call.toast_activate = Some(value()),
        "--test-toast-dismiss" => c.test_call.toast_dismiss = Some(value()),
        "--test-toast-not-shown" => c.test_call.toast_not_shown = Some(value()),
        "--test-quit-answer" => c.test_call.quit_answer = Some(value() == "yes"),
        "--test-own-proxy-resolver" => c.test_args.own_proxy_resolver = true,
        "--test-stuck-pac" => c.test_args.stuck_pac = Some(value()),
        "--test-proxy-resolver-policy" => c.test_proxy_resolver_policy = value().parse().ok(),
        "--test-hang-ui-ms" => c.test_hang_ui_ms = value().parse().ok(),
        "--test-create-bound-ms" => c.test_create_bound_ms = value().parse().ok(),
        "--test-download-dir" => c.test_download_dir = Some(PathBuf::from(value())),
        "--test-download-answer" => c.test_download_answer = Some(value()),
        "--test-policy-url" => c.test_policy_url = Some(value()),
        "--test-installed-url" => c.test_installed_url = Some(value()),
        "--test-bounds" => {
            let v: Vec<i64> = value().split(',').filter_map(|p| p.trim().parse().ok()).collect();
            if let [x, y, w, h] = v.as_slice() {
                c.test_bounds = Some((*x as i32, *y as i32, (*w).max(1) as u32, (*h).max(1) as u32));
            }
        }
        "--test-probe" => c.test_probe = true,
        "--test-show" => c.test_show = true,
        "--test-update-key" => c.test_update.keys.push(value()),
        "--test-update-signer" => c.test_update.signers.push(value()),
        "--test-update-trust-package" => c.test_update.trust_package = true,
        "--test-update-install-kind" => c.test_update.install_kind = Some(value()),
        "--test-update-no-devtools" => c.test_update.no_devtools = true,
        "--test-update-first-look-ms" => c.test_update.first_look_ms = value().parse().ok(),
        "--test-update-version" => c.test_update.version = Some(value()),
        "--test-update-installer-exit" => c.test_update.installer_exits.push(value().parse().ok()),
        "--test-update-busy-retry-ms" => c.test_update.busy_retry_ms = value().parse().ok(),
        "--test-tray-item" => c.test_tray_item = Some(value()),
        "--test-presence" => c.test_presence = Some(value()),
        "--test-leave-grace-ms" => c.test_leave_grace_ms = value().parse().ok(),
        "--test-update-pending-poll-ms" => c.test_update.pending_poll_ms = value().parse().ok(),
        "--test-update-pending-bound-ms" => c.test_update.pending_bound_ms = value().parse().ok(),
        _ => {}
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn p(args: &[&str]) -> Config {
        let mut v = vec!["yanki-desktop.exe".to_string()];
        v.extend(args.iter().map(|s| s.to_string()));
        parse(&v)
    }

    #[test]
    fn product_switches_do_not_make_a_test_run() {
        let c = p(&["--background", "--open-link", "yanki://open"]);
        assert!(c.background && !c.test && !c.refused_test_switch);
        assert_eq!(c.open_link.as_deref(), Some("yanki://open"));
    }

    #[test]
    fn nothing_after_the_link_is_read() {
        // What `"<exe>" --open-link "%1"` becomes when a link carries a quote and more switches.
        let c = p(&["--open-link", "yanki://open\\", "--quit", "--test-debug-port", "9222", "--background"]);
        assert_eq!(c.open_link.as_deref(), Some("yanki://open\\"));
        assert!(!c.quit && !c.background && !c.test && !c.refused_test_switch);
        assert_eq!(c.test_args.debug_port, None);
    }

    #[cfg(not(feature = "test-run"))]
    #[test]
    fn a_product_build_has_no_test_switches() {
        let c = p(&["--test-data-dir", r"C:	", "--test-debug-port", "9222"]);
        assert!(c.refused_test_switch && !c.test);
        assert!(c.test_data_dir.is_none() && c.test_args.debug_port.is_none());
    }

    #[cfg(feature = "test-run")]
    #[test]
    fn test_switches() {
        let c = p(&["--test-data-dir", r"C:	", "--test-bounds", "1,2,300,400", "--test-browser-arg", "--a --b"]);
        assert!(c.test && !c.refused_test_switch);
        assert_eq!(c.test_bounds, Some((1, 2, 300, 400)));
        assert!(c.test_args.extra.is_empty(), "a value carrying two switches is dropped");
        assert_eq!(c.refused_browser_args, vec!["name"]);
        let c = p(&["--test-browser-arg", FAKE_UI_SWITCH, "--test-browser-arg", "--mute-audio"]);
        assert_eq!(c.test_args.extra, vec!["--mute-audio"]);
        assert_eq!(c.refused_browser_args, vec!["fake-ui"]);
    }

    #[test]
    fn a_browser_switch_with_a_space_in_its_value_arrives_whole() {
        assert_eq!(browser_switch("--mute-audio"), Ok("--mute-audio".into()));
        assert_eq!(browser_switch("--lang=tr"), Ok("--lang=tr".into()));
        assert_eq!(
            browser_switch(r"--use-file-for-fake-video-capture=C:\args dir\fake clip.y4m"),
            Ok(r#"--use-file-for-fake-video-capture="C:\args dir\fake clip.y4m""#.into())
        );
        // A trailing backslash would otherwise escape the closing quote.
        assert_eq!(browser_switch(r"--x=C:\a b\"), Ok(r#"--x="C:\a b\\""#.into()));
        assert_eq!(
            browser_switch("--auto-select-desktop-capture-source=Yanki probe share").unwrap().matches('"').count(),
            2
        );
        for bad in ["mute-audio", "--", "--a b", "--a=\"b\"", "--a=b\"--c", "--a=b\n--c", "--a\"=b"] {
            assert!(browser_switch(bad).is_err(), "{bad}");
        }
        assert_eq!(browser_switch(FAKE_UI_SWITCH), Err("fake-ui"));
        assert_eq!(browser_switch("--use-fake-ui-for-media-stream=1"), Err("fake-ui"));
    }
}
