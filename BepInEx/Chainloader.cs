using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx.Logging;
using UnityEngine;
using Logger = BepInEx.Logging.Logger;

[assembly: InternalsVisibleTo("UnityModManager")]

namespace BepInEx.Bootstrap
{
    /// <summary>Loads BepInEx plugins the way BepInEx 5's chainloader does.</summary>
    public static class Chainloader
    {
        static readonly List<BaseUnityPlugin> _plugins = new List<BaseUnityPlugin>();
        static readonly Regex allowedGuidRegex = new Regex(@"^[a-zA-Z0-9\._\-]+$");

        // Plugins NeoUMM installed in their own folder in Mods/.
        internal static List<string> ModFolders = new List<string>();

        /// <summary>Whether a DLL names BepInEx's plugin attribute, without loading it: NeoUMM's scan, so libraries beside a plugin stay unloaded.</summary>
        internal static Func<string, bool> IsPlugin;

        public static Dictionary<string, PluginInfo> PluginInfos { get; } = new Dictionary<string, PluginInfo>();

        [Obsolete("Use PluginInfos instead")]
        public static List<BaseUnityPlugin> Plugins
        {
            get
            {
                lock (_plugins)
                {
                    _plugins.RemoveAll(x => x == null);
                    return _plugins.ToList();
                }
            }
        }

        public static List<string> DependencyErrors { get; } = new List<string>();

        public static GameObject ManagerObject { get; private set; }

        // Plugins that did not load and why, for NeoUMM's mod list: an English format with its {0}, translated when drawn.
        internal static readonly List<KeyValuePair<PluginInfo, string[]>> Failed = new List<KeyValuePair<PluginInfo, string[]>>();

        internal static void Run()
        {
            try
            {
                Logger.LogMessage("Chainloader started");
                ManagerObject = new GameObject("BepInEx_Manager");
                UnityEngine.Object.DontDestroyOnLoad(ManagerObject);

                var list = FindPlugins();
                Logger.LogInfo($"{list.Count} plugin{(list.Count == 1 ? "" : "s")} to load");
                Resolve(list, info =>
                {
                    try
                    {
                        Logger.LogInfo($"Loading [{info}]");
                        PluginInfos[info.Metadata.GUID] = info;
                        info.Instance = (BaseUnityPlugin)ManagerObject.AddComponent(info.Type);
                        _plugins.Add(info.Instance);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        PluginInfos.Remove(info.Metadata.GUID);
                        Logger.LogError($"Error loading [{info}] : {ex.Message}");
                        Logger.LogDebug(ex);
                        Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { "{{name}}", ex.Message }));
                        return false;
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogFatal("Error occurred starting the game");
                Logger.LogFatal(ex.ToString());
            }
            Logger.LogMessage("Chainloader startup complete");
        }

        // Which plugins load, and in what order: the newest of each GUID, without incompatible ones, cycles or missing
        // dependencies, each after what it needs. `load` starts one and says whether it worked; a plugin that needs
        // one that didn't is skipped. Apart from `load`, no Unity: tests run it as is.
        internal static void Resolve(List<PluginInfo> list, Func<PluginInfo, bool> load)
            => PluginResolver.Resolve(list, DependencyErrors, (info, key, arg) => Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { key, arg })), load);

        // BepInEx reads each DLL with Cecil; here the DLLs that name BepInPlugin load and are read by reflection.
        // shortcut: two copies of one plugin assembly in plugins/ resolve to whichever loads first; read metadata without loading if that matters.
        static List<PluginInfo> FindPlugins()
        {
            var result = new List<PluginInfo>();
            var folders = ModFolders.Where(Directory.Exists);
            foreach (var file in folders.SelectMany(dir => Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories)))
            {
                try
                {
                    if (!IsPlugin(file))
                        continue;
                    var assembly = Assembly.LoadFile(file);
                    Type[] types;
                    try
                    {
                        types = assembly.GetTypes();
                    }
                    catch (ReflectionTypeLoadException ex)
                    {
                        types = ex.Types.Where(t => t != null).ToArray();
                    }
                    foreach (var type in types)
                    {
                        var info = ToPluginInfo(type);
                        if (info == null)
                            continue;
                        info.Location = file;
                        result.Add(info);
                    }
                }
                catch (BadImageFormatException ex)
                {
                    Logger.LogDebug($"Skipping loading {file} because it's not a valid .NET assembly. Full error: {ex.Message}");
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex.ToString());
                }
            }
            return result;
        }

        static PluginInfo ToPluginInfo(Type type)
        {
            if (type.IsNested || type.IsInterface || type.IsAbstract)
                return null;
            try
            {
                if (!type.IsSubclassOf(typeof(BaseUnityPlugin)))
                    return null;
            }
            catch (Exception)
            {
                return null; // Its base type is missing.
            }
            var metadata = MetadataHelper.GetMetadata(type);
            if (metadata == null)
            {
                Logger.LogWarning($"Skipping over type [{type.FullName}] as no metadata attribute is specified");
                return null;
            }
            if (string.IsNullOrEmpty(metadata.GUID) || !allowedGuidRegex.IsMatch(metadata.GUID))
            {
                Logger.LogWarning($"Skipping type [{type.FullName}] because its GUID [{metadata.GUID}] is of an illegal format.");
                return null;
            }
            if (metadata.Version == null)
            {
                Logger.LogWarning($"Skipping type [{type.FullName}] because its version is invalid.");
                return null;
            }
            if (metadata.Name == null)
            {
                Logger.LogWarning($"Skipping type [{type.FullName}] because its name is null.");
                return null;
            }
            return new PluginInfo
            {
                Metadata = metadata,
                Processes = MetadataHelper.GetAttributes<BepInProcess>(type),
                Dependencies = MetadataHelper.GetDependencies(type).ToList(),
                Incompatibilities = MetadataHelper.GetAttributes<BepInIncompatibility>(type),
                TypeName = type.FullName,
                Type = type,
            };
        }
    }

    // NeoUMM's stand-in for BepInEx's preloader: sets the paths, resolves plugin libraries, and starts the chainloader.
    internal static class Host
    {
        // kind: 0 message, 1 warning, 2 error; section: the log source's name.
        internal static Action<int, string, string> Sink;

        static readonly Dictionary<string, string> dllIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, Assembly> loadedCache = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        static readonly object resolveLock = new object();

        internal static void Start(string bepinRoot, string gameRoot, string managed, List<string> modFolders, Func<string, bool> isPlugin, Action<int, string, string> sink)
        {
            Sink = sink;
            Chainloader.IsPlugin = isPlugin;
            var executable = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH");
            if (string.IsNullOrEmpty(executable))
            {
                try { executable = Process.GetCurrentProcess().MainModule?.FileName; }
                catch { executable = null; }
            }
            executable = executable ?? string.Empty;
            Paths.Set(executable, gameRoot, managed, bepinRoot);
            Logger.Listeners.Add(new NeoUmmLogListener(() => Sink));
            Logger.LogMessage($"BepInEx API 5.4.23.6 for NeoUMM. BepInEx folder: {Paths.BepInExRootPath}");

            // BepInEx's preloader resolves from core, patchers and plugins, each with its subfolders.
            // A plugin's own folder in Mods/ is its plugins/ folder and, for its native libraries, its game folder.
            Chainloader.ModFolders = modFolders;
            foreach (var dir in modFolders)
                Native.Prepare(dir);
            foreach (var dir in new[] { Paths.BepInExAssemblyDirectory, Paths.PatcherPluginPath }.Concat(modFolders))
                if (Directory.Exists(dir))
                {
                    IndexDirectory(dir);
                    foreach (var sub in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                        IndexDirectory(sub);
                }
            lock (resolveLock)
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    CacheAssembly(a);
            }
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;

            ThreadingHelper.Initialize();
            Chainloader.Run();
        }

        static void IndexDirectory(string dir)
        {
            foreach (var file in Directory.GetFiles(dir, "*.dll"))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                if (!dllIndex.ContainsKey(key))
                    dllIndex[key] = file;
            }
        }

        static void CacheAssembly(Assembly assembly)
        {
            var name = assembly?.GetName().Name;
            if (!string.IsNullOrEmpty(name) && !loadedCache.ContainsKey(name))
                loadedCache[name] = assembly;
        }

        static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            lock (resolveLock)
                CacheAssembly(args.LoadedAssembly);
        }

        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (name == "BepInEx")
                return typeof(Host).Assembly;
            lock (resolveLock)
            {
                if (loadedCache.TryGetValue(name, out var loaded))
                    return loaded;
            }
            if (dllIndex.TryGetValue(name, out var path))
            {
                try
                {
                    var asm = Assembly.LoadFile(path);
                    lock (resolveLock)
                        loadedCache[name] = asm;
                    return asm;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }
    }
}
