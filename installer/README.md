# NeoUMM Installer

Installs NeoUMM into a game and manages its mods; it replaces the modlist.org app. It moves an existing Unity Mod Manager, MelonLoader, MelonLoader + UMMBridge or BepInEx setup over to NeoUMM, after a preview and your consent. The last 50 changes can be undone.

- `crates/core`: the game-neutral core. Everything that changes a game folder lives here: the journal, migration, installs, providers and modules.
- `crates/games`: the game module, one for every Unity game: finding it, the loader files it needs and the migration rules are read from the folder. The games modlist.org lists (A Dance of Fire and Ice, Rhythm Doctor, Dancing Line) are supported officially: they are listed first, marked "공식 지원" (Officially supported), and go by modlist.org's id. Any other game's id is its executable's name in lowercase letters and digits (`Hollow Knight` → `hollowknight`). The start screen lists every officially supported game in the Steam libraries and every other Mono one; any Unity folder can also be opened by path.
- `crates/payload`: the NeoUMM runtime (`../dist`), embedded at build time. Build NeoUMM first with `dotnet build UnityModManager/UnityModManager.csproj -c Release`.
- `crates/cli`: `neoumm`, the command line. The app and the command line reach every game through its `module()`.
- `crates/app`: `neoumm-installer`, the window (rune).

### Build
Both debug and release installers embed the runtime from `dist/`. After changing the in-game UI, rebuild the runtime in Release first. For local testing, use `cargo run -p neoumm-app` instead of `cargo build --release` below.

```sh
dotnet build ../UnityModManager/UnityModManager.csproj -c Release
cargo build --release              # target/release/neoumm-installer and target/release/neoumm
cargo test                         # core, migration fixtures, UI scenes
```
On Linux, rune needs `libxkbcommon` and `libwayland` at build time.

Windows from Linux, with [zig](https://ziglang.org) and `cargo install cargo-zigbuild` (zig compiles ring's C and links):
```sh
cargo zigbuild --release --target x86_64-pc-windows-gnu -p neoumm-cli -p neoumm-app
```
Under Wine, the app turns d3d12 off for itself (`HKCU\Software\Wine\AppDefaults\neoumm-installer.exe\DllOverrides`) and starts again: rune's DX12 swapchain needs DirectComposition, which Wine lacks, and Vulkan works. If the window can't open anyway, an error box says so. The Windows build doesn't use sysinfo (its winapi import libraries don't link with zig); it lists processes with ToolHelp.

macOS from Linux: `cargo check --target aarch64-apple-darwin` (or `x86_64-apple-darwin`) works with zig as ring's C compiler (`CC_aarch64_apple_darwin` set to cargo-zigbuild's `zigcc-aarch64-apple-darwin-*.sh` wrapper). Linking needs the macOS SDK (`SDKROOT`, for IOKit and CoreFoundation), so Mac binaries are built on a Mac, where they also need signing and notarization.

### How changes are kept safe
- Each change to a game folder is a transaction under `<game>/NeoUMM/journal/`. The installer writes each step down before it makes it.
- A deleted or replaced file is moved into the journal, so nothing is lost. The journal keeps them for the last 50 changes; an older change stays in the history but can't be reverted.
- One change runs at a time in a game folder: the app, the CLI and the game's copy of it wait for each other (`<game>/NeoUMM/lock`).
- A transaction left half done by a crash is rolled back on the next start.
- Reverting a transaction also reverts every transaction after it.
- Settings that mods changed since are kept. Files that differ from what the installer wrote go to the journal's `conflicts/` folder, not the bin.
- While the game runs, changes wait in `<game>/NeoUMM/pending.json`, and are applied when it closes or by `neoumm apply-pending`.
- `<game>/NeoUMM/state.lock` lists what the installer put there: version, source and the sha256 of every download.

### MelonLoader mods
NeoUMM loads a MelonLoader mod (its plugins, mods and libraries) only from its own folder in `Mods/`; it doesn't load `Plugins/` or `UserLibs/`. A mod that asks MelonLoader for `UserLibsDirectory` gets its folder, so libraries it unpacks at runtime land there too. The installer puts each mod's files in `Mods/<mod name>/`. A migration moves existing ones there:
- the files the modlist.org app recorded for a mod (`modlist_installed.json`) go to that mod's folder;
- any other loose DLL in `Mods/` or `Plugins/` gets a folder named after it;
- a file in `UserLibs/` or `Plugins/` goes to the mod whose DLL names it (the file name, a `DllImport`, an assembly reference);
- what no installed mod uses goes into the journal with `UserLibs/` and `Plugins/` (revert puts it back).

### Manual install
A mod file on this computer (a zip or a DLL) installs like a download: "직접 설치" (Install from file) in Mods opens the system's file dialog, and a file dropped on the window installs too; on the CLI, `neoumm install <file>`. A UMM mod is named by its `Info.json`, a MelonLoader mod by the file. It is recorded as from `local`, so update checks skip it; installing the same mod again replaces it. Like every change, it is journaled and can be reverted.

### Providers and modules
Providers are data: a format and an address. The base module is built in and holds modlist.org, for every game: a game it lists gets that game's mods and the ones for every game, any other game only the latter. TUF is built in too (`modules/tuf.json`, for ADOFAI): it can't be removed, only its provider turned off. Other modules come from `modules/index.json`; each names the games it is for and is downloaded only when one of them is installed. A newer index version of a built-in module is downloaded the same way.

A game that isn't officially supported gets its own mods from a module that names it in `games`: add one in Settings > Advanced settings > Modules > "모듈 추가" (Add a module), from a JSON file or an `https://` address, or with `neoumm modules load <file|url>`. A JSON file put into `<app data>/neoumm-installer/modules/` by hand works too.

A module can't run code. A new format is a JSON mapping of the site's API; see the TUF module. Lists come a page at a time (the app's Explore shows them as numbered pages; a module's `total` field numbers them); `{query}` in a format's list URL makes the site search, otherwise each page is filtered here. modlist.org searches on its side. Downloads must be HTTPS, redirects included, and each one's sha256 is recorded.

When the index can't be reached (offline, or before it is published), the copy built into the installer is used; modules are still checked against its sha256. `NEOUMM_MODULE_INDEX` overrides the index address (`file://…` works for a local copy), and `NEOUMM_INSTALLER_HOME` moves the app data folder.

### Updates
On start, the installer checks the newest [GitHub release](https://github.com/modlist-org/NeoUMM/releases). If it is newer, the installer downloads it, checks each file's sha256, and replaces itself and the `neoumm` beside it. The new version runs from the next start. When a game is read, an older NeoUMM in that game is updated to the installer's version; if the game is running, the update waits until it closes. In the game, NeoUMM shows that a newer release is out and points to the installer. `neoumm release` shows the newest release, and `neoumm self-update` installs it.

A release is tagged `v<version>` (`v26.1.10`). Its assets are the installable packages (`NeoUMM-Setup-windows-x64.exe`, `NeoUMM-linux-x64.AppImage`, `NeoUMM-macos-arm64.dmg`, `NeoUMM-macos-x64.dmg`) alongside the bare self-update binaries `neoumm-installer-<platform>` and `neoumm-<platform>` (with `.exe` on Windows); the platforms are `linux-x64`, `windows-x64`, `macos-arm64` and `macos-x64`. `NEOUMM_RELEASES` overrides the release address (`file://…` works).

### CLI
```sh
neoumm detect                      # find the game; get its modules
neoumm migrate                     # preview; `--yes` does it
neoumm search [query] [--provider tuf]
neoumm install <slug> [--branch <name>]  # dependencies first; follows that branch
neoumm branch [<slug> [<name>]]    # an installed mod's branches; with a name, switch to it
neoumm list | enable <mod> | disable <mod> | uninstall <mod>
neoumm update [--all]
neoumm profile save|use|list|delete <name>
neoumm history | revert <id>
neoumm check                       # did mods load, is the launch option set
neoumm launch [--vanilla]
neoumm modules list|available|sync|install|remove
neoumm providers list|add|enable|disable|remove
neoumm import-flutter              # the modlist.org app's game folder (never its login)
```

### Headless screens
```sh
neoumm-installer --snap out.png --scene mods --theme dark
```
Scenes: `wizard`, `preview`, `done`, `mods`, `library`, `explore`, `profiles`, `apply`, `history`, `settings`, `english`, `chinese`.
