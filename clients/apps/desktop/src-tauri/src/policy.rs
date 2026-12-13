//! The WebView2 browser arguments the shell passes, and the optional Windows sign-in allow-list of T2.
//!
//! T2: by default the shell passes no sign-in switch; whether Windows sign-in is silent is decided by the Windows
//! zone setting, as in a browser. An organization without that setting may set the policy value
//! `AuthServerAllowlist` (comma-separated host names or `*.domain` patterns, the server's and the identity
//! provider's); the shell then passes Chromium's `--auth-server-allowlist`. This is not a setting the vendor
//! supports for WebView2 and is checked again with every WebView2 major version (docs/m4-plan.md T2).

use crate::address::POLICY_KEY;
use crate::registry::{Hive, Registry};

/// The value under `address::POLICY_KEY` that names the hosts Windows sign-in may answer.
pub const AUTH_ALLOWLIST_VALUE: &str = "AuthServerAllowlist";

/// Proxy resolution through WinHTTP, on by default (the lead's decision, docs/m4-plan.md T1). With "automatically
/// detect settings" on, which is the Windows default in most organizations, WebView2's own resolver runs WPAD discovery
/// afresh in every new browser process before the first request, about 0.95 s on the machine it was measured on
/// (`stall` scenario: 6 of 8 starts 0.95-0.97 s from navigation start to the first response, 0.05-0.06 s with this
/// flag); WinHTTP's resolver uses the system's shared auto-proxy cache. The flag is on WebView2's browser-flags page,
/// which says such flags are not for production use: a later WebView2 may drop it, and the cost is then that wait
/// again. The switch itself failed on one machine (docs/m4-measurements.md 14.2: the engine's resolver process died at
/// its start and the first request waited for ever), so the shell does not trust it: resolver.rs brings the web view
/// up again without it and remembers that. An operator turns it off without a new build with the policy value
/// `PROXY_RESOLVER_POLICY_VALUE`. With the flag WebView2 ignores a `--proxy-server` given on its command line
/// (observed), so test runs that need their own proxy pass `--test-own-proxy-resolver`.
pub const SYSTEM_PROXY_RESOLVER_ARG: &str = "--use-system-proxy-resolver";

/// The REG_DWORD under `address::POLICY_KEY` (HKLM) for `SYSTEM_PROXY_RESOLVER_ARG` (resolver.rs): absent = on, with the
/// fall-back and its record; 1 = on with the fall-back, the record ignored (every start tries the switch); 0 = off
/// (WebView2's own resolver, no fall-back). The shell only reads it; nothing writes it.
pub const PROXY_RESOLVER_POLICY_VALUE: &str = "UseSystemProxyResolver";

/// What the policy value says about the system proxy resolver.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ProxyResolverPolicy {
    /// No value (or not a DWORD): the default, on, with the fall-back and its record.
    Default,
    /// 1: on, with the fall-back; the record of an earlier fall-back is ignored.
    On,
    Off,
    /// A DWORD other than 0 or 1: the default applies, and the shell logs it.
    Invalid,
}

impl ProxyResolverPolicy {
    pub fn from_value(value: Option<u32>) -> Self {
        match value {
            None => ProxyResolverPolicy::Default,
            Some(1) => ProxyResolverPolicy::On,
            Some(0) => ProxyResolverPolicy::Off,
            Some(_) => ProxyResolverPolicy::Invalid,
        }
    }

    /// Reads the machine policy through the registry seam.
    pub fn read(registry: &dyn Registry) -> Self {
        Self::from_value(registry.read_dword(Hive::LocalMachine, POLICY_KEY, PROXY_RESOLVER_POLICY_VALUE))
    }

    /// Whether the shell may pass `SYSTEM_PROXY_RESOLVER_ARG` at all (resolver.rs decides each start).
    pub fn enabled(self) -> bool {
        self != ProxyResolverPolicy::Off
    }

    /// Whether a start reads the record of an earlier fall-back (resolver.rs).
    pub fn reads_record(self) -> bool {
        matches!(self, ProxyResolverPolicy::Default | ProxyResolverPolicy::Invalid)
    }
}

/// Edge features wry turns off by default. `additional_browser_args` replaces wry's default, so they are repeated.
pub const WRY_DEFAULT_ARGS: &str = "--disable-features=msWebOOUI,msPdfOOUI,msSmartScreenProtection";

const MAX_ENTRIES: usize = 32;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AllowlistError {
    Empty,
    TooMany,
    /// An entry that is not a host name or `*.domain` (spaces, quotes, schemes, ports, other switches).
    Entry,
}

/// Parses the policy value into lower-case host patterns. Any invalid entry rejects the whole value: a partial
/// list would answer for hosts the administrator did not mean, and the value ends up on a command line.
pub fn parse_allowlist(value: &str) -> Result<Vec<String>, AllowlistError> {
    let entries: Vec<String> =
        value.split(',').map(|e| e.trim().to_ascii_lowercase()).filter(|e| !e.is_empty()).collect();
    if entries.is_empty() {
        return Err(AllowlistError::Empty);
    }
    if entries.len() > MAX_ENTRIES {
        return Err(AllowlistError::TooMany);
    }
    for entry in &entries {
        let host = entry.strip_prefix("*.").unwrap_or(entry);
        if !is_host_name(host) {
            return Err(AllowlistError::Entry);
        }
    }
    Ok(entries)
}

fn is_host_name(host: &str) -> bool {
    !host.is_empty()
        && host.len() <= 253
        && host.split('.').all(|label| {
            !label.is_empty()
                && label.len() <= 63
                && !label.starts_with('-')
                && !label.ends_with('-')
                && label.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
        })
}

/// The browser switch for a parsed allow-list.
pub fn allowlist_arg(entries: &[String]) -> String {
    format!("--auth-server-allowlist={}", entries.join(","))
}

/// The https origins of exact host names in the allow-list: an identity provider an administrator named may be
/// navigated to in the window (its page still never gets the bridge). Patterns name no single origin.
pub fn allowlist_origins(entries: &[String]) -> Vec<String> {
    entries.iter().filter(|e| !e.starts_with("*.")).map(|e| format!("https://{e}")).collect()
}

/// Test-only switches (`--test-*`) the harness passes through (proxy, DevTools port, diagnosis flags).
#[derive(Debug, Default, Clone)]
pub struct TestArgs {
    pub debug_port: Option<u16>,
    pub proxy_server: Option<String>,
    pub proxy_bypass: Option<String>,
    pub extra: Vec<String>,
    /// Leave proxy resolution to WebView2's own resolver (the `stall` scenario's comparison). Such a run starts
    /// without the switch, so it never falls back.
    pub own_proxy_resolver: bool,
    /// The `fallback` scenario's stuck engine (`--test-stuck-pac <url>`): where the switch would be passed, WebView2 is
    /// given this proxy script address instead (a harness server that never answers), so the engine really waits in
    /// proxy resolution while Windows reaches the node. The switch itself cannot be given with it (with the switch
    /// WebView2 ignores proxy settings of its command line, observed). A web view built without the switch (a
    /// fall-back, a start that skips it) gets neither.
    pub stuck_pac: Option<String>,
}

/// The whole `AdditionalBrowserArguments` string. `system_resolver`: this web view gets `SYSTEM_PROXY_RESOLVER_ARG`
/// (resolver.rs decided it: policy, record, a fall-back of this run).
pub fn browser_args(allowlist: Option<&[String]>, system_resolver: bool, test: &TestArgs) -> String {
    let mut args = vec![WRY_DEFAULT_ARGS.to_string()];
    if system_resolver {
        match &test.stuck_pac {
            Some(pac) => args.push(format!("--proxy-pac-url={pac}")),
            None => args.push(SYSTEM_PROXY_RESOLVER_ARG.to_string()),
        }
    }
    if let Some(entries) = allowlist {
        args.push(allowlist_arg(entries));
    }
    if let Some(port) = test.debug_port {
        // Chromium binds the DevTools endpoint to 127.0.0.1 unless --remote-debugging-address says otherwise.
        args.push(format!("--remote-debugging-port={port}"));
    }
    if let Some(p) = &test.proxy_server {
        args.push(format!("--proxy-server={p}"));
    }
    if let Some(b) = &test.proxy_bypass {
        args.push(format!("--proxy-bypass-list={b}"));
    }
    args.extend(test.extra.iter().cloned());
    args.join(" ")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn allowlist_accepts_hosts_and_domain_patterns() {
        let list = parse_allowlist(" Yanki.corp.example , *.corp.example,adfs ").unwrap();
        assert_eq!(list, vec!["yanki.corp.example", "*.corp.example", "adfs"]);
        assert_eq!(allowlist_arg(&list), "--auth-server-allowlist=yanki.corp.example,*.corp.example,adfs");
        assert_eq!(allowlist_origins(&list), vec!["https://yanki.corp.example", "https://adfs"]);
    }

    #[test]
    fn allowlist_refuses_anything_that_could_become_another_switch() {
        for bad in [
            "yanki.corp.example --remote-debugging-port=9222",
            "\"yanki.corp.example\"",
            "https://yanki.corp.example",
            "yanki.corp.example:443",
            "*",
            "*.",
            "-bad.corp.example",
            "yanki corp",
        ] {
            assert_eq!(parse_allowlist(bad), Err(AllowlistError::Entry), "{bad}");
        }
        assert_eq!(parse_allowlist(" , "), Err(AllowlistError::Empty));
        assert_eq!(parse_allowlist(&vec!["a.example"; 33].join(",")), Err(AllowlistError::TooMany));
    }

    #[test]
    fn no_signin_switch_by_default() {
        let args = browser_args(None, true, &TestArgs::default());
        assert_eq!(args, format!("{WRY_DEFAULT_ARGS} {SYSTEM_PROXY_RESOLVER_ARG}"));
        assert!(!args.contains("auth-server"));
        let with = browser_args(Some(&["yanki.corp.example".to_string()]), true, &TestArgs::default());
        assert!(with.ends_with(" --auth-server-allowlist=yanki.corp.example"));
    }

    #[test]
    fn the_policy_value_has_three_meanings() {
        use crate::registry::MemoryRegistry;
        let reg = MemoryRegistry::default();
        let read = |reg: &MemoryRegistry| ProxyResolverPolicy::read(reg);

        assert_eq!(read(&reg), ProxyResolverPolicy::Default);
        assert!(read(&reg).enabled() && read(&reg).reads_record());
        // A string value of the same name is not the policy (REG_DWORD only): the default holds.
        reg.write_string(Hive::LocalMachine, POLICY_KEY, PROXY_RESOLVER_POLICY_VALUE, "0").unwrap();
        assert_eq!(read(&reg), ProxyResolverPolicy::Default);

        reg.set_dword(Hive::LocalMachine, POLICY_KEY, PROXY_RESOLVER_POLICY_VALUE, 1);
        assert_eq!(read(&reg), ProxyResolverPolicy::On);
        assert!(read(&reg).enabled() && !read(&reg).reads_record());

        reg.set_dword(Hive::LocalMachine, POLICY_KEY, PROXY_RESOLVER_POLICY_VALUE, 7);
        assert_eq!(read(&reg), ProxyResolverPolicy::Invalid);
        assert!(read(&reg).enabled() && read(&reg).reads_record());

        reg.set_dword(Hive::LocalMachine, POLICY_KEY, PROXY_RESOLVER_POLICY_VALUE, 0);
        assert_eq!(read(&reg), ProxyResolverPolicy::Off);
        assert!(!read(&reg).enabled());

        // The same name under the user's hive is not a machine policy.
        let user = MemoryRegistry::default();
        user.set_dword(Hive::CurrentUser, POLICY_KEY, PROXY_RESOLVER_POLICY_VALUE, 0);
        assert_eq!(read(&user), ProxyResolverPolicy::Default);
    }

    #[test]
    fn the_switch_or_the_test_seam_in_its_place() {
        assert_eq!(browser_args(None, false, &TestArgs::default()), WRY_DEFAULT_ARGS);
        let stuck = TestArgs { stuck_pac: Some("http://127.0.0.1:9/never.pac".into()), ..TestArgs::default() };
        let args = browser_args(None, true, &stuck);
        assert!(
            args.ends_with(" --proxy-pac-url=http://127.0.0.1:9/never.pac")
                && !args.contains(SYSTEM_PROXY_RESOLVER_ARG)
        );
        // Without the switch the seam is not given either: the web view after a fall-back is not stuck again.
        assert_eq!(browser_args(None, false, &stuck), WRY_DEFAULT_ARGS);
    }
}
