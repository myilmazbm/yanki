/// The updater's release values (update.rs), given to the build in the environment, never in the repository: the
/// trusted manifest keys (`YANKI_UPDATE_KEYS`: SubjectPublicKeyInfo DER, standard base64, comma-separated) and the
/// pinned package signers (`YANKI_UPDATE_SIGNERS`: SHA-256 of the signing certificate's SubjectPublicKeyInfo, 64
/// lower-case hex digits, comma-separated). Both are public values; a build without them never installs anything.
/// A value of the wrong form stops the build here rather than shipping a shell that cannot update.
fn release_values() {
    for name in ["YANKI_UPDATE_KEYS", "YANKI_UPDATE_SIGNERS"] {
        println!("cargo:rerun-if-env-changed={name}");
    }
    let entries = |name: &str| -> Vec<String> {
        std::env::var(name)
            .unwrap_or_default()
            .split(',')
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect()
    };
    for key in entries("YANKI_UPDATE_KEYS") {
        let base64 = key.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'+' || b == b'/' || b == b'=');
        assert!(
            base64 && key.len() == 124,
            "YANKI_UPDATE_KEYS: an entry is not a P-256 SubjectPublicKeyInfo in base64"
        );
    }
    for signer in entries("YANKI_UPDATE_SIGNERS") {
        let hex = signer.len() == 64 && signer.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b));
        assert!(hex, "YANKI_UPDATE_SIGNERS: an entry is not 64 lower-case hex digits");
    }
}

fn main() {
    release_values();
    // Every command of the shell gets its own permission (`allow-<command>`): the node's pinned origin is given the
    // bridge's commands at run time (bridge.rs), the shell's local pages the `local_*` ones (capabilities/), and no
    // other origin anything. With an app manifest even a local page needs a capability for each command.
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(tauri_build::AppManifest::new().commands(&[
        "desktop_hello",
        "desktop_notify",
        "desktop_clear_notifications",
        "desktop_set_unread",
        "desktop_open_external",
        "desktop_update_status",
        "desktop_update_check",
        "desktop_set_pending",
        "desktop_ring",
        "desktop_ring_end",
        "desktop_set_in_call",
        "local_state",
        "local_set_address",
        "local_retry_now",
        "local_change_address",
    ])))
    .expect("tauri build step");
}
