using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MelonLoader.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;
#if IL2CPP
using System.Runtime.Loader;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using UnityEngine.Events;
#endif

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

        static readonly Dictionary<string, string> dllIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
#if IL2CPP
        static readonly Dictionary<string, string> managedDllIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
#endif
        static List<string> modFolders = new List<string>();
        static List<CandidateMelon> discoveredMelons;
        internal static string ModsDirectory;

        sealed class CandidateMelon
        {
            public string Path;
            public Assembly Assembly;
            public Type SystemType;
        }

        static readonly byte[] melonInfoMarker = System.Text.Encoding.ASCII.GetBytes("MelonInfoAttribute");
        // BepInEx plugins' folders in Mods/, found by NeoUMM (NeoUMM's BepInEx loads them).
        static ICollection<string> bepInExFolders = new string[0];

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
                if (name.StartsWith("~") || name.StartsWith(".") || name == "Broken" || name == "Retired" || name == "Disabled" || IsUmmFolder(dir) || bepInExFolders.Contains(dir))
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
                var mods = Path.GetFullPath(MelonEnvironment.ModsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(location);
                if (!full.StartsWith(mods, StringComparison.OrdinalIgnoreCase))
                    return null;
                var rest = full.Substring(mods.Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return rest.Length > 1 ? Path.Combine(MelonEnvironment.ModsDirectory, rest[0]) : null;
            }
            return null;
        }

        const string OldSuffix = ".neoumm-old";

        /// <summary>
        /// A mod that updates itself the MelonLoader way (Overlayer) writes Mods/&lt;its&gt;.dll and its libraries to
        /// UserLibs/, where NeoUMM doesn't load them, and the installer would offer to migrate them. They are moved into
        /// the mod's folder: a file straight in Mods/ named like a file of exactly one MelonLoader mod folder, when its
        /// version isn't older, with the UserLibs/ files written at the same time (one update, one zip's times). Runs at
        /// start, before the melons load, and at quit.
        /// </summary>
        internal static void AdoptUpdates()
        {
            try
            {
                if (ModsDirectory == null || !Directory.Exists(ModsDirectory))
                    return;
                var libs = Path.Combine(BaseDirectory, "UserLibs");
                var folders = Directory.GetDirectories(ModsDirectory).Where(d => !IsUmmFolder(d) && !bepInExFolders.Contains(d)).ToList();
                foreach (var folder in folders)
                    foreach (var old in Directory.GetFiles(folder, "*" + OldSuffix))
                        try { File.Delete(old); } catch (Exception) { }
                foreach (var file in Directory.GetFiles(ModsDirectory, "*.dll"))
                {
                    var name = Path.GetFileName(file);
                    var owners = folders.Where(d => File.Exists(Path.Combine(d, name))).ToList();
                    if (owners.Count != 1 || !NotOlder(file, Path.Combine(owners[0], name)))
                        continue;
                    var stamp = File.GetLastWriteTimeUtc(file);
                    MoveInto(file, owners[0]);
                    var moved = 1;
                    if (Directory.Exists(libs))
                        foreach (var lib in Directory.GetFiles(libs).Where(l => File.GetLastWriteTimeUtc(l) == stamp))
                        {
                            MoveInto(lib, owners[0]);
                            moved++;
                        }
                    if (Directory.Exists(libs) && Directory.GetFileSystemEntries(libs).Length == 0)
                        Directory.Delete(libs);
                    MelonLogger.Msg($"Moved an update of {name} ({moved} file(s)) into Mods/{Path.GetFileName(owners[0])}/, where NeoUMM loads it.");
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("Could not move a mod's own update into its folder: " + e.Message);
            }
        }

        static bool NotOlder(string file, string current)
        {
            try
            {
                return AssemblyName.GetAssemblyName(file).Version >= AssemblyName.GetAssemblyName(current).Version;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static void MoveInto(string file, string folder)
        {
            var to = Path.Combine(folder, Path.GetFileName(file));
            if (File.Exists(to))
            {
                // A loaded assembly can be renamed but not deleted on Windows: such an old copy goes at the next start.
                var old = to + OldSuffix;
                if (File.Exists(old))
                    File.Delete(old);
                File.Move(to, old);
                try { File.Delete(old); } catch (Exception) { }
            }
            File.Move(file, to);
        }

        /// <summary>A UMM mod's folder: it has an Info.json, on or off.</summary>
        internal static bool IsUmmFolder(string dir)
            => Directory.GetFiles(dir).Any(f => { var n = Path.GetFileName(f).ToLowerInvariant(); return n == "info.json" || n == "info.json.disabled"; });

        /// <summary>MelonLoader's startup up to the plugins' OnApplicationEarlyStart. Runs before the UMM mods load.</summary>
        internal static void StartPlugins(string baseDirectory, string gameRootDirectory, string modsDirectory, ICollection<string> bepInExModFolders, Action<int, string, string> sink)
        {
            BaseDirectory = baseDirectory;
            GameRootDirectory = gameRootDirectory;
            ModsDirectory = modsDirectory;
            bepInExFolders = bepInExModFolders;
            Sink = sink;
            MelonLogger.Msg($"MelonLoader API {Properties.BuildInfo.Version} for NeoUMM. Base directory: {BaseDirectory}");
            AdoptUpdates();

            // Everything a MelonLoader mod brings (plugins, mods, libraries) is in its own folder in Mods/.
            foreach (var old in new[] { MelonEnvironment.PluginsDirectory, MelonEnvironment.UserLibsDirectory })
                if (Directory.Exists(old) && Directory.GetFiles(old, "*.dll", SearchOption.AllDirectories).Length > 0)
                    MelonLogger.Warning($"{Path.GetFileName(old)}/ is not loaded: NeoUMM loads MelonLoader plugins, mods and their libraries from the mod's own folder in Mods/ (the NeoUMM installer moves them there).");
            var mods = ModFolders(MelonEnvironment.ModsDirectory);
            modFolders = mods;
            discoveredMelons = null;
            dllIndex.Clear();
#if IL2CPP
            managedDllIndex.Clear();
#endif
            foreach (var dir in mods)
                IndexDirectory(dir, includeInManaged: true);
            // Where an installed MelonLoader keeps the libraries mods use (Mono.Cecil, Newtonsoft.Json, Tomlet, MonoMod).
            IndexDirectory(MelonEnvironment.OurRuntimeDirectory, includeInManaged: true);
#if IL2CPP
            IndexDirectory(MelonEnvironment.Il2CppAssembliesDirectory, includeInManaged: false);
            AssemblyLoadContext.Default.Resolving += ResolveContext;
#else
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
#endif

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
#if IL2CPP
            SceneManager.sceneLoaded += DelegateSupport.ConvertDelegate<UnityAction<Scene, LoadSceneMode>>(new Action<Scene, LoadSceneMode>((scene, mode) => HostComponent.SceneLoaded(scene)));
            SceneManager.sceneUnloaded += DelegateSupport.ConvertDelegate<UnityAction<Scene>>(new Action<Scene>(scene => MelonEvents.OnSceneWasUnloaded.Invoke(scene.buildIndex, scene.name)));
#else
            SceneManager.sceneLoaded += (scene, mode) => HostComponent.SceneLoaded(scene);
            SceneManager.sceneUnloaded += scene => MelonEvents.OnSceneWasUnloaded.Invoke(scene.buildIndex, scene.name);
#endif
            MelonEvents.MelonHarmonyInit.Invoke();
            MelonEvents.OnApplicationStart.Invoke();
            // MelonLoader starts before the first scene; here it may have loaded already. Told after OnApplicationStart,
            // which runs the mods' OnInitializeMelon: as in MelonLoader, a mod is set up before its first scene.
            var active = SceneManager.GetActiveScene();
            if (active.isLoaded)
                HostComponent.SceneLoaded(active);
            MelonLogger.Msg($"{MelonTypeBase<MelonPlugin>.RegisteredMelons.Count} plugin(s), {MelonTypeBase<MelonMod>.RegisteredMelons.Count} mod(s) loaded.");
        }

        static void IndexDirectory(string dir, bool includeInManaged)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;
            foreach (var file in Directory.GetFiles(dir, "*.dll"))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                if (!dllIndex.ContainsKey(key))
                    dllIndex[key] = file;
#if IL2CPP
                if (includeInManaged && !managedDllIndex.ContainsKey(key))
                    managedDllIndex[key] = file;
#endif
            }
        }

        static bool ContainsMelonInfoMarker(string path)
        {
            try
            {
                var marker = melonInfoMarker;
                var mLen = marker.Length;
                var first = marker[0];
                var buffer = new byte[65536];
                var carry = 0;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                while (true)
                {
                    var read = fs.Read(buffer, carry, buffer.Length - carry);
                    var total = carry + read;
                    if (total < mLen)
                        return false;
                    var limit = total - mLen;
                    for (var i = 0; i <= limit; i++)
                    {
                        if (buffer[i] != first)
                            continue;
                        var match = true;
                        for (var j = 1; j < mLen; j++)
                        {
                            if (buffer[i + j] != marker[j])
                            {
                                match = false;
                                break;
                            }
                        }
                        if (match)
                            return true;
                    }
                    if (read == 0)
                        return false;
                    carry = mLen - 1;
                    Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
                }
            }
            catch (Exception)
            {
                return true;
            }
        }

        static Assembly LoadAssembly(string path)
        {
#if IL2CPP
            return Assembly.LoadFrom(InteropNames.Prepare(path, MelonEnvironment.Il2CppAssembliesDirectory));
#else
            return Assembly.LoadFrom(path);
#endif
        }

        static List<CandidateMelon> DiscoverMelons(List<string> directories)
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

            var candidates = new List<CandidateMelon>();
            var melonDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonMelons = new List<string>();
            foreach (var path in found.Values.Select(x => x.Value))
            {
                if (!ContainsMelonInfoMarker(path))
                {
                    nonMelons.Add(path);
                    continue;
                }
                Assembly assembly;
                try
                {
                    assembly = LoadAssembly(path);
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"Failed to load Melon Assembly from '{path}':\n{ex}");
                    continue;
                }
                MelonInfoAttribute info;
                try
                {
                    info = (MelonInfoAttribute)Attribute.GetCustomAttribute(assembly, typeof(MelonInfoAttribute), false);
                }
                catch (Exception ex)
                {
                    // Reading the attributes loads what they reference: a library built for a newer .NET can miss one.
                    // Only that file is skipped.
                    MelonLogger.Warning($"Skipped '{path}': can't read its attributes ({ex.GetType().Name}: {ex.Message})");
                    continue;
                }
                if (info == null || info.SystemType == null)
                    continue;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    melonDirs.Add(dir);
                candidates.Add(new CandidateMelon { Path = path, Assembly = assembly, SystemType = info.SystemType });
            }
            // Library-only folders (UserLibs-only add-ons like Overlayer.Module.ADOFAI) have no [MelonInfo];
            // preload their assemblies into the AppDomain so mods discover them via GetAssemblies(), matching MelonLoader's UserLibs.
            var disabledDirs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in nonMelons)
            {
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir) || melonDirs.Contains(dir))
                    continue;
                if (!disabledDirs.TryGetValue(dir, out var hasDisabled))
                    disabledDirs[dir] = hasDisabled = Directory.GetFiles(dir, "*.dll.disabled").Length > 0;
                if (hasDisabled)
                    continue;
                try
                {
                    LoadAssembly(path);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"Failed to load library '{path}': {ex.Message}");
                }
            }
            return candidates;
        }

        static List<T> LoadMelons<T>(List<string> directories) where T : MelonBase
        {
            discoveredMelons ??= DiscoverMelons(directories);
            var melons = new List<T>();
            foreach (var candidate in discoveredMelons)
            {
                // Plugins and mods share the folders: each pass loads only its kind.
                if (!typeof(T).IsAssignableFrom(candidate.SystemType))
                    continue;
                var melonAssembly = MelonAssembly.LoadMelonAssembly(candidate.Path, candidate.Assembly, false);
                melonAssembly.LoadMelons();
                melons.AddRange(melonAssembly.LoadedMelons.OfType<T>());
            }
            return melons;
        }

#if IL2CPP
        static Assembly ResolveContext(AssemblyLoadContext alc, AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (name == "MelonLoader")
                return typeof(Host).Assembly;
            if (name == "0Harmony")
                return typeof(HarmonyLib.Harmony).Assembly;
            // A mod's library named like an interop assembly, renamed by InteropNames: never the interop's file.
            var managed = name.StartsWith(InteropNames.ManagedPrefix, StringComparison.Ordinal);
            if (managed)
                name = name.Substring(InteropNames.ManagedPrefix.Length);
            var index = managed ? managedDllIndex : dllIndex;
            if (index.TryGetValue(name, out var path))
            {
                try
                {
                    return alc.LoadFromAssemblyPath(Path.GetFullPath(InteropNames.Prepare(path, MelonEnvironment.Il2CppAssembliesDirectory)));
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"Failed to load '{path}': {ex.Message}");
                }
            }
            return null;
        }
#else
        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (name == "MelonLoader")
                return typeof(Host).Assembly;
            if (dllIndex.TryGetValue(name, out var path))
            {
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
#endif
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
#if IL2CPP
        static bool quitting;

        public HostComponent(IntPtr ptr) : base(ptr) { }
#else
        bool quitting;
#endif

        internal static void Create()
        {
            if (Host.component != null)
                return;
#if IL2CPP
            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<HostComponent>())
                ClassInjector.RegisterTypeInIl2Cpp<HostComponent>();
            var obj = new GameObject();
            obj.name = "MelonLoader";
            DontDestroyOnLoad(obj);
            obj.hideFlags = HideFlags.DontSave;
            Host.component = obj.AddComponent(Il2CppType.Of<HostComponent>()).Cast<HostComponent>();
#else
            var obj = new GameObject("MelonLoader");
            DontDestroyOnLoad(obj);
            obj.hideFlags = HideFlags.DontSave;
            Host.component = obj.AddComponent<HostComponent>();
#endif
        }

        // OnSceneWasInitialized follows one Update after the load, as in MelonLoader.
        internal static void SceneLoaded(Scene scene)
        {
            MelonEvents.OnSceneWasLoaded.Invoke(scene.buildIndex, scene.name);
            scenesToInit.Add(new SceneInit { buildIndex = scene.buildIndex, name = scene.name });
        }

        void Awake()
        {
#if !IL2CPP
            foreach (var routine in MelonCoroutines.queue)
                StartCoroutine(routine);
            MelonCoroutines.queue.Clear();
#endif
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
#if IL2CPP
            MelonCoroutines.ProcessUpdate();
#endif
        }

        void FixedUpdate()
        {
            MelonEvents.OnFixedUpdate.Invoke();
#if IL2CPP
            MelonCoroutines.ProcessFixedUpdate();
#endif
        }

        void LateUpdate()
        {
            MelonEvents.OnLateUpdate.Invoke();
#if IL2CPP
            MelonCoroutines.ProcessEndOfFrame();
#endif
        }

        void OnGUI() => MelonEvents.OnGUI.Invoke();

        void OnApplicationQuit()
        {
            quitting = true;
            MelonEvents.OnApplicationQuit.Invoke();
            Host.AdoptUpdates();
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
