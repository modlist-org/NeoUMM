using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MelonLoader.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: InternalsVisibleTo("UnityModManager")]

namespace MelonLoader
{
    // NeoUMM's stand-in for MelonLoader's core and Mono support module: it finds melons, runs MelonLoader's
    // start sequence, and drives the per-frame and scene events from a hidden GameObject.
    internal static class Host
    {
        internal static string BaseDirectory;
        internal static string GameRootDirectory;
        // kind: 0 message, 1 warning, 2 error; section: the melon's name or null.
        internal static Action<int, string, string> Sink;
        internal static HostComponent component;

        static readonly List<string> searchDirectories = new List<string>();
        static List<string> modFolders = new List<string>();

        internal static void Log(int kind, string section, string text)
        {
            if (Sink != null)
                Sink(kind, section, text);
            else
                Console.WriteLine($"[{section ?? "MelonLoader"}] {text}");
        }

        /// <summary>Folders MelonLoader would load melons from: the folder and its subfolders with a manifest.json.</summary>
        internal static List<string> Folders(string root)
        {
            var result = new List<string>();
            if (!Directory.Exists(root))
                return result;
            result.Add(root);
            // shortcut: a subfolder loads as its parent's kind; MelonLoader also reroutes subfolders named UserLibs/Plugins/Mods.
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith("~") || name.StartsWith(".") || name == "Broken" || name == "Retired" || name == "Disabled")
                    continue;
                if (File.Exists(Path.Combine(dir, "manifest.json")))
                    result.AddRange(Folders(dir));
            }
            return result;
        }

        /// <summary>
        /// Folders NeoUMM loads MelonLoader mods from: each mod has its own folder in Mods/ (one without Info.json, which
        /// is a UMM mod), with its subfolders that have a manifest.json. DLLs straight in Mods/ aren't loaded: the
        /// NeoUMM installer moves them into folders.
        /// </summary>
        internal static List<string> ModFolders(string root)
        {
            var result = new List<string>();
            if (!Directory.Exists(root))
                return result;
            foreach (var dll in Directory.GetFiles(root, "*.dll"))
                MelonLogger.Warning($"Mods/{Path.GetFileName(dll)} is not loaded: NeoUMM loads MelonLoader mods from their own folder. Move it to Mods/{Path.GetFileNameWithoutExtension(dll)}/ (the NeoUMM installer does this).");
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith("~") || name.StartsWith(".") || name == "Broken" || name == "Retired" || name == "Disabled" || IsUmmFolder(dir) || IsBepInExFolder(dir))
                    continue;
                result.AddRange(Folders(dir));
            }
            return result;
        }

        /// <summary>
        /// The folder in Mods/ of the MelonLoader mod that called into MelonLoader (the first frame outside it), or null
        /// when the caller isn't one. Mods unpack their libraries to UserLibsDirectory; under NeoUMM that is their folder.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static string CallerFolder()
        {
            if (BaseDirectory == null)
                return null;
            var ours = typeof(Host).Assembly;
            foreach (var frame in new System.Diagnostics.StackTrace(1, false).GetFrames() ?? new System.Diagnostics.StackFrame[0])
            {
                var assembly = frame.GetMethod()?.DeclaringType?.Assembly;
                if (assembly == null || assembly == ours)
                    continue;
                string location;
                try { location = assembly.Location; } catch (Exception) { return null; }
                if (string.IsNullOrEmpty(location))
                    return null;
                var mods = Path.GetFullPath(MelonEnvironment.ModsDirectory) + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(location);
                if (!full.StartsWith(mods, StringComparison.OrdinalIgnoreCase))
                    return null;
                var rest = full.Substring(mods.Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return rest.Length > 1 ? Path.Combine(MelonEnvironment.ModsDirectory, rest[0]) : null;
            }
            return null;
        }

        /// <summary>A BepInEx plugin's folder (a DLL in it names BepInPlugin): NeoUMM's BepInEx loads it.</summary>
        internal static bool IsBepInExFolder(string dir)
        {
            var marker = System.Text.Encoding.ASCII.GetBytes("BepInPlugin\0");
            return Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Any(f =>
            {
                var data = File.ReadAllBytes(f);
                for (var i = 0; i + marker.Length <= data.Length; i++)
                {
                    var j = 0;
                    while (j < marker.Length && data[i + j] == marker[j])
                        j++;
                    if (j == marker.Length)
                        return true;
                }
                return false;
            });
        }

        /// <summary>A UMM mod's folder: it has an Info.json, on or off.</summary>
        internal static bool IsUmmFolder(string dir)
            => Directory.GetFiles(dir).Any(f => { var n = Path.GetFileName(f).ToLowerInvariant(); return n == "info.json" || n == "info.json.disabled"; });

        /// <summary>MelonLoader's startup up to the plugins' OnApplicationEarlyStart. Runs before the UMM mods load.</summary>
        internal static void StartPlugins(string baseDirectory, string gameRootDirectory, Action<int, string, string> sink)
        {
            BaseDirectory = baseDirectory;
            GameRootDirectory = gameRootDirectory;
            Sink = sink;
            MelonLogger.Msg($"MelonLoader API {Properties.BuildInfo.Version} for NeoUMM. Base directory: {BaseDirectory}");

            // Everything a MelonLoader mod brings (plugins, mods, libraries) is in its own folder in Mods/.
            foreach (var old in new[] { MelonEnvironment.PluginsDirectory, MelonEnvironment.UserLibsDirectory })
                if (Directory.Exists(old) && Directory.GetFiles(old, "*.dll", SearchOption.AllDirectories).Length > 0)
                    MelonLogger.Warning($"{Path.GetFileName(old)}/ is not loaded: NeoUMM loads MelonLoader plugins, mods and their libraries from the mod's own folder in Mods/ (the NeoUMM installer moves them there).");
            var mods = ModFolders(MelonEnvironment.ModsDirectory);
            modFolders = mods;
            searchDirectories.AddRange(mods);
            // Where an installed MelonLoader keeps the libraries mods use (Mono.Cecil, Newtonsoft.Json, Tomlet, MonoMod).
            searchDirectories.Add(MelonEnvironment.OurRuntimeDirectory);
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;

            MelonPreferences.Load();
            MelonBase.RegisterSorted(LoadMelons<MelonPlugin>(mods));
            MelonEvents.MelonHarmonyEarlyInit.Invoke();
            MelonEvents.OnPreInitialization.Invoke();
            MelonEvents.OnApplicationEarlyStart.Invoke();
        }

        /// <summary>The rest of MelonLoader's startup: mods, Harmony patches, OnApplicationStart. Runs after the UMM mods load.</summary>
        internal static void StartMods()
        {
            MelonEvents.OnPreModsLoaded.Invoke();
            MelonBase.RegisterSorted(LoadMelons<MelonMod>(modFolders));
            MelonEvents.OnPreSupportModule.Invoke();
            HostComponent.Create();
            SceneManager.sceneLoaded += (scene, mode) => HostComponent.SceneLoaded(scene);
            SceneManager.sceneUnloaded += scene => MelonEvents.OnSceneWasUnloaded.Invoke(scene.buildIndex, scene.name);
            // MelonLoader starts before the first scene; here it may have loaded already.
            var active = SceneManager.GetActiveScene();
            if (active.isLoaded)
                HostComponent.SceneLoaded(active);
            MelonEvents.MelonHarmonyInit.Invoke();
            MelonEvents.OnApplicationStart.Invoke();
            MelonLogger.Msg($"{MelonTypeBase<MelonPlugin>.RegisteredMelons.Count} plugin(s), {MelonTypeBase<MelonMod>.RegisteredMelons.Count} mod(s) loaded.");
        }

        static List<T> LoadMelons<T>(List<string> directories) where T : MelonBase
        {
            // Like MelonLoader, the newest version of each assembly name wins.
            var found = new Dictionary<string, KeyValuePair<Version, string>>();
            foreach (var file in directories.SelectMany(dir => Directory.GetFiles(dir, "*.dll")).Distinct())
            {
                AssemblyName name;
                try
                {
                    name = AssemblyName.GetAssemblyName(file);
                }
                catch (Exception)
                {
                    continue; // Not a managed assembly.
                }
                if (name.Name == "UMMBridge")
                {
                    MelonLogger.Msg($"Skipped {file}: it loads UnityModManager, which NeoUMM already is.");
                    continue;
                }
                if (!found.TryGetValue(name.Name, out var seen) || seen.Key < name.Version)
                    found[name.Name] = new KeyValuePair<Version, string>(name.Version, file);
            }

            var melons = new List<T>();
            foreach (var path in found.Values.Select(x => x.Value))
            {
                Assembly assembly;
                try
                {
                    assembly = Assembly.LoadFrom(path);
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"Failed to load Melon Assembly from '{path}':\n{ex}");
                    continue;
                }
                // Plugins and mods share the folders: each pass loads only its kind.
                var info = (MelonInfoAttribute)Attribute.GetCustomAttribute(assembly, typeof(MelonInfoAttribute), false);
                if (info == null || !typeof(T).IsAssignableFrom(info.SystemType))
                    continue;
                var melonAssembly = MelonAssembly.LoadMelonAssembly(path, assembly, false);
                melonAssembly.LoadMelons();
                foreach (var melon in melonAssembly.LoadedMelons)
                {
                    if (melon is T typed)
                        melons.Add(typed);
                    else
                        MelonLogger.Warning($"Failed to load Melon '{melon.Info.Name}' from '{path}': it is a {melon.MelonTypeName}, so it belongs in the {(melon is MelonPlugin ? "Plugins" : "Mods")} folder.");
                }
            }
            return melons;
        }

        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (name == "MelonLoader")
                return typeof(Host).Assembly;
            foreach (var dir in searchDirectories)
            {
                var path = Path.Combine(dir, name + ".dll");
                if (!File.Exists(path))
                    continue;
                try
                {
                    return Assembly.LoadFrom(path);
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"Failed to load '{path}': {ex.Message}");
                }
            }
            return null;
        }
    }

    internal sealed class HostComponent : MonoBehaviour
    {
        sealed class SceneInit
        {
            public int buildIndex;
            public string name;
            public bool seenOneUpdate;
        }

        static readonly List<SceneInit> scenesToInit = new List<SceneInit>();
        bool quitting;

        internal static void Create()
        {
            if (Host.component != null)
                return;
            var obj = new GameObject("MelonLoader");
            DontDestroyOnLoad(obj);
            obj.hideFlags = HideFlags.DontSave;
            Host.component = obj.AddComponent<HostComponent>();
        }

        // OnSceneWasInitialized follows one Update after the load, as in MelonLoader.
        internal static void SceneLoaded(Scene scene)
        {
            MelonEvents.OnSceneWasLoaded.Invoke(scene.buildIndex, scene.name);
            scenesToInit.Add(new SceneInit { buildIndex = scene.buildIndex, name = scene.name });
        }

        void Awake()
        {
            foreach (var routine in MelonCoroutines.queue)
                StartCoroutine(routine);
            MelonCoroutines.queue.Clear();
        }

        void Start() => MelonEvents.OnApplicationLateStart.Invoke();

        void Update()
        {
            quitting = false;
            if (scenesToInit.Count > 0)
            {
                foreach (var scene in scenesToInit.ToArray())
                {
                    if (!scene.seenOneUpdate)
                    {
                        scene.seenOneUpdate = true;
                        continue;
                    }
                    scenesToInit.Remove(scene);
                    MelonEvents.OnSceneWasInitialized.Invoke(scene.buildIndex, scene.name);
                }
            }
            MelonEvents.OnUpdate.Invoke();
        }

        void FixedUpdate() => MelonEvents.OnFixedUpdate.Invoke();

        void LateUpdate() => MelonEvents.OnLateUpdate.Invoke();

        void OnGUI() => MelonEvents.OnGUI.Invoke();

        void OnApplicationQuit()
        {
            quitting = true;
            MelonEvents.OnApplicationQuit.Invoke();
        }

        void OnDestroy()
        {
            if (Host.component != this)
                return;
            Host.component = null;
            if (!quitting)
            {
                // Something destroyed it; melons still need their events.
                Create();
                return;
            }
            MelonEvents.OnApplicationDefiniteQuit.Invoke();
            MelonPreferences.Save();
        }
    }
}
