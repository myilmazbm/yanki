//! The page's process failed (WebView2's `ProcessFailed`; docs/m5-plan.md P51 d): what the shell does about it, as pure
//! logic the WebView2 glue (webview.rs) feeds.
//!
//! WebView2's page on process-related events ("Handling process-related events in WebView2") sorts the failures:
//!
//! - **The page's renderer exited** (`RenderProcessExited`): the main frame's content is replaced by an error page and
//!   the application must recover: `Reload`, or close and recreate the web view. The shell loads the page again.
//! - **The page's renderer does not respond** (`RenderProcessUnresponsive`, reason `Unresponsive`): raised again and
//!   again (the page says "for example, every 15 seconds") while it lasts; the application decides its own threshold, and
//!   `Reload` "might" bring it back. The shell waits for a second report within `UNRESPONSIVE_CONFIRM_MS` (one report is
//!   a busy machine as often as a stuck page, and a reload ends a call) and then loads the page again. Not measured:
//!   Chromium raises it only for a visible page that got input, and never while a DevTools client is attached
//!   (`WebContentsImpl::ShouldIgnoreUnresponsiveRenderer`); the shell itself talks DevTools to its page (README).
//! - **The browser process exited** (`BrowserProcessExited`): every web view of the environment is closed and "the
//!   WebView2 controls need to be recreated". The shell builds its window again, as at the start.
//! - Everything else (a frame's renderer, GPU, utility, sandbox helper, plug-in, unknown) the page survives, and the page
//!   says the application need not act: logged only. A utility process still feeds the proxy resolver's fall-back
//!   (resolver.rs).
//!
//! **Loop guard** (`Budget`): failures that leave the page dead are counted over `WINDOW_MS`. The first loads the page
//! again at once, the second after `SECOND_DELAY_MS`; the third within the window stops: the shell shows its own "cannot
//! show the application" page (the unreachable page in its `crashed` form) with a retry, and loads nothing by itself
//! until the person presses it or another navigation of the application starts. A page that fails at every load thus
//! costs three loads and then rests; resting, only a failed browser process is acted on (it closed the web view and the
//! shell's page with it: the window is built again with that page). While the application quits nothing is loaded;
//! while it hands over to an update the reload or recreation waits, and goes on if the hand-over comes back.
//!
//! **What goes with the dead page**: its rings and its call (the tray's question, ring.rs), its "work in hand" (the
//! updater's hold), its hello: the shell forgets them when the process is gone, as it does for a new document, so an
//! update is not held for ever by a page that no longer exists. The page that comes back reports its own. It does not
//! take a call's seat back by itself: the page writes what it needs for that only when it leaves in order, and a failed
//! process does not (README, "Sayfa süreci çökerse").

/// The failures are counted over this long.
pub const WINDOW_MS: f64 = 60_000.0;
/// The second failure in the window loads the page again after this pause (the first at once).
pub const SECOND_DELAY_MS: u64 = 3_000;
/// The failure that stops the reloads (the third in the window).
pub const GIVE_UP_AT: usize = 3;
/// A second "not responding" report within this long counts as a dead page.
pub const UNRESPONSIVE_CONFIRM_MS: f64 = 40_000.0;

/// What a `ProcessFailed` event means for the page (from `ProcessFailedKind`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Failed {
    /// The page's renderer exited: the page is dead.
    Renderer,
    /// The page's renderer does not respond (one report).
    Unresponsive,
    /// The browser process exited: the web view is closed.
    Browser,
    /// A process the page survives.
    Survived,
}

impl Failed {
    pub fn name(self) -> &'static str {
        match self {
            Failed::Renderer => "renderer",
            Failed::Unresponsive => "unresponsive",
            Failed::Browser => "browser",
            Failed::Survived => "survived",
        }
    }
}

/// The values of `COREWEBVIEW2_PROCESS_FAILED_KIND` (WebView2.h).
pub mod kind {
    pub const BROWSER_PROCESS_EXITED: i32 = 0;
    pub const RENDER_PROCESS_EXITED: i32 = 1;
    pub const RENDER_PROCESS_UNRESPONSIVE: i32 = 2;
}

pub fn classify(kind: i32) -> Failed {
    match kind {
        kind::BROWSER_PROCESS_EXITED => Failed::Browser,
        kind::RENDER_PROCESS_EXITED => Failed::Renderer,
        kind::RENDER_PROCESS_UNRESPONSIVE => Failed::Unresponsive,
        _ => Failed::Survived,
    }
}

/// What the shell does about one failure.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Decision {
    /// Load the application again after `delay_ms` (`attempt`: the failures in the window, this one included).
    Reload { delay_ms: u64, attempt: usize },
    /// Too many in the window: show the shell's own page and load nothing by itself.
    GiveUp { failures: usize },
    /// A first "not responding": wait for the next report.
    Wait,
    /// The shell gave up already: nothing more (the person's retry, or another navigation, ends that).
    Resting,
}

impl Decision {
    pub fn name(self) -> &'static str {
        match self {
            Decision::Reload { .. } => "reload",
            Decision::GiveUp { .. } => "give-up",
            Decision::Wait => "wait",
            Decision::Resting => "resting",
        }
    }
}

/// The loop guard of one run (held by `Shell`).
#[derive(Debug, Default)]
pub struct Budget {
    /// When the failures of the window happened (ms since the epoch).
    failures: Vec<f64>,
    gave_up: bool,
    /// The first "not responding" report not yet followed by a navigation.
    unresponsive_since: Option<f64>,
    /// Bumped by every top-level navigation the policy allows: a reload scheduled under an older value does nothing.
    generation: u64,
}

impl Budget {
    /// A failure that left the page dead, at `now`.
    pub fn on_dead(&mut self, now: f64) -> Decision {
        if self.gave_up {
            return Decision::Resting;
        }
        self.unresponsive_since = None;
        self.failures.retain(|t| now - *t < WINDOW_MS);
        self.failures.push(now);
        let n = self.failures.len();
        if n >= GIVE_UP_AT {
            self.gave_up = true;
            return Decision::GiveUp { failures: n };
        }
        Decision::Reload { delay_ms: if n == 1 { 0 } else { SECOND_DELAY_MS }, attempt: n }
    }

    /// A "not responding" report at `now`: the second within `UNRESPONSIVE_CONFIRM_MS` is a dead page.
    pub fn on_unresponsive(&mut self, now: f64) -> Decision {
        if self.gave_up {
            return Decision::Resting;
        }
        match self.unresponsive_since {
            Some(first) if now - first < UNRESPONSIVE_CONFIRM_MS => self.on_dead(now),
            _ => {
                self.unresponsive_since = Some(now);
                Decision::Wait
            }
        }
    }

    /// A top-level navigation the policy allowed started (`local`: one of the shell's own pages). A navigation of the
    /// application ends the rest (the history stays: a failure soon after gives up again at once).
    pub fn navigation_started(&mut self, local: bool) {
        self.generation += 1;
        self.unresponsive_since = None;
        if !local {
            self.gave_up = false;
        }
    }

    /// The person pressed retry on the shell's page: a fresh budget.
    pub fn retry(&mut self) {
        self.failures.clear();
        self.gave_up = false;
        self.unresponsive_since = None;
    }

    pub fn gave_up(&self) -> bool {
        self.gave_up
    }

    pub fn generation(&self) -> u64 {
        self.generation
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn kinds_that_leave_the_page_dead() {
        assert_eq!(classify(0), Failed::Browser);
        assert_eq!(classify(1), Failed::Renderer);
        assert_eq!(classify(2), Failed::Unresponsive);
        // A frame's renderer, utility, sandbox helper, GPU, plug-ins, unknown: the page survives.
        for k in 3..=9 {
            assert_eq!(classify(k), Failed::Survived, "kind {k}");
        }
    }

    #[test]
    fn at_once_then_a_pause_then_rest() {
        let mut b = Budget::default();
        assert_eq!(b.on_dead(0.0), Decision::Reload { delay_ms: 0, attempt: 1 });
        assert_eq!(b.on_dead(4_000.0), Decision::Reload { delay_ms: SECOND_DELAY_MS, attempt: 2 });
        assert_eq!(b.on_dead(9_000.0), Decision::GiveUp { failures: 3 });
        assert!(b.gave_up());
        // Resting: a failure of the shell's own page loads nothing.
        b.navigation_started(true);
        assert_eq!(b.on_dead(9_500.0), Decision::Resting);
        // The person's retry gives the whole budget again.
        b.retry();
        assert_eq!(b.on_dead(10_000.0), Decision::Reload { delay_ms: 0, attempt: 1 });
    }

    #[test]
    fn failures_outside_the_window_are_forgotten() {
        let mut b = Budget::default();
        assert_eq!(b.on_dead(0.0), Decision::Reload { delay_ms: 0, attempt: 1 });
        assert_eq!(b.on_dead(30_000.0), Decision::Reload { delay_ms: SECOND_DELAY_MS, attempt: 2 });
        // 61 s after the first: the first is out of the window.
        assert_eq!(b.on_dead(61_000.0), Decision::Reload { delay_ms: SECOND_DELAY_MS, attempt: 2 });
        // An hour later: at once again.
        assert_eq!(b.on_dead(3_700_000.0), Decision::Reload { delay_ms: 0, attempt: 1 });
    }

    #[test]
    fn an_application_navigation_ends_the_rest_but_not_the_history() {
        let mut b = Budget::default();
        b.on_dead(0.0);
        b.on_dead(1_000.0);
        assert_eq!(b.on_dead(2_000.0), Decision::GiveUp { failures: 3 });
        b.navigation_started(false);
        assert!(!b.gave_up());
        assert_eq!(b.on_dead(3_000.0), Decision::GiveUp { failures: 4 });
    }

    #[test]
    fn unresponsive_twice_is_dead() {
        let mut b = Budget::default();
        assert_eq!(b.on_unresponsive(0.0), Decision::Wait);
        assert_eq!(b.on_unresponsive(15_000.0), Decision::Reload { delay_ms: 0, attempt: 1 });
        // A report long after the first starts the wait again.
        let mut c = Budget::default();
        assert_eq!(c.on_unresponsive(0.0), Decision::Wait);
        assert_eq!(c.on_unresponsive(50_000.0), Decision::Wait);
        // A navigation between two reports: the page answered something; the wait starts again.
        assert_eq!(c.on_unresponsive(55_000.0), Decision::Reload { delay_ms: 0, attempt: 1 });
        c.navigation_started(false);
        assert_eq!(c.on_unresponsive(60_000.0), Decision::Wait);
    }

    #[test]
    fn navigations_count_the_generation() {
        let mut b = Budget::default();
        let g = b.generation();
        b.navigation_started(false);
        assert_eq!(b.generation(), g + 1);
    }
}
