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

        // Plugins NeoUMM installed in their own folder in Mods/, beside BepInEx/plugins/.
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
                        Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { "{0}", ex.Message }));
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
        {
            var dependencyDict = new SortedDictionary<string, IEnumerable<string>>(StringComparer.InvariantCultureIgnoreCase);
            var pluginsByGUID = new Dictionary<string, PluginInfo>();
            foreach (var group in list.GroupBy(info => info.Metadata.GUID))
            {
                PluginInfo loaded = null;
                foreach (var info in group.OrderByDescending(x => x.Metadata.Version))
                {
                    if (loaded != null)
                    {
                        Logger.LogWarning($"Skipping [{info}] because a newer version exists ({loaded})");
                        continue;
                    }
                    var processes = info.Processes.ToList();
                    if (processes.Count != 0 && processes.All(x => !string.Equals(x.ProcessName.Replace(".exe", ""), Paths.ProcessName, StringComparison.InvariantCultureIgnoreCase)))
                    {
                        Logger.LogWarning($"Skipping [{info}] because of process filters ({string.Join(", ", info.Processes.Select(p => p.ProcessName).ToArray())})");
                        continue;
                    }
                    loaded = info;
                    dependencyDict[info.Metadata.GUID] = info.Dependencies.Select(d => d.DependencyGUID);
                    pluginsByGUID[info.Metadata.GUID] = info;
                }
            }

            foreach (var info in pluginsByGUID.Values.ToList())
            {
                if (!info.Incompatibilities.Any(x => pluginsByGUID.ContainsKey(x.IncompatibilityGUID)))
                    continue;
                pluginsByGUID.Remove(info.Metadata.GUID);
                dependencyDict.Remove(info.Metadata.GUID);
                var incompatible = info.Incompatibilities.Select(x => x.IncompatibilityGUID).Where(pluginsByGUID.ContainsKey).ToArray();
                var message = $"Could not load [{info}] because it is incompatible with: {string.Join(", ", incompatible)}";
                DependencyErrors.Add(message);
                Logger.LogError(message);
                Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { "plugin.incompatible", string.Join(", ", incompatible) }));
            }

            // BepInEx stops every plugin on a dependency cycle; here only the plugins in a cycle fail.
            bool Reaches(string from, string target, HashSet<string> seen)
                => dependencyDict.TryGetValue(from, out var deps) && deps.Any(d => StringComparer.InvariantCultureIgnoreCase.Equals(d, target) || seen.Add(d) && Reaches(d, target, seen));
            foreach (var guid in dependencyDict.Keys.Where(g => Reaches(g, g, new HashSet<string>(StringComparer.InvariantCultureIgnoreCase))).ToList())
            {
                var info = pluginsByGUID[guid];
                pluginsByGUID.Remove(guid);
                dependencyDict.Remove(guid);
                var message = $"Could not load [{info}] because it has a cyclic dependency";
                DependencyErrors.Add(message);
                Logger.LogError(message);
                Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { "plugin.dependency", null }));
            }

            var emptyDependencies = new string[0];
            var sorted = Utility.TopologicalSort(dependencyDict.Keys, x => dependencyDict.TryGetValue(x, out var deps) ? deps : emptyDependencies).ToList();
            var invalidPlugins = new HashSet<string>();
            var processedPlugins = new Dictionary<string, Version>();
            foreach (var guid in sorted)
            {
                if (!pluginsByGUID.TryGetValue(guid, out var info))
                    continue;
                var dependsOnInvalidPlugin = false;
                var missing = new List<BepInDependency>();
                foreach (var dependency in info.Dependencies)
                {
                    if (!processedPlugins.TryGetValue(dependency.DependencyGUID, out var version) || version < dependency.MinimumVersion)
                    {
                        if (IsHardDependency(dependency))
                            missing.Add(dependency);
                    }
                    else if (invalidPlugins.Contains(dependency.DependencyGUID) && IsHardDependency(dependency))
                    {
                        dependsOnInvalidPlugin = true;
                        break;
                    }
                }
                processedPlugins.Add(guid, info.Metadata.Version);

                if (dependsOnInvalidPlugin)
                {
                    var message = $"Skipping [{info}] because it has a dependency that was not loaded. See previous errors for details.";
                    DependencyErrors.Add(message);
                    Logger.LogWarning(message);
                    Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { "plugin.dependency", null }));
                    invalidPlugins.Add(guid);
                    continue;
                }
                if (missing.Count != 0)
                {
                    var names = missing.Select(s => IsEmptyVersion(s.MinimumVersion) ? s.DependencyGUID : $"{s.DependencyGUID} (v{s.MinimumVersion} or newer)").ToArray();
                    var message = $"Could not load [{info}] because it has missing dependencies: {string.Join(", ", names)}";
                    DependencyErrors.Add(message);
                    Logger.LogError(message);
                    var shortNames = missing.Select(s => IsEmptyVersion(s.MinimumVersion) ? s.DependencyGUID : $"{s.DependencyGUID} v{s.MinimumVersion}+");
                    Failed.Add(new KeyValuePair<PluginInfo, string[]>(info, new[] { "plugin.missing", string.Join(", ", shortNames.ToArray()) }));
                    invalidPlugins.Add(guid);
                    continue;
                }

                if (!load(info))
                    invalidPlugins.Add(guid);
            }
        }

        static bool IsEmptyVersion(Version v) => v.Major == 0 && v.Minor == 0 && v.Build <= 0 && v.Revision <= 0;

        static bool IsHardDependency(BepInDependency dep) => (dep.Flags & BepInDependency.DependencyFlags.HardDependency) != 0;

        // BepInEx reads each DLL with Cecil; here the DLLs that name BepInPlugin load and are read by reflection.
        // shortcut: two copies of one plugin assembly in plugins/ resolve to whichever loads first; read metadata without loading if that matters.
        static List<PluginInfo> FindPlugins()
        {
            var result = new List<PluginInfo>();
            var folders = new[] { Path.GetFullPath(Paths.PluginPath) }.Where(Directory.Exists).Concat(ModFolders);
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

        static readonly List<string> searchDirectories = new List<string>();

        internal static void Start(string bepinRoot, string gameRoot, string managed, List<string> modFolders, Func<string, bool> isPlugin, Action<int, string, string> sink)
        {
            Sink = sink;
            Chainloader.IsPlugin = isPlugin;
            var executable = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH") ?? Process.GetCurrentProcess().MainModule.FileName;
            Paths.Set(executable, gameRoot, managed, bepinRoot);
            Logger.Listeners.Add(new NeoUmmLogListener());
            Logger.LogMessage($"BepInEx API 5.4.23.6 for NeoUMM. BepInEx folder: {Paths.BepInExRootPath}");

            // BepInEx's preloader resolves from core, patchers and plugins, each with its subfolders.
            // A plugin's own folder in Mods/ is its plugins/ folder and, for its native libraries, its game folder.
            Chainloader.ModFolders = modFolders;
            foreach (var dir in modFolders)
                Native.Prepare(dir);
            foreach (var dir in new[] { Paths.BepInExAssemblyDirectory, Paths.PatcherPluginPath, Paths.PluginPath }.Concat(modFolders))
                if (Directory.Exists(dir))
                {
                    searchDirectories.Add(dir);
                    searchDirectories.AddRange(Directory.GetDirectories(dir, "*", SearchOption.AllDirectories));
                }
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;

            ThreadingHelper.Initialize();
            Chainloader.Run();
        }

        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (name == "BepInEx")
                return typeof(Host).Assembly;
            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
            if (loaded != null)
                return loaded;
            foreach (var dir in searchDirectories)
            {
                var path = Path.Combine(dir, name + ".dll");
                if (!File.Exists(path))
                    continue;
                try
                {
                    return Assembly.LoadFile(path);
                }
                catch (Exception)
                {
                }
            }
            return null;
        }
    }

    // A plugin installed in Mods/<folder>/ brings the native libraries a hand install puts in the game folder, where
    // nothing looks in the folder. On Linux run.sh puts the folder on LD_LIBRARY_PATH, read only at start. Windows
    // searches PATH, so the folder joins it. Qt looks for its plugins (platforms/) beside the executable unless
    // QT_PLUGIN_PATH says otherwise.
    internal static class Native
    {
        internal static void Prepare(string dir)
        {
            try
            {
                if (Directory.Exists(Path.Combine(dir, "platforms")))
                    Prepend("QT_PLUGIN_PATH", dir);
                if (Application.platform == RuntimePlatform.WindowsPlayer)
                    Prepend("PATH", dir);
            }
            catch (Exception e)
            {
                Logger.LogWarning($"Native libraries in {dir}: {e.Message}");
            }
        }

        static void Prepend(string name, string dir)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, string.IsNullOrEmpty(value) ? dir : dir + Path.PathSeparator + value);
        }
    }
}
