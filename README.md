# NeoUMM
A faster, drop-in replacement for [Unity Mod Manager](https://github.com/newman55/unity-mod-manager). Existing UMM mods (`Info.json` + `UnityModManagerNet` API) work unchanged.

No per-game configuration: mods start right before the game's first `[RuntimeInitializeOnLoadMethod(BeforeSceneLoad)]` method, or with the first scene if the game has none.

### Install
Extract the release into the game folder (next to the game executable). Mods go into `Mods/<ModName>/`. That includes MelonLoader mods and BepInEx plugins: each goes in its own folder (`Mods/Overlayer/Overlayer.dll`); a DLL straight in `Mods/`, `Plugins/`, `UserLibs/` or `BepInEx/plugins/` isn't loaded, and the log says so; libraries go in the mod's folder too (including the native libraries a BepInEx hand install would put next to the game executable). The [installer](installer/) moves existing ones into folders; a Unity native plugin stays in `<game>_Data/Plugins/`, the only place Unity starts one from.

- **Windows**: nothing else to do. 32-bit games need the x86 `winhttp.dll` from [UnityDoorstop](https://github.com/NeighTools/UnityDoorstop).
- **Linux / macOS**: launch through `run.sh`. On Steam set the launch options to `./run.sh %command%`.
- **Apple Silicon**: games run natively (arm64), including Harmony `InternalCall` patching.
- **IL2CPP**: supported on Windows, Linux and macOS (x64 and arm64) via CoreCLR (.NET 6), `Cpp2IL` and `Il2CppInterop`. The [installer](installer/) detects IL2CPP games, configures Doorstop for `UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll` and caches the .NET 6 runtime; interop assemblies are generated into `NeoUMM/interop/` on first launch. UMM, MelonLoader and BepInEx 6 IL2CPP mods are supported.

HarmonyX IL manipulators (`[HarmonyILManipulator]`, MonoMod's `ILContext`) work too. They run after the transpilers and see only the original method's code, not the prefixes and postfixes.

The window and the installer are in English, Korean or Simplified Chinese, following the system language; Settings > Language changes it. Their text is the JSON in `lang/`: `locales.json` names the languages, and `lang/game/` (the window) and `lang/installer/` hold one flat file of key to message per language, English being the source. A new language is a line in `locales.json` and its two files.

There is no `Config.xml`: as with MelonLoader, mods start in every game when Unity first calls `SceneManager.Internal_ActiveSceneChanged` (else after `Display.RecreateDisplayList`).

Versions are year-based: 26.x is 2026. That is above every UMM 0.x, so a mod's `ManagerVersion` is always met, and UMM's own installer sees a newer manager and doesn't offer to replace it. A mod can tell NeoUMM from UMM by `UnityModManager.version.Major >= 26`.

### Build
`dotnet build UnityModManager -c Release` writes the release layout to `dist/`.

### Libraries used in the project.
- [Harmony](https://github.com/pardeike/Harmony)
- [MonoMod](https://github.com/MonoMod/MonoMod) and [Mono.Cecil](https://github.com/jbevain/cecil)
- [UnityDoorstop](https://github.com/NeighTools/UnityDoorstop)
- [dnlib](https://github.com/0xd4d/dnlib)
- [TinyJson](https://github.com/zanders3/json)
- [Pretendard](https://github.com/orioncactus/pretendard) (the window's font)
- [Noto Sans SC](https://github.com/notofonts/noto-cjk) (the window's font in Chinese)
- [Lucide](https://lucide.dev) (the window's icons)

### License
NeoUMM is licensed under the [GNU AGPL v3](LICENSE), with a mod/plugin linking exception: mods that use NeoUMM's public APIs can be under any license. It is based on Unity Mod Manager by newman55, used under the MIT license ([LICENSE-UMM](LICENSE-UMM)). The bundled Pretendard and Noto Sans SC fonts are under the SIL Open Font License 1.1 (`Pretendard-OFL.txt`, `NotoSansSC-OFL.txt`), and the bundled Lucide icons under the ISC license (`Lucide-LICENSE.txt`).
