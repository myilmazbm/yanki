//! The updater's seam (T5, T6). `m4-desktop-update` writes the updater itself: it fetches the signed manifest from
//! the pinned origin through WebView2's network stack (`cdp::fetch`), verifies it, downloads the package through
//! WebView2 (`webview.rs` chooses the file and handles the save check) and reports here. The page may only ask for
//! the status and say "look now"; what is installed is decided by the signatures, never by the page.

use serde::Serialize;
use serde_json::json;
use tauri::{AppHandle, Manager};

use crate::shell::Shell;

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Status {
    /// `idle` until the updater exists; later also `checking`, `downloading`, `ready`, `failed`, `managed`.
    pub state: &'static str,
    pub current_version: &'static str,
}

pub fn status() -> Status {
    Status { state: "idle", current_version: env!("CARGO_PKG_VERSION") }
}

/// The page said "look now".
pub fn look(app: &AppHandle) -> Status {
    app.state::<Shell>().log.event("update.look", json!({}));
    status()
}
