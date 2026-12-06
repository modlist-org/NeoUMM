//! NeoUMM releases on GitHub: the newest one, and replacing this installer with it.
//!
//! A release is tagged with the NeoUMM version (`v26.0.1`) and carries each program for each platform as a bare
//! file: `neoumm-installer-linux-x64`, `neoumm-windows-x64.exe`, … (platforms: linux-x64, windows-x64, macos-arm64,
//! macos-x64). GitHub publishes each file's sha256, which is checked.

use crate::fsx;
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// The newest release. `NEOUMM_RELEASES` points elsewhere (`file://…` works, for a local copy of the API's answer).
pub const LATEST: &str = "https://api.github.com/repos/modlist-org/NeoUMM/releases/latest";

#[derive(Debug, Clone, Serialize)]
pub struct Release {
    /// The NeoUMM version, without the tag's `v`.
    pub version: String,
    /// The release's page.
    pub url: String,
    #[serde(skip)]
    assets: Vec<Asset>,
}

#[derive(Debug, Clone, Deserialize)]
struct Asset {
    name: String,
    browser_download_url: String,
    /// `sha256:<hex>`.
    #[serde(default)]
    digest: Option<String>,
}

#[derive(Deserialize)]
struct GitHubRelease {
    tag_name: String,
    #[serde(default)]
    html_url: String,
    #[serde(default)]
    assets: Vec<Asset>,
}

fn get(url: &str) -> Result<Vec<u8>> {
    match url.strip_prefix("file://") {
        Some(path) => std::fs::read(path).with_context(|| format!("read {path}")),
        None => crate::provider::fetch(url).map(|r| r.0),
    }
}

pub fn latest() -> Result<Release> {
    let url = std::env::var("NEOUMM_RELEASES").unwrap_or_else(|_| LATEST.into());
    let r: GitHubRelease = serde_json::from_slice(&get(&url)?).with_context(|| format!("{url} is not a release"))?;
    Ok(Release { version: r.tag_name.trim_start_matches('v').to_string(), url: r.html_url, assets: r.assets })
}

/// This build's platform, as release files name it.
pub fn platform() -> &'static str {
    match (std::env::consts::OS, std::env::consts::ARCH) {
        ("windows", _) => "windows-x64",
        ("macos", "aarch64") => "macos-arm64",
        ("macos", _) => "macos-x64",
        _ => "linux-x64",
    }
}

impl Release {
    pub fn newer_than(&self, current: &str) -> bool {
        crate::version::is_newer(&self.version, current)
    }

    /// Replaces this program, and the other NeoUMM program beside it (the installer and `neoumm`), with this
    /// release's. When running as a Linux AppImage (`APPIMAGE` set), replaces that `.AppImage` file instead.
    /// The old files are kept as `<name>.old` until the next start ([`clean_old`]): a running program
    /// can be renamed, but on Windows not deleted. Returns the files replaced; the new ones run from the next start.
    pub fn install(&self) -> Result<Vec<PathBuf>> {
        if let Some(appimage) = appimage_path() {
            return self.install_appimage(&appimage);
        }
        let exe = std::env::current_exe()?;
        let dir = exe.parent().context("no folder for this program")?;
        self.install_in(dir)
    }

    pub(crate) fn install_appimage(&self, appimage: &Path) -> Result<Vec<PathBuf>> {
        let file = format!("NeoUMM-{}.AppImage", platform());
        let asset = self.assets.iter().find(|a| a.name == file).with_context(|| format!("release {} has no {file}", self.version))?;
        let bytes = get(&asset.browser_download_url)?;
        if let Some(want) = asset.digest.as_deref().and_then(|d| d.strip_prefix("sha256:")) {
            let sha = crate::hash::sha256_bytes(&bytes);
            if !sha.eq_ignore_ascii_case(want) {
                bail!("{file}: sha256 {sha} is not the {want} the release lists");
            }
        }
        replace(appimage, &bytes)?;
        Ok(vec![appimage.to_path_buf()])
    }

    pub(crate) fn install_in(&self, dir: &Path) -> Result<Vec<PathBuf>> {
        let ext = if cfg!(windows) { ".exe" } else { "" };
        let plat = platform();
        // Every file is downloaded and checked before any is replaced: never one program new and the other old.
        let mut got = Vec::new();
        for name in ["neoumm-installer", "neoumm"] {
            let file = format!("{name}-{plat}{ext}");
            let mut targets = Vec::new();
            for cand in [format!("{name}{ext}"), file.clone()] {
                let path = dir.join(cand);
                if path.is_file() && !targets.contains(&path) {
                    targets.push(path);
                }
            }
            if targets.is_empty() {
                continue;
            }
            let asset = self.assets.iter().find(|a| a.name == file).with_context(|| format!("release {} has no {file}", self.version))?;
            let bytes = get(&asset.browser_download_url)?;
            if let Some(want) = asset.digest.as_deref().and_then(|d| d.strip_prefix("sha256:")) {
                let sha = crate::hash::sha256_bytes(&bytes);
                if !sha.eq_ignore_ascii_case(want) {
                    bail!("{file}: sha256 {sha} is not the {want} the release lists");
                }
            }
            for path in targets {
                got.push((path, bytes.clone()));
            }
        }
        if got.is_empty() {
            bail!("no NeoUMM program in {}", dir.display());
        }
        for (path, bytes) in &got {
            replace(path, bytes)?;
        }
        Ok(got.into_iter().map(|(p, _)| p).collect())
    }
}

fn old(path: &Path) -> PathBuf {
    let mut s = path.as_os_str().to_owned();
    s.push(".old");
    PathBuf::from(s)
}

fn replace(path: &Path, bytes: &[u8]) -> Result<()> {
    let mut new = path.as_os_str().to_owned();
    new.push(".new");
    let new = PathBuf::from(new);
    fsx::atomic_write(&new, bytes)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&new, std::fs::Permissions::from_mode(0o755))?;
    }
    let _ = std::fs::remove_file(old(path));
    std::fs::rename(path, old(path)).with_context(|| format!("move {} aside", path.display()))?;
    if let Err(e) = std::fs::rename(&new, path) {
        // Put the running one back rather than leave no program.
        let _ = std::fs::rename(old(path), path);
        return Err(e).with_context(|| format!("put the new {} in place", path.display()));
    }
    Ok(())
}

fn appimage_path() -> Option<PathBuf> {
    if !cfg!(target_os = "linux") {
        return None;
    }
    std::env::var_os("APPIMAGE").filter(|v| !v.is_empty()).map(PathBuf::from)
}

/// Removes what [`Release::install`] moved aside last time.
pub fn clean_old() {
    if let Some(appimage) = appimage_path() {
        let _ = std::fs::remove_file(old(&appimage));
        return;
    }
    let Some(dir) = std::env::current_exe().ok().and_then(|e| e.parent().map(Path::to_path_buf)) else { return };
    clean_old_in(&dir);
}

pub(crate) fn clean_old_in(dir: &Path) {
    let ext = if cfg!(windows) { ".exe" } else { "" };
    let plat = platform();
    for name in ["neoumm-installer", "neoumm"] {
        for cand in [format!("{name}{ext}"), format!("{name}-{plat}{ext}")] {
            let _ = std::fs::remove_file(old(&dir.join(cand)));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn replaces_a_file_and_keeps_the_old_one_aside() {
        let t = tempfile::tempdir().unwrap();
        let p = t.path().join("neoumm");
        std::fs::write(&p, b"old").unwrap();
        replace(&p, b"new").unwrap();
        assert_eq!(std::fs::read(&p).unwrap(), b"new");
        assert_eq!(std::fs::read(old(&p)).unwrap(), b"old");
        // Again: the previous `.old` makes way.
        replace(&p, b"newer").unwrap();
        assert_eq!((std::fs::read(&p).unwrap(), std::fs::read(old(&p)).unwrap()), (b"newer".to_vec(), b"new".to_vec()));
    }

    #[test]
    fn reads_a_github_release() {
        let t = tempfile::tempdir().unwrap();
        let f = t.path().join("latest.json");
        std::fs::write(&f, r#"{"tag_name":"v26.1.0","html_url":"https://github.com/modlist-org/NeoUMM/releases/tag/v26.1.0","assets":[{"name":"neoumm-linux-x64","browser_download_url":"https://x/neoumm-linux-x64","digest":"sha256:00"}]}"#).unwrap();
        // SAFETY: the only test that sets NEOUMM_RELEASES.
        unsafe { std::env::set_var("NEOUMM_RELEASES", format!("file://{}", f.display())) };
        let r = latest().unwrap();
        assert_eq!(r.version, "26.1.0");
        assert!(r.newer_than("26.0.0") && !r.newer_than("26.1.0") && !r.newer_than("27.0.0"));
        assert_eq!(r.assets[0].digest.as_deref(), Some("sha256:00"));
    }

    #[test]
    fn install_and_clean_old_handle_platform_suffix() {
        let t = tempfile::tempdir().unwrap();
        let ext = if cfg!(windows) { ".exe" } else { "" };
        let plat = platform();
        let bin_name = format!("neoumm-installer-{plat}{ext}");
        let bin = t.path().join(&bin_name);
        std::fs::write(&bin, b"old-bin").unwrap();
        let payload = t.path().join("payload.bin");
        std::fs::write(&payload, b"new-bin").unwrap();
        let rel = Release {
            version: "26.2.0".into(),
            url: String::new(),
            assets: vec![Asset {
                name: bin_name.clone(),
                browser_download_url: format!("file://{}", payload.display()),
                digest: Some(format!("sha256:{}", crate::hash::sha256_bytes(b"new-bin"))),
            }],
        };
        let replaced = rel.install_in(t.path()).unwrap();
        assert_eq!(replaced, vec![bin.clone()]);
        assert_eq!(std::fs::read(&bin).unwrap(), b"new-bin");
        assert!(old(&bin).is_file());
        clean_old_in(t.path());
        assert!(!old(&bin).exists());
    }

    #[test]
    fn install_appimage_verifies_sha256_and_replaces() {
        let t = tempfile::tempdir().unwrap();
        let appimage = t.path().join("NeoUMM-linux-x64.AppImage");
        std::fs::write(&appimage, b"old-appimage").unwrap();
        let payload = t.path().join("new.AppImage");
        std::fs::write(&payload, b"new-appimage").unwrap();
        let rel = Release {
            version: "26.0.4".into(),
            url: String::new(),
            assets: vec![Asset {
                name: format!("NeoUMM-{}.AppImage", platform()),
                browser_download_url: format!("file://{}", payload.display()),
                digest: Some(format!("sha256:{}", crate::hash::sha256_bytes(b"new-appimage"))),
            }],
        };
        let replaced = rel.install_appimage(&appimage).unwrap();
        assert_eq!(replaced, vec![appimage.clone()]);
        assert_eq!(std::fs::read(&appimage).unwrap(), b"new-appimage");
        assert_eq!(std::fs::read(old(&appimage)).unwrap(), b"old-appimage");
    }
}
