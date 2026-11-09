# NeoUMM Installer

Installs NeoUMM into a game and manages its mods; it replaces the modlist.org app. It moves an existing Unity Mod Manager, MelonLoader, MelonLoader + UMMBridge or BepInEx setup over to NeoUMM, after a preview and your consent. Every change can be undone.

- `crates/core`: the game-neutral core. Everything that changes a game folder lives here: the journal, migration, installs, providers and modules.
- `crates/adofai`: the A Dance of Fire and Ice module: finding the game, the loader files it needs, and the migration rules.
- `crates/payload`: the NeoUMM runtime (`../dist`), embedded at build time. Build NeoUMM first with `dotnet build UnityModManager/UnityModManager.csproj -c Release`.
- `crates/cli`: `neoumm`, the command line.
- `crates/app`: `neoumm-installer`, the window (rune).

### Build
```sh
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
- A deleted or replaced file is moved into the journal, so nothing is lost.
- A transaction left half done by a crash is rolled back on the next start.
- Reverting a transaction also reverts every transaction after it.
- Settings that mods changed since are kept. Files that differ from what the installer wrote go to the journal's `conflicts/` folder, not the bin.
- While the game runs, changes wait in `<game>/NeoUMM/pending.json`, and are applied when it closes or by `neoumm apply-pending`.
- `<game>/NeoUMM/state.lock` lists what the installer put there: version, source and the sha256 of every download.

### MelonLoader mods
NeoUMM loads MelonLoader mods only from their own folder in `Mods/`. The installer puts each one in `Mods/<mod name>/`. A migration moves loose ones there: the files the modlist.org app recorded for a mod (`modlist_installed.json`) go together, and every other DLL gets a folder named after it. `Plugins/`, `UserLibs/` and `UserData/` stay as they are.

### Providers and modules
Providers are data: a format and an address. The base module is built in and holds modlist.org. Other modules come from `modules/index.json`; each names the games it is for and is downloaded only when one of them is installed. TUF (`modules/tuf.json`) is for ADOFAI.

A module can't run code. A new format is a JSON mapping of the site's API; see the TUF module. Mods from a provider that isn't verified are marked "검증되지 않은 출처". Downloads must be HTTPS, redirects included.

When the index can't be reached (offline, or before it is published), the copy built into the installer is used; modules are still checked against its sha256. `NEOUMM_MODULE_INDEX` overrides the index address (`file://…` works for a local copy), and `NEOUMM_INSTALLER_HOME` moves the app data folder.

### CLI
```sh
neoumm detect                      # find the game; get its modules
neoumm migrate                     # preview; `--yes` does it
neoumm search [query] [--provider tuf]
neoumm install <slug> [--beta]     # dependencies first
neoumm list | enable <mod> | disable <mod> | uninstall <mod>
neoumm update [--all]
neoumm profile save|use|list|delete <name>
neoumm history | revert <id>
neoumm check                       # did mods load, is the launch option set
neoumm launch [--vanilla]
neoumm modules list|available|sync|install|remove
neoumm providers list|add|enable|disable|remove
neoumm import-flutter              # the modlist.org app's game folder and language (never its login)
```

### Headless screens
```sh
neoumm-installer --snap out.png --scene mods --theme dark
```
Scenes: `wizard`, `preview`, `done`, `mods`, `explore`, `profiles`, `settings`, `english`.
