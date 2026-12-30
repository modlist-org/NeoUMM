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
    /// Uses official latest Unity Mod Manager instead of NeoUMM (for tournaments).
    #[serde(default)]
    pub vanilla_umm: bool,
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
    /// Whether this profile uses official latest Unity Mod Manager instead of NeoUMM.
    #[serde(default)]
    pub vanilla_umm: bool,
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
        #[serde(default)]
        vanilla_umm: bool,
    },
    OffOnly(Vec<String>),
}

impl From<ProfileRepr> for Profile {
    fn from(r: ProfileRepr) -> Self {
        match r {
            ProfileRepr::Now { snapshot, mods, off, records, vanilla_umm } => Profile { snapshot, mods, off, records, vanilla_umm },
            ProfileRepr::OffOnly(off) => Profile { off, ..Profile::default() },
        }
    }
}

impl Default for State {
    fn default() -> Self {
        State { schema: crate::SCHEMA, mods: Vec::new(), profiles: BTreeMap::new(), active_profile: None, vanilla_umm: false }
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
    /// The branch it follows, by name; empty for the provider's default branch.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub branch: String,
    /// Follows the branch the provider marks as beta: what records had before branches were named.
    #[serde(default)]
    pub beta: bool,
}

impl Installed {
    /// The branch its updates come from.
    pub fn pick(&self) -> crate::provider::Pick {
        use crate::provider::Pick;
        match (self.branch.is_empty(), self.beta) {
            (false, _) => Pick::Named(self.branch.clone()),
            (true, true) => Pick::Beta,
            (true, false) => Pick::Default,
        }
    }

    /// Which of the branches the provider lists it is on.
    pub fn branch_of<'a>(&self, branches: &'a [crate::provider::Branch]) -> Option<&'a crate::provider::Branch> {
        match self.pick() {
            crate::provider::Pick::Named(n) => branches.iter().find(|b| b.name.eq_ignore_ascii_case(&n)),
            crate::provider::Pick::Beta => branches.iter().find(|b| b.beta),
            crate::provider::Pick::Default => None,
        }
        .or_else(|| branches.iter().find(|b| b.default))
    }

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
    crate::data_dir(root).join("state.lock")
}

/// Without the records of mods whose files were all deleted outside the installer: those aren't installed. The next
/// transaction that writes the state drops them for good.
pub fn load(root: &Path) -> Result<State> {
    let p = path(root);
    if !p.exists() {
        return Ok(State::default());
    }
    let mut st: State = fsx::read_json(&p)?;
    let on_disk = |f: &String| fsx::join(root, f).is_file() || fsx::join(root, &format!("{f}{}", crate::layout::DISABLED)).is_file();
    st.mods.retain(|m| m.files.iter().any(on_disk));
    Ok(st)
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
        // Older migrations can list a shared DLL under both the mod and its add-on.
        let folder = key.strip_prefix("Mods/");
        self.mods.iter().filter(|m| m.keys().iter().any(|k| k == key))
            .min_by_key(|m| !folder.is_some_and(|f| f.eq_ignore_ascii_case(&m.name)))
    }
}
