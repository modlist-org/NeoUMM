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
            public bool CanReload => mAssembly != null || HasAssembly && mErrorOnLoading;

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

            bool mLoading = false;
            bool mUnloading, mToggling, mCleanupFailed, mWaiting;
            internal bool SaveFailed, SavingSettings;
            bool mInstallationMissing;
            internal bool InstallationMissing
            {
                // A full reinstall can replace both the folder and its settings between scans.
                get => mInstallationMissing || mRunning != null && !File.Exists(mRunning.CachePath);
                set => mInstallationMissing = value;
            }
            internal string RefusedChange;
            ModEntry mBlockedBy;
            internal string Manifest;
            internal ModEntry PendingReplacement;
            internal string FailedDigest;

            bool mActive = false;

            /// <summary>
            /// Activates or deactivates the mod by calling OnToggle if present
            /// </summary>
            public bool Active
            {
                get => mActive;
                set
                {
                    if (mUnloading || mToggling || mLoading || mCleanupFailed || value == mActive)
                        return;
                    if (value && (!Enabled || Loaded && !CheckInstallation()))
                        return;
                    if (value && mRunning != null)
                    {
                        try
                        {
                            if (InstallationMissing || mRunning.Digest != HotReload.Fingerprint(this))
                            {
                                Reload();
                                return;
                            }
                        }
                        catch (Exception e) { Logger.LogException("Checking DLL", e); return; }
                    }
                    if (value && !Loaded)
                    {
                        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                        Load();
                        Logger.NativeLog($"Loading time {(stopwatch.ElapsedMilliseconds / 1000f):f2} s.");
                        return;
                    }

                    if (!mStarted)
                        return;

                    if (value && !ReadyToStart(false))
                        return;
                    if (!value && StartedDependents().Any(m => m.Active || m.mLoading || m.mToggling))
                    {
                        Logger.Log("Still required by active mods. Restart the game to disable it.");
                        return;
                    }
                    if (value || !forbidDisableMods && Toggleable)
                        Toggle(value);
                    if (mActive)
                        ResumeDependents();
                }
            }

            void Toggle(bool value)
            {
                if (mActive == value)
                    return;
                mToggling = true;
                try
                {
                    if (OnToggle != null && !OnToggle(this, value))
                    {
                        Logger.Error($"OnToggle({value}) failed.");
                        return;
                    }
                    mActive = value;
                    Logger.Log(value ? "Active." : "Inactive.");
                    GameScripts.OnModToggle(this, value);
                    var listeners = toggleModsListen;
                    if (listeners != null)
                        foreach (ToggleModsListen listener in listeners.GetInvocationList())
                            try { listener(this, value); }
                            catch (Exception e) { Logger.LogException("toggleModsListen", e); }
                }
                catch (Exception e) { Logger.LogException("OnToggle", e); }
                finally
                {
                    mToggling = false;
                    if (value)
                        mErrorOnLoading = !mActive;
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

            bool CheckInstallation()
            {
                if (Manifest == null)
                    return true;
                try
                {
                    if (ReadManifest(Path) == Manifest)
                        return true;
                    Logger.Error("Mod installation changed. Rescan or restart the game.");
                }
                catch (Exception e) { Logger.LogException("Checking installation", e); }
                return false;
            }

            internal bool ReadyToStart(bool activate, ModEntry replacing = null)
            {
                if (ManagerVersion > GetVersion() || gameVersion != VER_0 && GameVersion > gameVersion)
                {
                    Logger.Error($"Requires manager {ManagerVersion}, game {GameVersion} or higher.");
                    return false;
                }
                if (HasAssembly && string.IsNullOrEmpty(Info.EntryMethod))
                {
                    Logger.Error("EntryMethod is missing.");
                    return false;
                }
                var departing = replacing?.StartedDependents();
                foreach (var item in Requirements)
                {
                    var mod = FindMod(item.Key);
                    if (mod != null && mod != replacing && departing?.Contains(mod) != true
                        && (item.Value == null || mod.Version >= item.Value))
                    {
                        if (!mod.Active && activate && mod.Enabled && !mod.mLoading)
                            mod.Active = true;
                        if (mod.Active && !mod.mUnloading && !mod.mToggling)
                            continue;
                    }
                    if (!mWaiting)
                        Logger.Error($"Required mod '{item.Key}' ({item.Value}) missing, incompatible or inactive.");
                    mWaiting = true;
                    return false;
                }
                mWaiting = false;
                if (activate)
                {
                    foreach (var id in LoadAfter)
                    {
                        var mod = FindMod(id);
                        if (mod != null && !mod.Active && mod.Enabled && !mod.mLoading)
                            mod.Active = true;
                    }
                }
                return true;
            }

            public bool Load() => LoadChecked(null);

            bool LoadChecked(string expected)
            {
                if (Loaded)
                    return !mErrorOnLoading;
                if (!Enabled || mLoading || mUnloading || mCleanupFailed || !CheckInstallation())
                    return false;
                mLoading = true;
                try
                {
                    if (!ReadyToStart(!HotReload.Scanning) || !Prepare(expected, null))
                    {
                        mErrorOnLoading = true;
                        return false;
                    }
                    var image = mPrepared;
                    mPrepared = null;
                    InstallationMissing = false;
                    return StartImage(image, true);
                }
                finally
                {
                    mLoading = false;
                    if (mActive)
                        ResumeDependents();
                }
            }

            bool StartImage(Image image, bool activate)
            {
                var loading = mLoading;
                mLoading = true;
                mRunning = image;
                mAssembly = image?.Assembly;
                FailedDigest = null;
                mErrorOnLoading = false;
                try
                {
                    if (image != null)
                    {
                        if (!string.Equals(image.OriginalName, mAssembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                            Retired.Add(image.OriginalName);
                        var args = image.Entry.GetParameters().Length == 0 ? null : new object[] { this };
                        if (image.BootstrapProvider != null)
                            AppDomain.CurrentDomain.AssemblyResolve += image.ResolveProvider;
                        try
                        {
                            if (image.Entry.Invoke(null, args) is bool ok && !ok)
                                throw new InvalidOperationException($"{Info.EntryMethod} returned false.");
                        }
                        finally
                        {
                            if (image.BootstrapProvider != null)
                                AppDomain.CurrentDomain.AssemblyResolve -= image.ResolveProvider;
                        }
                    }
                    mStarted = true;
                    if (activate)
                        Toggle(true);
                    return !activate || Active;
                }
                catch (Exception e)
                {
                    Logger.LogException("Starting mod", e);
#if IL2CPP
                    WarnIfMonoIncompatible(e);
#endif
                    FailedDigest = image?.Digest;
                    Cleanup();
                    mErrorOnLoading = true;
                    return false;
                }
                finally { mLoading = loading; }
            }

            void ResumeDependents()
            {
                if (HotReload.Scanning || Params.HotReload)
                    return;
                foreach (var mod in modEntries)
                    if (mod.mWaiting && mod.Enabled && !mod.mLoading && mod.Requirements.ContainsKey(Info.Id)
                        && mod.ReadyToStart(false))
                        mod.Active = true;
            }

            internal void ApplyStableChange(string digest)
            {
                if (mCleanupFailed || digest == null || digest == FailedDigest)
                    return;
                if (!Started)
                    LoadChecked(digest);
                else if (InstallationMissing || HasAssembly && mRunning?.Digest != digest)
                    ReloadChecked(digest);
                else if (!Active && mWaiting && ReadyToStart(false))
                    Toggle(true);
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
                        if ((dependent.mStarted || dependent.mLoading || dependent.mCleanupFailed) &&
                            (dependent.Requirements.ContainsKey(mod.Info.Id) ||
                            mod.mAssembly != null && dependent.mAssembly != null &&
                            !(mod.mRunning?.BootstrapProvider != null && mod.mAssembly == mod.mRunning.Assembly) &&
                            dependent.mAssembly.GetReferencedAssemblies()
                                .Any(r => r.Name == mod.mAssembly.GetName().Name)) && visited.Add(dependent))
                        {
                            Visit(dependent);
                            order.Add(dependent);
                        }
                    }
                }
                Visit(this);
                return order;
            }

            // OnHideGUI, OnUnload and OnDestroy may also call ModSettings.Save.
            internal bool OwnsSettings => Manifest == null || !InstallationMissing && (mStarted || mLoading)
                && ReadManifest(Path) == Manifest;

            internal bool SaveBeforeUnload()
            {
                if (!mStarted || mCleanupFailed)
                    return true;
                if (SavingSettings || OnSaveGUI == null || !Directory.Exists(Path))
                    return !SaveFailed;
                try
                {
                    if (!OwnsSettings)
                        return !SaveFailed;
                    SaveFailed = false;
                    SavingSettings = true;
                    OnSaveGUI(this);
                    return !SaveFailed;
                }
                catch (Exception e)
                {
                    SaveFailed = true;
                    Logger.LogException("OnSaveGUI", e);
                    return false;
                }
                finally { SavingSettings = false; }
            }

            internal bool Unload() => UnloadForChange(null);

            internal bool UnloadForChange(string change)
            {
                var order = StartedDependents();
                order.Add(this);
                if (order.Any(m => m.mUnloading || m.mToggling || m.mLoading))
                    return false;
                var active = order.Select(m => m.Active).ToArray();
                var images = order.Select(m => m.mRunning).ToArray();
                foreach (var mod in order)
                    mod.mUnloading = true;
                try
                {
                    modListChanging?.Invoke();
                    if (!order.All(m => m.SaveBeforeUnload()))
                        return false;
                    for (var i = 0; i < order.Count; i++)
                    {
                        if (order[i].UnloadSelf())
                            continue;
                        if (!order[i].SaveFailed)
                        {
                            RefusedChange = change;
                            mBlockedBy = order[i];
                        }
                        // Restore exactly the images we stopped, even if the files are gone or mid-write.
                        for (var j = i + 1; j < order.Count; j++)
                            order[j].mUnloading = false;
                        var failed = new List<string>();
                        for (var j = i; j >= 0; j--)
                        {
                            var mod = order[j];
                            mod.mUnloading = false;
                            if (!mod.mCleanupFailed && mod.ReadyToStart(false))
                            {
                                if (j < i)
                                    mod.StartImage(images[j], active[j]);
                                else if (active[j])
                                    mod.Toggle(true);
                            }
                            if (mod.mCleanupFailed || !mod.Started || mod.Active != active[j])
                                failed.Add(mod.Info.Id);
                        }
                        if (failed.Count > 0)
                            Logger.Error($"Could not restore {string.Join(", ", failed.ToArray())}. Restart the game.");
                        return false;
                    }
                    foreach (var mod in order)
                        mod.mWaiting = mod != this;
                    foreach (var mod in modEntries)
                    {
                        if (order.Contains(mod) || order.Contains(mod.mBlockedBy))
                        {
                            mod.RefusedChange = null;
                            mod.mBlockedBy = null;
                        }
                    }
                    return true;
                }
                finally
                {
                    foreach (var mod in order)
                        mod.mUnloading = false;
                }
            }

            bool UnloadSelf()
            {
                if (mCleanupFailed)
                    return Cleanup();
                if (!mStarted)
                    return true;
                Toggle(false);
                if (SaveFailed)
                    return false;
                try
                {
                    if (Active || OnUnload != null && !OnUnload(this))
                    {
                        Logger.Error("Unloading canceled: the mod refused to turn off.");
                        return false;
                    }
                }
                catch (Exception e)
                {
                    Logger.LogException("OnUnload", e);
                    return false;
                }
                return !SaveFailed && Cleanup();
            }

            bool Cleanup()
            {
                try
                {
                    if (mAssembly != null)
                    {
#if !IL2CPP
                        // OnDestroy can register listeners and patches, or create another component.
                        bool removed = !LoadableTypes(mAssembly).Any(t => t != null && t.IsSubclassOf(typeof(UnityEngine.MonoBehaviour)))
                            || DestroyBehavioursFrom(mAssembly);
#endif
                        if (toggleModsListen != null)
                            foreach (ToggleModsListen handler in toggleModsListen.GetInvocationList())
                                if (handler.Method.Module.Assembly == mAssembly || handler.Target?.GetType().Assembly == mAssembly)
                                    toggleModsListen -= handler;
                        if (!UnpatchFrom(mAssembly))
                            throw new InvalidOperationException("Harmony cleanup incomplete. Restart the game.");
#if !IL2CPP
                        if (!removed)
                            throw new InvalidOperationException("Mod behaviours still exist. Restart the game.");
#endif
                        if (mRunning != null)
                        {
                            if (mRunning.BootstrapProvider == null)
                                Retired.Add(mRunning.OriginalName);
                            if (mRunning.BootstrapProvider == null || mAssembly != mRunning.Assembly)
                                Retired.Add(mAssembly.GetName().Name);
                        }
                    }
                    ClearCaches();
                }
                catch (Exception e)
                {
                    mCleanupFailed = mErrorOnLoading = true;
                    Logger.LogException("Cleanup failed. Restart the game", e);
                    return false;
                }
                mCleanupFailed = false;
                mRunning = null;
                mActive = false;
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
                Logger.Log("Unloaded.");
                return true;
            }

            void ClearCaches()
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

            static bool UnpatchFrom(Assembly assembly)
            {
                bool complete = true;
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
                            complete = false;
                            UnityModManager.Logger.Error($"Could not unpatch {original.DeclaringType?.FullName}.{original.Name}: {e.Message}");
                        }
                    }
                    var remaining = HarmonyLib.Harmony.GetPatchInfo(original);
                    if (remaining != null && AllPatches(remaining).Any(p => p.PatchMethod?.DeclaringType?.Assembly == assembly))
                        complete = false;
                }
                return complete;
            }

#if !IL2CPP
            static bool DestroyBehavioursFrom(Assembly assembly)
            {
                bool IsModBehaviour(UnityEngine.MonoBehaviour b) =>
                    b != null && b.GetType().Assembly == assembly && b.gameObject.scene.IsValid();
                foreach (var behaviour in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.MonoBehaviour>())
                    if (IsModBehaviour(behaviour))
                        UnityEngine.Object.DestroyImmediate(behaviour);
                return !UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.MonoBehaviour>().Any(IsModBehaviour);
            }
#endif

            internal void RetryLoad()
            {
                if (Enabled && !Loaded)
                    Active = true;
            }

            internal void ReloadFromDisk()
            {
                if (Started)
                    Reload();
                else
                    RetryLoad();
            }

            internal bool Reload() => ReloadChecked(null);

            bool ReloadChecked(string expected)
            {
                if (!Enabled || mCleanupFailed || mUnloading || mLoading || mToggling || !CheckInstallation())
                    return false;
                if (!Started)
                    return LoadChecked(expected);
                var dependents = StartedDependents();
                if (dependents.Count > 0)
                {
                    RefusedChange = expected;
                    mBlockedBy = dependents[0];
                    Logger.Log($"Not reloading: {string.Join(", ", dependents.Select(m => m.Info.Id).ToArray())} require it. Restart the game.");
                    return false;
                }
                var oldAssembly = mAssembly;
                if (!ReadyToStart(false) || !Prepare(expected, this))
                    return false;
                if (!UnloadForChange(expected))
                    return false;
                var image = mPrepared;
                mPrepared = null;
                InstallationMissing = false;
                if (!StartImage(image, true))
                {
                    Logger.Error("Reload failed. Restart the game.");
                    return false;
                }
                if (oldAssembly != null)
                    CopyFields(oldAssembly);
                ResumeDependents();
                return true;
            }

            void CopyFields(Assembly oldAssembly)
            {
                foreach (var type in LoadableTypes(oldAssembly))
                {
                    if (type == null)
                        continue;
                    try { CopyFieldsFrom(type); }
                    catch (Exception e) { Logger.LogException(type.FullName, e); }
                }
            }

            static Type[] LoadableTypes(Assembly assembly)
            {
                try { return assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { return e.Types; }
            }

            void CopyFieldsFrom(Type type)
            {
                var t = Assembly.GetType(type.FullName);
                if (t == null)
                    return;
                foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!field.GetCustomAttributes(typeof(SaveOnReloadAttribute), true).Any())
                        continue;
                    var f = t.GetField(field.Name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f == null)
                        continue;
                    try
                    {
                        if (field.FieldType == f.FieldType)
                            f.SetValue(null, field.GetValue(null));
                        else if (field.FieldType.IsEnum && f.FieldType.IsEnum)
                            f.SetValue(null, Enum.ToObject(f.FieldType, Convert.ToInt32(field.GetValue(null))));
                    }
                    catch (Exception e) { Logger.LogException(field.Name, e); }
                }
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
