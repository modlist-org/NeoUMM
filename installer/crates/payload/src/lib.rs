//! The NeoUMM runtime this installer puts in game folders: `VERSION` and every file of `dist/`, by relative path.
include!(concat!(env!("OUT_DIR"), "/files.rs"));

/// Doorstop entry assembly for IL2CPP games, populated by Release builds into `dist/UnityModManager/il2cpp/`.
pub const IL2CPP_ENTRY: &str = "UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll";

pub fn file(rel: &str) -> Option<&'static [u8]> {
    FILES.iter().find(|(r, _)| *r == rel).map(|(_, b)| *b)
}

/// Whether this build embeds the IL2CPP managed bootstrap and runtime payload (`dist/UnityModManager/il2cpp/`).
pub fn has_il2cpp() -> bool {
    file(IL2CPP_ENTRY).is_some()
}
