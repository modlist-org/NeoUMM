//! What a game module provides. The core knows nothing about any one game: detection, the loader files, how an
//! existing setup is read and migrated, and the default providers all come from the module.

use crate::journal::{Transaction, Tx};
use crate::layout::FoundMod;
use anyhow::{Result, bail};
use serde::Serialize;
use std::borrow::Cow;
use std::path::{Path, PathBuf};

/// How the game binary runs, which decides how the loader is injected.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Platform {
    Windows,
    Linux,
    Mac,
    /// The Windows build under Proton/Wine on Linux.
    Proton,
}

impl Platform {
    /// The name modlist.org uses for per-OS files (Proton runs the Windows build).
    pub fn provider_os(self) -> &'static str {
        match self {
            Platform::Windows | Platform::Proton => "windows",
            Platform::Linux => "linux",
            Platform::Mac => "macos",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Runtime {
    Mono,
    Il2cpp,
    Unknown,
}

#[derive(Debug, Clone, Serialize)]
pub struct GameInstall {
    /// The game's id: modlist.org's for an officially supported game (`adofai`), else its executable's plain name
    /// (`hollowknight`). Modules name games by it.
    pub module: String,
    pub name: String,
    /// One of the games modlist.org lists, which NeoUMM supports officially.
    pub official: bool,
    /// The Steam app, when the folder is one's.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub appid: String,
    pub root: PathBuf,
    /// `steam` or `manual`.
    pub store: String,
    /// Steam beta branch, when one is selected.
    pub branch: Option<String>,
    pub platform: Platform,
    pub version: String,
    pub runtime: Runtime,
    /// Process names that mean the game is running.
    pub processes: Vec<String>,
}

impl GameInstall {
    pub fn running(&self) -> bool {
        // Linux cuts process names to 15 bytes (`ADanceOfFireAnd`).
        let same = |p: &str, n: &str| p.eq_ignore_ascii_case(n) || (p.len() == 15 && n.len() > 15 && n.as_bytes()[..15].eq_ignore_ascii_case(p.as_bytes()));
        process_names().iter().any(|p| self.processes.iter().any(|n| same(p, n)))
    }
}

/// The names of the running processes (`A Dance of Fire and Ice.exe` on Windows).
#[cfg(not(windows))]
pub fn process_names() -> Vec<String> {
    use sysinfo::{ProcessRefreshKind, RefreshKind, System};
    let sys = System::new_with_specifics(RefreshKind::nothing().with_processes(ProcessRefreshKind::nothing()));
    // A zombie has exited; only its parent hasn't collected it yet.
    sys.processes().values().filter(|p| p.status() != sysinfo::ProcessStatus::Zombie).map(|p| p.name().to_string_lossy().into_owned()).collect()
}

/// The names of the running processes (`A Dance of Fire and Ice.exe` on Windows). ToolHelp, not sysinfo: sysinfo
/// pulls in winapi, whose import libraries zig can't link.
#[cfg(windows)]
pub fn process_names() -> Vec<String> {
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS};
    let mut out = Vec::new();
    // SAFETY: a snapshot handle is checked, used with a correctly sized entry, and closed.
    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snap == INVALID_HANDLE_VALUE {
            return out;
        }
        let mut e: PROCESSENTRY32W = std::mem::zeroed();
        e.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        let mut ok = Process32FirstW(snap, &mut e) != 0;
        while ok {
            let len = e.szExeFile.iter().position(|c| *c == 0).unwrap_or(e.szExeFile.len());
            out.push(String::from_utf16_lossy(&e.szExeFile[..len]));
            ok = Process32NextW(snap, &mut e) != 0;
        }
        CloseHandle(snap);
    }
    out
}

/// The loader files to place in the game folder, and the Steam launch option they need (if any).
pub struct BootstrapPlan {
    pub version: String,
    /// Relative path, bytes, executable.
    pub files: Vec<(String, Cow<'static, [u8]>, bool)>,
    pub launch_option: Option<String>,
    /// CoreCLR `.NET 6.0` runtime to fetch (cached) and install into `NeoUMM/dotnet/`, for IL2CPP games.
    pub dotnet: Option<crate::dotnet::Rid>,
}

impl BootstrapPlan {
    /// Whether the launch option set in Steam has what this one needs (other variables around it are fine).
    pub fn launch_option_ok(&self, current: Option<&str>) -> bool {
        let Some(need) = &self.launch_option else { return true };
        let need = need.trim_end_matches("%command%").trim();
        current.is_some_and(|c| c.contains(need))
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct Loader {
    /// `neoumm`, `umm-doorstop`, `umm-assembly`, `melonloader`, `ummbridge`, `bepinex`.
    pub kind: String,
    pub detail: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct ExistingSetup {
    pub loaders: Vec<Loader>,
    pub mods: Vec<FoundMod>,
    /// Groups of keys that are the same mod installed more than once.
    pub duplicates: Vec<Vec<String>>,
    /// The NeoUMM runtime in the folder matches the one this installer carries.
    pub neoumm_current: bool,
    /// The Steam launch option currently set, when it can be read.
    pub launch_option: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(tag = "op", rename_all = "lowercase")]
pub enum Step {
    Remove { path: String, why: String },
    Move { from: String, to: String, why: String },
    Copy { from: String, to: String, why: String },
    /// Put a clean copy of a game file back from the backup a loader left.
    Restore { from: String, to: String, why: String },
    /// Turn a mod off (rename to `.disabled`), for duplicates.
    Disable { key: String, why: String },
}

#[derive(Debug, Clone, Serialize)]
pub struct MigrationPlan {
    pub steps: Vec<Step>,
    /// Files and folders left exactly as they are, shown so the user sees their settings are kept.
    pub kept: Vec<String>,
    pub warnings: Vec<String>,
    /// Set when migrating would leave a broken game; the plan must not be applied.
    pub blocked: Option<String>,
    /// The NeoUMM runtime version that will be installed.
    pub runtime_version: String,
    pub launch_option: Option<String>,
}

pub trait GameModule: Send + Sync {
    /// Every install found, the officially supported games first.
    fn detect(&self) -> Vec<GameInstall>;
    /// A game folder picked by hand.
    fn open(&self, root: PathBuf) -> Result<GameInstall>;
    fn bootstrap(&self, g: &GameInstall) -> BootstrapPlan;
    fn scan_existing(&self, g: &GameInstall) -> ExistingSetup;
    fn migrate(&self, g: &GameInstall, s: &ExistingSetup) -> MigrationPlan;
    fn log_paths(&self, g: &GameInstall) -> Vec<PathBuf>;
    /// Mods that failed to load in the last run, from the loader's log; `None` when there is no log.
    fn load_report(&self, g: &GameInstall) -> Option<LoadReport>;
    fn launch(&self, g: &GameInstall, vanilla: bool) -> Result<()>;
}

#[derive(Debug, Clone, Serialize)]
pub struct LoadReport {
    pub loaded: u32,
    pub total: u32,
    pub failed: Vec<String>,
}

/// Applies a migration plan and the loader files as one transaction. Every removed file goes to the journal, so
/// [`crate::journal::revert`] puts the old setup back.
pub fn apply_migration(g: &GameInstall, plan: &MigrationPlan, boot: &BootstrapPlan) -> Result<Transaction> {
    if let Some(why) = &plan.blocked {
        bail!("migration blocked: {why}");
    }
    if g.running() {
        bail!("close the game before migrating");
    }
    let mut tx = Tx::begin(&g.root, "migrate", "Move the existing mod setup to NeoUMM")?;
    let result = (|| -> Result<()> {
        for step in &plan.steps {
            match step {
                Step::Remove { path, .. } => tx.remove(path)?,
                Step::Move { from, to, .. } => tx.rename(from, to)?,
                Step::Copy { from, to, .. } => {
                    if std::fs::symlink_metadata(crate::fsx::join(&g.root, to)).is_ok() {
                        anyhow::bail!("can't copy {from} to {to}: it exists");
                    }
                    tx.write(to, &std::fs::read(crate::fsx::join(&g.root, from))?)?;
                }
                Step::Restore { from, to, .. } => {
                    let bytes = std::fs::read(crate::fsx::join(&g.root, from))?;
                    tx.write(to, &bytes)?
                }
                Step::Disable { key, .. } => crate::ops::toggle_in(&mut tx, key, false)?,
            }
        }
        install_runtime_in(&mut tx, boot)?;
        crate::ops::adopt_flutter(&mut tx)
    })();
    match result {
        Ok(()) => {
            let rec = tx.commit()?;
            crate::sync_data_location(&g.root)?;
            Ok(rec)
        }
        Err(e) => {
            tx.rollback()?;
            Err(e)
        }
    }
}

pub fn install_runtime_in(tx: &mut Tx, boot: &BootstrapPlan) -> Result<()> {
    let writes: Vec<(&str, &[u8])> = boot.files.iter().map(|(rel, bytes, _)| (rel.as_str(), bytes.as_ref())).collect();
    tx.write_many(&writes)?;
    for (rel, _, exec) in &boot.files {
        if *exec {
            tx.set_executable(rel)?;
        }
    }
    if let Some(rid) = boot.dotnet {
        crate::dotnet::install_in_tx(tx, rid)?;
    }
    Ok(())
}

fn validate_runtime(g: &GameInstall, boot: &BootstrapPlan) -> Result<()> {
    match g.runtime {
        Runtime::Mono => Ok(()),
        Runtime::Il2cpp => {
            if !boot.files.iter().any(|(rel, _, _)| rel == "UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll") {
                bail!("this installer build does not include the IL2CPP payload");
            }
            if boot.dotnet.is_none() {
                crate::dotnet::rid_for_game(g)?;
                bail!("this IL2CPP build is not supported");
            }
            Ok(())
        }
        Runtime::Unknown => bail!("couldn't tell whether this game is Mono or IL2CPP"),
    }
}

/// Installs or updates only the NeoUMM runtime (no migration). Goes to `pending.json` while the game runs.
pub fn update_runtime(g: &GameInstall, boot: &BootstrapPlan) -> Result<crate::ops::Outcome> {
    validate_runtime(g, boot)?;
    if g.running() {
        crate::pending::push(&g.root, crate::pending::Op::Runtime)?;
        return Ok(crate::ops::Outcome::Pending);
    }
    update_runtime_now(g, boot)
}

/// Installs or updates the NeoUMM runtime directly, without queuing to `pending.json`.
pub fn update_runtime_now(g: &GameInstall, boot: &BootstrapPlan) -> Result<crate::ops::Outcome> {
    validate_runtime(g, boot)?;
    if g.running() {
        bail!("close the game before updating the runtime");
    }
    let mut tx = Tx::begin(&g.root, "runtime", &format!("Install NeoUMM {}", boot.version))?;
    if let Err(e) = install_runtime_in(&mut tx, boot) {
        tx.rollback()?;
        return Err(e);
    }
    let rec = tx.commit()?;
    Ok(if rec.entries.is_empty() { crate::ops::Outcome::Nothing } else { crate::ops::Outcome::Done(rec.id) })
}

/// The version of the NeoUMM runtime in a game folder: its DLL's `FileVersion` (a UTF-16 string in the version
/// resource). `None` when there is no NeoUMM or it has no such string.
pub fn runtime_version(root: &Path, runtime: Runtime) -> Option<String> {
    let rels: &[&str] = match runtime {
        Runtime::Mono => &["UnityModManager/UnityModManager.dll"],
        Runtime::Il2cpp => &["UnityModManager/il2cpp/UnityModManager.dll", "UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll"],
        Runtime::Unknown => &[],
    };
    for rel in rels {
        if let Ok(dll) = std::fs::read(crate::fsx::join(root, rel))
            && let Some(v) = file_version(&dll)
        {
            return Some(v);
        }
    }
    None
}

pub(crate) fn file_version(dll: &[u8]) -> Option<String> {
    let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
    let key = utf16("FileVersion\0");
    let at = dll.windows(key.len()).position(|w| w == key)? + key.len();
    // The value starts at the next 32-bit boundary, after padding.
    let mut words = dll[at..].as_chunks::<2>().0.iter().map(|c| u16::from_le_bytes(*c)).skip_while(|c| *c == 0);
    let v = String::from_utf16_lossy(&words.by_ref().take_while(|c| *c != 0).collect::<Vec<u16>>());
    Some(v).filter(|v| !v.is_empty())
}

/// Whether an installed NeoUMM should be updated on its own: older than `boot`, or the same version with different
/// files (`!current`, such as a rebuilt DLL or missing IL2CPP config/runtime). A newer or absent one is left alone.
pub fn runtime_outdated(installed: Option<&str>, boot: &BootstrapPlan, current: bool) -> bool {
    !current && installed.is_some_and(|v| crate::version::compare(&boot.version, v) != std::cmp::Ordering::Less)
}

/// Copies this program into the game folder (`NeoUMM/bin/neoumm`), unless that copy is this build already. The
/// in-game NeoUMM runs it to find and update mods, and to apply queued changes as the game starts.
pub fn install_helper(root: &Path) -> Result<()> {
    if crate::state::load(root).is_ok_and(|st| st.vanilla_umm) {
        return Ok(());
    }
    let exe = std::env::current_exe()?;
    let dir = crate::fsx::join(root, "NeoUMM/bin");
    if exe.starts_with(&dir) {
        return Ok(());
    }
    let meta = std::fs::metadata(&exe)?;
    let time = meta.modified().ok().and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok()).map_or(0, |d| d.as_secs());
    let stamp = format!("{} {} {time}", env!("CARGO_PKG_VERSION"), meta.len());
    if std::fs::read_to_string(dir.join("stamp")).is_ok_and(|s| s == stamp) {
        return Ok(());
    }
    std::fs::create_dir_all(&dir)?;
    let to = dir.join(if cfg!(windows) { "neoumm.exe" } else { "neoumm" });
    crate::fsx::clone_file(&exe, &to)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&to, std::fs::Permissions::from_mode(0o755))?;
    }
    std::fs::write(dir.join("stamp"), stamp)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_runtime_version_and_updates_only_an_older_one() {
        let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
        // As in a version resource: the key, padding to 32 bits, the value.
        let dll = [b"MZ..".to_vec(), utf16("FileVersion\0"), vec![0, 0], utf16("0.33.3\0"), utf16("ProductVersion\0")].concat();
        assert_eq!(file_version(&dll).as_deref(), Some("0.33.3"));
        assert_eq!(file_version(b"no version here"), None);
        let boot = BootstrapPlan { version: "26.0.0".into(), files: Vec::new(), launch_option: None, dotnet: None };
        assert!(runtime_outdated(Some("0.33.3"), &boot, false));
        assert!(runtime_outdated(Some("26.0.0"), &boot, false));
        assert!(!runtime_outdated(Some("26.0.0"), &boot, true) && !runtime_outdated(Some("27.0.0"), &boot, false) && !runtime_outdated(None, &boot, false));

        // Mono vs IL2CPP runtime_version: IL2CPP ignores a stale Mono DLL and reads only UnityModManager/il2cpp/*.
        let t = tempfile::tempdir().unwrap();
        let old_mono = [b"MZ..".to_vec(), utf16("FileVersion\0"), vec![0, 0], utf16("0.20.0\0")].concat();
        let mono_dll = t.path().join("UnityModManager/UnityModManager.dll");
        std::fs::create_dir_all(mono_dll.parent().unwrap()).unwrap();
        std::fs::write(&mono_dll, &old_mono).unwrap();
        let il2cpp_dll = t.path().join("UnityModManager/il2cpp/UnityModManager.dll");
        std::fs::create_dir_all(il2cpp_dll.parent().unwrap()).unwrap();
        std::fs::write(&il2cpp_dll, &dll).unwrap();
        assert_eq!(runtime_version(t.path(), Runtime::Mono).as_deref(), Some("0.20.0"));
        assert_eq!(runtime_version(t.path(), Runtime::Il2cpp).as_deref(), Some("0.33.3"));
        assert_eq!(runtime_version(t.path(), Runtime::Unknown), None);
    }

    #[test]
    fn update_runtime_blocks_unsupported_and_rolls_back_il2cpp_on_error() {
        let make_game = |root: &Path, runtime: Runtime| GameInstall {
            module: "game".into(),
            name: "Game".into(),
            official: false,
            appid: String::new(),
            root: root.to_path_buf(),
            store: "manual".into(),
            branch: None,
            platform: Platform::Linux,
            version: "1.0.0".into(),
            runtime,
            processes: vec!["neoumm-test-no-such-process".into()],
        };
        let t = tempfile::tempdir().unwrap();
        let boot_empty = BootstrapPlan { version: "26.0.0".into(), files: Vec::new(), launch_option: None, dotnet: None };
        // Unknown runtime and IL2CPP without payload/dotnet are blocked.
        assert!(update_runtime(&make_game(t.path(), Runtime::Unknown), &boot_empty).is_err());
        assert!(update_runtime(&make_game(t.path(), Runtime::Il2cpp), &boot_empty).is_err());
        let boot_no_dotnet = BootstrapPlan {
            version: "26.0.0".into(),
            files: vec![("UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll".into(), Cow::Borrowed(b"boot"), false)],
            launch_option: None,
            dotnet: None,
        };
        assert!(update_runtime(&make_game(t.path(), Runtime::Il2cpp), &boot_no_dotnet).is_err());

        // Also verify empty NEOUMM_DOTNET_CACHE falls back instead of returning "".
        let prev = std::env::var_os("NEOUMM_DOTNET_CACHE");
        // SAFETY: only test in neoumm-core that mutates NEOUMM_DOTNET_CACHE; restored before exit.
        unsafe { std::env::set_var("NEOUMM_DOTNET_CACHE", "") };
        assert!(!crate::dotnet::cache_root().unwrap().as_os_str().is_empty());

        // Point NEOUMM_DOTNET_CACHE at a regular file so dotnet::install_in_tx fails offline mid-transaction.
        let bad_cache = t.path().join("not-a-dir");
        std::fs::write(&bad_cache, b"blocker").unwrap();
        std::fs::write(t.path().join("run.sh"), b"old run.sh").unwrap();
        // SAFETY: restored immediately below.
        unsafe { std::env::set_var("NEOUMM_DOTNET_CACHE", &bad_cache) };
        let boot_il2cpp = BootstrapPlan {
            version: "26.0.0".into(),
            files: vec![
                ("UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll".into(), Cow::Borrowed(b"boot"), false),
                ("run.sh".into(), Cow::Borrowed(b"new run.sh"), true),
            ],
            launch_option: None,
            dotnet: Some(crate::dotnet::Rid::LinuxX64),
        };
        let res = update_runtime(&make_game(t.path(), Runtime::Il2cpp), &boot_il2cpp);
        // SAFETY: restore previous env state.
        unsafe {
            match prev {
                Some(v) => std::env::set_var("NEOUMM_DOTNET_CACHE", v),
                None => std::env::remove_var("NEOUMM_DOTNET_CACHE"),
            }
        }
        assert!(res.is_err());
        // Transaction rolled back: old run.sh restored and new bootstrap DLL removed.
        assert_eq!(std::fs::read(t.path().join("run.sh")).unwrap(), b"old run.sh");
        assert!(!t.path().join("UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll").exists());
    }

    #[test]
    fn update_runtime_now_noop_returns_nothing() {
        let t = tempfile::tempdir().unwrap();
        let g = GameInstall {
            module: "test".into(),
            name: "Test".into(),
            root: t.path().to_path_buf(),
            store: "manual".into(),
            appid: "0".into(),
            platform: Platform::Linux,
            version: "1.0.0".into(),
            branch: None,
            official: false,
            runtime: Runtime::Mono,
            processes: vec!["neoumm-test-no-such-process".into()],
        };
        let boot = BootstrapPlan {
            version: "26.0.0".into(),
            files: vec![("UnityModManager/UnityModManager.dll".into(), Cow::Borrowed(b"dll-bytes"), false)],
            launch_option: None,
            dotnet: None,
        };
        assert!(matches!(update_runtime_now(&g, &boot).unwrap(), crate::ops::Outcome::Done(_)));
        assert!(matches!(update_runtime_now(&g, &boot).unwrap(), crate::ops::Outcome::Nothing));
    }
}
