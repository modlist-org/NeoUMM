//! Fake game folders for every setup a user can have, migrated to NeoUMM and reverted.
//! The bar: migrate → revert gives back the folder byte for byte, and migrate → the game runs and mods save
//! settings → revert keeps those settings.
#![allow(dead_code, unused_imports)]

use neoumm_games::UNITY;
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
    put(r, "BepInEx/plugins/Delta/Delta.dll", "delta\0BepInPlugin\0");
    put(r, "BepInEx/plugins/Loose.dll", "loose\0BepInPlugin\0");
    put(r, "BepInEx/plugins/Loose.pdb", "pdb");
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
    let mut g = UNITY.open(root.to_path_buf()).unwrap();
    g.processes = vec!["neoumm-test-no-such-process".into()];
    g
}

fn migrate(root: &Path) -> (GameInstall, String) {
    let g = open(root);
    let s = UNITY.scan_existing(&g);
    let plan = UNITY.migrate(&g, &s);
    assert_eq!(plan.blocked, None);
    let tx = apply_migration(&g, &plan, &UNITY.bootstrap(&g)).unwrap();
    (g, tx.id)
}

/// After a migration: NeoUMM is the only loader, and every mod is where NeoUMM loads it from.
fn check_migrated(g: &GameInstall) {
    let s = UNITY.scan_existing(g);
    let kinds: Vec<&str> = s.loaders.iter().map(|l| l.kind.as_str()).collect();
    assert_eq!(kinds, ["neoumm"], "{:?}", s.loaders);
    assert!(s.neoumm_current);
    assert!(!g.root.join("UMMMods").exists());
    // NeoUMM loads MelonLoader mods only from their own folder.
    let loose: Vec<String> = fsx::files_under(&g.root.join("Mods")).into_iter().filter(|f| !f.contains('/') && f.to_lowercase().contains(".dll")).collect();
    assert!(loose.is_empty(), "{loose:?}");
    assert!(!g.root.join("BepInEx/plugins").exists());
    for m in &s.mods {
        assert!(m.key.starts_with("Mods/"), "{}", m.key);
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

#[cfg(not(target_os = "macos"))]
#[test]
fn stock_umm_doorstop() {
    roundtrip(stock_umm);
    let t = tempfile::tempdir().unwrap();
    stock_umm(t.path());
    let (g, _) = migrate(t.path());
    assert!(t.path().join("winhttp.dll").is_file() && t.path().join("doorstop_config.ini").is_file());
    assert!(!t.path().join("A Dance of Fire and Ice_Data/Managed/UnityModManager").exists());
    assert_eq!(UNITY.bootstrap(&g).launch_option.as_deref(), if cfg!(windows) { None } else { Some("WINEDLLOVERRIDES=\"winhttp=n,b\" %command%") });
}

#[cfg(not(any(windows, target_os = "macos")))]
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

#[cfg(not(any(windows, target_os = "macos")))]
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

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn overlayer_modules_keep_their_own_folders_and_versions() {
    let t = tempfile::tempdir().unwrap();
    let r = t.path();
    melonloader(r);
    put(r, "Mods/Overlayer.dll", "main\0O5Kit\0");
    put(r, "UserLibs/O5Kit.dll", "shared");
    put(r, "UserLibs/Overlayer.Module.KeyViewer.dll", "keyviewer");
    put(r, "UserLibs/Overlayer.Module.ADOFAI.dll.disabled", "adofai");
    put(r, "modlist_installed.json", r#"[
        {"slug":"overlayer-module-keyviewer","name":"Overlayer.Module.KeyViewer","version":"1.0.0","installedFiles":["UserLibs/O5Kit.dll","UserLibs/Overlayer.Module.KeyViewer.dll"]},
        {"slug":"overlayer","name":"Overlayer","version":"5.9.1","installedFiles":["Mods/Overlayer.dll","UserLibs/O5Kit.dll"]},
        {"slug":"overlayer-module-adofai","name":"Overlayer.Module.ADOFAI","version":"1.5.1","installedFiles":["UserLibs/Overlayer.Module.ADOFAI.dll"]}
    ]"#);
    let (g, _) = migrate(r);
    let st = neoumm_core::state::load(r).unwrap();
    for (name, version) in [("Overlayer", "5.9.1"), ("Overlayer.Module.KeyViewer", "1.0.0"), ("Overlayer.Module.ADOFAI", "1.5.1")] {
        let key = format!("Mods/{name}");
        assert_eq!(st.slug_of_key(&key).unwrap().version, version, "{key}");
    }
    assert!(r.join("Mods/Overlayer.Module.ADOFAI/Overlayer.Module.ADOFAI.dll.disabled").is_file());
    neoumm_core::ops::uninstall(&g, "Mods/Overlayer.Module.KeyViewer").unwrap();
    assert!(!r.join("Mods/Overlayer.Module.KeyViewer").exists());
    assert!(r.join("Mods/Overlayer/Overlayer.dll").is_file());
    assert!(r.join("Mods/Overlayer/O5Kit.dll").is_file());
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn manual_modules_and_shared_libraries_survive_migration_and_revert() {
    let t = tempfile::tempdir().unwrap();
    let r = t.path();
    melonloader(r);
    put(r, "Mods/Overlayer.dll", "host\0O5Kit.1.1\0Microsoft.ClearScript.V8\0");
    put(r, "UserLibs/ClearScript.V8.dll", "BSJB\0Microsoft.ClearScript.V8.ICUData\0");
    put(r, "UserLibs/ClearScript.V8.ICUData.dll", "BSJB\0ClearScript.V8\0");
    put(r, "Mods/ADOFAIRenderer.dll", "renderer\0O5Kit.1.1\0");
    put(r, "Mods/Existing/Existing.dll", "existing\0O5Kit.1.1\0");
    put(r, "Mods/Existing/O5Kit.1.1.dll", "private");
    put(r, "UserLibs/O5Kit.1.1.dll", "shared");
    put(r, "UserLibs/Tags.dll.disabled", "\0Overlayer.ModuleAPI\0OverlayerModule\0O5Kit.1.1\0");
    put(r, "UserLibs/Unrelated.dll", "\0Overlayer.ModuleAPI\0");
    let before = snapshot(r);
    let (g, id) = migrate(r);
    assert!(r.join("Mods/Tags/Tags.dll.disabled").is_file());
    assert!(r.join("Mods/Overlayer/ClearScript.V8.ICUData.dll").is_file());
    assert!(!r.join("Mods/ADOFAIRenderer/ClearScript.V8.dll").exists());
    assert!(!r.join("Mods/Unrelated").exists());
    assert_eq!(fs::read_to_string(r.join("Mods/Existing/O5Kit.1.1.dll")).unwrap(), "private");
    for folder in ["Overlayer", "ADOFAIRenderer", "Tags"] {
        assert_eq!(fs::read_to_string(r.join("Mods").join(folder).join("O5Kit.1.1.dll")).unwrap(), "shared");
    }
    neoumm_core::ops::uninstall(&g, "Mods/Overlayer").unwrap();
    assert!(r.join("Mods/ADOFAIRenderer/O5Kit.1.1.dll").is_file());
    journal::revert(r, &id).unwrap();
    assert_eq!(snapshot(r), before);
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn renderer_and_overlayer_can_each_be_removed_without_losing_o5kit() {
    for (first, second) in [("ADOFAI Renderer", "Overlayer"), ("Overlayer", "ADOFAI Renderer")] {
        let t = tempfile::tempdir().unwrap();
        let r = t.path();
        melonloader(r);
        put(r, "Mods/ADOFAIRenderer.dll", "renderer");
        put(r, "Mods/Overlayer.dll", "overlayer");
        put(r, "UserLibs/O5Kit.1.1.dll", "shared");
        let mut records = serde_json::json!([
            {"slug":"adofai-renderer","name":"ADOFAI Renderer","version":"0.4.5-INDEV","installedFiles":["Mods/ADOFAIRenderer.dll","UserLibs/O5Kit.1.1.dll"]},
            {"slug":"overlayer","name":"Overlayer","version":"5.10.1","installedFiles":["Mods/Overlayer.dll","UserLibs/O5Kit.1.1.dll"]}
        ]);
        if first == "Overlayer" {
            records.as_array_mut().unwrap().reverse();
        }
        put(r, "modlist_installed.json", &records.to_string());
        let before = snapshot(r);
        let (g, id) = migrate(r);
        let st = neoumm_core::state::load(r).unwrap();
        for (name, version) in [("ADOFAI Renderer", "0.4.5-INDEV"), ("Overlayer", "5.10.1")] {
            let key = format!("Mods/{name}");
            let m = st.slug_of_key(&key).unwrap();
            assert_eq!(m.version, version);
            assert_eq!(m.keys(), [key]);
        }
        neoumm_core::ops::uninstall(&g, &format!("Mods/{first}")).unwrap();
        assert!(!r.join("Mods").join(first).exists());
        assert_eq!(fs::read_to_string(r.join("Mods").join(second).join("O5Kit.1.1.dll")).unwrap(), "shared");
        journal::revert(r, &id).unwrap();
        assert_eq!(snapshot(r), before);
    }
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn userlibs_addon_with_a_translated_name_keeps_its_own_dll() {
    let t = tempfile::tempdir().unwrap();
    let r = t.path();
    melonloader(r);
    put(r, "UserLibs/Tags.dll.disabled", "tags");
    put(r, "UserLibs/Shared.dll", "shared");
    put(r, "modlist_installed.json", r#"[
        {"slug":"tags","name":"태그 모듈","installedFiles":["UserLibs\\Tags.dll","UserLibs/Shared.dll","UserData/Tags/lang.json"]},
        {"slug":"missing","name":"Missing","installedFiles":["UserLibs/Missing.dll","UserLibs/Shared.dll"]}
    ]"#);
    migrate(r);
    assert!(r.join("Mods/태그 모듈/Tags.dll.disabled").is_file());
    assert!(r.join("Mods/태그 모듈/Shared.dll").is_file());
    assert!(!r.join("Mods/Missing").exists());
}

#[cfg(not(any(windows, target_os = "macos")))]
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

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn duplicate_installs_keep_one() {
    roundtrip(duplicates);
    let t = tempfile::tempdir().unwrap();
    duplicates(t.path());
    let g = open(t.path());
    let plan = UNITY.migrate(&g, &UNITY.scan_existing(&g));
    let disabled: Vec<&str> = plan.steps.iter().filter_map(|s| if let Step::Disable { key, .. } = s { Some(key.as_str()) } else { None }).collect();
    // Alpha 1.1.0 in Mods/ beats 1.0.0 from UMMMods; Quartz's UMM build beats its ML bootstrap.
    assert_eq!(disabled, ["Mods/Alpha (UMMMods)", "Mods/Quartz.Bootstrap"]);
    migrate(t.path());
    let mods = neoumm_core::layout::scan(t.path());
    let on = |k: &str| mods.iter().find(|m| m.key == k).unwrap().enabled;
    assert!(on("Mods/Quartz") && !on("Mods/Quartz.Bootstrap"));
}

#[cfg(not(target_os = "macos"))]
#[test]
fn bepinex_plugins_move_to_mods() {
    roundtrip(bepinex);
    let t = tempfile::tempdir().unwrap();
    bepinex(t.path());
    migrate(t.path());
    assert!(!t.path().join("BepInEx/core").exists());
    assert!(!t.path().join("BepInEx/plugins").exists());
    assert!(t.path().join("Mods/Delta/Delta.dll").is_file());
    assert!(t.path().join("Mods/Loose/Loose.dll").is_file() && t.path().join("Mods/Loose/Loose.pdb").is_file());
    assert!(t.path().join("BepInEx/config/delta.cfg").is_file());
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn a_patched_game_without_a_clean_copy_is_refused() {
    let t = tempfile::tempdir().unwrap();
    broken(t.path());
    let before = snapshot(t.path());
    let g = open(t.path());
    let plan = UNITY.migrate(&g, &UNITY.scan_existing(&g));
    assert!(plan.blocked.as_deref().unwrap().contains("Verify"));
    assert!(apply_migration(&g, &plan, &UNITY.bootstrap(&g)).is_err());
    assert_eq!(snapshot(t.path()), before);
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn a_crash_halfway_is_rolled_back() {
    // A migration that dies after some of its changes: the next start rolls it back.
    let t = tempfile::tempdir().unwrap();
    let root = t.path();
    ml_ummbridge(root);
    let before = snapshot(root);
    let g = open(root);
    let plan = UNITY.migrate(&g, &UNITY.scan_existing(&g));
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

#[cfg(not(any(windows, target_os = "macos")))]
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

#[cfg(not(any(windows, target_os = "macos")))]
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
    // The first profile saved.
    assert!(matches!(ops::profile_save(&g, ops::MAIN_PROFILE).unwrap(), Outcome::Done(_)));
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
    ops::profile_apply(&g, "main", &|| UNITY.bootstrap(&g)).unwrap();
    assert_eq!(snapshot(t.path()), main);
    let st = state::load(t.path()).unwrap();
    assert!(st.find("bar").is_some() && st.find("baz").is_none());
    // Settings changed in main are kept with main when switching away.
    fs::write(t.path().join("UserData/MelonPreferences.cfg"), "main prefs 2").unwrap();
    ops::profile_apply(&g, "together", &|| UNITY.bootstrap(&g)).unwrap();
    assert_eq!(snapshot(t.path()), together);
    assert!(!has("Mods/Alpha") && !has("UserData/Alpha") && has("Mods/Baz/Baz.dll.disabled"));
    assert!(state::load(t.path()).unwrap().find("baz").is_some());
    ops::profile_apply(&g, "main", &|| UNITY.bootstrap(&g)).unwrap();
    assert_eq!(read("UserData/MelonPreferences.cfg"), "main prefs 2");
    assert_eq!(read("UserData/Alpha/big.cache"), "alpha cache");
    assert_eq!(ops::profile_apply(&g, "main", &|| UNITY.bootstrap(&g)).unwrap(), Outcome::Nothing);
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

/// Initializes a process-wide offline `.NET 6.0` fake cache for IL2CPP migration tests so tests never touch the network.
fn init_fake_dotnet_cache() {
    use neoumm_core::dotnet::{self, Rid};
    use std::sync::OnceLock;
    static CACHE: OnceLock<tempfile::TempDir> = OnceLock::new();
    CACHE.get_or_init(|| {
        let dir = tempfile::tempdir().unwrap();
        for rid in [Rid::WinX64, Rid::LinuxX64, Rid::OsxX64, Rid::OsxArm64] {
            let spec = rid.release();
            let entry = dotnet::cache_entry_dir(dir.path(), &spec);
            fs::create_dir_all(&entry).unwrap();
            fs::write(entry.join(rid.coreclr_filename()), format!("fake {}", rid.coreclr_filename())).unwrap();
            fs::write(entry.join("System.Private.CoreLib.dll"), "fake corelib").unwrap();
            fs::write(entry.join(".ready"), format!("{}\n", dotnet::stamp(&spec))).unwrap();
        }
        // SAFETY: initialized once before any IL2CPP test reads NEOUMM_DOTNET_CACHE.
        unsafe { std::env::set_var("NEOUMM_DOTNET_CACHE", dir.path()) };
        dir
    });
}

fn windows_il2cpp_game(r: &Path) {
    put(r, "Il2CppGame.exe", "pe64");
    put(r, "GameAssembly.dll", "pe64");
    put(r, "Il2CppGame_Data/globalgamemanagers", "\0\x0b2022.3.10f1\0\x051.2.3\0");
    put(r, "Il2CppGame_Data/il2cpp_data/Metadata/global-metadata.dat", "meta");
}

fn linux_il2cpp_game(r: &Path) {
    put(r, "Il2CppGame", "elf64");
    put(r, "GameAssembly.so", "elf64");
    put(r, "Il2CppGame_Data/globalgamemanagers", "\0\x0b2022.3.10f1\0\x051.2.3\0");
    put(r, "Il2CppGame_Data/il2cpp_data/Metadata/global-metadata.dat", "meta");
}

fn bepinex6_il2cpp(r: &Path) {
    windows_il2cpp_game(r);
    put(r, "winhttp.dll", "bepinex6 proxy");
    put(r, "doorstop_config.ini", "[General]\nenabled=true\ntarget_assembly=BepInEx\\core\\BepInEx.Unity.IL2CPP.dll\n");
    put(r, ".doorstop_version", "4.0");
    put(r, "BepInEx/core/BepInEx.Unity.IL2CPP.dll", "bep6");
    put(r, "BepInEx/interop/Assembly-CSharp.dll", "bep6 interop");
    put(r, "BepInEx/unity-libs/UnityEngine.CoreModule.dll", "unstripped");
    put(r, "BepInEx/plugins/MyPlugin/MyPlugin.dll", "plugin\0BepInPlugin\0");
    put(r, "BepInEx/config/myplugin.cfg", "enabled = true");
    put(r, "dotnet/coreclr.dll", "bepinex dotnet");
}

fn melonloader_il2cpp(r: &Path) {
    linux_il2cpp_game(r);
    put(r, "MelonLoader/net6/MelonLoader.dll", "ml6");
    put(r, "MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll", "ml interop");
    put(r, "MelonLoader/MelonLoader.version", "0.7.0");
    put(r, "MelonLoader.Bootstrap.so", "ml bootstrap");
    put(r, "libdobby.so", "dobby");
    put(r, "dotnet/libcoreclr.so", "ml dotnet");
    put(r, "Mods/Il2Mod.dll", "mod\0HelperLib\0");
    put(r, "UserLibs/HelperLib.dll", "helper");
    put(r, "UserData/MelonPreferences.cfg", "[Il2Mod]\nfoo = bar\n");
}

#[cfg(not(target_os = "macos"))]
#[test]
fn bepinex6_il2cpp_migrates_and_reverts_including_interop_cleanup() {
    init_fake_dotnet_cache();
    roundtrip(bepinex6_il2cpp);

    let t = tempfile::tempdir().unwrap();
    bepinex6_il2cpp(t.path());
    let before = snapshot(t.path());
    let (g, id) = migrate(t.path());
    assert_eq!(g.runtime, neoumm_core::game::Runtime::Il2cpp);
    assert!(!t.path().join("BepInEx/core").exists());
    assert!(!t.path().join("BepInEx/interop").exists());
    assert!(!t.path().join("BepInEx/unity-libs").exists());
    assert!(!t.path().join("dotnet").exists());
    assert!(!t.path().join("BepInEx/plugins").exists());
    assert!(t.path().join("Mods/MyPlugin/MyPlugin.dll").is_file());
    assert!(t.path().join("BepInEx/config/myplugin.cfg").is_file());
    assert!(t.path().join("NeoUMM/dotnet/coreclr.dll").is_file());
    assert!(t.path().join("NeoUMM/dotnet/System.Private.CoreLib.dll").is_file());
    let ini = fs::read_to_string(t.path().join("doorstop_config.ini")).unwrap();
    assert!(ini.contains("target_assembly = UnityModManager\\il2cpp\\NeoUMM.Il2Cpp.Bootstrap.dll"));
    assert!(ini.contains("coreclr_path = NeoUMM\\dotnet\\coreclr.dll"));
    assert!(ini.contains("corlib_dir = NeoUMM\\dotnet"));

    // Simulate runtime interop cache and bootstrap log created by NeoUMM.Il2Cpp.Bootstrap on launch.
    assert!(UNITY.log_paths(&g).contains(&t.path().join("UnityModManager/Bootstrap.log")));
    put(t.path(), "NeoUMM/interop/Assembly-CSharp.dll", "generated interop");
    put(t.path(), "NeoUMM/unity-libs/2021.3.16/UnityEngine.CoreModule.dll", "downloaded unity libs");
    put(t.path(), "UnityModManager/Bootstrap.log", "bootstrap log");
    let reverted = journal::revert(t.path(), &id).unwrap();
    assert!(reverted.iter().all(|r| r.conflicts.is_empty()), "{:?}", reverted[0].conflicts);
    assert!(!t.path().join("NeoUMM/interop").exists(), "interop cache must be cleaned on uninstall/revert");
    assert!(!t.path().join("NeoUMM/unity-libs").exists(), "unity libs must be cleaned on uninstall/revert");
    assert!(!t.path().join("UnityModManager/Bootstrap.log").exists(), "bootstrap log must be cleaned on uninstall/revert");
    assert!(!t.path().join("NeoUMM/dotnet").exists(), "dotnet dir must be cleaned on uninstall/revert");
    assert_eq!(snapshot(t.path()), before);
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn melonloader_il2cpp_migrates_and_reverts() {
    init_fake_dotnet_cache();
    roundtrip(melonloader_il2cpp);

    let t = tempfile::tempdir().unwrap();
    melonloader_il2cpp(t.path());
    let (g, id) = migrate(t.path());
    assert_eq!(g.runtime, neoumm_core::game::Runtime::Il2cpp);
    for gone in ["MelonLoader", "MelonLoader.Bootstrap.so", "libdobby.so", "dotnet", "UserLibs"] {
        assert!(!t.path().join(gone).exists(), "{gone} should be removed");
    }
    assert!(t.path().join("Mods/Il2Mod/Il2Mod.dll").is_file());
    assert!(t.path().join("Mods/Il2Mod/HelperLib.dll").is_file());
    assert!(t.path().join("UserData/MelonPreferences.cfg").is_file());
    assert!(t.path().join("NeoUMM/dotnet/libcoreclr.so").is_file());
    let run_sh = fs::read_to_string(t.path().join("run.sh")).unwrap();
    assert!(run_sh.contains("target_assembly=\"UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll\""));
    assert!(run_sh.contains("coreclr_path=\"NeoUMM/dotnet/libcoreclr\""));
    assert!(run_sh.contains("corlib_dir=\"NeoUMM/dotnet\""));

    put(t.path(), "NeoUMM/interop/Assembly-CSharp.dll", "generated interop");
    journal::revert(t.path(), &id).unwrap();
    assert!(!t.path().join("NeoUMM/interop").exists());
    assert!(!t.path().join("NeoUMM/dotnet").exists());
}

#[cfg(not(target_os = "macos"))]
#[test]
fn x86_il2cpp_game_is_blocked() {
    let t = tempfile::tempdir().unwrap();
    windows_il2cpp_game(t.path());
    // Overwrite GameAssembly.dll with a real 32-bit x86 PE header (IMAGE_FILE_MACHINE_I386 = 0x014c).
    let mut pe32 = vec![0u8; 0x80];
    pe32[0..2].copy_from_slice(b"MZ");
    pe32[0x3c..0x40].copy_from_slice(&0x40u32.to_le_bytes());
    pe32[0x40..0x44].copy_from_slice(b"PE\0\0");
    pe32[0x44..0x46].copy_from_slice(&0x014cu16.to_le_bytes());
    fs::write(t.path().join("GameAssembly.dll"), pe32).unwrap();

    let g = open(t.path());
    assert_eq!(g.runtime, neoumm_core::game::Runtime::Il2cpp);
    let plan = UNITY.migrate(&g, &UNITY.scan_existing(&g));
    assert!(plan.blocked.as_deref().is_some_and(|b| b.contains("32-bit")), "{:?}", plan.blocked);
    // `update_runtime` also rejects 32-bit IL2CPP and leaves the folder untouched.
    assert!(neoumm_core::game::update_runtime(&g, &UNITY.bootstrap(&g)).is_err());
    assert!(!t.path().join("doorstop_config.ini").exists());
    assert!(!UNITY.scan_existing(&g).neoumm_current);
}

#[cfg(not(any(windows, target_os = "macos")))]
#[test]
fn il2cpp_update_runtime_installs_and_reverts() {
    init_fake_dotnet_cache();
    let t = tempfile::tempdir().unwrap();
    linux_il2cpp_game(t.path());
    let before = snapshot(t.path());
    let g = open(t.path());
    let boot = UNITY.bootstrap(&g);
    let id = match neoumm_core::game::update_runtime(&g, &boot).unwrap() {
        neoumm_core::ops::Outcome::Done(id) => id,
        o => panic!("expected Done, got {o:?}"),
    };
    assert!(UNITY.scan_existing(&g).neoumm_current);
    assert!(t.path().join("UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll").is_file());
    assert!(t.path().join("NeoUMM/dotnet/libcoreclr.so").is_file());
    journal::revert(t.path(), &id).unwrap();
    assert!(!t.path().join("NeoUMM/dotnet").exists());
    assert_eq!(snapshot(t.path()), before);
}
