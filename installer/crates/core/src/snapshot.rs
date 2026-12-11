//! Profile snapshots, kept the way git keeps commits. The files of the mod folders ([`DIRS`]) go into a store by
//! their sha256 (`NeoUMM/store/objects/`), once however many profiles have them; a manifest lists path → sha256 and
//! is itself stored by its own hash (`NeoUMM/store/manifests/`). Copies in and out are reflinks where the filesystem
//! can, so a 10 GB `UserData` costs no extra space on btrfs, XFS or APFS.
//!
//! Store files are never changed, only added; [`gc`] drops the ones nothing can reach any more.

use crate::fsx::{self, join};
use crate::journal::{self, Entry, Tx, TxStatus};
use crate::state::{self, State};
use anyhow::{Context, Result, anyhow};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Path, PathBuf};

/// What a profile holds: the mods, what they save, and what mods put beside them.
pub const DIRS: &[&str] = &["Mods", "UserData", "UserLibs", "Plugins", "UMMMods", "BepInEx/plugins", "BepInEx/config"];

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FileRef {
    pub sha256: String,
    pub size: u64,
    /// Modification time (ns since the epoch) when hashed, so an unchanged file needn't be hashed again.
    pub mtime: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct Manifest {
    pub schema: u32,
    pub files: BTreeMap<String, FileRef>,
}

fn store_dir(root: &Path) -> PathBuf {
    crate::data_dir(root).join("store")
}

fn object(root: &Path, sha256: &str) -> PathBuf {
    join(&store_dir(root), &format!("objects/{}/{sha256}", &sha256[..2]))
}

fn manifest_path(root: &Path, id: &str) -> PathBuf {
    join(&store_dir(root), &format!("manifests/{id}.json"))
}

pub fn load(root: &Path, id: &str) -> Result<Manifest> {
    fsx::read_json(&manifest_path(root, id)).with_context(|| format!("profile snapshot {id} is missing"))
}

fn mtime(m: &fs::Metadata) -> u64 {
    m.modified().ok().and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok()).map_or(0, |d| d.as_nanos() as u64)
}

/// The files in the mod folders now. Files whose size and time match `cache` keep its hash.
pub fn scan(root: &Path, cache: Option<&Manifest>) -> Result<Manifest> {
    let mut files = BTreeMap::new();
    for d in DIRS {
        for rel in fsx::files_under(&join(root, d)) {
            let rel = format!("{d}/{rel}");
            let p = join(root, &rel);
            let meta = fs::symlink_metadata(&p)?;
            if !meta.is_file() || rel.ends_with(".neoumm-tmp") {
                continue;
            }
            let (size, mtime) = (meta.len(), mtime(&meta));
            let sha256 = match cache.and_then(|c| c.files.get(&rel)).filter(|f| f.size == size && f.mtime == mtime && f.mtime != 0) {
                Some(f) => f.sha256.clone(),
                None => crate::hash::sha256_file(&p).with_context(|| format!("read {rel}"))?,
            };
            files.insert(rel, FileRef { sha256, size, mtime });
        }
    }
    Ok(Manifest { schema: crate::SCHEMA, files })
}

/// Stores what `scan` found and returns the snapshot's id.
pub fn commit(root: &Path, m: &Manifest) -> Result<String> {
    for (rel, f) in &m.files {
        let obj = object(root, &f.sha256);
        if !obj.exists() {
            fs::create_dir_all(obj.parent().unwrap())?;
            fsx::clone_file(&join(root, rel), &obj)?;
        }
    }
    let bytes = serde_json::to_vec(m)?;
    let id = crate::hash::sha256_bytes(&bytes);
    let p = manifest_path(root, &id);
    if !p.exists() {
        fs::create_dir_all(p.parent().unwrap())?;
        fsx::atomic_write(&p, &bytes)?;
    }
    Ok(id)
}

/// Makes the mod folders hold snapshot `id`, in `tx`. `live` is what they hold now (from [`scan`]). Only files that
/// differ are touched; a folder none of whose files stay goes as one.
pub fn checkout(tx: &mut Tx, live: &Manifest, id: &str) -> Result<()> {
    let root = tx.root().to_path_buf();
    let want = load(&root, id)?;
    let mut keep = BTreeSet::new();
    for rel in want.files.keys() {
        let mut p = Path::new(rel).parent();
        while let Some(d) = p.filter(|d| !d.as_os_str().is_empty()) {
            keep.insert(d.to_string_lossy().replace('\\', "/"));
            p = d.parent();
        }
    }
    let differs = |rel: &str, sha: &str| want.files.get(rel).is_none_or(|w| w.sha256 != sha);
    let mut gone = BTreeSet::new();
    for rel in live.files.iter().filter(|(rel, f)| differs(rel, &f.sha256)).map(|(rel, _)| rel) {
        let base = DIRS.iter().find(|d| rel.starts_with(&format!("{d}/"))).ok_or_else(|| anyhow!("{rel} is outside the mod folders"))?;
        // The highest folder (from the mod folder itself down) that keeps nothing, else the file alone.
        let mut cut = rel.clone();
        let mut at = base.to_string();
        for part in rel[base.len() + 1..].split('/') {
            if !keep.contains(&at) {
                cut = at.clone();
                break;
            }
            at = format!("{at}/{part}");
        }
        gone.insert(cut);
    }
    let mut collapsed: Vec<String> = Vec::with_capacity(gone.len());
    for c in gone {
        if collapsed.last().is_some_and(|p| c.starts_with(p) && c.as_bytes().get(p.len()) == Some(&b'/')) {
            continue;
        }
        collapsed.push(c);
    }
    tx.remove_many(&collapsed)?;
    let unchanged = |rel: &str, sha: &str| live.files.get(rel).is_some_and(|f| f.sha256 == sha);
    let mut add = Vec::new();
    for (rel, w) in want.files.iter().filter(|(rel, w)| !unchanged(rel, &w.sha256)) {
        let obj = object(&root, &w.sha256);
        if !obj.is_file() {
            return Err(anyhow!("profile snapshot {id}: the stored copy of {rel} is missing"));
        }
        add.push((rel.clone(), obj, w.sha256.clone()));
    }
    tx.create_many(&add)
}

/// Removes store files nothing can reach: not the profiles in the state, nor those of any state a revert could
/// bring back.
pub fn gc(root: &Path) -> Result<()> {
    // Snapshots are stored inside a transaction (under this lock) before the state names them.
    let _lock = journal::lock(root)?;
    let mut ids = BTreeSet::new();
    let mut take = |st: &State| ids.extend(st.profiles.values().filter_map(|p| p.snapshot.clone()));
    take(&state::load(root)?);
    for t in journal::history(root).into_iter().filter(|t| t.status != TxStatus::Reverted) {
        for e in &t.entries {
            if let Entry::Replace { path, backup, .. } = e
                && path == state::FILE
                && let Ok(st) = fsx::read_json::<State>(&join(&journal::journal_dir(root).join(&t.id), backup))
            {
                take(&st);
            }
        }
    }
    let mut objects = BTreeSet::new();
    let store = store_dir(root);
    for e in fs::read_dir(store.join("manifests")).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        match name.strip_suffix(".json").filter(|id| ids.contains(*id)) {
            Some(id) => objects.extend(load(root, id)?.files.into_values().map(|f| f.sha256)),
            None => fs::remove_file(e.path())?,
        }
    }
    for dir in fs::read_dir(store.join("objects")).into_iter().flatten().flatten() {
        for e in fs::read_dir(dir.path()).into_iter().flatten().flatten() {
            if !objects.contains(e.file_name().to_string_lossy().as_ref()) {
                fs::remove_file(e.path())?;
            }
        }
        let _ = fs::remove_dir(dir.path());
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commit_checkout_and_gc_preserve_reachable_and_prune_orphan_snapshots() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        fs::create_dir_all(root.join("Mods/A/sub")).unwrap();
        fs::write(root.join("Mods/A/Info.json"), "{}").unwrap();
        fs::write(root.join("Mods/A/sub/x.txt"), "v1").unwrap();

        let m1 = scan(root, None).unwrap();
        let id1 = commit(root, &m1).unwrap();

        // Create a second snapshot with a different nested folder.
        fs::remove_dir_all(root.join("Mods/A")).unwrap();
        fs::create_dir_all(root.join("Mods/B")).unwrap();
        fs::write(root.join("Mods/B/Info.json"), "{}").unwrap();
        let m2 = scan(root, None).unwrap();
        let id2 = commit(root, &m2).unwrap();

        // Checkout snapshot 1 inside a transaction and save state referencing only id1.
        let mut tx = Tx::begin(root, "profile", "switch").unwrap();
        checkout(&mut tx, &m2, &id1).unwrap();
        let mut st = State::default();
        st.profiles.insert("p1".into(), state::Profile { snapshot: Some(id1.clone()), ..Default::default() });
        tx.write(state::FILE, &state::to_bytes(&st).unwrap()).unwrap();
        tx.commit().unwrap();

        assert!(root.join("Mods/A/sub/x.txt").is_file());
        assert!(!root.join("Mods/B").exists());

        // GC should keep id1 (referenced in state) and drop id2 (unreferenced).
        gc(root).unwrap();
        assert!(manifest_path(root, &id1).is_file());
        assert!(!manifest_path(root, &id2).exists());
    }

    #[test]
    fn checkout_collapses_nested_removals_linearly() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        fs::create_dir_all(root.join("Mods/Keep")).unwrap();
        fs::write(root.join("Mods/Keep/a.txt"), "keep").unwrap();
        let empty = scan(root, None).unwrap();
        let id_keep = commit(root, &empty).unwrap();

        fs::create_dir_all(root.join("Mods/Drop/sub/deep")).unwrap();
        fs::write(root.join("Mods/Drop/a.txt"), "1").unwrap();
        fs::write(root.join("Mods/Drop/sub/b.txt"), "2").unwrap();
        fs::write(root.join("Mods/Drop/sub/deep/c.txt"), "3").unwrap();
        fs::create_dir_all(root.join("Mods/DropExtra")).unwrap();
        fs::write(root.join("Mods/DropExtra/d.txt"), "4").unwrap();
        let full = scan(root, None).unwrap();

        let mut tx = Tx::begin(root, "profile", "switch").unwrap();
        checkout(&mut tx, &full, &id_keep).unwrap();
        tx.commit().unwrap();
        assert!(root.join("Mods/Keep/a.txt").is_file());
        assert!(!root.join("Mods/Drop").exists());
        assert!(!root.join("Mods/DropExtra").exists());
    }
}
