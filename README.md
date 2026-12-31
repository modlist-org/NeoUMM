<div align="center">

<img src="site/favicon.svg" alt="NeoUMM" width="80" height="80" />

# NeoUMM

**A faster, unified drop-in replacement for [Unity Mod Manager](https://github.com/newman55/unity-mod-manager).**
Run **UMM**, **MelonLoader**, and **BepInEx** mods in one runtime — across **Mono & IL2CPP**, **Windows, Linux, and macOS**.

[![Latest Release](https://img.shields.io/github/v/release/modlist-org/NeoUMM?style=flat-square&color=7CD6A0&labelColor=161618)](https://github.com/modlist-org/NeoUMM/releases/latest)
[![CI](https://img.shields.io/github/actions/workflow/status/modlist-org/NeoUMM/ci.yml?branch=master&style=flat-square&labelColor=161618)](https://github.com/modlist-org/NeoUMM/actions/workflows/ci.yml)
[![License: AGPL-3.0](https://img.shields.io/github/license/modlist-org/NeoUMM?style=flat-square&color=7CD6A0&labelColor=161618)](LICENSE)
[![Website](https://img.shields.io/badge/site-neoumm.modlist.org-7CD6A0?style=flat-square&labelColor=161618)](https://neoumm.modlist.org)

[Download](#download) · [Compatibility](#compatibility) · [Architecture](#architecture) · [Installer & CLI](#installer--cli) · [Build](#build-from-source) · [License](#license)

<br />

<img src="site/assets/screen-mods-en.webp" alt="NeoUMM Installer — Mods view" width="880" />

</div>

---

## Highlights

- **Drop-in UMM replacement** — Existing `Info.json` + `UnityModManagerNet` mods work unchanged with **zero per-game `Config.xml`**.
- **Three loaders, one runtime** — Loads **Unity Mod Manager**, **MelonLoader** (including an in-game `MelonPreferences` settings UI), and **BepInEx 5 / 6** mods natively without bridge plugins.
- **Mono & IL2CPP** — Supports Mono and IL2CPP (CoreCLR .NET 6 + `Cpp2IL` + `Il2CppInterop`) on Windows, Linux, and macOS (`x64` & Apple Silicon `arm64`, including Harmony `InternalCall` patching).
- **HarmonyX IL manipulators** — Supports `[HarmonyILManipulator]` (`MonoMod.Cil.ILContext`), running after transpilers against the original method body.
- **Safe desktop installer & CLI** — Previews migrations from UMM, MelonLoader (+ UMMBridge), or BepInEx before touching anything, journals every operation with **50-step rollback**, and manages mod profiles & auto-updates.
- **In-game overlay (`Ctrl + F10`)** — Manage mods, browse/install mods, edit `MelonPreferences`, export per-mod logs, and check for NeoUMM updates in English, 한국어, or 简体中文.

**Hot reload (experimental, off by default).** Enable it in the overlay settings to watch UMM mod folders.
NeoUMM checks `Info.json` and the actual entry DLL (including `--umm-<id>-assembly-path`) every two seconds.
It waits for two matching scans. Hashing large DLLs can take time on the game thread.
Changes to other files, dynamically loaded dependencies and replacements between scans can go unnoticed.
Save settings before replacing a folder. Restart the game if a library is still in use, a binding is ambiguous,
or a mod cannot undo its changes. Assemblies stay in memory. IL2CPP cannot remove mod components.

<details>
<summary><strong>Screenshots</strong> — Setup, Explore, in-game overlay, profiles, history and settings</summary>

<br />

| Game selection | Migration preview |
| :---: | :---: |
| <img src="site/assets/screen-wizard-en.webp" alt="Game selection" width="430" /> | <img src="site/assets/screen-preview-en.webp" alt="Migration preview" width="430" /> |
| **Explore** | **In-game overlay** |
| <img src="site/assets/screen-explore-en.webp" alt="Explore in the installer" width="430" /> | <img src="site/assets/screen-ingame-explore.webp" alt="Explore in the game" width="430" /> |
| **Profiles** | **History** |
| <img src="site/assets/screen-profiles-en.webp" alt="Profiles" width="430" /> | <img src="site/assets/screen-history-en.webp" alt="Change history" width="430" /> |

<img src="site/assets/screen-settings-en.webp" alt="Settings" width="880" />

</details>

---

## Download

| Platform | Package | Direct Download | Notes |
| :--- | :--- | :--- | :--- |
| **Windows x64** | NSIS Setup (per-user) | [`NeoUMM-Setup-windows-x64.exe`](https://github.com/modlist-org/NeoUMM/releases/latest/download/NeoUMM-Setup-windows-x64.exe) | Installs to `%LOCALAPPDATA%\NeoUMM` (no admin prompt, self-updates in place). Supports `/S` silent install. |
| **Linux x64** | AppImage | [`NeoUMM-linux-x64.AppImage`](https://github.com/modlist-org/NeoUMM/releases/latest/download/NeoUMM-linux-x64.AppImage) | Built for **glibc ≥ 2.28**. Self-updates in place via `$APPIMAGE`. |
| **macOS Apple Silicon** | Disk Image (`arm64`) | [`NeoUMM-macos-arm64.dmg`](https://github.com/modlist-org/NeoUMM/releases/latest/download/NeoUMM-macos-arm64.dmg) | Drag `NeoUMM.app` to `Applications`. Native `arm64` + `InternalCall` patching. |
| **macOS Intel** | Disk Image (`x64`) | [`NeoUMM-macos-x64.dmg`](https://github.com/modlist-org/NeoUMM/releases/latest/download/NeoUMM-macos-x64.dmg) | Drag `NeoUMM.app` to `Applications`. |

> [!TIP]
> **Steam on Linux:** set the game's Launch Options to:
> ```sh
> ./run.sh %command%
> ```
> **Steam on macOS:** Steam does not resolve relative paths in Launch Options — use the quoted full path (shown in the installer):
> ```sh
> "/path/to/game/run.sh" %command%
> ```
> On **Windows**, nothing extra is needed — UnityDoorstop loads automatically (32-bit Mono games use x86 `winhttp.dll`).

> [!NOTE]
> Bare self-update binaries (`neoumm-installer-<platform>` and CLI `neoumm-<platform>`) are also published on [GitHub Releases](https://github.com/modlist-org/NeoUMM/releases/latest). Every self-update verifies GitHub's `sha256` asset digest before replacing binaries.

---

## Compatibility

| Mod Ecosystem | Mono | IL2CPP | In-Game UI | Notes |
| :--- | :---: | :---: | :---: | :--- |
| **Unity Mod Manager** (`Info.json`) | ✅ | ✅ | ✅ Full (`OnGUI`) | Drop-in compatible (`UnityModManagerNet` API + Harmony / HarmonyX) |
| **MelonLoader** | ✅ | ✅ | ✅ `MelonPreferences` editor | Loads from `Mods/<ModName>/`; reads/writes `UserData/MelonPreferences.cfg` |
| **BepInEx 5** | ✅ | — | 📋 Listed + log export | Loads from `Mods/<ModName>/` (including companion libraries) |
| **BepInEx 6 (IL2CPP)** | — | ✅ | 📋 Listed + log export | CoreCLR (.NET 6) + `Cpp2IL` + `Il2CppInterop` |

> [!IMPORTANT]
> **One folder per mod (`Mods/<ModName>/`):** NeoUMM loads UMM, MelonLoader, and BepInEx mods — along with their companion DLLs and native libraries — from each mod's own subfolder under `Mods/` (for example `Mods/Overlayer/Overlayer.dll`). Loose DLLs placed directly in `Mods/`, `Plugins/`, `UserLibs/`, or `BepInEx/plugins/` are intentionally skipped and logged. The [installer](installer/) migrates existing layouts automatically. Unity native plugins remain in `<game>_Data/Plugins/`.

---

## Architecture

```mermaid
flowchart LR
    subgraph Mods["Mod Ecosystems"]
        UMM["UMM Mods"]
        ML["MelonLoader Mods"]
        BEP["BepInEx 5 / 6"]
    end

    subgraph Sources["Providers & Modules"]
        MLORG["modlist.org · TUF · Custom JSON"]
    end

    subgraph Core["NeoUMM Runtime (26.x)"]
        DS["UnityDoorstop"]
        RT["Mono (.NET 3.5) / IL2CPP (.NET 6 + Il2CppInterop)"]
        HARM["Harmony + HarmonyX IL Manipulators"]
    end

    subgraph Features["User Experience"]
        UI["In-Game Overlay (Ctrl+F10)<br/>Mods · MelonPreferences · Explore · Logs"]
        INST["Desktop Installer & CLI<br/>50-Step Journal · Profiles · Auto-Update"]
    end

    UMM & ML & BEP --> DS --> RT --> HARM --> UI
    MLORG --> INST --> Core
```

> [!NOTE]
> **No `Config.xml` & Year-Based Versioning**
> - Mods initialize in every Unity game when Unity first invokes `SceneManager.Internal_ActiveSceneChanged` (falling back to `Display.RecreateDisplayList`).
> - Versions follow `YY.minor.patch` (`26.x` = 2026), which is always newer than upstream UMM `0.x` so `ManagerVersion` checks pass and stock UMM never offers to downgrade. Mods can detect NeoUMM via `UnityModManager.version.Major >= 26`.

---

## Installer & CLI

The [NeoUMM Installer](installer/) (`neoumm-installer` GUI & `neoumm` CLI) handles installation, safe migration, mod discovery, profiles, and updates across Steam libraries or any Unity game directory.

<details>
<summary><strong>CLI Quick Reference</strong></summary>

```sh
neoumm detect                                # Find games & sync modules
neoumm migrate [--yes]                       # Preview (or apply) migration to NeoUMM
neoumm search [query] [--provider tuf]       # Search mods across enabled providers
neoumm install <slug|file> [--branch <name>] # Install from provider or local zip/DLL
neoumm list | enable <mod> | disable <mod> | uninstall <mod>
neoumm update [--all]                        # Check & queue mod updates
neoumm profile save|use|list|delete <name>   # Switch mod + settings profiles
neoumm history | revert <id>                 # Undo journaled changes (up to 50 steps)
neoumm launch [--vanilla]                    # Launch modded or vanilla
neoumm self-update                           # Update NeoUMM binaries with SHA-256 verification
```

See [`installer/README.md`](installer/README.md) for full CLI documentation, journaling details, and custom JSON provider modules.

</details>

<details>
<summary><strong>Localization (<code>lang/</code>)</strong></summary>

Both the in-game window and the installer support **English**, **한국어**, and **简体中文**, following the system locale by default (changeable in **Settings → Language**).

All strings live in flat JSON files under [`lang/`](lang/):
- `lang/locales.json` — registered languages
- `lang/game/*.json` — in-game overlay messages
- `lang/installer/*.json` — desktop installer & CLI messages

Adding a new language only requires an entry in `lang/locales.json` and matching files in `lang/game/` and `lang/installer/`.

</details>

---

## Build from Source

<details>
<summary><strong>1. Runtime (<code>dist/</code>) — .NET SDK</strong></summary>

```sh
dotnet build UnityModManager/UnityModManager.csproj -c Release
```

Outputs the Mono (`net35`) and IL2CPP (`net6.0`) runtime layout into `dist/`.

Run tests:
```sh
dotnet test Il2CppBootstrap.Tests/Il2CppBootstrap.Tests.csproj -c Release
dotnet test BepInEx.Il2Cpp/BepInEx.Il2Cpp.Tests/BepInEx.Il2Cpp.Tests.csproj -c Release
dotnet test Il2CppRuntime.Tests/Il2CppRuntime.Tests.csproj -c Release
```

</details>

<details>
<summary><strong>2. Desktop Installer & CLI — Rust</strong></summary>

Build the runtime (`dist/`) first so `crates/payload` can embed it:

```sh
cd installer
cargo build --release          # target/release/neoumm-installer and target/release/neoumm
cargo test --workspace         # core, migration fixtures, UI scenes
```

Cross-build targets (with [zig](https://ziglang.org) + `cargo-zigbuild`):
```sh
# Windows x64 from Linux
cargo zigbuild --release --target x86_64-pc-windows-gnu -p neoumm-cli -p neoumm-app

# Linux x64 targeting glibc 2.28
RUSTFLAGS="-L native=$(pkg-config --variable=libdir xkbcommon) -C link-arg=-Wl,--allow-shlib-undefined" \
  cargo zigbuild --release --target x86_64-unknown-linux-gnu.2.28 -p neoumm-cli -p neoumm-app
```

</details>

<details>
<summary><strong>Libraries &amp; Credits</strong></summary>

- [Harmony](https://github.com/pardeike/Harmony) — runtime patching
- [MonoMod](https://github.com/MonoMod/MonoMod) & [Mono.Cecil](https://github.com/jbevain/cecil) — IL manipulation & assembly rewriting
- [UnityDoorstop](https://github.com/NeighTools/UnityDoorstop) — game bootstrapper
- [Cpp2IL](https://github.com/SamboyCoding/Cpp2IL) & [Il2CppInterop](https://github.com/BepInEx/Il2CppInterop) — IL2CPP support
- [dnlib](https://github.com/0xd4d/dnlib) & [TinyJson](https://github.com/zanders3/json)
- [Pretendard](https://github.com/orioncactus/pretendard) (OFL-1.1) & [Noto Sans SC](https://github.com/notofonts/noto-cjk) (OFL-1.1) — overlay fonts
- [Lucide](https://lucide.dev) (ISC) — icons

</details>

---

## License

NeoUMM is licensed under the **[GNU Affero General Public License v3.0](LICENSE)**, with a **[Mod / Plugin Linking Exception](NOTICE)** (AGPL-3.0 §7) allowing independent mods that use NeoUMM's public APIs to be distributed under any license.

NeoUMM is based on [Unity Mod Manager](https://github.com/newman55/unity-mod-manager) by newman55 (MIT License; see [NOTICE](NOTICE)). Bundled fonts (`Pretendard-OFL.txt`, `NotoSansSC-OFL.txt`) are licensed under SIL OFL 1.1 and icons (`Lucide-LICENSE.txt`) under ISC.
