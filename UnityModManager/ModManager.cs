using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using UnityEngine;
#if IL2CPP
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
#endif

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        private static readonly Version VER_0 = new Version();
        private static readonly Version VER_0_13 = new Version(0, 13);

        /// <summary>
        /// Contains version of UnityEngine
        /// </summary>
        public static Version unityVersion { get; private set; }

        /// <summary>
        /// Contains version of a game, if configured [0.15.0]
        /// </summary>
        public static Version gameVersion { get; private set; } = new Version();

        /// <summary>
        /// Contains version of UMM
        /// </summary>
        public static Version version { get; private set; } = typeof(UnityModManager).Assembly.GetName().Version;

        private static bool forbidDisableMods;
        
        /// <summary>
        /// List of all mods
        /// </summary>
        public static readonly List<ModEntry> modEntries = new List<ModEntry>();

        /// <summary>
        /// Path to Mods folder
        /// </summary>
        public static string modsPath { get; private set; }

        /// <summary>
        /// [0.26.0]
        /// </summary>
        public delegate void ToggleModsListen(ModEntry modEntry, bool result);

        /// <summary>
        /// [0.26.0]
        /// </summary>
        public static event ToggleModsListen toggleModsListen;

        /// <summary>
        /// Does the OnSessionStart support [0.27.0]
        /// </summary>
        public static bool IsSupportOnSessionStart => !string.IsNullOrEmpty(Config.SessionStartPoint);

        /// <summary>
        /// Does the OnSessionStop support [0.27.0]
        /// </summary>
        public static bool IsSupportOnSessionStop => !string.IsNullOrEmpty(Config.SessionStopPoint);

        [Obsolete("Please use modsPath!!!!This is compatible with mod of ver before 0.13")]
        public static string OldModsPath = "";

        internal static Param Params { get; set; } = new Param();
        internal static InstallerParam InstallerParams { get; set; } = new InstallerParam();
        internal static GameInfo Config { get; set; } = new GameInfo();

        internal static bool started;
        internal static bool initialized;

        /// <summary>A MelonLoader melon or BepInEx plugin, listed read-only in the Mods tab.</summary>
        internal sealed class ExternalMod
        {
            // Detail shows as "Detail by Author" when there is an author, and Problem is a message key with ProblemArg
            // as its {{name}}; both are translated when drawn.
            public readonly string Loader, Name, Version, Detail, Problem, Author, ProblemArg;
            public readonly Assembly Assembly;

            public ExternalMod(string loader, string name, string version, string detail, string problem, string author = null, string problemArg = null, Assembly assembly = null)
            {
                Loader = loader;
                Name = name ?? "";
                Version = version;
                Detail = detail;
                Problem = problem;
                Author = author;
                ProblemArg = problemArg;
                Assembly = assembly;
            }
        }

        // Filled once at startup, grouped by loader. Lives on UnityModManager so headless games never touch UI.
        internal static readonly List<ExternalMod> externalMods = new List<ExternalMod>();

        internal static void TickUpdate(float deltaTime)
        {
            foreach (var mod in modEntries)
            {
                if (mod.Active && mod.OnUpdate != null)
                {
                    try
                    {
                        mod.OnUpdate.Invoke(mod, deltaTime);
                    }
                    catch (Exception e)
                    {
                        mod.Logger.LogException("OnUpdate", e);
                    }
                }
            }
        }

        internal static void TickFixedUpdate(float deltaTime)
        {
            foreach (var mod in modEntries)
            {
                if (mod.Active && mod.OnFixedUpdate != null)
                {
                    try
                    {
                        mod.OnFixedUpdate.Invoke(mod, deltaTime);
                    }
                    catch (Exception e)
                    {
                        mod.Logger.LogException("OnFixedUpdate", e);
                    }
                }
            }
        }

        internal static void TickLateUpdate(float deltaTime)
        {
            foreach (var mod in modEntries)
            {
                if (mod.Active && mod.OnLateUpdate != null)
                {
                    try
                    {
                        mod.OnLateUpdate.Invoke(mod, deltaTime);
                    }
                    catch (Exception e)
                    {
                        mod.Logger.LogException("OnLateUpdate", e);
                    }
                }
            }

            Logger.Watcher(deltaTime);
        }

#if IL2CPP
        internal static string Il2CppGameRoot { get; private set; }
        internal static string Il2CppInteropDir { get; private set; }
        internal static string Il2CppDir => Path.GetDirectoryName(typeof(UnityModManager).Assembly.Location);
        // On IL2CPP, UnityModManager.dll lives under UnityModManager/il2cpp/; shared assets (fonts, lang, Params.xml, Log.txt) sit in the parent folder.
        internal static string ManagerDir => string.Equals(Path.GetFileName(Il2CppDir), "il2cpp", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(Il2CppDir)
            : Il2CppDir;
        internal static string GameRootDir => !string.IsNullOrEmpty(Il2CppGameRoot)
            ? Il2CppGameRoot
            : Path.GetDirectoryName(ManagerDir);

        internal static bool IsUiSupported()
        {
            return IsUnityModuleAvailable("UnityEngine.GUI", "UnityEngine.IMGUIModule")
                && IsUnityModuleAvailable("UnityEngine.Font", "UnityEngine.TextRenderingModule");
        }

        private static bool IsUnityModuleAvailable(string typeName, string moduleName)
        {
            try
            {
                if (Type.GetType($"{typeName}, {moduleName}", false) != null
                    || Type.GetType($"{typeName}, UnityEngine", false) != null)
                    return true;
                var asm = Assembly.Load(moduleName);
                return asm?.GetType(typeName, false) != null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Entrypoint called by NeoUMM.Il2Cpp.Bootstrap once Il2CppInterop and the Unity main thread are ready.
        /// </summary>
        public static void StartIl2Cpp(string gameRoot, string interopDir, string unityVersion)
        {
            if (initialized || started)
                return;

            try
            {
                Il2CppGameRoot = gameRoot;
                Il2CppInteropDir = interopDir;
                bootClock = System.Diagnostics.Stopwatch.StartNew();
                initialized = true;

                Logger.Clear();
                Prepare();
                Logger.Log("Runtime: IL2CPP (.NET 6).");

                Config = GameInfo.Load();
                if (Config == null)
                {
                    Logger.Error("Cancel start due to missing config.");
                    Logger.WriteBuffers();
                    return;
                }

                ParseMods();
                Params.ReadModParams();

                var verText = !string.IsNullOrEmpty(unityVersion) ? unityVersion : SafeProductOrVersion(() => Application.unityVersion);
                UnityModManager.unityVersion = ParseVersion(verText);
                Logger.Log($"Unity Engine: {UnityModManager.unityVersion}.");

                if (string.IsNullOrEmpty(Config.Name))
                    Config.Name = SafeProductOrVersion(() => Application.productName) ?? "";

                Logger.Log($"Game: {Config.Name}.");
                Logger.NativeLog($"IsSupportOnSessionStart: {IsSupportOnSessionStart}.");
                Logger.NativeLog($"IsSupportOnSessionStop: {IsSupportOnSessionStop}.");

                KeyBinding.Initialize();
                AttachHarmonyLogger();

                Start();
                Logger.WriteBuffers();

                if (!TryStartUi())
                {
                    TryStartHeadlessTicker();
                }
                Logger.WriteBuffers();
            }
            catch (Exception e)
            {
                Logger.LogException("StartIl2Cpp", e);
                Logger.WriteBuffers();
            }
        }

        private static bool TryStartUi()
        {
            if (!IsUiSupported())
            {
                Logger.Log("UnityEngine.IMGUIModule or UnityEngine.TextRenderingModule is missing or stripped in this game; skipping in-game UI. Mods will continue running.", "[Manager] [Warning] ");
                return false;
            }
            try
            {
                return LoadUiNoInlining();
            }
            catch (Exception e)
            {
                Logger.LogException("UI.Load", e);
                return false;
            }
        }

        // Kept out of StartIl2Cpp/TryStartUi so JIT never loads UI (and its IMGUI/TextRendering fields) on stripped games.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool LoadUiNoInlining()
        {
            try
            {
                Il2CppCompat.Apply();
            }
            catch (Exception e)
            {
                // A game whose IMGUI differs from what the replacements expect still gets the UI it can draw.
                Logger.Log($"Could not restore stripped IMGUI members ({e.GetType().Name}: {e.Message}).", "[Manager] [Warning] ");
            }
            if (!UI.Load())
                return false;
            UI.Instance?.FirstLaunch();
            return true;
        }

        private static void TryStartHeadlessTicker()
        {
            try
            {
                if (!ClassInjector.IsTypeRegisteredInIl2Cpp<HeadlessTicker>())
                    ClassInjector.RegisterTypeInIl2Cpp<HeadlessTicker>();
                var go = new GameObject { name = typeof(HeadlessTicker).FullName };
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                go.AddComponent(Il2CppType.Of<HeadlessTicker>());
            }
            catch (Exception e)
            {
                Logger.Log($"Could not start headless mod ticker ({e.GetType().Name}: {e.Message}).", "[Manager] [Warning] ");
            }
        }

        // CoreModule-only MonoBehaviour used when IMGUI/TextRendering are stripped so mods still tick and logs flush.
        private sealed class HeadlessTicker : MonoBehaviour
        {
            public HeadlessTicker(IntPtr ptr) : base(ptr) { }

            private void Awake() => DontDestroyOnLoad(this);

            private void Update() => TickUpdate(Time.deltaTime);

            private void FixedUpdate() => TickFixedUpdate(Time.fixedDeltaTime);

            private void LateUpdate() => TickLateUpdate(Time.deltaTime);

            private void OnDestroy()
            {
                Logger.Log("Destroying when exit.");
                SaveSettingsAndParams();
                Logger.WriteBuffers();
            }
        }

        private static string SafeProductOrVersion(Func<string> getter)
        {
            try
            {
                return getter();
            }
            catch
            {
                return null;
            }
        }
#else
        internal static string ManagerDir => Path.GetDirectoryName(typeof(UnityModManager).Assembly.Location);
        internal static string GameRootDir => Path.GetDirectoryName(ManagerDir);
#endif

        private static bool harmonyLoggerAttached;

        private static void AttachHarmonyLogger()
        {
            if (harmonyLoggerAttached)
                return;
            harmonyLoggerAttached = true;
            // Mods built for MelonLoader or BepInEx log through HarmonyX's logger.
            HarmonyLib.Tools.Logger.MessageReceived += (sender, e) =>
            {
                if (e.LogChannel == HarmonyLib.Tools.Logger.LogChannel.Error)
                    Logger.Error(e.Message, "[Harmony] [Error] ");
                else
                    Logger.Log(e.Message, "[Harmony] ");
            };
        }

        /// <summary>
        /// Time since the Doorstop entry. Null when started by an injected game assembly.
        /// </summary>
        internal static System.Diagnostics.Stopwatch bootClock;
        static System.Threading.Thread mainThread;
        // Boot first: the main thread waits for it before the first assembly it loads.
        static System.Threading.Thread[] prepareThreads;
        static string hookAssembly;
        static int countMods;

        public static void Main()
        {
            // Doorstop entry: Mono is up, but Unity hasn't loaded game assemblies and its API is unusable.
            if (bootClock != null)
                return;

            bootClock = System.Diagnostics.Stopwatch.StartNew();
            Logger.Clear();
            AppDomain.CurrentDomain.AssemblyResolve += CurrentDomain_AssemblyResolve;
            // Unity waits for this method, then spends about half a second initializing the engine before loading game
            // assemblies. Everything else happens in parallel, even reading the config (~75 ms of first-use XML, JSON and Regex).
            mainThread = System.Threading.Thread.CurrentThread;
            // The engine assembly is usually loaded already (this one references it), none of its code run yet.
            hookAssembly = Injector.EngineAssembly();
            engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.ManifestModule.Name == hookAssembly);
            prepareThreads = new[] { new System.Threading.Thread(Boot), new System.Threading.Thread(Prepare), new System.Threading.Thread(HookEngine) };
            foreach (var thread in prepareThreads)
            {
                thread.IsBackground = true;
                thread.Start();
            }
            AppDomain.CurrentDomain.AssemblyLoad += OnLoad;
        }

        static Assembly engine;
        static bool hooked;

        static void Boot()
        {
            try
            {
                Config = GameInfo.Load();
            }
            catch (Exception e)
            {
                // An exception escaping a thread would end the game; without a config, mods just don't start.
                Logger.LogException("Boot", e);
                Config = null;
                return;
            }
            ParseMods();
        }

        static void OnLoad(object sender, AssemblyLoadEventArgs args)
        {
            // Unity loads the hook assembly on its main thread; other threads (the boot thread included) never need to wait.
            if (System.Threading.Thread.CurrentThread != mainThread)
                return;
            prepareThreads[0].Join();
            prepareThreads[2].Join();
            if (Config == null || hooked)
            {
                AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
                return;
            }
            // The engine assembly loads now, or did before without a place to hook: mods then start with the first scene.
            var isEngine = args.LoadedAssembly.ManifestModule.Name == hookAssembly;
            if (engine == null && !isEngine)
                return;

            AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
            if (!isEngine || !(hooked = Injector.Hook(args.LoadedAssembly)))
                Injector.Run(true);
        }

        /// <summary>
        /// Work that needs neither the Unity API nor the main thread.
        /// </summary>
        static void Prepare()
        {
            try
            {
                Logger.Log($"Initialize.");
                Logger.Log($"Version: {version}.");
                Logger.Log($"OS: {Environment.OSVersion} {Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE")}.");
                Logger.Log($"Net Framework: {Environment.Version}.");

                // Also warms up XmlSerializer for the mods' own ModSettings.
                Params = Param.Load();
                InstallerParams = InstallerParam.Load();
            }
            catch (Exception e)
            {
                Logger.LogException("Prepare", e);
            }
        }

        /// <summary>
        /// Hooks the engine where mods start, off the main thread: it pays Harmony's first-use cost (assembly load,
        /// MonoMod init, JIT of the patch pipeline), a few hundred ms. Without the engine yet, it only pays that cost.
        /// </summary>
        static void HookEngine()
        {
            try
            {
                if (engine != null)
                {
                    hooked = Injector.Hook(engine);
                    return;
                }
                new HarmonyLib.Harmony(nameof(UnityModManager)).Patch(typeof(UnityModManager).GetMethod(nameof(WarmUpTarget), BindingFlags.Static | BindingFlags.NonPublic), new HarmonyLib.HarmonyMethod(typeof(UnityModManager).GetMethod(nameof(WarmUpPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                Logger.LogException("HookEngine", e);
            }
        }

        static void WarmUpTarget() { }
        static void WarmUpPrefix() { }

        public static bool Initialize()
        {
            if (initialized)
                return true;

            initialized = true;

            if (prepareThreads != null)
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                foreach (var thread in prepareThreads)
                    thread.Join();
                Logger.NativeLog($"Waited {waited.ElapsedMilliseconds} ms for preparation.");
                if (Config == null)
                    return false;
            }
            else
            {
                // Started by an injected game assembly instead of Doorstop.
                Logger.Clear();
                AppDomain.CurrentDomain.AssemblyResolve += CurrentDomain_AssemblyResolve;
                Config = GameInfo.Load();
                if (Config == null)
                    return false;
                Prepare();
                ParseMods();
            }

            Params.ReadModParams();

            unityVersion = ParseVersion(Application.unityVersion);
            Logger.Log($"Unity Engine: {unityVersion}.");

            if (string.IsNullOrEmpty(Config.Name))
                Config.Name = Application.productName;

            Logger.Log($"Game: {Config.Name}.");
            Logger.NativeLog($"IsSupportOnSessionStart: {IsSupportOnSessionStart}.");
            Logger.NativeLog($"IsSupportOnSessionStop: {IsSupportOnSessionStop}.");

            KeyBinding.Initialize();

            AttachHarmonyLogger();

            return true;
        }

        static readonly object loadedAssembliesLock = new object();
        static Dictionary<string, Assembly> loadedByFullName;
        static Dictionary<string, Assembly> loadedBySimpleName;

        static void EnsureLoadedAssemblyCache()
        {
            if (loadedByFullName != null)
                return;
            lock (loadedAssembliesLock)
            {
                if (loadedByFullName != null)
                    return;
                var byFull = new Dictionary<string, Assembly>(StringComparer.Ordinal);
                var bySimple = new Dictionary<string, Assembly>(StringComparer.Ordinal);
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    IndexLoadedAssembly(byFull, bySimple, a);
                loadedBySimpleName = bySimple;
                loadedByFullName = byFull;
            }
        }

        static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            var a = args?.LoadedAssembly;
            if (a == null)
                return;
            lock (loadedAssembliesLock)
            {
                if (loadedByFullName != null && loadedBySimpleName != null)
                    IndexLoadedAssembly(loadedByFullName, loadedBySimpleName, a);
            }
        }

        static void IndexLoadedAssembly(Dictionary<string, Assembly> byFull, Dictionary<string, Assembly> bySimple, Assembly a)
        {
            if (a == null)
                return;
            var full = a.FullName;
            if (!string.IsNullOrEmpty(full) && !byFull.ContainsKey(full))
                byFull[full] = a;
            var simple = GetSimpleAssemblyName(full) ?? a.GetName().Name;
            if (!string.IsNullOrEmpty(simple) && !bySimple.ContainsKey(simple))
                bySimple[simple] = a;
        }

        static string GetSimpleAssemblyName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName))
                return null;
            var comma = fullName.IndexOf(',');
            return comma >= 0 ? fullName.Substring(0, comma) : fullName;
        }

        internal static Assembly FindLoadedAssemblyByFullName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName))
                return null;
            EnsureLoadedAssemblyCache();
            lock (loadedAssembliesLock)
            {
                return loadedByFullName.TryGetValue(fullName, out var asm) ? asm : null;
            }
        }

        internal static Assembly FindLoadedAssemblyByName(string simpleName)
        {
            if (string.IsNullOrEmpty(simpleName))
                return null;
            EnsureLoadedAssemblyCache();
            lock (loadedAssembliesLock)
            {
                return loadedBySimpleName.TryGetValue(simpleName, out var asm) ? asm : null;
            }
        }

        private static Assembly CurrentDomain_AssemblyResolve(object sender, ResolveEventArgs args)
        {
            var assembly = FindLoadedAssemblyByFullName(args.Name);
            if (assembly != null)
            {
                return assembly;
            }

            string filename = null;
            if (args.Name.StartsWith("MelonLoader,"))
            {
                // Mods built for any MelonLoader version get the one already loaded, which is MelonLoader itself when installed.
                assembly = FindLoadedAssemblyByName("MelonLoader");
                if (assembly != null)
                    return assembly;
                filename = "MelonLoader.dll";
            }
            else if (args.Name.StartsWith("BepInEx,"))
            {
                assembly = FindLoadedAssemblyByName("BepInEx");
                if (assembly != null)
                    return assembly;
                filename = "BepInEx.dll";
            }
            else if (args.Name.StartsWith("0Harmony12"))
            {
                filename = "0Harmony12.dll";
            }
            else if (args.Name.StartsWith("0Harmony, Version=2."))
            {
                filename = "0Harmony.dll";
            }
            else
            {
                // HarmonyX IL manipulators: the runner and the MonoMod.Utils/Mono.Cecil that HarmonyX mods compile against.
                // Any version already loaded serves every mod, so they all share one set of types.
                // dnlib: UMM used to load it before any mod ran, and mods still reference its copy instead of shipping one.
                var name = GetSimpleAssemblyName(args.Name);
                if (name == "0Harmony.ILManipulators" || name == "MonoMod.Utils" || name == "Mono.Cecil" || name == "dnlib")
                {
                    assembly = FindLoadedAssemblyByName(name);
                    if (assembly != null)
                        return assembly;
                    filename = name + ".dll";
                }
            }

            if (filename != null)
            {
                string filepath = Path.Combine(Path.GetDirectoryName(typeof(UnityModManager).Assembly.Location), filename);
                if (File.Exists(filepath))
                {
                    try
                    {
                        return Assembly.LoadFile(filepath);
                    }
                    catch (Exception e)
                    {
                        Logger.Error(e.ToString());
                    }
                }
            }

            return null;
        }

        public static void Start()
        {
            if (started)
                return;

            try
            {
                _Start();
            }
            catch (Exception e)
            {
#if IL2CPP
                Logger.LogException("Start", e);
#else
                Debug.LogException(e);
#endif
                OpenUnityFileLog();
            }
        }

        // Mods allocate a lot while loading, mostly in Harmony, and the GC would run dozens of times over it. It is off
        // from the first mod to the last, through Unity's GarbageCollector (2018.3+), if nothing else set the mode.
#if !IL2CPP
        private static PropertyInfo gcMode;
#endif

        private static bool PauseGC()
        {
#if IL2CPP
            return false;
#else
            try
            {
                gcMode = (Type.GetType("UnityEngine.Scripting.GarbageCollector, UnityEngine.CoreModule") ?? Type.GetType("UnityEngine.Scripting.GarbageCollector, UnityEngine"))?.GetProperty("GCMode");
                if (gcMode == null || Convert.ToInt32(gcMode.GetValue(null, null)) != 1) // Enabled
                    return false;
                gcMode.SetValue(null, Enum.ToObject(gcMode.PropertyType, 0), null); // Disabled
                return true;
            }
            catch (Exception e)
            {
                Logger.Log($"Could not pause the GC while loading: {e.Message}");
                return false;
            }
#endif
        }

        private static void ResumeGC()
        {
#if !IL2CPP
            // A mod that set the mode meanwhile keeps its setting.
            if (Convert.ToInt32(gcMode.GetValue(null, null)) == 0)
                gcMode.SetValue(null, Enum.ToObject(gcMode.PropertyType, 1), null);
            Logger.Log($"GC was paused while loading; heap {GC.GetTotalMemory(false) >> 20} MB.");
#endif
        }

        private static void _Start()
        {
            if (!Initialize())
            {
                Logger.Log($"Cancel start due to an error.");
                OpenUnityFileLog();
                return;
            }

            Logger.Log($"Starting.");
            if (Installer.BootLog != null)
                Logger.Log("Installer: " + Installer.BootLog);

            started = true;

            GameScripts.Init();

            GameScripts.OnBeforeLoadMods();

            var gcPaused = PauseGC();
            try
            {
                Melons.StartPlugins();

                if (modEntries.Count > 0)
                {
                    Logger.Log($"Loading mods.");
                    foreach (var mod in modEntries)
                    {
                        if (!mod.Enabled)
                        {
                            mod.Logger.Log("To skip (disabled).");
                        }
                        else
                        {
                            mod.Active = true;
                        }
                    }
                }

                Melons.StartMods();

                BepInExPlugins.Start();
            }
            finally
            {
                if (gcPaused)
                    ResumeGC();
            }

            Logger.Log($"Finish. Successful loaded {modEntries.Count(x => !x.ErrorOnLoading)}/{countMods} mods.".ToUpperInvariant());
            if (bootClock != null)
                Logger.Log($"Ready in {bootClock.ElapsedMilliseconds} ms since Doorstop entry.");
            Console.WriteLine();

            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(x => x.ManifestModule.Name == "UnityModManager.dll");
            if (assemblies.Count() > 1)
            {
                Logger.Error($"Detected extra copies of UMM.");
                foreach (var ass in assemblies)
                {
#if IL2CPP
                    Logger.Log($"- {ass.Location}");
#else
                    Logger.Log($"- {ass.CodeBase}");
#endif
                }
                Console.WriteLine();
            }
            Console.WriteLine();

            GameScripts.OnAfterLoadMods();
        }

        /// <summary>
        /// Reads Info.json of every mod and sorts them. Runs off the main thread.
        /// </summary>
        static void ParseMods()
        {
            try
            {
#if IL2CPP
                var baseDir = !string.IsNullOrEmpty(Il2CppGameRoot) ? Il2CppGameRoot : Environment.CurrentDirectory;
#else
                var baseDir = Environment.CurrentDirectory;
#endif
                modsPath = Path.Combine(baseDir, Config.ModsDirectory);
                if (!Directory.Exists(modsPath))
                {
                    var parentDir = Path.GetDirectoryName(baseDir);
                    var modsPath2 = string.IsNullOrEmpty(parentDir) ? null : Path.Combine(parentDir, Config.ModsDirectory);

                    if (modsPath2 != null && Directory.Exists(modsPath2))
                    {
                        modsPath = modsPath2;
                    }
                    else
                    {
                        Directory.CreateDirectory(modsPath);
                    }
                }

                Logger.Log($"Mods path: {modsPath}.");
#pragma warning disable 0618
                OldModsPath = modsPath;
#pragma warning restore 0618

                ReadModsFolder();
            }
            catch (Exception e)
            {
                Logger.LogException("ParseMods", e);
            }
        }

        static void ReadModsFolder()
        {
            if (Directory.Exists(modsPath))
            {
                Logger.Log($"Parsing mods.");

                Dictionary<string, ModEntry> mods = new Dictionary<string, ModEntry>();

                foreach (string dir in Directory.GetDirectories(modsPath))
                {
                    string jsonPath = Path.Combine(dir, Config.ModInfo);
                    if (!File.Exists(jsonPath))
                    {
                        jsonPath = Path.Combine(dir, Config.ModInfo.ToLowerInvariant());
                    }
                    if (File.Exists(jsonPath))
                    {
                        countMods++;
                        Logger.Log($"Reading file '{jsonPath}'.");
                        try
                        {
                            //ModInfo modInfo = JsonUtility.FromJson<ModInfo>(File.ReadAllText(jsonPath));
                            ModInfo modInfo = TinyJson.JSONParser.FromJson<ModInfo>(File.ReadAllText(jsonPath));
                            if (modInfo == null || string.IsNullOrEmpty(modInfo.Id))
                            {
                                Logger.Error($"Id is null.");
                                continue;
                            }
                            if (mods.ContainsKey(modInfo.Id))
                            {
                                Logger.Error($"Id '{modInfo.Id}' already uses another mod.");
                                continue;
                            }
                            if (string.IsNullOrEmpty(modInfo.AssemblyName))
                            {
                                if (File.Exists(Path.Combine(dir, modInfo.Id + ".dll")))
                                {
                                    modInfo.AssemblyName = modInfo.Id + ".dll";
                                }
                            }

                            mods.Add(modInfo.Id, new ModEntry(modInfo, dir + Path.DirectorySeparatorChar));
                        }
                        catch (Exception exception)
                        {
                            Logger.Error($"Error parsing file '{jsonPath}'.");
                            Logger.LogException(exception);
                            continue;
                        }
                    }
                    else
                    {
                        //Logger.Log($"File not found '{jsonPath}'.");
                    }
                }

                if (mods.Count > 0)
                {
                    Logger.Log($"Sorting mods.");
                    TopoSort(mods);
                }
            }
            else
            {
                Logger.Log($"Directory '{modsPath}' not exists.");
            }
        }

        private static void DFS(string id, Dictionary<string, ModEntry> mods, HashSet<string> visited)
        {
            // Marked before recursing so a dependency cycle terminates instead of overflowing the stack.
            if (!visited.Add(id))
            {
                return;
            }
            foreach (var req in mods[id].Requirements.Keys)
            {
                if (mods.ContainsKey(req))
                    DFS(req, mods, visited);
            }
            foreach (var req in mods[id].LoadAfter)
            {
                if (mods.ContainsKey(req))
                    DFS(req, mods, visited);
            }
            modEntries.Add(mods[id]);
        }

        private static void TopoSort(Dictionary<string, ModEntry> mods)
        {
            var visited = new HashSet<string>();
            foreach (var id in mods.Keys)
            {
                DFS(id, mods, visited);
            }
        }

        public static ModEntry FindMod(string id)
        {
            return modEntries.FirstOrDefault(x => x.Info.Id == id);
        }

        public static Version GetVersion()
        {
            return version;
        }

        public static void SaveSettingsAndParams()
        {
            Params.Save();
            foreach (var mod in modEntries)
            {
                if (mod.Active && mod.OnSaveGUI != null)
                {
                    try
                    {
                        mod.OnSaveGUI(mod);
                    }
                    catch (Exception e)
                    {
                        mod.Logger.LogException("OnSaveGUI", e);
                    }
                }
            }
            Melons.SavePreferences();
        }
    }

    /// <summary>
    /// Copies a value from an old assembly to a new one [0.14.0]
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public class SaveOnReloadAttribute : Attribute
    {
    }

    /// <summary>
    /// Allows reloading [0.14.1]
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class EnableReloadingAttribute : Attribute
    {
    }
}
