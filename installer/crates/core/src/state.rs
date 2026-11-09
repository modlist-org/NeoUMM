//! `NeoUMM/state.lock`: the mods this installer put in a game folder, and the profiles. It is written inside each
//! transaction, so reverting a transaction puts the state back with the files.

use crate::fsx;
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct State {
    pub schema: u32,
    #[serde(default)]
    pub mods: Vec<Installed>,
    #[serde(default)]
    pub profiles: BTreeMap<String, Profile>,
    #[serde(default)]
    pub active_profile: Option<String>,
}

/// A set of mods with their settings: a snapshot of the mod folders (see [`crate::snapshot`]).
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(from = "ProfileRepr")]
pub struct Profile {
    /// The snapshot. `None` for a profile saved by an older installer, which only kept the off list.
    pub snapshot: Option<String>,
    /// The mod keys it has, and which of them are off (shown in the list; an old profile only switches `off`).
    pub mods: Option<Vec<String>>,
    pub off: Vec<String>,
    /// The install records of its mods (`mods` in this file while it is active).
    pub records: Vec<Installed>,
}

#[derive(Deserialize)]
#[serde(untagged)]
enum ProfileRepr {
    Now {
        #[serde(default)]
        snapshot: Option<String>,
        #[serde(default)]
        mods: Option<Vec<String>>,
        off: Vec<String>,
        #[serde(default)]
        records: Vec<Installed>,
    },
    OffOnly(Vec<String>),
}

impl From<ProfileRepr> for Profile {
    fn from(r: ProfileRepr) -> Self {
        match r {
            ProfileRepr::Now { snapshot, mods, off, records } => Profile { snapshot, mods, off, records },
            ProfileRepr::OffOnly(off) => Profile { off, ..Profile::default() },
        }
    }
}

impl Default for State {
    fn default() -> Self {
        State { schema: crate::SCHEMA, mods: Vec::new(), profiles: BTreeMap::new(), active_profile: None }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Installed {
    pub slug: String,
    pub name: String,
    pub version: String,
    /// Provider id (`modlist`, `tuf`, …), or `flutter` for mods adopted from the modlist.org app.
    pub provider: String,
    #[serde(default)]
    pub source_url: String,
    /// sha256 of the downloaded file, computed at download.
    #[serde(default)]
    pub sha256: String,
    /// `umm` or `melonloader`: the archive layout it was installed as.
    pub loader: String,
    /// Every file it wrote, relative to the game folder.
    pub files: Vec<String>,
    pub installed: String,
    /// From a provider that isn't verified ("검증되지 않은 출처" / "Unverified source").
    #[serde(default)]
    pub unverified: bool,
    #[serde(default)]
    pub beta: bool,
}

impl Installed {
    /// The mods (layout keys) this install provides.
    pub fn keys(&self) -> Vec<String> {
        let mut k: Vec<String> = self.files.iter().filter_map(|f| crate::layout::key_of(f)).collect();
        k.sort();
        k.dedup();
        k
    }
}

pub const FILE: &str = "NeoUMM/state.lock";

pub fn path(root: &Path) -> PathBuf {
    fsx::join(root, FILE)
}

pub fn load(root: &Path) -> Result<State> {
    let p = path(root);
    if !p.exists() {
        return Ok(State::default());
    }
    fsx::read_json(&p)
}

pub fn to_bytes(s: &State) -> Result<Vec<u8>> {
    let mut b = serde_json::to_vec_pretty(s)?;
    b.push(b'\n');
    Ok(b)
}

impl State {
    pub fn find(&self, slug: &str) -> Option<&Installed> {
        self.mods.iter().find(|m| m.slug.eq_ignore_ascii_case(slug))
    }

    /// Other installs that also wrote `file` (a shared library in `UserLibs`, say).
    pub fn owners(&self, file: &str, except: &str) -> usize {
        self.mods.iter().filter(|m| !m.slug.eq_ignore_ascii_case(except) && m.files.iter().any(|f| f == file)).count()
    }

    pub fn slug_of_key(&self, key: &str) -> Option<&Installed> {
        self.mods.iter().find(|m| m.keys().iter().any(|k| k == key))
    }
}
