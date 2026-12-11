//! `NeoUMM/pending.json`: changes asked for while the game runs. Mono can't unload an assembly, so they wait for
//! the game to close (the app watches for it; the CLI has `apply-pending`).

use crate::fsx;
use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::Path;

#[allow(clippy::large_enum_variant)]
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "lowercase")]
pub enum Op {
    /// Install files already downloaded and checked into `NeoUMM/staging/<staged>`.
    Install { staged: String, record: crate::state::Installed },
    Uninstall { key: String },
    Toggle { key: String, enabled: bool },
    Profile { name: String },
    VanillaUmm { enabled: bool },
    Runtime,
}

#[derive(Debug, Default, Serialize, Deserialize)]
pub struct Pending {
    pub schema: u32,
    pub ops: Vec<Op>,
}

pub const FILE: &str = "NeoUMM/pending.json";

pub fn path(root: &Path) -> std::path::PathBuf {
    crate::data_dir(root).join("pending.json")
}

/// Waits until no other pending-queue operation runs in this game folder. Separate from `NeoUMM/lock`
/// so `apply_pending` can hold this lock while calling `Tx::begin`.
pub fn lock(root: &Path) -> Result<fs::File> {
    let dir = crate::data_dir(root);
    fs::create_dir_all(&dir)?;
    let f = fs::OpenOptions::new().create(true).write(true).truncate(false).open(dir.join("pending.lock"))?;
    f.lock().context("lock pending queue")?;
    Ok(f)
}

pub fn load(root: &Path) -> Pending {
    fsx::read_json(&path(root)).unwrap_or(Pending { schema: crate::SCHEMA, ops: Vec::new() })
}

pub fn push(root: &Path, op: Op) -> Result<()> {
    let _lock = lock(root)?;
    let mut p = load(root);
    p.schema = crate::SCHEMA;
    p.ops.push(op);
    fsx::write_json(&path(root), &p)
}

pub fn clear(root: &Path) -> Result<()> {
    let p = path(root);
    if p.exists() {
        std::fs::remove_file(p)?;
    }
    Ok(())
}
