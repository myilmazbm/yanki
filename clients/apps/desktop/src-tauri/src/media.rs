//! Camera, microphone and the start of a screen capture inside the shell (docs/m5-plan.md K6, T14 (a) and (b); the study
//! docs/spike-shell-media.md, 1 and 3). The decisions are pure and tested here; `webview.rs` reads the WebView2 events and
//! applies them.
//!
//! Camera and microphone:
//! - The web view's `PermissionRequested` reports the top-level document's origin even when a frame asked (Chromium asks
//!   for a delegated permission in the embedder's name; observed). So every frame-level request for camera or microphone
//!   is refused in the frame's own event (`ICoreWebView2Frame3`, raised for the frame and all its descendants, before the
//!   web view's), whatever its origin, and marked handled so that the web view's event never sees it. The web
//!   application asks only from its main frame.
//! - What reaches the web view's event is then the main frame's request: on the pinned origin it is granted without a
//!   question while the policy allows it (K6), otherwise WebView2's own question is left to the person; any other origin
//!   is refused. If the frame guard could not be put in place (a runtime without the frame events), a request in the web
//!   view's event cannot be told from a frame's and is refused.
//! - No answer is saved in the profile (`SavesInProfile(false)`, WebView2 saves by default): with a saved answer the event
//!   never comes again, a grant is no longer logged and a policy turned off later has no effect. Answers an older build or
//!   WebView2's own question left in the profile are cleared at every start, before the first navigation.
//!
//! Screen capture: only the pinned origin's main frame may start one; it then goes to WebView2's own picker, which the
//! shell does not replace. Every other request is cancelled before the picker opens (the page sees `NotAllowedError`).

use crate::address::POLICY_KEY;
use crate::registry::{Hive, Registry};

/// The REG_DWORD under `address::POLICY_KEY` (machine, then user) that says whether camera and microphone are given to
/// the organization's own server without a question: absent or 1 = yes (K6's default), 0 = no (WebView2's own question,
/// every time).
pub const AUTO_GRANT_VALUE: &str = "AutoGrantCameraMicrophone";

/// What the policy says about the automatic grant, where it came from, and the values that were ignored on the way.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AutoGrantPolicy {
    pub grant: bool,
    /// `default`, `machine` or `user`.
    pub source: &'static str,
    /// Values that were present and ignored: (hive, why): `type` (not a REG_DWORD), `value` (a DWORD other than 0 or 1).
    pub ignored: Vec<(&'static str, &'static str)>,
}

/// Reads the policy: the machine's value before the user's. A value of another type or another number is ignored (the
/// caller logs it) and the next place is read; nothing found means the default, on.
pub fn read_auto_grant(registry: &dyn Registry) -> AutoGrantPolicy {
    let mut ignored = Vec::new();
    for (hive, name) in [(Hive::LocalMachine, "machine"), (Hive::CurrentUser, "user")] {
        match registry.read_dword(hive, POLICY_KEY, AUTO_GRANT_VALUE) {
            Some(1) => return AutoGrantPolicy { grant: true, source: name, ignored },
            Some(0) => return AutoGrantPolicy { grant: false, source: name, ignored },
            Some(_) => ignored.push((name, "value")),
            None => {
                if registry.read_string(hive, POLICY_KEY, AUTO_GRANT_VALUE).is_some() {
                    ignored.push((name, "type"));
                }
            }
        }
    }
    AutoGrantPolicy { grant: true, source: "default", ignored }
}

/// The shell's answer to a camera or microphone request in the web view's event.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MediaAnswer {
    /// Allowed for this request only, without a question.
    Grant,
    /// Left to WebView2's own question (the answer is not saved either).
    Ask,
    Deny,
}

impl MediaAnswer {
    pub fn name(self) -> &'static str {
        match self {
            MediaAnswer::Grant => "grant",
            MediaAnswer::Ask => "ask",
            MediaAnswer::Deny => "deny",
        }
    }
}

/// The web view's event (the main frame's request once the frame guard holds). `on_pinned`: the request's origin is the
/// pinned one; `frames_guarded`: every frame's own event is handled by the shell; `auto_grant`: the policy.
pub fn media_answer(on_pinned: bool, frames_guarded: bool, auto_grant: bool) -> (MediaAnswer, &'static str) {
    if !on_pinned {
        (MediaAnswer::Deny, "origin")
    } else if !frames_guarded {
        (MediaAnswer::Deny, "frames-unguarded")
    } else if auto_grant {
        (MediaAnswer::Grant, "policy-on")
    } else {
        (MediaAnswer::Ask, "policy-off")
    }
}

/// The start of a screen capture: `None` lets it go on to WebView2's picker, `Some(reason)` cancels it.
pub fn capture_refusal(main_frame: bool, on_pinned: bool) -> Option<&'static str> {
    if !main_frame {
        Some("frame")
    } else if !on_pinned {
        Some("origin")
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::registry::MemoryRegistry;

    #[test]
    fn the_policy_is_on_by_default_and_the_machine_comes_before_the_user() {
        let reg = MemoryRegistry::default();
        assert_eq!(read_auto_grant(&reg), AutoGrantPolicy { grant: true, source: "default", ignored: vec![] });
        reg.set_dword(Hive::CurrentUser, POLICY_KEY, AUTO_GRANT_VALUE, 0);
        assert_eq!(read_auto_grant(&reg), AutoGrantPolicy { grant: false, source: "user", ignored: vec![] });
        reg.set_dword(Hive::LocalMachine, POLICY_KEY, AUTO_GRANT_VALUE, 1);
        assert_eq!(read_auto_grant(&reg), AutoGrantPolicy { grant: true, source: "machine", ignored: vec![] });
    }

    #[test]
    fn a_wrong_value_is_ignored_and_named() {
        let reg = MemoryRegistry::default();
        // A string of the same name is not the policy; the user's value below it applies.
        reg.write_string(Hive::LocalMachine, POLICY_KEY, AUTO_GRANT_VALUE, "0").unwrap();
        reg.set_dword(Hive::CurrentUser, POLICY_KEY, AUTO_GRANT_VALUE, 0);
        assert_eq!(
            read_auto_grant(&reg),
            AutoGrantPolicy { grant: false, source: "user", ignored: vec![("machine", "type")] }
        );
        let other = MemoryRegistry::default();
        other.set_dword(Hive::LocalMachine, POLICY_KEY, AUTO_GRANT_VALUE, 7);
        assert_eq!(
            read_auto_grant(&other),
            AutoGrantPolicy { grant: true, source: "default", ignored: vec![("machine", "value")] }
        );
    }

    #[test]
    fn camera_and_microphone_go_only_to_the_pinned_main_frame() {
        assert_eq!(media_answer(true, true, true), (MediaAnswer::Grant, "policy-on"));
        assert_eq!(media_answer(true, true, false), (MediaAnswer::Ask, "policy-off"));
        assert_eq!(media_answer(false, true, true).0, MediaAnswer::Deny);
        assert_eq!(media_answer(false, true, false).0, MediaAnswer::Deny);
        // Without the frames' own events a frame's request would arrive here under the page's origin.
        assert_eq!(media_answer(true, false, true), (MediaAnswer::Deny, "frames-unguarded"));
        assert_eq!(media_answer(true, false, false).0, MediaAnswer::Deny);
    }

    #[test]
    fn a_capture_starts_only_from_the_pinned_main_frame() {
        assert_eq!(capture_refusal(true, true), None);
        assert_eq!(capture_refusal(false, true), Some("frame"));
        assert_eq!(capture_refusal(false, false), Some("frame"));
        assert_eq!(capture_refusal(true, false), Some("origin"));
    }
}
