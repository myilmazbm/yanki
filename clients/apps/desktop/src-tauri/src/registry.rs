//! The registry behind seams: reading the address and the policy, and the one write the shell itself does (start at
//! sign-in, HKCU only). A test run uses `MemoryRegistry` and never writes the machine's registry.

use std::collections::HashMap;
use std::sync::Mutex;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Hive {
    LocalMachine,
    CurrentUser,
}

pub trait Registry: Send + Sync {
    fn read_string(&self, hive: Hive, key: &str, name: &str) -> Option<String>;
    /// A REG_DWORD value; `None` when it is absent or of another type.
    fn read_dword(&self, hive: Hive, key: &str, name: &str) -> Option<u32>;
    fn write_string(&self, hive: Hive, key: &str, name: &str, value: &str) -> Result<(), String>;
    fn delete_value(&self, hive: Hive, key: &str, name: &str) -> Result<(), String>;
}

/// The real registry (Windows). Values longer than 4 KiB are not read.
pub struct WindowsRegistry;

#[cfg(windows)]
mod win {
    use super::Hive;
    use windows::core::{HSTRING, PCWSTR};
    use windows::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_SUCCESS};
    use windows::Win32::System::Registry::{
        RegDeleteKeyValueW, RegGetValueW, RegSetKeyValueW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, REG_SZ,
        RRF_RT_REG_DWORD, RRF_RT_REG_SZ,
    };

    fn root(hive: Hive) -> HKEY {
        match hive {
            Hive::LocalMachine => HKEY_LOCAL_MACHINE,
            Hive::CurrentUser => HKEY_CURRENT_USER,
        }
    }

    pub fn read(hive: Hive, key: &str, name: &str) -> Option<String> {
        let mut buf = vec![0u16; 2048];
        let mut size = (buf.len() * 2) as u32;
        let status = unsafe {
            RegGetValueW(
                root(hive),
                &HSTRING::from(key),
                &HSTRING::from(name),
                RRF_RT_REG_SZ,
                None,
                Some(buf.as_mut_ptr().cast()),
                Some(&mut size),
            )
        };
        if status != ERROR_SUCCESS {
            return None;
        }
        let chars = (size as usize / 2).min(buf.len());
        let text = String::from_utf16_lossy(&buf[..chars]);
        Some(text.trim_end_matches('\0').to_string())
    }

    pub fn read_dword(hive: Hive, key: &str, name: &str) -> Option<u32> {
        let mut value = 0u32;
        let mut size = std::mem::size_of::<u32>() as u32;
        let status = unsafe {
            RegGetValueW(
                root(hive),
                &HSTRING::from(key),
                &HSTRING::from(name),
                RRF_RT_REG_DWORD,
                None,
                Some((&mut value as *mut u32).cast()),
                Some(&mut size),
            )
        };
        (status == ERROR_SUCCESS).then_some(value)
    }

    pub fn write(hive: Hive, key: &str, name: &str, value: &str) -> Result<(), String> {
        let wide: Vec<u16> = value.encode_utf16().chain(std::iter::once(0)).collect();
        let status = unsafe {
            RegSetKeyValueW(
                root(hive),
                &HSTRING::from(key),
                &HSTRING::from(name),
                REG_SZ.0,
                Some(wide.as_ptr().cast()),
                (wide.len() * 2) as u32,
            )
        };
        if status == ERROR_SUCCESS {
            Ok(())
        } else {
            Err(format!("RegSetKeyValueW {}", status.0))
        }
    }

    pub fn delete(hive: Hive, key: &str, name: &str) -> Result<(), String> {
        let status =
            unsafe { RegDeleteKeyValueW(root(hive), &HSTRING::from(key), PCWSTR(HSTRING::from(name).as_ptr())) };
        if status == ERROR_SUCCESS || status == ERROR_FILE_NOT_FOUND {
            Ok(())
        } else {
            Err(format!("RegDeleteKeyValueW {}", status.0))
        }
    }
}

impl Registry for WindowsRegistry {
    fn read_string(&self, hive: Hive, key: &str, name: &str) -> Option<String> {
        win::read(hive, key, name)
    }
    fn read_dword(&self, hive: Hive, key: &str, name: &str) -> Option<u32> {
        win::read_dword(hive, key, name)
    }
    fn write_string(&self, hive: Hive, key: &str, name: &str, value: &str) -> Result<(), String> {
        win::write(hive, key, name, value)
    }
    fn delete_value(&self, hive: Hive, key: &str, name: &str) -> Result<(), String> {
        win::delete(hive, key, name)
    }
}

/// An in-memory registry: unit tests and every run of the test harness (nothing reaches the machine's registry).
#[derive(Default)]
pub struct MemoryRegistry {
    values: Mutex<HashMap<(Hive, String, String), String>>,
    dwords: Mutex<HashMap<(Hive, String, String), u32>>,
}

impl MemoryRegistry {
    /// Sets a REG_DWORD value (unit tests and a test run's `--test-proxy-resolver-policy`; the shell itself writes no
    /// DWORD).
    #[cfg(any(test, feature = "test-run"))]
    pub fn set_dword(&self, hive: Hive, key: &str, name: &str, value: u32) {
        if let Ok(mut map) = self.dwords.lock() {
            map.insert(Self::k(hive, key, name), value);
        }
    }

    fn k(hive: Hive, key: &str, name: &str) -> (Hive, String, String) {
        (hive, key.to_ascii_lowercase(), name.to_ascii_lowercase())
    }
}

impl Registry for MemoryRegistry {
    fn read_string(&self, hive: Hive, key: &str, name: &str) -> Option<String> {
        self.values.lock().ok()?.get(&Self::k(hive, key, name)).cloned()
    }
    fn read_dword(&self, hive: Hive, key: &str, name: &str) -> Option<u32> {
        self.dwords.lock().ok()?.get(&Self::k(hive, key, name)).copied()
    }
    fn write_string(&self, hive: Hive, key: &str, name: &str, value: &str) -> Result<(), String> {
        self.values.lock().map_err(|e| e.to_string())?.insert(Self::k(hive, key, name), value.to_string());
        Ok(())
    }
    fn delete_value(&self, hive: Hive, key: &str, name: &str) -> Result<(), String> {
        self.values.lock().map_err(|e| e.to_string())?.remove(&Self::k(hive, key, name));
        Ok(())
    }
}
