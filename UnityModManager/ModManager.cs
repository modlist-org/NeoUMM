using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        private static readonly Version VER_0 = new Version();
        private static readonly Version VER_0_13 = new Version(0, 13);
        private static readonly Version VER_2018_2 = new Version(2018, 2);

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
        /// [0.28.0]
        /// </summary>
        internal static readonly List<TextureReplacer.Skin> allSkins = new List<TextureReplacer.Skin>();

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
            prepareThreads = new[] { new System.Threading.Thread(Boot), new System.Threading.Thread(Prepare), new System.Threading.Thread(WarmUpHarmony) };
            foreach (var thread in prepareThreads)
            {
                thread.IsBackground = true;
                thread.Start();
            }
            AppDomain.CurrentDomain.AssemblyLoad += OnLoad;
        }

        static void Boot()
        {
            try
            {
                Config = GameInfo.Load();
                if (Config == null)
                    return;

                hookAssembly = Injector.ResolveStartingPoint();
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
            if (Config == null)
            {
                AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
                return;
            }
            if (args.LoadedAssembly.ManifestModule.Name != hookAssembly)
                return;

            AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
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
        /// Pays Harmony's first-use cost (assembly load, MonoMod init, JIT of the patch pipeline) off the main thread.
        /// </summary>
        static void WarmUpHarmony()
        {
            try
            {
                new HarmonyLib.Harmony(nameof(UnityModManager)).Patch(typeof(UnityModManager).GetMethod(nameof(WarmUpTarget), BindingFlags.Static | BindingFlags.NonPublic), new HarmonyLib.HarmonyMethod(typeof(UnityModManager).GetMethod(nameof(WarmUpPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                Logger.LogException("WarmUpHarmony", e);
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

            // Mods built for MelonLoader or BepInEx log through HarmonyX's logger.
            HarmonyLib.Tools.Logger.MessageReceived += (sender, e) =>
            {
                if (e.LogChannel == HarmonyLib.Tools.Logger.LogChannel.Error)
                    Logger.Error(e.Message, "[Harmony] [Error] ");
                else
                    Logger.Log(e.Message, "[Harmony] ");
            };

            return true;
        }

        private static Assembly CurrentDomain_AssemblyResolve(object sender, ResolveEventArgs args)
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.FullName == args.Name);
            if (assembly != null)
            {
                return assembly;
            }

            string filename = null;
            if (args.Name.StartsWith("MelonLoader,"))
            {
                // Mods built for any MelonLoader version get the one already loaded, which is MelonLoader itself when installed.
                assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "MelonLoader");
                if (assembly != null)
                    return assembly;
                filename = "MelonLoader.dll";
            }
            else if (args.Name.StartsWith("BepInEx,"))
            {
                assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "BepInEx");
                if (assembly != null)
                    return assembly;
                filename = "BepInEx.dll";
            }
            else if (args.Name.StartsWith("0Harmony12"))
            {
                filename = "0Harmony12.dll";
            }
            else if (args.Name.StartsWith("0Harmony, Version=1.") || args.Name.StartsWith("0Harmony-1.2"))
            {
                filename = "0Harmony-1.2.dll";
            }
            else if (args.Name.StartsWith("0Harmony, Version=2."))
            {
                filename = "0Harmony.dll";
            }
            else
            {
                // HarmonyX IL manipulators: the runner and the MonoMod.Utils/Mono.Cecil that HarmonyX mods compile against.
                // Any version already loaded serves every mod, so they all share one set of types.
                var name = args.Name.Split(',')[0];
                if (name == "0Harmony.ILManipulators" || name == "MonoMod.Utils" || name == "Mono.Cecil")
                {
                    assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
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
                Debug.LogException(e);
                OpenUnityFileLog();
            }
        }

        // Mods allocate a lot while loading, mostly in Harmony, and the GC would run dozens of times over it. It is off
        // from the first mod to the last, through Unity's GarbageCollector (2018.3+), if nothing else set the mode.
        private static PropertyInfo gcMode;

        private static bool PauseGC()
        {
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
        }

        private static void ResumeGC()
        {
            // A mod that set the mode meanwhile keeps its setting.
            if (Convert.ToInt32(gcMode.GetValue(null, null)) == 0)
                gcMode.SetValue(null, Enum.ToObject(gcMode.PropertyType, 1), null);
            Logger.Log($"GC was paused while loading; heap {GC.GetTotalMemory(false) >> 20} MB.");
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

            started = true;

            ParseGameVersion();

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

            //ApplySkins();

            Logger.Log($"Finish. Successful loaded {modEntries.Count(x => !x.ErrorOnLoading)}/{countMods} mods.".ToUpper());
            if (bootClock != null)
                Logger.Log($"Ready in {bootClock.ElapsedMilliseconds} ms since Doorstop entry.");
            Console.WriteLine();

            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(x => x.ManifestModule.Name == "UnityModManager.dll");
            if (assemblies.Count() > 1)
            {
                Logger.Error($"Detected extra copies of UMM.");
                foreach (var ass in assemblies)
                {
                    Logger.Log($"- {ass.CodeBase}");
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
                modsPath = Path.Combine(Environment.CurrentDirectory, Config.ModsDirectory);
                if (!Directory.Exists(modsPath))
                {
                    var modsPath2 = Path.Combine(Path.GetDirectoryName(Environment.CurrentDirectory), Config.ModsDirectory);

                    if (Directory.Exists(modsPath2))
                    {
                        modsPath = modsPath2;
                    }
                    else
                    {
                        Directory.CreateDirectory(modsPath);
                    }
                }

                Logger.Log($"Mods path: {modsPath}.");
                OldModsPath = modsPath;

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
                        jsonPath = Path.Combine(dir, Config.ModInfo.ToLower());
                    }
                    ModEntry modEntry;
                    if (File.Exists(jsonPath))
                    {
                        countMods++;
                        Logger.Log($"Reading file '{jsonPath}'.");
                        try
                        {
                            //ModInfo modInfo = JsonUtility.FromJson<ModInfo>(File.ReadAllText(jsonPath));
                            ModInfo modInfo = TinyJson.JSONParser.FromJson<ModInfo>(File.ReadAllText(jsonPath));
                            if (string.IsNullOrEmpty(modInfo.Id))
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

                            modEntry = new ModEntry(modInfo, dir + Path.DirectorySeparatorChar);
                            mods.Add(modInfo.Id, modEntry);
                        }
                        catch (Exception exception)
                        {
                            Logger.Error($"Error parsing file '{jsonPath}'.");
                            Logger.LogException(exception);
                            continue;
                        }

                        var trFolder = Path.Combine(dir, "TextureReplacer");
                        if (Directory.Exists(trFolder))
                        {
                            foreach (string skinDir in Directory.GetDirectories(trFolder))
                            {
                                try
                                {
                                    string trJsonPath = Path.Combine(skinDir, "skin.json");
                                    TextureReplacer.Skin skin;
                                    if (File.Exists(trJsonPath))
                                    {
                                        skin = TinyJson.JSONParser.FromJson<TextureReplacer.Skin>(File.ReadAllText(trJsonPath));
                                    }
                                    else
                                    {
                                        skin = new TextureReplacer.Skin() { Name = new DirectoryInfo(skinDir).Name };
                                    }
                                    skin.modEntry = modEntry;
                                    skin.textures = new Dictionary<string, TextureReplacer.Skin.texture>();
                                    modEntry.Skins.Add(skin);

                                    foreach (string file in Directory.GetFiles(skinDir))
                                    {
                                        if (file.EndsWith("skin.json"))
                                        {
                                        }
                                        else if (file.EndsWith(".png") || file.EndsWith(".jpg"))
                                        {
                                            skin.textures[Path.GetFileNameWithoutExtension(file)] = new TextureReplacer.Skin.texture { Path = file };
                                        }
                                        else
                                        {
                                            Logger.Log($"Unsupported file format for '{file}'.");
                                        }
                                    }
                                }
                                catch (Exception exception)
                                {
                                    Logger.Error($"Error");
                                    Logger.LogException(exception);
                                }
                            }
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

        static MethodInfo GetTexturePropertyNames = typeof(Material).GetMethod("GetTexturePropertyNames", new Type[] { typeof(List<string>) });
        static List<string> texturePropertyNames = new List<string>();

        internal static void ApplySkins()
        {
            if (unityVersion < VER_2018_2)
                return;

            Logger.Log($"Replacing textures.");

            var materials = Resources.FindObjectsOfTypeAll<Material>();

            foreach (var skin in allSkins)
            {
                if (skin.Conditions.IsEmpty)
                {
                    foreach(var mat in materials)
                    {
                        texturePropertyNames.Clear();
                        GetTexturePropertyNames.Invoke(mat, new object[] { texturePropertyNames });

                        foreach(var p in texturePropertyNames)
                        {
                            var tex = mat.GetTexture(p);
                            if (tex && !string.IsNullOrEmpty(tex.name) && tex is Texture2D tex2d)
                            {
                                foreach(var kv in skin.textures)
                                {
                                    if (tex.name == kv.Key)
                                    {
                                        mat.SetTexture(p, kv.Value.Texture);
                                        Logger.Log($"Replaced texture '{tex.name}' in material '{mat.name}'.");
                                        if (!kv.Value.Previous)
                                            kv.Value.Previous = tex2d;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        private static void ParseGameVersion()
        {
            if (string.IsNullOrEmpty(Config.GameVersionPoint)) return;

            try
            {
                Logger.Log("Start parsing game version.");

                var version = TryGetValueFromDllPoint(Config.GameVersionPoint)?.ToString();
                if (version == null) return;

                Logger.Log($"Found game version string: '{version}'.");

                gameVersion = ParseVersion(version);
                Logger.Log($"Game version detected as '{gameVersion}'.");
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                OpenUnityFileLog();
            }
        }

        private static object TryGetValueFromDllPoint(string point)
        {
            var regex = new Regex(@"^\[(.+\.dll)\](\w+)((?:\.\w+(?:\(\))?)+)$", RegexOptions.IgnoreCase);
            var match = regex.Match(point);

            if (!match.Success)
            {
                Logger.Error($"Malformed DLL point: '{point}'");
                return null;
            }

            var dll = match.Groups[1].Value;
            var path = match.Groups[2].Value;
            var subpaths = match.Groups[3].Value.Trim('.').Split('.');

            var asm = Assembly.Load(dll);
            if (asm == null)
            {
                Logger.Error($"File '{dll}' not found.");
                return null;
            }

            Type cls = asm.GetType(path);
            var i = 0;

            for (; i < subpaths.Length; i++)
            {
                var pathElement = subpaths[i];

                if (pathElement.EndsWith("()")) break;

                path += "." + pathElement;
                var newCls = asm.GetType(path);
                if (newCls != null) cls = newCls;
                else if (cls != null) break;
            }

            if (cls == null)
            {
                Logger.Error($"No class found at '{path}'");
                return null;
            }
            else if (i == subpaths.Length)
            {
                Logger.Error($"Could not provide a value because '{path}' is a type");
                return null;
            }

            object instance = null;

            for (var first = i; i < subpaths.Length; i++)
            {
                var pathElement = subpaths[i];

                if (pathElement.EndsWith("()"))
                {
                    pathElement = pathElement.Substring(0, pathElement.Length - 2);
                }

                if (!GetValueFromMember(cls, ref instance, pathElement, i == first)) return null;

                if (instance == null)
                {
                    Logger.Error($"'{cls.FullName}.{pathElement}' returned null");
                    return null;
                }

                cls = instance.GetType();
            }

            return instance;
        }

        private static bool GetValueFromMember(Type cls, ref object instance, string name, bool _static)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | (_static ? BindingFlags.Static : BindingFlags.FlattenHierarchy | BindingFlags.Instance);

            var field = cls.GetField(name, flags);
            if (field != null)
            {
                instance = field.GetValue(instance);
                return true;
            }

            var property = cls.GetProperty(name, flags);
            if (property != null)
            {
                instance = property.GetValue(instance, null);
                return true;
            }

            var method = cls.GetMethod(name, flags, null, Type.EmptyTypes, null);
            if (method != null)
            {
                instance = method.Invoke(instance, null);
                return true;
            }

            Logger.Error($"Class '{cls.FullName}' does not have a {(_static ? "static" : "non-static")} member '{name}'");
            return false;
        }

        private static void DFS(string id, Dictionary<string, ModEntry> mods)
        {
            if (modEntries.Any(m => m.Info.Id == id))
            {
                return;
            }
            foreach (var req in mods[id].Requirements.Keys)
            {
                if (mods.ContainsKey(req))
                    DFS(req, mods);
            }
            foreach (var req in mods[id].LoadAfter)
            {
                if (mods.ContainsKey(req))
                    DFS(req, mods);
            }
            modEntries.Add(mods[id]);
        }

        private static void TopoSort(Dictionary<string, ModEntry> mods)
        {
            foreach (var id in mods.Keys)
            {
                DFS(id, mods);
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
