// Embeds every file of the NeoUMM build output (`../dist`, or `NEOUMM_DIST`) and its version.
// Release builds populate both Mono (`dist/UnityModManager/*.dll`) and IL2CPP (`dist/UnityModManager/il2cpp/`).
// If `dist/UnityModManager/il2cpp/` has not been built yet, the build still succeeds and `has_il2cpp()` is false.
use std::path::{Path, PathBuf};

fn walk(dir: &Path, prefix: &str, out: &mut Vec<(String, PathBuf)>) {
    println!("cargo:rerun-if-changed={}", dir.display());
    let mut entries: Vec<_> = std::fs::read_dir(dir).unwrap().flatten().collect();
    entries.sort_by_key(|e| e.file_name());
    for e in entries {
        let name = e.file_name().to_string_lossy().into_owned();
        let rel = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
        if e.path().is_dir() { walk(&e.path(), &rel, out) } else { out.push((rel, e.path())) }
    }
}

fn main() {
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
    let repo = manifest.join("..").join("..").join("..").canonicalize().unwrap();
    let dist = std::env::var_os("NEOUMM_DIST").map(PathBuf::from).unwrap_or_else(|| repo.join("dist"));
    println!("cargo:rerun-if-env-changed=NEOUMM_DIST");
    println!("cargo:rerun-if-changed={}", dist.join("UnityModManager").join("il2cpp").display());
    let mut files = Vec::new();
    walk(&dist, "", &mut files);
    assert!(files.iter().any(|(r, _)| r == "UnityModManager/UnityModManager.dll"), "no NeoUMM build in {}: run `dotnet build UnityModManager/UnityModManager.csproj -c Release`", dist.display());
    let csproj_path = repo.join("UnityModManager").join("UnityModManager.csproj");
    println!("cargo:rerun-if-changed={}", csproj_path.display());
    let csproj = std::fs::read_to_string(&csproj_path).unwrap_or_default();
    let version = csproj.split("<Version>").nth(1).and_then(|s| s.split('<').next()).unwrap_or("0.0.0");
    let mut src = format!("pub const VERSION: &str = {version:?};\npub static FILES: &[(&str, &[u8])] = &[\n");
    for (rel, path) in &files {
        println!("cargo:rerun-if-changed={}", path.display());
        src.push_str(&format!("    ({rel:?}, include_bytes!({:?})),\n", path.display().to_string()));
    }
    src.push_str("];\n");
    std::fs::write(PathBuf::from(std::env::var("OUT_DIR").unwrap()).join("files.rs"), src).unwrap();
}
