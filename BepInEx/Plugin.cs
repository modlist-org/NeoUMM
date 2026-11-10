using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace BepInEx
{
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
            try
            {
                this.Version = new Version(Version);
            }
            catch
            {
                this.Version = null;
            }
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

        public BepInDependency(string DependencyGUID, DependencyFlags Flags = DependencyFlags.HardDependency)
        {
            this.DependencyGUID = DependencyGUID;
            this.Flags = Flags;
            MinimumVersion = new Version();
        }

        public BepInDependency(string DependencyGUID, string MinimumDependencyVersion) : this(DependencyGUID) => MinimumVersion = new Version(MinimumDependencyVersion);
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
        public BaseUnityPlugin Instance { get; internal set; }
        internal string TypeName { get; set; }
        internal Type Type { get; set; }

        public override string ToString() => $"{Metadata?.Name} {Metadata?.Version}";
    }

    public static class MetadataHelper
    {
        public static BepInPlugin GetMetadata(Type pluginType)
        {
            var attributes = pluginType.GetCustomAttributes(typeof(BepInPlugin), false);
            return attributes.Length == 0 ? null : (BepInPlugin)attributes[0];
        }

        public static BepInPlugin GetMetadata(object plugin) => GetMetadata(plugin.GetType());

        public static T[] GetAttributes<T>(Type pluginType) where T : Attribute => (T[])pluginType.GetCustomAttributes(typeof(T), true);

        public static IEnumerable<T> GetAttributes<T>(object plugin) where T : Attribute => GetAttributes<T>(plugin.GetType());

        public static IEnumerable<BepInDependency> GetDependencies(Type plugin) => plugin.GetCustomAttributes(typeof(BepInDependency), true).Cast<BepInDependency>();
    }

    public static class Paths
    {
        public static string[] DllSearchPaths { get; private set; }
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
            ExecutablePath = executablePath;
            ProcessName = Path.GetFileNameWithoutExtension(executablePath);
            GameRootPath = gameRootPath;
            ManagedPath = managedPath;
            BepInExRootPath = bepinRootPath;
            ConfigPath = Path.Combine(BepInExRootPath, "config");
            BepInExConfigPath = Path.Combine(ConfigPath, "BepInEx.cfg");
            PluginPath = Path.Combine(BepInExRootPath, "plugins");
            PatcherPluginPath = Path.Combine(BepInExRootPath, "patchers");
            BepInExAssemblyDirectory = Path.Combine(BepInExRootPath, "core");
            BepInExAssemblyPath = Path.Combine(BepInExAssemblyDirectory, "BepInEx.dll");
            CachePath = Path.Combine(BepInExRootPath, "cache");
            DllSearchPaths = new[] { ManagedPath };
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

        public static bool IsNullOrWhiteSpace(this string self) => self?.All(char.IsWhiteSpace) ?? true;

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
            foreach (var dir in new[] { directory }.Concat(Directory.GetDirectories(directory, "*", SearchOption.AllDirectories)))
            {
                var path = Path.Combine(dir, assemblyName.Name + ".dll");
                if (!File.Exists(path))
                    continue;
                try
                {
                    assembly = Assembly.LoadFile(path);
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
    public sealed class ThreadingHelper : MonoBehaviour, ISynchronizeInvoke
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

        public static ThreadingHelper Instance { get; private set; }
        public static ISynchronizeInvoke SynchronizingObject => Instance;

        public bool InvokeRequired => _mainThread == null || _mainThread != Thread.CurrentThread;

        internal static void Initialize()
        {
            var obj = new GameObject("BepInEx_ThreadingHelper");
            DontDestroyOnLoad(obj);
            Instance = obj.AddComponent<ThreadingHelper>();
            // Initialize runs on the main thread, so InvokeRequired is right before the first Update.
            Instance._mainThread = Thread.CurrentThread;
        }

        public void StartSyncInvoke(Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            lock (_invokeLock)
                _invokeList += action;
        }

        void Update()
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
}
