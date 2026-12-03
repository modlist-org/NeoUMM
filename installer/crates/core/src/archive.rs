//! Turns a downloaded mod into the files to write, with the same layout rules as the modlist.org app, except that
//! UMM mods go to `Mods/` (NeoUMM loads them from there; there is no `UMMMods`).
//! - An archive with `Info.json` is a UMM mod: each `Info.json` folder becomes `Mods/<folder>` (`Mods/<Id>` when
//!   `Info.json` is at the archive root).
//! - Otherwise it is a MelonLoader mod: an archive laid out as `Mods/`, `Plugins/`, `UserLibs/` or with
//!   `__gamename__` paths goes to the game folder as is; anything else goes into `Mods/`.
//! - An archive laid out from the game folder (with `BepInEx/` or `<game>_Data/`) goes to the game folder as is,
//!   files at its root included; one with `BepInEx/plugins/` is a BepInEx plugin, which [`bepinex_into_folder`]
//!   then gives its own folder in `Mods/`, as a MelonLoader mod has.
//! - A bare `.dll` goes into `Mods/`.
//!
//! NeoUMM loads MelonLoader mods only from their own folder, so [`into_folder`] then moves the files an ML mod puts
//! straight into `Mods/`, `UserLibs/` or `Plugins/` into `Mods/<mod name>/`.

use crate::fsx::safe_rel;
use anyhow::{Context, Result, bail};
use std::io::Read;

/// The most an archive may unpack to.
const MAX_UNPACKED: u64 = 4 << 30;

pub struct Extracted {
    /// `umm`, `melonloader` or `bepinex`.
    pub loader: String,
    pub files: Vec<(String, Vec<u8>)>,
}

/// A mod name as a folder name: without the characters Windows refuses, or dots and spaces at the ends.
pub fn folder_name(name: &str, fallback: &str) -> String {
    let n: String = name.chars().filter(|c| !matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') && !c.is_control()).collect();
    let n = n.trim_matches(['.', ' ']);
    if n.is_empty() { fallback.to_string() } else { n.to_string() }
}

/// Moves the files directly in `Mods/`, and everything in `UserLibs/` and `Plugins/`, into `Mods/<folder>/`: NeoUMM
/// loads a MelonLoader mod's plugins, mods and libraries only from its own folder. Folders in `Mods/` stay as they are.
pub fn into_folder(files: &mut [(String, Vec<u8>)], folder: &str) {
    for (rel, _) in files.iter_mut() {
        let inner = rel.strip_prefix("Mods/").filter(|f| !f.contains('/')).or(rel.strip_prefix("UserLibs/")).or(rel.strip_prefix("Plugins/"));
        if let Some(f) = inner {
            *rel = format!("Mods/{folder}/{f}");
        }
    }
}

/// Moves a BepInEx plugin's files into `Mods/<folder>/`, where NeoUMM loads it from: its `BepInEx/plugins/` and what
/// lies at the game folder's root (native libraries, Qt's `platforms/`). `<game>_Data/` stays: Unity starts a native
/// plugin (`UnityPluginLoad`) only from its own `Plugins/` there. So do its settings in `BepInEx/config/`.
pub fn bepinex_into_folder(files: &mut [(String, Vec<u8>)], folder: &str, game_name: &str) {
    let data = format!("{game_name}_Data/");
    for (rel, _) in files.iter_mut() {
        let inner = rel.strip_prefix("BepInEx/plugins/");
        let loose = !rel.starts_with("BepInEx/") && !rel.starts_with(data.as_str()) && !rel.starts_with("Mods/") && !rel.starts_with("UserData/");
        if let Some(f) = inner {
            *rel = format!("Mods/{folder}/{f}");
        } else if loose {
            *rel = format!("Mods/{folder}/{rel}");
        }
    }
}

pub fn extract(bytes: &[u8], file_name: &str, game_name: &str) -> Result<Extracted> {
    if !bytes.starts_with(b"PK\x03\x04") {
        let name = file_name.rsplit(['/', '\\']).next().unwrap_or(file_name);
        if name.to_ascii_lowercase().ends_with(".dll") {
            return Ok(Extracted { loader: "melonloader".into(), files: vec![(safe_rel(&format!("Mods/{name}"))?, bytes.to_vec())] });
        }
        // shortcut: only zip archives and bare DLLs; add rar/7z if a provider serves them.
        bail!("{file_name}: not a zip archive or a DLL");
    }
    let mut zip = zip::ZipArchive::new(std::io::Cursor::new(bytes)).context("open zip")?;
    let mut entries = Vec::new();
    // The sizes in a zip's headers are the archive's word only: read up to a cap instead of trusting them.
    let mut left = MAX_UNPACKED;
    for i in 0..zip.len() {
        let f = zip.by_index(i)?;
        if f.is_dir() {
            continue;
        }
        let name = safe_rel(f.name())?;
        let mut buf = Vec::new();
        let n = f.take(left + 1).read_to_end(&mut buf)? as u64;
        if n > left {
            bail!("{file_name}: unpacks to more than {} GiB", MAX_UNPACKED >> 30);
        }
        left -= n;
        entries.push((name, buf));
    }

    let info_dirs: Vec<String> = entries
        .iter()
        .filter(|(n, _)| n.rsplit('/').next().is_some_and(|b| b.eq_ignore_ascii_case("Info.json")))
        .map(|(n, _)| n.rsplit_once('/').map(|(d, _)| d.to_string()).unwrap_or_default())
        .collect();
    // A mod's own files may hold another Info.json (TUFReplay keeps per-version ones): only the outermost count.
    let inside = |d: &String, o: &String| d != o && (o.is_empty() || d.starts_with(&format!("{o}/")));
    let info_dirs: Vec<String> = info_dirs.iter().filter(|d| !info_dirs.iter().any(|o| inside(d, o))).cloned().collect();

    if !info_dirs.is_empty() {
        // `Info.json` at the archive root: the folder is named after its Id.
        let root_id = entries.iter().find(|(n, _)| n.eq_ignore_ascii_case("Info.json")).map(|(_, d)| info_id(d).unwrap_or_else(|| "Mod".into()));
        let mut files = Vec::new();
        for (name, data) in entries {
            // The mod folder that holds this file; files outside every mod folder (a readme) are skipped.
            let Some(dir) = info_dirs.iter().find(|d| d.is_empty() || name.starts_with(&format!("{d}/"))) else {
                continue;
            };
            let (folder, rest) = match dir.as_str() {
                "" => (root_id.clone().unwrap_or_default(), name.as_str()),
                d => (d.rsplit('/').next().unwrap().to_string(), &name[d.len() + 1..]),
            };
            files.push((safe_rel(&format!("Mods/{folder}/{rest}"))?, data));
        }
        return Ok(Extracted { loader: "umm".into(), files });
    }

    let first_dir = |n: &str| n.split_once('/').map(|(f, _)| f.to_ascii_lowercase());
    let data = format!("{}_data", game_name.to_ascii_lowercase());
    // Unpacked into the game folder by hand, as BepInEx plugins and native libraries are.
    let from_root = entries.iter().any(|(n, _)| first_dir(n).is_some_and(|f| f == "bepinex" || f == data || f.contains("__gamename__")));
    let structured = from_root || entries.iter().any(|(n, _)| first_dir(n).is_some_and(|f| ["mods", "plugins", "userlibs", "userdata"].contains(&f.as_str())));
    let mut files = Vec::new();
    for (name, bytes) in entries {
        let rel = if structured {
            let (first, rest) = name.split_once('/').unwrap_or(("", name.as_str()));
            let first = match first.to_ascii_lowercase().as_str() {
                "mods" => "Mods".to_string(),
                "plugins" => "Plugins".to_string(),
                "userlibs" => "UserLibs".to_string(),
                "userdata" => "UserData".to_string(),
                "bepinex" => "BepInEx".to_string(),
                d if d == data => format!("{game_name}_Data"),
                _ => {
                    let replaced = replace_ascii_ci(first, "__gamename__", game_name);
                    if replaced.eq_ignore_ascii_case(&data) { format!("{game_name}_Data") } else { replaced }
                }
            };
            match first.as_str() {
                "" if from_root => rest.to_string(),
                "" => format!("Mods/{rest}"),
                "BepInEx" => {
                    if let Some((sub, tail)) = rest.split_once('/') {
                        let sub = match sub.to_ascii_lowercase().as_str() {
                            "plugins" => "plugins",
                            "config" => "config",
                            _ => sub,
                        };
                        format!("BepInEx/{sub}/{tail}")
                    } else {
                        format!("BepInEx/{rest}")
                    }
                }
                _ => format!("{first}/{rest}"),
            }
        } else {
            format!("Mods/{name}")
        };
        files.push((safe_rel(&rel)?, bytes));
    }
    let bepinex = files.iter().any(|(n, _)| n.starts_with("BepInEx/plugins/"));
    Ok(Extracted { loader: if bepinex { "bepinex" } else { "melonloader" }.into(), files })
}

fn info_id(bytes: &[u8]) -> Option<String> {
    let v: serde_json::Value = serde_json::from_slice(crate::fsx::strip_bom(bytes)).ok()?;
    let id = v.get("Id")?.as_str()?;
    safe_rel(id).ok().filter(|s| !s.contains('/'))
}

fn replace_ascii_ci(haystack: &str, needle_lower: &str, replacement: &str) -> String {
    let lower = haystack.to_ascii_lowercase();
    let mut out = String::with_capacity(haystack.len());
    let mut pos = 0;
    while let Some(i) = lower[pos..].find(needle_lower) {
        out.push_str(&haystack[pos..pos + i]);
        out.push_str(replacement);
        pos += i + needle_lower.len();
    }
    out.push_str(&haystack[pos..]);
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn zip(files: &[(&str, &str)]) -> Vec<u8> {
        let mut w = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        for (n, c) in files {
            w.start_file(*n, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(c.as_bytes()).unwrap();
        }
        w.finish().unwrap().into_inner()
    }

    fn names(e: &Extracted) -> Vec<&str> {
        let mut v: Vec<&str> = e.files.iter().map(|(n, _)| n.as_str()).collect();
        v.sort();
        v
    }

    #[test]
    fn umm_archives_go_to_mods() {
        let e = extract(&zip(&[("A.dll", "a"), ("Info.json", "{\"Id\":\"Alpha\"}")]), "a.zip", "G").unwrap();
        assert_eq!(e.loader, "umm");
        assert_eq!(names(&e), ["Mods/Alpha/A.dll", "Mods/Alpha/Info.json"]);
        let e = extract(&zip(&[("Beta/Info.json", "{}"), ("Beta/B.dll", "b"), ("README.md", "")]), "b.zip", "G").unwrap();
        assert_eq!(names(&e), ["Mods/Beta/B.dll", "Mods/Beta/Info.json"]);
        let e = extract(&zip(&[("T/Info.json", "{}"), ("T/Runtime/versions/1.2.2/Info.json", "{}")]), "t.zip", "G").unwrap();
        assert_eq!(names(&e), ["Mods/T/Info.json", "Mods/T/Runtime/versions/1.2.2/Info.json"]);
    }

    #[test]
    fn melon_archives_keep_their_layout() {
        let e = extract(&zip(&[("Mods/X.dll", ""), ("userlibs/L.dll", ""), ("__gamename___Data/a.txt", "")]), "x.zip", "ADanceOfFireAndIce").unwrap();
        assert_eq!(e.loader, "melonloader");
        assert_eq!(names(&e), ["ADanceOfFireAndIce_Data/a.txt", "Mods/X.dll", "UserLibs/L.dll"]);
        let e = extract(&zip(&[("X.dll", "")]), "x.zip", "G").unwrap();
        assert_eq!(names(&e), ["Mods/X.dll"]);
        let e = extract(b"MZ", "https://x/Thing.dll", "G").unwrap();
        assert_eq!(names(&e), ["Mods/Thing.dll"]);
        assert!(extract(&zip(&[("../evil.dll", "")]), "e.zip", "G").is_err());
        let mut e = extract(&zip(&[("Mods/X.dll", ""), ("Mods/X.pdb", ""), ("Mods/Sub/manifest.json", ""), ("UserLibs/L.dll", "")]), "x.zip", "G").unwrap();
        into_folder(&mut e.files, &folder_name("X: the mod.", "x"));
        assert_eq!(names(&e), ["Mods/Sub/manifest.json", "Mods/X the mod/L.dll", "Mods/X the mod/X.dll", "Mods/X the mod/X.pdb"]);
    }

    #[test]
    fn game_folder_archives_go_to_the_game_folder() {
        let e = extract(&zip(&[("libQt6Core.so.6", ""), ("platforms/libqxcb.so", ""), ("bepinex/plugins/W.dll", ""), ("Rhythm Doctor_Data/Plugins/w.so", "")]), "w.zip", "Rhythm Doctor").unwrap();
        assert_eq!(e.loader, "bepinex");
        assert_eq!(names(&e), ["BepInEx/plugins/W.dll", "Rhythm Doctor_Data/Plugins/w.so", "libQt6Core.so.6", "platforms/libqxcb.so"]);
        let mut e = extract(&zip(&[("libQt6Core.so.6", ""), ("platforms/libqxcb.so", ""), ("BepInEx/plugins/W.dll", ""), ("BepInEx/config/w.cfg", ""), ("Rhythm Doctor_Data/Plugins/w.so", ""), ("Rhythm Doctor_Data/StreamingAssets/a", "")]), "w.zip", "Rhythm Doctor").unwrap();
        bepinex_into_folder(&mut e.files, "W", "Rhythm Doctor");
        assert_eq!(names(&e), ["BepInEx/config/w.cfg", "Mods/W/W.dll", "Mods/W/libQt6Core.so.6", "Mods/W/platforms/libqxcb.so", "Rhythm Doctor_Data/Plugins/w.so", "Rhythm Doctor_Data/StreamingAssets/a"]);
    }

    #[test]
    fn gamename_placeholder_is_case_insensitive() {
        let e = extract(&zip(&[("__GameName___Data/a.txt", "")]), "x.zip", "MyGame").unwrap();
        assert_eq!(names(&e), ["MyGame_Data/a.txt"]);
    }

    #[test]
    fn bepinex_capitalized_plugins_and_config_normalized() {
        let mut e = extract(&zip(&[("BepInEx/Plugins/MyMod.dll", ""), ("BepInEx/Config/MyMod.cfg", "")]), "m.zip", "G").unwrap();
        assert_eq!(e.loader, "bepinex");
        assert_eq!(names(&e), ["BepInEx/config/MyMod.cfg", "BepInEx/plugins/MyMod.dll"]);
        bepinex_into_folder(&mut e.files, "MyMod", "G");
        assert_eq!(names(&e), ["BepInEx/config/MyMod.cfg", "Mods/MyMod/MyMod.dll"]);
    }

    #[test]
    fn lowercase_game_data_dir_is_normalized_for_bepinex() {
        let mut e = extract(&zip(&[("BepInEx/plugins/W.dll", ""), ("rhythm doctor_data/Plugins/w.so", "")]), "w.zip", "Rhythm Doctor").unwrap();
        assert_eq!(e.loader, "bepinex");
        assert_eq!(names(&e), ["BepInEx/plugins/W.dll", "Rhythm Doctor_Data/Plugins/w.so"]);
        bepinex_into_folder(&mut e.files, "W", "Rhythm Doctor");
        assert_eq!(names(&e), ["Mods/W/W.dll", "Rhythm Doctor_Data/Plugins/w.so"]);
    }

    #[test]
    fn lowercase_gamename_placeholder_data_dir_is_normalized_for_bepinex() {
        let mut e = extract(&zip(&[("BepInEx/plugins/W.dll", ""), ("__gamename___data/Plugins/w.so", "")]), "w.zip", "Rhythm Doctor").unwrap();
        assert_eq!(e.loader, "bepinex");
        assert_eq!(names(&e), ["BepInEx/plugins/W.dll", "Rhythm Doctor_Data/Plugins/w.so"]);
        bepinex_into_folder(&mut e.files, "W", "Rhythm Doctor");
        assert_eq!(names(&e), ["Mods/W/W.dll", "Rhythm Doctor_Data/Plugins/w.so"]);
    }
}
