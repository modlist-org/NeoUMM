//! On-demand `.NET 6.0` CoreCLR runtime downloader, verifier, local cache, and game-folder installer for IL2CPP games.
//!
//! Downloads Microsoft's official `.NET 6.0.36` runtime archive for the game's target RID (`win-x64`, `linux-x64`,
//! `osx-x64`, `osx-arm64`), verifies its SHA-512 digest, extracts the CoreCLR runtime files
//! (`shared/Microsoft.NETCore.App/<ver>/*`) into `<cache_dir>/neoumm/dotnet/<ver>-<rid>/`, and installs them into
//! `<game>/NeoUMM/dotnet/` inside a journal transaction.

use crate::fsx::{self, join};
use crate::game::{GameInstall, Platform};
use crate::journal::Tx;
use crate::{hash, t};
use anyhow::{Context, Result, anyhow, bail};
use flate2::read::GzDecoder;
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

/// Official Microsoft .NET 6.0 runtime release installed for IL2CPP games.
pub const VERSION: &str = "6.0.36";

/// Target directory inside the game folder where CoreCLR runtime files are installed.
pub const GAME_DIR: &str = "NeoUMM/dotnet";

/// Stamp file written in `NeoUMM/dotnet/` recording `<version>-<rid>`.
pub const STAMP_FILE: &str = "NeoUMM/dotnet/.neoumm-dotnet";

/// Cache directory completion marker.
const READY_FILE: &str = ".ready";

/// Maximum uncompressed bytes accepted from a runtime archive.
const MAX_UNPACKED: u64 = 512 << 20;

/// Supported CoreCLR Runtime Identifiers (RIDs) for IL2CPP games.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Rid {
    WinX64,
    LinuxX64,
    OsxX64,
    OsxArm64,
}

/// Official Microsoft `.NET 6.0` runtime artifact metadata.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Release {
    pub version: &'static str,
    pub rid: Rid,
    pub url: &'static str,
    pub sha512: &'static str,
}

impl Rid {
    pub fn as_str(self) -> &'static str {
        match self {
            Rid::WinX64 => "win-x64",
            Rid::LinuxX64 => "linux-x64",
            Rid::OsxX64 => "osx-x64",
            Rid::OsxArm64 => "osx-arm64",
        }
    }

    pub fn coreclr_filename(self) -> &'static str {
        match self {
            Rid::WinX64 => "coreclr.dll",
            Rid::LinuxX64 => "libcoreclr.so",
            Rid::OsxX64 | Rid::OsxArm64 => "libcoreclr.dylib",
        }
    }

    pub fn is_zip(self) -> bool {
        matches!(self, Rid::WinX64)
    }

    /// Official Microsoft .NET 6.0.36 release URL and SHA-512 hash from
    /// `https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/6.0/releases.json`.
    pub fn release(self) -> Release {
        match self {
            Rid::WinX64 => Release {
                version: VERSION,
                rid: self,
                url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.36/dotnet-runtime-6.0.36-win-x64.zip",
                sha512: "935db5c6cee19f2c016e67168bfae7b491044735de76c673abb3b125dd325fd5e779d7efe12ba80178d46689ae70a25e558a3fa846417d44c5f4ca256e7f4bf2",
            },
            Rid::LinuxX64 => Release {
                version: VERSION,
                rid: self,
                url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.36/dotnet-runtime-6.0.36-linux-x64.tar.gz",
                sha512: "afb6018fcabec468ccd7ae2f1131d8c9de7f4de7645b8f0c223efbbdbfdc515fb0642a399ebfe372c02044416c4cae463c9c802cd156b9da4181efff0e33ee94",
            },
            Rid::OsxX64 => Release {
                version: VERSION,
                rid: self,
                url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.36/dotnet-runtime-6.0.36-osx-x64.tar.gz",
                sha512: "8121a98ac7bc936074c2eb82aa45dae1ba8745c8808870ffb400302a267df71bfaf394e5c6273ad6c7a2ec408740ab369a03ac80aff2d49621ae131f7490ad50",
            },
            Rid::OsxArm64 => Release {
                version: VERSION,
                rid: self,
                url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.36/dotnet-runtime-6.0.36-osx-arm64.tar.gz",
                sha512: "d13fa060270c376307c7086da52cff71a02f8550a3a21812e25127308970c99a32d3c4834e342f23365869600c0b51fce03236906e13fe76456fc78964c531d4",
            },
        }
    }
}

/// Architecture detected from a native game binary header.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BinaryArch {
    X64,
    Arm64,
    X86,
    Unknown,
}

/// Reads the machine architecture from a PE binary (`MZ` + `PE\0\0`).
pub fn detect_pe_arch(bytes: &[u8]) -> BinaryArch {
    if bytes.len() < 0x40 || &bytes[0..2] != b"MZ" {
        return BinaryArch::Unknown;
    }
    let off = u32::from_le_bytes([bytes[0x3c], bytes[0x3d], bytes[0x3e], bytes[0x3f]]) as usize;
    let Some(end) = off.checked_add(6) else { return BinaryArch::Unknown };
    if bytes.len() < end || &bytes[off..off + 4] != b"PE\0\0" {
        return BinaryArch::Unknown;
    }
    match u16::from_le_bytes([bytes[off + 4], bytes[off + 5]]) {
        0x8664 => BinaryArch::X64,
        0xaa64 => BinaryArch::Arm64,
        0x014c => BinaryArch::X86,
        _ => BinaryArch::Unknown,
    }
}

/// Reads the architecture class from an ELF binary (`\x7fELF`).
pub fn detect_elf_arch(bytes: &[u8]) -> BinaryArch {
    if bytes.len() < 20 || &bytes[0..4] != b"\x7fELF" {
        return BinaryArch::Unknown;
    }
    match bytes[4] {
        1 => BinaryArch::X86,
        2 => {
            let machine = if bytes[5] == 2 {
                u16::from_be_bytes([bytes[18], bytes[19]])
            } else {
                u16::from_le_bytes([bytes[18], bytes[19]])
            };
            match machine {
                0x3e => BinaryArch::X64,
                0xb7 => BinaryArch::Arm64,
                _ => BinaryArch::Unknown,
            }
        }
        _ => BinaryArch::Unknown,
    }
}

/// Picks `osx-arm64` or `osx-x64` from a thin or universal (fat) Mach-O binary, falling back to `host_arm64`.
pub fn detect_macho_rid(bytes: &[u8], host_arm64: bool) -> Rid {
    const CPU_TYPE_X86_64: u32 = 0x0100_0007;
    const CPU_TYPE_ARM64: u32 = 0x0100_000C;
    let fallback = if host_arm64 { Rid::OsxArm64 } else { Rid::OsxX64 };
    if bytes.len() < 8 {
        return fallback;
    }
    let magic_be = u32::from_be_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
    let magic_le = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
    if magic_le == 0xFEED_FACF {
        // 64-bit little-endian Mach-O
        return match u32::from_le_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]) {
            CPU_TYPE_ARM64 => Rid::OsxArm64,
            CPU_TYPE_X86_64 => Rid::OsxX64,
            _ => fallback,
        };
    }
    if magic_be == 0xCAFE_BABE || magic_be == 0xCAFE_BABF {
        // Universal (fat) Mach-O: 20-byte (32-bit) or 32-byte (64-bit) arch entries.
        let entry_size = if magic_be == 0xCAFE_BABE { 20 } else { 32 };
        let count = u32::from_be_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]) as usize;
        let (mut has_x64, mut has_arm64) = (false, false);
        for i in 0..count.min(16) {
            let at = 8 + i * entry_size;
            if bytes.len() < at + 4 {
                break;
            }
            match u32::from_be_bytes([bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]]) {
                CPU_TYPE_ARM64 => has_arm64 = true,
                CPU_TYPE_X86_64 => has_x64 = true,
                _ => {}
            }
        }
        return match (has_arm64, has_x64) {
            (true, true) => fallback,
            (true, false) => Rid::OsxArm64,
            (false, true) => Rid::OsxX64,
            (false, false) => fallback,
        };
    }
    fallback
}

/// Reads the first `max` bytes of a file for header inspection.
fn read_head(path: &Path, max: usize) -> Option<Vec<u8>> {
    let f = fs::File::open(path).ok()?;
    let mut buf = Vec::new();
    f.take(max as u64).read_to_end(&mut buf).ok()?;
    Some(buf)
}

/// Determines the `.NET 6.0` CoreCLR RID needed for an IL2CPP game, rejecting unsupported architectures.
pub fn rid_for_game(g: &GameInstall) -> Result<Rid> {
    match g.platform {
        Platform::Windows | Platform::Proton => {
            if let Some(bytes) = read_head(&g.root.join("GameAssembly.dll"), 4096) {
                match detect_pe_arch(&bytes) {
                    BinaryArch::X86 => bail!("32-bit (x86) Windows IL2CPP games are not supported"),
                    BinaryArch::Arm64 => bail!("ARM64 Windows IL2CPP games are not supported"),
                    BinaryArch::X64 | BinaryArch::Unknown => {}
                }
            }
            Ok(Rid::WinX64)
        }
        Platform::Linux => {
            if let Some(bytes) = read_head(&g.root.join("GameAssembly.so"), 64) {
                match detect_elf_arch(&bytes) {
                    BinaryArch::X86 => bail!("32-bit (x86) Linux IL2CPP games are not supported"),
                    BinaryArch::Arm64 => bail!("ARM64 Linux IL2CPP games are not supported"),
                    BinaryArch::X64 | BinaryArch::Unknown => {}
                }
            }
            Ok(Rid::LinuxX64)
        }
        Platform::Mac => {
            let host_arm64 = cfg!(target_arch = "aarch64");
            let mut apps: Vec<PathBuf> = fs::read_dir(&g.root)
                .into_iter()
                .flatten()
                .flatten()
                .map(|e| e.path())
                .filter(|p| p.file_name().is_some_and(|n| n.to_string_lossy().ends_with(".app")))
                .collect();
            apps.sort_by_key(|p| (!p.join("Contents/Resources/Data/globalgamemanagers").is_file(), p.file_name().map(|n| n.to_os_string())));
            let mut candidates: Vec<PathBuf> = apps
                .into_iter()
                .flat_map(|app| [app.join("Contents/Frameworks/GameAssembly.dylib"), app.join("Contents/MacOS/GameAssembly.dylib")])
                .collect();
            candidates.push(g.root.join("GameAssembly.dylib"));
            for p in candidates {
                if let Some(bytes) = read_head(&p, 4096) {
                    return Ok(detect_macho_rid(&bytes, host_arm64));
                }
            }
            Ok(if host_arm64 { Rid::OsxArm64 } else { Rid::OsxX64 })
        }
    }
}

/// Local user cache root for downloaded `.NET 6.0` runtimes: `<cache_dir>/neoumm/dotnet`.
/// Respects `NEOUMM_DOTNET_CACHE` when set (used by tests and custom setups).
pub fn cache_root() -> Result<PathBuf> {
    if let Some(dir) = std::env::var_os("NEOUMM_DOTNET_CACHE").filter(|d| !d.is_empty()) {
        return Ok(PathBuf::from(dir));
    }
    Ok(dirs::cache_dir().context("could not locate user cache directory")?.join("neoumm/dotnet"))
}

/// Cache directory path for a specific runtime release (`<cache_root>/<ver>-<rid>`).
pub fn cache_entry_dir(root: &Path, spec: &Release) -> PathBuf {
    root.join(format!("{}-{}", spec.version, spec.rid.as_str()))
}

/// Expected stamp value written into `NeoUMM/dotnet/.neoumm-dotnet` and cache `.ready`.
pub fn stamp(spec: &Release) -> String {
    format!("{}-{}", spec.version, spec.rid.as_str())
}

/// Whether `dir` holds a complete cached runtime for `spec`.
pub fn is_cache_ready(dir: &Path, spec: &Release) -> bool {
    fs::read_to_string(dir.join(READY_FILE))
        .is_ok_and(|s| s.lines().next().map(str::trim) == Some(stamp(spec).as_str()))
        && dir.join(spec.rid.coreclr_filename()).is_file()
        && dir.join("System.Private.CoreLib.dll").is_file()
}

fn write_ready(dir: &Path, spec: &Release, entries: &[(String, u64, String)]) -> Result<()> {
    let mut out = format!("{}\n", stamp(spec));
    for (rel, size, sha256) in entries {
        out.push_str(&format!("{size} {sha256} {rel}\n"));
    }
    fsx::atomic_write(&dir.join(READY_FILE), out.as_bytes())
}

fn read_ready_hashes(dir: &Path) -> std::collections::HashMap<String, (u64, String)> {
    let mut map = std::collections::HashMap::new();
    let Ok(text) = fs::read_to_string(dir.join(READY_FILE)) else { return map };
    for line in text.lines().skip(1) {
        let mut parts = line.splitn(3, ' ');
        if let (Some(sz), Some(sha), Some(rel)) = (parts.next(), parts.next(), parts.next())
            && let Ok(size) = sz.parse::<u64>()
            && sha.len() == 64
        {
            map.insert(rel.to_string(), (size, sha.to_string()));
        }
    }
    map
}

/// Whether a game folder already has the expected CoreCLR runtime installed in `NeoUMM/dotnet/`.
pub fn is_installed_in_game(game_root: &Path, rid: Rid) -> bool {
    let spec = rid.release();
    fs::read_to_string(join(game_root, STAMP_FILE)).is_ok_and(|s| s.trim() == stamp(&spec))
        && join(game_root, &format!("{GAME_DIR}/{}", rid.coreclr_filename())).is_file()
        && join(game_root, &format!("{GAME_DIR}/System.Private.CoreLib.dll")).is_file()
}

/// Ensures the `.NET 6.0` runtime for `rid` is in the local user cache, downloading and verifying SHA-512 if needed.
pub fn ensure_cached(rid: Rid) -> Result<PathBuf> {
    let root = cache_root()?;
    let spec = rid.release();
    ensure_cached_with(&root, &spec, |url| crate::provider::fetch(url).map(|(b, _)| b))
}

/// Core cache-or-download implementation with injectable fetcher for offline testing.
pub fn ensure_cached_with(cache_root: &Path, spec: &Release, fetch: impl FnOnce(&str) -> Result<Vec<u8>>) -> Result<PathBuf> {
    let target = cache_entry_dir(cache_root, spec);
    if is_cache_ready(&target, spec) {
        return Ok(target);
    }
    fs::create_dir_all(cache_root)?;
    let lock = fs::OpenOptions::new().create(true).write(true).truncate(false).open(cache_root.join(".lock"))?;
    lock.lock().context("lock .NET cache")?;
    if is_cache_ready(&target, spec) {
        return Ok(target);
    }
    let bytes = fetch(spec.url).map_err(|e| anyhow!("{}", t!("dotnet.download_failed", version = spec.version, rid = spec.rid.as_str(), error = e)))?;
    let actual = hash::sha512_bytes(&bytes);
    if !actual.eq_ignore_ascii_case(spec.sha512) {
        bail!("{}", t!("dotnet.checksum_mismatch", version = spec.version, rid = spec.rid.as_str()));
    }
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = cache_root.join(format!(".{}-{}.tmp-{}-{seq}", spec.version, spec.rid.as_str(), std::process::id()));
    let _ = fs::remove_dir_all(&tmp);
    fs::create_dir_all(&tmp)?;
    let work = (|| -> Result<()> {
        let entries = extract_runtime_archive(&bytes, spec, &tmp)?;
        if !tmp.join(spec.rid.coreclr_filename()).is_file() || !tmp.join("System.Private.CoreLib.dll").is_file() {
            bail!(".NET {} runtime archive ({}) is missing {} or System.Private.CoreLib.dll", spec.version, spec.rid.as_str(), spec.rid.coreclr_filename());
        }
        write_ready(&tmp, spec, &entries)?;
        if target.exists() {
            fs::remove_dir_all(&target)?;
        }
        fs::rename(&tmp, &target).with_context(|| format!("commit .NET cache dir {}", target.display()))
    })();
    if let Err(e) = work {
        let _ = fs::remove_dir_all(&tmp);
        return Err(e);
    }
    drop(lock);
    Ok(target)
}

/// Installs the `.NET 6.0` CoreCLR runtime for `rid` into `<game>/NeoUMM/dotnet/` within `tx`.
pub fn install_in_tx(tx: &mut Tx, rid: Rid) -> Result<()> {
    if is_installed_in_game(tx.root(), rid) {
        return Ok(());
    }
    let cache_dir = ensure_cached(rid)?;
    install_from_cache_in_tx(tx, &cache_dir, &rid.release())
}

/// Copies a cached `.NET 6.0` runtime directory into `<game>/NeoUMM/dotnet/` inside `tx`.
pub fn install_from_cache_in_tx(tx: &mut Tx, cache_dir: &Path, spec: &Release) -> Result<()> {
    if is_installed_in_game(tx.root(), spec.rid) {
        return Ok(());
    }
    if join(tx.root(), GAME_DIR).exists() {
        tx.remove(GAME_DIR)?;
    }
    let cached = read_ready_hashes(cache_dir);
    let mut items = Vec::new();
    let mut fresh = Vec::new();
    let mut upgraded = false;
    for rel in fsx::files_under(cache_dir) {
        if rel == READY_FILE {
            continue;
        }
        let src = join(cache_dir, &rel);
        let size = fs::metadata(&src).with_context(|| format!("stat {}", src.display()))?.len();
        let sha256 = match cached.get(&rel) {
            Some((cached_size, cached_sha)) if *cached_size == size => cached_sha.clone(),
            _ => {
                upgraded = true;
                hash::sha256_file(&src)?
            }
        };
        fresh.push((rel.clone(), size, sha256.clone()));
        items.push((format!("{GAME_DIR}/{rel}"), src, sha256));
    }
    if upgraded {
        let _ = write_ready(cache_dir, spec, &fresh);
    }
    tx.create_many(&items)?;
    tx.write(STAMP_FILE, format!("{}\n", stamp(spec)).as_bytes())?;
    Ok(())
}

/// Extracts `shared/Microsoft.NETCore.App/<ver>/` from a `.zip` or `.tar.gz` runtime archive into `dest`,
/// returning `(rel, size, sha256)` for each extracted file.
fn extract_runtime_archive(bytes: &[u8], spec: &Release, dest: &Path) -> Result<Vec<(String, u64, String)>> {
    let prefix = format!("shared/Microsoft.NETCore.App/{}/", spec.version);
    if spec.rid.is_zip() {
        extract_zip(bytes, &prefix, dest, MAX_UNPACKED)
    } else {
        extract_tar_gz(bytes, &prefix, dest, MAX_UNPACKED)
    }
}

fn strip_runtime_prefix(raw_name: &str, prefix: &str) -> Result<Option<String>> {
    let clean = raw_name.replace('\\', "/");
    let clean = clean.strip_prefix("./").unwrap_or(&clean);
    let Some(rest) = clean.strip_prefix(prefix) else { return Ok(None) };
    if rest.is_empty() || rest.ends_with('/') {
        return Ok(None);
    }
    Ok(Some(fsx::safe_rel(rest)?))
}

fn extract_zip(bytes: &[u8], prefix: &str, dest: &Path, max_unpacked: u64) -> Result<Vec<(String, u64, String)>> {
    let mut zip = zip::ZipArchive::new(std::io::Cursor::new(bytes)).context("open .NET runtime zip")?;
    let mut left = max_unpacked;
    let mut entries = Vec::new();
    for i in 0..zip.len() {
        let f = zip.by_index(i)?;
        if f.is_dir() {
            continue;
        }
        let Some(rel) = strip_runtime_prefix(f.name(), prefix)? else { continue };
        let mut buf = Vec::new();
        let n = f.take(left + 1).read_to_end(&mut buf)? as u64;
        if n > left {
            bail!(".NET runtime archive exceeds maximum unpacked size");
        }
        left -= n;
        let out = join(dest, &rel);
        fsx::atomic_write_nosync(&out, &buf)?;
        entries.push((rel, n, hash::sha256_bytes(&buf)));
    }
    Ok(entries)
}

fn extract_tar_gz(bytes: &[u8], prefix: &str, dest: &Path, max_unpacked: u64) -> Result<Vec<(String, u64, String)>> {
    let mut gz = GzDecoder::new(std::io::Cursor::new(bytes));
    let mut tar = Vec::new();
    let total = (&mut gz).take(max_unpacked + 1).read_to_end(&mut tar).context("decompress .NET runtime tar.gz")? as u64;
    if total > max_unpacked {
        bail!(".NET runtime archive exceeds maximum unpacked size");
    }
    extract_tar(&tar, prefix, dest)
}

/// Minimal POSIX ustar / GNU LongName / PAX extended header tar extractor for Microsoft's `.tar.gz` runtime archives.
fn extract_tar(tar: &[u8], prefix: &str, dest: &Path) -> Result<Vec<(String, u64, String)>> {
    let mut pos = 0usize;
    let mut next_long_name: Option<String> = None;
    let mut next_pax_path: Option<String> = None;
    let mut entries = Vec::new();
    while pos.checked_add(512).is_some_and(|end| end <= tar.len()) {
        let hdr = &tar[pos..pos + 512];
        pos += 512;
        if hdr.iter().all(|&b| b == 0) {
            break;
        }
        let size = usize::try_from(parse_tar_num(&hdr[124..136])?).context("tar entry size overflow")?;
        let mode = parse_tar_num(&hdr[100..108]).unwrap_or(0o644) as u32;
        let typeflag = hdr[156];
        let padded = size.checked_add(511).ok_or_else(|| anyhow!("tar entry size overflow"))? & !511;
        let data_end = pos.checked_add(size).filter(|&end| end <= tar.len()).ok_or_else(|| anyhow!("truncated tar entry in .NET runtime archive"))?;
        let data = &tar[pos..data_end];
        pos = pos.checked_add(padded).ok_or_else(|| anyhow!("tar entry offset overflow"))?.min(tar.len());

        match typeflag {
            b'L' => {
                // GNU LongName for the next entry.
                let s = String::from_utf8_lossy(data).trim_end_matches('\0').to_string();
                next_long_name = Some(s);
                continue;
            }
            b'x' => {
                // PAX extended header for the next entry: `<len> key=value\n`.
                next_pax_path = parse_pax_path(data);
                continue;
            }
            b'g' => {
                // Global PAX header: ignore.
                continue;
            }
            _ => {}
        }

        let name = if let Some(p) = next_pax_path.take() {
            next_long_name = None;
            p
        } else if let Some(l) = next_long_name.take() {
            l
        } else {
            let base = cstr(&hdr[0..100]);
            let ustar_prefix = cstr(&hdr[345..500]);
            if ustar_prefix.is_empty() { base } else { format!("{ustar_prefix}/{base}") }
        };

        // Regular file only (`\0` or `'0'`).
        if typeflag != 0 && typeflag != b'0' {
            continue;
        }
        let Some(rel) = strip_runtime_prefix(&name, prefix)? else { continue };
        let out = join(dest, &rel);
        fsx::atomic_write_nosync(&out, data)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let exec = (mode & 0o111) != 0 || rel.ends_with(".so") || rel.ends_with(".dylib");
            if exec {
                fs::set_permissions(&out, fs::Permissions::from_mode(0o755))?;
            }
        }
        let _ = mode;
        entries.push((rel, data.len() as u64, hash::sha256_bytes(data)));
    }
    Ok(entries)
}

fn cstr(field: &[u8]) -> String {
    let end = field.iter().position(|&b| b == 0).unwrap_or(field.len());
    String::from_utf8_lossy(&field[..end]).into_owned()
}

fn parse_tar_num(field: &[u8]) -> Result<u64> {
    // GNU base-256 binary encoding when high bit is set.
    if let Some(&first) = field.first()
        && first & 0x80 != 0
    {
        if first & 0x40 != 0 {
            bail!("negative tar base-256 field");
        }
        let mut v = u64::from(first & 0x3f);
        for &b in &field[1..] {
            v = v.checked_mul(256).ok_or_else(|| anyhow!("tar base-256 field overflow"))? | u64::from(b);
        }
        return Ok(v);
    }
    let s = cstr(field);
    let s = s.trim();
    if s.is_empty() {
        return Ok(0);
    }
    u64::from_str_radix(s, 8).with_context(|| format!("invalid tar octal field: {s:?}"))
}

fn parse_pax_path(data: &[u8]) -> Option<String> {
    let text = std::str::from_utf8(data).ok()?;
    for line in text.lines() {
        if let Some((_, rest)) = line.split_once(' ')
            && let Some(val) = rest.strip_prefix("path=")
        {
            return Some(val.to_string());
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use flate2::Compression;
    use flate2::write::GzEncoder;
    use std::io::Write;

    fn make_zip(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut w = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        for (name, data) in entries {
            w.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(data).unwrap();
        }
        w.finish().unwrap().into_inner()
    }

    fn make_tar_gz(entries: &[(&str, &[u8], u32)]) -> Vec<u8> {
        let mut tar = Vec::new();
        for (name, data, mode) in entries {
            let mut hdr = [0u8; 512];
            let name_bytes = name.as_bytes();
            if name_bytes.len() > 100 {
                // Emit GNU LongName header
                let mut lhdr = [0u8; 512];
                lhdr[0..13].copy_from_slice(b"././@LongLink");
                lhdr[100..107].copy_from_slice(b"0000644");
                lhdr[124..135].copy_from_slice(format!("{:011o}", name_bytes.len() + 1).as_bytes());
                lhdr[156] = b'L';
                lhdr[257..263].copy_from_slice(b"ustar ");
                tar.extend_from_slice(&lhdr);
                tar.extend_from_slice(name_bytes);
                tar.push(0);
                let rem = (name_bytes.len() + 1) % 512;
                if rem != 0 {
                    tar.resize(tar.len() + (512 - rem), 0);
                }
            }
            let copy_len = name_bytes.len().min(100);
            hdr[..copy_len].copy_from_slice(&name_bytes[..copy_len]);
            hdr[100..107].copy_from_slice(format!("{mode:07o}").as_bytes());
            hdr[124..135].copy_from_slice(format!("{:011o}", data.len()).as_bytes());
            hdr[156] = b'0';
            hdr[257..263].copy_from_slice(b"ustar\0");
            tar.extend_from_slice(&hdr);
            tar.extend_from_slice(data);
            let rem = data.len() % 512;
            if rem != 0 {
                tar.resize(tar.len() + (512 - rem), 0);
            }
        }
        tar.resize(tar.len() + 1024, 0);
        let mut gz = GzEncoder::new(Vec::new(), Compression::default());
        gz.write_all(&tar).unwrap();
        gz.finish().unwrap()
    }

    #[test]
    fn verifies_sha512_caches_zip_and_installs_into_game() {
        let zip_bytes = make_zip(&[
            ("dotnet.exe", b"host"),
            ("shared/Microsoft.NETCore.App/6.0.36/coreclr.dll", b"fake coreclr"),
            ("shared/Microsoft.NETCore.App/6.0.36/System.Private.CoreLib.dll", b"fake corelib"),
            ("shared/Microsoft.NETCore.App/6.0.36/System.Runtime.dll", b"fake bcl"),
        ]);
        let sha = Box::leak(hash::sha512_bytes(&zip_bytes).into_boxed_str());
        let spec = Release { version: VERSION, rid: Rid::WinX64, url: "https://example.invalid/dotnet.zip", sha512: sha };

        let cache = tempfile::tempdir().unwrap();
        // Wrong hash is rejected before extracting anything.
        let bad = Release { sha512: "0000", ..spec };
        assert!(ensure_cached_with(cache.path(), &bad, |_| Ok(zip_bytes.clone())).is_err());
        assert!(!cache_entry_dir(cache.path(), &spec).exists());

        // Good hash extracts only shared/Microsoft.NETCore.App/6.0.36/* and hits cache on 2nd call.
        let dir = ensure_cached_with(cache.path(), &spec, |_| Ok(zip_bytes.clone())).unwrap();
        assert!(is_cache_ready(&dir, &spec));
        assert!(dir.join("coreclr.dll").is_file());
        assert!(dir.join("System.Private.CoreLib.dll").is_file());
        assert!(dir.join("System.Runtime.dll").is_file());
        assert!(!dir.join("dotnet.exe").exists());
        let dir2 = ensure_cached_with(cache.path(), &spec, |_| panic!("must use cache")).unwrap();
        assert_eq!(dir, dir2);

        // Install into a game folder inside a Tx, then revert cleanly.
        let game = tempfile::tempdir().unwrap();
        let mut tx = Tx::begin(game.path(), "migrate", "il2cpp test").unwrap();
        install_from_cache_in_tx(&mut tx, &dir, &spec).unwrap();
        let rec = tx.commit().unwrap();
        assert!(is_installed_in_game(game.path(), Rid::WinX64));
        assert_eq!(fs::read(game.path().join("NeoUMM/dotnet/coreclr.dll")).unwrap(), b"fake coreclr");
        assert_eq!(fs::read(game.path().join("NeoUMM/dotnet/System.Private.CoreLib.dll")).unwrap(), b"fake corelib");
        // Revert removes NeoUMM/dotnet completely.
        crate::journal::revert(game.path(), &rec.id).unwrap();
        assert!(!game.path().join("NeoUMM/dotnet").exists());
    }

    #[test]
    fn extracts_tar_gz_including_long_paths() {
        let tar_gz = make_tar_gz(&[
            ("./shared/Microsoft.NETCore.App/6.0.36/libcoreclr.so", b"elf coreclr", 0o755),
            ("./shared/Microsoft.NETCore.App/6.0.36/System.Private.CoreLib.dll", b"corelib", 0o644),
            (
                "./shared/Microsoft.NETCore.App/6.0.36/System.Diagnostics.VeryLongAssemblyNameThatExceedsTheOneHundredByteUstarHeaderLimitInTar.dll",
                b"long bcl",
                0o644,
            ),
            ("./host/fxr/6.0.36/libhostfxr.so", b"ignored", 0o755),
        ]);
        let sha = Box::leak(hash::sha512_bytes(&tar_gz).into_boxed_str());
        let spec = Release { version: VERSION, rid: Rid::LinuxX64, url: "https://example.invalid/dotnet.tar.gz", sha512: sha };
        let cache = tempfile::tempdir().unwrap();
        let dir = ensure_cached_with(cache.path(), &spec, |_| Ok(tar_gz.clone())).unwrap();
        assert!(is_cache_ready(&dir, &spec));
        assert_eq!(fs::read(dir.join("libcoreclr.so")).unwrap(), b"elf coreclr");
        assert_eq!(
            fs::read(dir.join("System.Diagnostics.VeryLongAssemblyNameThatExceedsTheOneHundredByteUstarHeaderLimitInTar.dll")).unwrap(),
            b"long bcl"
        );
        assert!(!dir.join("libhostfxr.so").exists());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(fs::metadata(dir.join("libcoreclr.so")).unwrap().permissions().mode() & 0o111, 0o111);
        }
    }

    #[test]
    fn detects_pe_elf_and_macho_architectures() {
        // PE x64 vs x86
        let make_pe = |machine: u16| {
            let mut b = vec![0u8; 0x80];
            b[0..2].copy_from_slice(b"MZ");
            b[0x3c..0x40].copy_from_slice(&0x40u32.to_le_bytes());
            b[0x40..0x44].copy_from_slice(b"PE\0\0");
            b[0x44..0x46].copy_from_slice(&machine.to_le_bytes());
            b
        };
        assert_eq!(detect_pe_arch(&make_pe(0x8664)), BinaryArch::X64);
        assert_eq!(detect_pe_arch(&make_pe(0x014c)), BinaryArch::X86);
        assert_eq!(detect_pe_arch(b"pe"), BinaryArch::Unknown);

        // ELF 64 vs 32
        let mut elf64 = vec![0u8; 24];
        elf64[0..4].copy_from_slice(b"\x7fELF");
        elf64[4] = 2;
        elf64[5] = 1;
        elf64[18..20].copy_from_slice(&0x3eu16.to_le_bytes());
        assert_eq!(detect_elf_arch(&elf64), BinaryArch::X64);
        let mut elf32 = elf64.clone();
        elf32[4] = 1;
        assert_eq!(detect_elf_arch(&elf32), BinaryArch::X86);

        // Thin Mach-O arm64 & x64
        let make_macho = |cpu: u32| [0xFEED_FACFu32.to_le_bytes(), cpu.to_le_bytes()].concat();
        assert_eq!(detect_macho_rid(&make_macho(0x0100_000C), false), Rid::OsxArm64);
        assert_eq!(detect_macho_rid(&make_macho(0x0100_0007), true), Rid::OsxX64);

        // Universal (fat) Mach-O with both arm64 and x86_64 picks host arch
        let mut fat = Vec::new();
        fat.extend_from_slice(&0xCAFE_BABEu32.to_be_bytes());
        fat.extend_from_slice(&2u32.to_be_bytes());
        let mut e1 = [0u8; 20];
        e1[0..4].copy_from_slice(&0x0100_0007u32.to_be_bytes());
        let mut e2 = [0u8; 20];
        e2[0..4].copy_from_slice(&0x0100_000Cu32.to_be_bytes());
        fat.extend_from_slice(&e1);
        fat.extend_from_slice(&e2);
        assert_eq!(detect_macho_rid(&fat, true), Rid::OsxArm64);
        assert_eq!(detect_macho_rid(&fat, false), Rid::OsxX64);
        assert_eq!(detect_macho_rid(b"not a macho", true), Rid::OsxArm64);
        assert_eq!(detect_macho_rid(b"not a macho", false), Rid::OsxX64);
    }

    #[test]
    fn extracts_tar_pax_and_ustar_prefix() {
        let mut tar = Vec::new();
        let pad_to_512 = |v: &mut Vec<u8>| {
            let rem = v.len() % 512;
            if rem != 0 {
                v.resize(v.len() + (512 - rem), 0);
            }
        };

        // 1) PAX extended header (`b'x'`) supplying the path for the next entry.
        let pax_path = "shared/Microsoft.NETCore.App/6.0.36/FromPax.dll";
        let pax_body = format!("{} path={pax_path}\n", 7 + pax_path.len() + 2);
        let mut phdr = [0u8; 512];
        phdr[0..9].copy_from_slice(b"PaxHeader");
        phdr[124..135].copy_from_slice(format!("{:011o}", pax_body.len()).as_bytes());
        phdr[156] = b'x';
        tar.extend_from_slice(&phdr);
        tar.extend_from_slice(pax_body.as_bytes());
        pad_to_512(&mut tar);

        let mut hdr1 = [0u8; 512];
        hdr1[0..11].copy_from_slice(b"placeholder");
        hdr1[100..107].copy_from_slice(b"0000644");
        hdr1[124..135].copy_from_slice(format!("{:011o}", 8).as_bytes());
        hdr1[156] = b'0';
        tar.extend_from_slice(&hdr1);
        tar.extend_from_slice(b"pax-data");
        pad_to_512(&mut tar);

        // 2) Ustar prefix (`hdr[345..500]`) + short filename (`hdr[0..100]`).
        let mut hdr2 = [0u8; 512];
        hdr2[0..13].copy_from_slice(b"FromUstar.dll");
        hdr2[100..107].copy_from_slice(b"0000644");
        hdr2[124..135].copy_from_slice(format!("{:011o}", 10).as_bytes());
        hdr2[156] = b'0';
        let ustar_prefix = b"shared/Microsoft.NETCore.App/6.0.36";
        hdr2[345..345 + ustar_prefix.len()].copy_from_slice(ustar_prefix);
        tar.extend_from_slice(&hdr2);
        tar.extend_from_slice(b"ustar-data");
        pad_to_512(&mut tar);
        tar.resize(tar.len() + 1024, 0);

        let dest = tempfile::tempdir().unwrap();
        extract_tar(&tar, "shared/Microsoft.NETCore.App/6.0.36/", dest.path()).unwrap();
        assert_eq!(fs::read(dest.path().join("FromPax.dll")).unwrap(), b"pax-data");
        assert_eq!(fs::read(dest.path().join("FromUstar.dll")).unwrap(), b"ustar-data");
    }

    #[test]
    fn rejects_traversal_size_caps_and_malformed_headers() {
        let prefix = "shared/Microsoft.NETCore.App/6.0.36/";
        assert!(strip_runtime_prefix("shared/Microsoft.NETCore.App/6.0.36/../escape.dll", prefix).is_err());
        assert!(strip_runtime_prefix("shared/Microsoft.NETCore.App/6.0.36/a/../../escape.dll", prefix).is_err());
        assert_eq!(strip_runtime_prefix("shared/Microsoft.NETCore.App/6.0.36/ok.dll", prefix).unwrap().as_deref(), Some("ok.dll"));

        // GNU base-256 negative & overflow rejection, valid base-256, invalid octal.
        assert!(parse_tar_num(&[0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff]).is_err());
        assert!(parse_tar_num(&[0xc0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]).is_err());
        assert!(parse_tar_num(&[0x80, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0]).is_err());
        assert!(parse_tar_num(&[0x81, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]).is_err());
        assert_eq!(parse_tar_num(&[0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x00]).unwrap(), 256);
        assert!(parse_tar_num(b"notoctal\0").is_err());

        // Overflowing size (`u64::MAX`) and truncated entry in extract_tar must return Err without panicking.
        let dest = tempfile::tempdir().unwrap();
        let mut huge_hdr = [0u8; 512];
        huge_hdr[0..5].copy_from_slice(b"a.dll");
        huge_hdr[124..136].copy_from_slice(&[0x80, 0, 0, 0, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff]);
        huge_hdr[156] = b'0';
        assert!(extract_tar(&huge_hdr, prefix, dest.path()).is_err());

        let mut trunc_hdr = [0u8; 512];
        trunc_hdr[0..5].copy_from_slice(b"a.dll");
        trunc_hdr[124..135].copy_from_slice(b"00000001000");
        trunc_hdr[156] = b'0';
        assert!(extract_tar(&trunc_hdr, prefix, dest.path()).is_err());

        // PE overflow e_lfanew = u32::MAX and unknown 64-bit ELF machine type.
        let mut bad_pe = vec![0u8; 0x80];
        bad_pe[0..2].copy_from_slice(b"MZ");
        bad_pe[0x3c..0x40].copy_from_slice(&u32::MAX.to_le_bytes());
        assert_eq!(detect_pe_arch(&bad_pe), BinaryArch::Unknown);

        let mut elf_riscv = vec![0u8; 24];
        elf_riscv[0..4].copy_from_slice(b"\x7fELF");
        elf_riscv[4] = 2;
        elf_riscv[5] = 1;
        elf_riscv[18..20].copy_from_slice(&0xf3u16.to_le_bytes());
        assert_eq!(detect_elf_arch(&elf_riscv), BinaryArch::Unknown);

        // MAX_UNPACKED cap enforced for both zip and tar.gz.
        let big = vec![b'x'; 64];
        let z = make_zip(&[("shared/Microsoft.NETCore.App/6.0.36/big.dll", &big)]);
        assert!(extract_zip(&z, prefix, dest.path(), 32).is_err());
        let tgz = make_tar_gz(&[("shared/Microsoft.NETCore.App/6.0.36/big.dll", &big, 0o644)]);
        assert!(extract_tar_gz(&tgz, prefix, dest.path(), 32).is_err());
    }

    #[test]
    fn rid_for_game_handles_windows_linux_and_macos() {
        let make_game = |root: &Path, platform: Platform| GameInstall {
            module: "g".into(),
            name: "G".into(),
            official: false,
            appid: String::new(),
            root: root.to_path_buf(),
            store: "manual".into(),
            branch: None,
            platform,
            version: "1.0.0".into(),
            runtime: crate::game::Runtime::Il2cpp,
            processes: vec![],
        };
        let make_pe = |machine: u16| {
            let mut b = vec![0u8; 0x80];
            b[0..2].copy_from_slice(b"MZ");
            b[0x3c..0x40].copy_from_slice(&0x40u32.to_le_bytes());
            b[0x40..0x44].copy_from_slice(b"PE\0\0");
            b[0x44..0x46].copy_from_slice(&machine.to_le_bytes());
            b
        };
        let make_elf = |class: u8, machine: u16| {
            let mut b = vec![0u8; 24];
            b[0..4].copy_from_slice(b"\x7fELF");
            b[4] = class;
            b[5] = 1;
            b[18..20].copy_from_slice(&machine.to_le_bytes());
            b
        };
        let make_macho = |cpu: u32| [0xFEED_FACFu32.to_le_bytes(), cpu.to_le_bytes()].concat();

        // Windows: x64 ok, x86 and ARM64 rejected.
        let t = tempfile::tempdir().unwrap();
        fs::write(t.path().join("GameAssembly.dll"), make_pe(0x8664)).unwrap();
        assert_eq!(rid_for_game(&make_game(t.path(), Platform::Windows)).unwrap(), Rid::WinX64);
        fs::write(t.path().join("GameAssembly.dll"), make_pe(0x014c)).unwrap();
        assert!(rid_for_game(&make_game(t.path(), Platform::Windows)).is_err());
        fs::write(t.path().join("GameAssembly.dll"), make_pe(0xaa64)).unwrap();
        assert!(rid_for_game(&make_game(t.path(), Platform::Windows)).is_err());

        // Linux: x64 ok, x86 and ARM64 rejected.
        let t = tempfile::tempdir().unwrap();
        fs::write(t.path().join("GameAssembly.so"), make_elf(2, 0x3e)).unwrap();
        assert_eq!(rid_for_game(&make_game(t.path(), Platform::Linux)).unwrap(), Rid::LinuxX64);
        fs::write(t.path().join("GameAssembly.so"), make_elf(1, 0x03)).unwrap();
        assert!(rid_for_game(&make_game(t.path(), Platform::Linux)).is_err());
        fs::write(t.path().join("GameAssembly.so"), make_elf(2, 0xb7)).unwrap();
        assert!(rid_for_game(&make_game(t.path(), Platform::Linux)).is_err());

        // macOS: Contents/MacOS/GameAssembly.dylib detected; bundle with globalgamemanagers wins over earlier .app.
        let t = tempfile::tempdir().unwrap();
        fs::create_dir_all(t.path().join("AHelper.app/Contents/Frameworks")).unwrap();
        fs::write(t.path().join("AHelper.app/Contents/Frameworks/GameAssembly.dylib"), make_macho(0x0100_000C)).unwrap();
        fs::create_dir_all(t.path().join("ZGame.app/Contents/MacOS")).unwrap();
        fs::create_dir_all(t.path().join("ZGame.app/Contents/Resources/Data")).unwrap();
        fs::write(t.path().join("ZGame.app/Contents/Resources/Data/globalgamemanagers"), b"ggm").unwrap();
        fs::write(t.path().join("ZGame.app/Contents/MacOS/GameAssembly.dylib"), make_macho(0x0100_0007)).unwrap();
        assert_eq!(rid_for_game(&make_game(t.path(), Platform::Mac)).unwrap(), Rid::OsxX64);
    }

    #[test]
    fn ensure_cached_with_serializes_concurrent_calls() {
        use std::sync::{Arc, atomic::{AtomicUsize, Ordering}};
        let zip_bytes = Arc::new(make_zip(&[
            ("shared/Microsoft.NETCore.App/6.0.36/coreclr.dll", b"coreclr"),
            ("shared/Microsoft.NETCore.App/6.0.36/System.Private.CoreLib.dll", b"corelib"),
        ]));
        let sha: &'static str = Box::leak(hash::sha512_bytes(&zip_bytes).into_boxed_str());
        let spec = Release { version: VERSION, rid: Rid::WinX64, url: "https://example.invalid/dotnet.zip", sha512: sha };
        let cache = Arc::new(tempfile::tempdir().unwrap());
        let calls = Arc::new(AtomicUsize::new(0));
        let handles: Vec<_> = (0..4)
            .map(|_| {
                let (cache, zip_bytes, calls) = (cache.clone(), zip_bytes.clone(), calls.clone());
                std::thread::spawn(move || {
                    ensure_cached_with(cache.path(), &spec, |_| {
                        calls.fetch_add(1, Ordering::SeqCst);
                        std::thread::sleep(std::time::Duration::from_millis(20));
                        Ok((*zip_bytes).clone())
                    })
                })
            })
            .collect();
        for h in handles {
            let dir = h.join().unwrap().unwrap();
            assert!(is_cache_ready(&dir, &spec));
        }
        assert_eq!(calls.load(Ordering::SeqCst), 1);
    }

    #[test]
    fn ready_hash_cache_hits_falls_back_and_upgrades() {
        let cache = tempfile::tempdir().unwrap();
        let spec = Rid::WinX64.release();
        fs::write(cache.path().join("coreclr.dll"), b"coreclr-bytes").unwrap();
        fs::write(cache.path().join("System.Private.CoreLib.dll"), b"corelib-bytes").unwrap();
        // Legacy `.ready` with stamp only (no hashes).
        fs::write(cache.path().join(READY_FILE), format!("{}\n", stamp(&spec))).unwrap();
        assert!(is_cache_ready(cache.path(), &spec));
        assert!(read_ready_hashes(cache.path()).is_empty());

        // First install falls back to hashing and upgrades `.ready` with per-file hashes.
        let g1 = tempfile::tempdir().unwrap();
        let mut tx = Tx::begin(g1.path(), "migrate", "legacy").unwrap();
        install_from_cache_in_tx(&mut tx, cache.path(), &spec).unwrap();
        tx.commit().unwrap();
        let hashes = read_ready_hashes(cache.path());
        assert_eq!(hashes.len(), 2);
        assert_eq!(hashes["coreclr.dll"], (13, hash::sha256_bytes(b"coreclr-bytes")));

        // Tamper with cached size for coreclr.dll -> size mismatch triggers re-hash and repairs `.ready`.
        let bogus_sha = "0".repeat(64);
        fs::write(
            cache.path().join(READY_FILE),
            format!("{}\n999 {bogus_sha} coreclr.dll\n13 {} System.Private.CoreLib.dll\n", stamp(&spec), hashes["System.Private.CoreLib.dll"].1),
        )
        .unwrap();
        let g2 = tempfile::tempdir().unwrap();
        let mut tx2 = Tx::begin(g2.path(), "migrate", "mismatch").unwrap();
        install_from_cache_in_tx(&mut tx2, cache.path(), &spec).unwrap();
        tx2.commit().unwrap();
        let repaired = read_ready_hashes(cache.path());
        assert_eq!(repaired["coreclr.dll"], (13, hash::sha256_bytes(b"coreclr-bytes")));
    }
}
