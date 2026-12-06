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
            /// Show button to reload the mod [0.14.0]
            /// </summary>
            public bool CanReload
            {
                get
                {
                    // Scanning every type is slow for big mods, so it waits until the UI asks.
                    if (mCanReload == null)
                    {
                        try
                        {
                            mCanReload = mAssembly != null && ManagerVersion >= VER_0_13 && mAssembly.GetTypes().Any(t => t.IsDefined(typeof(EnableReloadingAttribute), true));
                        }
                        catch (Exception)
                        {
                            mCanReload = false;
                        }
                    }
                    return mCanReload.Value;
                }
            }

            bool? mCanReload;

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
            int mReloaderCount = 0;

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

            // dnlib lives in its own method so Mono only loads it when a mod is reloaded.
            static byte[] RenameForReload(string assemblyPath, int reloaderCount)
            {
                var modDef = ModuleDefMD.Load(File.ReadAllBytes(assemblyPath));
                modDef.Assembly.Name += reloaderCount;
                using (var buf = new MemoryStream())
                {
                    modDef.Write(buf);
                    return buf.ToArray();
                }
            }

            internal void Reload()
            {
                if (!mStarted || !CanReload)
                    return;

                if (OnSaveGUI != null)
                    OnSaveGUI.Invoke(this);

                this.Logger.Log("Reloading...");

                if (Toggleable)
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

                try
                {
                    if (!Active && (OnUnload == null || OnUnload.Invoke(this)))
                    {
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

                        var oldAssembly = Assembly;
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
                        mCanReload = null;

                        if (Load())
                        {
                            var allTypes = oldAssembly.GetTypes();
                            foreach (var type in allTypes)
                            {
                                var t = Assembly.GetType(type.FullName);
                                if (t != null)
                                {
                                    foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                                    {
                                        if (field.GetCustomAttributes(typeof(SaveOnReloadAttribute), true).Any())
                                        {
                                            var f = t.GetField(field.Name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                                            if (f != null)
                                            {
                                                this.Logger.Log($"Copying field '{field.DeclaringType.Name}.{field.Name}'");
                                                try
                                                {
                                                    if (field.FieldType != f.FieldType)
                                                    {
                                                        if (field.FieldType.IsEnum && f.FieldType.IsEnum)
                                                        {
                                                            f.SetValue(null, Enum.ToObject(f.FieldType, Convert.ToInt32(field.GetValue(null))));
                                                        }
                                                        else if (field.FieldType.IsClass && f.FieldType.IsClass)
                                                        {
                                                            //f.SetValue(null, Convert.ChangeType(field.GetValue(null), f.FieldType));
                                                        }
                                                        else if (field.FieldType.IsValueType && f.FieldType.IsValueType)
                                                        {
                                                            //f.SetValue(null, Convert.ChangeType(field.GetValue(null), f.FieldType));
                                                        }
                                                    }
                                                    else
                                                    {
                                                        f.SetValue(null, field.GetValue(null));
                                                    }
                                                }
                                                catch (Exception ex)
                                                {
                                                    this.Logger.Error(ex.ToString());
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        return;
                    }
                    else if (Active)
                    {
                        this.Logger.Log("Must be deactivated.");
                    }
                }
                catch (Exception e)
                {
                    this.Logger.Error(e.ToString());
                }

                this.Logger.Log("Reloading canceled.");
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
