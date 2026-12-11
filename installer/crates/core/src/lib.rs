//! The game-neutral core of the NeoUMM installer. Every entry point (the app, the CLI and, later, the in-game
//! manager through FFI) goes through these functions, so they all change a game folder the same way.
//!
//! - [`journal`]: every change to a game folder is a transaction, written down before it is made, so it can be
//!   undone, and a crash halfway is rolled back on the next start.
//! - [`state`]: what the installer installed (`NeoUMM/state.lock`), and [`pending`]: changes waiting for the game
//!   to close.
//! - [`game`]: what a game module provides; [`layout`] reads a game folder the way the in-game NeoUMM does.
//! - [`provider`]: mod sources as data, and [`modules`]: the bundles they come in (modlist.org built in, TUF
//!   downloaded when ADOFAI is installed). [`archive`] turns a download into files.
//! - [`ops`]: installing, removing, toggling and updating mods, and profiles.
//! - [`snapshot`]: profiles stored like git commits.

pub mod archive;
pub mod dotnet;
pub mod fsx;
pub mod game;
pub mod hash;
pub mod journal;
pub mod i18n;
pub mod layout;
pub mod modules;
pub mod ops;
pub mod pending;
pub mod provider;
pub mod release;
pub mod settings;
pub mod snapshot;
pub mod state;
pub mod steam;
pub mod vanilla_umm;
pub mod version;

/// The installer's folder inside a game folder: state, pending changes and the journal.
pub const DATA_DIR: &str = "NeoUMM";

/// Schema version written as the first field of every JSON file the installer owns.
pub const SCHEMA: u32 = 1;

/// Deterministic key for a game folder when its NeoUMM data is stored outside the game directory
/// (used while Vanilla UMM mode is active so tournament anti-cheat sees zero NeoUMM files in the game folder).
pub fn game_data_key(root: &std::path::Path) -> String {
    let p = fsx::canonicalize(root).unwrap_or_else(|_| root.to_path_buf());
    let s = p.to_string_lossy().replace('\\', "/");
    let s = s.trim_end_matches('/');
    let norm = if cfg!(windows) { s.to_ascii_lowercase() } else { s.to_string() };
    hash::sha256_bytes(norm.as_bytes())[..16].to_string()
}

/// The in-game NeoUMM data directory (`<game>/NeoUMM`).
pub fn in_game_data_dir(root: &std::path::Path) -> std::path::PathBuf {
    root.join(DATA_DIR)
}

/// The external per-game NeoUMM data directory (`<installer_home>/games/<key>`).
pub fn external_data_dir(root: &std::path::Path) -> std::path::PathBuf {
    settings::dir().join("games").join(game_data_key(root))
}

fn read_vanilla_flag(dir: &std::path::Path) -> Option<bool> {
    let st: state::State = fsx::read_json(&dir.join("state.lock")).ok()?;
    Some(st.vanilla_umm)
}

/// Active directory for NeoUMM's per-game data (`state.lock`, `journal/`, `store/`, `pending.json`, `staging/`).
/// Resolves to `<installer_home>/games/<key>` while relocated for Vanilla UMM mode, otherwise `<game>/NeoUMM`.
pub fn data_dir(root: &std::path::Path) -> std::path::PathBuf {
    let ext = external_data_dir(root);
    let local = in_game_data_dir(root);
    match (ext.is_dir(), local.is_dir()) {
        (true, false) => ext,
        (false, _) => local,
        (true, true) => {
            // Both exist (e.g., interrupted cross-volume move): prefer whichever matches its intended home.
            if read_vanilla_flag(&ext) == Some(true) {
                ext
            } else {
                local
            }
        }
    }
}

fn relocate_lock(root: &std::path::Path) -> anyhow::Result<std::fs::File> {
    use anyhow::Context;
    let dir = settings::dir().join("games");
    std::fs::create_dir_all(&dir)?;
    let path = dir.join(format!("{}.lock", game_data_key(root)));
    let f = std::fs::OpenOptions::new().create(true).write(true).truncate(false).open(&path)?;
    f.lock().context("lock NeoUMM data relocation")?;
    Ok(f)
}

fn retry_busy<T>(mut op: impl FnMut() -> std::io::Result<T>) -> std::io::Result<T> {
    for attempt in 0..5 {
        match op() {
            Ok(v) => return Ok(v),
            Err(e) if attempt < 4 && (e.kind() == std::io::ErrorKind::PermissionDenied || e.raw_os_error() == Some(32)) => {
                std::thread::sleep(std::time::Duration::from_millis(50));
            }
            Err(e) => return Err(e),
        }
    }
    unreachable!()
}

fn move_dir_atomic(src: &std::path::Path, dst: &std::path::Path) -> anyhow::Result<()> {
    use anyhow::Context;
    if let Some(parent) = dst.parent() {
        std::fs::create_dir_all(parent)?;
    }
    match retry_busy(|| std::fs::rename(src, dst)) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::CrossesDevices => {
            let name = dst.file_name().unwrap_or_default().to_string_lossy();
            let tmp = dst.with_file_name(format!(".{name}.moving"));
            let _ = fsx::remove_any(&tmp);
            fsx::copy_tree(src, &tmp)?;
            if let Err(err) = retry_busy(|| std::fs::rename(&tmp, dst)) {
                let _ = fsx::remove_any(&tmp);
                return Err(err).with_context(|| format!("move {} to {}", src.display(), dst.display()));
            }
            retry_busy(|| fsx::remove_any_io(src))
                .with_context(|| format!("remove {}", src.display()))?;
            Ok(())
        }
        Err(e) => Err(e).with_context(|| format!("move {} to {}", src.display(), dst.display())),
    }
}

fn clean_lock_files(dir: &std::path::Path) {
    for name in ["lock", "pending.lock"] {
        let p = dir.join(name);
        if p.exists() {
            let _ = retry_busy(|| std::fs::remove_file(&p));
        }
    }
}

fn relocate_to_external(local: &std::path::Path, ext: &std::path::Path) -> anyhow::Result<bool> {
    use anyhow::Context;
    if !local.exists() {
        return Ok(false);
    }
    // On Windows a running binary inside `<game>/NeoUMM/bin/` cannot be removed.
    if cfg!(windows)
        && let Ok(exe) = std::env::current_exe().and_then(|e| fsx::canonicalize(&e))
        && let Ok(loc) = fsx::canonicalize(local)
        && exe.starts_with(&loc)
    {
        anyhow::bail!("cannot move NeoUMM out of the game folder while running from NeoUMM/bin; run the NeoUMM app or installed CLI instead");
    }
    let bin = local.join("bin");
    if bin.exists() {
        retry_busy(|| fsx::remove_any_io(&bin)).with_context(|| format!("remove {}", bin.display()))?;
    }
    clean_lock_files(local);
    if ext.is_dir() && read_vanilla_flag(ext) == Some(true) {
        retry_busy(|| fsx::remove_any_io(local)).with_context(|| format!("remove {}", local.display()))?;
        return Ok(true);
    }
    if ext.exists() {
        retry_busy(|| fsx::remove_any_io(ext)).with_context(|| format!("remove {}", ext.display()))?;
    }
    move_dir_atomic(local, ext)?;
    Ok(true)
}

fn relocate_to_in_game(ext: &std::path::Path, local: &std::path::Path) -> anyhow::Result<bool> {
    use anyhow::Context;
    if !ext.exists() {
        return Ok(false);
    }
    clean_lock_files(ext);
    if local.is_dir() && read_vanilla_flag(local) != Some(true) {
        retry_busy(|| fsx::remove_any_io(ext)).with_context(|| format!("remove {}", ext.display()))?;
        return Ok(true);
    }
    if local.exists() {
        retry_busy(|| fsx::remove_any_io(local)).with_context(|| format!("remove {}", local.display()))?;
    }
    move_dir_atomic(ext, local)?;
    Ok(true)
}

/// Moves NeoUMM's per-game data folder between `<game>/NeoUMM/` and `<installer_home>/games/<key>/` to match
/// `state.vanilla_umm`: outside the game folder while Vanilla UMM is active, inside `<game>/NeoUMM/` otherwise.
/// Returns `Ok(true)` if a move or cleanup happened. Callers must not hold `journal::lock` or `pending::lock`.
pub fn sync_data_location(root: &std::path::Path) -> anyhow::Result<bool> {
    let ext = external_data_dir(root);
    let local = in_game_data_dir(root);
    let want_external = state::load(root)?.vanilla_umm;
    if want_external {
        if !local.exists() {
            return Ok(false);
        }
    } else if !ext.exists() {
        return Ok(false);
    }

    let _guard = relocate_lock(root)?;
    let want_external = state::load(root)?.vanilla_umm;
    if want_external {
        relocate_to_external(&local, &ext)
    } else {
        relocate_to_in_game(&ext, &local)
    }
}

#[cfg(test)]
mod data_dir_tests {
    use super::*;

    #[test]
    fn sync_data_location_moves_out_for_vanilla_umm_and_back_for_neoumm() {
        settings::with_temp_home(|_| {
            let t = tempfile::tempdir().unwrap();
            let root = t.path();
            let local = in_game_data_dir(root);
            let ext = external_data_dir(root);

            // Seed in-game NeoUMM/ with state (vanilla_umm=true), journal, store, and bin helper.
            std::fs::create_dir_all(local.join("bin")).unwrap();
            std::fs::write(local.join("bin/neoumm"), b"helper").unwrap();
            std::fs::create_dir_all(local.join("journal/tx1")).unwrap();
            std::fs::write(local.join("journal/tx1/journal.json"), b"{}").unwrap();
            let mut st = state::State { vanilla_umm: true, ..Default::default() };
            fsx::write_json(&local.join("state.lock"), &st).unwrap();

            assert!(sync_data_location(root).unwrap());
            assert!(!local.exists(), "<game>/NeoUMM must be removed when vanilla_umm is active");
            assert!(ext.join("state.lock").is_file());
            assert!(ext.join("journal/tx1/journal.json").is_file());
            assert!(!ext.join("bin").exists(), "in-game helper bin should be dropped on external move");
            assert_eq!(data_dir(root), ext);
            assert!(!sync_data_location(root).unwrap(), "second sync should be a no-op");

            // Flip back to NeoUMM and sync -> moves back into <game>/NeoUMM and removes external dir.
            st.vanilla_umm = false;
            fsx::write_json(&ext.join("state.lock"), &st).unwrap();
            assert!(sync_data_location(root).unwrap());
            assert!(local.join("state.lock").is_file());
            assert!(local.join("journal/tx1/journal.json").is_file());
            assert!(!ext.exists());
            assert_eq!(data_dir(root), local);
        });
    }

    #[test]
    fn data_dir_and_sync_recover_from_interrupted_move_with_both_dirs() {
        settings::with_temp_home(|_| {
            let t = tempfile::tempdir().unwrap();
            let root = t.path();
            let local = in_game_data_dir(root);
            let ext = external_data_dir(root);

            // Simulate crash right after copying to ext (both exist, ext has vanilla_umm=true).
            let st_on = state::State { vanilla_umm: true, ..Default::default() };
            fsx::write_json(&local.join("state.lock"), &st_on).unwrap();
            fsx::write_json(&ext.join("state.lock"), &st_on).unwrap();
            std::fs::write(ext.join("marker"), b"ext-copy").unwrap();
            assert_eq!(data_dir(root), ext);
            assert!(sync_data_location(root).unwrap());
            assert!(!local.exists());
            assert_eq!(std::fs::read(ext.join("marker")).unwrap(), b"ext-copy");

            // Simulate crash right after copying back to local (both exist, both have vanilla_umm=false).
            let st_off = state::State { vanilla_umm: false, ..Default::default() };
            fsx::write_json(&local.join("state.lock"), &st_off).unwrap();
            fsx::write_json(&ext.join("state.lock"), &st_off).unwrap();
            std::fs::write(local.join("marker"), b"local-copy").unwrap();
            assert_eq!(data_dir(root), local);
            assert!(sync_data_location(root).unwrap());
            assert!(!ext.exists());
            assert_eq!(std::fs::read(local.join("marker")).unwrap(), b"local-copy");
        });
    }
}
