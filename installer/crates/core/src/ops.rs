//! Installing, removing, toggling and updating mods, and profiles. Each change is one journal transaction that
//! also rewrites `state.lock`, so a revert puts both back. While the game runs, changes go to `pending.json`.

use crate::fsx::{self, join};
use crate::game::GameInstall;
use crate::journal::Tx;
use crate::layout::{self, DISABLED};
use crate::pending::{self, Op};
use crate::provider::{self, Branch, Pick, ProviderConfig, Want};
use crate::snapshot;
use crate::state::{self, Installed, Profile, State};
use anyhow::{Context, Result, anyhow, bail};
use std::fs;
use std::path::Path;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Outcome {
    /// Applied, as this transaction.
    Done(String),
    /// Queued in `pending.json` until the game closes.
    Pending,
    Nothing,
}

fn staging(root: &Path) -> std::path::PathBuf {
    crate::data_dir(root).join("staging")
}

/// Runs `f` in a transaction that ends by saving the state; rolls everything back if any step fails.
fn transact(root: &Path, kind: &str, what: &str, f: impl FnOnce(&mut Tx, &mut State) -> Result<()>) -> Result<Outcome> {
    // The state is read under the transaction's lock, so a change another process just made isn't written over.
    let mut tx = Tx::begin(root, kind, what)?;
    let mut st = match state::load(root) {
        Ok(st) => st,
        Err(e) => {
            tx.rollback()?;
            return Err(e);
        }
    };
    let r = f(&mut tx, &mut st).and_then(|()| tx.write(state::FILE, &state::to_bytes(&st)?));
    match r {
        Ok(()) => {
            let rec = tx.commit()?;
            Ok(if rec.entries.is_empty() { Outcome::Nothing } else { Outcome::Done(rec.id) })
        }
        Err(e) => {
            tx.rollback()?;
            Err(e)
        }
    }
}

/// Downloads a mod, checks it, and unpacks it into `NeoUMM/staging/<id>`. Nothing in the game folder changes yet.
pub fn stage(g: &GameInstall, cfg: &ProviderConfig, slug: &str, branch: &Pick) -> Result<(Installed, String, Vec<String>)> {
    stage_with_progress(g, cfg, slug, branch, &mut |_| {})
}

fn stage_with_progress(g: &GameInstall, cfg: &ProviderConfig, slug: &str, branch: &Pick, progress: &mut dyn FnMut(InstallProgress)) -> Result<(Installed, String, Vec<String>)> {
    progress(InstallProgress::Downloading(None));
    let want = Want { os: g.platform.provider_os(), game_version: &g.version, branch };
    let (m, d) = provider::resolve(cfg, slug, &want)?;
    let (bytes, final_url) = provider::fetch_with_progress(&d.url, None, &mut |p| progress(InstallProgress::Downloading(Some(p))))?;
    progress(InstallProgress::Installing);
    let sha256 = crate::hash::sha256_bytes(&bytes);
    if let Some(expected) = &d.sha256
        && !expected.eq_ignore_ascii_case(&sha256)
    {
        bail!("{slug}: the download's sha256 {sha256} is not the {expected} the provider lists");
    }
    let file_name = final_url.split(['?', '#']).next().unwrap_or("").rsplit('/').next().unwrap_or(slug).to_string();
    let ex = crate::archive::extract(&bytes, &file_name, &data_prefix(g))?;
    let (id, ex) = unpack(g, ex, &m.name, &m.slug)?;
    let record = Installed {
        slug: m.slug.clone(),
        name: m.name.clone(),
        version: d.version.clone(),
        provider: cfg.id.clone(),
        source_url: final_url,
        sha256,
        loader: ex.loader,
        files: ex.files.into_iter().map(|(f, _)| f).collect(),
        installed: fsx::now_iso(),
        branch: d.branch,
        beta: d.beta,
    };
    Ok((record, id, d.deps))
}

/// Puts an extracted mod into `NeoUMM/staging/<id>`, laid out as it goes into the game folder. Nothing in the game
/// folder changes yet.
fn unpack(g: &GameInstall, mut ex: crate::archive::Extracted, name: &str, slug: &str) -> Result<(String, crate::archive::Extracted)> {
    if ex.loader == "melonloader" || ex.loader == "bepinex" {
        // Its own folder in Mods/, unless a UMM mod has that name (a mod with both builds): then a separate one.
        let mut folder = crate::archive::folder_name(name, slug);
        if layout::is_umm_folder(&join(&g.root, &format!("Mods/{folder}"))) {
            folder = format!("{folder} ({})", if ex.loader == "bepinex" { "BepInEx" } else { "MelonLoader" });
        }
        if ex.loader == "bepinex" {
            crate::archive::bepinex_into_folder(&mut ex.files, &folder, &data_prefix(g));
        } else {
            crate::archive::into_folder(&mut ex.files, &folder);
        }
    }
    if ex.files.iter().any(|(f, _)| {
        let l = f.to_ascii_lowercase();
        l == "neoumm" || l.starts_with("neoumm/") || l == "unitymodmanager" || l.starts_with("unitymodmanager/")
    }) {
        bail!("{slug}: the archive writes into the loader's own folders");
    }
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_millis();
    clean_staging(&g.root, now);
    // The slug comes from the provider: as a folder name it can't hold `/` or `..`, so it stays inside staging/.
    let id = format!("{now}-{}", crate::archive::folder_name(slug, "mod"));
    let dir = staging(&g.root).join(&id);
    for (rel, data) in &ex.files {
        fsx::atomic_write(&join(&dir, rel), data)?;
    }
    Ok((id, ex))
}

/// Removes what a failed install left in `NeoUMM/staging/`: entries over a day old (`<ms>-<slug>`) that no queued
/// change still needs. Younger ones may belong to an install another process is making now.
fn clean_staging(root: &Path, now: u128) {
    let queued: Vec<String> = pending::load(root).ops.into_iter().filter_map(|o| if let Op::Install { staged, .. } = o { Some(staged) } else { None }).collect();
    for e in fs::read_dir(staging(root)).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        let old = name.split('-').next().and_then(|ms| ms.parse::<u128>().ok()).is_some_and(|ms| ms + 86_400_000 < now);
        if old && !queued.contains(&name) {
            let _ = fs::remove_dir_all(e.path());
        }
    }
}

/// Where a mod installed from a file on this computer comes from (`Installed::provider`).
pub const LOCAL: &str = "local";

/// Installs a mod from a file on this computer (a zip or a DLL), laid out as a download would be. A UMM mod is named
/// by its `Info.json`; a MelonLoader mod by the file. The same mod already installed is replaced, as an update.
pub fn install_file(g: &GameInstall, path: &Path) -> Result<(String, Outcome)> {
    let (record, staged) = stage_file(g, path)?;
    let what = format!("{} {}", record.name, record.version).trim_end().to_string();
    let outcome = if g.running() {
        pending::push(&g.root, Op::Install { staged, record })?;
        Outcome::Pending
    } else {
        apply_install(&g.root, &staged, record)?
    };
    Ok((what, outcome))
}

/// [`install_file`]'s first half: the file unpacked into `NeoUMM/staging/<id>`, and its record.
pub fn stage_file(g: &GameInstall, path: &Path) -> Result<(Installed, String)> {
    let bytes = fs::read(path).with_context(|| format!("read {}", path.display()))?;
    let file_name = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    let ex = crate::archive::extract(&bytes, &file_name, &data_prefix(g))?;
    let stem = Path::new(&file_name).file_stem().and_then(|s| s.to_str()).unwrap_or(&file_name).to_string();
    // A UMM mod's Info.json (the first one): Id, DisplayName, Version.
    let info = (ex.loader == "umm")
        .then(|| ex.files.iter().find(|(f, _)| f.matches('/').count() == 2 && f.to_ascii_lowercase().ends_with("/info.json")))
        .flatten()
        .and_then(|(_, d)| serde_json::from_slice::<serde_json::Value>(fsx::strip_bom(d)).ok());
    let field = |k: &str| info.as_ref().and_then(|v| v[k].as_str()).map(str::to_string).filter(|s| !s.is_empty());
    let name = field("DisplayName").map(|n| layout::plain(&n)).filter(|n| !n.is_empty()).or(field("Id")).unwrap_or(stem.clone());
    let slug: String = field("Id")
        .unwrap_or(stem)
        .to_lowercase()
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.') { c } else { '-' })
        .collect();
    let slug = if slug.trim_matches(['-', '.']).is_empty() { "mod".to_string() } else { slug };
    let (staged, ex) = unpack(g, ex, &name, &slug)?;
    let record = Installed {
        slug,
        name,
        version: field("Version").unwrap_or_default(),
        provider: LOCAL.into(),
        source_url: file_name,
        sha256: crate::hash::sha256_bytes(&bytes),
        loader: ex.loader,
        files: ex.files.into_iter().map(|(f, _)| f).collect(),
        installed: fsx::now_iso(),
        branch: String::new(),
        beta: false,
    };
    Ok((record, staged))
}

/// `__gamename__` in archives: the name in front of `_Data`.
pub fn data_prefix(g: &GameInstall) -> String {
    let mut stems: Vec<String> = fs::read_dir(&g.root)
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| e.file_name().to_str()?.strip_suffix("_Data").map(str::to_string))
        .filter(|n| {
            join(&g.root, &format!("{n}_Data/Managed")).is_dir()
                || join(&g.root, &format!("{n}_Data/il2cpp_data")).is_dir()
                || join(&g.root, &format!("{n}_Data/globalgamemanagers")).is_file()
        })
        .collect();
    stems.sort();
    stems.into_iter().next().unwrap_or_else(|| g.name.clone())
}

/// Installs (or updates) a mod from a branch and, first, the dependencies it lists that aren't installed. The mod
/// follows that branch from then on, so this is also how an installed mod changes branch.
pub fn install(g: &GameInstall, cfg: &ProviderConfig, slug: &str, branch: &Pick) -> Result<Vec<(String, Outcome)>> {
    install_with_progress(g, cfg, slug, branch, |_| {})
}

#[derive(Clone, Copy)]
pub enum InstallProgress {
    Downloading(Option<u8>),
    Installing,
}

pub fn install_with_progress(g: &GameInstall, cfg: &ProviderConfig, slug: &str, branch: &Pick, mut progress: impl FnMut(InstallProgress)) -> Result<Vec<(String, Outcome)>> {
    let mut done = Vec::new();
    install_rec(g, cfg, slug, branch, &mut Vec::new(), &mut done, &mut progress)?;
    Ok(done)
}

fn install_rec(g: &GameInstall, cfg: &ProviderConfig, slug: &str, branch: &Pick, seen: &mut Vec<String>, done: &mut Vec<(String, Outcome)>, progress: &mut dyn FnMut(InstallProgress)) -> Result<()> {
    if seen.iter().any(|s| s.eq_ignore_ascii_case(slug)) {
        return Ok(());
    }
    seen.push(slug.to_string());
    let (record, staged, deps) = stage_with_progress(g, cfg, slug, branch, progress)?;
    for dep in deps {
        if state::load(&g.root)?.find(&dep).is_none() {
            install_rec(g, cfg, &dep, &Pick::Default, seen, done, progress).with_context(|| format!("dependency {dep} of {slug}"))?;
        }
    }
    let name = format!("{} {}", record.name, record.version);
    let outcome = if g.running() {
        pending::push(&g.root, Op::Install { staged, record })?;
        Outcome::Pending
    } else {
        apply_install(&g.root, &staged, record)?
    };
    done.push((name, outcome));
    Ok(())
}

/// Moves a staged install into the game folder. An older version of the same mod is replaced; files it had that
/// the new one doesn't are removed; a mod that was off stays off.
pub fn apply_install(root: &Path, staged: &str, record: Installed) -> Result<Outcome> {
    let staged = fsx::safe_rel(staged)?;
    if staged.contains('/') {
        bail!("unsafe staged id: {staged}");
    }
    let dir = staging(root).join(&staged);
    if !dir.is_dir() {
        // Installed already, by a run that stopped before it could take the install off the queue.
        if state::load(root)?.find(&record.slug).is_some_and(|m| m.sha256 == record.sha256 && m.version == record.version) {
            return Ok(Outcome::Nothing);
        }
        bail!("staged files for {} are gone", record.slug);
    }
    let what = format!("Install {} {}", record.name, record.version);
    let out = transact(root, "install", &what, |tx, st| {
        let old = st.find(&record.slug).cloned();
        let was_off: Vec<String> = old.iter().flat_map(Installed::keys).filter(|k| !layout::is_enabled(root, k)).collect();
        if let Some(old) = &old {
            let gone: Vec<String> = old.files.iter().filter(|f| !record.files.contains(f)).cloned().collect();
            remove_files(tx, st, &gone, &old.slug)?;
        }
        let disabled: Vec<String> = record.files.iter().map(|f| format!("{f}{DISABLED}")).collect();
        tx.remove_many(&disabled)?;
        let staged: Vec<(&str, Vec<u8>)> = record
            .files
            .iter()
            .map(|f| Ok((f.as_str(), fs::read(join(&dir, f)).with_context(|| format!("read staged {f}"))?)))
            .collect::<Result<_>>()?;
        let writes: Vec<(&str, &[u8])> = staged.iter().map(|(f, b)| (*f, b.as_slice())).collect();
        tx.write_many(&writes)?;
        for k in record.keys().iter().filter(|k| was_off.contains(k)) {
            toggle_in(tx, k, false)?;
        }
        st.mods.retain(|m| !m.slug.eq_ignore_ascii_case(&record.slug));
        st.mods.push(record.clone());
        Ok(())
    })?;
    let _ = fs::remove_dir_all(&dir);
    Ok(out)
}

// Removes an install's files that no other install also wrote. Files under `UserData/` are settings and stay.
fn remove_files(tx: &mut Tx, st: &State, files: &[String], slug: &str) -> Result<()> {
    let mut dirs = Vec::new();
    for f in files.iter().filter(|f| !f.starts_with("UserData/") && st.owners(f, slug) == 0) {
        tx.remove(f)?;
        tx.remove(&format!("{f}{DISABLED}"))?;
        let mut p = Path::new(f).parent();
        // A loader's own top-level folders stay; one a mod brought (Qt's `platforms/`) goes once empty.
        let kept = |d: &Path| d.components().count() == 1 && { let n = d.to_string_lossy(); ["Mods", "UMMMods", "Plugins", "UserLibs", "UserData", "BepInEx"].contains(&n.as_ref()) || n.ends_with("_Data") };
        while let Some(d) = p.filter(|d| !d.as_os_str().is_empty() && !kept(d) && *d != Path::new("BepInEx/plugins")) {
            dirs.push(d.to_string_lossy().replace('\\', "/"));
            p = d.parent();
        }
    }
    dirs.sort_by_key(|d| std::cmp::Reverse(d.len()));
    dirs.dedup();
    for d in dirs {
        let p = join(tx.root(), &d);
        if p.is_dir() && fs::read_dir(&p)?.next().is_none() {
            tx.remove(&d)?;
        }
    }
    Ok(())
}

/// Removes a mod: an installed one by slug, or any mod in the folder by its key.
pub fn uninstall(g: &GameInstall, target: &str) -> Result<Outcome> {
    if g.running() {
        pending::push(&g.root, Op::Uninstall { key: target.into() })?;
        return Ok(Outcome::Pending);
    }
    uninstall_now(&g.root, target)
}

fn uninstall_now(root: &Path, target: &str) -> Result<Outcome> {
    let st = state::load(root)?;
    let managed = st.find(target).or_else(|| st.slug_of_key(target)).cloned();
    if let Some(m) = managed {
        return transact(root, "uninstall", &format!("Remove {} {}", m.name, m.version), |tx, st| {
            remove_files(tx, st, &m.files, &m.slug)?;
            // What the mod put in its folder beside its own files (a library it unpacked) goes with it,
            // unless another managed mod still owns files inside that folder.
            for k in m.keys().iter().filter(|k| (k.starts_with("Mods/") || k.starts_with("UMMMods/")) && join(root, k).is_dir()) {
                let prefix = format!("{k}/");
                if !st.mods.iter().any(|o| o.slug != m.slug && o.files.iter().any(|f| f.starts_with(&prefix))) {
                    tx.remove(k)?;
                }
            }
            st.mods.retain(|x| x.slug != m.slug);
            Ok(())
        });
    }
    let key = fsx::safe_rel(target)?;
    if layout::scan(root).iter().all(|m| m.key != key) {
        bail!("no mod {target}");
    }
    transact(root, "uninstall", &format!("Remove {key}"), |tx, st| {
        remove_files(tx, st, std::slice::from_ref(&key), target)
    })
}

/// Turns a mod on or off by renaming its switch file (`Info.json` or the DLL) to or from `.disabled`.
pub fn set_enabled(g: &GameInstall, key: &str, on: bool) -> Result<Outcome> {
    if g.running() {
        pending::push(&g.root, Op::Toggle { key: key.into(), enabled: on })?;
        return Ok(Outcome::Pending);
    }
    toggle_now(&g.root, key, on)
}

fn toggle_now(root: &Path, key: &str, on: bool) -> Result<Outcome> {
    let what = format!("{} {key}", if on { "Enable" } else { "Disable" });
    transact(root, "toggle", &what, |tx, _| toggle_in(tx, key, on))
}

pub fn toggle_in(tx: &mut Tx, key: &str, on: bool) -> Result<()> {
    let file = layout::switch_file(tx.root(), key);
    let off = format!("{file}{DISABLED}");
    let (from, to) = if on { (off, file) } else { (file, off) };
    if join(tx.root(), &from).exists() && !join(tx.root(), &to).exists() {
        tx.rename(&from, &to)?;
    }
    Ok(())
}

/// Saves the mod folders as they are now (mods, which are off, their settings) as a profile, and makes it active.
/// The first profile saved is also kept as `main`, so the setup before profiles can be switched back to.
pub fn profile_save(g: &GameInstall, name: &str) -> Result<Outcome> {
    let out = transact(&g.root, "profile", &format!("Save profile {name}"), |_, st| {
        let live = snapshot::scan(&g.root, cached(&g.root, st).as_ref())?;
        let p = profile_of(&g.root, st, snapshot::commit(&g.root, &live)?);
        if st.profiles.is_empty() {
            st.profiles.insert(MAIN_PROFILE.to_string(), p.clone());
        }
        st.profiles.insert(name.to_string(), p);
        st.active_profile = Some(name.to_string());
        Ok(())
    })?;
    snapshot::gc(&g.root)?;
    Ok(out)
}

/// The profile a game folder starts with.
pub const MAIN_PROFILE: &str = "main";

// The active profile's snapshot, whose hashes spare rehashing unchanged files.
fn cached(root: &Path, st: &State) -> Option<snapshot::Manifest> {
    let id = st.active_profile.as_ref().and_then(|a| st.profiles.get(a)).and_then(|p| p.snapshot.as_ref())?;
    snapshot::load(root, id).ok()
}

fn profile_of(root: &Path, st: &State, id: String) -> Profile {
    let found = layout::scan(root);
    Profile {
        off: found.iter().filter(|m| !m.enabled).map(|m| m.key.clone()).collect(),
        mods: Some(found.into_iter().map(|m| m.key).collect()),
        snapshot: Some(id),
        records: st.mods.clone(),
        vanilla_umm: st.vanilla_umm,
    }
}

/// Switches the game folder between NeoUMM and official latest Unity Mod Manager (saved on the active profile too).
pub fn set_vanilla_umm(g: &GameInstall, enabled: bool, boot: &dyn Fn() -> crate::game::BootstrapPlan) -> Result<Outcome> {
    if enabled {
        crate::vanilla_umm::validate_game(g)?;
    }
    if g.running() {
        pending::push(&g.root, Op::VanillaUmm { enabled })?;
        return Ok(Outcome::Pending);
    }
    set_vanilla_umm_now(g, enabled, boot, false, true)
}

/// Reinstalls or updates official Unity Mod Manager to the latest release (bypassing cache).
pub fn update_vanilla_umm(g: &GameInstall) -> Result<Outcome> {
    crate::vanilla_umm::validate_game(g)?;
    if g.running() {
        pending::push(&g.root, Op::Runtime)?;
        return Ok(Outcome::Pending);
    }
    let dummy = || crate::game::BootstrapPlan { version: String::new(), files: Vec::new(), launch_option: None, dotnet: None };
    set_vanilla_umm_now(g, true, &dummy, true, true)
}

fn set_vanilla_umm_now(
    g: &GameInstall,
    enabled: bool,
    boot: &dyn Fn() -> crate::game::BootstrapPlan,
    force_refresh: bool,
    relocate: bool,
) -> Result<Outcome> {
    if g.running() {
        bail!("close the game before switching the loader");
    }
    if enabled {
        crate::vanilla_umm::validate_game(g)?;
    }
    let cur = state::load(&g.root)?;
    let installed_ok = if enabled {
        crate::vanilla_umm::installed_version(&g.root, g.platform).is_some()
    } else {
        join(&g.root, "UnityModManager/UnityModManager.dll").is_file()
    };
    if !force_refresh && cur.vanilla_umm == enabled && installed_ok {
        if relocate && crate::sync_data_location(&g.root)? {
            return Ok(Outcome::Done("relocate".into()));
        }
        return Ok(Outcome::Nothing);
    }
    // Fetch official UMM before locking the game folder so network errors fail cleanly.
    let archive = if enabled { Some(crate::vanilla_umm::fetch_archive(force_refresh)?) } else { None };
    let what = match (&archive, force_refresh) {
        (Some(a), true) if !a.version.is_empty() => format!("Update Vanilla UMM to {}", a.version),
        (Some(a), _) if !a.version.is_empty() => format!("Enable Vanilla UMM mode ({})", a.version),
        (Some(_), _) => "Enable Vanilla UMM mode".into(),
        (None, _) => "Disable Vanilla UMM mode (restore NeoUMM)".into(),
    };
    let out = transact(&g.root, "vanilla-umm", &what, |tx, st| {
        match &archive {
            Some(a) => crate::vanilla_umm::install_archive_in_tx(tx, g, a)?,
            None => crate::vanilla_umm::uninstall_in_tx(tx, g, &boot())?,
        }
        st.vanilla_umm = enabled;
        if let Some(active) = st.active_profile.clone()
            && let Some(p) = st.profiles.get_mut(&active)
        {
            p.vanilla_umm = enabled;
        }
        Ok(())
    })?;
    if relocate {
        crate::sync_data_location(&g.root)?;
    }
    Ok(out)
}

/// Switches to a profile. The active one first takes in the mod folders as they are now, so nothing done since
/// saving it is lost; then the folders (and loader mode, NeoUMM vs Vanilla UMM) become the other profile's.
pub fn profile_apply(g: &GameInstall, name: &str, boot: &dyn Fn() -> crate::game::BootstrapPlan) -> Result<Outcome> {
    if let Some(want) = state::load(&g.root)?.profiles.get(name)
        && want.vanilla_umm
    {
        crate::vanilla_umm::validate_game(g)?;
    }
    if g.running() {
        pending::push(&g.root, Op::Profile { name: name.into() })?;
        return Ok(Outcome::Pending);
    }
    profile_apply_now(g, name, boot, true)
}

fn profile_apply_now(
    g: &GameInstall,
    name: &str,
    boot: &dyn Fn() -> crate::game::BootstrapPlan,
    relocate: bool,
) -> Result<Outcome> {
    let root = &g.root;
    let cur = state::load(root)?;
    if cur.active_profile.as_deref() == Some(name) {
        if relocate && crate::sync_data_location(root)? {
            return Ok(Outcome::Done("relocate".into()));
        }
        return Ok(Outcome::Nothing);
    }
    let want_preview = cur.profiles.get(name).ok_or_else(|| anyhow!("no profile {name}"))?;
    let need_vanilla = want_preview.vanilla_umm && (!cur.vanilla_umm || crate::vanilla_umm::installed_version(root, g.platform).is_none());
    let archive = if need_vanilla {
        crate::vanilla_umm::validate_game(g)?;
        Some(crate::vanilla_umm::fetch_archive(false)?)
    } else {
        None
    };
    let out = transact(root, "profile", &format!("Switch to profile {name}"), |tx, st| {
        let want = st.profiles.get(name).cloned().ok_or_else(|| anyhow!("no profile {name}"))?;
        let live = snapshot::scan(root, cached(root, st).as_ref())?;
        let id = snapshot::commit(root, &live)?;
        if let Some(active) = st.active_profile.clone().filter(|a| st.profiles.contains_key(a)) {
            let p = profile_of(root, st, id);
            st.profiles.insert(active, p);
        }
        match &want.snapshot {
            Some(target) => {
                snapshot::checkout(tx, &live, target)?;
                st.mods = want.records.clone();
            }
            // Saved by an older installer: only which mods are off.
            None => {
                for m in layout::scan(root) {
                    let on = !want.off.contains(&m.key);
                    if m.enabled != on {
                        toggle_in(tx, &m.key, on)?;
                    }
                }
            }
        }
        if want.vanilla_umm {
            if !st.vanilla_umm || crate::vanilla_umm::installed_version(root, g.platform).is_none() {
                let arch = match &archive {
                    Some(a) => a,
                    None => bail!("official UMM archive was not loaded"),
                };
                crate::vanilla_umm::install_archive_in_tx(tx, g, arch)?;
            }
        } else if st.vanilla_umm {
            crate::vanilla_umm::uninstall_in_tx(tx, g, &boot())?;
        }
        st.vanilla_umm = want.vanilla_umm;
        st.active_profile = Some(name.to_string());
        Ok(())
    })?;
    snapshot::gc(root)?;
    if relocate {
        crate::sync_data_location(root)?;
    }
    Ok(out)
}

/// Deletes a profile that isn't active.
pub fn profile_delete(g: &GameInstall, name: &str) -> Result<Outcome> {
    let out = transact(&g.root, "profile", &format!("Delete profile {name}"), |_, st| {
        if st.active_profile.as_deref() == Some(name) {
            bail!("{name} is the active profile; switch to another first");
        }
        st.profiles.remove(name).ok_or_else(|| anyhow!("no profile {name}"))?;
        Ok(())
    })?;
    snapshot::gc(&g.root)?;
    Ok(out)
}

/// Applies what `pending.json` holds. The game must be closed. Stops at the first failure and keeps the rest queued.
/// `at_boot`: the game itself asks while starting, before it loads a mod. Its runtime is in use, so a queued runtime
/// update stays queued.
pub fn apply_pending(g: &GameInstall, boot: &dyn Fn() -> crate::game::BootstrapPlan, at_boot: bool) -> Result<usize> {
    if !at_boot && g.running() {
        bail!("the game is still running");
    }
    let res = {
        let _lock = pending::lock(&g.root)?;
        let mut ops = pending::load(&g.root).ops;
        let st_boot = if at_boot { state::load(&g.root).ok() } else { None };
        let defer_at_boot = |o: &Op| match o {
            Op::Runtime | Op::VanillaUmm { .. } => true,
            Op::Profile { name } => st_boot
                .as_ref()
                .and_then(|st| st.profiles.get(name).map(|p| p.vanilla_umm != st.vanilla_umm))
                .unwrap_or(false),
            _ => false,
        };
        let kept: Vec<Op> = if at_boot { ops.iter().filter(|o| defer_at_boot(o)).cloned().collect() } else { Vec::new() };
        ops.retain(|o| !at_boot || !defer_at_boot(o));
        // What is left goes back to disk after every change, so a process killed halfway doesn't apply one twice.
        let save = |rest: &[Op]| -> Result<()> {
            let left = [rest, &kept[..]].concat();
            if left.is_empty() { pending::clear(&g.root) } else { fsx::write_json(&pending::path(&g.root), &pending::Pending { schema: crate::SCHEMA, ops: left }) }
        };
        let mut applied = Ok(ops.len());
        for (i, op) in ops.iter().enumerate() {
            let r = match op {
                Op::Install { staged, record } => apply_install(&g.root, staged, record.clone()),
                Op::Uninstall { key } => uninstall_now(&g.root, key),
                Op::Toggle { key, enabled } => toggle_now(&g.root, key, *enabled),
                Op::Profile { name } => profile_apply_now(g, name, boot, false),
                Op::VanillaUmm { enabled } => set_vanilla_umm_now(g, *enabled, boot, false, false),
                Op::Runtime => {
                    if state::load(&g.root).is_ok_and(|st| st.vanilla_umm) {
                        set_vanilla_umm_now(g, true, boot, true, false)
                    } else {
                        crate::game::update_runtime_now(g, &boot())
                    }
                }
            };
            if let Err(e) = r {
                save(&ops[i..])?;
                applied = Err(e.context("applying a pending change"));
                break;
            }
            save(&ops[i + 1..])?;
        }
        if applied.is_ok() {
            save(&[])?;
        }
        applied
    };
    // Relocate after releasing `pending.lock` so Windows does not block moving/deleting the data directory.
    if !at_boot {
        match &res {
            Ok(_) => {
                crate::sync_data_location(&g.root)?;
            }
            Err(_) => {
                let _ = crate::sync_data_location(&g.root);
            }
        }
    }
    res
}

#[derive(Default)]
pub struct ModCheck {
    pub updates: Vec<(Installed, String)>,
    pub branches: Vec<(Installed, String, Vec<Branch>)>,
    pub errors: Vec<String>,
}

/// Read each provider's list once for both the branch picker and available updates.
pub fn check_mods(g: &GameInstall, providers: &[ProviderConfig], installed: &[Installed]) -> ModCheck {
    let mut out = ModCheck::default();
    let queued = pending::load(&g.root);
    for p in providers.iter().filter(|p| p.enabled && installed.iter().any(|m| m.provider == p.id)) {
        let remote = match provider::list(p, &g.module, "") {
            Ok(list) => list,
            Err(e) => {
                out.errors.push(format!("{}: {e:#}", p.name));
                continue;
            }
        };
        for m in installed.iter().filter(|m| m.provider == p.id) {
            let Some(r) = remote.iter().find(|r| r.slug.eq_ignore_ascii_case(&m.slug)) else { continue };
            let branch = m.branch_of(&r.branches);
            if r.branches.len() > 1 {
                let on = branch.map(|b| b.name.clone()).unwrap_or_default();
                out.branches.push((m.clone(), on, r.branches.clone()));
            }
            if queued.ops.iter().any(|op| matches!(op, Op::Install { record, .. } if record.slug.eq_ignore_ascii_case(&m.slug))) {
                continue;
            }
            let to = match m.pick() {
                Pick::Default => r.has_update(branch, &m.version).then(|| r.version.clone()),
                // A branch numbers its versions its own way (0.3.4-INDEV beside 0.4.1-BETA), so they can't be ordered
                // against the default's: an update is whatever the branch gives now that isn't installed.
                pick => {
                    let want = Want { os: g.platform.provider_os(), game_version: &g.version, branch: &pick };
                    match provider::resolve(p, &m.slug, &want) {
                        Ok((_, d)) => (!d.version.eq_ignore_ascii_case(&m.version)).then_some(d.version),
                        Err(e) => {
                            out.errors.push(format!("{}: {e:#}", m.name));
                            continue;
                        }
                    }
                }
            };
            out.updates.extend(to.map(|v| (m.clone(), v)));
        }
    }
    out
}

/// Where a recorded file is after the transaction's moves, whether it was on or off (`.disabled`) when moved.
fn follow(tx: &Tx, f: &str) -> String {
    let off = format!("{f}{DISABLED}");
    match tx.follow(&off) {
        moved if moved != off => moved.strip_suffix(DISABLED).unwrap_or(&moved).to_string(),
        _ => tx.follow(f),
    }
}

/// Adopts the mods the modlist.org app recorded in `modlist_installed.json`, so they can be updated and removed
/// here. Paths the migration moved (`UMMMods/` → `Mods/`, `Mods/X.dll` → `Mods/X/X.dll`) are followed, in
/// `state.lock` too; files that are gone are dropped.
pub fn adopt_flutter(tx: &mut Tx) -> Result<()> {
    let root = tx.root().to_path_buf();
    let mut st = fsx::read_json::<crate::state::State>(&state::path(&root)).unwrap_or_default();
    for m in &mut st.mods {
        m.files = m.files.iter().map(|f| follow(tx, f)).collect();
    }
    st.mods.retain(|m| {
        m.files.is_empty()
            || m.files.iter().any(|f| join(&root, f).is_file() || join(&root, &format!("{f}{DISABLED}")).is_file())
    });
    let list = fsx::read_json::<Vec<serde_json::Value>>(&root.join("modlist_installed.json")).unwrap_or_default();
    let listed = |m: &serde_json::Value| m["installedFiles"].as_array().into_iter().flatten()
        .filter_map(|f| fsx::safe_rel(f.as_str()?).ok()).collect::<Vec<_>>();
    let mut owners = std::collections::HashMap::new();
    for f in list.iter().flat_map(listed).filter(|f| f.starts_with("UserLibs/")) {
        *owners.entry(f).or_insert(0) += 1;
    }
    for m in list {
        let slug = m["slug"].as_str().unwrap_or_default().to_lowercase();
        if slug.is_empty() || st.find(&slug).is_some() {
            continue;
        }
        let paths = listed(&m);
        let shared = |f: &str| owners.get(f).is_some_and(|&count| count > 1);
        let mut folders: Vec<_> = paths.iter().filter(|f| !shared(f))
            .filter_map(|f| layout::key_of(&follow(tx, f)))
            .filter(|k| k.starts_with("Mods/") && join(&root, k).is_dir()).collect();
        folders.sort();
        folders.dedup();
        let mut files = Vec::new();
        for original in paths {
            let mut f = follow(tx, &original);
            let suffix = if join(&root, &f).is_file() { "" } else { DISABLED };
            let source = join(&root, &format!("{f}{suffix}"));
            if !source.is_file() {
                continue;
            }
            // Give each mod its own copy, as a fresh install does. A shared DLL must not claim another mod's folder.
            if shared(&original) && f.starts_with("Mods/") {
                let [folder] = folders.as_slice() else { continue };
                let dest = format!("{folder}/{}", &original["UserLibs/".len()..]);
                if dest != f {
                    if !join(&root, &dest).exists() && !join(&root, &format!("{dest}{DISABLED}")).exists() {
                        tx.write(&format!("{dest}{suffix}"), &fs::read(source)?)?;
                    }
                    f = dest;
                }
            }
            files.push(f);
        }
        if files.is_empty() {
            continue;
        }
        st.mods.push(Installed {
            loader: if files.iter().any(|f| f.rsplit('/').next().is_some_and(|b| b.eq_ignore_ascii_case("info.json"))) { "umm" } else { "melonloader" }.into(),
            slug: if slug == "ummbridge" { "ummcompat".into() } else { slug },
            name: m["name"].as_str().unwrap_or_default().into(),
            version: m["version"].as_str().unwrap_or_default().into(),
            provider: "modlist".into(),
            source_url: String::new(),
            sha256: String::new(),
            files,
            installed: m["installedAt"].as_str().unwrap_or_default().into(),
            branch: String::new(),
            beta: m["isBeta"].as_bool().unwrap_or(false),
        });
    }
    // Migrating installs NeoUMM runtime, so clear any stale vanilla_umm flag.
    st.vanilla_umm = false;
    if let Some(active) = st.active_profile.clone()
        && let Some(p) = st.profiles.get_mut(&active)
    {
        p.vanilla_umm = false;
    }
    tx.write(state::FILE, &state::to_bytes(&st)?)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{Platform, Runtime};

    fn game(root: &Path) -> GameInstall {
        GameInstall {
            module: "test".into(),
            name: "Test".into(),
            official: false,
            appid: String::new(),
            root: root.into(),
            store: "manual".into(),
            branch: None,
            platform: Platform::Linux,
            version: "3.4.0".into(),
            runtime: Runtime::Mono,
            processes: vec!["neoumm-no-such-process".into()],
        }
    }

    fn stage_files(root: &Path, id: &str, files: &[(&str, &str)]) -> Installed {
        for (f, c) in files {
            fsx::atomic_write(&join(&staging(root).join(id), f), c.as_bytes()).unwrap();
        }
        Installed {
            slug: id.into(),
            name: id.into(),
            version: "1.0".into(),
            provider: "test".into(),
            source_url: String::new(),
            sha256: String::new(),
            loader: "umm".into(),
            files: files.iter().map(|(f, _)| f.to_string()).collect(),
            installed: String::new(),
            branch: String::new(),
        beta: false,
        }
    }

    #[test]
    fn install_toggle_update_uninstall_and_revert() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        let a = stage_files(root, "a", &[("Mods/A/Info.json", "{\"Id\":\"A\"}"), ("Mods/A/A.dll", "1"), ("UserLibs/L.dll", "l")]);
        let first = match apply_install(root, "a", a).unwrap() {
            Outcome::Done(id) => id,
            o => panic!("{o:?}"),
        };
        let b = stage_files(root, "b", &[("Mods/B.dll", "b"), ("UserLibs/L.dll", "l")]);
        apply_install(root, "b", b).unwrap();
        // Settings the mod writes while the game runs.
        fs::write(root.join("Mods/A/Settings.xml"), "<s/>").unwrap();

        set_enabled(&g, "Mods/A", false).unwrap();
        assert!(root.join("Mods/A/Info.json.disabled").is_file());

        // An update that drops a file: still off, the dropped file is gone, settings stay.
        let mut a2 = stage_files(root, "a2", &[("Mods/A/Info.json", "{\"Id\":\"A\",\"Version\":\"2\"}")]);
        a2.slug = "a".into();
        a2.version = "2.0".into();
        apply_install(root, "a2", a2).unwrap();
        assert!(!root.join("Mods/A/A.dll").exists());
        assert!(root.join("Mods/A/Info.json.disabled").is_file());
        assert!(root.join("Mods/A/Settings.xml").is_file());
        // L.dll is still needed by b.
        assert!(root.join("UserLibs/L.dll").is_file());

        uninstall(&g, "a").unwrap();
        assert!(!root.join("Mods/A").exists());
        assert!(root.join("UserLibs/L.dll").is_file());
        assert_eq!(state::load(root).unwrap().mods.len(), 1);
        uninstall(&g, "b").unwrap();
        assert!(!root.join("UserLibs/L.dll").exists());
        assert!(state::load(root).unwrap().mods.is_empty());

        crate::journal::revert(root, &first).unwrap();
        assert!(!root.join("Mods/A").exists() || fsx::files_under(&root.join("Mods/A")) == ["Settings.xml"]);
        assert!(state::load(root).unwrap().mods.is_empty());
    }

    #[test]
    fn a_mod_deleted_by_hand_is_not_installed() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        apply_install(root, "a", stage_files(root, "a", &[("Mods/A/Info.json", "{\"Id\":\"A\"}"), ("Mods/A/A.dll", "1")])).unwrap();
        apply_install(root, "b", stage_files(root, "b", &[("Mods/B.dll", "b")])).unwrap();
        // Off still counts: only its main file is renamed.
        set_enabled(&g, "Mods/B.dll", false).unwrap();
        fs::remove_dir_all(root.join("Mods/A")).unwrap();
        let slugs: Vec<String> = state::load(root).unwrap().mods.into_iter().map(|m| m.slug).collect();
        assert_eq!(slugs, ["b"]);
        // Installed again, not skipped as already there.
        assert!(matches!(apply_install(root, "a", stage_files(root, "a", &[("Mods/A/Info.json", "{\"Id\":\"A\"}")])).unwrap(), Outcome::Done(_)));
        assert!(root.join("Mods/A/Info.json").is_file());
    }

    #[test]
    fn profiles_switch_mod_sets() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        fs::create_dir_all(root.join("Mods/A")).unwrap();
        fs::write(root.join("Mods/A/Info.json"), "{}").unwrap();
        fs::write(root.join("Mods/B.dll"), "b").unwrap();
        profile_save(&g, "casual").unwrap();
        set_enabled(&g, "Mods/B.dll", false).unwrap();
        profile_save(&g, "tournament").unwrap();
        profile_apply(&g, "casual", &|| unreachable!()).unwrap();
        assert!(root.join("Mods/B.dll").is_file());
        profile_apply(&g, "tournament", &|| unreachable!()).unwrap();
        assert!(root.join("Mods/B.dll.disabled").is_file());
        assert!(root.join("Mods/A/Info.json").is_file());
    }

    #[test]
    fn a_provider_slug_stays_inside_staging() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let ex = crate::archive::Extracted { loader: "umm".into(), files: vec![("Mods/X/Info.json".into(), b"{}".to_vec())] };
        let (id, _) = unpack(&game(root), ex, "X", "../../../../escape").unwrap();
        assert!(!id.contains(['/', '\\']) && !id.contains(".."), "{id}");
        assert!(staging(root).join(&id).join("Mods/X/Info.json").is_file());
    }

    #[test]
    fn a_queue_cut_short_after_an_install_goes_on() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        let a = stage_files(root, "a", &[("Mods/A/Info.json", "{\"Id\":\"A\"}")]);
        pending::push(root, Op::Install { staged: "a".into(), record: a.clone() }).unwrap();
        pending::push(root, Op::Toggle { key: "Mods/A".into(), enabled: false }).unwrap();
        // The run that installed it was killed before it took the install off the queue.
        apply_install(root, "a", a).unwrap();
        assert_eq!(apply_pending(&g, &|| unreachable!(), false).unwrap(), 2);
        assert!(root.join("Mods/A/Info.json.disabled").is_file());
        assert!(!root.join(pending::FILE).exists());
    }

    #[test]
    fn pending_changes_wait_for_the_game_to_close() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        fs::create_dir_all(root.join("Mods")).unwrap();
        fs::write(root.join("Mods/B.dll"), "b").unwrap();
        let mut g = game(root);
        // This test process stands in for the running game.
        g.processes = vec![std::env::current_exe().unwrap().file_name().unwrap().to_string_lossy().into_owned()];
        assert_eq!(set_enabled(&g, "Mods/B.dll", false).unwrap(), Outcome::Pending);
        assert!(root.join("Mods/B.dll").is_file());
        assert!(apply_pending(&g, &|| unreachable!(), false).is_err());
        g.processes = vec!["neoumm-no-such-process".into()];
        assert_eq!(apply_pending(&g, &|| unreachable!(), false).unwrap(), 1);
        assert!(root.join("Mods/B.dll.disabled").is_file());
        assert!(!root.join(pending::FILE).exists());
    }

    #[test]
    fn data_prefix_finds_mono_and_il2cpp_data_dirs() {
        // Mono game: has <name>_Data/Managed
        let t = tempfile::tempdir().unwrap();
        fs::create_dir_all(t.path().join("MyGame_Data/Managed")).unwrap();
        assert_eq!(data_prefix(&game(t.path())), "MyGame");

        // IL2CPP game: has <name>_Data/il2cpp_data (no Managed/)
        let t = tempfile::tempdir().unwrap();
        fs::create_dir_all(t.path().join("Il2CppGame_Data/il2cpp_data")).unwrap();
        assert_eq!(data_prefix(&game(t.path())), "Il2CppGame");

        // IL2CPP game with only globalgamemanagers
        let t = tempfile::tempdir().unwrap();
        fs::create_dir_all(t.path().join("MinimalGame_Data")).unwrap();
        fs::write(t.path().join("MinimalGame_Data/globalgamemanagers"), b"ggm").unwrap();
        assert_eq!(data_prefix(&game(t.path())), "MinimalGame");

        // Fallback to game name when no _Data folder exists
        let t = tempfile::tempdir().unwrap();
        assert_eq!(data_prefix(&game(t.path())), "Test");
    }

    #[test]
    fn unpack_rejects_loader_folders_case_insensitively() {
        let t = tempfile::tempdir().unwrap();
        let g = game(t.path());
        for bad in ["neoumm/state.lock", "NeoUMM/state.lock", "unitymodmanager/UnityModManager.dll", "UnityModManager/foo.dll"] {
            let ex = crate::archive::Extracted { loader: "melonloader".into(), files: vec![(bad.into(), b"x".to_vec())] };
            assert!(unpack(&g, ex, "Evil", "evil").is_err(), "expected {bad} to be rejected");
        }
    }

    #[test]
    fn uninstall_removes_legacy_folders_and_revert_restores_settings() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        let a = stage_files(root, "a", &[("UMMMods/A/Info.json", "{}"), ("UserData/A/settings", "keep")]);
        apply_install(root, "a", a).unwrap();
        fs::write(root.join("UMMMods/A/Settings.xml"), "saved").unwrap();
        let Outcome::Done(id) = uninstall(&g, "UMMMods/A").unwrap() else { panic!() };
        assert!(!root.join("UMMMods/A").exists());
        assert!(root.join("UserData/A/settings").is_file());
        crate::journal::revert(root, &id).unwrap();
        assert_eq!(fs::read_to_string(root.join("UMMMods/A/Settings.xml")).unwrap(), "saved");
        assert!(root.join("UMMMods/A/Info.json").is_file());
    }

    #[test]
    fn uninstall_manual_plugin_prunes_only_empty_subfolders() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        let plugins = root.join("BepInEx/plugins");
        fs::create_dir_all(plugins.join("Pack/A")).unwrap();
        fs::write(plugins.join("Pack/A/A.dll.disabled"), "a").unwrap();
        fs::write(plugins.join("Pack/B.dll"), "b").unwrap();
        uninstall(&g, "BepInEx/plugins/Pack/A/A.dll").unwrap();
        assert!(!plugins.join("Pack/A").exists());
        assert!(plugins.join("Pack/B.dll").is_file());
        uninstall(&g, "BepInEx/plugins/Pack/B.dll").unwrap();
        assert!(!plugins.join("Pack").exists());
        assert!(plugins.is_dir());
    }

    #[test]
    fn uninstall_keeps_shared_mod_folder_owned_by_another_mod() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        let a = stage_files(root, "a", &[("Mods/Shared/A.dll", "a")]);
        let b = stage_files(root, "b", &[("Mods/Shared/B.dll", "b")]);
        apply_install(root, "a", a).unwrap();
        apply_install(root, "b", b).unwrap();
        uninstall(&g, "a").unwrap();
        assert!(!root.join("Mods/Shared/A.dll").exists());
        assert!(root.join("Mods/Shared/B.dll").is_file());
    }

    #[test]
    fn adopt_flutter_preserves_moved_state_lock_records() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        fs::create_dir_all(root.join("Mods")).unwrap();
        fs::write(root.join("Mods/Foo.dll"), b"dll").unwrap();
        let mut st = crate::state::State::default();
        st.mods.push(Installed {
            slug: "foo".into(),
            name: "Foo".into(),
            version: "1.2.3".into(),
            provider: "modlist".into(),
            source_url: String::new(),
            sha256: "abc".into(),
            loader: "melonloader".into(),
            files: vec!["Mods/Foo.dll".into()],
            installed: String::new(),
            branch: "beta".into(),
            beta: true,
        });
        fsx::write_json(&join(root, state::FILE), &st).unwrap();
        let mut tx = Tx::begin(root, "migrate", "move").unwrap();
        tx.rename("Mods/Foo.dll", "Mods/Foo/Foo.dll").unwrap();
        adopt_flutter(&mut tx).unwrap();
        tx.commit().unwrap();
        let after = state::load(root).unwrap();
        let m = after.find("foo").expect("moved record must survive adopt_flutter");
        assert_eq!(m.files, vec!["Mods/Foo/Foo.dll"]);
        assert_eq!(m.branch, "beta");
    }

    #[test]
    fn stage_file_preserves_multi_dot_stems() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let g = game(root);
        let a = root.join("My.Mod.A.dll");
        let b = root.join("My.Mod.B.dll");
        fs::write(&a, b"MZ-a").unwrap();
        fs::write(&b, b"MZ-b").unwrap();
        let (ra, _) = stage_file(&g, &a).unwrap();
        let (rb, _) = stage_file(&g, &b).unwrap();
        assert_eq!(ra.slug, "my.mod.a");
        assert_eq!(rb.slug, "my.mod.b");
        assert_ne!(ra.slug, rb.slug);
    }

    #[test]
    fn apply_install_rejects_unsafe_staged_id() {
        let t = tempfile::tempdir().unwrap();
        let rec = Installed {
            slug: "x".into(), name: "X".into(), version: "1".into(), provider: LOCAL.into(),
            source_url: String::new(), sha256: String::new(), loader: "melonloader".into(),
            files: vec![], installed: String::new(), branch: String::new(), beta: false,
        };
        assert!(apply_install(t.path(), "../journal", rec.clone()).is_err());
        assert!(apply_install(t.path(), "a/b", rec).is_err());
    }

    #[test]
    fn pending_runtime_applies_and_never_reenters_pending_lock() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        let mut g = game(root);
        let boot = || crate::game::BootstrapPlan {
            version: "26.0.0".into(),
            files: vec![("UnityModManager/UnityModManager.dll".into(), std::borrow::Cow::Borrowed(b"umm"), false)],
            launch_option: None,
            dotnet: None,
        };

        // While the game is running and pending.lock is already held, update_runtime_now must bail
        // instead of calling pending::push (which would self-deadlock on pending.lock).
        g.processes = vec![std::env::current_exe().unwrap().file_name().unwrap().to_string_lossy().into_owned()];
        assert_eq!(crate::game::update_runtime(&g, &boot()).unwrap(), Outcome::Pending);
        {
            let _lock = pending::lock(root).unwrap();
            assert!(crate::game::update_runtime_now(&g, &boot()).is_err());
        }
        assert_eq!(pending::load(root).ops.len(), 1);

        // Once the game closes, apply_pending runs Op::Runtime via update_runtime_now and clears pending.json.
        g.processes = vec!["neoumm-no-such-process".into()];
        assert_eq!(apply_pending(&g, &boot, false).unwrap(), 1);
        assert_eq!(fs::read(root.join("UnityModManager/UnityModManager.dll")).unwrap(), b"umm");
        assert!(!root.join(pending::FILE).exists());
    }

    #[test]
    fn vanilla_umm_mode_is_per_profile_and_defers_at_boot() {
        crate::settings::with_temp_home(|_| {
            let t = tempfile::tempdir().unwrap();
            let root = t.path();
            fs::create_dir_all(root.join("A Dance of Fire and Ice_Data/Managed")).unwrap();
            fs::write(root.join("A Dance of Fire and Ice_Data/globalgamemanagers"), b"").unwrap();
            fs::write(root.join("A Dance of Fire and Ice_Data/Managed/Assembly-CSharp.dll"), b"").unwrap();
            fs::write(root.join("A Dance of Fire and Ice"), b"\x7fELF\x02\x01\0\0\0\0\0\0\0\0\0\0\0\0\x3e\0").unwrap();
            fs::create_dir_all(root.join("UnityModManager")).unwrap();
            fs::write(root.join("UnityModManager/UnityModManager.dll"), b"neoumm-dll").unwrap();
            fs::write(root.join("UnityModManager/Params.xml"), b"<Param>neoumm</Param>").unwrap();
            fs::create_dir_all(root.join("NeoUMM/bin")).unwrap();
            fs::write(root.join("NeoUMM/bin/neoumm"), b"helper-bin").unwrap();
            fs::create_dir_all(root.join("Mods/A")).unwrap();
            fs::write(root.join("Mods/A/Info.json"), r#"{"Id":"A"}"#).unwrap();

            let zip_path = t.path().join("mock-umm.zip");
            fs::write(&zip_path, crate::vanilla_umm::tests::mock_umm_zip("0.34.0")).unwrap();
            let prev_url = std::env::var_os("NEOUMM_VANILLA_UMM_URL");
            // SAFETY: only test mutating NEOUMM_VANILLA_UMM_URL; restored before exit.
            unsafe { std::env::set_var("NEOUMM_VANILLA_UMM_URL", format!("file://{}", zip_path.display())) };

            let mut g = game(root);
            g.name = "A Dance of Fire and Ice".into();
            g.module = "adofai".into();
            let boot = || crate::game::BootstrapPlan {
                version: "26.1.3".into(),
                files: vec![
                    ("UnityModManager/UnityModManager.dll".into(), std::borrow::Cow::Borrowed(b"neoumm-dll"), false),
                    ("libdoorstop.so".into(), std::borrow::Cow::Borrowed(b"neo-doorstop"), false),
                    ("run.sh".into(), std::borrow::Cow::Borrowed(b"#!/bin/sh\ntarget_assembly=\"UnityModManager/UnityModManager.dll\"\n"), true),
                ],
                launch_option: Some("./run.sh %command%".into()),
                dotnet: None,
            };

            let assert_no_neoumm_in_game = |root: &Path| {
                assert!(!root.join("NeoUMM").exists(), "<game>/NeoUMM must not exist while Vanilla UMM is active");
                assert!(!root.join("UnityModManager").exists(), "<game>/UnityModManager must not exist while Vanilla UMM is active");
                let leaks: Vec<String> = fsx::entries_under(root)
                    .into_iter()
                    .filter(|p| p.to_ascii_lowercase().contains("neoumm"))
                    .collect();
                assert!(leaks.is_empty(), "found NeoUMM traces in game folder: {leaks:?}");
            };

            let res = (|| -> Result<()> {
                // Save casual (NeoUMM) profile, then create tournament profile and turn Vanilla UMM on for it.
                profile_save(&g, "casual")?;
                profile_save(&g, "tournament")?;
                let enable_tx = match set_vanilla_umm(&g, true, &boot)? {
                    Outcome::Done(id) => id,
                    o => panic!("expected Done, got {o:?}"),
                };
                let st = state::load(root)?;
                assert!(st.vanilla_umm);
                assert!(st.profiles["tournament"].vanilla_umm);
                assert!(!st.profiles["casual"].vanilla_umm);
                assert_no_neoumm_in_game(root);
                assert!(crate::external_data_dir(root).join("state.lock").is_file());
                assert_eq!(crate::vanilla_umm::installed_version(root, g.platform).as_deref(), Some("0.34.0"));

                // Operations while Vanilla UMM is active (mod toggle, install, profile save) must keep <game>/NeoUMM absent.
                set_enabled(&g, "Mods/A", false)?;
                assert!(root.join("Mods/A/Info.json.disabled").is_file());
                assert_no_neoumm_in_game(root);
                set_enabled(&g, "Mods/A", true)?;
                let b = stage_files(root, "b", &[("Mods/B/Info.json", r#"{"Id":"B"}"#), ("Mods/B/B.dll", "b")]);
                apply_install(root, "b", b)?;
                assert!(root.join("Mods/B/B.dll").is_file());
                assert_no_neoumm_in_game(root);
                uninstall(&g, "b")?;
                assert_no_neoumm_in_game(root);

                // Save a Vanilla UMM Params.xml and switch to casual -> restores NeoUMM + Params.xml + moves NeoUMM/ back into game.
                let mgr = root.join("A Dance of Fire and Ice_Data/Managed/UnityModManager");
                fs::write(mgr.join("Params.xml"), b"<Param>vanilla</Param>")?;
                assert!(matches!(profile_apply(&g, "casual", &boot)?, Outcome::Done(_)));
                let st = state::load(root)?;
                assert!(!st.vanilla_umm);
                assert!(root.join("UnityModManager/UnityModManager.dll").is_file());
                assert_eq!(fs::read(root.join("UnityModManager/Params.xml"))?, b"<Param>neoumm</Param>");
                assert!(root.join("NeoUMM/state.lock").is_file());
                assert!(!crate::external_data_dir(root).exists());
                assert!(crate::vanilla_umm::installed_version(root, g.platform).is_none());

                // While running, switching to tournament queues Op::Profile; at_boot defers it because loader changes.
                g.processes = vec![std::env::current_exe().unwrap().file_name().unwrap().to_string_lossy().into_owned()];
                assert_eq!(profile_apply(&g, "tournament", &boot)?, Outcome::Pending);
                assert_eq!(apply_pending(&g, &boot, true)?, 0);
                assert_eq!(pending::load(root).ops.len(), 1);

                // After closing, apply_pending switches to tournament + installs official UMM + moves NeoUMM/ outside game.
                g.processes = vec!["neoumm-no-such-process".into()];
                assert_eq!(apply_pending(&g, &boot, false)?, 1);
                assert!(state::load(root)?.vanilla_umm);
                assert_eq!(crate::vanilla_umm::installed_version(root, g.platform).as_deref(), Some("0.34.0"));
                assert_eq!(fs::read(mgr.join("Params.xml"))?, b"<Param>vanilla</Param>");
                assert_no_neoumm_in_game(root);

                // Reverting back to enable_tx restores NeoUMM and moves NeoUMM/ back into the game folder.
                crate::journal::revert(root, &enable_tx)?;
                assert!(!state::load(root)?.vanilla_umm);
                assert!(root.join("UnityModManager/UnityModManager.dll").is_file());
                assert!(root.join("NeoUMM/state.lock").is_file());
                assert!(!crate::external_data_dir(root).exists());
                assert!(crate::vanilla_umm::installed_version(root, g.platform).is_none());

                // Legacy 26.1.4 layout (vanilla_umm=true already in <game>/NeoUMM/state.lock + official UMM installed):
                // calling set_vanilla_umm(true) relocates <game>/NeoUMM/ outside the game folder cleanly.
                assert!(matches!(set_vanilla_umm(&g, true, &boot)?, Outcome::Done(_)));
                fs::rename(crate::external_data_dir(root), root.join("NeoUMM"))?;
                assert!(root.join("NeoUMM/state.lock").is_file());
                assert!(matches!(set_vanilla_umm(&g, true, &boot)?, Outcome::Done(_)));
                assert_no_neoumm_in_game(root);
                assert!(crate::external_data_dir(root).join("state.lock").is_file());
                Ok(())
            })();

            // SAFETY: restore env var.
            unsafe {
                match prev_url {
                    Some(v) => std::env::set_var("NEOUMM_VANILLA_UMM_URL", v),
                    None => std::env::remove_var("NEOUMM_VANILLA_UMM_URL"),
                }
            }
            res.unwrap();
        });
    }
}
