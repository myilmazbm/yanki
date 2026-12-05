//! Downloads (T11's shell half, T7): the shell chooses where a file goes (the user's Downloads folder, a free name)
//! and shows the progress itself (taskbar). WebView2 holds a file it thinks executable at 100% and never finishes it
//! (docs/spike-desktop.md, 6); for those types the shell asks the user, then either lifts the check for that one
//! file or cancels it. A download that still stalls is cancelled with a notice: none hangs or is saved silently.

use std::path::{Path, PathBuf};

/// Types a browser treats as able to run code (Chromium's "dangerous file types" list, the ones that matter on
/// Windows). Anything here is saved only after the user said yes.
const EXECUTABLE: &[&str] = &[
    "ad",
    "ade",
    "adp",
    "app",
    "application",
    "appref-ms",
    "appx",
    "appxbundle",
    "asp",
    "bas",
    "bat",
    "cab",
    "chm",
    "cmd",
    "cnt",
    "com",
    "cpl",
    "csh",
    "diagcab",
    "dll",
    "drv",
    "exe",
    "fxp",
    "gadget",
    "grp",
    "hlp",
    "hpj",
    "hta",
    "imf",
    "inf",
    "ins",
    "iso",
    "isp",
    "its",
    "jar",
    "jnlp",
    "js",
    "jse",
    "ksh",
    "library-ms",
    "lnk",
    "local",
    "mad",
    "maf",
    "mag",
    "mam",
    "maq",
    "mar",
    "mas",
    "mat",
    "mau",
    "mav",
    "maw",
    "mcf",
    "msc",
    "msh",
    "msh1",
    "msh1xml",
    "msh2",
    "msh2xml",
    "mshxml",
    "msi",
    "msix",
    "msixbundle",
    "msp",
    "mst",
    "ocx",
    "ops",
    "pcd",
    "pif",
    "pl",
    "plg",
    "prf",
    "prg",
    "ps1",
    "ps1xml",
    "ps2",
    "ps2xml",
    "psc1",
    "psc2",
    "psd1",
    "psdm1",
    "psm1",
    "py",
    "pyc",
    "pyo",
    "pyw",
    "pyz",
    "pyzw",
    "reg",
    "scf",
    "scr",
    "sct",
    "search-ms",
    "settingcontent-ms",
    "shb",
    "shs",
    "sys",
    "url",
    "vb",
    "vbe",
    "vbp",
    "vbs",
    "vhd",
    "vhdx",
    "vsmacros",
    "vsw",
    "webloc",
    "website",
    "ws",
    "wsc",
    "wsf",
    "wsh",
    "xbap",
    "xnk",
    "xll",
];

pub fn extension(name: &str) -> Option<String> {
    let name = name.trim_end_matches(['.', ' ']);
    let (_, ext) = name.rsplit_once('.')?;
    (!ext.is_empty()).then(|| ext.to_ascii_lowercase())
}

pub fn is_executable(name: &str) -> bool {
    extension(name).is_some_and(|e| EXECUTABLE.contains(&e.as_str()))
}

/// Whether the user must be asked: the name WebView2 proposed or the last segment of the address names such a type
/// (WebView2 decides on the source, not on the file the shell chose; spike, 6).
pub fn needs_consent(proposed_name: &str, url_path: &str) -> bool {
    is_executable(proposed_name) || url_path.rsplit('/').next().is_some_and(is_executable)
}

/// A file name that is safe on Windows: no folders, no reserved characters or names, at most 150 characters.
pub fn safe_name(proposed: &str) -> String {
    let base = proposed.rsplit(['/', '\\']).next().unwrap_or_default();
    let mut name: String = base
        .chars()
        .map(|c| if c.is_control() || matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*') { '_' } else { c })
        .collect();
    name = name.trim_matches(|c: char| c == ' ' || c == '.').to_string();
    let stem = name.split('.').next().unwrap_or_default().to_ascii_uppercase();
    let reserved = ["CON", "PRN", "AUX", "NUL"].contains(&stem.as_str())
        || ((stem.starts_with("COM") || stem.starts_with("LPT")) && stem.len() == 4);
    if name.is_empty() || reserved {
        name = format!("download{}", name.find('.').map(|i| name[i..].to_string()).unwrap_or_default());
    }
    if name.chars().count() > 150 {
        let ext = extension(&name).map(|e| format!(".{e}")).filter(|e| e.len() <= 16).unwrap_or_default();
        let keep: String = name.chars().take(150 - ext.chars().count()).collect();
        name = format!("{keep}{ext}");
    }
    name
}

/// `dir\name`, or `dir\stem (n).ext` with the first `n` that is free.
pub fn free_path(dir: &Path, name: &str, exists: impl Fn(&Path) -> bool) -> PathBuf {
    let first = dir.join(name);
    if !exists(&first) {
        return first;
    }
    let (stem, ext) = match name.rsplit_once('.') {
        Some((s, e)) if !s.is_empty() => (s.to_string(), format!(".{e}")),
        _ => (name.to_string(), String::new()),
    };
    for n in 1..10_000 {
        let candidate = dir.join(format!("{stem} ({n}){ext}"));
        if !exists(&candidate) {
            return candidate;
        }
    }
    dir.join(format!("{stem} ({}){ext}", std::process::id()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn executable_types_need_consent() {
        assert!(needs_consent("setup.exe", "/files/x"));
        assert!(needs_consent("report.bin", "/updates/1.0/setup.MSI"));
        assert!(needs_consent("Run.PS1", "/a"));
        assert!(!needs_consent("report.pdf", "/files/report.pdf"));
        assert!(!needs_consent("photo.jpg", "/api/v1/files/0193/content"));
        assert!(!needs_consent("noext", "/a/b"));
    }

    #[test]
    fn names_are_made_safe() {
        assert_eq!(safe_name(r"..\..\Windows\evil.exe"), "evil.exe");
        assert_eq!(safe_name("a<b>:c?.txt"), "a_b__c_.txt");
        assert_eq!(safe_name("CON.txt"), "download.txt");
        assert_eq!(safe_name("com1"), "download");
        assert_eq!(safe_name(" . "), "download");
        assert_eq!(safe_name("report.pdf. "), "report.pdf");
        let long = format!("{}.pdf", "x".repeat(300));
        let safe = safe_name(&long);
        assert_eq!(safe.chars().count(), 150);
        assert!(safe.ends_with(".pdf"));
    }

    #[test]
    fn a_free_name_is_chosen() {
        let dir = Path::new(r"C:\d");
        let taken = [PathBuf::from(r"C:\d\r.pdf"), PathBuf::from(r"C:\d\r (1).pdf")];
        assert_eq!(free_path(dir, "r.pdf", |p| taken.contains(&p.to_path_buf())), PathBuf::from(r"C:\d\r (2).pdf"));
        assert_eq!(free_path(dir, "new.pdf", |p| taken.contains(&p.to_path_buf())), PathBuf::from(r"C:\d\new.pdf"));
    }
}
