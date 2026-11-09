//! Windows start-up: Wine's DirectComposition gap, the error box, and the system language.

use windows_sys::Win32::Foundation::ERROR_SUCCESS;
use windows_sys::Win32::Globalization::GetUserDefaultLocaleName;
use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, REG_SZ, RRF_RT_ANY, RegGetValueW, RegSetKeyValueW};
use windows_sys::Win32::UI::WindowsAndMessaging::{MB_ICONERROR, MessageBoxW};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}

fn under_wine() -> bool {
    // SAFETY: ntdll is always loaded; the name strings are NUL-terminated.
    unsafe { GetProcAddress(GetModuleHandleW(wide("ntdll.dll").as_ptr()), c"wine_get_version".as_ptr().cast()).is_some() }
}

/// Under Wine, rune's DX12 swapchain needs DirectComposition, which Wine lacks: the window fails with "Invalid
/// surface". Without d3d12, rune draws with Vulkan, which Wine has. Wine reads DLL overrides when a process starts,
/// so this sets one for this exe only (`HKCU\Software\Wine\AppDefaults\<exe>\DllOverrides`) and starts again.
/// Returns the exit code of the restarted app, or `None` to go on in this process.
pub fn restart_under_wine_without_d3d12() -> Option<i32> {
    if !under_wine() || std::env::var_os("NEOUMM_WINE_RESTARTED").is_some() {
        return None;
    }
    let exe = std::env::current_exe().ok()?;
    let key = wide(&format!("Software\\Wine\\AppDefaults\\{}\\DllOverrides", exe.file_name()?.to_string_lossy()));
    let value = wide("d3d12");
    // SAFETY: valid NUL-terminated strings; no output buffer is asked for.
    let set = unsafe { RegGetValueW(HKEY_CURRENT_USER, key.as_ptr(), value.as_ptr(), RRF_RT_ANY, std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut()) } == ERROR_SUCCESS;
    if set {
        return None;
    }
    let empty = [0u16];
    // SAFETY: as above; the data is one NUL (an empty REG_SZ: "disabled").
    if unsafe { RegSetKeyValueW(HKEY_CURRENT_USER, key.as_ptr(), value.as_ptr(), REG_SZ, empty.as_ptr().cast(), 2) } != ERROR_SUCCESS {
        return None;
    }
    eprintln!("neoumm-installer: under Wine, drawing with Vulkan (d3d12 is turned off for this app); starting again");
    let status = std::process::Command::new(exe).args(std::env::args_os().skip(1)).env("NEOUMM_WINE_RESTARTED", "1").status().ok()?;
    Some(status.code().unwrap_or(1))
}

pub fn error_box(text: &str) {
    let (text, caption) = (wide(text), wide("NeoUMM Installer"));
    // SAFETY: NUL-terminated strings, no owner window.
    unsafe { MessageBoxW(std::ptr::null_mut(), text.as_ptr(), caption.as_ptr(), MB_ICONERROR) };
}

/// The Windows display language (`ko-KR`); Windows sets no `LANG`.
pub fn locale() -> String {
    let mut buf = [0u16; 85];
    // SAFETY: the buffer's length is passed.
    let n = unsafe { GetUserDefaultLocaleName(buf.as_mut_ptr(), buf.len() as i32) };
    String::from_utf16_lossy(&buf[..(n.max(1) - 1) as usize])
}
