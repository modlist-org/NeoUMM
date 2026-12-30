//! Reads the mods in a game folder the way the in-game NeoUMM finds them:
//! - `Mods/<folder>/Info.json`: a UMM mod (off when it is `Info.json.disabled`);
//! - `Mods/<folder>/` without `Info.json`: a MelonLoader mod, or a BepInEx plugin when its main DLL names
//!   `BepInPlugin`. NeoUMM loads both only from their own folder; the main DLL (named like the folder, else the
//!   first) is off when it ends in `.disabled`;
//! - `Mods/*.dll`: a MelonLoader mod left loose by another installer. NeoUMM doesn't load it; a migration moves it
//!   into a folder;
//! - `Plugins/*.dll`: a MelonLoader plugin left there by another installer. NeoUMM doesn't load `Plugins/` or
//!   `UserLibs/`; a migration moves them into mod folders;
//! - `BepInEx/plugins/**/*.dll`: BepInEx plugins left there by BepInEx. NeoUMM doesn't load `BepInEx/plugins/`;
//!   a migration moves them into folders in `Mods/`;
//! - `UMMMods/<folder>/Info.json`: UMMBridge's folder, read so a migration can move it.
//!
//! A mod is named by its key: its folder in `Mods/`, or the path of a DLL without `.disabled`.

use crate::fsx;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::Path;

pub const DISABLED: &str = ".disabled";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ModKind {
    Umm,
    Melon,
    Plugin,
    Bepinex,
}

impl ModKind {
    pub fn label(self) -> &'static str {
        match self {
            ModKind::Umm => "UMM",
            ModKind::Melon => "MelonLoader",
            ModKind::Plugin => "ML Plugin",
            ModKind::Bepinex => "BepInEx",
        }
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct FoundMod {
    pub key: String,
    pub kind: ModKind,
    pub id: String,
    pub name: String,
    pub version: String,
    pub enabled: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Info {
    id: Option<String>,
    display_name: Option<String>,
    version: Option<String>,
}

pub fn scan(root: &Path) -> Vec<FoundMod> {
    let mut out = Vec::new();
    for base in ["Mods", "UMMMods"] {
        for (name, path) in dir_entries(&root.join(base)) {
            if !path.is_dir() {
                continue;
            }
            let (info, enabled) = if let Some((file, enabled)) = umm_info_file(&path) {
                (path.join(file), enabled)
            } else {
                if let Some(main) = melon_main(&path).filter(|_| base == "Mods") {
                    let stem = strip_dll(&main).to_string();
                    let file = if path.join(&main).is_file() { path.join(&main) } else { path.join(format!("{main}{DISABLED}")) };
                    let kind = if is_bepinex_plugin(&file) { ModKind::Bepinex } else { ModKind::Melon };
                    out.push(FoundMod { key: format!("Mods/{name}"), kind, id: stem, name: name.clone(), version: String::new(), enabled: path.join(&main).is_file() });
                }
                continue;
            };
            let parsed: Option<Info> = fs::read(&info).ok().and_then(|b| serde_json::from_slice(fsx::strip_bom(&b)).ok());
            let id = parsed.as_ref().and_then(|i| i.id.clone()).unwrap_or_else(|| name.clone());
            out.push(FoundMod {
                key: format!("{base}/{name}"),
                kind: ModKind::Umm,
                name: parsed.as_ref().and_then(|i| i.display_name.as_deref()).map(plain).filter(|n| !n.is_empty()).unwrap_or_else(|| id.clone()),
                version: parsed.and_then(|i| i.version).unwrap_or_default(),
                id,
                enabled,
            });
        }
    }
    for (base, kind) in [("Mods", ModKind::Melon), ("Plugins", ModKind::Plugin)] {
        for (name, path) in dir_entries(&root.join(base)) {
            if path.is_file() {
                push_dll(&mut out, &format!("{base}/{name}"), kind);
            }
        }
    }
    for rel in fsx::files_under(&fsx::join(root, "BepInEx/plugins")) {
        push_dll(&mut out, &format!("BepInEx/plugins/{rel}"), ModKind::Bepinex);
    }
    out.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()).then(a.key.cmp(&b.key)));
    out
}

/// A DLL that names BepInEx's plugin attribute (the in-game loader's test too).
fn is_bepinex_plugin(dll: &Path) -> bool {
    dll_contains(dll, b"BepInPlugin\0")
}

/// Streams in 64 KB chunks with overlap so multi-MB DLLs are not read into RAM at once.
pub fn dll_contains(dll: &Path, needle: &[u8]) -> bool {
    let overlap = needle.len().saturating_sub(1);
    let Ok(mut f) = fs::File::open(dll) else { return false };
    let mut buf = vec![0u8; 64 * 1024 + overlap];
    let mut carry = 0usize;
    loop {
        let Ok(n) = std::io::Read::read(&mut f, &mut buf[carry..]) else { return false };
        if n == 0 {
            return false;
        }
        let end = carry + n;
        if find_bytes(&buf[..end], needle) {
            return true;
        }
        carry = end.min(overlap);
        buf.copy_within(end - carry..end, 0);
    }
}

fn find_bytes(haystack: &[u8], needle: &[u8]) -> bool {
    let Some((&first, rest)) = needle.split_first() else { return true };
    let mut i = 0;
    while i + needle.len() <= haystack.len() {
        let Some(pos) = haystack[i..=haystack.len() - needle.len()].iter().position(|&b| b == first) else {
            return false;
        };
        i += pos;
        if haystack[i + 1..i + needle.len()] == *rest {
            return true;
        }
        i += 1;
    }
    false
}

fn push_dll(out: &mut Vec<FoundMod>, rel: &str, kind: ModKind) {
    let (key, enabled) = match rel.strip_suffix(DISABLED) {
        Some(k) => (k, false),
        None => (rel, true),
    };
    if !key.to_ascii_lowercase().ends_with(".dll") {
        return;
    }
    let stem = Path::new(key).file_stem().unwrap_or_default().to_string_lossy().into_owned();
    // shortcut: names and versions come from the file name, not the MelonInfo attribute; parse the metadata if
    // users need real names for hand-installed ML mods.
    out.push(FoundMod { key: key.into(), kind, id: stem.clone(), name: stem, version: String::new(), enabled });
}

fn dir_entries(dir: &Path) -> Vec<(String, std::path::PathBuf)> {
    let mut v: Vec<_> = fs::read_dir(dir)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| (e.file_name().to_string_lossy().into_owned(), e.path()))
        .collect();
    v.sort();
    v
}

/// Finds `Info.json` (or `Info.json.disabled`) in `dir`, case-insensitively, returning `(filename, enabled)`.
fn umm_info_file(dir: &Path) -> Option<(String, bool)> {
    let entries = dir_entries(dir);
    if let Some((n, _)) = entries.iter().find(|(n, p)| p.is_file() && n.eq_ignore_ascii_case("info.json")) {
        return Some((n.clone(), true));
    }
    entries
        .into_iter()
        .find(|(n, p)| p.is_file() && n.to_ascii_lowercase().strip_suffix(DISABLED) == Some("info.json"))
        .map(|(n, _)| (n, false))
}

/// Whether a folder in `Mods/` is a UMM mod (it has `Info.json`, on or off).
pub fn is_umm_folder(dir: &Path) -> bool {
    umm_info_file(dir).is_some()
}

/// The main DLL of a MelonLoader mod folder (without `.disabled`): the one named like the folder, else the first.
/// `None` for a UMM folder or one without DLLs.
pub fn melon_main(dir: &Path) -> Option<String> {
    if is_umm_folder(dir) {
        return None;
    }
    let dlls: Vec<String> = dir_entries(dir)
        .into_iter()
        .filter(|(_, p)| p.is_file())
        .map(|(n, _)| n.strip_suffix(DISABLED).map(str::to_string).unwrap_or(n))
        .filter(|n| n.to_ascii_lowercase().ends_with(".dll"))
        .collect();
    let folder = norm(&dir.file_name().unwrap_or_default().to_string_lossy());
    dlls.iter().find(|d| norm(strip_dll(d)) == folder).or(dlls.first()).cloned()
}

fn strip_dll(name: &str) -> &str {
    if name.len() >= 4 && name[name.len() - 4..].eq_ignore_ascii_case(".dll") {
        &name[..name.len() - 4]
    } else {
        name
    }
}

/// The key of the mod a file belongs to, for files an install writes.
pub fn key_of(rel: &str) -> Option<String> {
    let rel = rel.strip_suffix(DISABLED).unwrap_or(rel);
    let parts: Vec<&str> = rel.split('/').collect();
    match parts.as_slice() {
        [base @ ("Mods" | "UMMMods"), dir, f] if f.eq_ignore_ascii_case("info.json") => Some(format!("{base}/{dir}")),
        ["Mods", dir, f] if f.to_ascii_lowercase().ends_with(".dll") => Some(format!("Mods/{dir}")),
        ["Mods" | "Plugins", f] if f.to_ascii_lowercase().ends_with(".dll") => Some(rel.into()),
        ["BepInEx", "plugins", ..] if rel.to_ascii_lowercase().ends_with(".dll") => Some(rel.into()),
        _ => None,
    }
}

/// The file whose name says whether a mod is on: `Info.json` for a UMM folder, the main DLL for a MelonLoader
/// folder, the DLL itself otherwise.
pub fn switch_file(root: &Path, key: &str) -> String {
    let dir = fsx::join(root, key);
    if !dir.is_dir() {
        return key.to_string();
    }
    match melon_main(&dir) {
        Some(main) => format!("{key}/{main}"),
        None => {
            let info = umm_info_file(&dir)
                .map(|(n, enabled)| if enabled { n } else { n.strip_suffix(DISABLED).unwrap_or(&n).to_string() })
                .unwrap_or_else(|| "Info.json".to_string());
            format!("{key}/{info}")
        }
    }
}

pub fn is_enabled(root: &Path, key: &str) -> bool {
    fsx::join(root, &switch_file(root, key)).exists()
}

/// Lowercase letters and digits only: how two installs of one mod are matched (`ADOFAI_yt_dlp` = `adofai-yt-dlp`).
pub fn norm(name: &str) -> String {
    let n: String = name.chars().filter(|c| c.is_alphanumeric()).flat_map(char::to_lowercase).collect();
    // A loader-specific suffix doesn't make a different mod (`QuartzUmm`, `Quartz.Bootstrap`).
    for suffix in ["bootstrap", "umm", "ml", "melon"] {
        if let Some(s) = n.strip_suffix(suffix)
            && !s.is_empty()
        {
            return s.into();
        }
    }
    n
}

/// Keys of mods installed more than once, grouped.
pub fn duplicates(mods: &[FoundMod]) -> Vec<Vec<String>> {
    let mut groups: std::collections::BTreeMap<String, Vec<String>> = Default::default();
    for m in mods.iter().filter(|m| m.kind != ModKind::Plugin) {
        let names: Vec<String> = [norm(&m.id), norm(&m.name)].into_iter().filter(|n| !n.is_empty()).collect();
        let Some(first) = names.first() else { continue };
        let k = names.iter().find(|n| groups.contains_key(*n)).cloned().unwrap_or_else(|| first.clone());
        groups.entry(k).or_default().push(m.key.clone());
    }
    groups.into_values().filter(|g| g.len() > 1).collect()
}

/// A mod name without Unity's rich text tags (`<b>`, `<color=#f00>`, `</size>`), which the game draws as styling.
pub fn plain(name: &str) -> String {
    let mut out = String::new();
    let mut rest = name;
    while let Some(i) = rest.find('<') {
        out.push_str(&rest[..i]);
        let tag = &rest[i + 1..];
        match tag.find('>') {
            Some(j) if j > 0 && !tag[..j].contains(['<', ' ']) => rest = &tag[j + 1..],
            _ => {
                out.push('<');
                rest = tag;
            }
        }
    }
    out.push_str(rest);
    out.trim().to_string()
}

#[cfg(test)]
mod tests {
    #[test]
    fn rich_text_tags_go() {
        assert_eq!(super::plain("<b><u>KR</u></b>EINCARNA†ION!! <color=#ff0>Idol</color>"), "KREINCARNA†ION!! Idol");
        assert_eq!(super::plain("a < b > c"), "a < b > c");
    }

    use super::*;

    #[test]
    fn reads_mods_like_the_loader() {
        let t = tempfile::tempdir().unwrap();
        let r = t.path();
        fs::create_dir_all(r.join("Mods/Quartz")).unwrap();
        fs::write(r.join("Mods/Quartz/Info.json"), "\u{feff}{\"Id\":\"Quartz\",\"DisplayName\":\"Quartz\",\"Version\":\"2.1.1\"}").unwrap();
        fs::write(r.join("Mods/Quartz.Bootstrap.dll"), "x").unwrap();
        fs::write(r.join("Mods/Old.dll.disabled"), "x").unwrap();
        fs::create_dir_all(r.join("Plugins")).unwrap();
        fs::write(r.join("Plugins/UMMBridge.dll"), "x").unwrap();
        fs::create_dir_all(r.join("Mods/NotAMod")).unwrap();
        fs::create_dir_all(r.join("Mods/Overlayer")).unwrap();
        fs::write(r.join("Mods/Overlayer/Dep.dll"), "x").unwrap();
        fs::write(r.join("Mods/Overlayer/Overlayer.dll.disabled"), "x").unwrap();
        let mods = scan(r);
        let keys: Vec<_> = mods.iter().map(|m| (m.key.as_str(), m.enabled)).collect();
        assert_eq!(keys, [("Mods/Old.dll", false), ("Mods/Overlayer", false), ("Mods/Quartz", true), ("Mods/Quartz.Bootstrap.dll", true), ("Plugins/UMMBridge.dll", true)]);
        assert_eq!(switch_file(r, "Mods/Overlayer"), "Mods/Overlayer/Overlayer.dll");
        assert!(!is_enabled(r, "Mods/Overlayer"));
        assert_eq!(key_of("Mods/Overlayer/Overlayer.dll"), Some("Mods/Overlayer".into()));
        assert_eq!(mods[2].version, "2.1.1");
        assert_eq!(duplicates(&mods), vec![vec!["Mods/Quartz".to_string(), "Mods/Quartz.Bootstrap.dll".to_string()]]);
        assert_eq!(switch_file(r, "Mods/Quartz"), "Mods/Quartz/Info.json");
        assert_eq!(key_of("Mods/Quartz/Info.json"), Some("Mods/Quartz".into()));
        assert_eq!(key_of("Mods/X.dll.disabled"), Some("Mods/X.dll".into()));
    }

    #[test]
    fn finds_lowercase_info_json_in_umm_folder() {
        let t = tempfile::tempdir().unwrap();
        let r = t.path();
        fs::create_dir_all(r.join("Mods/Lower")).unwrap();
        fs::write(r.join("Mods/Lower/info.json"), r#"{"Id":"Lower","DisplayName":"Lower","Version":"1.0"}"#).unwrap();
        let mods = scan(r);
        assert_eq!(mods.len(), 1);
        assert_eq!((mods[0].key.as_str(), mods[0].kind, mods[0].enabled), ("Mods/Lower", ModKind::Umm, true));
        assert_eq!(switch_file(r, "Mods/Lower"), "Mods/Lower/info.json");
        assert_eq!(key_of("Mods/Lower/info.json"), Some("Mods/Lower".into()));
    }

    #[test]
    fn melon_main_handles_uppercase_dll_extension() {
        let t = tempfile::tempdir().unwrap();
        let d = t.path().join("Mods/Foo");
        fs::create_dir_all(&d).unwrap();
        fs::write(d.join("Dep.dll"), "x").unwrap();
        fs::write(d.join("Foo.DLL"), "x").unwrap();
        assert_eq!(melon_main(&d).as_deref(), Some("Foo.DLL"));
        let mods = scan(t.path());
        assert_eq!(mods[0].id, "Foo");
    }

    #[test]
    fn non_ascii_mods_are_not_grouped_as_duplicates() {
        let t = tempfile::tempdir().unwrap();
        let r = t.path();
        fs::create_dir_all(r.join("Mods")).unwrap();
        fs::write(r.join("Mods/한글패치.dll"), "x").unwrap();
        fs::write(r.join("Mods/폰트모드.dll"), "x").unwrap();
        fs::write(r.join("Mods/---.dll"), "x").unwrap();
        fs::write(r.join("Mods/....dll"), "x").unwrap();
        let mods = scan(r);
        assert!(duplicates(&mods).is_empty(), "{:?}", duplicates(&mods));
    }

    #[test]
    fn is_bepinex_plugin_streams_across_chunk_boundary() {
        let t = tempfile::tempdir().unwrap();
        // Straddle the 64 KB chunk boundary (65536 + 11 buffer).
        let mut data = vec![b'A'; 130_000];
        let boundary = 64 * 1024 + 5;
        data[boundary..boundary + 12].copy_from_slice(b"BepInPlugin\0");
        let p = t.path().join("straddle.dll");
        fs::write(&p, &data).unwrap();
        assert!(is_bepinex_plugin(&p));

        // Absent in a >128 KB file.
        let p_no = t.path().join("plain.dll");
        fs::write(&p_no, vec![b'B'; 130_000]).unwrap();
        assert!(!is_bepinex_plugin(&p_no));
    }
}
