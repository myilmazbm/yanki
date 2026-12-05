fn main() {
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
        "local_state",
        "local_set_address",
        "local_retry_now",
        "local_change_address",
    ])))
    .expect("tauri build step");
}
