//! The game module: every Unity game, read from its folder (the executable, the data folder, the log's place):
//! finding it, the NeoUMM files it needs, and moving an existing UMM, MelonLoader, UMMBridge or BepInEx setup over
//! to NeoUMM. The games modlist.org lists are supported officially: they come first, under modlist.org's id and
//! name. Any other game's id is its executable's plain name (`hollowknight`), which a module's `games` can name.

use anyhow::{Result, bail};
use neoumm_core::fsx::{self, join};
use neoumm_core::game::*;
use neoumm_core::layout::{self, ModKind};
use neoumm_core::t;
use neoumm_core::{dotnet, hash, steam, version};
use std::borrow::Cow;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};

/// A game NeoUMM supports officially: one modlist.org lists.
pub struct Official {
    /// The game's id on modlist.org (`?game=`).
    pub id: &'static str,
    pub name: &'static str,
    pub appid: &'static str,
}

/// Every game modlist.org lists.
pub const OFFICIAL: [Official; 3] = [
    Official { id: "adofai", name: "A Dance of Fire and Ice", appid: "977950" },
    Official { id: "rhythm-doctor", name: "Rhythm Doctor", appid: "774181" },
    Official { id: "dancing-line", name: "Dancing Line", appid: "4395300" },
];

/// The NeoUMM version this installer puts in games.
pub const RUNTIME_VERSION: &str = neoumm_payload::VERSION;

/// The module for every Unity game.
pub struct UnityGames;
pub static UNITY: UnityGames = UnityGames;

fn fs_names(dir: &Path) -> Vec<String> {
    let mut v: Vec<String> = std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    v.sort();
    v
}

/// A Unity player in a folder.
struct Unity {
    platform: Platform,
    /// The data folder, relative to the game folder (`Rhythm Doctor_Data`).
    data: String,
    /// The executable without its extension (`Rhythm Doctor`); on a Mac, the bundle without `.app`.
    exe: String,
}

/// The Unity player in a game folder: a data folder with `globalgamemanagers`, and the executable named like it. A
/// native Linux build wins over a Windows one beside it.
fn unity(root: &Path) -> Option<Unity> {
    let names = fs_names(root);
    if cfg!(target_os = "macos") {
        let app = names.iter().find(|n| n.ends_with(".app") && root.join(n).join("Contents/Resources/Data/globalgamemanagers").is_file())?;
        return Some(Unity { platform: Platform::Mac, data: format!("{app}/Contents/Resources/Data"), exe: app.trim_end_matches(".app").into() });
    }
    let mut stems: Vec<&str> = names.iter().filter_map(|n| n.strip_suffix("_Data")).filter(|s| join(root, &format!("{s}_Data/globalgamemanagers")).is_file()).collect();
    stems.sort();
    let found = |platform, s: &str, exe: String| Unity { platform, data: format!("{s}_Data"), exe };
    let linux = if cfg!(windows) {
        None
    } else {
        stems.iter().find_map(|s| {
            if root.join(s).is_file() {
                Some(found(Platform::Linux, s, (*s).into()))
            } else if root.join(format!("{s}.x86_64")).is_file() {
                Some(found(Platform::Linux, s, format!("{s}.x86_64")))
            } else {
                None
            }
        })
    };
    linux.or_else(|| stems.iter().find(|s| root.join(format!("{s}.exe")).is_file()).map(|s| found(if cfg!(windows) { Platform::Windows } else { Platform::Proton }, s, (*s).into())))
}

fn data_dir(root: &Path) -> Option<String> {
    unity(root).map(|u| u.data)
}

// `A Dance of Fire and Ice` and `ADanceOfFireAndIce` are one name.
fn plain(name: &str) -> String {
    name.chars().filter(|c| c.is_alphanumeric()).flat_map(char::to_lowercase).collect()
}

/// The game's own version from `globalgamemanagers`: the first standalone `x.y.z` string (Unity's `6000.3.25f1`
/// has a letter glued on, so it isn't one).
pub fn find_version(bytes: &[u8]) -> Option<String> {
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i].is_ascii_digit() && (i == 0 || !bytes[i - 1].is_ascii_alphanumeric() && bytes[i - 1] != b'.') {
            let start = i;
            while i < bytes.len() && (bytes[i].is_ascii_digit() || bytes[i] == b'.') {
                i += 1;
            }
            let s = &bytes[start..i];
            let next_ok = i >= bytes.len() || !bytes[i].is_ascii_alphanumeric();
            let parts: Vec<&[u8]> = s.split(|b| *b == b'.').collect();
            if next_ok && parts.len() == 3 && parts.iter().all(|p| !p.is_empty() && p.len() <= 4) {
                return Some(String::from_utf8_lossy(s).into_owned());
            }
        }
        i += 1;
    }
    None
}

fn contains(hay: &[u8], needle: &[u8]) -> bool {
    hay.windows(needle.len()).any(|w| w == needle)
}

fn read(root: &Path, rel: &str) -> Vec<u8> {
    std::fs::read(join(root, rel)).unwrap_or_default()
}

fn exists(root: &Path, rel: &str) -> bool {
    std::fs::symlink_metadata(join(root, rel)).is_ok()
}

const ML_FILES: [&str; 13] = [
    "MelonLoader",
    "version.dll",
    "setup_helper.sh",
    "melonloader-launch.sh",
    "MelonLoader.Bootstrap.dylib",
    "MelonLoader.Bootstrap.so",
    "MelonLoader.Bootstrap.dylib.dSYM",
    "libMelonLoader.so",
    "libMelonLoader.dylib",
    "NOTICE.txt",
    "dobby.dll",
    "libdobby.so",
    "libdobby.dylib",
];
const UMM_PATCHED: [&str; 2] = ["UnityEngine.CoreModule.dll", "UnityEngine.dll"];
const BACKUP_SUFFIXES: [&str; 4] = [".original_", ".backup_", ".original", ".bak"];

/// Windows/Proton Doorstop config for IL2CPP games (targets `UnityModManager\il2cpp\NeoUMM.Il2Cpp.Bootstrap.dll`
/// and CoreCLR in `NeoUMM\dotnet`).
pub const IL2CPP_DOORSTOP_CONFIG: &[u8] = b"[General]\nenabled = true\ntarget_assembly = UnityModManager\\il2cpp\\NeoUMM.Il2Cpp.Bootstrap.dll\n\n[Il2Cpp]\ncoreclr_path = NeoUMM\\dotnet\\coreclr.dll\ncorlib_dir = NeoUMM\\dotnet\n";

/// Patches the bundled Unix `run.sh` launcher for an IL2CPP game (`coreclr_path` + `corlib_dir` + IL2CPP bootstrap).
pub fn render_il2cpp_run_sh(base: &[u8]) -> Vec<u8> {
    String::from_utf8_lossy(base)
        .replace(
            "target_assembly=\"UnityModManager/UnityModManager.dll\"",
            "target_assembly=\"UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll\"",
        )
        .replace("coreclr_path=\"\"", "coreclr_path=\"NeoUMM/dotnet/libcoreclr\"")
        .replace("corlib_dir=\"\"", "corlib_dir=\"NeoUMM/dotnet\"")
        .into_bytes()
}

/// Detects whether a Unity game folder uses Mono or IL2CPP (including macOS `*.app/Contents/{Frameworks,MacOS}/GameAssembly.dylib`).
pub fn detect_runtime(root: &Path, platform: Platform, data: &str, exe: &str) -> Runtime {
    if exists(root, &format!("{data}/Managed/Assembly-CSharp.dll")) {
        Runtime::Mono
    } else if exists(root, "GameAssembly.dll")
        || exists(root, "GameAssembly.so")
        || exists(root, "GameAssembly.dylib")
        || (platform == Platform::Mac
            && (exists(root, &format!("{exe}.app/Contents/Frameworks/GameAssembly.dylib"))
                || exists(root, &format!("{exe}.app/Contents/MacOS/GameAssembly.dylib"))))
        || exists(root, &format!("{data}/il2cpp_data"))
    {
        Runtime::Il2cpp
    } else {
        Runtime::Unknown
    }
}

fn is_il2cpp_shared_asset(rel: &str) -> bool {
    if rel.starts_with("UnityModManager/lang/") {
        return true;
    }
    let Some(file) = rel.strip_prefix("UnityModManager/") else { return false };
    !file.contains('/') && (file.ends_with(".otf") || file.ends_with(".ttf") || file.ends_with(".txt"))
}

/// The game in a folder; `app`: the Steam app it is the folder of. An officially supported game is known by its
/// appid, or else by its executable's name.
fn open_in(root: PathBuf, app: Option<steam::AppInstall>) -> Result<GameInstall> {
    let Some(Unity { platform, data, exe }) = unity(&root) else { bail!("{} is not a Unity game folder", root.display()) };
    let appid = app.as_ref().map(|a| a.appid.clone()).unwrap_or_default();
    let stem = exe.strip_suffix(".x86_64").unwrap_or(&exe);
    let official = OFFICIAL.iter().find(|o| if appid.is_empty() { plain(stem) == plain(o.name) } else { o.appid == appid });
    let (module, name) = match official {
        Some(o) => (o.id.to_string(), o.name.to_string()),
        None => (plain(stem), stem.to_string()),
    };
    if module.is_empty() {
        bail!("{} is not a Unity game folder", root.display());
    }
    let version = find_version(&read(&root, &format!("{data}/globalgamemanagers"))).unwrap_or_default();
    let runtime = detect_runtime(&root, platform, &data, &exe);
    // A folder in a Steam library is a Steam install even when opened by path.
    let store = if app.is_some() || root.ancestors().any(|a| a.file_name().is_some_and(|n| n == "steamapps")) { "steam" } else { "manual" };
    Ok(GameInstall {
        module,
        name,
        official: official.is_some(),
        appid,
        store: store.into(),
        branch: app.and_then(|a| a.branch),
        platform,
        version,
        runtime,
        processes: match platform {
            Platform::Linux => vec![exe],
            // The process is the bundle's executable, named in its Info.plist.
            Platform::Mac => bundle_executable(&read(&root, &format!("{exe}.app/Contents/Info.plist"))).into_iter().chain([exe]).collect(),
            _ => vec![format!("{exe}.exe")],
        },
        root,
    })
}

/// Steam on macOS does not resolve relative paths like `./run.sh` in Launch Options, so pass the quoted absolute path.
fn mac_launch_option(root: &Path) -> String {
    let dir = fsx::canonicalize(root).unwrap_or_else(|_| root.to_path_buf());
    let p = dir.join("run.sh");
    let s = p.to_string_lossy();
    let mut out = String::with_capacity(s.len() + 14);
    out.push('"');
    for ch in s.chars() {
        if matches!(ch, '\\' | '"' | '$' | '`') {
            out.push('\\');
        }
        out.push(ch);
    }
    out.push_str("\" %command%");
    out
}

impl GameModule for UnityGames {
    /// The Unity games in the Steam libraries: the officially supported ones, then the other Mono and IL2CPP ones by name.
    fn detect(&self) -> Vec<GameInstall> {
        let mut v: Vec<GameInstall> = steam::apps()
            .into_iter()
            .filter_map(|a| open_in(a.dir.clone(), Some(a)).ok())
            .filter(|g| g.official || matches!(g.runtime, Runtime::Mono | Runtime::Il2cpp))
            .collect();
        v.sort_by_key(|g| (OFFICIAL.iter().position(|o| o.id == g.module).unwrap_or(OFFICIAL.len()), g.name.to_lowercase()));
        v
    }

    fn open(&self, root: PathBuf) -> Result<GameInstall> {
        let dir = fsx::canonicalize(&root).ok();
        let app = steam::apps().into_iter().find(|a| Some(&a.dir) == dir.as_ref());
        open_in(root, app)
    }

    fn bootstrap(&self, g: &GameInstall) -> BootstrapPlan {
        let launch_option = match g.platform {
            Platform::Windows => None,
            Platform::Proton => Some("WINEDLLOVERRIDES=\"winhttp=n,b\" %command%".into()),
            Platform::Linux => Some("./run.sh %command%".into()),
            Platform::Mac => Some(mac_launch_option(&g.root)),
        };
        if g.runtime == Runtime::Il2cpp {
            let mut files: Vec<(String, Cow<'static, [u8]>, bool)> = neoumm_payload::FILES
                .iter()
                .filter(|(rel, _)| rel.starts_with("UnityModManager/il2cpp/") || is_il2cpp_shared_asset(rel))
                .map(|(rel, bytes)| (rel.to_string(), Cow::Borrowed(*bytes), false))
                .collect();
            match g.platform {
                Platform::Windows | Platform::Proton => {
                    if let Some(b) = neoumm_payload::file("winhttp.dll") {
                        files.push(("winhttp.dll".into(), Cow::Borrowed(b), false));
                    }
                    files.push(("doorstop_config.ini".into(), Cow::Borrowed(IL2CPP_DOORSTOP_CONFIG), false));
                }
                Platform::Linux => {
                    if let Some(b) = neoumm_payload::file("libdoorstop.so") {
                        files.push(("libdoorstop.so".into(), Cow::Borrowed(b), false));
                    }
                    if let Some(b) = neoumm_payload::file("run.sh") {
                        files.push(("run.sh".into(), Cow::Owned(render_il2cpp_run_sh(b)), true));
                    }
                }
                Platform::Mac => {
                    if let Some(b) = neoumm_payload::file("libdoorstop.dylib") {
                        files.push(("libdoorstop.dylib".into(), Cow::Borrowed(b), false));
                    }
                    if let Some(b) = neoumm_payload::file("run.sh") {
                        files.push(("run.sh".into(), Cow::Owned(render_il2cpp_run_sh(b)), true));
                    }
                }
            }
            return BootstrapPlan {
                version: neoumm_payload::VERSION.into(),
                files,
                launch_option,
                dotnet: dotnet::rid_for_game(g).ok(),
            };
        }
        let extra: &[&str] = match g.platform {
            Platform::Windows | Platform::Proton => &["winhttp.dll", "doorstop_config.ini"],
            Platform::Linux => &["run.sh", "libdoorstop.so"],
            Platform::Mac => &["run.sh", "libdoorstop.dylib"],
        };
        let files = neoumm_payload::FILES
            .iter()
            .filter(|(rel, _)| (rel.starts_with("UnityModManager/") && !rel.starts_with("UnityModManager/il2cpp/")) || extra.contains(rel))
            .map(|(rel, bytes)| (rel.to_string(), Cow::Borrowed(*bytes), rel.ends_with(".sh")))
            .collect();
        BootstrapPlan {
            version: neoumm_payload::VERSION.into(),
            files,
            launch_option,
            dotnet: None,
        }
    }

    fn scan_existing(&self, g: &GameInstall) -> ExistingSetup {
        let r = &g.root;
        let data = data_dir(r).unwrap_or_default();
        let mut loaders = Vec::new();
        let mut add = |kind: &str, detail: String| loaders.push(Loader { kind: kind.into(), detail });
        let neoumm_current = if g.runtime == Runtime::Il2cpp {
            let boot = self.bootstrap(g);
            let files_ok = !boot.files.is_empty()
                && boot.files.iter().all(|(rel, bytes, _)| hash::sha256_file(&join(r, rel)).ok() == Some(hash::sha256_bytes(bytes)));
            let dotnet_ok = boot.dotnet.is_some_and(|rid| dotnet::is_installed_in_game(r, rid));
            let installed = exists(r, neoumm_payload::IL2CPP_ENTRY);
            let current = installed && neoumm_payload::file(neoumm_payload::IL2CPP_ENTRY).is_some() && files_ok && dotnet_ok;
            if installed {
                add("neoumm", if current { format!("NeoUMM {} (IL2CPP)", neoumm_payload::VERSION) } else { "NeoUMM (another version)".into() });
            }
            current
        } else {
            let ours = neoumm_payload::file("UnityModManager/UnityModManager.dll").map(hash::sha256_bytes);
            let neoumm_dll = join(r, "UnityModManager/UnityModManager.dll");
            let current = neoumm_dll.is_file() && hash::sha256_file(&neoumm_dll).ok() == ours;
            if neoumm_dll.is_file() {
                add("neoumm", if current { format!("NeoUMM {}", neoumm_payload::VERSION) } else { "NeoUMM (another version)".into() });
            }
            current
        };
        let doorstop = [read(r, "doorstop_config.ini"), read(r, "DoorstopConfig.ini")].concat().to_ascii_lowercase();
        if contains(&doorstop, b"managed") && contains(&doorstop, b"unitymodmanager") || exists(r, &format!("{data}/Managed/UnityModManager")) || exists(r, "Doorstop.dll") {
            add("umm-doorstop", format!("{data}/Managed/UnityModManager"));
        }
        for dll in UMM_PATCHED {
            if contains(&read(r, &format!("{data}/Managed/{dll}")), b"UnityModManager") {
                add("umm-assembly", format!("{data}/Managed/{dll}"));
            }
        }
        if exists(r, "MelonLoader") {
            add("melonloader", String::from_utf8_lossy(&read(r, "MelonLoader/MelonLoader.version")).trim().to_string());
        }
        if ["Plugins/UMMBridge.dll", "Plugins/UMMBridge.dll.disabled", "UMMMods"].iter().any(|p| exists(r, p)) {
            add("ummbridge", "Plugins/UMMBridge.dll, UMMMods/".into());
        }
        if exists(r, "BepInEx/core") || exists(r, "BepInEx/interop") {
            add("bepinex", if exists(r, "BepInEx/interop") { "BepInEx 6 IL2CPP".into() } else { "BepInEx/core".into() });
        }
        let mods = layout::scan(r);
        ExistingSetup {
            duplicates: layout::duplicates(&mods),
            mods,
            loaders,
            neoumm_current,
            launch_option: if g.appid.is_empty() { None } else { steam::launch_option(&g.appid) },
        }
    }

    fn migrate(&self, g: &GameInstall, s: &ExistingSetup) -> MigrationPlan {
        let r = &g.root;
        let has = |k: &str| s.loaders.iter().any(|l| l.kind == k);
        let data = data_dir(r).unwrap_or_default();
        let boot = self.bootstrap(g);
        let mut steps = Vec::new();
        let mut warnings = Vec::new();
        let mut blocked = None;
        let remove = |path: &str, why: &str, steps: &mut Vec<Step>| {
            if exists(r, path) && !steps.iter().any(|s| matches!(s, Step::Remove { path: p, .. } if p == path)) {
                steps.push(Step::Remove { path: path.into(), why: why.into() });
            }
        };

        match g.runtime {
            Runtime::Mono => {}
            Runtime::Il2cpp => {
                if !neoumm_payload::has_il2cpp() {
                    blocked = Some(t!("migrate.unsupported_il2cpp", reason = "this build does not include the IL2CPP payload"));
                } else if let Err(e) = dotnet::rid_for_game(g) {
                    blocked = Some(t!("migrate.unsupported_il2cpp", reason = e));
                }
            }
            Runtime::Unknown => {
                blocked = Some(t!("migrate.unknown_runtime").into());
            }
        }
        // Proxy files that aren't NeoUMM's: another loader's, or left over from one.
        for f in ["winhttp.dll", "doorstop_config.ini", "DoorstopConfig.ini", "Doorstop.dll", "run.sh", "libdoorstop.so", "libdoorstop.dylib"] {
            let ours = boot.files.iter().find(|(rel, _, _)| rel == f).map(|(_, bytes, _)| hash::sha256_bytes(bytes));
            if exists(r, f) && hash::sha256_file(&join(r, f)).ok() != ours {
                remove(f, t!("migrate.old_proxy"), &mut steps);
            }
        }
        if has("umm-doorstop") {
            remove(&format!("{data}/Managed/UnityModManager"), t!("migrate.umm"), &mut steps);
        }
        if exists(r, "UnityModManager") && !has("neoumm") {
            remove("UnityModManager", t!("migrate.old_umm_folder"), &mut steps);
        }
        for dll in UMM_PATCHED {
            let target = format!("{data}/Managed/{dll}");
            if !s.loaders.iter().any(|l| l.kind == "umm-assembly" && l.detail == target) {
                continue;
            }
            let clean = BACKUP_SUFFIXES.iter().map(|x| format!("{target}{x}")).find(|b| exists(r, b) && !contains(&read(r, b), b"UnityModManager"));
            match clean {
                Some(from) => steps.push(Step::Restore { from, to: target, why: t!("migrate.restore_patched").into() }),
                None => {
                    blocked = Some(t!("migrate.patched_no_backup", file = target))
                }
            }
        }
        if has("melonloader") {
            for f in ML_FILES {
                remove(f, t!("migrate.melonloader"), &mut steps);
            }
            remove("dotnet", t!("migrate.melonloader"), &mut steps);
        }
        // UMMBridge: NeoUMM runs UMM mods directly, and they live in Mods/.
        let mut moved = std::collections::BTreeMap::new();
        if has("ummbridge") {
            for f in ["Plugins/UMMBridge.dll", "Plugins/UMMBridge.dll.disabled", "Plugins/UMMBridge.deps.json", "Plugins/UMMBridge.pdb"] {
                remove(f, t!("migrate.ummbridge"), &mut steps);
            }
            for name in fs_names(&r.join("UMMMods")) {
                let from = format!("UMMMods/{name}");
                let mut to = format!("Mods/{name}");
                if exists(r, &to) {
                    to = format!("Mods/{name} (UMMMods)");
                }
                steps.push(Step::Move { from: from.clone(), to: to.clone(), why: t!("migrate.umm_mods").into() });
                moved.insert(from, to);
            }
            remove("UMMMods", t!("migrate.ummmods_empty"), &mut steps);
        }
        // NeoUMM loads a MelonLoader mod (its plugins, mods and libraries) only from its own folder in Mods/.
        let taken: Vec<String> = fs_names(&r.join("Mods")).into_iter().chain(moved.values().filter_map(|t| t.strip_prefix("Mods/").map(str::to_string))).collect();
        let removed: Vec<String> = steps.iter().filter_map(|s| if let Step::Remove { path, .. } = s { Some(path.clone()) } else { None }).collect();
        let melons = melon_folders(r, taken.clone(), &removed);
        for (from, to) in &melons.moves {
            let dll = from.strip_suffix(layout::DISABLED).unwrap_or(from);
            if let Some(name) = dll.strip_prefix("Mods/").filter(|d| !d.contains('/') && d.to_ascii_lowercase().ends_with(".dll")) {
                moved.insert(format!("Mods/{name}"), to.rsplit_once('/').map(|(d, _)| d.to_string()).unwrap_or_default());
            }
            let why = if from.starts_with("Mods/") {
                t!("migrate.melon_folder")
            } else {
                t!("migrate.mod_file")
            };
            steps.push(Step::Move { from: from.clone(), to: to.clone(), why: why.into() });
        }
        for (from, to) in melons.copies {
            steps.push(Step::Copy { from, to, why: t!("migrate.shared_lib").into() });
        }
        // What a mod uses moved into its folder above; no installed mod uses the rest.
        for dir in ["UserLibs", "Plugins"] {
            remove(dir, t!("migrate.unused_folder"), &mut steps);
        }
        // NeoUMM loads BepInEx plugins only from their own folder in Mods/, never from BepInEx/plugins/.
        let mut bep_taken: Vec<String> = taken
            .into_iter()
            .chain(melons.moves.iter().filter_map(|(_, to)| to.strip_prefix("Mods/").and_then(|s| s.split('/').next()).map(str::to_string)))
            .collect();
        let mut bep_folder = |n: &str| {
            let base = neoumm_core::archive::folder_name(n, "Plugin");
            let (mut folder, mut i) = (base.clone(), 1);
            while bep_taken.iter().any(|t| t.eq_ignore_ascii_case(&folder)) {
                folder = if i == 1 { format!("{base} (BepInEx)") } else { format!("{base} (BepInEx {i})") };
                i += 1;
            }
            bep_taken.push(folder.clone());
            folder
        };
        let bep_plugins = join(r, "BepInEx/plugins");
        let mut bep_loose: Vec<String> = Vec::new();
        for name in fs_names(&bep_plugins) {
            let p = bep_plugins.join(&name);
            let from = format!("BepInEx/plugins/{name}");
            if p.is_dir() {
                let folder = bep_folder(&name);
                let to = format!("Mods/{folder}");
                for rel in fsx::files_under(&p) {
                    let key = rel.strip_suffix(layout::DISABLED).unwrap_or(&rel);
                    if key.to_ascii_lowercase().ends_with(".dll") {
                        moved.insert(format!("{from}/{key}"), to.clone());
                    }
                }
                steps.push(Step::Move { from, to, why: t!("migrate.bepinex").into() });
            } else if p.is_file() {
                bep_loose.push(name);
            }
        }
        let bep_dlls: Vec<String> = bep_loose.iter().filter(|f| is_dll(f)).cloned().collect();
        for dll in bep_dlls {
            let dll_key = dll.strip_suffix(layout::DISABLED).unwrap_or(&dll);
            let stem = Path::new(dll_key).file_stem().unwrap_or_default().to_string_lossy().into_owned();
            let files: Vec<String> = bep_loose
                .iter()
                .filter(|f| **f == dll || (!is_dll(f) && f.strip_prefix(&format!("{stem}.")).is_some()))
                .cloned()
                .collect();
            bep_loose.retain(|f| !files.contains(f));
            let folder = bep_folder(&stem);
            moved.insert(format!("BepInEx/plugins/{dll_key}"), format!("Mods/{folder}"));
            for f in files {
                steps.push(Step::Move { from: format!("BepInEx/plugins/{f}"), to: format!("Mods/{folder}/{f}"), why: t!("migrate.bepinex").into() });
            }
        }
        remove("BepInEx/plugins", t!("migrate.unused_folder"), &mut steps);
        if has("bepinex") {
            for f in ["BepInEx/core", "BepInEx/interop", "BepInEx/unity-libs", "BepInEx/cache", ".doorstop_version", "doorstop_libs", "run_bepinex.sh", "changelog.txt", "dotnet"] {
                remove(f, t!("migrate.bepinex"), &mut steps);
            }
        }

        // Duplicates: keep one, turn the others off. The one kept: on, then newest, then the UMM build.
        let after = |k: &str| moved.get(k).cloned().unwrap_or_else(|| k.to_string());
        let mods = |k: &str| s.mods.iter().find(|m| m.key == k);
        let mut groups = s.duplicates.clone();
        // Folders that met in Mods/ are the same mod even if their ids differ.
        for (from, to) in &moved {
            if to.ends_with(" (UMMMods)") {
                groups.push(vec![to.trim_end_matches(" (UMMMods)").to_string(), from.clone()]);
            }
        }
        for group in groups {
            let mut g: Vec<&layout::FoundMod> = group.iter().filter_map(|k| mods(k)).collect();
            g.sort_by(|a, b| b.enabled.cmp(&a.enabled).then(version::compare(&b.version, &a.version)).then((b.kind == ModKind::Umm).cmp(&(a.kind == ModKind::Umm))));
            let Some(keep) = g.first() else { continue };
            for m in g.iter().skip(1).filter(|m| m.enabled) {
                let key = after(&m.key);
                if !steps.iter().any(|s| matches!(s, Step::Disable { key: k, .. } if *k == key)) {
                    steps.push(Step::Disable { key, why: t!("migrate.duplicate", kept = after(&keep.key)) });
                }
            }
        }

        if let Some(opt) = &boot.launch_option
            && g.store == "steam"
            && !boot.launch_option_ok(s.launch_option.as_deref())
        {
            warnings.push(t!("migrate.launch_option", option = opt));
        }
        let mut kept: Vec<String> = ["Mods", "Plugins", "UserLibs", "UserData", "BepInEx/config", "UnityModManager/Params.xml"]
            .iter()
            .filter(|p| exists(r, p) && !steps.iter().any(|s| matches!(s, Step::Remove { path, .. } if path == *p)))
            .map(|p| p.to_string())
            .collect();
        kept.extend(fsx::files_under(&r.join("Mods")).into_iter().filter(|f| f.ends_with("Settings.xml")).map(|f| format!("Mods/{f}")));
        kept.extend(fsx::files_under(&r.join("UMMMods")).into_iter().filter(|f| f.ends_with("Settings.xml")).map(|f| format!("UMMMods/{f}")));
        MigrationPlan { steps, kept, warnings, blocked, runtime_version: boot.version, launch_option: boot.launch_option }
    }

    fn log_paths(&self, g: &GameInstall) -> Vec<PathBuf> {
        let vanilla = neoumm_core::state::load(&g.root).is_ok_and(|st| st.vanilla_umm);
        let mut v = if vanilla && let Some(mgr) = neoumm_core::vanilla_umm::manager_dir(&g.root, g.platform) {
            vec![join(&g.root, &format!("{mgr}/Log.txt"))]
        } else {
            vec![join(&g.root, "UnityModManager/Log.txt")]
        };
        if !vanilla && g.runtime == Runtime::Il2cpp {
            v.push(join(&g.root, "UnityModManager/Bootstrap.log"));
        }
        // Unity's own log is under the company and product names, which `app.info` holds.
        let info = String::from_utf8_lossy(&read(&g.root, &format!("{}/app.info", data_dir(&g.root).unwrap_or_default()))).into_owned();
        let (Some(company), Some(product)) = (info.lines().next(), info.lines().nth(1)) else { return v };
        let tail = format!("{}/{}/Player.log", company.trim(), product.trim());
        let home = dirs::home_dir().unwrap_or_default();
        v.push(match g.platform {
            Platform::Linux => join(&home, &format!(".config/unity3d/{tail}")),
            Platform::Mac => join(&home, &format!("Library/Logs/{tail}")),
            Platform::Windows => join(&home, &format!("AppData/LocalLow/{tail}")),
            Platform::Proton => join(&g.root.join("../.."), &format!("compatdata/{}/pfx/drive_c/users/steamuser/AppData/LocalLow/{tail}", g.appid)),
        });
        v
    }

    fn load_report(&self, g: &GameInstall) -> Option<LoadReport> {
        let log = if neoumm_core::state::load(&g.root).is_ok_and(|st| st.vanilla_umm)
            && let Some(mgr) = neoumm_core::vanilla_umm::manager_dir(&g.root, g.platform)
        {
            join(&g.root, &format!("{mgr}/Log.txt"))
        } else {
            join(&g.root, "UnityModManager/Log.txt")
        };
        parse_log(&std::fs::read_to_string(log).ok()?)
    }

    fn launch(&self, g: &GameInstall, vanilla: bool) -> Result<()> {
        let r = &g.root;
        let Some(u) = unity(r) else { bail!("{} is not a game folder any more", r.display()) };
        let mut is_steam_uri = false;
        let mut cmd = match g.platform {
            Platform::Linux => {
                let exe = r.join(&u.exe);
                if vanilla {
                    Command::new(exe)
                } else {
                    if !r.join("run.sh").is_file() {
                        bail!("NeoUMM is not installed (run.sh is missing)");
                    }
                    let mut c = Command::new(r.join("run.sh"));
                    c.arg(exe);
                    c
                }
            }
            Platform::Windows => {
                let steam_exe = neoumm_core::steam::roots().into_iter().map(|p| p.join("steam.exe")).find(|p| p.is_file());
                let (c, via_steam) = windows_launch_command(r, &u.exe, &g.appid, vanilla, steam_exe);
                is_steam_uri = via_steam;
                c
            }
            Platform::Proton | Platform::Mac => {
                if vanilla {
                    bail!("a vanilla start of this build goes through Steam: clear the launch option, then start it there");
                }
                if g.appid.is_empty() {
                    bail!("this build starts through Steam, and {} is not a Steam app here", g.name);
                }
                is_steam_uri = true;
                let mut c = Command::new(if g.platform == Platform::Mac { "open" } else { "xdg-open" });
                c.arg(format!("steam://rungameid/{}", g.appid));
                c
            }
        };
        if !is_steam_uri && !g.appid.is_empty() {
            cmd.env("SteamAppId", &g.appid).env("SteamGameId", &g.appid);
        }
        cmd.current_dir(r).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
        let mut child = cmd.spawn()?;
        // Reap it when it exits: an unreaped game stays a zombie under its old name, and looks like it is running.
        std::thread::spawn(move || child.wait());
        Ok(())
    }
}

/// On Windows, launching a Steam game directly via its `.exe` bypasses Steam's overlay injector
/// (`GameOverlayRenderer64.dll`). For modded launches of Steam apps, delegate to Steam (`steam://rungameid/<appid>`),
/// which still loads Doorstop (`winhttp.dll`) alongside the Steam overlay.
fn windows_launch_command(root: &Path, exe: &str, appid: &str, vanilla: bool, steam_exe: Option<PathBuf>) -> (Command, bool) {
    if !vanilla && !appid.is_empty() && appid.chars().all(|c| c.is_ascii_digit()) {
        let url = format!("steam://rungameid/{appid}");
        let c = match steam_exe {
            Some(steam) => {
                let mut cmd = Command::new(steam);
                cmd.args(["--", &url]);
                cmd
            }
            None => {
                let mut cmd = Command::new("explorer");
                cmd.arg(&url);
                cmd
            }
        };
        return (c, true);
    }
    let mut c = Command::new(root.join(format!("{exe}.exe")));
    if vanilla {
        c.args(["--doorstop-enabled", "false"]);
    }
    (c, false)
}

/// Where a MelonLoader mod's files go under NeoUMM, which loads each mod only from its own folder in `Mods/`.
struct MelonFolders {
    /// `(from, to)`: loose DLLs in `Mods/` and `Plugins/`, and files in `UserLibs/` and `Plugins/` a mod uses.
    moves: Vec<(String, String)>,
    /// Copies from the first consumer's folder after the moves.
    copies: Vec<(String, String)>,
}

fn is_dll(f: &str) -> bool {
    f.to_ascii_lowercase().strip_suffix(layout::DISABLED).unwrap_or(&f.to_ascii_lowercase()).ends_with(".dll")
}

/// Which files go into which mod folder:
/// - the files the modlist.org app recorded for a mod (`modlist_installed.json`) go to that mod's folder;
/// - any other loose DLL in `Mods/` or `Plugins/` gets a folder named after it, with the files named like it;
/// - a file in `UserLibs/` or `Plugins/` goes to the mod whose DLL names it (`aif_native_linux-x64.so` written in the
///   mod, a `DllImport("potassium")` for `libpotassium.so`, an assembly reference for `System.Memory.dll`);
/// - the rest stays, and goes with `UserLibs/` and `Plugins/` into the journal: no installed mod uses it.
///
/// A new folder named like one in `taken` (a UMM mod's) gets ` (MelonLoader)` added.
fn melon_folders(r: &Path, mut taken: Vec<String>, removed: &[String]) -> MelonFolders {
    let skip = |f: &str| removed.iter().any(|p| f == p || f.starts_with(&format!("{p}/"))) || f.starts_with("Plugins/UMMBridge");
    let mut loose: Vec<String> = Vec::new();
    for dir in ["Mods", "Plugins"] {
        loose.extend(fs_names(&r.join(dir)).into_iter().filter(|n| r.join(dir).join(n).is_file()).map(|n| format!("{dir}/{n}")));
    }
    let mut libs: Vec<String> = Vec::new();
    for dir in ["UserLibs", "Plugins"] {
        libs.extend(fsx::files_under(&r.join(dir)).into_iter().map(|f| format!("{dir}/{f}")).filter(|f| !loose.contains(f)));
    }
    loose.retain(|f| !skip(f));
    libs.retain(|f| !skip(f));
    loose.sort();
    libs.sort();

    // Folders that already hold a MelonLoader mod, by the DLL names in them.
    let mut folders: Vec<(String, Vec<String>)> = fs_names(&r.join("Mods"))
        .into_iter()
        .filter(|n| layout::melon_main(&r.join("Mods").join(n)).is_some())
        .map(|n| {
            let dlls = fs_names(&r.join("Mods").join(&n)).into_iter().filter(|f| is_dll(f)).collect();
            (n, dlls)
        })
        .collect();
    folders.sort();
    let mut moves: Vec<(String, String)> = Vec::new();
    let give = |folder: &str, files: &[String], moves: &mut Vec<(String, String)>| {
        for f in files {
            let inner = f.split_once('/').map(|(_, rest)| rest).unwrap_or(f);
            moves.push((f.clone(), format!("Mods/{folder}/{inner}")));
        }
    };
    let name_of = |n: &str, taken: &mut Vec<String>| {
        let base = neoumm_core::archive::folder_name(n, "Mod");
        let (mut folder, mut i) = (base.clone(), 1);
        while taken.iter().any(|t| t.eq_ignore_ascii_case(&folder)) {
            folder = if i == 1 { format!("{base} (MelonLoader)") } else { format!("{base} (MelonLoader {i})") };
            i += 1;
        }
        taken.push(folder.clone());
        folder
    };

    let recorded = fsx::read_json::<Vec<serde_json::Value>>(&r.join("modlist_installed.json")).unwrap_or_default();
    let mut records: Vec<_> = recorded.iter().map(|m| {
        let listed: Vec<_> = m["installedFiles"].as_array().into_iter().flatten().filter_map(|f| f.as_str().map(|f| f.replace('\\', "/"))).collect();
        (m, listed)
    }).collect();
    let main_dll = |f: &str| (f.starts_with("Mods/") || f.starts_with("Plugins/")) && is_dll(f);
    let dll_name = |f: &str| f.rsplit('/').next().unwrap_or(f).to_ascii_lowercase().trim_end_matches(layout::DISABLED).to_string();
    let user_dll = |f: &str| f.starts_with("UserLibs/") && f.matches('/').count() == 1 && is_dll(f);
    let mut owners = std::collections::HashMap::new();
    for f in records.iter().flat_map(|(_, files)| files).filter(|f| user_dll(f)) {
        *owners.entry(dll_name(f)).or_insert(0) += 1;
    }
    // Give shared libraries to the main mod before UserLibs-only add-ons claim them.
    records.sort_by_key(|(_, listed)| !listed.iter().any(|f| main_dll(f)));
    for (m, listed) in records {
        let mine = |f: &String| listed.iter().any(|l| *f == *l || f.strip_suffix(layout::DISABLED) == Some(l.as_str()));
        let files: Vec<String> = loose.iter().chain(&libs).filter(|f| mine(f)).cloned().collect();
        if files.is_empty() {
            continue;
        }
        // A shared dependency is not evidence that this mod already lives in that folder.
        let name = m["name"].as_str().or(m["slug"].as_str()).unwrap_or("Mod");
        let addon = format!("UserLibs/{name}.dll");
        let entry = |f: &str| main_dll(f) || f.strip_suffix(layout::DISABLED).unwrap_or(f).eq_ignore_ascii_case(&addon);
        let dll_names: Vec<_> = listed.iter().filter(|l| entry(l)).map(|l| dll_name(l)).collect();
        let existing = folders.iter().find(|(_, dlls)| dlls.iter().any(|d| dll_names.contains(&dll_name(d))));
        // A UserLibs-only package can have a translated display name. Group its files without guessing an entry DLL.
        let standalone = listed.iter().all(|f| f.starts_with("UserLibs/") || f.starts_with("UserData/"))
            && files.iter().any(|f| user_dll(f) && owners.get(&dll_name(f)) == Some(&1));
        let folder = match existing {
            Some((n, _)) => n.clone(),
            None if standalone || files.iter().any(|f| entry(f)) => name_of(name, &mut taken),
            None => continue,
        };
        give(&folder, &files, &mut moves);
        loose.retain(|f| !files.contains(f));
        libs.retain(|f| !files.contains(f));
    }
    let recorded_moves = moves.len();
    let dlls: Vec<String> = loose.iter().filter(|f| is_dll(f)).cloned().collect();
    for dll in dlls {
        let (dir, file) = dll.split_once('/').unwrap_or(("Mods", &dll));
        let stem = if let Some(i) = file.to_ascii_lowercase().find(".dll") { &file[..i] } else { file }.to_string();
        let files: Vec<String> = loose.iter().filter(|f| **f == dll || (!is_dll(f) && f.strip_prefix(&format!("{dir}/{stem}.")).is_some())).cloned().collect();
        loose.retain(|f| !files.contains(f));
        let folder = name_of(&stem, &mut taken);
        give(&folder, &files, &mut moves);
    }

    // Overlayer discovers modules in loaded assemblies; the host DLL never references each add-on by name.
    libs.retain(|lib| {
        if !user_dll(lib) {
            return true;
        }
        let path = join(r, lib);
        if !layout::dll_contains(&path, b"Overlayer.ModuleAPI\0")
            || !layout::dll_contains(&path, b"OverlayerModule\0")
            || layout::dll_contains(&path, b"MelonInfoAttribute\0") {
            return true;
        }
        let file = lib.strip_suffix(layout::DISABLED).unwrap_or(lib);
        let stem = Path::new(file).file_stem().unwrap_or_default().to_string_lossy();
        give(&name_of(&stem, &mut taken), std::slice::from_ref(lib), &mut moves);
        false
    });

    // Libraries: to every mod whose DLL names them.
    let mut readers = Vec::new();
    for (n, dlls) in &folders {
        for d in dlls {
            readers.push((n.clone(), format!("Mods/{n}/{d}")));
        }
    }
    for (i, (from, to)) in moves.iter().enumerate() {
        if is_dll(from) && from.matches('/').count() == 1 && (i >= recorded_moves || !from.starts_with("UserLibs/")) {
            let folder = to.split('/').nth(1).unwrap_or_default().to_string();
            readers.push((folder, from.clone()));
        }
    }
    let mut copies = Vec::new();
    let mut claimed: std::collections::BTreeSet<_> = moves.iter().map(|(_, to)| to.clone()).collect();
    // Manual mods can also depend on a library claimed by a modlist.org install.
    let recorded_libs = moves[..recorded_moves].iter()
        .filter(|(from, _)| from.starts_with("UserLibs/") && is_dll(from))
        .map(|(from, to)| (from.clone(), Some(to.clone())));
    let mut libraries: Vec<_> = libs.into_iter().map(|f| (f, None)).chain(recorded_libs).collect();
    // Follow indirect references, scanning each DLL once even if several mods use it.
    let mut dependencies = std::collections::HashMap::new();
    while let Some((folder, reader)) = readers.pop() {
        if libraries.is_empty() {
            break;
        }
        let deps = dependencies.entry(reader.clone()).or_insert_with(|| {
            let bytes = text(&read(r, &reader));
            libraries.iter().enumerate().filter_map(|(i, (lib, _))| (*lib != reader && names(&bytes, lib)).then_some(i)).collect::<Vec<_>>()
        });
        for &i in deps.iter() {
            let (lib, source) = &mut libraries[i];
            let inner = lib.split_once('/').map(|(_, rest)| rest).unwrap_or(lib);
            let to = format!("Mods/{folder}/{inner}");
            let alternate = to.strip_suffix(layout::DISABLED).map(str::to_owned).unwrap_or_else(|| format!("{to}{}", layout::DISABLED));
            if exists(r, &to) || exists(r, &alternate) || claimed.contains(&alternate) || !claimed.insert(to.clone()) {
                continue;
            }
            // Native DLLs such as V8 have no CLR assembly references and can be tens of MB each.
            if is_dll(lib) && layout::dll_contains(&join(r, lib), b"BSJB") {
                readers.push((folder.clone(), lib.clone()));
            }
            if let Some(from) = source {
                copies.push((from.clone(), to));
            } else {
                moves.push((lib.clone(), to.clone()));
                *source = Some(to);
            }
        }
    }
    MelonFolders { moves, copies }
}

/// A DLL as `names` searches it: lowercased, and lossy UTF-8 so `str::contains` (a linear-time search) applies. The
/// needles are ASCII and NUL, which a lossy conversion keeps byte for byte. A byte-by-byte case-insensitive scan of
/// every window took minutes on mods with tens of MB of DLLs (Overlayer).
fn text(dll: &[u8]) -> String {
    String::from_utf8_lossy(&dll.to_ascii_lowercase()).into_owned()
}

/// Whether a mod's DLL (its `text`) names a library: its file name in the DLL's text (ASCII or UTF-16), or its name
/// without `lib`, the extension and `.disabled` as a whole metadata string (a `DllImport` or an assembly reference).
fn names(dll: &str, lib: &str) -> bool {
    let file = lib.rsplit('/').next().unwrap_or(lib);
    let file = file.strip_suffix(layout::DISABLED).unwrap_or(file);
    let lower = file.to_ascii_lowercase();
    let stem = ["dll", "so", "dylib"].iter().find_map(|e| lower.strip_suffix(&format!(".{e}"))).unwrap_or(&lower);
    let stem = stem.split(".so.").next().unwrap_or(stem);
    let bare = stem.strip_prefix("lib").filter(|b| !b.is_empty()).unwrap_or(stem);
    let utf16 = |s: &str| s.chars().flat_map(|c| [c, '\0']).collect::<String>();
    let has = |needle: &str| needle.len() > 3 && dll.contains(needle);
    // .NET metadata can store a name as a suffix of a namespace (Microsoft.ClearScript.V8).
    has(&lower) || has(&utf16(&lower)) || [stem, bare].iter().any(|n| has(&format!("\0{n}\0")))
        || (stem.contains('.') && has(&format!(".{stem}\0")))
}

/// `CFBundleExecutable` of an XML `Info.plist` (Unity writes XML ones).
pub fn bundle_executable(plist: &[u8]) -> Option<String> {
    let text = String::from_utf8_lossy(plist);
    let after = text.split("<key>CFBundleExecutable</key>").nth(1)?;
    let value = after.trim_start().strip_prefix("<string>")?.split("</string>").next()?;
    Some(value.trim().to_string()).filter(|v| !v.is_empty())
}

/// The loader's summary line and the mods that didn't load.
pub fn parse_log(text: &str) -> Option<LoadReport> {
    let line = text.lines().rev().find(|l| l.contains("FINISH. SUCCESSFUL LOADED "))?;
    let nums = line.split("SUCCESSFUL LOADED ").nth(1)?.split_whitespace().next()?;
    let (a, b) = nums.split_once('/')?;
    let mut failed: Vec<String> = text
        .lines()
        .filter_map(|l| {
            if l.trim_end().ends_with("] Not loaded.") {
                return Some(l.trim().strip_prefix('[')?.split(']').next()?.to_string());
            }
            l.split("Failed to load Melon '").nth(1)?.split('\'').next().map(str::to_string)
        })
        .collect();
    failed.dedup();
    Some(LoadReport { loaded: a.parse().ok()?, total: b.parse().ok()?, failed })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(not(target_os = "macos"))]
    #[test]
    fn any_unity_folder_is_a_game_and_modlist_org_s_are_official() {
        let at = |exe: &str| {
            let t = tempfile::tempdir().unwrap();
            std::fs::create_dir_all(t.path().join(format!("{exe}_Data/Managed"))).unwrap();
            for f in [format!("{exe}_Data/globalgamemanagers"), format!("{exe}_Data/Managed/Assembly-CSharp.dll"), exe.to_string(), format!("{exe}.exe")] {
                std::fs::write(t.path().join(f), b"").unwrap();
            }
            let g = UNITY.open(t.path().to_path_buf()).unwrap();
            (g.module, g.name, g.official)
        };
        assert_eq!(at("ADanceOfFireAndIce"), ("adofai".into(), "A Dance of Fire and Ice".into(), true));
        assert_eq!(at("Hollow Knight"), ("hollowknight".into(), "Hollow Knight".into(), false));
        assert!(UNITY.open(tempfile::tempdir().unwrap().path().to_path_buf()).is_err());

        #[cfg(not(any(windows, target_os = "macos")))]
        {
            // Linux .x86_64 Unity build is detected with clean module/name and .x86_64 process name.
            let t = tempfile::tempdir().unwrap();
            std::fs::create_dir_all(t.path().join("Celeste3D_Data/Managed")).unwrap();
            std::fs::write(t.path().join("Celeste3D_Data/globalgamemanagers"), b"").unwrap();
            std::fs::write(t.path().join("Celeste3D_Data/Managed/Assembly-CSharp.dll"), b"").unwrap();
            std::fs::write(t.path().join("Celeste3D.x86_64"), b"").unwrap();
            let g = UNITY.open(t.path().to_path_buf()).unwrap();
            assert_eq!((g.module.as_str(), g.name.as_str(), g.platform), ("celeste3d", "Celeste3D", Platform::Linux));
            assert_eq!(g.processes, vec!["Celeste3D.x86_64"]);
        }
    }

    #[test]
    fn reads_the_game_version() {
        assert_eq!(find_version(b"\0\0\x0b\0\0\x006000.3.25f1\0\x05\0\0\x003.4.0\0").as_deref(), Some("3.4.0"));
        assert_eq!(find_version(b"v10.2.3.4 2.9.8\0"), Some("2.9.8".into()));
    }

    #[test]
    fn reads_the_mac_bundle_executable() {
        let plist = b"<plist><dict>\n\t<key>CFBundleName</key>\n\t<string>x</string>\n\t<key>CFBundleExecutable</key>\n\t<string>A Dance of Fire and Ice</string>\n</dict></plist>";
        assert_eq!(bundle_executable(plist).as_deref(), Some("A Dance of Fire and Ice"));
        assert_eq!(bundle_executable(b"bplist00"), None);
    }

    #[test]
    fn reads_the_load_summary() {
        let log = "[Manager] Loading mods.\n[Broken] Not loaded.\n[MelonLoader] Failed to load Melon 'X' from 'Mods/X.dll'\n[Manager] FINISH. SUCCESSFUL LOADED 3/5 MODS.\n";
        let r = parse_log(log).unwrap();
        assert_eq!((r.loaded, r.total, r.failed), (3, 5, vec!["Broken".to_string(), "X".to_string()]));
    }

    #[test]
    fn detects_il2cpp_across_windows_linux_and_macos() {
        // Windows: GameAssembly.dll
        let t = tempfile::tempdir().unwrap();
        std::fs::write(t.path().join("GameAssembly.dll"), b"pe").unwrap();
        assert_eq!(detect_runtime(t.path(), Platform::Windows, "Game_Data", "Game"), Runtime::Il2cpp);

        // Linux: GameAssembly.so
        let t = tempfile::tempdir().unwrap();
        std::fs::write(t.path().join("GameAssembly.so"), b"elf").unwrap();
        assert_eq!(detect_runtime(t.path(), Platform::Linux, "Game_Data", "Game"), Runtime::Il2cpp);

        // macOS: <exe>.app/Contents/Frameworks/GameAssembly.dylib and Contents/MacOS/GameAssembly.dylib
        let t = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(t.path().join("MyGame.app/Contents/Frameworks")).unwrap();
        std::fs::write(t.path().join("MyGame.app/Contents/Frameworks/GameAssembly.dylib"), b"macho").unwrap();
        assert_eq!(detect_runtime(t.path(), Platform::Mac, "MyGame.app/Contents/Resources/Data", "MyGame"), Runtime::Il2cpp);
        let t = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(t.path().join("MyGame.app/Contents/MacOS")).unwrap();
        std::fs::write(t.path().join("MyGame.app/Contents/MacOS/GameAssembly.dylib"), b"macho").unwrap();
        assert_eq!(detect_runtime(t.path(), Platform::Mac, "MyGame.app/Contents/Resources/Data", "MyGame"), Runtime::Il2cpp);

        // Data-only marker: <data>/il2cpp_data
        let t = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(t.path().join("Game_Data/il2cpp_data")).unwrap();
        assert_eq!(detect_runtime(t.path(), Platform::Linux, "Game_Data", "Game"), Runtime::Il2cpp);

        // Mono wins when Assembly-CSharp.dll exists
        let t = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(t.path().join("Game_Data/Managed")).unwrap();
        std::fs::write(t.path().join("Game_Data/Managed/Assembly-CSharp.dll"), b"il").unwrap();
        assert_eq!(detect_runtime(t.path(), Platform::Windows, "Game_Data", "Game"), Runtime::Mono);
    }

    #[test]
    fn windows_launch_uses_steam_for_modded_steam_apps() {
        let root = Path::new("/games/ADOFAI");
        let steam = PathBuf::from("C:/Program Files (x86)/Steam/steam.exe");

        let (cmd, via_steam) = windows_launch_command(root, "ADanceOfFireAndIce", "977950", false, Some(steam.clone()));
        assert!(via_steam);
        assert_eq!(cmd.get_program(), steam.as_os_str());
        assert_eq!(cmd.get_args().collect::<Vec<_>>(), vec!["--", "steam://rungameid/977950"]);

        let (cmd, via_steam) = windows_launch_command(root, "ADanceOfFireAndIce", "977950", false, None);
        assert!(via_steam);
        assert_eq!(cmd.get_program(), "explorer");
        assert_eq!(cmd.get_args().collect::<Vec<_>>(), vec!["steam://rungameid/977950"]);

        let (cmd, via_steam) = windows_launch_command(root, "ADanceOfFireAndIce", "977950", true, Some(steam.clone()));
        assert!(!via_steam);
        assert_eq!(cmd.get_program(), root.join("ADanceOfFireAndIce.exe").as_os_str());
        assert_eq!(cmd.get_args().collect::<Vec<_>>(), vec!["--doorstop-enabled", "false"]);

        let (cmd, via_steam) = windows_launch_command(root, "ADanceOfFireAndIce", "", false, Some(steam));
        assert!(!via_steam);
        assert_eq!(cmd.get_program(), root.join("ADanceOfFireAndIce.exe").as_os_str());
        assert!(cmd.get_args().next().is_none());
    }

    #[test]
    fn il2cpp_bootstrap_generates_doorstop_config_and_run_sh() {
        let t = tempfile::tempdir().unwrap();
        let make = |platform, runtime| GameInstall {
            module: "game".into(),
            name: "Game".into(),
            official: false,
            appid: String::new(),
            root: t.path().to_path_buf(),
            store: "manual".into(),
            branch: None,
            platform,
            version: "1.0.0".into(),
            runtime,
            processes: vec![],
        };

        // Windows/Proton IL2CPP: doorstop_config.ini has [Il2Cpp] section, win-x64 dotnet, no Mono net35 DLLs.
        let win = UNITY.bootstrap(&make(Platform::Proton, Runtime::Il2cpp));
        assert_eq!(win.dotnet, Some(dotnet::Rid::WinX64));
        assert!(!win.files.iter().any(|(r, _, _)| r == "UnityModManager/UnityModManager.dll"));
        let ini = win.files.iter().find(|(r, _, _)| r == "doorstop_config.ini").unwrap();
        let ini_text = std::str::from_utf8(&ini.1).unwrap();
        assert!(ini_text.contains("target_assembly = UnityModManager\\il2cpp\\NeoUMM.Il2Cpp.Bootstrap.dll"));
        assert!(ini_text.contains("[Il2Cpp]"));
        assert!(ini_text.contains("coreclr_path = NeoUMM\\dotnet\\coreclr.dll"));
        assert!(ini_text.contains("corlib_dir = NeoUMM\\dotnet"));

        // Linux IL2CPP: run.sh has IL2CPP target_assembly + coreclr_path + corlib_dir, executable flag set.
        let linux = UNITY.bootstrap(&make(Platform::Linux, Runtime::Il2cpp));
        assert_eq!(linux.dotnet, Some(dotnet::Rid::LinuxX64));
        let sh = linux.files.iter().find(|(r, _, _)| r == "run.sh").unwrap();
        assert!(sh.2, "run.sh must be executable");
        let sh_text = std::str::from_utf8(&sh.1).unwrap();
        assert!(sh_text.contains("target_assembly=\"UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll\""));
        assert!(sh_text.contains("coreclr_path=\"NeoUMM/dotnet/libcoreclr\""));
        assert!(sh_text.contains("corlib_dir=\"NeoUMM/dotnet\""));

        // macOS IL2CPP: libdoorstop.dylib + run.sh + osx-{x64,arm64} dotnet + quoted absolute run.sh launch option.
        let mac = UNITY.bootstrap(&make(Platform::Mac, Runtime::Il2cpp));
        assert!(matches!(mac.dotnet, Some(dotnet::Rid::OsxX64 | dotnet::Rid::OsxArm64)));
        assert!(mac.files.iter().any(|(r, _, _)| r == "libdoorstop.dylib"));
        assert!(mac.files.iter().any(|(r, _, _)| r == "run.sh"));
        let mac_opt = mac.launch_option.as_deref().unwrap();
        let expected_mac = mac_launch_option(t.path());
        assert_eq!(mac_opt, expected_mac);
        assert!(mac_opt.starts_with('"') && mac_opt.ends_with("/run.sh\" %command%"));
        assert!(!mac.launch_option_ok(Some("./run.sh %command%")));
        assert!(mac.launch_option_ok(Some(mac_opt)));

        // Mono bootstrap never includes UnityModManager/il2cpp/ or dotnet.
        let mono = UNITY.bootstrap(&make(Platform::Linux, Runtime::Mono));
        assert_eq!(mono.dotnet, None);
        assert_eq!(mono.launch_option.as_deref(), Some("./run.sh %command%"));
        assert!(mono.files.iter().any(|(r, _, _)| r == "UnityModManager/UnityModManager.dll"));
        assert!(!mono.files.iter().any(|(r, _, _)| r.starts_with("UnityModManager/il2cpp/")));

        // macOS launch option quotes spaces and escapes double-quote shell specials.
        assert_eq!(
            mac_launch_option(Path::new("/Users/a/Library/Application Support/Steam/steamapps/common/A Dance of Fire and Ice")),
            "\"/Users/a/Library/Application Support/Steam/steamapps/common/A Dance of Fire and Ice/run.sh\" %command%",
        );
        assert_eq!(
            mac_launch_option(Path::new("/tmp/my $game \"1\" `x`")),
            "\"/tmp/my \\$game \\\"1\\\" \\`x\\`/run.sh\" %command%",
        );
    }
}
