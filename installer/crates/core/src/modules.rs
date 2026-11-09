//! Modules: bundles of providers and provider formats, as data.
//! - The base module is built in and holds modlist.org.
//! - Other modules come from a module index and live in `<app data>/modules/<id>.json`. A module names the games it
//!   is for, and is only offered (and downloaded) when one of them is installed: TUF needs ADOFAI.
//!
//! Modules are JSON only. They describe where mods are listed and downloaded; they can never run code, so a module
//! from anywhere can at worst list mods, which are hash-checked and marked unverified like any third-party source.

use crate::fsx;
use crate::provider::{JsonApi, ProviderConfig};
use crate::settings::Settings;
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::PathBuf;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Module {
    pub schema: u32,
    pub id: String,
    pub name: String,
    pub version: String,
    #[serde(default)]
    pub description: String,
    /// Game module ids this is for; empty means every game.
    #[serde(default)]
    pub games: Vec<String>,
    /// Provider formats this module defines, by name.
    #[serde(default)]
    pub formats: BTreeMap<String, JsonApi>,
    #[serde(default)]
    pub providers: Vec<ProviderConfig>,
    /// Built into the installer (can't be removed).
    #[serde(skip)]
    pub builtin: bool,
}

impl Module {
    pub fn for_game(&self, game: &str) -> bool {
        self.games.is_empty() || self.games.iter().any(|g| g == game)
    }
}

const BASE: &str = include_str!("../modules/base.json");

/// The index of downloadable modules. `NEOUMM_MODULE_INDEX` (or the setting) points elsewhere, including a local
/// `file://` index for development.
pub const DEFAULT_INDEX: &str = "https://git.yunizun.org/square3ang/NeoUMM/raw/branch/master/installer/modules/index.json";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IndexEntry {
    pub id: String,
    pub name: String,
    pub version: String,
    #[serde(default)]
    pub description: String,
    #[serde(default)]
    pub games: Vec<String>,
    /// Relative to the index, or absolute.
    pub url: String,
    pub sha256: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Index {
    pub schema: u32,
    pub modules: Vec<IndexEntry>,
}

pub fn dir() -> PathBuf {
    crate::settings::dir().join("modules")
}

/// The base module and every installed one.
pub fn installed() -> Vec<Module> {
    let mut base: Module = serde_json::from_str(BASE).expect("built-in base module");
    base.builtin = true;
    let mut out = vec![base];
    let mut files: Vec<_> = std::fs::read_dir(dir()).into_iter().flatten().flatten().map(|e| e.path()).collect();
    files.sort();
    for p in files.into_iter().filter(|p| p.extension().is_some_and(|e| e == "json")) {
        if let Ok(m) = fsx::read_json::<Module>(&p) {
            out.push(m);
        }
    }
    out
}

/// The providers for a game: those of its modules, then the ones the user added. A format the user picked is
/// filled in from whichever module defines it; the user's on/off choice applies to all.
pub fn providers(settings: &Settings, game: &str) -> Vec<ProviderConfig> {
    let mods: Vec<Module> = installed().into_iter().filter(|m| m.for_game(game)).collect();
    let format = |name: &str| mods.iter().find_map(|m| m.formats.get(name).cloned());
    let mut out = Vec::new();
    for m in &mods {
        for p in &m.providers {
            let mut p = p.clone();
            p.module = m.id.clone();
            out.push(p);
        }
    }
    out.extend(settings.providers.iter().cloned());
    for p in &mut out {
        if p.api.is_none() && p.format != crate::provider::MODLIST {
            p.api = format(&p.format);
        }
        if settings.disabled_providers.contains(&p.id) {
            p.enabled = false;
        }
    }
    out
}

/// Format names a user can pick when adding a provider for this game.
pub fn formats(game: &str) -> Vec<String> {
    let mut v = vec![crate::provider::MODLIST.to_string()];
    for m in installed().into_iter().filter(|m| m.for_game(game)) {
        v.extend(m.formats.into_keys());
    }
    v
}

pub fn index_url(settings: &Settings) -> String {
    std::env::var("NEOUMM_MODULE_INDEX").ok().or_else(|| Some(settings.module_index.clone()).filter(|s| !s.is_empty())).unwrap_or_else(|| DEFAULT_INDEX.into())
}

fn get(url: &str) -> Result<Vec<u8>> {
    match url.strip_prefix("file://") {
        Some(path) => std::fs::read(path).with_context(|| format!("read {path}")),
        None => Ok(crate::provider::fetch(url)?.0),
    }
}

pub fn fetch_index(url: &str) -> Result<Index> {
    serde_json::from_slice(&get(url)?).context("parse the module index")
}

/// Index modules for the given games that aren't installed, or are older than the index's.
pub fn wanted(index: &Index, games: &[String]) -> Vec<IndexEntry> {
    let have = installed();
    index
        .modules
        .iter()
        .filter(|e| e.games.is_empty() || e.games.iter().any(|g| games.contains(g)))
        .filter(|e| have.iter().find(|m| m.id == e.id).is_none_or(|m| !m.builtin && crate::version::is_newer(&e.version, &m.version)))
        .cloned()
        .collect()
}

/// Downloads a module, checks its hash against the index, and installs it.
pub fn install(index_url: &str, e: &IndexEntry) -> Result<Module> {
    let url = if e.url.contains("://") { e.url.clone() } else { format!("{}/{}", index_url.rsplit_once('/').map(|(b, _)| b).unwrap_or(""), e.url) };
    let bytes = get(&url)?;
    let sha = crate::hash::sha256_bytes(&bytes);
    if !sha.eq_ignore_ascii_case(&e.sha256) {
        bail!("module {}: sha256 {sha} is not the {} the index lists", e.id, e.sha256);
    }
    let m: Module = serde_json::from_slice(fsx::strip_bom(&bytes)).with_context(|| format!("module {} is not valid", e.id))?;
    if m.id != e.id || m.id == "base" || fsx::safe_rel(&m.id)?.contains('/') {
        bail!("module {} names itself {}", e.id, m.id);
    }
    fsx::atomic_write(&dir().join(format!("{}.json", m.id)), &bytes)?;
    Ok(m)
}

/// Installs every index module for the detected games (TUF once ADOFAI is found). Returns what it installed.
pub fn sync(settings: &Settings, games: &[String]) -> Result<Vec<Module>> {
    let url = index_url(settings);
    let index = fetch_index(&url)?;
    wanted(&index, games).iter().map(|e| install(&url, e)).collect()
}

pub fn remove(id: &str) -> Result<()> {
    let p = dir().join(format!("{}.json", fsx::safe_rel(id)?));
    if !p.is_file() {
        bail!("module {id} is not installed");
    }
    std::fs::remove_file(p)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_shipped_index_matches_its_modules() {
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../modules");
        let index: Index = fsx::read_json(&root.join("index.json")).unwrap();
        for e in &index.modules {
            let bytes = std::fs::read(root.join(&e.url)).unwrap();
            assert_eq!(crate::hash::sha256_bytes(&bytes), e.sha256, "{} changed: update its sha256 in index.json", e.id);
            let m: Module = serde_json::from_slice(&bytes).unwrap();
            assert_eq!((m.id.as_str(), m.version.as_str(), &m.games), (e.id.as_str(), e.version.as_str(), &e.games));
        }
    }

    #[test]
    fn modules_install_only_for_their_games() {
        let t = tempfile::tempdir().unwrap();
        // SAFETY: tests that touch NEOUMM_INSTALLER_HOME run in this one test.
        unsafe { std::env::set_var("NEOUMM_INSTALLER_HOME", t.path()) };
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../modules");
        let url = format!("file://{}", root.join("index.json").display());
        let index = fetch_index(&url).unwrap();
        assert!(wanted(&index, &["rhythm-doctor".into()]).is_empty());
        let w = wanted(&index, &["adofai".into()]);
        assert_eq!(w.iter().map(|e| e.id.as_str()).collect::<Vec<_>>(), ["tuf"]);
        install(&url, &w[0]).unwrap();
        assert!(wanted(&index, &["adofai".into()]).is_empty());

        let s = crate::settings::load();
        let ids = |g: &str| providers(&s, g).into_iter().map(|p| p.id).collect::<Vec<_>>();
        assert_eq!(ids("adofai"), ["modlist", "tuf"]);
        assert_eq!(ids("other"), ["modlist"]);
        assert!(providers(&s, "adofai")[1].api.is_some());

        let mut bad = w[0].clone();
        bad.sha256 = "00".into();
        assert!(install(&url, &bad).unwrap_err().to_string().contains("sha256"));
        remove("tuf").unwrap();
        assert_eq!(ids("adofai"), ["modlist"]);
    }
}
