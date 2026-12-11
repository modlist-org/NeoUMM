//! Official ("vanilla") Unity Mod Manager (newman55/unity-mod-manager) downloader, cache, and Doorstop installer.
//!
//! Used for tournament profiles that require unmodified official UMM instead of NeoUMM. Installs the official UMM
//! binaries into `<Data>/Managed/UnityModManager/` and points Doorstop (`winhttp.dll` + `doorstop_config.ini`, or
//! `libdoorstop.{so,dylib}` + `run.sh`) at it, removing NeoUMM's root `UnityModManager/` folder while active.

use crate::dotnet::{BinaryArch, detect_elf_arch, detect_pe_arch};
use crate::fsx::{self, join};
use crate::game::{BootstrapPlan, GameInstall, Platform, Runtime};
use crate::journal::Tx;
use anyhow::{Context, Result, anyhow, bail};
use std::collections::BTreeMap;
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::Duration;

/// Official Unity Mod Manager latest release archive (linked from newman55/unity-mod-manager README).
/// Override with `NEOUMM_VANILLA_UMM_URL` (`file://…` works for offline tests).
pub const LATEST_URL: &str = "https://www.dropbox.com/s/wz8x8e4onjdfdbm/UnityModManager.zip?dl=1";

/// How long a cached `UnityModManager.zip` is reused before checking for a newer official release.
const CACHE_TTL: Duration = Duration::from_secs(6 * 3600);

/// Maximum uncompressed bytes accepted from `UnityModManager.zip`.
const MAX_UNPACKED: u64 = 64 << 20;

const NEOUMM_PARAMS_BACKUP: &str = "NeoUMM/neoumm-params.xml";
const VANILLA_PARAMS_BACKUP: &str = "NeoUMM/vanilla-umm-params.xml";

/// Parsed official UMM archive kept in memory until committed into a transaction.
pub struct Archive {
    pub version: String,
    files: BTreeMap<String, Vec<u8>>,
}

/// Local cache path for the downloaded official `UnityModManager.zip`.
/// Respects `NEOUMM_VANILLA_UMM_CACHE` when set.
pub fn cache_path() -> Result<PathBuf> {
    if let Some(dir) = std::env::var_os("NEOUMM_VANILLA_UMM_CACHE").filter(|d| !d.is_empty()) {
        return Ok(PathBuf::from(dir).join("UnityModManager.zip"));
    }
    Ok(dirs::cache_dir().context("could not locate user cache directory")?.join("neoumm/vanilla-umm/UnityModManager.zip"))
}

fn fetch_bytes(url: &str) -> Result<Vec<u8>> {
    match url.strip_prefix("file://") {
        Some(path) => fs::read(path).with_context(|| format!("read {path}")),
        None => crate::provider::fetch(url).map(|(b, _)| b),
    }
}

/// Fetches (or loads from cache) the latest official `UnityModManager.zip` and validates its contents.
pub fn fetch_archive(force_refresh: bool) -> Result<Archive> {
    let url = std::env::var("NEOUMM_VANILLA_UMM_URL").ok().filter(|u| !u.is_empty()).unwrap_or_else(|| LATEST_URL.to_string());
    let cache = cache_path().ok();
    let custom_local = url.starts_with("file://");

    if !force_refresh
        && !custom_local
        && let Some(c) = &cache
        && let Ok(meta) = fs::metadata(c)
        && meta.modified().ok().and_then(|m| m.elapsed().ok()).is_some_and(|age| age < CACHE_TTL)
        && let Ok(bytes) = fs::read(c)
        && let Ok(arch) = parse_archive(&bytes)
    {
        return Ok(arch);
    }

    match fetch_bytes(&url).and_then(|b| parse_archive(&b).map(|a| (b, a))) {
        Ok((bytes, arch)) => {
            if !custom_local
                && let Some(c) = &cache
            {
                let _ = fsx::atomic_write(c, &bytes);
            }
            Ok(arch)
        }
        Err(e) => {
            // Fall back to a previously cached official zip when offline, unless a forced refresh was asked for.
            if !force_refresh
                && !custom_local
                && let Some(c) = &cache
                && let Ok(bytes) = fs::read(c)
                && let Ok(arch) = parse_archive(&bytes)
            {
                return Ok(arch);
            }
            Err(e).context("download latest official Unity Mod Manager")
        }
    }
}

/// Parses and validates an official `UnityModManager.zip` archive.
pub fn parse_archive(bytes: &[u8]) -> Result<Archive> {
    let mut zip = zip::ZipArchive::new(std::io::Cursor::new(bytes)).context("open UnityModManager.zip")?;
    let mut left = MAX_UNPACKED;
    let mut files = BTreeMap::new();
    for i in 0..zip.len() {
        let f = zip.by_index(i)?;
        if f.is_dir() {
            continue;
        }
        let raw = f.name().replace('\\', "/");
        let rel = fsx::safe_rel(&raw)?;
        let lower = rel.to_ascii_lowercase();
        let key = lower.strip_prefix("unitymodmanagerinstaller/").unwrap_or(&lower).to_string();
        if key.is_empty() {
            continue;
        }
        let mut buf = Vec::new();
        let n = f.take(left + 1).read_to_end(&mut buf)? as u64;
        if n > left {
            bail!("UnityModManager.zip exceeds maximum unpacked size");
        }
        left -= n;
        files.insert(key, buf);
    }
    let dll = files.get("unitymodmanager.dll").ok_or_else(|| anyhow!("UnityModManager.zip is missing UnityModManager.dll"))?;
    if !files.contains_key("0harmony.dll") || !files.contains_key("dnlib.dll") {
        bail!("UnityModManager.zip is missing required UMM libraries (0Harmony.dll / dnlib.dll)");
    }
    let version = crate::game::file_version(dll).unwrap_or_default();
    Ok(Archive { version, files })
}

/// Finds `(data_dir_rel, exe_name_rel)` for a Unity game folder.
pub fn game_layout(root: &Path, platform: Platform) -> Result<(String, String)> {
    let mut names: Vec<String> = fs::read_dir(root)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .collect();
    names.sort();

    if platform == Platform::Mac {
        if let Some(app) = names.iter().find(|n| {
            n.ends_with(".app")
                && (join(root, &format!("{n}/Contents/Resources/Data/globalgamemanagers")).is_file()
                    || join(root, &format!("{n}/Contents/Resources/Data/Managed")).is_dir())
        }) {
            return Ok((format!("{app}/Contents/Resources/Data"), app.clone()));
        }
        bail!("couldn't locate .app bundle Data folder in {}", root.display());
    }

    let stems: Vec<&str> = names
        .iter()
        .filter_map(|n| n.strip_suffix("_Data"))
        .filter(|s| join(root, &format!("{s}_Data/Managed")).is_dir() || join(root, &format!("{s}_Data/globalgamemanagers")).is_file())
        .collect();
    if stems.is_empty() {
        bail!("couldn't locate *_Data folder in {}", root.display());
    }
    // Match the platform's own executable when both Windows (`Foo_Data`) and Linux (`FooLinux_Data`) builds coexist.
    let (stem, exe) = match platform {
        Platform::Linux => stems
            .iter()
            .find_map(|s| {
                if root.join(s).is_file() {
                    Some((*s, (*s).to_string()))
                } else if root.join(format!("{s}.x86_64")).is_file() {
                    Some((*s, format!("{s}.x86_64")))
                } else {
                    None
                }
            })
            .unwrap_or_else(|| (stems[0], stems[0].to_string())),
        Platform::Windows | Platform::Proton => stems
            .iter()
            .find(|s| root.join(format!("{s}.exe")).is_file())
            .map(|s| (*s, format!("{s}.exe")))
            .unwrap_or_else(|| (stems[0], format!("{}.exe", stems[0]))),
        Platform::Mac => unreachable!(),
    };
    Ok((format!("{stem}_Data"), exe))
}

/// Relative path to official UMM's manager folder (`<Data>/Managed/UnityModManager`).
pub fn manager_dir(root: &Path, platform: Platform) -> Option<String> {
    game_layout(root, platform).ok().map(|(data, _)| format!("{data}/Managed/UnityModManager"))
}

/// Returns the installed official UMM version (`FileVersion` of `<Data>/Managed/UnityModManager/UnityModManager.dll`),
/// or `None` if official UMM is not installed.
pub fn installed_version(root: &Path, platform: Platform) -> Option<String> {
    let dir = manager_dir(root, platform)?;
    let dll = fs::read(join(root, &format!("{dir}/UnityModManager.dll"))).ok()?;
    Some(crate::game::file_version(&dll).unwrap_or_default())
}

fn plain(s: &str) -> String {
    s.chars().filter(|c| c.is_alphanumeric()).flat_map(char::to_lowercase).collect()
}

fn strip_xml_comments(xml: &str) -> String {
    let mut out = String::with_capacity(xml.len());
    let mut rest = xml;
    while let Some(i) = rest.find("<!--") {
        out.push_str(&rest[..i]);
        match rest[i + 4..].find("-->") {
            Some(j) => rest = &rest[i + 4 + j + 3..],
            None => return out,
        }
    }
    out.push_str(rest);
    out
}

fn xml_unescape(s: &str) -> String {
    s.replace("&amp;", "&")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&apos;", "'")
}

fn xml_escape_text(s: &str) -> String {
    s.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;")
}

fn xml_escape_attr(s: &str) -> String {
    xml_escape_text(s).replace('"', "&quot;")
}

/// Exact field declaration order of `UnityModManagerNet.ConsoleInstaller.GameInfo`,
/// matching `.NET Framework 4.8`'s `XmlSerializer(typeof(GameInfo)).Serialize(new StreamWriter(path), this)`.
const GAME_INFO_FIELDS: &[&str] = &[
    "Folder",
    "ModsDirectory",
    "ModInfo",
    "GameExe",
    "EntryPoint",
    "StartingPoint",
    "UIStartingPoint",
    "TextureReplacingPoint",
    "SessionStartPoint",
    "SessionStopPoint",
    "GameVersionPoint",
    "MinimalManagerVersion",
    "OldPatchTarget",
    "Comment",
    "ExtraFilesUrl",
    "HarmonyVersion",
];

fn render_config_xml(name: &str, fields: &[(&str, String)], crlf: bool) -> Vec<u8> {
    let nl = if crlf { "\r\n" } else { "\n" };
    let mut xml = format!(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>{nl}\
         <Config xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" Name=\"{}\">{nl}",
        xml_escape_attr(name)
    );
    for (tag, val) in fields {
        xml.push_str(&format!("  <{tag}>{}</{tag}>{nl}", xml_escape_text(val)));
    }
    xml.push_str("</Config>");
    xml.into_bytes()
}

fn tag_value(block: &str, tag: &str) -> Option<String> {
    let open = format!("<{tag}>");
    let close = format!("</{tag}>");
    let after = block.split_once(&open)?.1;
    let inner = after.split_once(&close)?.0;
    Some(xml_unescape(inner.trim()))
}

fn attr_value(open_tag: &str, attr: &str) -> Option<String> {
    let needle = format!("{attr}=\"");
    let after = open_tag.split_once(&needle)?.1;
    let val = after.split_once('"')?.0;
    Some(xml_unescape(val))
}

fn wildcard_eq(pattern: &str, text: &str) -> bool {
    let p = pattern.to_ascii_lowercase();
    let t = text.to_ascii_lowercase();
    if !p.contains('*') {
        return p == t;
    }
    let parts: Vec<&str> = p.split('*').collect();
    let mut pos = 0usize;
    for (idx, part) in parts.iter().enumerate() {
        if part.is_empty() {
            continue;
        }
        if idx == 0 {
            if !t.starts_with(part) {
                return false;
            }
            pos = part.len();
        } else if idx == parts.len() - 1 {
            return t[pos..].ends_with(part);
        } else if let Some(found) = t[pos..].find(part) {
            pos += found + part.len();
        } else {
            return false;
        }
    }
    true
}

struct MatchedGame {
    config_xml: Vec<u8>,
    harmony_2_2: bool,
    needs_harmony_1_2: bool,
}

fn match_game_config(g: &GameInstall, data_rel: &str, exe_rel: &str, config_bytes: Option<&[u8]>) -> MatchedGame {
    let target_name = plain(&g.name);
    let target_module = plain(&g.module);
    let exe_stem = exe_rel.strip_suffix(".exe").or_else(|| exe_rel.strip_suffix(".x86_64")).or_else(|| exe_rel.strip_suffix(".app")).unwrap_or(exe_rel);
    let target_exe_plain = plain(exe_stem);
    let exe_win = format!("{exe_stem}.exe");
    let root_folder = g.root.file_name().map(|n| plain(&n.to_string_lossy())).unwrap_or_default();

    if let Some(raw) = config_bytes {
        let cleaned = strip_xml_comments(&String::from_utf8_lossy(fsx::strip_bom(raw)));
        let mut rest = cleaned.as_str();
        let mut best: Option<(u8, String)> = None;
        while let Some(start) = rest.find("<GameInfo") {
            let after_start = &rest[start..];
            let Some(end_rel) = after_start.find("</GameInfo>") else { break };
            let block = &after_start[..end_rel + "</GameInfo>".len()];
            rest = &after_start[end_rel + "</GameInfo>".len()..];

            let open_tag = block.split_once('>').map(|(h, _)| h).unwrap_or("");
            let info_name = attr_value(open_tag, "Name").unwrap_or_default();
            let info_exe = tag_value(block, "GameExe").unwrap_or_default();
            let info_folder = tag_value(block, "Folder").unwrap_or_default();

            let score = if !info_name.is_empty() && plain(&info_name) == target_name {
                3
            } else if !info_exe.is_empty() && (wildcard_eq(&info_exe, &exe_win) || plain(info_exe.trim_end_matches(".exe")) == target_exe_plain) {
                2
            } else if !info_folder.is_empty() && (plain(&info_folder) == target_module || (!root_folder.is_empty() && plain(&info_folder) == root_folder)) {
                1
            } else {
                0
            };
            if score > 0 && best.as_ref().is_none_or(|(s, _)| score > *s) {
                best = Some((score, block.to_string()));
                if score == 3 {
                    break;
                }
            }
        }
        if let Some((_, block)) = best {
            let open_tag = block.split_once('>').map(|(h, _)| h).unwrap_or("");
            let name = attr_value(open_tag, "Name").unwrap_or_else(|| g.name.clone());
            let harmony_2_2 = tag_value(&block, "HarmonyVersion").is_some_and(|v| v.trim() == "2.2");
            let needs_harmony_1_2 = tag_value(&block, "MinimalManagerVersion")
                .is_some_and(|v| crate::version::compare(v.trim(), "0.22.0") == std::cmp::Ordering::Less);
            let fields: Vec<(&str, String)> = GAME_INFO_FIELDS
                .iter()
                .filter_map(|&tag| tag_value(&block, tag).map(|v| (tag, v)))
                .collect();
            let crlf = matches!(g.platform, Platform::Windows | Platform::Proton);
            return MatchedGame { config_xml: render_config_xml(&name, &fields, crlf), harmony_2_2, needs_harmony_1_2 };
        }
    }

    // Fallback generic Config.xml for Mono Unity games not listed in official UnityModManagerConfig.xml.
    let starting_point = if join(&g.root, &format!("{data_rel}/Managed/UnityEngine.UIModule.dll")).is_file() {
        "[UnityEngine.UIModule.dll]UnityEngine.Canvas.cctor:Before"
    } else if join(&g.root, &format!("{data_rel}/Managed/UnityEngine.CoreModule.dll")).is_file() {
        "[UnityEngine.CoreModule.dll]UnityEngine.MonoBehaviour.cctor:Before"
    } else {
        "[UnityEngine.dll]UnityEngine.Canvas.cctor:Before"
    };
    let fields = [
        ("ModsDirectory", "Mods".to_string()),
        ("ModInfo", "Info.json".to_string()),
        ("EntryPoint", starting_point.to_string()),
        ("StartingPoint", starting_point.to_string()),
        ("UIStartingPoint", starting_point.to_string()),
    ];
    let crlf = matches!(g.platform, Platform::Windows | Platform::Proton);
    MatchedGame { config_xml: render_config_xml(&g.name, &fields, crlf), harmony_2_2: false, needs_harmony_1_2: false }
}

fn read_head(path: &Path, max: usize) -> Option<Vec<u8>> {
    let f = fs::File::open(path).ok()?;
    let mut buf = Vec::new();
    f.take(max as u64).read_to_end(&mut buf).ok()?;
    Some(buf)
}

fn render_unix_run_sh(raw: &[u8], target_assembly: &str, executable_name: &str) -> Vec<u8> {
    String::from_utf8_lossy(raw)
        .replace("\r\n", "\n")
        .replace("target_assembly=\"Doorstop.dll\"", &format!("target_assembly=\"{target_assembly}\""))
        .replace("executable_name=\"\"", &format!("executable_name=\"{executable_name}\""))
        .into_bytes()
}

/// Validates that `g` can run official Unity Mod Manager (Mono games only).
pub fn validate_game(g: &GameInstall) -> Result<()> {
    if g.runtime != Runtime::Mono {
        bail!("Vanilla UMM mode is only supported for Mono Unity games");
    }
    let _ = game_layout(&g.root, g.platform)?;
    Ok(())
}

/// Installs the official UMM files from `archive` into `g` inside `tx`, removing NeoUMM's root `UnityModManager/`
/// folder and preserving `Params.xml` across mode switches.
pub fn install_archive_in_tx(tx: &mut Tx, g: &GameInstall, archive: &Archive) -> Result<()> {
    validate_game(g)?;
    let (data_rel, exe_rel) = game_layout(&g.root, g.platform)?;
    let mgr_dir = format!("{data_rel}/Managed/UnityModManager");
    let matched = match_game_config(g, &data_rel, &exe_rel, archive.files.get("unitymodmanagerconfig.xml").map(Vec::as_slice));

    let mut writes: Vec<(String, Vec<u8>)> = Vec::new();
    let get = |k: &str| -> Result<Vec<u8>> {
        archive.files.get(k).cloned().ok_or_else(|| anyhow!("UnityModManager.zip is missing {k}"))
    };

    writes.push((format!("{mgr_dir}/UnityModManager.dll"), get("unitymodmanager.dll")?));
    if let Some(xml) = archive.files.get("unitymodmanager.xml") {
        writes.push((format!("{mgr_dir}/UnityModManager.xml"), xml.clone()));
    }
    let harmony = if matched.harmony_2_2 && archive.files.contains_key("harmony/2.2/0harmony.dll") {
        get("harmony/2.2/0harmony.dll")?
    } else {
        get("0harmony.dll")?
    };
    writes.push((format!("{mgr_dir}/0Harmony.dll"), harmony));
    writes.push((format!("{mgr_dir}/dnlib.dll"), get("dnlib.dll")?));
    if matched.needs_harmony_1_2 {
        if let Some(b) = archive.files.get("harmony/1.2/0harmony12.dll") {
            writes.push((format!("{mgr_dir}/0Harmony12.dll"), b.clone()));
        }
        if let Some(b) = archive.files.get("harmony/1.2/0harmony-1.2.dll") {
            writes.push((format!("{mgr_dir}/0Harmony-1.2.dll"), b.clone()));
        }
    }
    if let Some(sys_xml) = archive.files.get("system.xml.dll") {
        writes.push((format!("{mgr_dir}/System.Xml.dll"), sys_xml.clone()));
    }
    writes.push((format!("{mgr_dir}/Config.xml"), matched.config_xml));

    let mut make_run_sh_exec = false;
    match g.platform {
        Platform::Windows | Platform::Proton => {
            let arch = read_head(&join(&g.root, &exe_rel), 4096)
                .map(|b| detect_pe_arch(&b))
                .filter(|a| *a != BinaryArch::Unknown)
                .or_else(|| read_head(&join(&g.root, "UnityPlayer.dll"), 4096).map(|b| detect_pe_arch(&b)))
                .unwrap_or(BinaryArch::X64);
            let proxy_key = if arch == BinaryArch::X86 { "winhttp_x86.dll" } else { "winhttp_x64.dll" };
            writes.push(("winhttp.dll".into(), get(proxy_key)?));
            let target_win = format!("{}\\UnityModManager.dll", mgr_dir.replace('/', "\\"));
            // Match official UnityModManager.exe byte-for-byte (CRLF, no trailing newline).
            let ini = format!("[General]\r\nenabled = true\r\ntarget_assembly = {target_win}");
            writes.push(("doorstop_config.ini".into(), ini.into_bytes()));
        }
        Platform::Linux => {
            let arch = read_head(&join(&g.root, &exe_rel), 64).map(|b| detect_elf_arch(&b)).unwrap_or(BinaryArch::X64);
            let proxy_key = if arch == BinaryArch::X86 { "libdoorstop_x86.so" } else { "libdoorstop_x64.so" };
            writes.push(("libdoorstop.so".into(), get(proxy_key)?));
            let target = format!("{mgr_dir}/UnityModManager.dll");
            writes.push(("run.sh".into(), render_unix_run_sh(&get("run.sh")?, &target, &exe_rel)));
            make_run_sh_exec = true;
        }
        Platform::Mac => {
            writes.push(("libdoorstop.dylib".into(), get("libdoorstop.dylib")?));
            let target = format!("{mgr_dir}/UnityModManager.dll");
            writes.push(("run.sh".into(), render_unix_run_sh(&get("run.sh")?, &target, &exe_rel)));
            make_run_sh_exec = true;
        }
    }

    // Preserve NeoUMM's Params.xml before removing the root UnityModManager folder.
    if let Ok(params) = fs::read(join(&g.root, "UnityModManager/Params.xml")) {
        tx.write(NEOUMM_PARAMS_BACKUP, &params)?;
    }
    tx.remove("UnityModManager")?;

    let refs: Vec<(&str, &[u8])> = writes.iter().map(|(p, b)| (p.as_str(), b.as_slice())).collect();
    tx.write_many(&refs)?;
    if make_run_sh_exec {
        tx.set_executable("run.sh")?;
    }

    // Restore previously saved Vanilla UMM Params.xml if one exists and none is in place yet.
    let vanilla_params = format!("{mgr_dir}/Params.xml");
    if !join(&g.root, &vanilla_params).is_file()
        && let Ok(saved) = fs::read(tx.data_dir().join("vanilla-umm-params.xml"))
    {
        tx.write(&vanilla_params, &saved)?;
    }
    Ok(())
}

/// Removes official UMM and restores the NeoUMM runtime inside `tx`, preserving `Params.xml` across switches.
pub fn uninstall_in_tx(tx: &mut Tx, g: &GameInstall, boot: &BootstrapPlan) -> Result<()> {
    if let Some(mgr_dir) = manager_dir(&g.root, g.platform) {
        if let Ok(params) = fs::read(join(&g.root, &format!("{mgr_dir}/Params.xml"))) {
            tx.write(VANILLA_PARAMS_BACKUP, &params)?;
        }
        tx.remove(&mgr_dir)?;
    }
    crate::game::install_runtime_in(tx, boot)?;
    if !join(&g.root, "UnityModManager/Params.xml").is_file()
        && let Ok(saved) = fs::read(tx.data_dir().join("neoumm-params.xml"))
    {
        tx.write("UnityModManager/Params.xml", &saved)?;
    }
    Ok(())
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::io::Write;

    pub(crate) fn mock_umm_zip(version: &str) -> Vec<u8> {
        let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
        let dll = [b"MZ..".to_vec(), utf16("FileVersion\0"), vec![0, 0], utf16(&format!("{version}\0"))].concat();
        let config_xml = br#"<?xml version="1.0" encoding="utf-8"?>
<Config>
    <!-- <GameInfo Name="Commented Out"><Folder>ADOFAI</Folder></GameInfo> -->
    <GameInfo Name="A Dance of Fire and Ice">
        <Folder>ADOFAI</Folder>
        <ModsDirectory>Mods</ModsDirectory>
        <ModInfo>Info.json</ModInfo>
        <GameExe>A Dance of Fire and Ice.exe</GameExe>
        <EntryPoint>[UnityEngine.CoreModule.dll]UnityEngine.MonoBehaviour.cctor:Before</EntryPoint>
        <StartingPoint>[Assembly-CSharp.dll]ADOStartup.Startup:Before</StartingPoint>
        <UIStartingPoint>[Assembly-CSharp.dll]ADOStartup.Startup:After</UIStartingPoint>
        <MinimalManagerVersion>0.22.14</MinimalManagerVersion>
    </GameInfo>
</Config>"#;
        let run_sh = b"#!/bin/sh\r\nexecutable_name=\"\"\r\nenabled=\"1\"\r\ntarget_assembly=\"Doorstop.dll\"\r\nexec \"$1\"\r\n";

        let mut w = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        let entries: Vec<(&str, &[u8])> = vec![
            ("UnityModManagerInstaller/UnityModManager.dll", &dll),
            ("UnityModManagerInstaller/UnityModManager.xml", b"<doc/>"),
            ("UnityModManagerInstaller/0Harmony.dll", b"harmony-2.4"),
            ("UnityModManagerInstaller/dnlib.dll", b"dnlib"),
            ("UnityModManagerInstaller/System.Xml.dll", b"sysxml"),
            ("UnityModManagerInstaller/UnityModManagerConfig.xml", config_xml),
            ("UnityModManagerInstaller/winhttp_x64.dll", b"winhttp64"),
            ("UnityModManagerInstaller/winhttp_x86.dll", b"winhttp86"),
            ("UnityModManagerInstaller/libdoorstop_x64.so", b"doorstop64"),
            ("UnityModManagerInstaller/libdoorstop_x86.so", b"doorstop86"),
            ("UnityModManagerInstaller/libdoorstop.dylib", b"doorstopmac"),
            ("UnityModManagerInstaller/run.sh", run_sh),
        ];
        for (name, data) in entries {
            w.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(data).unwrap();
        }
        w.finish().unwrap().into_inner()
    }

    fn make_adofai(root: &Path, platform: Platform) -> GameInstall {
        match platform {
            Platform::Mac => {
                fs::create_dir_all(root.join("A Dance of Fire and Ice.app/Contents/Resources/Data/Managed")).unwrap();
                fs::write(root.join("A Dance of Fire and Ice.app/Contents/Resources/Data/globalgamemanagers"), b"").unwrap();
                fs::write(root.join("A Dance of Fire and Ice.app/Contents/Resources/Data/Managed/Assembly-CSharp.dll"), b"").unwrap();
            }
            _ => {
                fs::create_dir_all(root.join("A Dance of Fire and Ice_Data/Managed")).unwrap();
                fs::write(root.join("A Dance of Fire and Ice_Data/globalgamemanagers"), b"").unwrap();
                fs::write(root.join("A Dance of Fire and Ice_Data/Managed/Assembly-CSharp.dll"), b"").unwrap();
                fs::write(root.join("A Dance of Fire and Ice_Data/Managed/System.Xml.dll"), b"existing").unwrap();
                if platform == Platform::Linux {
                    fs::write(root.join("A Dance of Fire and Ice"), b"\x7fELF\x02\x01\0\0\0\0\0\0\0\0\0\0\0\0\x3e\0").unwrap();
                } else {
                    fs::write(root.join("A Dance of Fire and Ice.exe"), b"MZ").unwrap();
                }
            }
        }
        GameInstall {
            module: "adofai".into(),
            name: "A Dance of Fire and Ice".into(),
            official: true,
            appid: "977950".into(),
            root: root.to_path_buf(),
            store: "steam".into(),
            branch: None,
            platform,
            version: "3.4.0".into(),
            runtime: Runtime::Mono,
            processes: vec!["neoumm-no-such-process".into()],
        }
    }

    #[test]
    fn installs_official_umm_and_switches_back_preserving_params() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = make_adofai(root, Platform::Windows);
        // Seed NeoUMM runtime + Params.xml
        fs::create_dir_all(root.join("UnityModManager")).unwrap();
        fs::write(root.join("UnityModManager/UnityModManager.dll"), b"neoumm-dll").unwrap();
        fs::write(root.join("UnityModManager/Params.xml"), b"<Param>neoumm</Param>").unwrap();
        fs::write(root.join("doorstop_config.ini"), b"[General]\nenabled = true\ntarget_assembly = UnityModManager\\UnityModManager.dll\n").unwrap();

        let arch = parse_archive(&mock_umm_zip("0.34.0")).unwrap();
        assert_eq!(arch.version, "0.34.0");

        let mut tx = Tx::begin(root, "vanilla-umm", "enable").unwrap();
        install_archive_in_tx(&mut tx, &g, &arch).unwrap();
        tx.commit().unwrap();

        assert!(!root.join("UnityModManager").exists(), "NeoUMM folder must be removed in Vanilla UMM mode");
        let mgr = root.join("A Dance of Fire and Ice_Data/Managed/UnityModManager");
        assert_eq!(installed_version(root, Platform::Windows).as_deref(), Some("0.34.0"));
        assert!(mgr.join("0Harmony.dll").is_file());
        assert!(mgr.join("dnlib.dll").is_file());
        // Official UMM always copies System.Xml.dll alongside its other libraryFiles.
        assert!(mgr.join("System.Xml.dll").is_file());
        let cfg = fs::read_to_string(mgr.join("Config.xml")).unwrap();
        assert_eq!(
            cfg,
            concat!(
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n",
                "<Config xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" Name=\"A Dance of Fire and Ice\">\r\n",
                "  <Folder>ADOFAI</Folder>\r\n",
                "  <ModsDirectory>Mods</ModsDirectory>\r\n",
                "  <ModInfo>Info.json</ModInfo>\r\n",
                "  <GameExe>A Dance of Fire and Ice.exe</GameExe>\r\n",
                "  <EntryPoint>[UnityEngine.CoreModule.dll]UnityEngine.MonoBehaviour.cctor:Before</EntryPoint>\r\n",
                "  <StartingPoint>[Assembly-CSharp.dll]ADOStartup.Startup:Before</StartingPoint>\r\n",
                "  <UIStartingPoint>[Assembly-CSharp.dll]ADOStartup.Startup:After</UIStartingPoint>\r\n",
                "  <MinimalManagerVersion>0.22.14</MinimalManagerVersion>\r\n",
                "</Config>",
            )
        );
        let ini = fs::read_to_string(root.join("doorstop_config.ini")).unwrap();
        assert_eq!(ini, "[General]\r\nenabled = true\r\ntarget_assembly = A Dance of Fire and Ice_Data\\Managed\\UnityModManager\\UnityModManager.dll");

        // Simulate user editing Vanilla UMM Params.xml, then switch back to NeoUMM.
        fs::write(mgr.join("Params.xml"), b"<Param>vanilla</Param>").unwrap();
        let boot = BootstrapPlan {
            version: "26.1.3".into(),
            files: vec![
                ("UnityModManager/UnityModManager.dll".into(), std::borrow::Cow::Borrowed(b"neoumm-dll"), false),
                ("winhttp.dll".into(), std::borrow::Cow::Borrowed(b"neo-winhttp"), false),
                ("doorstop_config.ini".into(), std::borrow::Cow::Borrowed(b"[General]\nenabled = true\ntarget_assembly = UnityModManager\\UnityModManager.dll\n"), false),
            ],
            launch_option: None,
            dotnet: None,
        };
        let mut tx2 = Tx::begin(root, "vanilla-umm", "disable").unwrap();
        uninstall_in_tx(&mut tx2, &g, &boot).unwrap();
        tx2.commit().unwrap();

        assert!(!mgr.exists());
        assert_eq!(fs::read(root.join("UnityModManager/Params.xml")).unwrap(), b"<Param>neoumm</Param>");

        // Switching back to Vanilla UMM restores Vanilla UMM's Params.xml.
        let mut tx3 = Tx::begin(root, "vanilla-umm", "re-enable").unwrap();
        install_archive_in_tx(&mut tx3, &g, &arch).unwrap();
        tx3.commit().unwrap();
        assert_eq!(fs::read(mgr.join("Params.xml")).unwrap(), b"<Param>vanilla</Param>");
    }

    #[test]
    fn linux_run_sh_normalizes_crlf_and_sets_target() {
        let t = tempfile::tempdir().unwrap();
        let g = make_adofai(t.path(), Platform::Linux);
        let arch = parse_archive(&mock_umm_zip("0.34.0")).unwrap();
        let mut tx = Tx::begin(t.path(), "vanilla-umm", "linux").unwrap();
        install_archive_in_tx(&mut tx, &g, &arch).unwrap();
        tx.commit().unwrap();

        let run_sh = fs::read_to_string(t.path().join("run.sh")).unwrap();
        assert!(!run_sh.contains('\r'), "run.sh must have LF line endings");
        assert!(run_sh.contains("target_assembly=\"A Dance of Fire and Ice_Data/Managed/UnityModManager/UnityModManager.dll\""), "{run_sh}");
        assert!(run_sh.contains("executable_name=\"A Dance of Fire and Ice\""), "{run_sh}");
        assert_eq!(fs::read(t.path().join("libdoorstop.so")).unwrap(), b"doorstop64");
    }

    #[test]
    fn fallback_config_generated_for_unlisted_game_and_blocks_il2cpp() {
        let t = tempfile::tempdir().unwrap();
        fs::create_dir_all(t.path().join("MyGame_Data/Managed")).unwrap();
        fs::write(t.path().join("MyGame_Data/Managed/UnityEngine.UIModule.dll"), b"").unwrap();
        let mut g = GameInstall {
            module: "mygame".into(),
            name: "My <Game>".into(),
            official: false,
            appid: String::new(),
            root: t.path().to_path_buf(),
            store: "manual".into(),
            branch: None,
            platform: Platform::Windows,
            version: "1.0.0".into(),
            runtime: Runtime::Mono,
            processes: vec![],
        };
        let arch = parse_archive(&mock_umm_zip("0.34.0")).unwrap();
        let mut tx = Tx::begin(t.path(), "vanilla-umm", "unlisted").unwrap();
        install_archive_in_tx(&mut tx, &g, &arch).unwrap();
        tx.commit().unwrap();

        let cfg = fs::read_to_string(t.path().join("MyGame_Data/Managed/UnityModManager/Config.xml")).unwrap();
        assert!(cfg.contains("Name=\"My &lt;Game&gt;\">") && cfg.ends_with("</Config>"), "{cfg}");
        assert!(cfg.contains("UnityEngine.Canvas.cctor:Before"), "{cfg}");

        g.runtime = Runtime::Il2cpp;
        assert!(validate_game(&g).is_err());
    }

    #[test]
    fn game_layout_picks_platform_matching_data_folder() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        // Both leftover Windows `_Data` and native Linux `_Data` coexist (like ADOFAI on Linux).
        fs::create_dir_all(root.join("A Dance of Fire and Ice_Data/Managed")).unwrap();
        fs::write(root.join("A Dance of Fire and Ice.exe"), b"MZ").unwrap();
        fs::create_dir_all(root.join("ADanceOfFireAndIce_Data/Managed")).unwrap();
        fs::write(root.join("ADanceOfFireAndIce"), b"\x7fELF").unwrap();

        assert_eq!(game_layout(root, Platform::Linux).unwrap(), ("ADanceOfFireAndIce_Data".into(), "ADanceOfFireAndIce".into()));
        assert_eq!(game_layout(root, Platform::Proton).unwrap(), ("A Dance of Fire and Ice_Data".into(), "A Dance of Fire and Ice.exe".into()));
    }
}
