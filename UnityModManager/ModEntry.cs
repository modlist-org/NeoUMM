using dnlib.DotNet;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class ModEntry
        {
            public readonly ModInfo Info;

            /// <summary>
            /// Path to mod folder
            /// </summary>
            public readonly string Path;

            Assembly mAssembly = null;
            public Assembly Assembly => mAssembly;

            /// <summary>
            /// Does the mod use a dll [0.26.0]
            /// </summary>
            public bool HasAssembly => !string.IsNullOrEmpty(Info.AssemblyName) || !string.IsNullOrEmpty(Info.EntryMethod);

            /// <summary>
            /// Version of a mod
            /// </summary>
            public readonly Version Version = null;

            /// <summary>
            /// Required UMM version
            /// </summary>
            public readonly Version ManagerVersion = null;

            /// <summary>
            /// Required game version [0.15.0]
            /// </summary>
            public readonly Version GameVersion = null;

            /// <summary>
            /// Not used
            /// </summary>
            public Version NewestVersion;

            /// <summary>
            /// Required mods
            /// </summary>
            public readonly Dictionary<string, Version> Requirements = new Dictionary<string, Version>();

            /// <summary>
            /// List of mods after which this mod should be loaded [0.22.5]
            /// </summary>
            public readonly List<string> LoadAfter = new List<string>();

            /// <summary>
            /// Displayed in UMM UI. Add <color></color> tag to change colors. Can be used when custom verification game version [0.15.0]
            /// </summary>
            public string CustomRequirements = String.Empty;

            public readonly ModLogger Logger = null;

            /// <summary>
            /// Hotkey for quick access to the mod content [0.28.2]
            /// </summary>
            public KeyBinding Hotkey = new KeyBinding();

            /// <summary>
            /// Not used
            /// </summary>
            public bool HasUpdate = false;

            //public ModSettings Settings = null;

            /// <summary>
            /// Show button to reload the mod [0.14.0]. NeoUMM reloads any loaded mod: Unload() takes back its Harmony
            /// patches, so [EnableReloading] is no longer needed.
            /// </summary>
            public bool CanReload => mAssembly != null;

            /// <summary>
            /// Called to unload old data for reloading mod [0.14.0]
            /// </summary>
            public Func<ModEntry, bool> OnUnload = null;

            /// <summary>
            /// Called to activate / deactivate the mod
            /// </summary>
            public Func<ModEntry, bool, bool> OnToggle = null;

            /// <summary>
            /// Called by MonoBehaviour.OnGUI when mod options are visible.
            /// </summary>
            public Action<ModEntry> OnGUI = null;

            /// <summary>
            /// Called by MonoBehaviour.OnGUI, always [0.21.0]
            /// </summary>
            public Action<ModEntry> OnFixedGUI = null;

            /// <summary>
            /// Called when opening mod GUI [0.16.0]
            /// </summary>
            public Action<ModEntry> OnShowGUI = null;

            /// <summary>
            /// Called when closing mod GUI [0.16.0]
            /// </summary>
            public Action<ModEntry> OnHideGUI = null;

            /// <summary>
            /// Called when the game closes
            /// </summary>
            public Action<ModEntry> OnSaveGUI = null;

            /// <summary>
            /// Called by MonoBehaviour.Update [0.13.0]
            /// </summary>
            public Action<ModEntry, float> OnUpdate = null;

            /// <summary>
            /// Called by MonoBehaviour.LateUpdate [0.13.0]
            /// </summary>
            public Action<ModEntry, float> OnLateUpdate = null;

            /// <summary>
            /// Called by MonoBehaviour.FixedUpdate [0.13.0]
            /// </summary>
            public Action<ModEntry, float> OnFixedUpdate = null;

            /// <summary>
            /// Called by SessionStartPoint usually after loading a new or saved game
            /// Must be preconfigured
            /// Check UnityModManager.IsSupportOnSessionStart before 
            /// [0.27.0]
            /// </summary>
            public Action<ModEntry> OnSessionStart = null;

            /// <summary>
            /// Called by SessionStopPoint
            /// Must be preconfigured
            /// Check UnityModManager.IsSupportOnSessionStop before 
            /// [0.27.0]
            /// </summary>
            public Action<ModEntry> OnSessionStop = null;

            Dictionary<long, MethodInfo> mCache = new Dictionary<long, MethodInfo>();

            bool mStarted = false;

            /// <summary>
            /// Has been launched at least once
            /// </summary>
            public bool Started => mStarted;

            bool mErrorOnLoading = false;
            public bool ErrorOnLoading => mErrorOnLoading;

            /// <summary>
            /// UI checkbox
            /// </summary>
            public bool Enabled = true;

            /// <summary>
            /// Return TRUE if OnToggle exists
            /// </summary>
            public bool Toggleable => OnToggle != null || !HasAssembly;

            /// <summary>
            /// Return TRUE if Assembly is loaded [0.13.1]
            /// </summary>
            public bool Loaded => Assembly != null || !HasAssembly && mStarted;

            bool mFirstLoading = true;
            bool mLoading = false;
            static int mReloaderCount = 0; // Shared, so a mod hot added again never repeats an earlier copy's name.

            bool mActive = false;

            /// <summary>
            /// Activates or deactivates the mod by calling OnToggle if present
            /// </summary>
            public bool Active
            {
                get => mActive;
                set
                {
                    if (value && !Loaded)
                    {
                        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                        Load();
                        Logger.NativeLog($"Loading time {(stopwatch.ElapsedMilliseconds / 1000f):f2} s.");
                        return;
                    }

                    if (!mStarted || mErrorOnLoading)
                        return;

                    try
                    {
                        if (value)
                        {
                            if (mActive)
                                return;

                            if (OnToggle == null || OnToggle(this, true))
                            {
                                mActive = true;
                                this.Logger.Log($"Active.");
                                GameScripts.OnModToggle(this, true);
                                if (toggleModsListen != null) toggleModsListen(this, true);
                            }
                            else
                            {
                                this.Logger.Log($"Unsuccessfully.");
                                this.Logger.NativeLog($"OnToggle(true) failed.");
                            }
                        }
                        else if (!forbidDisableMods)
                        {
                            if (!mActive)
                                return;

                            if (OnToggle != null && OnToggle(this, false) || !HasAssembly)
                            {
                                mActive = false;
                                this.Logger.Log($"Inactive.");
                                GameScripts.OnModToggle(this, false);
                                if (toggleModsListen != null) toggleModsListen(this, false);
                            }
                            else if (OnToggle != null)
                            {
                                this.Logger.NativeLog($"OnToggle(false) failed.");
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        this.Logger.LogException("OnToggle", e);
                    }
                }
            }

            static readonly Regex RequirementVersionRegex = new Regex(@"(.*)-(\d+\.\d+\.\d+).*");
            static readonly string[] CachedCommandLineArgs = Environment.GetCommandLineArgs();

            public ModEntry(ModInfo info, string path)
            {
                Info = info;
                Path = path;
                Logger = new ModLogger(Info.Id);
                Version = ParseVersion(info.Version);
                ManagerVersion = !string.IsNullOrEmpty(info.ManagerVersion) ? ParseVersion(info.ManagerVersion) : new Version();
                GameVersion = !string.IsNullOrEmpty(info.GameVersion) ? ParseVersion(info.GameVersion) : new Version();

                if (info.Requirements != null && info.Requirements.Length > 0)
                {
                    foreach (var id in info.Requirements)
                    {
                        var match = RequirementVersionRegex.Match(id);
                        if (match.Success)
                        {
                            Requirements[match.Groups[1].Value] = ParseVersion(match.Groups[2].Value);
                            continue;
                        }
                        if (!Requirements.ContainsKey(id))
                            Requirements.Add(id, null);
                    }
                }

                if (info.LoadAfter != null && info.LoadAfter.Length > 0)
                {
                    LoadAfter.AddRange(info.LoadAfter);
                }
            }

            public bool Load()
            {
                if (Loaded)
                    return !mErrorOnLoading;

                // Two mods requiring each other would otherwise activate each other forever.
                if (mLoading)
                {
                    this.Logger.Error($"Dependency cycle detected, already loading.");
                    return false;
                }

                mLoading = true;
                try
                {
                    return LoadCore();
                }
                finally
                {
                    mLoading = false;
                }
            }

            bool LoadCore()
            {
                mErrorOnLoading = false;

                this.Logger.Log($"Version '{Info.Version}'. Loading.");
                if (string.IsNullOrEmpty(Info.AssemblyName) && !string.IsNullOrEmpty(Info.EntryMethod))
                {
                    mErrorOnLoading = true;
                    this.Logger.Error($"{nameof(Info.AssemblyName)} is null.");
                }

                if (!string.IsNullOrEmpty(Info.AssemblyName) && string.IsNullOrEmpty(Info.EntryMethod))
                {
                    mErrorOnLoading = true;
                    this.Logger.Error($"{nameof(Info.EntryMethod)} is null.");
                }

                if (!string.IsNullOrEmpty(Info.ManagerVersion))
                {
                    if (ManagerVersion > GetVersion())
                    {
                        mErrorOnLoading = true;
                        this.Logger.Error($"Mod Manager must be version '{Info.ManagerVersion}' or higher.");
                    }
                }

                if (!string.IsNullOrEmpty(Info.GameVersion))
                {
                    if (gameVersion != VER_0 && GameVersion > gameVersion)
                    {
                        mErrorOnLoading = true;
                        this.Logger.Error($"Game must be version '{Info.GameVersion}' or higher.");
                    }
                }

                if (Requirements.Count > 0)
                {
                    foreach (var item in Requirements)
                    {
                        var id = item.Key;
                        var mod = FindMod(id);
                        if (mod == null)
                        {
                            mErrorOnLoading = true;
                            this.Logger.Error($"Required mod '{id}' missing.");
                            continue;
                        }
                        else if (item.Value != null && item.Value > mod.Version)
                        {
                            mErrorOnLoading = true;
                            this.Logger.Error($"Required mod '{id}' must be version '{item.Value}' or higher.");
                            continue;
                        }

                        if (!mod.Active)
                        {
                            mod.Enabled = true;
                            mod.Active = true;
                            if (!mod.Active)
                                this.Logger.Log($"Required mod '{id}' inactive.");
                        }
                    }
                }

                if (LoadAfter.Count > 0)
                {
                    foreach (var id in LoadAfter)
                    {
                        var mod = FindMod(id);
                        if (mod == null)
                        {
                            this.Logger.Log($"Optional mod '{id}' not found.");
                            continue;
                        }

                        if (!mod.Active && mod.Enabled)
                        {
                            mod.Active = true;
                            if (!mod.Active)
                                this.Logger.Log($"Optional mod '{id}' enabled, but inactive.");
                        }
                    }
                }

                if (mErrorOnLoading)
                    return false;

                if (!HasAssembly)
                {
                    mStarted = true;
                    Active = true;
                    return true;
                }

                string assemblyPath = System.IO.Path.Combine(Path, Info.AssemblyName);
                string pdbPath = System.IO.Path.ChangeExtension(assemblyPath, ".pdb");

                var replacedAssemblyPath = string.Empty;
                var commandArgs = CachedCommandLineArgs;
                var idx = Array.IndexOf(commandArgs, $"--umm-{Info.Id}-assembly-path");
                if (idx != -1 && commandArgs.Length > idx + 1)
                {
                    replacedAssemblyPath = assemblyPath = commandArgs[idx + 1];
                }

                if (File.Exists(assemblyPath))
                {
                    if (!string.IsNullOrEmpty(replacedAssemblyPath))
                    {
                        try
                        {
                            mAssembly = Assembly.LoadFrom(assemblyPath);
                            mFirstLoading = false;
                        }
                        catch (Exception exception)
                        {
                            mErrorOnLoading = true;
                            this.Logger.Error($"Error loading file '{assemblyPath}'.");
                            this.Logger.LogException(exception);
#if IL2CPP
                            WarnIfMonoIncompatible(exception);
#endif
                            return false;
                        }
                    }
                    else
                    {
                        try
                        {
                            // A mod hot added again finds its old assembly still loaded; it needs a fresh copy like a reload.
                            if (mFirstLoading && started && IsLoadedInDomain(assemblyPath))
                                mFirstLoading = false;
                            if (mFirstLoading)
                            {
                                // Loaded from an unchanged copy, so the mod's own file can be replaced while the game runs. The copy's
                                // name follows the file's time and both versions; a missing copy means one changed, and old copies go.
                                var fi = new FileInfo(assemblyPath);
                                var hash = (ushort)((long)fi.LastWriteTimeUtc.GetHashCode() + version.GetHashCode() + ManagerVersion.GetHashCode()).GetHashCode();
                                var assemblyCachePath = assemblyPath + $".{hash}.cache";
                                if (!File.Exists(assemblyCachePath))
                                {
                                    // Only this assembly's copies (and their .pdb), not other files the mod caches.
                                    foreach (var filepath in Directory.GetFiles(System.IO.Path.GetDirectoryName(assemblyPath), System.IO.Path.GetFileName(assemblyPath) + ".*.cache*"))
                                    {
                                        try
                                        {
                                            File.Delete(filepath);
                                        }
                                        catch (Exception)
                                        {
                                        }
                                    }
                                    File.Copy(assemblyPath, assemblyCachePath, true);
                                    if (File.Exists(pdbPath))
                                    {
                                        File.Copy(pdbPath, System.IO.Path.ChangeExtension(assemblyCachePath, ".pdb"), true);
                                    }
                                }
                                mAssembly = Assembly.LoadFrom(assemblyCachePath);
                            }
                            else
                            {
                                var bytes = RenameForReload(assemblyPath, ++mReloaderCount);
                                if (File.Exists(pdbPath))
                                {
                                    mAssembly = Assembly.Load(bytes, File.ReadAllBytes(pdbPath));
                                }
                                else
                                {
                                    mAssembly = Assembly.Load(bytes);
                                }
                            }

                            mFirstLoading = false;
                        }
                        catch (Exception exception)
                        {
                            mErrorOnLoading = true;
                            this.Logger.Error($"Error loading file '{assemblyPath}'.");
                            this.Logger.LogException(exception);
#if IL2CPP
                            WarnIfMonoIncompatible(exception);
#endif
                            return false;
                        }
                    }

                    try
                    {
                        object[] param = new object[] { this };
                        Type[] types = new Type[] { typeof(ModEntry) };
                        if (FindMethod(Info.EntryMethod, types, false) == null)
                        {
                            param = null;
                            types = null;
                        }

                        if (!Invoke(Info.EntryMethod, out var result, param, types) || result != null && (bool)result == false)
                        {
                            mErrorOnLoading = true;
                            this.Logger.Log($"Not loaded.");
                        }
                    }
                    catch (Exception e)
                    {
                        mErrorOnLoading = true;
                        this.Logger.Log(e.ToString());
#if IL2CPP
                        WarnIfMonoIncompatible(e);
#endif
                        return false;
                    }

                    mStarted = true;

                    if (!mErrorOnLoading)
                    {
                        Active = true;
                        return true;
                    }
                }
                else
                {
                    mErrorOnLoading = true;
                    this.Logger.Error($"File '{assemblyPath}' not found.");
                }

                return false;
            }

            static bool IsLoadedInDomain(string assemblyPath)
            {
                try
                {
                    var name = AssemblyName.GetAssemblyName(assemblyPath).Name;
                    return AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == name);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            // dnlib lives in its own method so Mono only loads it when a mod is reloaded.
            static byte[] RenameForReload(string assemblyPath, int reloaderCount)
            {
                var modDef = ModuleDefMD.Load(File.ReadAllBytes(assemblyPath));
                modDef.Assembly.Name += reloaderCount;
                // Harmony finds a patch method by module id and token; a shared id would resolve it in the old copy.
                modDef.Mvid = Guid.NewGuid();
                using (var buf = new MemoryStream())
                {
                    modDef.Write(buf);
                    return buf.ToArray();
                }
            }

            /// <summary>
            /// Started mods that require this one, directly or through others, each listed before what it requires.
            /// Visited entries are tracked across the whole walk, so requirement cycles end.
            /// </summary>
            List<ModEntry> StartedDependents()
            {
                var order = new List<ModEntry>();
                var visited = new HashSet<ModEntry> { this };
                void Visit(ModEntry mod)
                {
                    foreach (var dependent in modEntries)
                    {
                        if (dependent.mStarted && dependent.Requirements.ContainsKey(mod.Info.Id) && visited.Add(dependent))
                        {
                            Visit(dependent);
                            order.Add(dependent);
                        }
                    }
                }
                Visit(this);
                return order;
            }

            /// <summary>
            /// Turns the mod off and takes back what it put into the game: its Harmony patches and, on Mono, its
            /// MonoBehaviours. Mods that require it are unloaded first. The assembly itself stays in memory (Mono
            /// can't unload one); Load() brings in a fresh copy. If any of them refuses, the ones already stopped are
            /// started again. Each mod saves its settings only if its own folder is still there: saving would make a
            /// removed folder again.
            /// </summary>
            internal bool Unload()
            {
                if (!mStarted)
                    return true;

                var order = StartedDependents();
                order.Add(this);
                var wasActive = order.Select(m => m.mActive).ToArray();
                for (var i = 0; i < order.Count; i++)
                {
                    if (order[i].UnloadSelf(wasActive[i]))
                        continue;
                    if (order[i] != this)
                        this.Logger.Log($"Unloading canceled: '{order[i].Info.Id}' requires it and refused to turn off.");
                    // Requirements first: the reverse of the unload order.
                    var failed = new List<string>();
                    for (var j = i - 1; j >= 0; j--)
                    {
                        if (!wasActive[j])
                            continue;
                        order[j].RetryLoad();
                        if (!order[j].Active)
                            failed.Add(order[j].Info.Id);
                    }
                    if (failed.Count > 0)
                        UnityModManager.Logger.Error($"Could not start again after a canceled unload: {string.Join(", ", failed.ToArray())}. Restart the game.");
                    return false;
                }
                return true;
            }

            bool UnloadSelf(bool wasActive)
            {
                if (!mStarted)
                    return true;

                this.Logger.Log("Unloading...");
                try
                {
                    if (OnSaveGUI != null && Directory.Exists(Path))
                        OnSaveGUI.Invoke(this);
                }
                catch (Exception e)
                {
                    this.Logger.LogException("OnSaveGUI", e);
                }

                if (OnToggle != null)
                {
                    var b = forbidDisableMods;
                    forbidDisableMods = false;
                    Active = false;
                    forbidDisableMods = b;
                }
                else
                {
                    mActive = false;
                }

                bool refused;
                try
                {
                    refused = Active || OnUnload != null && !OnUnload.Invoke(this);
                }
                catch (Exception e)
                {
                    this.Logger.LogException("OnUnload", e);
                    refused = true;
                }
                if (refused)
                {
                    this.Logger.Log("Unloading canceled: the mod refused to turn off.");
                    if (wasActive && !mActive)
                    {
                        if (OnToggle != null)
                            Active = true;
                        else
                            mActive = true;
                    }
                    return false;
                }

                var oldAssembly = mAssembly;
                if (oldAssembly != null)
                {
                    UnpatchFrom(oldAssembly);
#if !IL2CPP
                    DestroyBehavioursFrom(oldAssembly);
#endif
                }

                mCache.Clear();
                var AccessCacheType = typeof(HarmonyLib.Traverse).Assembly.GetType("HarmonyLib.AccessCache");
                var accessCache = typeof(HarmonyLib.Traverse).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
                if (AccessCacheType != null && accessCache != null)
                {
                    string[] fields = { "declaredFields", "declaredProperties", "declaredMethods", "inheritedFields", "inheritedProperties", "inheritedMethods" };
                    foreach (var field in fields)
                    {
                        var accessCacheDict = AccessCacheType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(accessCache) as System.Collections.IDictionary;
                        accessCacheDict?.Clear();
                    }
                }

                mAssembly = null;
                mStarted = false;
                mErrorOnLoading = false;

                OnToggle = null;
                OnGUI = null;
                OnFixedGUI = null;
                OnShowGUI = null;
                OnHideGUI = null;
                OnSaveGUI = null;
                OnUnload = null;
                OnUpdate = null;
                OnFixedUpdate = null;
                OnLateUpdate = null;
                OnSessionStart = null;
                OnSessionStop = null;
                CustomRequirements = null;

                this.Logger.Log("Unloaded.");
                return true;
            }

            /// <summary>
            /// Every kind of patch Harmony keeps for a method, IL manipulators included: the fork lists them apart
            /// from transpilers.
            /// </summary>
            internal static IEnumerable<HarmonyLib.Patch> AllPatches(HarmonyLib.Patches info)
            {
                var patches = info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Concat(info.ILManipulators);
#if !IL2CPP
                patches = patches.Concat(info.InnerPrefixes).Concat(info.InnerPostfixes);
#endif
                return patches;
            }

            static void UnpatchFrom(Assembly assembly)
            {
                var harmony = new HarmonyLib.Harmony("neoumm.unload");
                foreach (var original in HarmonyLib.Harmony.GetAllPatchedMethods().ToArray())
                {
                    var info = HarmonyLib.Harmony.GetPatchInfo(original);
                    if (info == null)
                        continue;
                    foreach (var patch in AllPatches(info).ToArray())
                    {
                        try
                        {
                            var method = patch.PatchMethod;
                            if (method?.DeclaringType?.Assembly == assembly)
                                harmony.Unpatch(original, method);
                        }
                        catch (Exception e)
                        {
                            UnityModManager.Logger.Error($"Could not unpatch {original.DeclaringType?.FullName}.{original.Name}: {e.Message}");
                        }
                    }
                }
            }

#if !IL2CPP
            static void DestroyBehavioursFrom(Assembly assembly)
            {
                foreach (var behaviour in UnityEngine.Object.FindObjectsOfType<UnityEngine.MonoBehaviour>())
                {
                    if (behaviour != null && behaviour.GetType().Assembly == assembly)
                        UnityEngine.Object.Destroy(behaviour);
                }
            }
#endif

            /// <summary>
            /// Hot reload: the dll changed on disk. A loaded mod reloads and one that failed gets another try; a
            /// mod the user turned off stays off.
            /// </summary>
            internal void ReloadFromDisk()
            {
                if (!Enabled)
                    return;
                if (mAssembly != null)
                    Reload();
                else
                    RetryLoad();
            }

            /// <summary>
            /// Loads an enabled mod that is not loaded: one that failed because a mod it requires was missing, or one
            /// unloaded along with a library that is back now.
            /// </summary>
            internal void RetryLoad()
            {
                if (!Enabled || Loaded)
                    return;
                mErrorOnLoading = false;
                mStarted = false;
                Active = true;
            }

            /// <summary>
            /// Unloads the mod and loads its dll again from disk. Static fields marked [SaveOnReload] carry over.
            /// Refused while started mods require it: they would keep running on the old copy.
            /// </summary>
            internal bool Reload()
            {
                if (!mStarted)
                    return false;

                var dependents = StartedDependents();
                if (dependents.Count > 0)
                {
                    this.Logger.Log($"Not reloading: {string.Join(", ", dependents.Select(m => m.Info.Id).ToArray())} require it and can't move to a new copy. Restart the game to load the new version.");
                    return false;
                }

                var oldAssembly = mAssembly;
                if (!Unload() || !Load())
                    return false;
                if (oldAssembly == null)
                    return true;

                foreach (var type in oldAssembly.GetTypes())
                {
                    var t = Assembly.GetType(type.FullName);
                    if (t == null)
                        continue;
                    foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (!field.GetCustomAttributes(typeof(SaveOnReloadAttribute), true).Any())
                            continue;
                        var f = t.GetField(field.Name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (f == null)
                            continue;
                        this.Logger.Log($"Copying field '{field.DeclaringType.Name}.{field.Name}'");
                        try
                        {
                            if (field.FieldType == f.FieldType)
                                f.SetValue(null, field.GetValue(null));
                            else if (field.FieldType.IsEnum && f.FieldType.IsEnum)
                                f.SetValue(null, Enum.ToObject(f.FieldType, Convert.ToInt32(field.GetValue(null))));
                        }
                        catch (Exception ex)
                        {
                            this.Logger.Error(ex.ToString());
                        }
                    }
                }
                return true;
            }

            public bool Invoke(string namespaceClassnameMethodname, out object result, object[] param = null, Type[] types = null)
            {
                result = null;
                try
                {
                    var methodInfo = FindMethod(namespaceClassnameMethodname, types);
                    if (methodInfo != null)
                    {
                        result = methodInfo.Invoke(null, param);
                        return true;
                    }
                }
                catch (Exception exception)
                {
                    this.Logger.Error($"Error trying to call '{namespaceClassnameMethodname}'.");
                    this.Logger.LogException(exception);
#if IL2CPP
                    WarnIfMonoIncompatible(exception);
#endif
                }

                return false;
            }

#if IL2CPP
            private void WarnIfMonoIncompatible(Exception e)
            {
                var inner = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
                if (inner is FileNotFoundException || inner is FileLoadException || inner is BadImageFormatException
                    || inner is TypeLoadException || inner is MissingMemberException)
                {
                    this.Logger.Warning($"Mod '{Info.Id}' failed to load on IL2CPP ({inner.GetType().Name}: {inner.Message}). It may be a Mono-only UMM mod incompatible with IL2CPP.");
                }
            }
#endif

            MethodInfo FindMethod(string namespaceClassnameMethodname, Type[] types, bool showLog = true)
            {
                long key = namespaceClassnameMethodname.GetHashCode();
                if (types != null)
                {
                    unchecked
                    {
                        foreach (var val in types)
                        {
                            key = key * 31 + val.GetHashCode();
                        }
                    }
                }

                if (!mCache.TryGetValue(key, out var methodInfo))
                {
                    if (mAssembly != null)
                    {
                        string classString = null;
                        string methodString = null;
                        var pos = namespaceClassnameMethodname.LastIndexOf('.');
                        if (pos != -1)
                        {
                            classString = namespaceClassnameMethodname.Substring(0, pos);
                            methodString = namespaceClassnameMethodname.Substring(pos + 1);
                        }
                        else
                        {
                            if (showLog)
                                this.Logger.Error($"Function name error '{namespaceClassnameMethodname}'.");

                            goto Exit;
                        }
                        var type = mAssembly.GetType(classString);
                        if (type != null)
                        {
                            if (types == null)
                                types = new Type[0];

                            methodInfo = type.GetMethod(methodString, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, types, null);
                            if (methodInfo == null)
                            {
                                if (showLog)
                                {
                                    if (types.Length > 0)
                                    {
                                        this.Logger.Log($"Method '{namespaceClassnameMethodname}[{string.Join(", ", types.Select(x => x.Name).ToArray())}]' not found.");
                                    }
                                    else
                                    {
                                        this.Logger.Log($"Method '{namespaceClassnameMethodname}' not found.");
                                    }
                                }
                            }
                        }
                        else
                        {
                            if (showLog)
                                this.Logger.Error($"Class '{classString}' not found.");
                        }
                    }
                    else
                    {
                        if (showLog)
                            UnityModManager.Logger.Error($"Can't find method '{namespaceClassnameMethodname}'. Mod '{Info.Id}' is not loaded.");
                    }

                    Exit:

                    if (mAssembly != null)
                        mCache[key] = methodInfo;
                }

                return methodInfo;
            }

            /// <summary>
            /// Looks for a word match within boundaries and ignores case [0.26.0]
            /// </summary>
            public bool HasContentType(string str)
            {
                if (!string.IsNullOrEmpty(Info.ContentType))
                {
                    return new Regex($@"\b{Regex.Escape(str)}\b", RegexOptions.IgnoreCase).IsMatch(Info.ContentType);
                }

                return false;
            }
        }
    }
}
