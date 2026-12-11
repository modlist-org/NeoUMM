//! File helpers: atomic writes, safe relative paths, tree walks.

use anyhow::{Context, Result, bail};
use std::fs;
use std::io::Write;
use std::path::{Component, Path, PathBuf};

/// Writes through a temporary file and a rename, so a crash leaves the old file or the new one, never half of one.
pub fn atomic_write(path: &Path, bytes: &[u8]) -> Result<()> {
    atomic_write_impl(path, bytes, true)
}

/// Same as [`atomic_write`] without a per-file `sync_all`, for batched writes where durability is enforced at the
/// transaction/journal boundary.
pub fn atomic_write_nosync(path: &Path, bytes: &[u8]) -> Result<()> {
    atomic_write_impl(path, bytes, false)
}

fn atomic_write_impl(path: &Path, bytes: &[u8], sync: bool) -> Result<()> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    if let Some(dir) = path.parent() {
        fs::create_dir_all(dir)?;
    }
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    let tmp = path.with_file_name(format!(".{name}.{}.{seq}.tmp", std::process::id()));
    let write_res = (|| -> Result<()> {
        let mut f = fs::File::create(&tmp).with_context(|| format!("create {}", tmp.display()))?;
        f.write_all(bytes)?;
        if sync {
            f.sync_all()?;
        }
        // Close handle before rename: Windows rejects renaming an open file (ERROR_SHARING_VIOLATION).
        drop(f);
        // Replaces an existing file on Windows too (MoveFileExW with MOVEFILE_REPLACE_EXISTING).
        fs::rename(&tmp, path)?;
        Ok(())
    })();
    if write_res.is_err() {
        let _ = fs::remove_file(&tmp);
    }
    write_res
}

pub fn write_json<T: serde::Serialize>(path: &Path, value: &T) -> Result<()> {
    let mut bytes = serde_json::to_vec_pretty(value)?;
    bytes.push(b'\n');
    atomic_write(path, &bytes)
}

pub fn read_json<T: serde::de::DeserializeOwned>(path: &Path) -> Result<T> {
    let bytes = fs::read(path).with_context(|| format!("read {}", path.display()))?;
    serde_json::from_slice(strip_bom(&bytes)).with_context(|| format!("parse {}", path.display()))
}

pub fn strip_bom(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes)
}

/// A path inside a game folder, with `/` separators. Refuses absolute paths and `..`, so an archive or a provider
/// can never name a file outside the folder.
pub fn safe_rel(path: &str) -> Result<String> {
    let path = path.replace('\\', "/");
    let mut parts = Vec::new();
    for c in Path::new(&path).components() {
        match c {
            Component::Normal(p) => parts.push(p.to_string_lossy().into_owned()),
            Component::CurDir => {}
            _ => bail!("unsafe path in archive or plan: {path}"),
        }
    }
    if parts.is_empty() {
        bail!("empty path");
    }
    Ok(parts.join("/"))
}

pub fn join(root: &Path, rel: &str) -> PathBuf {
    let mut p = root.to_path_buf();
    for part in rel.split('/') {
        p.push(part);
    }
    p
}

/// Canonicalizes `p` and strips Windows verbatim `\\?\` prefixes (`\\?\C:\...` -> `C:\...`,
/// `\\?\UNC\server\share\...` -> `\\server\share\...`) so subsequent joins work with `/` too.
pub fn canonicalize(p: &Path) -> std::io::Result<PathBuf> {
    let c = p.canonicalize()?;
    if cfg!(windows) { Ok(strip_verbatim(c)) } else { Ok(c) }
}

fn strip_verbatim(p: PathBuf) -> PathBuf {
    let Some(s) = p.to_str() else { return p };
    if let Some(unc) = s.strip_prefix(r"\\?\UNC\") {
        PathBuf::from(format!(r"\\{unc}"))
    } else if let Some(rest) = s.strip_prefix(r"\\?\") {
        PathBuf::from(rest)
    } else {
        p
    }
}

/// Every file under `dir`, as `/`-separated paths relative to it, sorted.
pub fn files_under(dir: &Path) -> Vec<String> {
    let mut out = Vec::new();
    walk(dir, "", &mut out, false);
    out.sort();
    out
}

/// Every file and directory under `dir` (directories end in `/`), sorted.
pub fn entries_under(dir: &Path) -> Vec<String> {
    let mut out = Vec::new();
    walk(dir, "", &mut out, true);
    out.sort();
    out
}

fn walk(dir: &Path, prefix: &str, out: &mut Vec<String>, dirs: bool) {
    let Ok(rd) = fs::read_dir(dir) else { return };
    for e in rd.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        let rel = if prefix.is_empty() { name.clone() } else { format!("{prefix}/{name}") };
        let Ok(ft) = e.file_type() else { continue };
        if ft.is_dir() {
            if dirs {
                out.push(format!("{rel}/"));
            }
            walk(&e.path(), &rel, out, dirs);
        } else {
            out.push(rel);
        }
    }
}

/// Copies a file through a temporary name beside `to`, so `to` is whole or absent. A reflink (no data copied)
/// where the filesystem can: btrfs, XFS, APFS, ReFS.
pub fn clone_file(from: &Path, to: &Path) -> Result<()> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let name = to.file_name().unwrap_or_default().to_string_lossy();
    let tmp = to.with_file_name(format!(".{name}.{}.{seq}.neoumm-tmp", std::process::id()));
    let res = (|| -> Result<()> {
        reflink_copy::reflink_or_copy(from, &tmp).with_context(|| format!("copy {}", from.display()))?;
        fs::rename(&tmp, to)?;
        Ok(())
    })();
    if res.is_err() {
        let _ = fs::remove_file(&tmp);
    }
    res
}

fn clear_readonly(path: &Path) {
    if let Ok(meta) = fs::symlink_metadata(path) {
        let mut perms = meta.permissions();
        if perms.readonly() {
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                perms.set_mode(perms.mode() | 0o200);
            }
            #[cfg(not(unix))]
            perms.set_readonly(false);
            let _ = fs::set_permissions(path, perms);
        }
        if meta.file_type().is_dir() {
            for entry in fs::read_dir(path).into_iter().flatten().flatten() {
                clear_readonly(&entry.path());
            }
        }
    }
}

/// Removes a file, symlink, or directory tree, returning the raw `io::Result` (useful for retry loops).
pub(crate) fn remove_any_io(path: &Path) -> std::io::Result<()> {
    let meta = match fs::symlink_metadata(path) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(e),
    };
    let is_dir = meta.file_type().is_dir();
    let res = if is_dir { fs::remove_dir_all(path) } else { fs::remove_file(path) };
    match res {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied => {
            clear_readonly(path);
            if is_dir { fs::remove_dir_all(path) } else { fs::remove_file(path) }
        }
        Err(e) => Err(e),
    }
}

/// Removes a file, symlink, or directory tree. Nothing to do if it doesn't exist.
pub(crate) fn remove_any(path: &Path) -> Result<()> {
    remove_any_io(path).with_context(|| format!("remove {}", path.display()))
}

/// Recursively copies a file, symlink, or directory tree from `from` to `to`. Cleans up `to` on error.
pub(crate) fn copy_tree(from: &Path, to: &Path) -> Result<()> {
    let res = copy_tree_inner(from, to);
    if res.is_err() {
        let _ = remove_any(to);
    }
    res
}

fn copy_tree_inner(from: &Path, to: &Path) -> Result<()> {
    let meta = fs::symlink_metadata(from).with_context(|| format!("stat {}", from.display()))?;
    let ft = meta.file_type();
    if ft.is_symlink() {
        let target = fs::read_link(from).with_context(|| format!("readlink {}", from.display()))?;
        if let Some(parent) = to.parent() {
            fs::create_dir_all(parent)?;
        }
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(&target, to).with_context(|| format!("symlink {}", to.display()))?;
        }
        #[cfg(windows)]
        {
            let linked = if from.is_dir() {
                std::os::windows::fs::symlink_dir(&target, to)
            } else {
                std::os::windows::fs::symlink_file(&target, to)
            };
            if linked.is_err() {
                if from.is_dir() {
                    copy_dir_entries(from, to)?;
                } else {
                    clone_file(from, to)?;
                }
            }
        }
        Ok(())
    } else if ft.is_dir() {
        copy_dir_entries(from, to)
    } else {
        if let Some(parent) = to.parent() {
            fs::create_dir_all(parent)?;
        }
        clone_file(from, to)
    }
}

fn copy_dir_entries(from: &Path, to: &Path) -> Result<()> {
    fs::create_dir_all(to).with_context(|| format!("create {}", to.display()))?;
    for entry in fs::read_dir(from).with_context(|| format!("read {}", from.display()))? {
        let entry = entry?;
        copy_tree_inner(&entry.path(), &to.join(entry.file_name()))?;
    }
    Ok(())
}

/// Moves a file or directory across volumes by staging a full copy beside `to`, renaming it into place, and
/// removing `from`.
pub(crate) fn move_path_copy(from: &Path, to: &Path) -> Result<()> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    if let Some(parent) = to.parent() {
        fs::create_dir_all(parent)?;
    }
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let name = to.file_name().unwrap_or_default().to_string_lossy();
    let tmp = to.with_file_name(format!(".{name}.{}.{seq}.neoumm-mv", std::process::id()));
    copy_tree(from, &tmp)?;
    if let Err(e) = fs::rename(&tmp, to) {
        let _ = remove_any(&tmp);
        return Err(e).with_context(|| format!("move {} to {}", from.display(), to.display()));
    }
    remove_any(from)
}

/// Moves a file or folder from `from` to `to`. Uses a fast same-filesystem `rename` first, falling back to
/// staged copy-and-remove when `from` and `to` live on different volumes/filesystems.
pub fn move_path(from: &Path, to: &Path) -> Result<()> {
    if let Some(parent) = to.parent() {
        fs::create_dir_all(parent)?;
    }
    match fs::rename(from, to) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::CrossesDevices => move_path_copy(from, to),
        Err(e) => Err(e).with_context(|| format!("move {} to {}", from.display(), to.display())),
    }
}

pub fn now_iso() -> String {
    // Seconds since the epoch, as UTC ISO 8601, without a date crate.
    let secs = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    let (days, rem) = (secs / 86400, secs % 86400);
    let (y, m, d) = civil_from_days(days as i64);
    format!("{y:04}-{m:02}-{d:02}T{:02}:{:02}:{:02}Z", rem / 3600, rem % 3600 / 60, rem % 60)
}

// Howard Hinnant's days-to-civil.
fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719468;
    let era = z.div_euclid(146097);
    let doe = z.rem_euclid(146097);
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let m = if mp < 10 { mp + 3 } else { mp - 9 } as u32;
    (if m <= 2 { y + 1 } else { y }, m, d)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn refuses_paths_outside_the_folder() {
        assert_eq!(safe_rel("Mods\\Quartz/./a.dll").unwrap(), "Mods/Quartz/a.dll");
        assert!(safe_rel("../evil.dll").is_err());
        assert!(safe_rel("/etc/passwd").is_err());
        assert!(safe_rel("Mods/../../x").is_err());
    }

    #[test]
    fn dates() {
        assert_eq!(civil_from_days(0), (1970, 1, 1));
        assert_eq!(civil_from_days(20_766), (2026, 11, 9));
    }

    #[test]
    fn atomic_write_is_safe_under_concurrent_writes() {
        let t = tempfile::tempdir().unwrap();
        let target = t.path().join("settings.json");
        std::thread::scope(|s| {
            for i in 0..8 {
                let target = target.clone();
                s.spawn(move || {
                    let payload = format!("{{\"worker\":{i}}}\n");
                    for _ in 0..10 {
                        atomic_write(&target, payload.as_bytes()).unwrap();
                    }
                });
            }
        });
        let content = fs::read_to_string(&target).unwrap();
        assert!(content.starts_with("{\"worker\":") && content.ends_with("}\n"));
        // No leftover temp files.
        assert_eq!(files_under(t.path()), vec!["settings.json"]);
    }

    #[test]
    fn strip_verbatim_handles_drive_unc_and_normal_paths() {
        assert_eq!(strip_verbatim(PathBuf::from(r"\\?\C:\Games\ADOFAI")), PathBuf::from(r"C:\Games\ADOFAI"));
        assert_eq!(strip_verbatim(PathBuf::from(r"\\?\UNC\srv\share\game")), PathBuf::from(r"\\srv\share\game"));
        assert_eq!(strip_verbatim(PathBuf::from(r"C:\Games\ADOFAI")), PathBuf::from(r"C:\Games\ADOFAI"));
        assert_eq!(strip_verbatim(PathBuf::from("/home/user/Games/ADOFAI")), PathBuf::from("/home/user/Games/ADOFAI"));
    }

    #[test]
    fn move_path_copy_moves_files_and_nested_directories() {
        let t = tempfile::tempdir().unwrap();
        let src_file = t.path().join("a.bin");
        fs::write(&src_file, b"hello").unwrap();
        let dst_file = t.path().join("sub/b.bin");
        move_path_copy(&src_file, &dst_file).unwrap();
        assert!(!src_file.exists());
        assert_eq!(fs::read(&dst_file).unwrap(), b"hello");

        let src_dir = t.path().join("tree");
        fs::create_dir_all(src_dir.join("nested")).unwrap();
        fs::write(src_dir.join("root.txt"), b"r").unwrap();
        fs::write(src_dir.join("nested/leaf.txt"), b"l").unwrap();
        let dst_dir = t.path().join("moved/tree");
        move_path_copy(&src_dir, &dst_dir).unwrap();
        assert!(!src_dir.exists());
        assert_eq!(fs::read(dst_dir.join("root.txt")).unwrap(), b"r");
        assert_eq!(fs::read(dst_dir.join("nested/leaf.txt")).unwrap(), b"l");
    }
}
