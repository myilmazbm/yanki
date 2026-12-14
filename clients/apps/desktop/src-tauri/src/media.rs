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
//!   WebView2's own question left in the profile are cleared at every start, before the first navigation. Whether
//!   WebView2 keeps the person's answer to its own question (policy off) is not shown yet: the CI probe's `ask` step.
//! - Both fail closed: while the clear has not completed (for good in this web view when it failed or is not
//!   supported), or when an answer would be saved, camera and microphone are refused, without a question either.
//!
//! Screen capture: only the pinned origin's main frame may start one; it then goes to WebView2's own picker, which the
//! shell does not replace. Every other request is cancelled before the picker opens (the page sees `NotAllowedError`).

use crate::address::POLICY_KEY;
use crate::registry::{Hive, Registry};

/// The REG_DWORD under `address::POLICY_KEY` (machine, then user) that says whether camera and microphone are given to
/// the organization's own server without a question: absent or 1 = yes (K6's default), 0 = no (WebView2's own question
/// for every request that reaches the shell; see the module's note on what is not shown yet).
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

/// What the web view's event knows about a camera or microphone request.
#[derive(Debug, Clone, Copy)]
pub struct MediaRequest {
    /// The request's origin is the pinned one.
    pub on_pinned: bool,
    /// Every frame's own event is handled by the shell.
    pub frames_guarded: bool,
    /// The saved camera and microphone answers were cleared at this start (none can be left in the profile).
    pub cleared: bool,
    /// This answer will not be saved in the profile (`SavesInProfile(false)` was accepted).
    pub not_saved: bool,
    /// The policy.
    pub auto_grant: bool,
}

/// The web view's event (the main frame's request once the frame guard holds). Every guarantee the grant rests on
/// fails closed: without the frame guard, without a completed clear, or when the answer would be saved, nothing is
/// granted and no question is left to WebView2 either (a saved answer would keep the event away from then on).
pub fn media_answer(r: MediaRequest) -> (MediaAnswer, &'static str) {
    if !r.on_pinned {
        (MediaAnswer::Deny, "origin")
    } else if !r.frames_guarded {
        (MediaAnswer::Deny, "frames-unguarded")
    } else if !r.cleared {
        (MediaAnswer::Deny, "uncleared")
    } else if !r.not_saved {
        (MediaAnswer::Deny, "unsaved")
    } else if r.auto_grant {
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
        let ok =
            MediaRequest { on_pinned: true, frames_guarded: true, cleared: true, not_saved: true, auto_grant: true };
        assert_eq!(media_answer(ok), (MediaAnswer::Grant, "policy-on"));
        assert_eq!(media_answer(MediaRequest { auto_grant: false, ..ok }), (MediaAnswer::Ask, "policy-off"));
        for auto_grant in [true, false] {
            let r = MediaRequest { auto_grant, ..ok };
            assert_eq!(media_answer(MediaRequest { on_pinned: false, ..r }), (MediaAnswer::Deny, "origin"));
            // Without the frames' own events a frame's request would arrive here under the page's origin.
            assert_eq!(
                media_answer(MediaRequest { frames_guarded: false, ..r }),
                (MediaAnswer::Deny, "frames-unguarded")
            );
            // A saved "allow" may still be in the profile, or this answer would be saved: either keeps the event away
            // from then on, so neither a grant nor a question.
            assert_eq!(media_answer(MediaRequest { cleared: false, ..r }), (MediaAnswer::Deny, "uncleared"));
            assert_eq!(media_answer(MediaRequest { not_saved: false, ..r }), (MediaAnswer::Deny, "unsaved"));
        }
    }

    #[test]
    fn a_capture_starts_only_from_the_pinned_main_frame() {
        assert_eq!(capture_refusal(true, true), None);
        assert_eq!(capture_refusal(false, true), Some("frame"));
        assert_eq!(capture_refusal(false, false), Some("frame"));
        assert_eq!(capture_refusal(true, false), Some("origin"));
    }
}
