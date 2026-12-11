//! Transactions over a game folder. Each change is written to the journal before it is made, so a transaction can be
//! reverted later, and one left open by a crash is rolled back by [`recover`] on the next start.
//!
//! Originals are never copied: a file that is replaced or deleted is renamed into the transaction's `files/` folder
//! (the journal lives in the game folder, so that is one filesystem), which keeps its bytes and metadata exactly.
//! Reverting renames them back.
//!
//! Reverting after the game has run: a mod writes its settings into its own folder. A folder the migration moved is
//! moved back with whatever is in it now, so those settings come along. Anything else that changed since the
//! transaction is never thrown away: it goes to the transaction's `conflicts/` folder, and the revert reports it.

use crate::fsx::{self, join};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum TxStatus {
    Open,
    Committed,
    Reverted,
    /// Committed, and older than the last [`KEEP`]: its backups are deleted, so it can't be reverted.
    Pruned,
}

/// How many committed transactions keep their backups (and can be reverted).
pub const KEEP: usize = 50;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "lowercase")]
pub enum Entry {
    /// A file that did not exist was written.
    Create { path: String, sha256: String },
    /// A file was replaced; the original is at `backup`.
    Replace { path: String, backup: String, sha256: String },
    /// A file or folder was removed; it is at `backup`.
    Remove { path: String, backup: String },
    /// A file or folder was moved (a mod folder carried to its new place, a mod toggled by renaming).
    Move { from: String, to: String },
    /// A folder was created.
    MkDir { path: String },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Transaction {
    pub schema: u32,
    pub id: String,
    pub kind: String,
    pub description: String,
    pub created: String,
    pub status: TxStatus,
    pub entries: Vec<Entry>,
    /// Paths a revert could not put back as they were (moved into `conflicts/`).
    #[serde(default)]
    pub conflicts: Vec<String>,
}

/// A transaction being written. Dropping it without [`Tx::commit`] leaves it open, and [`recover`] rolls it back.
pub struct Tx {
    root: PathBuf,
    data: PathBuf,
    dir: PathBuf,
    pub record: Transaction,
    // Held until the transaction ends: the app, the CLI and the game's copy of it share one game folder.
    _lock: fs::File,
}

pub fn journal_dir(root: &Path) -> PathBuf {
    crate::data_dir(root).join("journal")
}

fn lock_file(root: &Path) -> Result<fs::File> {
    let dir = crate::data_dir(root);
    fs::create_dir_all(&dir)?;
    Ok(fs::OpenOptions::new().create(true).write(true).truncate(false).open(dir.join("lock"))?)
}

fn resolve(root: &Path, data: &Path, rel: &str) -> PathBuf {
    if rel == crate::DATA_DIR {
        data.to_path_buf()
    } else if let Some(rest) = rel.strip_prefix("NeoUMM/") {
        join(data, rest)
    } else {
        join(root, rel)
    }
}

/// Waits until no other transaction runs in this game folder, and keeps others out while the result lives.
pub fn lock(root: &Path) -> Result<fs::File> {
    let f = lock_file(root)?;
    f.lock().context("lock the game folder")?;
    Ok(f)
}

impl Tx {
    pub fn begin(root: &Path, kind: &str, description: &str) -> Result<Tx> {
        let lock = lock(root)?;
        let data = crate::data_dir(root);
        let base = data.join("journal");
        fs::create_dir_all(&base)?;
        // Ordered ids: time, then a counter for transactions begun within the same millisecond.
        let ms = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_millis();
        // The counter must order by time alone, so it counts every transaction of that millisecond, whatever its kind.
        let ms = format!("{ms:015}-");
        let n = fs::read_dir(&base)?.flatten().filter(|e| e.file_name().to_string_lossy().starts_with(&ms)).count();
        let id = format!("{ms}{n:02}-{kind}");
        let dir = base.join(&id);
        fs::create_dir_all(dir.join("files"))?;
        let tx = Tx {
            root: root.to_path_buf(),
            data,
            dir,
            record: Transaction {
                schema: crate::SCHEMA,
                id,
                kind: kind.into(),
                description: description.into(),
                created: fsx::now_iso(),
                status: TxStatus::Open,
                entries: Vec::new(),
                conflicts: Vec::new(),
            },
            _lock: lock,
        };
        tx.save()?;
        Ok(tx)
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn data_dir(&self) -> &Path {
        &self.data
    }

    /// Where a path is after the moves this transaction made (a file, or a file inside a moved folder).
    pub fn follow(&self, rel: &str) -> String {
        let mut p = rel.to_string();
        for e in &self.record.entries {
            if let Entry::Move { from, to } = e {
                if p == *from {
                    p = to.clone();
                } else if let Some(rest) = p.strip_prefix(&format!("{from}/")) {
                    p = format!("{to}/{rest}");
                }
            }
        }
        p
    }

    fn save(&self) -> Result<()> {
        fsx::write_json(&self.dir.join("journal.json"), &self.record)
    }

    // The entry goes to disk before the change it describes.
    fn log(&mut self, entry: Entry) -> Result<()> {
        self.record.entries.push(entry);
        self.save()
    }

    fn backup_name(&self) -> String {
        format!("files/{}", self.record.entries.len())
    }

    fn ensure_parent(&mut self, rel: &str) -> Result<()> {
        let mut missing = Vec::new();
        let mut cur = Path::new(rel).parent();
        while let Some(p) = cur {
            if p.as_os_str().is_empty() {
                break;
            }
            let rel_p = p.to_string_lossy().replace('\\', "/");
            if resolve(&self.root, &self.data, &rel_p).is_dir() {
                break;
            }
            missing.push(rel_p);
            cur = p.parent();
        }
        for p in missing.into_iter().rev() {
            self.log(Entry::MkDir { path: p.clone() })?;
            fs::create_dir(resolve(&self.root, &self.data, &p))?;
        }
        Ok(())
    }

    /// Writes a file, replacing what is there (the original is kept for revert).
    pub fn write(&mut self, rel: &str, bytes: &[u8]) -> Result<()> {
        let rel = fsx::safe_rel(rel)?;
        let path = resolve(&self.root, &self.data, &rel);
        let sha256 = crate::hash::sha256_bytes(bytes);
        if path.is_dir() {
            self.remove(&rel)?;
        }
        if path.exists() {
            if crate::hash::sha256_file(&path)? == sha256 {
                return Ok(());
            }
            let backup = self.backup_name();
            self.log(Entry::Replace { path: rel.clone(), backup: backup.clone(), sha256 })?;
            fsx::move_path(&path, &join(&self.dir, &backup)).with_context(|| format!("back up {rel}"))?;
        } else {
            self.ensure_parent(&rel)?;
            self.log(Entry::Create { path: rel.clone(), sha256 })?;
        }
        fsx::atomic_write(&path, bytes).with_context(|| format!("write {rel}"))
    }

    /// Removes a file or a folder (kept for revert). Nothing to do when it isn't there.
    pub fn remove(&mut self, rel: &str) -> Result<()> {
        let rel = fsx::safe_rel(rel)?;
        let path = resolve(&self.root, &self.data, &rel);
        if fs::symlink_metadata(&path).is_err() {
            return Ok(());
        }
        let backup = self.backup_name();
        self.log(Entry::Remove { path: rel.clone(), backup: backup.clone() })?;
        fsx::move_path(&path, &join(&self.dir, &backup)).with_context(|| format!("remove {rel}"))
    }

    /// Moves a file or folder. Refuses to move over something that exists.
    pub fn rename(&mut self, from: &str, to: &str) -> Result<()> {
        let from = fsx::safe_rel(from)?;
        let to = fsx::safe_rel(to)?;
        let (src, dst) = (resolve(&self.root, &self.data, &from), resolve(&self.root, &self.data, &to));
        if fs::symlink_metadata(&dst).is_ok() {
            bail!("can't move {from} to {to}: it exists");
        }
        self.ensure_parent(&to)?;
        self.log(Entry::Move { from: from.clone(), to: to.clone() })?;
        fsx::move_path(&src, &dst).with_context(|| format!("move {from} to {to}"))
    }

    /// Marks a file this transaction wrote as executable (a launch script). A replaced original keeps its own mode
    /// in the backup, so this needs no journal entry.
    pub fn set_executable(&self, rel: &str) -> Result<()> {
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(resolve(&self.root, &self.data, &fsx::safe_rel(rel)?), fs::Permissions::from_mode(0o755))?;
        }
        let _ = rel;
        Ok(())
    }

    /// Removes many files or folders at once: one journal write for all of them, not one each.
    pub fn remove_many(&mut self, rels: &[String]) -> Result<()> {
        let mut todo = Vec::new();
        for rel in rels {
            let rel = fsx::safe_rel(rel)?;
            if fs::symlink_metadata(resolve(&self.root, &self.data, &rel)).is_ok() {
                let backup = self.backup_name();
                self.record.entries.push(Entry::Remove { path: rel.clone(), backup: backup.clone() });
                todo.push((rel, backup));
            }
        }
        if todo.is_empty() {
            return Ok(());
        }
        // A revert skips entries whose backup isn't there, so logging them all first is safe.
        self.save()?;
        for (rel, backup) in todo {
            fsx::move_path(&resolve(&self.root, &self.data, &rel), &join(&self.dir, &backup)).with_context(|| format!("remove {rel}"))?;
        }
        Ok(())
    }

    /// Writes many files at once: one journal write for all of them, and no per-file `fsync` inside the loop.
    /// Identical files (matching sha256) are skipped, just like [`Tx::write`].
    pub fn write_many(&mut self, items: &[(&str, &[u8])]) -> Result<()> {
        enum Op<'a> {
            Create(String, &'a [u8]),
            Replace(String, String, &'a [u8]),
            ReplaceDir(String, String, &'a [u8]),
        }
        let mut dirs = std::collections::BTreeSet::new();
        let mut planned = Vec::with_capacity(items.len());
        let mut entries = Vec::with_capacity(items.len());
        let base_idx = self.record.entries.len();
        let mut extra_entries = 0usize;
        for &(raw_rel, bytes) in items {
            let rel = fsx::safe_rel(raw_rel)?;
            let path = resolve(&self.root, &self.data, &rel);
            let sha256 = crate::hash::sha256_bytes(bytes);
            if path.is_dir() {
                let backup = format!("files/{}", base_idx + extra_entries);
                entries.push(Entry::Remove { path: rel.clone(), backup: backup.clone() });
                extra_entries += 1;
                entries.push(Entry::Create { path: rel.clone(), sha256 });
                extra_entries += 1;
                planned.push(Op::ReplaceDir(rel, backup, bytes));
            } else if path.exists() {
                if crate::hash::sha256_file(&path)? == sha256 {
                    continue;
                }
                let backup = format!("files/{}", base_idx + extra_entries);
                entries.push(Entry::Replace { path: rel.clone(), backup: backup.clone(), sha256 });
                extra_entries += 1;
                planned.push(Op::Replace(rel, backup, bytes));
            } else {
                let mut cur = Path::new(&rel).parent();
                while let Some(p) = cur.filter(|p| !p.as_os_str().is_empty()) {
                    let rel_p = p.to_string_lossy().replace('\\', "/");
                    if resolve(&self.root, &self.data, &rel_p).is_dir() || !dirs.insert(rel_p) {
                        break;
                    }
                    cur = p.parent();
                }
                entries.push(Entry::Create { path: rel.clone(), sha256 });
                extra_entries += 1;
                planned.push(Op::Create(rel, bytes));
            }
        }
        if planned.is_empty() {
            return Ok(());
        }
        // Parents first (shorter paths sort first within a branch), then file entries.
        for d in &dirs {
            self.record.entries.push(Entry::MkDir { path: d.clone() });
        }
        self.record.entries.extend(entries);
        // Journal is durably synced before any filesystem mutation; revert skips entries whose change never happened.
        self.save()?;
        for d in &dirs {
            fs::create_dir_all(resolve(&self.root, &self.data, d))?;
        }
        for op in planned {
            match op {
                Op::Create(rel, bytes) => {
                    fsx::atomic_write_nosync(&resolve(&self.root, &self.data, &rel), bytes).with_context(|| format!("write {rel}"))?;
                }
                Op::Replace(rel, backup, bytes) | Op::ReplaceDir(rel, backup, bytes) => {
                    let path = resolve(&self.root, &self.data, &rel);
                    fsx::move_path(&path, &join(&self.dir, &backup)).with_context(|| format!("back up {rel}"))?;
                    fsx::atomic_write_nosync(&path, bytes).with_context(|| format!("write {rel}"))?;
                }
            }
        }
        Ok(())
    }

    /// Creates many files that don't exist yet, each a copy of `src` (a reflink where the filesystem can) with the
    /// given sha256. One journal write for all of them.
    pub fn create_many(&mut self, items: &[(String, PathBuf, String)]) -> Result<()> {
        let mut dirs = std::collections::BTreeSet::new();
        let mut todo = Vec::new();
        for (rel, src, sha256) in items {
            let rel = fsx::safe_rel(rel)?;
            if fs::symlink_metadata(resolve(&self.root, &self.data, &rel)).is_ok() {
                bail!("can't create {rel}: it exists");
            }
            let mut cur = Path::new(&rel).parent();
            while let Some(p) = cur.filter(|p| !p.as_os_str().is_empty()) {
                let rel_p = p.to_string_lossy().replace('\\', "/");
                if resolve(&self.root, &self.data, &rel_p).is_dir() || !dirs.insert(rel_p) {
                    break;
                }
                cur = p.parent();
            }
            todo.push((rel, src, sha256));
        }
        // Parents first (shorter paths sort first within a branch).
        for d in &dirs {
            self.record.entries.push(Entry::MkDir { path: d.clone() });
        }
        for (rel, _, sha256) in &todo {
            self.record.entries.push(Entry::Create { path: rel.clone(), sha256: (*sha256).clone() });
        }
        // A revert skips created files that aren't there, and folders it can't remove.
        self.save()?;
        for d in &dirs {
            fs::create_dir_all(resolve(&self.root, &self.data, d))?;
        }
        for (rel, src, _) in todo {
            fsx::clone_file(src, &resolve(&self.root, &self.data, &rel)).with_context(|| format!("write {rel}"))?;
        }
        Ok(())
    }

    pub fn commit(mut self) -> Result<Transaction> {
        if self.record.entries.is_empty() {
            // Nothing changed: leave no history entry.
            let _ = fs::remove_dir_all(&self.dir);
            self.record.status = TxStatus::Committed;
            return Ok(self.record);
        }
        self.record.status = TxStatus::Committed;
        self.save()?;
        prune(&self.root)?;
        Ok(self.record)
    }

    /// Undoes everything done so far (used when a step fails halfway).
    pub fn rollback(self) -> Result<Transaction> {
        revert_dir(&self.root, &self.data, &self.dir)
    }
}

/// Every transaction of a game folder, oldest first.
pub fn history(root: &Path) -> Vec<Transaction> {
    let mut out: Vec<Transaction> = fs::read_dir(journal_dir(root))
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| fsx::read_json(&e.path().join("journal.json")).ok())
        .collect();
    out.sort_by(|a: &Transaction, b| a.id.cmp(&b.id));
    out
}

// Deletes the backups of committed transactions older than the last KEEP; each replaced or removed file stays in
// the journal until then. Their conflicts/ (files a revert set aside) stay: those are the user's.
fn prune(root: &Path) -> Result<()> {
    let committed: Vec<Transaction> = history(root).into_iter().filter(|t| t.status == TxStatus::Committed).collect();
    for mut t in committed.into_iter().rev().skip(KEEP) {
        let dir = journal_dir(root).join(&t.id);
        t.status = TxStatus::Pruned;
        fsx::write_json(&dir.join("journal.json"), &t)?;
        let _ = fs::remove_dir_all(dir.join("files"));
    }
    Ok(())
}

/// Rolls back transactions a crash left open. Returns their ids. Nothing while another process (or thread) is in
/// a transaction: its open one is still being written, not abandoned.
pub fn recover(root: &Path) -> Result<Vec<String>> {
    if !journal_dir(root).is_dir() {
        return Ok(Vec::new());
    }
    let lock = lock_file(root)?;
    match lock.try_lock() {
        Ok(()) => {}
        Err(fs::TryLockError::WouldBlock) => return Ok(Vec::new()),
        Err(fs::TryLockError::Error(e)) => return Err(e.into()),
    }
    let data = crate::data_dir(root);
    let mut done = Vec::new();
    for tx in history(root).into_iter().rev() {
        if tx.status == TxStatus::Open {
            revert_dir(root, &data, &data.join("journal").join(&tx.id))?;
            done.push(tx.id);
        }
    }
    Ok(done)
}

/// Reverts a committed transaction and every committed one after it (newest first), since later changes may build
/// on it. Returns the reverted transactions, with any conflicts each one met.
pub fn revert(root: &Path, id: &str) -> Result<Vec<Transaction>> {
    let out = {
        let _lock = lock(root)?;
        let data = crate::data_dir(root);
        let all = history(root);
        if !all.iter().any(|t| t.id == id && t.status == TxStatus::Committed) {
            bail!("no committed transaction {id}");
        }
        let mut out = Vec::new();
        for tx in all.iter().rev().filter(|t| t.status == TxStatus::Committed && t.id.as_str() >= id) {
            out.push(revert_dir(root, &data, &data.join("journal").join(&tx.id))?);
        }
        out
    };
    crate::sync_data_location(root)?;
    Ok(out)
}

// Undoes a transaction's entries, newest first. Each step looks at what is on disk, so it is safe to run again
// after a crash during the revert itself, and safe for entries whose change never happened.
fn revert_dir(root: &Path, data: &Path, dir: &Path) -> Result<Transaction> {
    let mut tx: Transaction = fsx::read_json(&dir.join("journal.json"))?;
    if tx.kind == "migrate" {
        // Runtime artifacts created by NeoUMM.Il2Cpp.Bootstrap (remove before MkDir revert so UnityModManager/ can clean up without conflicts).
        let _ = fs::remove_dir_all(join(data, "interop"));
        let _ = fs::remove_dir_all(join(data, "unity-libs"));
        let _ = fs::remove_file(join(root, "UnityModManager/Bootstrap.log"));
    }
    let conflicts = dir.join("conflicts");
    let mut conflicted = Vec::new();
    let mut park = |rel: &str, path: &Path| -> Result<()> {
        // Something that isn't what the transaction left: keep it rather than delete it.
        let to = join(&conflicts, rel);
        fs::create_dir_all(to.parent().unwrap())?;
        let to = unused(&to);
        fsx::move_path(path, &to).with_context(|| format!("set aside {rel}"))?;
        conflicted.push(rel.to_string());
        Ok(())
    };
    for entry in tx.entries.iter().rev() {
        match entry {
            Entry::Create { path, sha256 } => {
                let p = resolve(root, data, path);
                if p.is_file() {
                    if crate::hash::sha256_file(&p)? == *sha256 {
                        fs::remove_file(&p)?;
                    } else {
                        park(path, &p)?;
                    }
                }
            }
            Entry::Replace { path, backup, sha256 } => {
                let (p, b) = (resolve(root, data, path), join(dir, backup));
                if b.exists() || fs::symlink_metadata(&b).is_ok() {
                    if fs::symlink_metadata(&p).is_ok() {
                        if p.is_file() && crate::hash::sha256_file(&p)? == *sha256 {
                            fs::remove_file(&p)?;
                        } else {
                            park(path, &p)?;
                        }
                    }
                    if let Some(parent) = p.parent() {
                        fs::create_dir_all(parent)?;
                    }
                    fsx::move_path(&b, &p).with_context(|| format!("restore {path}"))?;
                }
            }
            Entry::Remove { path, backup } => {
                let (p, b) = (resolve(root, data, path), join(dir, backup));
                if b.exists() || fs::symlink_metadata(&b).is_ok() {
                    if fs::symlink_metadata(&p).is_ok() {
                        park(path, &p)?;
                    }
                    if let Some(parent) = p.parent() {
                        fs::create_dir_all(parent)?;
                    }
                    fsx::move_path(&b, &p).with_context(|| format!("restore {path}"))?;
                }
            }
            Entry::Move { from, to } => {
                let (f, t) = (resolve(root, data, from), resolve(root, data, to));
                if fs::symlink_metadata(&t).is_ok() {
                    if fs::symlink_metadata(&f).is_ok() {
                        park(from, &f)?;
                    }
                    if let Some(parent) = f.parent() {
                        fs::create_dir_all(parent)?;
                    }
                    fsx::move_path(&t, &f).with_context(|| format!("move {to} back to {from}"))?;
                }
            }
            Entry::MkDir { path } => {
                // What is still in a folder the transaction made was written since (a mod's runtime files): set aside.
                let p = resolve(root, data, path);
                if p.is_dir() {
                    if fs::read_dir(&p)?.next().is_none() {
                        fs::remove_dir(&p)?;
                    } else {
                        park(path, &p)?;
                    }
                }
            }
        }
    }
    tx.status = TxStatus::Reverted;
    tx.conflicts = conflicted;
    fsx::write_json(&dir.join("journal.json"), &tx)?;
    let _ = fs::remove_dir(dir.join("files"));
    Ok(tx)
}

fn unused(path: &Path) -> PathBuf {
    if fs::symlink_metadata(path).is_err() {
        return path.to_path_buf();
    }
    for n in 1.. {
        let p = PathBuf::from(format!("{}.{n}", path.display()));
        if fs::symlink_metadata(&p).is_err() {
            return p;
        }
    }
    unreachable!()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn snapshot(root: &Path) -> Vec<(String, String)> {
        fsx::entries_under(root)
            .into_iter()
            .filter(|p| !p.starts_with("NeoUMM/"))
            .map(|p| {
                let h = if p.ends_with('/') { String::new() } else { crate::hash::sha256_file(&root.join(&p)).unwrap() };
                (p, h)
            })
            .collect()
    }

    fn seed(root: &Path) {
        fs::create_dir_all(root.join("Mods/A")).unwrap();
        fs::write(root.join("Mods/A/Info.json"), "{}").unwrap();
        fs::write(root.join("Mods/A/A.dll"), "a1").unwrap();
        fs::create_dir_all(root.join("UMMMods/B")).unwrap();
        fs::write(root.join("UMMMods/B/Settings.xml"), "<s/>").unwrap();
        fs::write(root.join("winhttp.dll"), "old proxy").unwrap();
    }

    #[test]
    fn revert_restores_every_byte() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let before = snapshot(root);
        let mut tx = Tx::begin(root, "test", "t").unwrap();
        tx.write("winhttp.dll", b"new proxy").unwrap();
        tx.write("UnityModManager/UnityModManager.dll", b"umm").unwrap();
        tx.remove("Mods/A").unwrap();
        tx.rename("UMMMods/B", "Mods/B").unwrap();
        tx.remove("UMMMods").unwrap();
        let id = tx.commit().unwrap().id;
        assert_ne!(snapshot(root), before);
        let reverted = revert(root, &id).unwrap();
        assert!(reverted[0].conflicts.is_empty());
        assert_eq!(snapshot(root), before);
    }

    #[test]
    fn revert_keeps_changes_made_after_the_transaction() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let mut tx = Tx::begin(root, "test", "t").unwrap();
        tx.rename("UMMMods/B", "Mods/B").unwrap();
        tx.write("UnityModManager/Params.xml", b"defaults").unwrap();
        let id = tx.commit().unwrap().id;
        // The game ran: the mod saved its settings, and the user changed a file the transaction wrote.
        fs::write(root.join("Mods/B/Settings.xml"), "<s changed/>").unwrap();
        fs::write(root.join("UnityModManager/Params.xml"), "user edit").unwrap();
        let reverted = revert(root, &id).unwrap();
        assert_eq!(fs::read_to_string(root.join("UMMMods/B/Settings.xml")).unwrap(), "<s changed/>");
        assert_eq!(reverted[0].conflicts, vec!["UnityModManager/Params.xml".to_string()]);
        let parked = journal_dir(root).join(&id).join("conflicts/UnityModManager/Params.xml");
        assert_eq!(fs::read_to_string(parked).unwrap(), "user edit");
    }

    #[test]
    fn an_open_transaction_is_rolled_back() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let before = snapshot(root);
        {
            let mut tx = Tx::begin(root, "test", "t").unwrap();
            tx.write("winhttp.dll", b"new").unwrap();
            tx.remove("Mods/A").unwrap();
            // Crash: never committed. Also an entry logged whose change never happened.
            tx.log(Entry::Remove { path: "UMMMods/B".into(), backup: "files/99".into() }).unwrap();
        }
        assert_eq!(recover(root).unwrap().len(), 1);
        assert_eq!(snapshot(root), before);
        assert!(recover(root).unwrap().is_empty());
    }

    #[test]
    fn old_transactions_lose_their_backups() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let mut ids = Vec::new();
        for i in 0..KEEP + 2 {
            let mut tx = Tx::begin(root, "t", "").unwrap();
            tx.write("Mods/A/A.dll", format!("v{i}").as_bytes()).unwrap();
            ids.push(tx.commit().unwrap().id);
        }
        let h = history(root);
        assert_eq!(h.iter().filter(|t| t.status == TxStatus::Pruned).count(), 2);
        assert!(!journal_dir(root).join(&ids[0]).join("files").exists());
        assert!(journal_dir(root).join(&ids[2]).join("files/0").exists());
        assert!(revert(root, &ids[1]).is_err());
        assert_eq!(revert(root, &ids[2]).unwrap().len(), KEEP);
        assert_eq!(fs::read_to_string(root.join("Mods/A/A.dll")).unwrap(), "v1");
    }

    #[test]
    fn another_process_s_open_transaction_is_left_alone() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let mut tx = Tx::begin(root, "test", "t").unwrap();
        tx.write("winhttp.dll", b"new").unwrap();
        // Still being written (its lock is held): not a crash's leftover.
        assert!(recover(root).unwrap().is_empty());
        assert_eq!(fs::read_to_string(root.join("winhttp.dll")).unwrap(), "new");
        tx.commit().unwrap();
    }

    #[test]
    fn reverting_an_older_transaction_reverts_the_newer_ones_first() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let before = snapshot(root);
        let mut a = Tx::begin(root, "a", "").unwrap();
        a.write("Mods/A/A.dll", b"a2").unwrap();
        let a = a.commit().unwrap().id;
        let mut b = Tx::begin(root, "b", "").unwrap();
        b.write("Mods/A/A.dll", b"a3").unwrap();
        b.commit().unwrap();
        let done = revert(root, &a).unwrap();
        assert_eq!(done.len(), 2);
        assert_eq!(snapshot(root), before);
    }

    #[test]
    fn revert_replace_recreates_missing_parent_dir() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let mut tx = Tx::begin(root, "test", "t").unwrap();
        tx.write("Mods/A/A.dll", b"a2").unwrap();
        let id = tx.commit().unwrap().id;
        // User deletes Mods/A after the transaction.
        fs::remove_dir_all(root.join("Mods/A")).unwrap();
        revert(root, &id).unwrap();
        assert_eq!(fs::read_to_string(root.join("Mods/A/A.dll")).unwrap(), "a1");
    }

    #[test]
    fn write_many_rollback_and_crash_safety() {
        let t = tempfile::tempdir().unwrap();
        let root = t.path();
        seed(root);
        let before = snapshot(root);

        // 1) Create, replace, identical-skip, and dir-replace in one batch, then revert.
        let mut tx = Tx::begin(root, "test", "batch").unwrap();
        tx.write_many(&[
            ("winhttp.dll", b"new proxy"),
            ("Mods/A/A.dll", b"a1"), // identical: skipped
            ("Mods/New/Sub/F.dll", b"created"),
            ("UMMMods/B", b"now a file"), // replaces directory
        ])
        .unwrap();
        let id = tx.commit().unwrap().id;
        assert_eq!(fs::read(root.join("winhttp.dll")).unwrap(), b"new proxy");
        assert_eq!(fs::read(root.join("Mods/New/Sub/F.dll")).unwrap(), b"created");
        assert_eq!(fs::read(root.join("UMMMods/B")).unwrap(), b"now a file");
        let reverted = revert(root, &id).unwrap();
        assert!(reverted[0].conflicts.is_empty());
        assert_eq!(snapshot(root), before);

        // 2) Simulated crash: transaction left open after write_many is cleanly recovered.
        {
            let mut tx = Tx::begin(root, "test", "crash").unwrap();
            tx.write_many(&[("winhttp.dll", b"crashed"), ("Mods/Crash/X.dll", b"x")]).unwrap();
        }
        assert_eq!(recover(root).unwrap().len(), 1);
        assert_eq!(snapshot(root), before);
    }

    #[test]
    fn write_many_benchmark_200_files() {
        let n = 200usize;
        let files: Vec<(String, Vec<u8>)> = (0..n).map(|i| (format!("Mods/Bench/f_{i:03}.dll"), vec![i as u8; 1024])).collect();

        let t1 = tempfile::tempdir().unwrap();
        let start_single = std::time::Instant::now();
        {
            let mut tx = Tx::begin(t1.path(), "bench", "single").unwrap();
            for (rel, data) in &files {
                tx.write(rel, data).unwrap();
            }
            tx.commit().unwrap();
        }
        let dur_single = start_single.elapsed();

        let t2 = tempfile::tempdir().unwrap();
        let refs: Vec<(&str, &[u8])> = files.iter().map(|(r, d)| (r.as_str(), d.as_slice())).collect();
        let start_batch = std::time::Instant::now();
        {
            let mut tx = Tx::begin(t2.path(), "bench", "batch").unwrap();
            tx.write_many(&refs).unwrap();
            tx.commit().unwrap();
        }
        let dur_batch = start_batch.elapsed();

        let speedup = dur_single.as_secs_f64() / dur_batch.as_secs_f64().max(1e-9);
        eprintln!("Tx::write ({n} files): {dur_single:?} vs Tx::write_many: {dur_batch:?} ({speedup:.2}x)");
        assert!(dur_batch < dur_single, "expected write_many ({dur_batch:?}) < write loop ({dur_single:?})");
    }
}
