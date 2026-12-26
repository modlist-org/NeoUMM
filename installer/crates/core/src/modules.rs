//! Modules: bundles of providers and provider formats, as data.
//! - The base module is built in and holds modlist.org, for every game: a game it doesn't list gets the mods it has
//!   for every game. TUF is built in too, shipped as its index copy (only for ADOFAI).
//! - Other modules come from a module index and live in `<app data>/modules/<id>.json`. A module names the games it
//!   is for, and is only offered (and downloaded) when one of them is installed. A newer index copy of a built-in
//!   module is downloaded the same way.
//! - A module can also be loaded by hand from a file or address ([`load`]); that is how another game gets its own mods.
//!
//! Modules are JSON only. They describe where mods are listed and downloaded; they can never run code, so a module
//! from anywhere can at worst list mods, whose downloads are hash-recorded like any other.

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
pub const DEFAULT_INDEX: &str = "https://raw.githubusercontent.com/modlist-org/NeoUMM/master/installer/modules/index.json";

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

/// The base module and every installed one. The modules this build ships (TUF) are built in: there without a
/// download, and not removable; a newer copy from the index takes their place.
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
    for (_, bytes) in SHIPPED.iter().filter(|(name, _)| *name != "index.json") {
        let mut shipped: Module = serde_json::from_slice(fsx::strip_bom(bytes)).expect("shipped module");
        shipped.builtin = true;
        match out.iter_mut().find(|m| m.id == shipped.id) {
            Some(m) if !crate::version::is_newer(&shipped.version, &m.version) => m.builtin = true,
            Some(m) => *m = shipped,
            None => out.push(shipped),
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

/// The index and modules this build shipped with, used when the default index can't be reached (offline, or
/// before it is published). Module bytes are still checked against the index's sha256.
const SHIPPED: &[(&str, &[u8])] = &[("index.json", include_bytes!("../../../modules/index.json")), ("tuf.json", include_bytes!("../../../modules/tuf.json"))];

fn get(url: &str) -> Result<Vec<u8>> {
    get_or_shipped(url, DEFAULT_INDEX.rsplit_once('/').map_or("", |(b, _)| b))
}

fn get_or_shipped(url: &str, shipped_base: &str) -> Result<Vec<u8>> {
    let fetched = match url.strip_prefix("file://") {
        Some(path) => std::fs::read(path).with_context(|| format!("read {path}")),
        None => crate::provider::fetch(url).map(|r| r.0),
    };
    let shipped = url.strip_prefix(shipped_base).and_then(|r| r.strip_prefix('/')).and_then(|name| SHIPPED.iter().find(|(n, _)| *n == name));
    match (fetched, shipped) {
        (Err(e), Some((_, bytes))) => {
            eprintln!("modules: {e:#}; using the copy built into the installer");
            Ok(bytes.to_vec())
        }
        (r, _) => r,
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
        .filter(|e| have.iter().find(|m| m.id == e.id).is_none_or(|m| crate::version::is_newer(&e.version, &m.version)))
        .cloned()
        .collect()
}

/// Downloads a module, checks its hash against the index, and installs it.
pub fn install(index_url: &str, e: &IndexEntry) -> Result<Module> {
    let url = if e.url.contains("://") { e.url.clone() } else { format!("{}/{}", index_url.rsplit_once(['/', '\\']).map(|(b, _)| b).unwrap_or(""), e.url) };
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

/// Installs a module from a file or an `https://` address, not from the index: how a game outside modlist.org gets
/// its own mods in Explore.
pub fn load(src: &str) -> Result<Module> {
    let bytes = if src.starts_with("https://") { crate::provider::fetch(src)?.0 } else { std::fs::read(src.strip_prefix("file://").unwrap_or(src)).with_context(|| format!("read {src}"))? };
    let m: Module = serde_json::from_slice(fsx::strip_bom(&bytes)).with_context(|| format!("{src} is not a module"))?;
    if m.id.is_empty() || fsx::safe_rel(&m.id)?.contains('/') || installed().iter().any(|x| x.id == m.id && x.builtin) {
        bail!("module {} can't be loaded under that id", m.id);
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
    if installed().iter().any(|m| m.id == id && m.builtin) {
        bail!("module {id} is built in; turn its providers off instead");
    }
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
    fn an_unreachable_default_index_falls_back_to_the_shipped_copy() {
        let base = "https://127.0.0.1:1/modules";
        let index: Index = serde_json::from_slice(&get_or_shipped(&format!("{base}/index.json"), base).unwrap()).unwrap();
        let tuf = index.modules.iter().find(|e| e.id == "tuf").unwrap();
        let bytes = get_or_shipped(&format!("{base}/{}", tuf.url), base).unwrap();
        assert_eq!(crate::hash::sha256_bytes(&bytes), tuf.sha256);
        // Only the default index's own files fall back; any other address fails as it is.
        assert!(get_or_shipped("https://127.0.0.1:1/other/index.json", base).is_err());
        assert!(get_or_shipped(&format!("{base}/nope.json"), base).is_err());
        // The real default address works now, published or not.
        assert_eq!(fetch_index(DEFAULT_INDEX).unwrap().modules.len(), index.modules.len());
    }

    #[test]
    fn modules_install_only_for_their_games() {
        crate::settings::with_temp_home(|t| {
            let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../modules");
            let url = format!("file://{}", root.join("index.json").display());
            let index = fetch_index(&url).unwrap();
            // TUF is built in: there for ADOFAI without a download.
            assert!(wanted(&index, &["adofai".into()]).is_empty());
            let s = crate::settings::load();
            let ids = |g: &str| providers(&s, g).into_iter().map(|p| p.id).collect::<Vec<_>>();
            assert_eq!(ids("adofai"), ["modlist", "tuf"]);
            assert_eq!(ids("rhythm-doctor"), ["modlist"]);
            // Any other game gets modlist.org's mods for every game.
            assert_eq!(ids("hollowknight"), ["modlist"]);
            assert!(providers(&s, "adofai")[1].api.is_some());

            // A newer index copy is wanted, only for its games, and hash-checked.
            let mut newer = index.clone();
            newer.modules[0].version = "99.0.0".into();
            assert!(wanted(&newer, &["rhythm-doctor".into()]).is_empty());
            let w = wanted(&newer, &["adofai".into()]);
            assert_eq!(w.iter().map(|e| e.id.as_str()).collect::<Vec<_>>(), ["tuf"]);
            let mut bad = w[0].clone();
            bad.sha256 = "00".into();
            assert!(install(&url, &bad).unwrap_err().to_string().contains("sha256"));
            install(&url, &index.modules[0]).unwrap();
            assert_eq!(installed().iter().filter(|m| m.id == "tuf" && m.builtin).count(), 1);

            // Removing it fails, downloaded copy or not: it stays.
            assert!(remove("tuf").unwrap_err().to_string().contains("built in"));
            assert_eq!(ids("adofai"), ["modlist", "tuf"]);

            // A module loaded by hand gives another game its own mods; it can't take a built-in module's place.
            let f = t.join("hk.json");
            std::fs::write(&f, r#"{"schema":1,"id":"hk","name":"HK","version":"1.0.0","games":["hollowknight"],"providers":[{"id":"hkmods","name":"HK mods","format":"modlist","url":"https://example.org"}]}"#).unwrap();
            load(f.to_str().unwrap()).unwrap();
            assert_eq!(ids("hollowknight"), ["modlist", "hkmods"]);
            std::fs::write(&f, r#"{"schema":1,"id":"tuf","name":"Fake","version":"9.0.0"}"#).unwrap();
            assert!(load(f.to_str().unwrap()).is_err());
            remove("hk").unwrap();
            assert_eq!(ids("hollowknight"), ["modlist"]);
        });
    }

    #[test]
    fn install_resolves_relative_url_from_backslash_index() {
        let e = IndexEntry { id: "tuf".into(), name: "TUF".into(), description: String::new(), version: "1.0.0".into(), games: vec![], url: "tuf.json".into(), sha256: "00".into() };
        let err = install("file://C:\\dir\\modules\\index.json", &e).unwrap_err().to_string();
        assert!(err.contains("C:\\dir\\modules/tuf.json"), "unexpected resolved path in error: {err}");
    }
}
