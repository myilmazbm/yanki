//! The origin rule of T1 (a) (docs/protocol.md, "Düğümün kendi kökeni"), as pure logic the WebView2 glue feeds.
//!
//! - Only https addresses, loopback http excepted (development).
//! - Navigation: the shell's own navigations, server redirects of an allowed navigation, and page navigations to an
//!   origin this run already reached that way. Everything else is cancelled in NavigationStarting: its document never loads
//!   (for a navigation a page starts, WebView2 158 may already have sent the request; observed). Before the pin
//!   this keeps the window on the configured address and its redirects; after it, the same rule keeps an identity
//!   provider reached by redirect usable while any other origin stays out.
//! - The pin: an origin is pinned, and the bridge granted, only when a non-error page loaded there AND the
//!   `publicOrigin` the shell itself fetched from that origin equals it. One origin at a time: a second origin is
//!   never pinned beside the first. Only the user's own change of the address (setup page) drops the pin
//!   (`reset_pin`), and the new address then goes through the same confirmation.

use std::collections::HashSet;

use url::Url;

/// The origin the shell's own pages are served from (Tauri's asset protocol on Windows).
pub const LOCAL_ORIGIN: &str = "http://tauri.localhost";

/// RFC 6454 serialization (`scheme://host[:port]`, lower case, default port left out); `None` for an opaque origin.
pub fn origin_of(url: &Url) -> Option<String> {
    let origin = url.origin();
    if origin.is_tuple() {
        Some(origin.ascii_serialization())
    } else {
        None
    }
}

pub fn is_loopback(url: &Url) -> bool {
    match url.host() {
        Some(url::Host::Ipv4(ip)) => ip.is_loopback(),
        Some(url::Host::Ipv6(ip)) => ip.is_loopback(),
        Some(url::Host::Domain(d)) => d.eq_ignore_ascii_case("localhost"),
        None => false,
    }
}

/// Whether the application may come from `url`: https, or http on a loopback address.
pub fn is_app_address(url: &Url) -> bool {
    match url.scheme() {
        "https" => url.host().is_some(),
        "http" => is_loopback(url),
        _ => false,
    }
}

pub fn is_local(url: &Url) -> bool {
    origin_of(url).as_deref() == Some(LOCAL_ORIGIN)
}

/// One top-level navigation as WebView2 announces it (NavigationStarting).
#[derive(Debug, Clone)]
pub struct NavRequest<'a> {
    pub url: &'a Url,
    pub id: u64,
    pub is_redirected: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NavDecision {
    Allow,
    /// Not an application address (scheme, http off loopback, the shell's own pages from a page).
    DenyAddress,
    /// An application address this run has not reached through the shell or a server redirect.
    DenyOrigin,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PinOutcome {
    /// The origin is pinned now: grant the bridge.
    Pinned(String),
    /// The same origin was pinned before in this run.
    AlreadyPinned,
    /// The ping did not confirm the origin (field absent, different, not JSON, not an application address).
    NotConfirmed(&'static str),
    /// Another origin is pinned already; a run never pins a second one.
    SecondOrigin,
}

/// What happened to a top-level navigation (NavigationCompleted).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Completion {
    /// A page that is not an error page loaded: the origin may be confirmed.
    Loaded,
    /// The page could not be loaded (network, certificate, HTTP error status).
    Failed,
    /// Cancelled, replaced by another navigation, or turned into a download: nothing to do.
    Ignore,
}

/// COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED: replaced by another navigation, or stopped.
const WEB_ERROR_OPERATION_CANCELED: i32 = 14;

/// Classifies NavigationCompleted: `is_success`, the HTTP status (0 when none) and the web error status. A refused
/// connection is reported as UNKNOWN (0) or CONNECTION_ABORTED (9) by WebView2 158, so those are failures too; the
/// one other case that ends the same way, a navigation that became a download, is told apart by the caller (it saw
/// the download start).
pub fn classify_completion(is_success: bool, http_status: i32, web_error: i32) -> Completion {
    if is_success {
        if (200..300).contains(&http_status) || http_status == 0 {
            // 0: no HTTP status for this kind of document (the shell's own pages, about:blank).
            Completion::Loaded
        } else {
            Completion::Failed
        }
    } else if web_error == WEB_ERROR_OPERATION_CANCELED && !(400..600).contains(&http_status) {
        Completion::Ignore
    } else {
        Completion::Failed
    }
}

/// The navigation and pin state of one run.
#[derive(Debug, Default)]
pub struct NavPolicy {
    /// Origins reached by the shell's own navigations and by server redirects (plus the policy's identity providers).
    reached: HashSet<String>,
    /// Navigations allowed so far (their server redirects keep the id).
    allowed_ids: HashSet<u64>,
    /// The navigation the shell itself is about to start.
    expected: Option<Url>,
    /// The last navigation the shell itself started (its server redirects keep the id).
    shell_nav: Option<u64>,
    pinned: Option<String>,
    /// The policy's origins `reached` starts with (kept by `reset_pin`).
    extra: Vec<String>,
}

impl NavPolicy {
    pub fn new(extra_origins: impl IntoIterator<Item = String>) -> Self {
        let extra: Vec<String> = extra_origins.into_iter().collect();
        NavPolicy { reached: extra.iter().cloned().collect(), extra, ..Default::default() }
    }

    /// The user changed the address (setup page): forget the pin and every origin reached so far, as at the start
    /// of a run. Returns the origin that was pinned.
    pub fn reset_pin(&mut self) -> Option<String> {
        let previous = self.pinned.take();
        self.reached = self.extra.iter().cloned().collect();
        self.allowed_ids.clear();
        self.expected = None;
        self.shell_nav = None;
        previous
    }

    /// Whether navigation `id` is the shell's own (the last one it started, or a server redirect of it).
    pub fn is_shell_navigation(&self, id: u64) -> bool {
        self.shell_nav == Some(id)
    }

    pub fn pinned(&self) -> Option<&str> {
        self.pinned.as_deref()
    }

    /// The shell is about to navigate to `url` itself.
    pub fn expect_shell_navigation(&mut self, url: &Url) {
        self.expected = Some(url.clone());
    }

    pub fn decide(&mut self, nav: &NavRequest<'_>) -> NavDecision {
        let shell = !nav.is_redirected && self.expected.as_ref().is_some_and(|e| same_url(e, nav.url));
        if shell {
            self.expected = None;
            self.shell_nav = Some(nav.id);
        }
        if nav.url.scheme() == "about" {
            return if shell { NavDecision::Allow } else { NavDecision::DenyAddress };
        }
        if is_local(nav.url) {
            if shell {
                self.allowed_ids.insert(nav.id);
                return NavDecision::Allow;
            }
            return NavDecision::DenyAddress;
        }
        if !is_app_address(nav.url) {
            return NavDecision::DenyAddress;
        }
        let Some(origin) = origin_of(nav.url) else {
            return NavDecision::DenyAddress;
        };
        let allowed =
            shell || (nav.is_redirected && self.allowed_ids.contains(&nav.id)) || self.reached.contains(&origin);
        if !allowed {
            return NavDecision::DenyOrigin;
        }
        self.allowed_ids.insert(nav.id);
        self.reached.insert(origin);
        NavDecision::Allow
    }

    /// Whether the shell may confirm `url`'s origin: an application address (never the shell's own pages).
    pub fn may_confirm(&self, url: &Url) -> bool {
        is_app_address(url) && !is_local(url)
    }

    /// Applies the node's answer to the shell's own `GET <origin>/api/v1/ping` for a page that loaded on `origin`.
    pub fn confirm(&mut self, origin: &str, status: u16, body: &[u8]) -> PinOutcome {
        if status != 200 {
            return PinOutcome::NotConfirmed("status");
        }
        let Ok(url) = Url::parse(origin) else {
            return PinOutcome::NotConfirmed("origin");
        };
        if !is_app_address(&url) || origin_of(&url).as_deref() != Some(origin) {
            return PinOutcome::NotConfirmed("origin");
        }
        let Ok(value) = serde_json::from_slice::<serde_json::Value>(body) else {
            return PinOutcome::NotConfirmed("json");
        };
        match value.get("publicOrigin").and_then(|v| v.as_str()) {
            None => return PinOutcome::NotConfirmed("absent"),
            Some(claimed) if claimed != origin => return PinOutcome::NotConfirmed("different"),
            Some(_) => {}
        }
        match &self.pinned {
            Some(p) if p == origin => PinOutcome::AlreadyPinned,
            Some(_) => PinOutcome::SecondOrigin,
            None => {
                self.pinned = Some(origin.to_string());
                self.reached.insert(origin.to_string());
                PinOutcome::Pinned(origin.to_string())
            }
        }
    }
}

fn same_url(a: &Url, b: &Url) -> bool {
    // WebView2 reports the url it navigates to normalized; compare without the fragment.
    let strip = |u: &Url| {
        let mut u = u.clone();
        u.set_fragment(None);
        u
    };
    strip(a) == strip(b)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn u(s: &str) -> Url {
        Url::parse(s).unwrap()
    }

    fn nav<'a>(url: &'a Url, id: u64, is_redirected: bool) -> NavRequest<'a> {
        NavRequest { url, id, is_redirected }
    }

    const NODE: &str = "https://yanki.corp.example";

    fn ping(origin: &str) -> Vec<u8> {
        format!(r#"{{"version":"1","nodeId":"n","roles":["api"],"time":"t","publicOrigin":"{origin}"}}"#).into_bytes()
    }

    #[test]
    fn origin_serialization_matches_the_server() {
        assert_eq!(origin_of(&u("HTTPS://Yanki.Corp.Example:443/chat")).unwrap(), NODE);
        assert_eq!(origin_of(&u("http://127.0.0.1:5000/")).unwrap(), "http://127.0.0.1:5000");
        assert!(origin_of(&u("about:blank")).is_none());
    }

    #[test]
    fn only_https_or_loopback_http_is_an_application_address() {
        assert!(is_app_address(&u("https://yanki.corp.example/")));
        assert!(is_app_address(&u("http://127.0.0.1:8080/")));
        assert!(is_app_address(&u("http://[::1]:8080/")));
        assert!(is_app_address(&u("http://localhost:8080/")));
        assert!(!is_app_address(&u("http://yanki.corp.example/")));
        assert!(!is_app_address(&u("http://127.0.0.1.corp.example/")));
        assert!(!is_app_address(&u("file:///C:/x.html")));
        assert!(!is_app_address(&u("ftp://yanki.corp.example/")));
    }

    #[test]
    fn before_the_pin_only_the_shell_navigation_and_its_redirects_go() {
        let mut p = NavPolicy::new([]);
        let given = u("https://yanki/");
        p.expect_shell_navigation(&given);
        assert_eq!(p.decide(&nav(&given, 1, false)), NavDecision::Allow);
        // The node's redirect of the short name to its public url.
        let public = u("https://yanki.corp.example/");
        assert_eq!(p.decide(&nav(&public, 1, true)), NavDecision::Allow);
        // The node redirects on to an identity provider (automatic sign-in).
        let idp = u("https://adfs.corp.example/adfs/oauth2/authorize?x=1");
        assert_eq!(p.decide(&nav(&idp, 1, true)), NavDecision::Allow);
        // The provider's page posts back to the node: an origin this run reached.
        let back = u("https://yanki.corp.example/api/v1/auth/oidc/callback");
        assert_eq!(p.decide(&nav(&back, 2, false)), NavDecision::Allow);
        // A page sending the window to an origin nobody redirected to.
        let other = u("https://portal.example/login");
        assert_eq!(p.decide(&nav(&other, 3, false)), NavDecision::DenyOrigin);
        // A redirect of a navigation that was refused is refused too.
        assert_eq!(p.decide(&nav(&other, 3, true)), NavDecision::DenyOrigin);
    }

    #[test]
    fn a_page_cannot_reach_the_shell_pages_or_other_schemes() {
        let mut p = NavPolicy::new([]);
        let page = u("http://tauri.localhost/setup.html");
        assert_eq!(p.decide(&nav(&page, 1, false)), NavDecision::DenyAddress);
        p.expect_shell_navigation(&page);
        assert_eq!(p.decide(&nav(&page, 2, false)), NavDecision::Allow);
        // The expectation is used once.
        assert_eq!(p.decide(&nav(&page, 3, false)), NavDecision::DenyAddress);
        assert_eq!(p.decide(&nav(&u("about:blank"), 4, false)), NavDecision::DenyAddress);
        assert_eq!(p.decide(&nav(&u("file:///C:/Windows/win.ini"), 5, false)), NavDecision::DenyAddress);
        // http off loopback is refused even as a redirect of an allowed navigation.
        let given = u("https://yanki.corp.example/");
        p.expect_shell_navigation(&given);
        assert_eq!(p.decide(&nav(&given, 6, false)), NavDecision::Allow);
        assert_eq!(p.decide(&nav(&u("http://yanki.corp.example/"), 6, true)), NavDecision::DenyAddress);
    }

    #[test]
    fn a_redirect_does_not_count_as_the_shell_navigation() {
        let mut p = NavPolicy::new([]);
        let given = u("https://yanki.corp.example/");
        p.expect_shell_navigation(&given);
        // A redirect from some earlier navigation that happens to land on the expected url is not the shell's.
        assert_eq!(p.decide(&nav(&given, 9, true)), NavDecision::DenyOrigin);
    }

    #[test]
    fn the_pin_needs_the_confirmation_and_happens_once() {
        let mut p = NavPolicy::new([]);
        assert_eq!(p.confirm(NODE, 200, &ping(NODE)), PinOutcome::Pinned(NODE.into()));
        assert_eq!(p.pinned(), Some(NODE));
        assert_eq!(p.confirm(NODE, 200, &ping(NODE)), PinOutcome::AlreadyPinned);
        // A second origin that also answers for itself never takes the pin over.
        let other = "https://other.corp.example";
        assert_eq!(p.confirm(other, 200, &ping(other)), PinOutcome::SecondOrigin);
        assert_eq!(p.pinned(), Some(NODE));
    }

    #[test]
    fn a_reset_forgets_the_pin_and_the_origins_reached() {
        let mut p = NavPolicy::new(["https://adfs.corp.example".to_string()]);
        let given = u("https://yanki.corp.example/");
        p.expect_shell_navigation(&given);
        assert_eq!(p.decide(&nav(&given, 1, false)), NavDecision::Allow);
        assert!(p.is_shell_navigation(1));
        assert_eq!(p.confirm(NODE, 200, &ping(NODE)), PinOutcome::Pinned(NODE.into()));
        assert_eq!(p.reset_pin().as_deref(), Some(NODE));
        assert_eq!(p.pinned(), None);
        assert!(!p.is_shell_navigation(1));
        // The old node is no longer reachable by a page; the policy's identity provider still is.
        assert_eq!(p.decide(&nav(&given, 2, false)), NavDecision::DenyOrigin);
        assert_eq!(p.decide(&nav(&u("https://adfs.corp.example/x"), 3, false)), NavDecision::Allow);
        // The next node is pinned through the same confirmation.
        let next = "https://yanki2.corp.example";
        assert_eq!(p.confirm(next, 200, &ping(next)), PinOutcome::Pinned(next.into()));
    }

    #[test]
    fn no_pin_when_the_node_does_not_confirm_its_origin() {
        let mut p = NavPolicy::new([]);
        assert_eq!(p.confirm(NODE, 200, br#"{"version":"1"}"#), PinOutcome::NotConfirmed("absent"));
        assert_eq!(
            p.confirm(NODE, 200, &ping("https://yanki.corp.example:8443")),
            PinOutcome::NotConfirmed("different")
        );
        assert_eq!(p.confirm(NODE, 200, &ping("https://YANKI.corp.example")), PinOutcome::NotConfirmed("different"));
        assert_eq!(p.confirm(NODE, 404, &ping(NODE)), PinOutcome::NotConfirmed("status"));
        assert_eq!(p.confirm(NODE, 200, b"<html>sign in</html>"), PinOutcome::NotConfirmed("json"));
        // http off loopback never pins, whatever the node says.
        let plain = "http://yanki.corp.example";
        assert_eq!(p.confirm(plain, 200, &ping(plain)), PinOutcome::NotConfirmed("origin"));
        // Not a serialized origin (a path, a default port written out).
        assert_eq!(p.confirm("https://yanki.corp.example/", 200, &ping(NODE)), PinOutcome::NotConfirmed("origin"));
        assert_eq!(p.pinned(), None);
    }

    #[test]
    fn completion_classes() {
        assert_eq!(classify_completion(true, 200, 0), Completion::Loaded);
        assert_eq!(classify_completion(true, 0, 0), Completion::Loaded);
        assert_eq!(classify_completion(true, 503, 0), Completion::Failed);
        // Connection refused, name not resolved, certificate errors.
        assert_eq!(classify_completion(false, 0, 12), Completion::Failed);
        assert_eq!(classify_completion(false, 0, 13), Completion::Failed);
        assert_eq!(classify_completion(false, 0, 1), Completion::Failed);
        assert_eq!(classify_completion(false, 404, 0), Completion::Failed);
        // A refused connection (WebView2 158 reports it as UNKNOWN, then CONNECTION_ABORTED on reload).
        assert_eq!(classify_completion(false, 0, 0), Completion::Failed);
        assert_eq!(classify_completion(false, 0, 9), Completion::Failed);
        // Replaced by another navigation.
        assert_eq!(classify_completion(false, 0, 14), Completion::Ignore);
    }
}
