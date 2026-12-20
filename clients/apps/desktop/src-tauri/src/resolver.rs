//! The system proxy resolver switch (`policy::SYSTEM_PROXY_RESOLVER_ARG`) and the shell's fall-back from it
//! (docs/operations.md 16, "Proxy"; docs/m4-plan.md, the lead's decision after `m4-lab-desktop2`).
//!
//! The switch stays on by default: on machines with automatic proxy detection it saves about a second at every start.
//! But on one machine the engine's resolver process died as it started and the first request waited for ever
//! (docs/m4-measurements.md 14.2), so the shell does not trust it. For the run's first navigation to the node, and only
//! in a run that started with the switch:
//!
//! - **The engine says so**: WebView2's `ProcessFailed` for a utility process that names the proxy resolver: the shell
//!   falls back at once, without asking Windows: a resolver process that died is the cause whether or not the node is
//!   reachable, so this trigger falls back (and writes the record) on a network the machine cannot reach too (seen in
//!   the laboratory, `m4-lab-desktop3`). Any other utility process that ends while that navigation waits brings the check below
//!   forward (the description is the runtime's own, possibly translated, text: a name that does not match is not
//!   trusted either way).
//! - **Nothing came back** (`DEADLINE_MS` after `nav.start`, no response and no error): the shell asks Windows for the
//!   node's ping (WinHTTP, the updater's second path) and looks whether the engine ever put a request on the wire
//!   (DevTools `Network.requestWillBeSentExtraInfo`, sent when a request's headers go out; watched from before the first
//!   navigation, which starts once the watch is on or after `ENABLE_BOUND_MS` without it, until its first answer). It
//!   falls back only if Windows got the ping's own answer (a 2xx; a proxy's 407 or 5xx is not the node) while the engine
//!   never sent the request, and the engine is still silent `CONFIRM_MS` after Windows answered: the engine is stuck
//!   before the network, not waiting for a server. That event fires only once the connection (and a proxy's tunnel and
//!   TLS) is up, so "silent" also covers a slow tunnel; the second read gives the engine, which started 3 s before
//!   Windows, Windows' whole round trip and a second more for what Windows did in full. A slow page is not a fall-back
//!   (its request was sent), nor, for this trigger, is a network the machine cannot reach (Windows has no answer either:
//!   today's behaviour, nothing is remembered; the engine's event above does not ask). While the navigation still waits the check is repeated (`next_check_ms`), so a laptop that
//!   reaches the company network later is not left on a blank window.
//!
//!   Why not ask the engine for the ping as well: `Network.loadNetworkResource` for the frame whose navigation is
//!   pending gave no answer for a slow page within 1.5 s although the ping itself was not slow (seen on this machine,
//!   WebView2 158), so the engine's silence there said nothing about its network and a healthy machine fell back.
//!
//! The fall-back brings the web view up again without the switch on the same profile (webview.rs, `fall_back`), at most
//! once in a run, and writes `RECORD_FILE` in the data folder: the switch did not work here with this WebView2 runtime
//! version. A later start with the same runtime version starts without the switch at once; another version tries the
//! switch again. The policy value (policy.rs) decides first: 0 = never the switch, 1 = the switch every start and the
//! record ignored, absent = the switch unless the record says otherwise.

use std::path::Path;
use std::sync::Mutex;

use serde::{Deserialize, Serialize};

use crate::policy::ProxyResolverPolicy;

/// The record of a fall-back, in the shell's data folder.
pub const RECORD_FILE: &str = "proxy-resolver.json";
/// From the run's first navigation to the node until the first check.
pub const DEADLINE_MS: u64 = 3_000;
/// WinHTTP's timeout for each of resolve, connect, send and receive of the check's request.
pub const WINDOWS_TIMEOUT_MS: i32 = 5_000;
/// How long the fall-back waits for the first browser process to be gone before it builds the web view anyway.
pub const BROWSER_EXIT_BOUND_MS: u64 = 10_000;
/// After Windows answered with the ping, the engine's state is read again this much later before the shell falls back
/// (an answer or a request of the engine in that time is not a stuck resolver).
pub const CONFIRM_MS: u64 = 1_000;
/// How long the first navigation waits for `Network.enable` to answer before it starts without the watch (the watch is
/// then unknown).
pub const ENABLE_BOUND_MS: u64 = 1_000;

/// Delay before check `n` (0-based) while the first navigation still has no answer: 3 s, 10 s, 30 s, then every 60 s.
pub fn next_check_ms(n: u32) -> u64 {
    match n {
        0 => DEADLINE_MS,
        1 => 10_000,
        2 => 30_000,
        _ => 60_000,
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Record {
    /// The WebView2 runtime version the switch failed with.
    pub runtime: String,
    /// `event`, `deadline` or `event-check` (another utility process ended and its check fell back).
    pub trigger: String,
    /// When (ms since the epoch).
    pub at: f64,
}

pub fn read_record(data: &Path) -> Option<Record> {
    let bytes = std::fs::read(data.join(RECORD_FILE)).ok()?;
    serde_json::from_slice::<Record>(&bytes).ok().filter(|r| !r.runtime.is_empty())
}

pub fn write_record(data: &Path, record: &Record) -> std::io::Result<()> {
    crate::shell::write_json(&data.join(RECORD_FILE), record)
}

/// The version of the WebView2 runtime a web view built now would use (`None`: not known).
pub fn runtime_version() -> Option<String> {
    use webview2_com::Microsoft::Web::WebView2::Win32::GetAvailableCoreWebView2BrowserVersionString;
    let mut p = windows::core::PWSTR::null();
    unsafe { GetAvailableCoreWebView2BrowserVersionString(windows::core::PCWSTR::null(), &mut p) }.ok()?;
    let v = webview2_com::take_pwstr(p);
    (!v.is_empty()).then_some(v)
}

/// Why a start passes the switch or not.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum StartReason {
    /// Policy 0.
    PolicyOff,
    /// A test run with its own proxy resolution (`--test-own-proxy-resolver`).
    TestOwnResolver,
    /// The record says the switch failed with this runtime version: no switch, no waiting.
    Record,
    /// The record names another runtime version: the switch is tried again.
    RuntimeChanged { recorded: String },
    /// Policy 1: the record is not read.
    RecordIgnored,
    /// Nothing against it.
    Default,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Start {
    pub switch: bool,
    pub reason: StartReason,
}

/// What this start passes. A runtime version that cannot be read is treated as another version (the switch is tried,
/// with the fall-back).
pub fn start_decision(
    policy: ProxyResolverPolicy,
    own_resolver: bool,
    record: Option<&Record>,
    runtime: Option<&str>,
) -> Start {
    let (switch, reason) = if !policy.enabled() {
        (false, StartReason::PolicyOff)
    } else if own_resolver {
        (false, StartReason::TestOwnResolver)
    } else if !policy.reads_record() {
        (true, if record.is_some() { StartReason::RecordIgnored } else { StartReason::Default })
    } else {
        match record {
            Some(r) if runtime == Some(r.runtime.as_str()) => (false, StartReason::Record),
            Some(r) => (true, StartReason::RuntimeChanged { recorded: r.runtime.clone() }),
            None => (true, StartReason::Default),
        }
    };
    Start { switch, reason }
}

/// What Windows answered to the check's request.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum WindowsAnswer {
    /// An HTTP status (after WinHTTP's own redirects). Only a 2xx is the node's ping: a proxy answers 407 or 5xx itself.
    Status(u16),
    /// No HTTP answer (name, connection, proxy, timeout, TLS).
    Failed(String),
}

/// What the engine did with the watched navigation's request.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EngineAnswer {
    /// The request never reached the wire.
    Silent,
    /// The request was sent (to the server or a proxy): the engine waits for a server, it is not stuck before it.
    Sent,
    /// The engine's network events could not be watched (DevTools refused): the decision rests on the navigation and
    /// Windows alone. A blank window for ever is worse than a wrong record, which costs a second per start until the
    /// next runtime version.
    Unknown,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    /// The engine is stuck where Windows gets through: fall back.
    FallBack,
    /// The navigation got its answer meanwhile.
    Answered,
    /// The engine sent the request: a slow server or network, not a stuck resolver.
    EngineSent,
    /// Windows did not get the node's ping either (no answer, or a status that is not a 2xx: a proxy's own 407 or 5xx, a
    /// node that is not ready): a network matter. Nothing changes, nothing is remembered.
    Network,
}

pub fn verdict(nav_answered: bool, windows: &WindowsAnswer, engine: EngineAnswer) -> Verdict {
    if nav_answered {
        Verdict::Answered
    } else if engine == EngineAnswer::Sent {
        Verdict::EngineSent
    } else if matches!(windows, WindowsAnswer::Status(s) if (200..300).contains(s)) {
        Verdict::FallBack
    } else {
        Verdict::Network
    }
}

/// What a `ProcessFailed` event means here.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EventAction {
    /// The proxy resolver process ended: fall back at once.
    FallBack,
    /// Another utility process ended (or one whose name does not say): check at once.
    Check,
    Ignore,
}

/// `utility_exited`: the kind is `COREWEBVIEW2_PROCESS_FAILED_KIND_UTILITY_PROCESS_EXITED`. `description`: the
/// runtime's `ProcessDescription`, a display name the runtime translates: WebView2 158 in Turkish calls the switch's
/// process "WinHttp Proxy Çözümleyici" (seen on this machine, when the process ended with its host). "WinHttp" is a name
/// and stays in every language; the English words are matched as well.
pub fn event_action(utility_exited: bool, description: &str) -> EventAction {
    if !utility_exited {
        return EventAction::Ignore;
    }
    let d = description.to_lowercase();
    if d.contains("winhttp") || d.contains("proxy_resolver") || d.contains("proxy") && d.contains("resolver") {
        EventAction::FallBack
    } else {
        EventAction::Check
    }
}

/// Where this run is with its first navigation to the node.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Phase {
    /// Started without the switch: never falls back.
    Off,
    /// Started with the switch; the first navigation to the node has not started.
    Armed,
    /// That navigation started (its id) and has no answer yet.
    Waiting(u64),
    /// That navigation got an answer: nothing more to watch.
    Answered,
    /// The fall-back is under way: the first web view goes, the second comes.
    FallingBack,
    /// The web view runs without the switch since a fall-back of this run.
    FellBack,
    /// The web view without the switch could not be built: the last attempt builds it as the first was built, with the
    /// switch, which the first browser process (if it still lives) shares. Today's behaviour; the record stays.
    Restoring,
}

/// The run's state (one per process, in `Shell`).
#[derive(Debug)]
pub struct Run {
    phase: Mutex<Phase>,
    /// Checks made for the waiting navigation (`next_check_ms`).
    checks: Mutex<u32>,
    /// The window was visible when the first web view went: the second is shown at its first paint without
    /// activation.
    reshow: Mutex<bool>,
}

impl Run {
    pub fn new(switch: bool) -> Run {
        Run {
            phase: Mutex::new(if switch { Phase::Armed } else { Phase::Off }),
            checks: Mutex::new(0),
            reshow: Mutex::new(false),
        }
    }

    pub fn phase(&self) -> Phase {
        self.phase.lock().map(|p| *p).unwrap_or(Phase::Off)
    }

    fn set(&self, phase: Phase) {
        if let Ok(mut p) = self.phase.lock() {
            *p = phase;
        }
    }

    /// A navigation to the node's origin started: true when it is the one to watch (the deadline starts).
    pub fn on_nav_start(&self, id: u64) -> bool {
        let Ok(mut p) = self.phase.lock() else { return false };
        if *p == Phase::Armed {
            *p = Phase::Waiting(id);
            return true;
        }
        false
    }

    /// The engine answered navigation `id` (a redirect, content, a completion of any kind). True when that ended
    /// the watch.
    pub fn on_answer(&self, id: u64) -> bool {
        let Ok(mut p) = self.phase.lock() else { return false };
        if *p == Phase::Waiting(id) {
            *p = Phase::Answered;
            return true;
        }
        false
    }

    /// The web view whose first navigation was watched went before that navigation got an answer (its browser process
    /// failed, webview.rs): the next web view's first navigation to the node is watched as at the start, with the
    /// checks counted from the beginning. True when the watch was re-armed.
    pub fn rearm(&self) -> bool {
        let Ok(mut p) = self.phase.lock() else { return false };
        if !matches!(*p, Phase::Waiting(_)) {
            return false;
        }
        *p = Phase::Armed;
        if let Ok(mut n) = self.checks.lock() {
            *n = 0;
        }
        true
    }

    /// The watched navigation still waits (`id`).
    pub fn waiting(&self) -> Option<u64> {
        match self.phase() {
            Phase::Waiting(id) => Some(id),
            _ => None,
        }
    }

    /// The next check's delay, counting it.
    pub fn next_check(&self) -> u64 {
        let Ok(mut n) = self.checks.lock() else { return 60_000 };
        let d = next_check_ms(*n);
        *n += 1;
        d
    }

    /// The fall-back may start: from `Waiting` (either trigger) or `Armed` (the resolver died before the navigation).
    /// True once in a run.
    pub fn begin_fall_back(&self) -> bool {
        let Ok(mut p) = self.phase.lock() else { return false };
        if matches!(*p, Phase::Waiting(_) | Phase::Armed) {
            *p = Phase::FallingBack;
            return true;
        }
        false
    }

    /// The window is gone and its successor not yet built (the process must not end with its last window).
    pub fn falling_back(&self) -> bool {
        matches!(self.phase(), Phase::FallingBack | Phase::Restoring)
    }

    /// Whether a web view built now gets the switch: the start's own (`Armed`), or the fall-back's last resort.
    pub fn switch_for_build(&self) -> bool {
        matches!(self.phase(), Phase::Armed | Phase::Restoring)
    }

    /// The web view without the switch could not be built: the last attempt goes with the first one's arguments.
    pub fn restore(&self) {
        let Ok(mut p) = self.phase.lock() else { return };
        if *p == Phase::FallingBack {
            *p = Phase::Restoring;
        }
    }

    /// The second web view is built.
    pub fn fell_back(&self) {
        self.set(Phase::FellBack);
    }

    pub fn set_reshow(&self, v: bool) {
        if let Ok(mut r) = self.reshow.lock() {
            *r = v;
        }
    }

    /// Whether the second web view's first paint shows the window (once).
    pub fn take_reshow(&self) -> bool {
        self.reshow.lock().map(|mut r| std::mem::take(&mut *r)).unwrap_or(false)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(runtime: &str) -> Record {
        Record { runtime: runtime.into(), trigger: "deadline".into(), at: 0.0 }
    }

    #[test]
    fn policy_record_and_runtime_give_the_switch() {
        use ProxyResolverPolicy::*;
        let same = Some("158.0.4370.61");
        let r = record("158.0.4370.61");
        let s = |p, own, rec: Option<&Record>, rt: Option<&str>| start_decision(p, own, rec, rt);

        // Absent (and an invalid value): on, unless the record names this runtime version.
        for p in [Default, Invalid] {
            assert_eq!(s(p, false, None, same), Start { switch: true, reason: StartReason::Default });
            assert_eq!(s(p, false, Some(&r), same), Start { switch: false, reason: StartReason::Record });
            assert_eq!(
                s(p, false, Some(&r), Some("159.0.1.2")),
                Start { switch: true, reason: StartReason::RuntimeChanged { recorded: "158.0.4370.61".into() } }
            );
            // A version that cannot be read is another version: the switch is tried, with the fall-back.
            assert!(s(p, false, Some(&r), None).switch);
        }
        // 1: on at every start, the record ignored.
        assert_eq!(s(On, false, Some(&r), same), Start { switch: true, reason: StartReason::RecordIgnored });
        assert_eq!(s(On, false, None, same), Start { switch: true, reason: StartReason::Default });
        // 0: off, whatever the record says.
        assert_eq!(s(Off, false, None, same), Start { switch: false, reason: StartReason::PolicyOff });
        assert!(!s(Off, false, Some(&r), Some("1")).switch);
        // A test run with its own resolver never has the switch.
        assert_eq!(s(Default, true, None, same).reason, StartReason::TestOwnResolver);
    }

    #[test]
    fn each_trigger_with_each_answer_of_windows() {
        let reached = WindowsAnswer::Status(200);
        let no_content = WindowsAnswer::Status(204);
        let failed = WindowsAnswer::Failed("send 0x80072efd".into());
        use EngineAnswer::*;
        // The stuck engine: Windows gets the ping's answer (a 2xx), the engine says nothing.
        assert_eq!(verdict(false, &reached, Silent), Verdict::FallBack);
        assert_eq!(verdict(false, &no_content, Silent), Verdict::FallBack);
        assert_eq!(verdict(false, &reached, Unknown), Verdict::FallBack);
        // A proxy's own answer (or a node that is not ready) is not the node's ping: no fall-back.
        for s in [301, 407, 500, 502, 503, 504] {
            assert_eq!(verdict(false, &WindowsAnswer::Status(s), Silent), Verdict::Network, "status {s}");
        }
        // A slow page: the engine sent its request.
        assert_eq!(verdict(false, &reached, Sent), Verdict::EngineSent);
        assert_eq!(verdict(false, &failed, Sent), Verdict::EngineSent);
        // Windows cannot reach the node either: a network matter, no fall-back.
        assert_eq!(verdict(false, &failed, Silent), Verdict::Network);
        assert_eq!(verdict(false, &failed, Unknown), Verdict::Network);
        // The navigation answered meanwhile.
        assert_eq!(verdict(true, &reached, Silent), Verdict::Answered);

        // The event: the resolver's own name falls back at once; any other utility process only checks.
        assert_eq!(event_action(true, "WinHttp Proxy Çözümleyici"), EventAction::FallBack);
        assert_eq!(event_action(true, "WinHttp Proxy Resolver"), EventAction::FallBack);
        assert_eq!(event_action(true, "System Proxy Resolver"), EventAction::FallBack);
        assert_eq!(event_action(true, "Windows System Proxy Resolver"), EventAction::FallBack);
        assert_eq!(event_action(true, "proxy_resolver.mojom.SystemProxyResolver"), EventAction::FallBack);
        assert_eq!(event_action(true, "Network Service"), EventAction::Check);
        assert_eq!(event_action(true, "Storage Service"), EventAction::Check);
        assert_eq!(event_action(true, ""), EventAction::Check);
        assert_eq!(event_action(false, "System Proxy Resolver"), EventAction::Ignore);
    }

    #[test]
    fn one_fall_back_per_run_and_only_for_the_first_navigation() {
        // Without the switch: never.
        let off = Run::new(false);
        assert!(!off.on_nav_start(1));
        assert!(!off.begin_fall_back());

        let run = Run::new(true);
        assert!(run.on_nav_start(1));
        // A second navigation is not watched.
        assert!(!run.on_nav_start(2));
        assert_eq!(run.waiting(), Some(1));
        assert!(!run.on_answer(2));
        assert_eq!(run.waiting(), Some(1), "an answer to another navigation does not count");
        assert!(run.begin_fall_back());
        assert!(!run.begin_fall_back(), "a second trigger does nothing");
        assert!(run.falling_back());
        run.fell_back();
        assert!(!run.begin_fall_back() && !run.on_nav_start(3), "the web view without the switch never falls back");
        assert!(!run.switch_for_build());

        // The last resort: the web view is built with the switch again, and that never falls back either.
        let last = Run::new(true);
        assert!(last.switch_for_build(), "the start's own web view has the switch");
        assert!(last.on_nav_start(1) && !last.switch_for_build());
        assert!(last.begin_fall_back());
        last.restore();
        assert!(last.falling_back() && last.switch_for_build());
        last.fell_back();
        assert!(!last.falling_back() && !last.begin_fall_back() && !last.switch_for_build());

        // Answered: nothing more to watch.
        let ok = Run::new(true);
        assert!(ok.on_nav_start(7));
        assert!(ok.on_answer(7));
        assert!(!ok.on_answer(7));
        assert_eq!(ok.phase(), Phase::Answered);
        assert!(!ok.begin_fall_back());

        // The checks back off.
        let c = Run::new(true);
        let d: Vec<u64> = (0..5).map(|_| c.next_check()).collect();
        assert_eq!(d, vec![3_000, 10_000, 30_000, 60_000, 60_000]);

        // The web view went before its first navigation was answered: the next one's first navigation is watched again,
        // its checks from the beginning; an answered watch is not re-armed.
        assert!(c.on_nav_start(1));
        assert!(c.rearm());
        assert_eq!(c.phase(), Phase::Armed);
        assert_eq!(c.next_check(), 3_000);
        assert!(c.on_nav_start(1) && c.waiting() == Some(1));
        assert!(!ok.rearm() && ok.phase() == Phase::Answered);
    }

    #[test]
    fn the_record_round_trips_and_an_empty_one_is_none() {
        let dir = std::env::temp_dir().join(format!("yanki-resolver-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        assert_eq!(read_record(&dir), None);
        let r = record("158.0.4370.61");
        write_record(&dir, &r).unwrap();
        assert_eq!(read_record(&dir), Some(r));
        std::fs::write(dir.join(RECORD_FILE), b"{\"runtime\":\"\",\"trigger\":\"x\",\"at\":0}").unwrap();
        assert_eq!(read_record(&dir), None);
        std::fs::write(dir.join(RECORD_FILE), b"not json").unwrap();
        assert_eq!(read_record(&dir), None);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
