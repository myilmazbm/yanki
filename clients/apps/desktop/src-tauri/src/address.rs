//! Where the server address comes from, in this order: the machine policy key, the value written at installation,
//! the user's answer on the shell's setup page. Every read goes through `AddressStore`, so tests need no registry.

use url::Url;

use crate::origin::is_app_address;

/// The policy key an administrator sets (Group Policy; the ADMX belongs to the MSI package).
pub const POLICY_KEY: &str = r"SOFTWARE\Policies\Yanki\Desktop";
/// The key the installer writes `SERVER_URL` to: HKLM for a per-machine install, HKCU for a per-user one.
pub const INSTALL_KEY: &str = r"SOFTWARE\Yanki\Desktop";
pub const SERVER_URL_VALUE: &str = "ServerUrl";

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Source {
    Policy,
    Installed,
    User,
}

pub trait AddressStore {
    fn policy(&self) -> Option<String>;
    fn installed(&self) -> Option<String>;
    fn user(&self) -> Option<String>;
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Resolved {
    Address(Url, Source),
    /// The policy names an address the shell refuses: nothing below it applies (the administrator decides).
    InvalidPolicy(AddressError),
    /// Nothing configured: the setup page asks.
    None,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum AddressError {
    Empty,
    Invalid,
    /// http is accepted only on a loopback address (development).
    NotHttps,
    Credentials,
    TooLong,
}

/// Normalizes what a person or an administrator typed: no scheme means https; only https (or loopback http);
/// no user name or password; query and fragment dropped.
pub fn normalize(input: &str) -> Result<Url, AddressError> {
    let text = input.trim();
    if text.is_empty() {
        return Err(AddressError::Empty);
    }
    if text.len() > 2048 {
        return Err(AddressError::TooLong);
    }
    let with_scheme = if text.contains("://") { text.to_string() } else { format!("https://{text}") };
    let mut url = Url::parse(&with_scheme).map_err(|_| AddressError::Invalid)?;
    if url.host_str().is_none_or(str::is_empty) {
        return Err(AddressError::Invalid);
    }
    if !url.username().is_empty() || url.password().is_some() {
        return Err(AddressError::Credentials);
    }
    if !matches!(url.scheme(), "https" | "http") {
        return Err(AddressError::Invalid);
    }
    if !is_app_address(&url) {
        return Err(AddressError::NotHttps);
    }
    url.set_query(None);
    url.set_fragment(None);
    Ok(url)
}

pub fn resolve(store: &dyn AddressStore) -> Resolved {
    let present = |v: Option<String>| v.filter(|s| !s.trim().is_empty());
    if let Some(value) = present(store.policy()) {
        return match normalize(&value) {
            Ok(url) => Resolved::Address(url, Source::Policy),
            Err(e) => Resolved::InvalidPolicy(e),
        };
    }
    // An installed value the shell refuses is passed over: the user can still answer.
    if let Some(Ok(url)) = present(store.installed()).map(|v| normalize(&v)) {
        return Resolved::Address(url, Source::Installed);
    }
    if let Some(Ok(url)) = present(store.user()).map(|v| normalize(&v)) {
        return Resolved::Address(url, Source::User);
    }
    Resolved::None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Default)]
    struct Fake {
        policy: Option<&'static str>,
        installed: Option<&'static str>,
        user: Option<&'static str>,
    }

    impl AddressStore for Fake {
        fn policy(&self) -> Option<String> {
            self.policy.map(String::from)
        }
        fn installed(&self) -> Option<String> {
            self.installed.map(String::from)
        }
        fn user(&self) -> Option<String> {
            self.user.map(String::from)
        }
    }

    fn addr(r: Resolved) -> (String, Source) {
        match r {
            Resolved::Address(u, s) => (u.to_string(), s),
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn policy_then_installed_then_user() {
        let all = Fake {
            policy: Some("https://policy.corp.example"),
            installed: Some("https://installed.corp.example"),
            user: Some("https://user.corp.example"),
        };
        assert_eq!(addr(resolve(&all)), ("https://policy.corp.example/".into(), Source::Policy));
        let no_policy = Fake { policy: Some("  "), ..all };
        assert_eq!(addr(resolve(&no_policy)), ("https://installed.corp.example/".into(), Source::Installed));
        let user_only = Fake { user: Some("user.corp.example"), ..Default::default() };
        assert_eq!(addr(resolve(&user_only)), ("https://user.corp.example/".into(), Source::User));
        assert_eq!(resolve(&Fake::default()), Resolved::None);
    }

    #[test]
    fn an_invalid_policy_stops_and_an_invalid_installed_value_is_passed_over() {
        let bad_policy = Fake {
            policy: Some("http://yanki.corp.example"),
            user: Some("https://u.corp.example"),
            ..Default::default()
        };
        assert_eq!(resolve(&bad_policy), Resolved::InvalidPolicy(AddressError::NotHttps));
        let bad_installed =
            Fake { installed: Some("ftp://x"), user: Some("https://u.corp.example"), ..Default::default() };
        assert_eq!(addr(resolve(&bad_installed)).1, Source::User);
    }

    #[test]
    fn normalization() {
        assert_eq!(normalize(" yanki.corp.example ").unwrap().as_str(), "https://yanki.corp.example/");
        assert_eq!(normalize("https://yanki.corp.example/x?a=1#f").unwrap().as_str(), "https://yanki.corp.example/x");
        assert_eq!(normalize("http://127.0.0.1:5000").unwrap().as_str(), "http://127.0.0.1:5000/");
        assert_eq!(normalize("http://yanki.corp.example"), Err(AddressError::NotHttps));
        assert_eq!(normalize("https://me:pw@yanki.corp.example"), Err(AddressError::Credentials));
        assert_eq!(normalize("javascript:alert(1)"), Err(AddressError::Invalid));
        assert_eq!(normalize("file:///C:/x"), Err(AddressError::Invalid));
        assert_eq!(normalize(""), Err(AddressError::Empty));
        assert_eq!(normalize(&"a".repeat(3000)), Err(AddressError::TooLong));
    }
}
