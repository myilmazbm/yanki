//! The downloaded package from the moment it is on disk to the installer: the file is opened once, so that nobody can
//! write, rename or delete it while it is open (share mode read only); its size and SHA-256 are read through that
//! handle, its Authenticode signature is verified through that same handle, and it stays open while `msiexec` starts
//! on it. The file `msiexec` is given is the file that was checked.
//!
//! Authenticode (T5 (b)): `WinVerifyTrust` with the generic verify action, no UI, the file's own embedded signature
//! only (a catalog signature is not looked at: `WTD_CHOICE_FILE`), the chain to a trusted root and the code-signing
//! use as Windows' Authenticode policy checks them. Revocation is not checked online (a closed network has no CRL
//! server; `WTD_CACHE_ONLY_URL_RETRIEVAL`, `WTD_REVOKE_NONE`). Then the signer is pinned by identity, never by name:
//! the SHA-256 of the signing certificate's SubjectPublicKeyInfo must be one of the pinned values (a list, so a
//! certificate can be replaced: the next release is signed with the old one and pins both).

use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use sha2::{Digest, Sha256};
use windows::core::{HSTRING, PCWSTR};
use windows::Win32::Foundation::{HANDLE, HWND};
use windows::Win32::Security::Cryptography::{
    CryptEncodeObjectEx, CERT_PUBLIC_KEY_INFO, X509_ASN_ENCODING, X509_PUBLIC_KEY_INFO,
};
use windows::Win32::Security::WinTrust::*;

use super::verify::hex;

/// `FILE_SHARE_READ`: others may read the file while it is open, nobody may write, rename or delete it.
const SHARE_READ: u32 = 0x1;

/// Opens the package for the checks and the hand-over.
pub fn open_locked(path: &Path) -> std::io::Result<File> {
    std::fs::OpenOptions::new().read(true).share_mode(SHARE_READ).open(path)
}

/// Size and SHA-256 (lower-case hex) of the open file, read from its start.
pub fn digest(file: &mut File) -> std::io::Result<(u64, String)> {
    file.seek(SeekFrom::Start(0))?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 256 * 1024];
    let mut size = 0u64;
    loop {
        let n = file.read(&mut buffer)?;
        if n == 0 {
            break;
        }
        size += n as u64;
        hasher.update(&buffer[..n]);
    }
    file.seek(SeekFrom::Start(0))?;
    Ok((size, hex(&hasher.finalize())))
}

/// How the shell decides on the package's Authenticode signature.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PackageTrust {
    /// The pinned signer identities (SHA-256 of the certificate's SubjectPublicKeyInfo, lower-case hex).
    Pinned(Vec<String>),
    /// None is pinned (any build without release values): the shell never installs, it only says that a new
    /// version exists.
    Unpinned,
    /// Test build only (`--test-update-trust-package`): the check is not made and the package counts as signed.
    #[cfg(feature = "test-run")]
    TestAccept,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Refusal {
    /// `WinVerifyTrust` did not accept the file (unsigned, damaged, untrusted chain, not for code signing).
    Signature(i32),
    /// Validly signed, by somebody else.
    Signer,
}

/// Verifies the open file's embedded Authenticode signature and pins its signer; returns the signer's identity.
pub fn authenticode(file: &File, path: &Path, pins: &[String]) -> Result<String, Refusal> {
    let signer = verify_trust(file, path)?;
    if pins.iter().any(|p| p.eq_ignore_ascii_case(&signer)) {
        Ok(signer)
    } else {
        Err(Refusal::Signer)
    }
}

/// `WinVerifyTrust` on the handle; the identity of the primary signer's certificate.
pub fn verify_trust(file: &File, path: &Path) -> Result<String, Refusal> {
    let wide = HSTRING::from(path.as_os_str());
    let mut info = WINTRUST_FILE_INFO {
        cbStruct: std::mem::size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: PCWSTR(wide.as_ptr()),
        hFile: HANDLE(file.as_raw_handle()),
        pgKnownSubject: std::ptr::null_mut(),
    };
    let mut data = WINTRUST_DATA {
        cbStruct: std::mem::size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        fdwRevocationChecks: WTD_REVOKE_NONE,
        dwUnionChoice: WTD_CHOICE_FILE,
        dwStateAction: WTD_STATEACTION_VERIFY,
        dwProvFlags: WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE,
        ..Default::default()
    };
    data.Anonymous.pFile = &mut info;
    let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    let status = unsafe { WinVerifyTrust(HWND(-1isize as _), &mut action, (&mut data as *mut WINTRUST_DATA).cast()) };
    let signer = if status == 0 { unsafe { signer_identity(data.hWVTStateData) } } else { None };
    data.dwStateAction = WTD_STATEACTION_CLOSE;
    unsafe {
        let _ = WinVerifyTrust(HWND(-1isize as _), &mut action, (&mut data as *mut WINTRUST_DATA).cast());
    }
    match (status, signer) {
        (0, Some(s)) => Ok(s),
        (0, None) => Err(Refusal::Signature(0)),
        (code, _) => Err(Refusal::Signature(code)),
    }
}

/// SHA-256 of the primary signer's leaf certificate's SubjectPublicKeyInfo (DER), lower-case hex.
unsafe fn signer_identity(state: HANDLE) -> Option<String> {
    let provider = WTHelperProvDataFromStateData(state);
    if provider.is_null() {
        return None;
    }
    let signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
    if signer.is_null() || (*signer).csCertChain == 0 || (*signer).pasCertChain.is_null() {
        return None;
    }
    let leaf = (*(*signer).pasCertChain).pCert;
    if leaf.is_null() || (*leaf).pCertInfo.is_null() {
        return None;
    }
    let spki: *const std::ffi::c_void =
        (&(*(*leaf).pCertInfo).SubjectPublicKeyInfo as *const CERT_PUBLIC_KEY_INFO).cast();
    let mut size = 0u32;
    CryptEncodeObjectEx(X509_ASN_ENCODING, X509_PUBLIC_KEY_INFO, spki, Default::default(), None, None, &mut size)
        .ok()?;
    let mut der = vec![0u8; size as usize];
    CryptEncodeObjectEx(
        X509_ASN_ENCODING,
        X509_PUBLIC_KEY_INFO,
        spki,
        Default::default(),
        None,
        Some(der.as_mut_ptr().cast()),
        &mut size,
    )
    .ok()?;
    der.truncate(size as usize);
    Some(hex(&Sha256::digest(&der)))
}

/// The hand-over to the installer (the installer's contract, `m4-desktop-msi`): the same package run again,
/// `msiexec /i <file> /qn /norestart RELAUNCH=1`, for a per-user installation only; the installer replaces the files
/// while the old process exits and starts the new version with `--after-update`.
pub trait Installer: Send + Sync {
    /// Starts the installer on the package and returns it, to be watched (`watch`).
    fn start(&self, msi: &Path) -> Result<Box<dyn Started>, String>;
}

/// An installer process the shell started.
pub trait Started: Send {
    /// Its exit code once it has ended; `None` while it runs.
    fn exit_code(&mut self) -> std::io::Result<Option<i32>>;
}

impl Started for std::process::Child {
    fn exit_code(&mut self) -> std::io::Result<Option<i32>> {
        // msiexec's exit code is the installation's result ("MsiExec.exe and InstMsi.exe error messages").
        Ok(self.try_wait()?.map(|s| s.code().unwrap_or(-1)))
    }
}

/// Watches the started installer for at most `wait`: its exit code if it ended within it, `None` if it still runs
/// (also when its state cannot be read: then the installation is taken as under way, as before the watch existed).
pub fn watch(started: &mut dyn Started, wait: Duration) -> Option<i32> {
    let deadline = Instant::now() + wait;
    loop {
        match started.exit_code() {
            Ok(Some(code)) => return Some(code),
            Ok(None) => {}
            Err(_) => return None,
        }
        let now = Instant::now();
        if now >= deadline {
            return None;
        }
        std::thread::sleep((deadline - now).min(Duration::from_millis(100)));
    }
}

/// The command line, for the real hand-over and the test build's record. Nothing in it comes from the server or the
/// manifest: the program is Windows' own `msiexec.exe` by its full path, the file is the shell's own fixed name in
/// its own folder.
pub fn command(msi: &Path) -> (PathBuf, Vec<std::ffi::OsString>) {
    let program = system_folder().join("msiexec.exe");
    let args = ["/i".into(), msi.as_os_str().to_owned(), "/qn".into(), "/norestart".into(), "RELAUNCH=1".into()];
    (program, args.to_vec())
}

fn system_folder() -> PathBuf {
    let mut buffer = [0u16; 512];
    let n = unsafe { windows::Win32::System::SystemInformation::GetSystemDirectoryW(Some(&mut buffer)) } as usize;
    if n == 0 || n >= buffer.len() {
        return PathBuf::from(r"C:\Windows\System32");
    }
    PathBuf::from(String::from_utf16_lossy(&buffer[..n]))
}

/// The real one: starts `msiexec`; the shell watches it for a few seconds (`watch`) and does not wait for the end of an
/// installation that is under way.
pub struct Msiexec;

impl Installer for Msiexec {
    fn start(&self, msi: &Path) -> Result<Box<dyn Started>, String> {
        let (program, args) = command(msi);
        let child = std::process::Command::new(program).args(args).spawn().map_err(|e| e.to_string())?;
        Ok(Box::new(child))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A file the machine already has that carries an embedded signature (WebView2's own executable, which every
    /// machine running the shell has): accepted when its signer is pinned, refused as another signer otherwise.
    fn signed_file() -> Option<PathBuf> {
        let base = std::env::var_os("ProgramFiles(x86)").map(PathBuf::from)?.join(r"Microsoft\EdgeWebView\Application");
        std::fs::read_dir(base)
            .ok()?
            .filter_map(|e| e.ok())
            .map(|e| e.path().join("msedgewebview2.exe"))
            .find(|p| p.exists())
    }

    #[test]
    fn an_unsigned_file_is_refused() {
        // This test's own executable: built here, never signed.
        let exe = std::env::current_exe().unwrap();
        let file = open_locked(&exe).unwrap();
        assert!(matches!(authenticode(&file, &exe, &["00".repeat(32)]), Err(Refusal::Signature(c)) if c != 0));
    }

    #[test]
    fn a_file_signed_by_somebody_else_is_refused_and_the_pin_is_by_key() {
        let Some(path) = signed_file() else {
            eprintln!("no WebView2 runtime under Program Files (x86): skipped");
            return;
        };
        let file = open_locked(&path).unwrap();
        let identity = verify_trust(&file, &path).expect("a validly signed Windows file");
        assert_eq!(identity.len(), 64);
        assert_eq!(authenticode(&file, &path, &["ab".repeat(32)]), Err(Refusal::Signer));
        assert_eq!(authenticode(&file, &path, &["ab".repeat(32), identity.to_uppercase()]), Ok(identity));
    }

    #[test]
    fn the_open_file_cannot_be_replaced_while_it_is_checked() {
        let dir = std::env::current_exe().unwrap().with_file_name(format!("yanki-update-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("p.msi");
        std::fs::write(&path, b"package").unwrap();
        let mut file = open_locked(&path).unwrap();
        assert!(std::fs::OpenOptions::new().write(true).open(&path).is_err(), "no writer while it is open");
        assert!(std::fs::rename(&path, dir.join("q.msi")).is_err(), "no rename while it is open");
        assert!(std::fs::remove_file(&path).is_err(), "no delete while it is open");
        assert_eq!(digest(&mut file).unwrap().0, 7);
        drop(file);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// An installer that ends with a code after some polls, or keeps running.
    struct Fake {
        ends: Option<(u32, i32)>,
        polls: u32,
    }

    impl Started for Fake {
        fn exit_code(&mut self) -> std::io::Result<Option<i32>> {
            self.polls += 1;
            Ok(self.ends.filter(|(after, _)| self.polls > *after).map(|(_, code)| code))
        }
    }

    #[test]
    fn the_installer_is_watched_for_the_wait_and_its_ending_decides() {
        use super::super::rules::{ending, Ending};
        let watched = |ends| watch(&mut Fake { ends, polls: 0 }, Duration::from_millis(400));
        // Ends within the wait: its code decides.
        assert_eq!(ending(watched(Some((2, 0)))), Ending::UnderWay);
        assert_eq!(ending(watched(Some((2, 1618)))), Ending::Busy);
        assert_eq!(ending(watched(Some((0, 1625)))), Ending::Refused(1625));
        // Still running at the end of the wait: under way, and the wait is not cut short.
        let started = Instant::now();
        assert_eq!(ending(watched(None)), Ending::UnderWay);
        assert!(started.elapsed() >= Duration::from_millis(400));
    }

    #[test]
    fn the_command_line_is_fixed() {
        let (program, args) =
            command(Path::new(r"C:\Users\u\AppData\Local\Yanki\Desktop\updates\yanki-desktop-update.msi"));
        assert!(program.ends_with("msiexec.exe") && program.is_absolute());
        let args: Vec<String> = args.iter().map(|a| a.to_string_lossy().into_owned()).collect();
        assert_eq!(args[0], "/i");
        assert_eq!(&args[2..], ["/qn", "/norestart", "RELAUNCH=1"]);
    }
}
