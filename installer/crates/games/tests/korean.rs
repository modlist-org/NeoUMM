//! The migration preview in Korean (its own test binary: the language switch is process-wide).

use neoumm_games::UNITY;
use neoumm_core::game::{GameModule, Step};
use std::fs;

#[test]
fn the_migration_explains_itself_in_korean() {
    let t = tempfile::tempdir().unwrap();
    let r = t.path();
    #[cfg(target_os = "macos")]
    let files = [
        ("A Dance of Fire and Ice.app/Contents/Resources/Data/globalgamemanagers", "\0\x0b6000.3.25f1\0\x053.4.0\0"),
        ("A Dance of Fire and Ice.app/Contents/Resources/Data/Managed/Assembly-CSharp.dll", "game"),
        ("A Dance of Fire and Ice.app/Contents/Resources/Data/Managed/UnityModManager/UnityModManager.dll", "umm"),
        ("winhttp.dll", "umm proxy"),
        ("Mods/Beta.dll", "ml"),
    ];
    #[cfg(not(target_os = "macos"))]
    let files = [
        ("A Dance of Fire and Ice.exe", "pe"),
        ("A Dance of Fire and Ice_Data/globalgamemanagers", "\0\x0b6000.3.25f1\0\x053.4.0\0"),
        ("A Dance of Fire and Ice_Data/Managed/Assembly-CSharp.dll", "game"),
        ("A Dance of Fire and Ice_Data/Managed/UnityModManager/UnityModManager.dll", "umm"),
        ("winhttp.dll", "umm proxy"),
        ("Mods/Beta.dll", "ml"),
    ];
    for (rel, body) in files {
        fs::create_dir_all(r.join(rel).parent().unwrap()).unwrap();
        fs::write(r.join(rel), body).unwrap();
    }
    neoumm_core::i18n::set_language("ko");
    let g = UNITY.open(r.to_path_buf()).unwrap();
    let plan = UNITY.migrate(&g, &UNITY.scan_existing(&g));
    let whys: Vec<&str> = plan
        .steps
        .iter()
        .map(|s| match s {
            Step::Remove { why, .. } | Step::Move { why, .. } | Step::Copy { why, .. } | Step::Restore { why, .. } | Step::Disable { why, .. } => why.as_str(),
        })
        .collect();
    for w in &whys {
        println!("{w}");
    }
    assert!(whys.len() >= 3);
    assert!(whys.iter().all(|w| w.chars().any(|c| ('가'..='힣').contains(&c))), "{whys:?}");
}
