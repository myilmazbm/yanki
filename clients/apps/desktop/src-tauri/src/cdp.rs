//! The DevTools protocol, through WebView2's own `CallDevToolsProtocolMethod` (no debugging port). The shell uses it
//! for two things a WebView2 host has no other API for:
//! - `fetch`: a GET through WebView2's network stack (`Network.loadNetworkResource`), so that a proxy, a PAC file, a
//!   private CA and the certificate store behave exactly as they do for the application, and no page script and no
//!   service worker is involved. Used for the origin confirmation (`/api/v1/ping`) and the reachability probe.
//! - the first-contentful-paint lifecycle event, to show the window only once something is painted.
//!
//! Everything here runs on the UI thread.

use std::cell::RefCell;
use std::rc::Rc;

use base64::Engine;
use serde_json::{json, Value};
use webview2_com::CallDevToolsProtocolMethodCompletedHandler;
use webview2_com::Microsoft::Web::WebView2::Win32::ICoreWebView2;
use windows::core::HSTRING;

/// Largest body `fetch` reads (the ping is a few hundred bytes).
const MAX_BODY: usize = 64 * 1024;

pub type Done<T> = Box<dyn FnOnce(Result<T, FetchError>)>;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FetchError {
    /// The network said no: connection refused, name not resolved, certificate, timeout (`netErrorName`).
    Network(String),
    /// The protocol call itself failed (method missing in this runtime, bad answer): not a statement about the server.
    Protocol(String),
}

pub fn call(core: &ICoreWebView2, method: &str, params: Value, done: Box<dyn FnOnce(Result<Value, String>)>) {
    // `done` runs exactly once: from the handler, or here when the call could not even be made.
    let slot = Rc::new(RefCell::new(Some(done)));
    let from_handler = slot.clone();
    let handler = CallDevToolsProtocolMethodCompletedHandler::create(Box::new(move |hr, json| {
        let result = match hr {
            Ok(()) => serde_json::from_str::<Value>(&json).map_err(|e| e.to_string()),
            Err(e) => Err(format!("{:#x} {}", e.code().0, json.chars().take(200).collect::<String>())),
        };
        if let Some(done) = from_handler.borrow_mut().take() {
            done(result);
        }
        Ok(())
    }));
    let outcome = unsafe {
        core.CallDevToolsProtocolMethod(&HSTRING::from(method), &HSTRING::from(params.to_string()), &handler)
    };
    if let Err(e) = outcome {
        if let Some(done) = slot.borrow_mut().take() {
            done(Err(format!("{:#x}", e.code().0)));
        }
    }
}

/// `GET url` through WebView2's network stack, without cookies or cache; answers `(status, body)`.
pub fn fetch(core: ICoreWebView2, url: String, done: Done<(u16, Vec<u8>)>) {
    let core2 = core.clone();
    call(
        &core,
        "Page.getFrameTree",
        json!({}),
        Box::new(move |tree| {
            let frame = match tree {
                Ok(v) => v["frameTree"]["frame"]["id"].as_str().map(String::from),
                Err(e) => return done(Err(FetchError::Protocol(e))),
            };
            let Some(frame) = frame else {
                return done(Err(FetchError::Protocol("no frame".into())));
            };
            let params = json!({
                "frameId": frame,
                "url": url,
                "options": { "disableCache": true, "includeCredentials": false }
            });
            let core3 = core2.clone();
            call(
                &core2,
                "Network.loadNetworkResource",
                params,
                Box::new(move |result| {
                    let resource = match result {
                        Ok(v) => v["resource"].clone(),
                        Err(e) => return done(Err(FetchError::Protocol(e))),
                    };
                    let status = resource["httpStatusCode"].as_f64().unwrap_or(0.0) as u16;
                    if resource["success"].as_bool() != Some(true) {
                        // An HTTP error status arrives as a failure (ERR_HTTP_RESPONSE_CODE_FAILURE) with its status
                        // code: that is the server's answer, not the network's, and the caller needs the status.
                        if status > 0 {
                            return done(Ok((status, Vec::new())));
                        }
                        let name = resource["netErrorName"].as_str().unwrap_or("failed").to_string();
                        return done(Err(FetchError::Network(name)));
                    }
                    match resource["stream"].as_str() {
                        Some(handle) => read_stream(core3, handle.to_string(), Vec::new(), status, done),
                        None => done(Ok((status, Vec::new()))),
                    }
                }),
            );
        }),
    );
}

fn read_stream(core: ICoreWebView2, handle: String, mut body: Vec<u8>, status: u16, done: Done<(u16, Vec<u8>)>) {
    let core2 = core.clone();
    call(
        &core,
        "IO.read",
        json!({ "handle": handle, "size": 16384 }),
        Box::new(move |result| {
            let chunk = match result {
                Ok(v) => v,
                Err(e) => {
                    close(&core2, &handle);
                    return done(Err(FetchError::Protocol(e)));
                }
            };
            let data = chunk["data"].as_str().unwrap_or_default();
            if chunk["base64Encoded"].as_bool() == Some(true) {
                match base64::engine::general_purpose::STANDARD.decode(data) {
                    Ok(bytes) => body.extend(bytes),
                    Err(e) => {
                        close(&core2, &handle);
                        return done(Err(FetchError::Protocol(e.to_string())));
                    }
                }
            } else {
                body.extend(data.as_bytes());
            }
            if chunk["eof"].as_bool() == Some(true) || data.is_empty() || body.len() > MAX_BODY {
                close(&core2, &handle);
                body.truncate(MAX_BODY);
                done(Ok((status, body)));
            } else {
                read_stream(core2, handle, body, status, done);
            }
        }),
    );
}

fn close(core: &ICoreWebView2, handle: &str) {
    call(core, "IO.close", json!({ "handle": handle }), Box::new(|_| {}));
}

/// What `fetch_stream` hands each piece of the body to; `false` stops the reading (the caller has enough).
pub type Chunk = Box<dyn FnMut(&[u8]) -> bool>;

/// `GET url` through WebView2's network stack like `fetch`, without a size limit: the body goes to `chunk` piece by
/// piece (the updater's package, ~15 MB). Answers the HTTP status; a non-2xx status carries no body.
pub fn fetch_stream(core: ICoreWebView2, url: String, chunk: Chunk, done: Done<u16>) {
    let core2 = core.clone();
    call(
        &core,
        "Page.getFrameTree",
        json!({}),
        Box::new(move |tree| {
            let frame = match tree {
                Ok(v) => v["frameTree"]["frame"]["id"].as_str().map(String::from),
                Err(e) => return done(Err(FetchError::Protocol(e))),
            };
            let Some(frame) = frame else {
                return done(Err(FetchError::Protocol("no frame".into())));
            };
            let params = json!({
                "frameId": frame,
                "url": url,
                "options": { "disableCache": true, "includeCredentials": false }
            });
            let core3 = core2.clone();
            call(
                &core2,
                "Network.loadNetworkResource",
                params,
                Box::new(move |result| {
                    let resource = match result {
                        Ok(v) => v["resource"].clone(),
                        Err(e) => return done(Err(FetchError::Protocol(e))),
                    };
                    let status = resource["httpStatusCode"].as_f64().unwrap_or(0.0) as u16;
                    if resource["success"].as_bool() != Some(true) {
                        if status > 0 {
                            return done(Ok(status));
                        }
                        let name = resource["netErrorName"].as_str().unwrap_or("failed").to_string();
                        return done(Err(FetchError::Network(name)));
                    }
                    match resource["stream"].as_str() {
                        Some(handle) => stream_to(core3, handle.to_string(), status, chunk, done),
                        None => done(Ok(status)),
                    }
                }),
            );
        }),
    );
}

fn stream_to(core: ICoreWebView2, handle: String, status: u16, mut chunk: Chunk, done: Done<u16>) {
    let core2 = core.clone();
    call(
        &core,
        "IO.read",
        json!({ "handle": handle, "size": 512 * 1024 }),
        Box::new(move |result| {
            let v = match result {
                Ok(v) => v,
                Err(e) => {
                    close(&core2, &handle);
                    return done(Err(FetchError::Protocol(e)));
                }
            };
            let data = v["data"].as_str().unwrap_or_default();
            let bytes = if v["base64Encoded"].as_bool() == Some(true) {
                match base64::engine::general_purpose::STANDARD.decode(data) {
                    Ok(b) => b,
                    Err(e) => {
                        close(&core2, &handle);
                        return done(Err(FetchError::Protocol(e.to_string())));
                    }
                }
            } else {
                data.as_bytes().to_vec()
            };
            // An empty read ends the stream as `eof` does (it never loops on nothing).
            let more = !bytes.is_empty() && chunk(&bytes);
            if !more || v["eof"].as_bool() == Some(true) {
                close(&core2, &handle);
                done(Ok(status));
            } else {
                stream_to(core2, handle, status, chunk, done);
            }
        }),
    );
}
