//! The installer's own settings in the app data folder, and `migration.json`: what came over from the modlist.org
//! Flutter app.

use crate::fsx;
use crate::provider::ProviderConfig;
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::PathBuf;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Settings {
    pub schema: u32,
    /// Game module id → game folder.
    #[serde(default)]
    pub games: BTreeMap<String, String>,
    /// The game last picked (a key of `games`); empty for the first one saved.
    #[serde(default)]
    pub current: String,
    /// Providers the user added (module providers come from [`crate::modules`]).
    #[serde(default)]
    pub providers: Vec<ProviderConfig>,
    /// Provider ids the user turned off.
    #[serde(default)]
    pub disabled_providers: Vec<String>,
    /// Where downloadable modules are listed; empty for the default.
    #[serde(default)]
    pub module_index: String,
    #[serde(default)]
    pub locale: String,
    /// Install beta versions when a provider has them.
    #[serde(default)]
    pub beta: bool,
}

/// `NEOUMM_INSTALLER_HOME` moves it (tests, portable use).
pub fn dir() -> PathBuf {
    if let Some(p) = std::env::var_os("NEOUMM_INSTALLER_HOME") {
        return PathBuf::from(p);
    }
    dirs::data_dir().unwrap_or_else(std::env::temp_dir).join("neoumm-installer")
}

pub fn load() -> Settings {
    fsx::read_json(&dir().join("settings.json")).unwrap_or(Settings {
        schema: crate::SCHEMA,
        games: BTreeMap::new(),
        current: String::new(),
        providers: Vec::new(),
        disabled_providers: Vec::new(),
        module_index: String::new(),
        locale: String::new(),
        beta: false,
    })
}

pub fn save(s: &Settings) -> Result<()> {
    fsx::write_json(&dir().join("settings.json"), s)
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Migration {
    pub schema: u32,
    pub source: String,
    pub game_path: Option<String>,
    pub api_base_url: Option<String>,
    pub imported: String,
}

fn flutter_prefs() -> Vec<PathBuf> {
    let mut v = Vec::new();
    // shared_preferences on Linux: <data>/<application id>/; on Windows: %APPDATA%\<company>\<product>\.
    if let Some(d) = dirs::data_dir() {
        v.push(d.join("com.example.modlist_org_app/shared_preferences.json"));
        v.push(d.join("com.example/modlist_org_app/shared_preferences.json"));
    }
    // shortcut: macOS keeps them in NSUserDefaults (a binary plist), not read; the bridge release writes
    // migration.json there instead.
    v
}

/// `migration.json` if the bridge release wrote one; otherwise the Flutter app's settings, read directly and saved
/// as `migration.json`. The modlist.org login token is never copied.
pub fn import_flutter() -> Option<Migration> {
    let path = dir().join("migration.json");
    if let Ok(m) = fsx::read_json(&path) {
        return Some(m);
    }
    let prefs = flutter_prefs().into_iter().find(|p| p.is_file())?;
    let v: serde_json::Value = fsx::read_json(&prefs).ok()?;
    let get = |k: &str| v.get(k).and_then(|x| x.as_str()).map(str::to_string);
    let m = Migration {
        schema: crate::SCHEMA,
        source: prefs.display().to_string(),
        game_path: get("flutter.adofai_install_path"),
        api_base_url: get("flutter.modlist_api_base_url"),
        imported: fsx::now_iso(),
    };
    let _ = fsx::write_json(&path, &m);
    Some(m)
}

#[cfg(test)]
pub(crate) fn with_temp_home<R>(f: impl FnOnce(&std::path::Path) -> R) -> R {
    static LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
    struct Guard(Option<std::ffi::OsString>);
    impl Drop for Guard {
        fn drop(&mut self) {
            // SAFETY: serialized by LOCK across all tests touching NEOUMM_INSTALLER_HOME.
            unsafe {
                match self.0.take() {
                    Some(v) => std::env::set_var("NEOUMM_INSTALLER_HOME", v),
                    None => std::env::remove_var("NEOUMM_INSTALLER_HOME"),
                }
            }
        }
    }
    let _mu = LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let tmp = tempfile::tempdir().unwrap();
    let prev = std::env::var_os("NEOUMM_INSTALLER_HOME");
    // SAFETY: serialized by LOCK; Guard restores the previous value even on panic.
    unsafe { std::env::set_var("NEOUMM_INSTALLER_HOME", tmp.path()) };
    let _guard = Guard(prev);
    f(tmp.path())
}
