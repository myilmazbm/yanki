//! The `yanki://` link: what a link may name, the application path it opens on the pinned origin, and the values the
//! installer registers (`m4-desktop-msi` writes them; this machine never gets them, so the round trip through
//! Windows is shown in the laboratory).
//!
//! Accepted: `yanki://chat/<uuid>`, `yanki://chat/<uuid>?seq=<n>`, `yanki://teams/<uuid>`, `yanki://open`.
//! Anything else is refused, so a link can never name another origin, a server path or a script.

use std::path::Path;

use url::Url;

pub const SCHEME: &str = "yanki";
/// The switch the registered command passes the link with (`config.rs` reads it).
#[allow(dead_code)] // Read by the installer package (`registration`); the shell parses the switch by name.
pub const OPEN_LINK_ARG: &str = "--open-link";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Route {
    /// Only bring the window up.
    Open,
    /// An application path on the pinned origin (`/chat/<id>`, `/chat/<id>?seq=<n>`, `/teams/<id>`).
    Path(String),
}

pub fn is_uuid(s: &str) -> bool {
    let b = s.as_bytes();
    b.len() == 36
        && b.iter().enumerate().all(|(i, c)| match i {
            8 | 13 | 18 | 23 => *c == b'-',
            _ => c.is_ascii_hexdigit(),
        })
}

/// The path of a conversation (notification activation uses the same shape).
pub fn chat_path(conversation_id: &str) -> Option<String> {
    is_uuid(conversation_id).then(|| format!("/chat/{}", conversation_id.to_ascii_lowercase()))
}

pub fn parse(link: &str) -> Result<Route, &'static str> {
    if link.len() > 512 {
        return Err("too-long");
    }
    let url = Url::parse(link.trim()).map_err(|_| "invalid")?;
    if url.scheme() != SCHEME {
        return Err("scheme");
    }
    if !url.username().is_empty() || url.password().is_some() || url.port().is_some() || url.fragment().is_some() {
        return Err("shape");
    }
    // `yanki://chat/<id>`: the first segment arrives as the host.
    let host = url.host_str().unwrap_or_default().to_ascii_lowercase();
    let segments: Vec<&str> = url.path().trim_matches('/').split('/').filter(|s| !s.is_empty()).collect();
    let query: Vec<(String, String)> = url.query_pairs().map(|(k, v)| (k.into_owned(), v.into_owned())).collect();
    match (host.as_str(), segments.as_slice()) {
        ("open", []) if query.is_empty() => Ok(Route::Open),
        ("chat", [id]) => {
            let path = chat_path(id).ok_or("id")?;
            match query.as_slice() {
                [] => Ok(Route::Path(path)),
                [(k, v)] if k == "seq" && !v.is_empty() && v.len() <= 19 && v.bytes().all(|c| c.is_ascii_digit()) => {
                    let seq: u64 = v.parse().map_err(|_| "seq")?;
                    Ok(Route::Path(format!("{path}?seq={seq}")))
                }
                _ => Err("query"),
            }
        }
        ("teams", [id]) if query.is_empty() && is_uuid(id) => {
            Ok(Route::Path(format!("/teams/{}", id.to_ascii_lowercase())))
        }
        _ => Err("route"),
    }
}

/// Whether `path` is one of the shapes `parse` and `chat_path` produce (checked again before any use).
pub fn is_app_path(path: &str) -> bool {
    let (base, query) = path.split_once('?').map_or((path, None), |(b, q)| (b, Some(q)));
    let ok_base = base
        .strip_prefix("/chat/")
        .or_else(|| if query.is_none() { base.strip_prefix("/teams/") } else { None })
        .is_some_and(is_uuid);
    let ok_query = query.is_none_or(|q| {
        base.starts_with("/chat/")
            && q.strip_prefix("seq=")
                .is_some_and(|n| !n.is_empty() && n.len() <= 19 && n.bytes().all(|c| c.is_ascii_digit()))
    });
    ok_base && ok_query
}

/// The registry values of the protocol handler under `HKCU\Software\Classes` (per-user) or `HKLM\SOFTWARE\Classes`
/// (per-machine): `(subkey, value name, data)`, the empty name meaning the key's default value.
#[allow(dead_code)] // The values m4-desktop-msi writes; unit-tested here, never written by the shell.
pub fn registration(exe: &Path) -> Vec<(String, String, String)> {
    let exe = exe.display();
    vec![
        (SCHEME.to_string(), String::new(), "URL:Yanki".to_string()),
        (SCHEME.to_string(), "URL Protocol".to_string(), String::new()),
        (format!(r"{SCHEME}\DefaultIcon"), String::new(), format!("\"{exe}\",0")),
        (format!(r"{SCHEME}\shell\open\command"), String::new(), format!("\"{exe}\" {OPEN_LINK_ARG} \"%1\"")),
    ]
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    const ID: &str = "0193a5b2-7c4d-7e8f-9a0b-1c2d3e4f5a6b";

    #[test]
    fn accepted_links() {
        assert_eq!(parse("yanki://open"), Ok(Route::Open));
        assert_eq!(parse(&format!("yanki://chat/{ID}")), Ok(Route::Path(format!("/chat/{ID}"))));
        assert_eq!(parse(&format!("yanki://chat/{ID}/")), Ok(Route::Path(format!("/chat/{ID}"))));
        assert_eq!(
            parse(&format!("YANKI://CHAT/{}?seq=42", ID.to_uppercase())),
            Ok(Route::Path(format!("/chat/{ID}?seq=42")))
        );
        assert_eq!(parse(&format!("yanki://teams/{ID}")), Ok(Route::Path(format!("/teams/{ID}"))));
        for path in [format!("/chat/{ID}"), format!("/chat/{ID}?seq=42"), format!("/teams/{ID}")] {
            assert!(is_app_path(&path), "{path}");
        }
    }

    #[test]
    fn refused_links() {
        for bad in [
            "https://yanki.corp.example/chat/x".to_string(),
            "yanki://evil.example/chat".to_string(),
            format!("yanki://chat/{ID}?seq=1&thread=2"),
            format!("yanki://chat/{ID}?seq=-1"),
            format!("yanki://chat/{ID}#x"),
            format!("yanki://chat/{ID}/../../api/v1/ping"),
            "yanki://chat/not-a-uuid".to_string(),
            format!("yanki://teams/{ID}?seq=1"),
            format!("yanki://user:pw@chat/{ID}"),
            "yanki://open?next=https://evil.example".to_string(),
            "javascript:alert(1)".to_string(),
        ] {
            assert!(parse(&bad).is_err(), "{bad}");
        }
        for bad in [
            "/api/v1/ping",
            "//evil.example/chat",
            "/chat/x",
            &format!("/teams/{ID}?seq=1"),
            &format!("/chat/{ID}?seq="),
        ] {
            assert!(!is_app_path(bad), "{bad}");
        }
    }

    #[test]
    fn registration_values() {
        let exe = PathBuf::from(r"C:\Program Files\Yanki\yanki-desktop.exe");
        let values = registration(&exe);
        assert!(values.contains(&("yanki".into(), "URL Protocol".into(), String::new())));
        assert!(values.contains(&(
            r"yanki\shell\open\command".into(),
            String::new(),
            r#""C:\Program Files\Yanki\yanki-desktop.exe" --open-link "%1""#.into()
        )));
    }
}
