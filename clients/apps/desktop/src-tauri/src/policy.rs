//! The WebView2 browser arguments the shell passes, and the optional Windows sign-in allow-list of T2.
//!
//! T2: by default the shell passes no sign-in switch; whether Windows sign-in is silent is decided by the Windows
//! zone setting, as in a browser. An organization without that setting may set the policy value
//! `AuthServerAllowlist` (comma-separated host names or `*.domain` patterns, the server's and the identity
//! provider's); the shell then passes Chromium's `--auth-server-allowlist`. This is not a setting the vendor
//! supports for WebView2 and is checked again with every WebView2 major version (docs/m4-plan.md T2).

/// The value under `address::POLICY_KEY` that names the hosts Windows sign-in may answer.
pub const AUTH_ALLOWLIST_VALUE: &str = "AuthServerAllowlist";

/// Proxy resolution through WinHTTP (a flag on WebView2's browser-flags page, which says such flags are not for
/// production use: they may be removed or change at any time). With "automatically detect settings" on, WebView2's
/// own resolver runs WPAD discovery afresh in every new browser process before the first request, about 0.95 s on
/// the machine it was measured on (`stall` scenario: 6 of 8 starts 0.95-0.97 s from navigation start to the first
/// response, 0.05-0.06 s with this flag); WinHTTP's resolver uses the system's shared auto-proxy cache. With the flag
/// WebView2 ignores a `--proxy-server` given on its command line (observed), so proxy checks run with
/// `--test-own-proxy-resolver`. Passing it by default is NOT settled: it waits for the lead's decision (docs/m4-plan.md
/// T1 and section 6; whether PAC/WPAD behave the same with it is to be shown in the laboratory).
pub const SYSTEM_PROXY_RESOLVER_ARG: &str = "--use-system-proxy-resolver";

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
    /// Leave proxy resolution to WebView2's own resolver (the `stall` scenario's comparison).
    pub own_proxy_resolver: bool,
}

/// The whole `AdditionalBrowserArguments` string.
pub fn browser_args(allowlist: Option<&[String]>, test: &TestArgs) -> String {
    let mut args = vec![WRY_DEFAULT_ARGS.to_string()];
    if !test.own_proxy_resolver {
        args.push(SYSTEM_PROXY_RESOLVER_ARG.to_string());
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
        let args = browser_args(None, &TestArgs::default());
        assert_eq!(args, format!("{WRY_DEFAULT_ARGS} {SYSTEM_PROXY_RESOLVER_ARG}"));
        assert!(!args.contains("auth-server"));
        let with = browser_args(Some(&["yanki.corp.example".to_string()]), &TestArgs::default());
        assert!(with.ends_with(" --auth-server-allowlist=yanki.corp.example"));
    }
}
