//! Fake game folders for every setup a user can have, migrated to NeoUMM and reverted.
//! The bar: migrate → revert gives back the folder byte for byte, and migrate → the game runs and mods save
//! settings → revert keeps those settings.

use neoumm_adofai::Adofai;
use neoumm_core::game::{GameInstall, GameModule, Step, apply_migration};
use neoumm_core::{fsx, hash, journal};
use std::collections::BTreeMap;
use std::fs;
use std::path::Path;

fn put(root: &Path, rel: &str, content: &str) {
    let p = root.join(rel);
    fs::create_dir_all(p.parent().unwrap()).unwrap();
    fs::write(p, content).unwrap();
}

fn linux_game(r: &Path) {
    put(r, "ADanceOfFireAndIce", "elf");
    put(r, "UnityPlayer.so", "player");
    put(r, "ADanceOfFireAndIce_Data/globalgamemanagers", "\0\x0b6000.3.25f1\0\x053.4.0\0");
    put(r, "ADanceOfFireAndIce_Data/Managed/Assembly-CSharp.dll", "game code");
    put(r, "ADanceOfFireAndIce_Data/Managed/UnityEngine.CoreModule.dll", "clean core");
}

fn windows_game(r: &Path) {
    put(r, "A Dance of Fire and Ice.exe", "pe");
    put(r, "A Dance of Fire and Ice_Data/globalgamemanagers", "\0\x0b6000.3.25f1\0\x053.4.0\0");
    put(r, "A Dance of Fire and Ice_Data/Managed/Assembly-CSharp.dll", "game code");
    put(r, "A Dance of Fire and Ice_Data/Managed/UnityEngine.CoreModule.dll", "clean core");
}

fn umm_mod(r: &Path, dir: &str, id: &str, version: &str) {
    put(r, &format!("{dir}/Info.json"), &format!("{{\"Id\":\"{id}\",\"DisplayName\":\"{id}\",\"Version\":\"{version}\"}}"));
    put(r, &format!("{dir}/{id}.dll"), &format!("{id} {version}"));
    put(r, &format!("{dir}/Settings.xml"), "<settings/>");
}

fn stock_umm(r: &Path) {
    windows_game(r);
    put(r, "winhttp.dll", "umm doorstop proxy");
    put(r, "doorstop_config.ini", "[UnityDoorstop]\ntarget_assembly=A Dance of Fire and Ice_Data\\Managed\\UnityModManager\\UnityModManager.dll\n");
    put(r, "A Dance of Fire and Ice_Data/Managed/UnityModManager/UnityModManager.dll", "stock umm");
    put(r, "A Dance of Fire and Ice_Data/Managed/UnityModManager/Params.xml", "<Param/>");
    umm_mod(r, "Mods/Alpha", "Alpha", "1.0.0");
}

fn umm_assembly(r: &Path) {
    linux_game(r);
    put(r, "ADanceOfFireAndIce_Data/Managed/UnityEngine.CoreModule.dll", "core patched by UnityModManager");
    put(r, "ADanceOfFireAndIce_Data/Managed/UnityEngine.CoreModule.dll.original_", "clean core");
    put(r, "ADanceOfFireAndIce_Data/Managed/UnityModManager/UnityModManager.dll", "stock umm");
    umm_mod(r, "Mods/Alpha", "Alpha", "1.0.0");
}

fn broken(r: &Path) {
    umm_assembly(r);
    fs::remove_file(r.join("ADanceOfFireAndIce_Data/Managed/UnityEngine.CoreModule.dll.original_")).unwrap();
}

fn melonloader(r: &Path) {
    linux_game(r);
    put(r, "MelonLoader/net35/MelonLoader.dll", "ml");
    put(r, "MelonLoader/MelonLoader.version", "0.7.3");
    put(r, "MelonLoader/Latest.log", "log");
    put(r, "MelonLoader.Bootstrap.so", "ml bootstrap");
    put(r, "setup_helper.sh", "#!/bin/sh");
    // Beta references the assembly Lib; Gamma imports the native library gamma_native.
    put(r, "Mods/Beta.dll", "beta\0Lib\0");
    put(r, "Mods/Beta.pdb", "beta symbols");
    put(r, "Mods/Gamma.dll.disabled", "gamma\0gamma_native\0");
    put(r, "Plugins/Plug.dll", "plug");
    put(r, "UserLibs/Lib.dll", "lib");
    put(r, "UserLibs/libgamma_native.so", "native");
    put(r, "UserLibs/Orphan.dll", "nobody uses this");
    put(r, "UserLibs/BetaData.bin", "beta data");
    put(r, "UserData/MelonPreferences.cfg", "[Beta]\nx = 1\n");
}

fn ml_ummbridge(r: &Path) {
    melonloader(r);
    put(r, "Plugins/UMMBridge.dll", "bridge");
    umm_mod(r, "UMMMods/Alpha", "Alpha", "1.0.0");
    put(
        r,
        "modlist_installed.json",
        r#"[{"slug":"ummbridge","name":"UMMBridge","version":"1.3.0","installedFiles":["Plugins/UMMBridge.dll"]},
            {"slug":"alpha","name":"Alpha","version":"1.0.0","installedFiles":["UMMMods/Alpha/Info.json","UMMMods/Alpha/Alpha.dll"]},
            {"slug":"beta","name":"Beta Mod","version":"2.0","isBeta":true,"installedFiles":["Mods/Beta.dll","UserLibs/BetaData.bin"]}]"#,
    );
}

fn duplicates(r: &Path) {
    ml_ummbridge(r);
    umm_mod(r, "UMMMods/Quartz", "Quartz", "2.1.1");
    put(r, "Mods/Quartz.Bootstrap.dll", "quartz ml");
    umm_mod(r, "Mods/Alpha", "Alpha", "1.1.0");
}

fn bepinex(r: &Path) {
    windows_game(r);
    put(r, "winhttp.dll", "bepinex doorstop proxy");
    put(r, "doorstop_config.ini", "targetAssembly=BepInEx\\core\\BepInEx.Preloader.dll\n");
    put(r, ".doorstop_version", "3.4");
    put(r, "BepInEx/core/BepInEx.Preloader.dll", "preloader");
    put(r, "BepInEx/plugins/Delta/Delta.dll", "delta");
    put(r, "BepInEx/config/delta.cfg", "a=1");
}

type Snap = BTreeMap<String, String>;

fn snapshot(root: &Path) -> Snap {
    fsx::entries_under(root)
        .into_iter()
        .filter(|p| !p.starts_with("NeoUMM/"))
        .map(|p| {
            let h = if p.ends_with('/') { "dir".into() } else { hash::sha256_file(&root.join(&p)).unwrap() };
            (p, h)
        })
        .collect()
}

fn open(root: &Path) -> GameInstall {
    let mut g = Adofai.open(root.to_path_buf()).unwrap();
    g.processes = vec!["neoumm-test-no-such-process".into()];
    g
}

fn migrate(root: &Path) -> (GameInstall, String) {
    let g = open(root);
    let s = Adofai.scan_existing(&g);
    let plan = Adofai.migrate(&g, &s);
    assert_eq!(plan.blocked, None);
    let tx = apply_migration(&g, &plan, &Adofai.bootstrap(&g)).unwrap();
    (g, tx.id)
}

/// After a migration: NeoUMM is the only loader, and every mod is where NeoUMM loads it from.
fn check_migrated(g: &GameInstall) {
    let s = Adofai.scan_existing(g);
    let kinds: Vec<&str> = s.loaders.iter().map(|l| l.kind.as_str()).collect();
    assert_eq!(kinds, ["neoumm"], "{:?}", s.loaders);
    assert!(s.neoumm_current);
    assert!(!g.root.join("UMMMods").exists());
    // NeoUMM loads MelonLoader mods only from their own folder.
    let loose: Vec<String> = fsx::files_under(&g.root.join("Mods")).into_iter().filter(|f| !f.contains('/') && f.to_lowercase().contains(".dll")).collect();
    assert!(loose.is_empty(), "{loose:?}");
    for m in &s.mods {
        assert!(["Mods/", "Plugins/", "BepInEx/plugins/"].iter().any(|p| m.key.starts_with(p)), "{}", m.key);
    }
    // Every group of duplicates has at most one mod on.
    for group in &s.duplicates {
        assert!(group.iter().filter(|k| s.mods.iter().any(|m| &m.key == *k && m.enabled)).count() <= 1, "{group:?}");
    }
}

fn roundtrip(build: fn(&Path)) {
    // Migrate, revert: byte for byte what it was.
    let t = tempfile::tempdir().unwrap();
    let root = t.path();
    build(root);
    let before = snapshot(root);
    let (g, id) = migrate(root);
    check_migrated(&g);
    assert_ne!(snapshot(root), before);
    let done = journal::revert(root, &id).unwrap();
    assert!(done.iter().all(|t| t.conflicts.is_empty()), "{:?}", done[0].conflicts);
    assert_eq!(snapshot(root), before);

    // Migrate, the game runs and mods save settings, revert: the settings stay, in the old places.
    let t = tempfile::tempdir().unwrap();
    let root = t.path();
    build(root);
    let before = snapshot(root);
    let (_g, id) = migrate(root);
    let mut changed = Vec::new();
    for f in fsx::files_under(&root.join("Mods")).into_iter().filter(|f| f.ends_with("Settings.xml")) {
        fs::write(root.join("Mods").join(&f), "<settings changed/>").unwrap();
        changed.push(f);
    }
    if root.join("UserData/MelonPreferences.cfg").exists() {
        fs::write(root.join("UserData/MelonPreferences.cfg"), "[Beta]\nx = 2\n").unwrap();
    }
    put(root, "UnityModManager/Log.txt", "[Manager] FINISH. SUCCESSFUL LOADED 1/1 MODS.");
    journal::revert(root, &id).unwrap();
    let after = snapshot(root);
    for (path, h) in &before {
        let settings = path.ends_with("Settings.xml") || path.ends_with("MelonPreferences.cfg");
        if settings {
            assert!(after.contains_key(path), "{path} is gone");
        } else {
            assert_eq!(after.get(path), Some(h), "{path} differs");
        }
    }
    for f in changed {
        let back = if root.join("Mods").join(&f).exists() { root.join("Mods").join(&f) } else { root.join("UMMMods").join(f.replace(" (UMMMods)", "")) };
        assert_eq!(fs::read_to_string(back).unwrap(), "<settings changed/>");
    }
}

#[test]
fn stock_umm_doorstop() {
    roundtrip(stock_umm);
    let t = tempfile::tempdir().unwrap();
    stock_umm(t.path());
    let (g, _) = migrate(t.path());
    assert!(t.path().join("winhttp.dll").is_file() && t.path().join("doorstop_config.ini").is_file());
    assert!(!t.path().join("A Dance of Fire and Ice_Data/Managed/UnityModManager").exists());
    assert_eq!(Adofai.bootstrap(&g).launch_option.as_deref(), Some("WINEDLLOVERRIDES=\"winhttp=n,b\" %command%"));
}

#[test]
fn umm_assembly_patch() {
    roundtrip(umm_assembly);
    let t = tempfile::tempdir().unwrap();
    umm_assembly(t.path());
    migrate(t.path());
    assert_eq!(fs::read_to_string(t.path().join("ADanceOfFireAndIce_Data/Managed/UnityEngine.CoreModule.dll")).unwrap(), "clean core");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        assert_eq!(fs::metadata(t.path().join("run.sh")).unwrap().permissions().mode() & 0o111, 0o111);
    }
}

#[test]
fn melonloader_alone() {
    roundtrip(melonloader);
    let t = tempfile::tempdir().unwrap();
    melonloader(t.path());
    migrate(t.path());
    for gone in ["MelonLoader", "MelonLoader.Bootstrap.so", "setup_helper.sh"] {
        assert!(!t.path().join(gone).exists(), "{gone}");
    }
    // Everything of a MelonLoader mod is in its folder: plugins, and the libraries its DLL names.
    for kept in ["Mods/Beta/Beta.dll", "Mods/Beta/Beta.pdb", "Mods/Beta/Lib.dll", "Mods/Gamma/Gamma.dll.disabled", "Mods/Gamma/libgamma_native.so", "Mods/Plug/Plug.dll", "UserData/MelonPreferences.cfg"] {
        assert!(t.path().join(kept).exists(), "{kept}");
    }
    // What no mod uses went to the journal with the folders NeoUMM doesn't load.
    assert!(!t.path().join("UserLibs").exists() && !t.path().join("Plugins").exists());
}

#[test]
fn melonloader_with_ummbridge() {
    roundtrip(ml_ummbridge);
    let t = tempfile::tempdir().unwrap();
    ml_ummbridge(t.path());
    migrate(t.path());
    assert!(t.path().join("Mods/Alpha/Info.json").is_file());
    assert!(!t.path().join("Plugins/UMMBridge.dll").exists());
    // The modlist.org app's list is adopted, with the moved paths.
    let st = neoumm_core::state::load(t.path()).unwrap();
    let alpha = st.find("alpha").unwrap();
    assert_eq!(alpha.files, ["Mods/Alpha/Info.json", "Mods/Alpha/Alpha.dll"]);
    let beta = st.find("beta").unwrap();
    assert!(beta.beta);
    // The modlist.org app's ML mod went into a folder named after it, and the record followed it.
    assert_eq!(beta.files, ["Mods/Beta Mod/Beta.dll", "Mods/Beta Mod/BetaData.bin"]);
    assert!(t.path().join("Mods/Beta Mod/Beta.dll").is_file() && t.path().join("Mods/Gamma/Gamma.dll.disabled").is_file());
    assert!(st.find("ummcompat").is_none(), "UMMBridge was removed, so it isn't adopted");
}

#[test]
fn duplicate_installs_keep_one() {
    roundtrip(duplicates);
    let t = tempfile::tempdir().unwrap();
    duplicates(t.path());
    let g = open(t.path());
    let plan = Adofai.migrate(&g, &Adofai.scan_existing(&g));
    let disabled: Vec<&str> = plan.steps.iter().filter_map(|s| if let Step::Disable { key, .. } = s { Some(key.as_str()) } else { None }).collect();
    // Alpha 1.1.0 in Mods/ beats 1.0.0 from UMMMods; Quartz's UMM build beats its ML bootstrap.
    assert_eq!(disabled, ["Mods/Alpha (UMMMods)", "Mods/Quartz.Bootstrap"]);
    migrate(t.path());
    let mods = neoumm_core::layout::scan(t.path());
    let on = |k: &str| mods.iter().find(|m| m.key == k).unwrap().enabled;
    assert!(on("Mods/Quartz") && !on("Mods/Quartz.Bootstrap"));
}

#[test]
fn bepinex_plugins_stay() {
    roundtrip(bepinex);
    let t = tempfile::tempdir().unwrap();
    bepinex(t.path());
    migrate(t.path());
    assert!(!t.path().join("BepInEx/core").exists());
    assert!(t.path().join("BepInEx/plugins/Delta/Delta.dll").is_file() && t.path().join("BepInEx/config/delta.cfg").is_file());
}

#[test]
fn a_patched_game_without_a_clean_copy_is_refused() {
    let t = tempfile::tempdir().unwrap();
    broken(t.path());
    let before = snapshot(t.path());
    let g = open(t.path());
    let plan = Adofai.migrate(&g, &Adofai.scan_existing(&g));
    assert!(plan.blocked.as_deref().unwrap().contains("Verify"));
    assert!(apply_migration(&g, &plan, &Adofai.bootstrap(&g)).is_err());
    assert_eq!(snapshot(t.path()), before);
}

#[test]
fn a_crash_halfway_is_rolled_back() {
    // A migration that dies after some of its changes: the next start rolls it back.
    let t = tempfile::tempdir().unwrap();
    let root = t.path();
    ml_ummbridge(root);
    let before = snapshot(root);
    let g = open(root);
    let plan = Adofai.migrate(&g, &Adofai.scan_existing(&g));
    let mut tx = journal::Tx::begin(root, "migrate", "crash test").unwrap();
    for step in plan.steps.iter().take(4) {
        if let Step::Remove { path, .. } = step {
            tx.remove(path).unwrap();
        }
    }
    tx.write("UnityModManager/UnityModManager.dll", b"half").unwrap();
    drop(tx); // the process dies here
    assert_ne!(snapshot(root), before);
    assert_eq!(journal::recover(root).unwrap().len(), 1);
    assert_eq!(snapshot(root), before);
}

#[test]
fn a_manual_install_from_a_file() {
    use neoumm_core::ops::{self, Outcome};
    use neoumm_core::state;
    use std::io::Write;
    let t = tempfile::tempdir().unwrap();
    linux_game(t.path());
    let (g, _) = migrate(t.path());
    let before = snapshot(t.path());
    let files = tempfile::tempdir().unwrap();
    let zip = |version: &str| {
        let mut w = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        let info = format!(r#"{{"Id":"BarMod","DisplayName":"Bar Mod","Version":"{version}","AssemblyName":"BarMod.dll"}}"#);
        for (n, c) in [("BarMod/Info.json", info.as_str()), ("BarMod/BarMod.dll", version), ("readme.txt", "hi")] {
            w.start_file(n, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(c.as_bytes()).unwrap();
        }
        let p = files.path().join(format!("BarMod-{version}.zip"));
        fs::write(&p, w.finish().unwrap().into_inner()).unwrap();
        p
    };
    // A UMM mod: named by its Info.json, in Mods/<folder>.
    let (name, o) = ops::install_file(&g, &zip("1.0.0")).unwrap();
    assert_eq!(name, "Bar Mod 1.0.0");
    assert!(matches!(o, Outcome::Done(_)));
    assert_eq!(fs::read_to_string(t.path().join("Mods/BarMod/BarMod.dll")).unwrap(), "1.0.0");
    // A MelonLoader DLL: its own folder, named by the file.
    fs::write(files.path().join("Baz.dll"), "MZ baz").unwrap();
    ops::install_file(&g, &files.path().join("Baz.dll")).unwrap();
    assert!(t.path().join("Mods/Baz/Baz.dll").is_file());
    let st = state::load(t.path()).unwrap();
    let bar = st.find("barmod").unwrap();
    assert_eq!((bar.provider.as_str(), bar.version.as_str()), (ops::LOCAL, "1.0.0"));
    // The same mod again, newer: an update, not a second copy.
    ops::install_file(&g, &zip("1.1.0")).unwrap();
    let st = state::load(t.path()).unwrap();
    assert_eq!(st.mods.iter().filter(|m| m.slug == "barmod").count(), 1);
    assert_eq!(fs::read_to_string(t.path().join("Mods/BarMod/BarMod.dll")).unwrap(), "1.1.0");
    // Revert takes all three back.
    let first = journal::history(t.path()).into_iter().find(|x| x.kind == "install").unwrap().id;
    journal::revert(t.path(), &first).unwrap();
    assert_eq!(snapshot(t.path()), before);
}

#[test]
fn profiles_hold_different_mods_and_settings() {
    use neoumm_core::ops::{self, Outcome};
    use neoumm_core::state;
    let t = tempfile::tempdir().unwrap();
    linux_game(t.path());
    umm_mod(t.path(), "Mods/Alpha", "Alpha", "1.0.0");
    put(t.path(), "UserData/Alpha/big.cache", "alpha cache");
    put(t.path(), "UserData/MelonPreferences.cfg", "main prefs");
    let (g, _) = migrate(t.path());
    let files = tempfile::tempdir().unwrap();
    fs::write(files.path().join("Bar.dll"), "MZ bar").unwrap();
    fs::write(files.path().join("Baz.dll"), "MZ baz").unwrap();
    ops::install_file(&g, &files.path().join("Bar.dll")).unwrap();
    put(t.path(), "Mods/Bar/native.so", "a library Bar unpacked");
    let main = snapshot(t.path());
    let has = |k: &str| t.path().join(k).exists();
    let read = |k: &str| fs::read_to_string(t.path().join(k)).unwrap();
    // Every game folder starts with "main".
    assert!(matches!(ops::ensure_profile(&g).unwrap(), Outcome::Done(_)));
    assert_eq!(ops::ensure_profile(&g).unwrap(), Outcome::Nothing);
    assert_eq!(state::load(t.path()).unwrap().active_profile.as_deref(), Some(ops::MAIN_PROFILE));
    // Main saved; now remove its mods, add another, change settings, and save that as "together".
    ops::uninstall(&g, "Mods/Alpha").unwrap();
    ops::uninstall(&g, "bar").unwrap();
    assert!(!has("Mods/Bar"), "the uninstall leaves nothing of the mod's folder");
    fs::remove_dir_all(t.path().join("UserData/Alpha")).unwrap();
    ops::install_file(&g, &files.path().join("Baz.dll")).unwrap();
    ops::set_enabled(&g, "Mods/Baz", false).unwrap();
    fs::write(t.path().join("UserData/MelonPreferences.cfg"), "together prefs").unwrap();
    ops::profile_save(&g, "together").unwrap();
    let together = snapshot(t.path());
    ops::profile_apply(&g, "main").unwrap();
    assert_eq!(snapshot(t.path()), main);
    let st = state::load(t.path()).unwrap();
    assert!(st.find("bar").is_some() && st.find("baz").is_none());
    // Settings changed in main are kept with main when switching away.
    fs::write(t.path().join("UserData/MelonPreferences.cfg"), "main prefs 2").unwrap();
    ops::profile_apply(&g, "together").unwrap();
    assert_eq!(snapshot(t.path()), together);
    assert!(!has("Mods/Alpha") && !has("UserData/Alpha") && has("Mods/Baz/Baz.dll.disabled"));
    assert!(state::load(t.path()).unwrap().find("baz").is_some());
    ops::profile_apply(&g, "main").unwrap();
    assert_eq!(read("UserData/MelonPreferences.cfg"), "main prefs 2");
    assert_eq!(read("UserData/Alpha/big.cache"), "alpha cache");
    assert_eq!(ops::profile_apply(&g, "main").unwrap(), Outcome::Nothing);
    // The active profile can't be deleted; another can, and what only it had leaves the store.
    assert!(ops::profile_delete(&g, "main").is_err());
    ops::profile_delete(&g, "together").unwrap();
    // Reverting the first profile change takes back every change since; the settings edited by hand (as the game
    // would) aren't the installer's to undo.
    let first = journal::history(t.path()).into_iter().find(|x| x.kind == "profile").unwrap().id;
    journal::revert(t.path(), &first).unwrap();
    let mods = |s: Snap| s.into_iter().filter(|(k, _)| !k.starts_with("UserData/")).collect::<Snap>();
    assert_eq!(mods(snapshot(t.path())), mods(main));
    assert!(state::load(t.path()).unwrap().profiles.is_empty());
}

#[test]
fn an_old_profile_still_reads() {
    let st: neoumm_core::state::State = serde_json::from_str(r#"{"schema":1,"profiles":{"a":["Mods/X"]}}"#).unwrap();
    assert_eq!((st.profiles["a"].snapshot.clone(), st.profiles["a"].off.clone()), (None, vec!["Mods/X".to_string()]));
}
