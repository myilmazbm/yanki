//! The second path (the lead's decision; README "Sonraki paketler için"): a GET through WinHTTP, used only when the
//! DevTools method of the first path (`Network.loadNetworkResource`, marked experimental) is missing or fails.
//! WinHTTP is a stable, documented Windows interface. `WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY` "uses system and per-user
//! proxy settings (including the Internet Explorer proxy configuration)" (Windows 8.1 and later; the WinHttpOpen
//! reference page): automatic detection, a PAC address or a fixed proxy, as the machine is configured, which is also
//! what WebView2 follows. Server certificates are checked against the Windows certificate store, as WebView2's are.
//! No cookie is sent or kept. Redirects follow WinHTTP's default policy (never from https to http). Blocking: run it
//! on a worker thread.

use std::ffi::c_void;

use url::Url;
use windows::core::{HSTRING, PCWSTR};
use windows::Win32::Networking::WinHttp::*;

/// What the sink says about a chunk.
pub enum Sink {
    More,
    /// Stop reading: the body is longer than the caller accepts.
    TooLong,
}

#[derive(Debug, PartialEq, Eq)]
pub enum Outcome {
    /// The HTTP status; the body went to the sink (whole for 2xx).
    Status(u16),
    TooLong,
}

struct Handle(*mut c_void);

impl Drop for Handle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            let _ = unsafe { WinHttpCloseHandle(self.0) };
        }
    }
}

fn check(h: *mut c_void, what: &str) -> Result<Handle, String> {
    if h.is_null() {
        Err(format!("{what} {:#x}", windows::core::Error::from_thread().code().0))
    } else {
        Ok(Handle(h))
    }
}

/// `GET url` (http or https); `timeout_ms` for each of resolve, connect, send and every receive.
pub fn get(url: &Url, timeout_ms: i32, sink: &mut dyn FnMut(&[u8]) -> Sink) -> Result<Outcome, String> {
    let secure = match url.scheme() {
        "https" => true,
        "http" => false,
        _ => return Err("scheme".into()),
    };
    let host = url.host_str().ok_or("host")?.trim_start_matches('[').trim_end_matches(']').to_string();
    let port = url.port_or_known_default().ok_or("port")?;
    let mut object = url.path().to_string();
    if let Some(q) = url.query() {
        object.push('?');
        object.push_str(q);
    }
    let agent = HSTRING::from(format!("Yanki-Desktop/{}", env!("CARGO_PKG_VERSION")));
    unsafe {
        let session = check(
            WinHttpOpen(&agent, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, PCWSTR::null(), PCWSTR::null(), 0),
            "WinHttpOpen",
        )?;
        WinHttpSetTimeouts(session.0, timeout_ms, timeout_ms, timeout_ms, timeout_ms).map_err(|e| e.to_string())?;
        let connect = check(WinHttpConnect(session.0, &HSTRING::from(host), port, 0), "WinHttpConnect")?;
        let flags = if secure { WINHTTP_FLAG_SECURE } else { WINHTTP_OPEN_REQUEST_FLAGS(0) };
        let request = check(
            WinHttpOpenRequest(
                connect.0,
                &HSTRING::from("GET"),
                &HSTRING::from(object),
                PCWSTR::null(),
                PCWSTR::null(),
                std::ptr::null(),
                flags,
            ),
            "WinHttpOpenRequest",
        )?;
        let no_cookies = WINHTTP_DISABLE_COOKIES.to_ne_bytes();
        WinHttpSetOption(Some(request.0), WINHTTP_OPTION_DISABLE_FEATURE, Some(&no_cookies))
            .map_err(|e| format!("cookies {e}"))?;
        WinHttpSendRequest(request.0, None, None, 0, 0, 0).map_err(|e| format!("send {:#x}", e.code().0))?;
        WinHttpReceiveResponse(request.0, std::ptr::null_mut()).map_err(|e| format!("receive {:#x}", e.code().0))?;
        let mut status = 0u32;
        let mut size = std::mem::size_of::<u32>() as u32;
        WinHttpQueryHeaders(
            request.0,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            PCWSTR::null(),
            Some((&mut status as *mut u32).cast()),
            &mut size,
            std::ptr::null_mut(),
        )
        .map_err(|e| format!("status {:#x}", e.code().0))?;
        if !(200..300).contains(&status) {
            return Ok(Outcome::Status(status as u16));
        }
        let mut buffer = vec![0u8; 256 * 1024];
        loop {
            let mut read = 0u32;
            WinHttpReadData(request.0, buffer.as_mut_ptr().cast(), buffer.len() as u32, &mut read)
                .map_err(|e| format!("read {:#x}", e.code().0))?;
            if read == 0 {
                return Ok(Outcome::Status(status as u16));
            }
            if let Sink::TooLong = sink(&buffer[..read as usize]) {
                return Ok(Outcome::TooLong);
            }
        }
    }
}
