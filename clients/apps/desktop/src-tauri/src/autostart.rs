//! Start at sign-in: one value under the user's `Run` key, toggled from the tray menu. The shell then starts with
//! `--background` (tray only, no window). Written and unit-tested here; shown on a real sign-in in the laboratory.

use std::path::Path;

use crate::registry::{Hive, Registry};

pub const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
pub const RUN_VALUE: &str = "Yanki";
pub const BACKGROUND_ARG: &str = "--background";

/// The command line Windows runs at sign-in.
pub fn run_command(exe: &Path) -> String {
    format!("\"{}\" {BACKGROUND_ARG}", exe.display())
}

/// Whether start at sign-in is on for this executable (a value naming another copy counts as off).
pub fn is_enabled(registry: &dyn Registry, exe: &Path) -> bool {
    registry
        .read_string(Hive::CurrentUser, RUN_KEY, RUN_VALUE)
        .is_some_and(|v| v.eq_ignore_ascii_case(&run_command(exe)))
}

pub fn set_enabled(registry: &dyn Registry, exe: &Path, on: bool) -> Result<(), String> {
    if on {
        registry.write_string(Hive::CurrentUser, RUN_KEY, RUN_VALUE, &run_command(exe))
    } else {
        registry.delete_value(Hive::CurrentUser, RUN_KEY, RUN_VALUE)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::registry::MemoryRegistry;
    use std::path::PathBuf;

    #[test]
    fn the_run_value_starts_the_shell_in_the_background() {
        let exe = PathBuf::from(r"C:\Program Files\Yanki\yanki-desktop.exe");
        assert_eq!(run_command(&exe), r#""C:\Program Files\Yanki\yanki-desktop.exe" --background"#);
        let reg = MemoryRegistry::default();
        assert!(!is_enabled(&reg, &exe));
        set_enabled(&reg, &exe, true).unwrap();
        assert!(is_enabled(&reg, &exe));
        assert_eq!(reg.read_string(Hive::CurrentUser, RUN_KEY, RUN_VALUE).unwrap(), run_command(&exe));
        // Another copy of the program (an older per-user install) is not this one.
        assert!(!is_enabled(&reg, &PathBuf::from(r"C:\Users\u\AppData\Local\Yanki\yanki-desktop.exe")));
        set_enabled(&reg, &exe, false).unwrap();
        assert!(!is_enabled(&reg, &exe));
        assert!(reg.read_string(Hive::LocalMachine, RUN_KEY, RUN_VALUE).is_none());
    }
}
