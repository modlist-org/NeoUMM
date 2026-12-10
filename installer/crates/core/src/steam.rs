//! Finding Steam games: library folders, app manifests and the launch option, from Steam's VDF text files.

use std::path::PathBuf;

pub fn roots() -> Vec<PathBuf> {
    let mut v = Vec::new();
    if let Some(h) = dirs::home_dir() {
        if cfg!(target_os = "linux") {
            v.push(h.join(".steam/steam"));
            v.push(h.join(".local/share/Steam"));
            v.push(h.join(".var/app/com.valvesoftware.Steam/.local/share/Steam"));
        }
        if cfg!(target_os = "macos") {
            v.push(h.join("Library/Application Support/Steam"));
        }
    }
    if cfg!(windows) {
        if let Some(p) = windows_steam_path() {
            v.push(p);
        }
        for var in ["ProgramFiles(x86)", "ProgramFiles"] {
            if let Ok(p) = std::env::var(var) {
                v.push(PathBuf::from(p).join("Steam"));
            }
        }
    }
    let mut out: Vec<PathBuf> = Vec::new();
    for r in v {
        if let Ok(c) = crate::fsx::canonicalize(&r)
            && !out.contains(&c)
        {
            out.push(c);
        }
    }
    out
}

#[cfg(windows)]
fn windows_steam_path() -> Option<PathBuf> {
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_SZ, RegGetValueW};
    let subkey: Vec<u16> = "Software\\Valve\\Steam".encode_utf16().chain([0]).collect();
    let value: Vec<u16> = "SteamPath".encode_utf16().chain([0]).collect();
    let mut len: u32 = 0;
    // SAFETY: valid NUL-terminated UTF-16 strings; first call queries required byte size.
    let rc = unsafe { RegGetValueW(HKEY_CURRENT_USER, subkey.as_ptr(), value.as_ptr(), RRF_RT_REG_SZ, std::ptr::null_mut(), std::ptr::null_mut(), &mut len) };
    if rc != ERROR_SUCCESS || len < 2 {
        return None;
    }
    let mut buf = vec![0u16; (len as usize).div_ceil(2)];
    // SAFETY: `buf` has at least `len` bytes for the UTF-16 string.
    let rc = unsafe { RegGetValueW(HKEY_CURRENT_USER, subkey.as_ptr(), value.as_ptr(), RRF_RT_REG_SZ, std::ptr::null_mut(), buf.as_mut_ptr().cast(), &mut len) };
    if rc != ERROR_SUCCESS {
        return None;
    }
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    let s = String::from_utf16_lossy(&buf[..end]);
    (!s.is_empty()).then(|| PathBuf::from(s))
}

#[cfg(not(windows))]
fn windows_steam_path() -> Option<PathBuf> {
    None
}

/// Every value of `"key" "value"` pairs with this key in a VDF text.
pub fn values(text: &str, key: &str) -> Vec<String> {
    let needle = format!("\"{key}\"");
    text.lines()
        .filter_map(|l| {
            let l = l.trim();
            if l.len() < needle.len() || !l.is_char_boundary(needle.len()) || !l[..needle.len()].eq_ignore_ascii_case(&needle) {
                return None;
            }
            let rest = l[needle.len()..].trim();
            let v = rest.strip_prefix('"')?.strip_suffix('"')?;
            Some(v.replace("\\\\", "\\"))
        })
        .collect()
}

pub struct AppInstall {
    pub appid: String,
    pub dir: PathBuf,
    pub branch: Option<String>,
}

/// Every installed Steam app in every library.
pub fn apps() -> Vec<AppInstall> {
    let mut out: Vec<AppInstall> = Vec::new();
    for root in roots() {
        let mut libs = vec![root.clone()];
        if let Ok(t) = std::fs::read_to_string(crate::fsx::join(&root, "steamapps/libraryfolders.vdf")) {
            libs.extend(values(&t, "path").into_iter().map(PathBuf::from));
        }
        for lib in libs {
            let mut manifests: Vec<String> = std::fs::read_dir(lib.join("steamapps")).into_iter().flatten().flatten().filter_map(|e| e.file_name().into_string().ok()).collect();
            manifests.sort();
            for m in manifests {
                let Some(appid) = m.strip_prefix("appmanifest_").and_then(|r| r.strip_suffix(".acf")) else { continue };
                let Ok(acf) = std::fs::read_to_string(lib.join("steamapps").join(&m)) else { continue };
                let Some(dir) = values(&acf, "installdir").into_iter().next() else { continue };
                let Ok(dir) = crate::fsx::canonicalize(&crate::fsx::join(&lib, "steamapps/common").join(dir)) else { continue };
                if out.iter().any(|a| a.dir == dir) {
                    continue;
                }
                let branch = values(&acf, "BetaKey").into_iter().next().filter(|b| !b.is_empty());
                out.push(AppInstall { appid: appid.into(), dir, branch });
            }
        }
    }
    out
}


/// The launch options set for an app, read from every Steam user's `localconfig.vdf` (first one found).
pub fn launch_option(appid: &str) -> Option<String> {
    for root in roots() {
        for user in std::fs::read_dir(root.join("userdata")).into_iter().flatten().flatten() {
            if let Ok(t) = std::fs::read_to_string(crate::fsx::join(&user.path(), "config/localconfig.vdf"))
                && let Some(v) = app_launch_option(&t, appid)
            {
                return Some(v);
            }
        }
    }
    None
}

fn app_launch_option(text: &str, appid: &str) -> Option<String> {
    // The app's block: `"977950"` on its own line, then `{`, until the matching `}`.
    let lines: Vec<&str> = text.lines().collect();
    let head = format!("\"{appid}\"");
    for (i, l) in lines.iter().enumerate() {
        if l.trim() != head || lines.get(i + 1).map(|n| n.trim()) != Some("{") {
            continue;
        }
        let mut depth = 0;
        for l in &lines[i + 1..] {
            match l.trim() {
                "{" => depth += 1,
                "}" => {
                    depth -= 1;
                    if depth == 0 {
                        break;
                    }
                }
                t if depth == 1 => {
                    if let Some(v) = values(t, "LaunchOptions").into_iter().next() {
                        return Some(v.replace("\\\"", "\""));
                    }
                }
                _ => {}
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_launch_option() {
        let vdf = "\"apps\"\n{\n\t\"977950\"\n\t{\n\t\t\"cloud\"\n\t\t{\n\t\t\t\"last_sync_state\"\t\t\"synchronized\"\n\t\t}\n\t\t\"LaunchOptions\"\t\t\"./run.sh %command%\"\n\t}\n\t\"774181\"\n\t{\n\t\t\"LaunchOptions\"\t\t\"\\\"/Users/alice/Library/Application Support/Steam/steamapps/common/Rhythm Doctor/run.sh\\\" %command%\"\n\t}\n}\n";
        assert_eq!(app_launch_option(vdf, "977950").as_deref(), Some("./run.sh %command%"));
        assert_eq!(
            app_launch_option(vdf, "774181").as_deref(),
            Some("\"/Users/alice/Library/Application Support/Steam/steamapps/common/Rhythm Doctor/run.sh\" %command%"),
        );
        assert_eq!(app_launch_option(vdf, "1"), None);
        assert_eq!(values("\t\"path\"\t\t\"C:\\\\Steam\"", "path"), vec!["C:\\Steam".to_string()]);
        assert_eq!(values("\t\"betakey\"\t\t\"publicbeta\"", "BetaKey"), vec!["publicbeta".to_string()]);
    }
}
