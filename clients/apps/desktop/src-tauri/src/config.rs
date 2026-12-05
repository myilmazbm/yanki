//! Command line. Product switches: `--background` (start at sign-in: tray only), `--open-link <yanki://…>`, `--quit`
//! (asks a running shell to exit). Every `--test-*` switch makes the run a test run: its data folder is the one given,
//! the registry is an in-memory stand-in, notifications, external links and the download prompt are recorded
//! instead of shown, and the log carries addresses. None of them grants a page anything.

use std::path::PathBuf;

use crate::policy::TestArgs;

#[derive(Debug, Default, Clone)]
pub struct Config {
    pub background: bool,
    pub quit: bool,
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
            "--open-link" => c.open_link = Some(value()),
            "--test-data-dir" => c.test_data_dir = Some(PathBuf::from(value())),
            "--test-hidden" => c.test_hidden = true,
            "--test-debug-port" => c.test_args.debug_port = value().parse().ok(),
            "--test-proxy-server" => c.test_args.proxy_server = Some(value()),
            "--test-proxy-bypass" => c.test_args.proxy_bypass = Some(value()),
            "--test-browser-arg" => {
                let v = value();
                // One switch per argument, nothing that could carry a second one.
                if v.starts_with("--") && !v.contains(' ') && !v.contains('"') {
                    c.test_args.extra.push(v);
                }
            }
            "--test-own-proxy-resolver" => c.test_args.own_proxy_resolver = true,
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
            _ => {}
        }
        if a.starts_with("--test-") {
            c.test = true;
        }
        i += 1;
    }
    c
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
        assert!(c.background && !c.test);
        assert_eq!(c.open_link.as_deref(), Some("yanki://open"));
    }

    #[test]
    fn test_switches() {
        let c = p(&["--test-data-dir", r"C:\t", "--test-bounds", "1,2,300,400", "--test-browser-arg", "--a --b"]);
        assert!(c.test);
        assert_eq!(c.test_bounds, Some((1, 2, 300, 400)));
        assert!(c.test_args.extra.is_empty(), "a value carrying two switches is dropped");
    }
}
