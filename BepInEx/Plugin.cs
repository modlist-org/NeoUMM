using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
#if BEPINEX_CORE
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
#endif
using System.Text;
using System.Threading;
using BepInEx.Logging;
#if !BEPINEX_CORE
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
#endif

#if BEPINEX_CORE
[assembly: InternalsVisibleTo("BepInEx.Unity.IL2CPP")]
[assembly: InternalsVisibleTo("BepInEx.Il2Cpp.Tests")]
#endif

namespace BepInEx
{
#if !BEPINEX_CORE
    public abstract class BaseUnityPlugin : MonoBehaviour
    {
        public PluginInfo Info { get; }
        protected ManualLogSource Logger { get; }
        public ConfigFile Config { get; }

        protected BaseUnityPlugin()
        {
            var metadata = MetadataHelper.GetMetadata(this)
                ?? throw new InvalidOperationException($"Can't create an instance of {GetType().FullName} because it inherits from BaseUnityPlugin and the BepInPlugin attribute is missing.");
            Info = Chainloader.PluginInfos.TryGetValue(metadata.GUID, out var info) ? info : new PluginInfo
            {
                Metadata = metadata,
                Instance = this,
                Dependencies = MetadataHelper.GetDependencies(GetType()),
                Processes = MetadataHelper.GetAttributes<BepInProcess>(GetType()),
                Location = GetType().Assembly.Location
            };
            Logger = Logging.Logger.CreateLogSource(metadata.Name);
            Config = new ConfigFile(Utility.CombinePaths(Paths.ConfigPath, metadata.GUID + ".cfg"), false, metadata);
        }
    }
#endif

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
    public class BepInPlugin : Attribute
    {
        public string GUID { get; protected set; }
        public string Name { get; protected set; }
        public Version Version { get; protected set; }

        public BepInPlugin(string GUID, string Name, string Version)
        {
            this.GUID = GUID;
            this.Name = Name;
            this.Version = TryParseVersion(Version);
        }

        // Accepts standard System.Version strings and semver strings with -prerelease/+build suffixes.
        internal static Version TryParseVersion(string version)
        {
            if (string.IsNullOrEmpty(version))
                return null;
            var trimmed = version.Trim();
            if (trimmed.Length == 0)
                return null;
            var suffixIndex = trimmed.IndexOfAny(new[] { '-', '+' });
            if (suffixIndex >= 0)
                trimmed = trimmed.Substring(0, suffixIndex);
            try
            {
                return new Version(trimmed);
            }
            catch
            {
            }
            // Single integer major version (e.g. "1") -> "1.0"
            if (int.TryParse(trimmed, out var major) && major >= 0)
                return new Version(major, 0);
            return null;
        }
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public class BepInDependency : Attribute
    {
        [Flags]
        public enum DependencyFlags
        {
            HardDependency = 1,
            SoftDependency = 2
        }

        public string DependencyGUID { get; protected set; }
        public DependencyFlags Flags { get; protected set; }
        public Version MinimumVersion { get; protected set; }
        public string VersionRange { get; protected set; }

        public BepInDependency(string DependencyGUID, DependencyFlags Flags = DependencyFlags.HardDependency)
        {
            this.DependencyGUID = DependencyGUID;
            this.Flags = Flags;
            MinimumVersion = new Version(0, 0);
        }

        public BepInDependency(string DependencyGUID, string MinimumDependencyVersion) : this(DependencyGUID)
        {
            VersionRange = MinimumDependencyVersion;
            MinimumVersion = ParseMinimumVersion(MinimumDependencyVersion);
        }

        internal static Version ParseMinimumVersion(string range)
        {
            if (string.IsNullOrEmpty(range))
                return new Version(0, 0);
            var s = range.Trim();
            if (s.Length == 0 || s.StartsWith("<"))
                return new Version(0, 0);
            // Strip common semver range prefixes (>=, ~, ^, =) used by BepInEx 6 plugins.
            var start = 0;
            while (start < s.Length && !char.IsDigit(s[start]))
                start++;
            if (start >= s.Length)
                return new Version(0, 0);
            var end = start;
            while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.'))
                end++;
            return BepInPlugin.TryParseVersion(s.Substring(start, end - start)) ?? new Version(0, 0);
        }
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public class BepInIncompatibility : Attribute
    {
        public string IncompatibilityGUID { get; protected set; }

        public BepInIncompatibility(string IncompatibilityGUID) => this.IncompatibilityGUID = IncompatibilityGUID;
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public class BepInProcess : Attribute
    {
        public string ProcessName { get; protected set; }

        public BepInProcess(string ProcessName) => this.ProcessName = ProcessName;
    }

    public class PluginInfo
    {
        public BepInPlugin Metadata { get; internal set; }
        public IEnumerable<BepInProcess> Processes { get; internal set; }
        public IEnumerable<BepInDependency> Dependencies { get; internal set; }
        public IEnumerable<BepInIncompatibility> Incompatibilities { get; internal set; }
        public string Location { get; internal set; }
#if BEPINEX_CORE
        public object Instance { get; internal set; }
        public string TypeName { get; internal set; }
        public Version TargettedBepInExVersion { get; internal set; } = new Version(6, 0, 0, 0);
#else
        public BaseUnityPlugin Instance { get; internal set; }
        internal string TypeName { get; set; }
        internal Type Type { get; set; }
#endif

        public override string ToString() => $"{Metadata?.Name} {Metadata?.Version}";
    }

    public static class MetadataHelper
    {
        public static BepInPlugin GetMetadata(Type pluginType)
        {
            if (pluginType == null)
                throw new ArgumentNullException(nameof(pluginType));
            var attributes = pluginType.GetCustomAttributes(typeof(BepInPlugin), false);
            return attributes.Length == 0 ? null : (BepInPlugin)attributes[0];
        }

        public static BepInPlugin GetMetadata(object plugin) => GetMetadata(plugin?.GetType());

        public static T[] GetAttributes<T>(Type pluginType) where T : Attribute => (T[])pluginType.GetCustomAttributes(typeof(T), true);

        public static IEnumerable<T> GetAttributes<T>(object plugin) where T : Attribute => GetAttributes<T>(plugin.GetType());

        public static IEnumerable<BepInDependency> GetDependencies(Type plugin) => plugin.GetCustomAttributes(typeof(BepInDependency), true).Cast<BepInDependency>();

        public static IEnumerable<BepInIncompatibility> GetIncompatibilities(Type plugin) => plugin.GetCustomAttributes(typeof(BepInIncompatibility), true).Cast<BepInIncompatibility>();
    }

    public static class Paths
    {
        public static string[] DllSearchPaths { get; private set; } = new string[0];
        public static string BepInExAssemblyDirectory { get; private set; }
        public static string BepInExAssemblyPath { get; private set; }
        public static string BepInExRootPath { get; private set; }
        public static string ExecutablePath { get; private set; }
        public static string GameRootPath { get; private set; }
        public static string ManagedPath { get; private set; }
        public static string ConfigPath { get; private set; }
        public static string BepInExConfigPath { get; private set; }
        public static string CachePath { get; private set; }
        public static string PatcherPluginPath { get; private set; }
        public static string PluginPath { get; private set; }
        public static string ProcessName { get; private set; }

        internal static void Set(string executablePath, string gameRootPath, string managedPath, string bepinRootPath)
        {
            ExecutablePath = executablePath ?? string.Empty;
            ProcessName = string.IsNullOrEmpty(ExecutablePath) ? string.Empty : Path.GetFileNameWithoutExtension(ExecutablePath);
            GameRootPath = gameRootPath ?? string.Empty;
            ManagedPath = managedPath ?? string.Empty;
            BepInExRootPath = bepinRootPath ?? string.Empty;
            ConfigPath = Path.Combine(BepInExRootPath, "config");
            BepInExConfigPath = Path.Combine(ConfigPath, "BepInEx.cfg");
            PluginPath = Path.Combine(GameRootPath, "Mods");
            PatcherPluginPath = Path.Combine(BepInExRootPath, "patchers");
            BepInExAssemblyDirectory = Path.Combine(BepInExRootPath, "core");
#if BEPINEX_CORE
            BepInExAssemblyPath = Path.Combine(BepInExAssemblyDirectory, "BepInEx.Core.dll");
#else
            BepInExAssemblyPath = Path.Combine(BepInExAssemblyDirectory, "BepInEx.dll");
#endif
            CachePath = Path.Combine(BepInExRootPath, "cache");
            DllSearchPaths = string.IsNullOrEmpty(ManagedPath) ? new string[0] : new[] { ManagedPath };
        }
    }

    public static class Utility
    {
        static bool? sreEnabled;

        public static bool CLRSupportsDynamicAssemblies
        {
            get
            {
                if (sreEnabled.HasValue)
                    return sreEnabled.Value;
                try
                {
                    new CustomAttributeBuilder(null, new object[0]);
                }
                catch (PlatformNotSupportedException)
                {
                    return (sreEnabled = false).Value;
                }
                catch (ArgumentNullException)
                {
                }
                return (sreEnabled = true).Value;
            }
        }

        public static Encoding UTF8NoBom { get; } = new UTF8Encoding(false);

        // One step where the platform can; File.Replace is missing on some old Mono builds, so then delete-then-move.
        internal static void ReplaceFile(string source, string destination)
        {
            if (File.Exists(destination))
            {
                try
                {
                    File.Replace(source, destination, null);
                    return;
                }
                catch (Exception e) when (e is NotImplementedException || e is PlatformNotSupportedException || e is IOException)
                {
                }
                File.Delete(destination);
            }
            File.Move(source, destination);
        }

        public static bool TryDo(Action action, out Exception exception)
        {
            exception = null;
            try
            {
                action();
                return true;
            }
            catch (Exception ex)
            {
                exception = ex;
                return false;
            }
        }

        public static string CombinePaths(params string[] parts) => parts.Aggregate(Path.Combine);

        public static string ParentDirectory(string path, int levels = 1)
        {
            for (var i = 0; i < levels; i++)
                path = Path.GetDirectoryName(path);
            return path;
        }

        public static bool SafeParseBool(string input, bool defaultValue = false) => bool.TryParse(input, out var result) ? result : defaultValue;

        public static string ConvertToWWWFormat(string path) => "file://" + path.Replace('\\', '/');

#if BEPINEX_CORE
        public static bool IsNullOrWhiteSpace(this string self) => string.IsNullOrWhiteSpace(self);
#else
        public static bool IsNullOrWhiteSpace(this string self) => self?.All(char.IsWhiteSpace) ?? true;
#endif

        public static IEnumerable<TNode> TopologicalSort<TNode>(IEnumerable<TNode> nodes, Func<TNode, IEnumerable<TNode>> dependencySelector)
        {
            var sortedList = new List<TNode>();
            var visited = new HashSet<TNode>();
            var sorted = new HashSet<TNode>();
            bool Visit(TNode node, Stack<TNode> stack)
            {
                if (visited.Contains(node))
                    return sorted.Contains(node);
                visited.Add(node);
                stack.Push(node);
                foreach (var dependency in dependencySelector(node))
                    if (!Visit(dependency, stack))
                        return false;
                sorted.Add(node);
                sortedList.Add(node);
                stack.Pop();
                return true;
            }
            foreach (var node in nodes)
            {
                var stack = new Stack<TNode>();
                if (!Visit(node, stack))
                    throw new Exception("Cyclic Dependency:\r\n" + string.Join("\r\n", stack.Select(x => $" - {x}").ToArray()));
            }
            return sortedList;
        }

        public static bool TryResolveDllAssembly(AssemblyName assemblyName, string directory, out Assembly assembly)
        {
            assembly = null;
            if (!Directory.Exists(directory))
                return false;
            foreach (var dir in new[] { directory }.Concat(Directory.GetDirectories(directory, "*", SearchOption.AllDirectories)))
            {
                var path = Path.Combine(dir, assemblyName.Name + ".dll");
                if (!File.Exists(path))
                    continue;
                try
                {
#if BEPINEX_CORE
                    assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path));
#else
                    assembly = Assembly.LoadFile(path);
#endif
                    return true;
                }
                catch (Exception)
                {
                }
            }
            return false;
        }

        public static bool TryOpenFileStream(string path, FileMode mode, out FileStream fileStream, FileAccess access = FileAccess.ReadWrite, FileShare share = FileShare.Read)
        {
            try
            {
                fileStream = new FileStream(path, mode, access, share);
                return true;
            }
            catch (IOException)
            {
                fileStream = null;
                return false;
            }
        }

        public static bool TryParseAssemblyName(string fullName, out AssemblyName assemblyName)
        {
            try
            {
                assemblyName = new AssemblyName(fullName);
                return true;
            }
            catch (Exception)
            {
                assemblyName = null;
                return false;
            }
        }

        public static IEnumerable<string> GetUniqueFilesInDirectories(IEnumerable<string> directories, string pattern = "*")
        {
            var files = new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase);
            foreach (var directory in directories)
                foreach (var file in Directory.GetFiles(directory, pattern))
                    if (!files.ContainsKey(Path.GetFileName(file)))
                        files[Path.GetFileName(file)] = file;
            return files.Values;
        }
    }

    /// <summary>Runs actions on Unity's main thread.</summary>
#if BEPINEX_CORE
    public sealed class ThreadingHelper : ISynchronizeInvoke
#else
    public sealed class ThreadingHelper : MonoBehaviour, ISynchronizeInvoke
#endif
    {
        sealed class InvokeResult : IAsyncResult
        {
            internal bool ExceptionThrown;
            public bool IsCompleted { get; private set; }
            public WaitHandle AsyncWaitHandle { get; } = new EventWaitHandle(false, EventResetMode.ManualReset);
            public object AsyncState { get; private set; }
            public bool CompletedSynchronously { get; private set; }

            public void Finish(object result, bool completedSynchronously)
            {
                AsyncState = result;
                CompletedSynchronously = completedSynchronously;
                IsCompleted = true;
                ((EventWaitHandle)AsyncWaitHandle).Set();
            }
        }

        readonly object _invokeLock = new object();
        Action _invokeList;
        Thread _mainThread;

#if BEPINEX_CORE
        public static ThreadingHelper Instance { get; } = new ThreadingHelper();
#else
        public static ThreadingHelper Instance { get; private set; }
#endif
        public static ISynchronizeInvoke SynchronizingObject => Instance;

        public bool InvokeRequired => _mainThread == null || _mainThread != Thread.CurrentThread;

#if BEPINEX_CORE
        internal void InitializeMainThread()
        {
            _mainThread = Thread.CurrentThread;
        }
#else
        internal static void Initialize()
        {
            var obj = new GameObject("BepInEx_ThreadingHelper");
            DontDestroyOnLoad(obj);
            Instance = obj.AddComponent<ThreadingHelper>();
            // Initialize runs on the main thread, so InvokeRequired is right before the first Update.
            Instance._mainThread = Thread.CurrentThread;
        }
#endif

        public void StartSyncInvoke(Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            lock (_invokeLock)
                _invokeList += action;
        }

        internal void Update()
        {
            _mainThread ??= Thread.CurrentThread;
            if (_invokeList == null)
                return;
            Action list;
            lock (_invokeLock)
            {
                list = _invokeList;
                _invokeList = null;
            }
            foreach (Action action in list.GetInvocationList())
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    LogInvocationException(ex);
                }
            }
        }

        public void StartAsyncInvoke(Func<Action> action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            void DoWork(object _)
            {
                try
                {
                    var next = action();
                    if (next != null)
                        StartSyncInvoke(next);
                }
                catch (Exception ex)
                {
                    LogInvocationException(ex);
                }
            }
            if (!ThreadPool.QueueUserWorkItem(DoWork))
                throw new NotSupportedException("Failed to queue the action on ThreadPool");
        }

        static void LogInvocationException(Exception ex)
        {
            Logging.Logger.Log(LogLevel.Error, ex);
            if (ex.InnerException != null)
                Logging.Logger.Log(LogLevel.Error, "INNER: " + ex.InnerException);
        }

        IAsyncResult ISynchronizeInvoke.BeginInvoke(Delegate method, object[] args)
        {
            var result = new InvokeResult();
            object Invoke()
            {
                try
                {
                    return method.DynamicInvoke(args);
                }
                catch (Exception ex)
                {
                    result.ExceptionThrown = true;
                    return ex;
                }
            }
            if (!InvokeRequired)
                result.Finish(Invoke(), true);
            else
                StartSyncInvoke(() => result.Finish(Invoke(), false));
            return result;
        }

        object ISynchronizeInvoke.EndInvoke(IAsyncResult result)
        {
            var invokeResult = (InvokeResult)result;
            invokeResult.AsyncWaitHandle.WaitOne();
            if (invokeResult.ExceptionThrown)
                throw (Exception)invokeResult.AsyncState;
            return invokeResult.AsyncState;
        }

        object ISynchronizeInvoke.Invoke(Delegate method, object[] args) => ((ISynchronizeInvoke)this).EndInvoke(((ISynchronizeInvoke)this).BeginInvoke(method, args));
    }

    // Shared between Mono Chainloader and IL2CPPChainloader: newest of each GUID, process filter,
    // incompatibilities, dependency cycles, topological order, and hard/soft dependencies.
    internal static class PluginResolver
    {
        internal static void Resolve(
            List<PluginInfo> list,
            List<string> dependencyErrors,
            Action<PluginInfo, string, string> onFailed,
            Func<PluginInfo, bool> load)
        {
            var dependencyDict = new SortedDictionary<string, IEnumerable<string>>(StringComparer.InvariantCultureIgnoreCase);
            var pluginsByGUID = new Dictionary<string, PluginInfo>(StringComparer.InvariantCultureIgnoreCase);
            foreach (var group in list.GroupBy(info => info.Metadata.GUID, StringComparer.InvariantCultureIgnoreCase))
            {
                PluginInfo loaded = null;
                foreach (var info in group.OrderByDescending(x => x.Metadata.Version, VersionComparer.Instance))
                {
                    if (loaded != null)
                    {
                        Logging.Logger.LogWarning($"Skipping [{info}] because a newer version exists ({loaded})");
                        continue;
                    }
                    var processes = (info.Processes ?? Enumerable.Empty<BepInProcess>()).ToList();
                    if (processes.Count != 0 && processes.All(x => !string.Equals(x.ProcessName.Replace(".exe", ""), Paths.ProcessName, StringComparison.InvariantCultureIgnoreCase)))
                    {
                        Logging.Logger.LogWarning($"Skipping [{info}] because of process filters ({string.Join(", ", processes.Select(p => p.ProcessName).ToArray())})");
                        continue;
                    }
                    loaded = info;
                    var deps = info.Dependencies ?? Enumerable.Empty<BepInDependency>();
                    dependencyDict[info.Metadata.GUID] = deps.Select(d => d.DependencyGUID);
                    pluginsByGUID[info.Metadata.GUID] = info;
                }
            }

            foreach (var info in pluginsByGUID.Values.ToList())
            {
                var incompats = info.Incompatibilities ?? Enumerable.Empty<BepInIncompatibility>();
                if (!incompats.Any(x => pluginsByGUID.ContainsKey(x.IncompatibilityGUID)))
                    continue;
                pluginsByGUID.Remove(info.Metadata.GUID);
                dependencyDict.Remove(info.Metadata.GUID);
                var incompatible = incompats.Select(x => x.IncompatibilityGUID).Where(pluginsByGUID.ContainsKey).ToArray();
                var message = $"Could not load [{info}] because it is incompatible with: {string.Join(", ", incompatible)}";
                dependencyErrors.Add(message);
                Logging.Logger.LogError(message);
                onFailed(info, "plugin.incompatible", string.Join(", ", incompatible));
            }

            // BepInEx stops every plugin on a dependency cycle; here only the plugins in a cycle fail.
            bool Reaches(string from, string target, HashSet<string> seen)
                => dependencyDict.TryGetValue(from, out var deps) && deps.Any(d => StringComparer.InvariantCultureIgnoreCase.Equals(d, target) || (seen.Add(d) && Reaches(d, target, seen)));

            foreach (var guid in dependencyDict.Keys.Where(g => Reaches(g, g, new HashSet<string>(StringComparer.InvariantCultureIgnoreCase))).ToList())
            {
                var info = pluginsByGUID[guid];
                pluginsByGUID.Remove(guid);
                dependencyDict.Remove(guid);
                var message = $"Could not load [{info}] because it has a cyclic dependency";
                dependencyErrors.Add(message);
                Logging.Logger.LogError(message);
                onFailed(info, "plugin.dependency", null);
            }

            var emptyDependencies = new string[0];
            var sorted = Utility.TopologicalSort(
                dependencyDict.Keys,
                x => dependencyDict.TryGetValue(x, out var deps)
                    ? deps.Select(d => pluginsByGUID.TryGetValue(d, out var p) ? p.Metadata.GUID : d)
                    : emptyDependencies).ToList();
            var invalidPlugins = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);
            var processedPlugins = new Dictionary<string, Version>(StringComparer.InvariantCultureIgnoreCase);
            foreach (var guid in sorted)
            {
                if (processedPlugins.ContainsKey(guid) || !pluginsByGUID.TryGetValue(guid, out var info))
                    continue;
                var dependsOnInvalidPlugin = false;
                var missing = new List<BepInDependency>();
                foreach (var dependency in info.Dependencies ?? Enumerable.Empty<BepInDependency>())
                {
                    if (!processedPlugins.TryGetValue(dependency.DependencyGUID, out var version) || CompareVersions(version, dependency.MinimumVersion) < 0)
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
                processedPlugins[guid] = info.Metadata.Version;

                if (dependsOnInvalidPlugin)
                {
                    var message = $"Skipping [{info}] because it has a dependency that was not loaded. See previous errors for details.";
                    dependencyErrors.Add(message);
                    Logging.Logger.LogWarning(message);
                    onFailed(info, "plugin.dependency", null);
                    invalidPlugins.Add(guid);
                    continue;
                }
                if (missing.Count != 0)
                {
                    var names = missing.Select(s => IsEmptyVersion(s.MinimumVersion) ? s.DependencyGUID : $"{s.DependencyGUID} (v{s.MinimumVersion} or newer)").ToArray();
                    var message = $"Could not load [{info}] because it has missing dependencies: {string.Join(", ", names)}";
                    dependencyErrors.Add(message);
                    Logging.Logger.LogError(message);
                    var shortNames = missing.Select(s => IsEmptyVersion(s.MinimumVersion) ? s.DependencyGUID : $"{s.DependencyGUID} v{s.MinimumVersion}+").ToArray();
                    onFailed(info, "plugin.missing", string.Join(", ", shortNames));
                    invalidPlugins.Add(guid);
                    continue;
                }

                if (!load(info))
                    invalidPlugins.Add(guid);
            }
        }

        sealed class VersionComparer : IComparer<Version>
        {
            public static readonly VersionComparer Instance = new VersionComparer();
            public int Compare(Version x, Version y) => CompareVersions(x, y);
        }

        static int CompareVersions(Version a, Version b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            var c = a.Major.CompareTo(b.Major);
            if (c != 0) return c;
            c = a.Minor.CompareTo(b.Minor);
            if (c != 0) return c;
            c = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
            return c != 0 ? c : Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
        }

        static bool IsEmptyVersion(Version v) => v == null || (v.Major == 0 && v.Minor == 0 && v.Build <= 0 && v.Revision <= 0);

        static bool IsHardDependency(BepInDependency dep) => (dep.Flags & BepInDependency.DependencyFlags.HardDependency) != 0;
    }

    // A plugin installed in Mods/<folder>/ brings the native libraries a hand install puts in the game folder, where
    // nothing looks in the folder. On Linux run.sh puts the folder on LD_LIBRARY_PATH, read only at start. Windows
    // searches PATH, so the folder joins it. Qt looks for its plugins (platforms/) beside the executable unless
    // QT_PLUGIN_PATH says otherwise.
    internal static class Native
    {
        internal static void Prepare(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;
            try
            {
                if (Directory.Exists(Path.Combine(dir, "platforms")))
                    Prepend("QT_PLUGIN_PATH", dir);
#if BEPINEX_CORE
                if (OperatingSystem.IsWindows())
#else
                if (Application.platform == RuntimePlatform.WindowsPlayer)
#endif
                    Prepend("PATH", dir);
            }
            catch (Exception e)
            {
                Logging.Logger.LogWarning($"Native libraries in {dir}: {e.Message}");
            }
        }

        static void Prepend(string name, string dir)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, string.IsNullOrEmpty(value) ? dir : dir + Path.PathSeparator + value);
        }
    }

#if !BEPINEX_CORE
    public interface IInputSystem
    {
        Vector3 mousePosition { get; }
        Vector2 mouseScrollDelta { get; }
        bool mousePresent { get; }
        bool anyKey { get; }
        bool anyKeyDown { get; }
        IEnumerable<KeyCode> SupportedKeyCodes { get; }
        bool GetKey(string name);
        bool GetKey(KeyCode key);
        bool GetKeyDown(string name);
        bool GetKeyDown(KeyCode key);
        bool GetKeyUp(string name);
        bool GetKeyUp(KeyCode key);
        bool GetMouseButton(int button);
        bool GetMouseButtonDown(int button);
        bool GetMouseButtonUp(int button);
        void ResetInputAxes();
    }

    public static class UnityInput
    {
        // shortcut: only Unity's legacy Input; BepInEx also supports the new Input System package.
        public static IInputSystem Current { get; } = new LegacyInputSystem();

        public static bool LegacyInputSystemAvailable => true;
    }

    sealed class LegacyInputSystem : IInputSystem
    {
        public Vector3 mousePosition => Input.mousePosition;
        public Vector2 mouseScrollDelta => Input.mouseScrollDelta;
        public bool mousePresent => Input.mousePresent;
        public bool anyKey => Input.anyKey;
        public bool anyKeyDown => Input.anyKeyDown;
        public IEnumerable<KeyCode> SupportedKeyCodes { get; } = (KeyCode[])Enum.GetValues(typeof(KeyCode));
        public bool GetKey(string name) => Input.GetKey(name);
        public bool GetKey(KeyCode key) => Input.GetKey(key);
        public bool GetKeyDown(string name) => Input.GetKeyDown(name);
        public bool GetKeyDown(KeyCode key) => Input.GetKeyDown(key);
        public bool GetKeyUp(string name) => Input.GetKeyUp(name);
        public bool GetKeyUp(KeyCode key) => Input.GetKeyUp(key);
        public bool GetMouseButton(int button) => Input.GetMouseButton(button);
        public bool GetMouseButtonDown(int button) => Input.GetMouseButtonDown(button);
        public bool GetMouseButtonUp(int button) => Input.GetMouseButtonUp(button);
        public void ResetInputAxes() => Input.ResetInputAxes();
    }
#endif
}
