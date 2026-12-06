using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MelonLoader.Logging;
using MelonLoader.Utils;
using Semver;

namespace MelonLoader
{
    public abstract class MelonBase
    {
        public enum Incompatibility { MLVersion, MLBuild, Game, GameVersion, ProcessName, Domain, Platform }

        public static readonly MelonEvent<MelonBase> OnMelonRegistered = new MelonEvent<MelonBase>();
        public static readonly MelonEvent<MelonBase> OnMelonUnregistered = new MelonEvent<MelonBase>();
        public static readonly MelonEvent<MelonBase> OnMelonInitializing = new MelonEvent<MelonBase>();

        internal static List<MelonBase> _registeredMelons = new List<MelonBase>();

        public static ReadOnlyCollection<MelonBase> RegisteredMelons => _registeredMelons.AsReadOnly();

        public readonly MelonEvent OnRegister = new MelonEvent();
        public readonly MelonEvent OnUnregister = new MelonEvent();

        MelonGameAttribute[] _games = new MelonGameAttribute[0];
        MelonProcessAttribute[] _processes = new MelonProcessAttribute[0];
        MelonGameVersionAttribute[] _gameVersions = new MelonGameVersionAttribute[0];

        public MelonAssembly MelonAssembly { get; internal set; }
        public int Priority { get; internal set; }
        public ColorARGB ConsoleColor { get; internal set; }
        public ColorARGB AuthorConsoleColor { get; internal set; }
        public MelonInfoAttribute Info { get; internal set; }
        public MelonAdditionalCreditsAttribute AdditionalCredits { get; internal set; }
        public MelonProcessAttribute[] SupportedProcesses { get => _processes; internal set => _processes = value ?? new MelonProcessAttribute[0]; }
        public MelonGameAttribute[] Games { get => _games; internal set => _games = value ?? new MelonGameAttribute[0]; }
        public MelonGameVersionAttribute[] SupportedGameVersions { get => _gameVersions; internal set => _gameVersions = value ?? new MelonGameVersionAttribute[0]; }
        public MelonOptionalDependenciesAttribute OptionalDependencies { get; internal set; }
        public MelonPlatformAttribute SupportedPlatforms { get; internal set; }
        public MelonPlatformDomainAttribute SupportedDomain { get; internal set; }
        public VerifyLoaderVersionAttribute SupportedMLVersion { get; internal set; }
        public VerifyLoaderBuildAttribute SupportedMLBuild { get; internal set; }
        public HarmonyLib.Harmony HarmonyInstance { get; internal set; }
        public MelonLogger.Instance LoggerInstance { get; internal set; }
        public string ID { get; internal set; }
        public bool Registered { get; private set; }
        public abstract string MelonTypeName { get; }

        // Obsolete in MelonLoader 0.6, kept there for mods built against older versions.
        public Assembly Assembly => MelonAssembly.Assembly;
        public bool HarmonyDontPatchAll => MelonAssembly.HarmonyDontPatchAll;
        public string Hash => MelonAssembly.Hash;
        public string Location => MelonAssembly.Location;

        public static T CreateWrapper<T>(string name, string author, string version, MelonGameAttribute[] games = null, MelonProcessAttribute[] processes = null, int priority = 0, ColorARGB? color = null, ColorARGB? authorColor = null, string id = null) where T : MelonBase, new()
            => new T
            {
                Info = new MelonInfoAttribute(typeof(T), name, version, author),
                MelonAssembly = MelonAssembly.LoadMelonAssembly(null, typeof(T).Assembly),
                Priority = priority,
                ConsoleColor = color ?? MelonLogger.DefaultMelonColor,
                AuthorConsoleColor = authorColor ?? MelonLogger.DefaultTextColor,
                SupportedProcesses = processes,
                Games = games,
                ID = id
            };

        public static void RegisterSorted<T>(IEnumerable<T> melons) where T : MelonBase
        {
            if (melons == null)
                return;
            foreach (var melon in SortMelons(melons.ToList()))
                melon.Register();
        }

        // Dependencies first (a melon whose assembly references another's), then by priority; OrderBy is stable.
        static List<T> SortMelons<T>(List<T> melons) where T : MelonBase
        {
            var sorted = new List<T>();
            var visiting = new HashSet<T>();
            void Visit(T melon)
            {
                if (sorted.Contains(melon) || !visiting.Add(melon))
                    return;
                var refs = melon.MelonAssembly.Assembly.GetReferencedAssemblies().Select(x => x.Name)
                    .Concat(MelonUtils.PullAttributeFromAssembly<MelonAdditionalDependenciesAttribute>(melon.MelonAssembly.Assembly)?.AssemblyNames ?? new string[0]);
                foreach (var name in refs)
                    foreach (var dependency in melons.Where(x => x != melon && x.MelonAssembly.Assembly.GetName().Name == name))
                        Visit(dependency);
                sorted.Add(melon);
            }
            melons.ForEach(Visit);
            return sorted.OrderBy(x => x.Priority).ToList();
        }

        public virtual void OnPreSupportModule() { }
        public virtual void OnUpdate() { }
        public virtual void OnFixedUpdate() { }
        public virtual void OnLateUpdate() { }
        public virtual void OnGUI() { }
        public virtual void OnApplicationQuit() { }
        public virtual void OnPreferencesSaved() { }
        public virtual void OnPreferencesSaved(string filepath) { }
        public virtual void OnPreferencesLoaded() { }
        public virtual void OnPreferencesLoaded(string filepath) { }
        public virtual void OnEarlyInitializeMelon() { }
        public virtual void OnInitializeMelon() { }
        public virtual void OnLateInitializeMelon() { }
        public virtual void OnDeinitializeMelon() { }
        public virtual void OnApplicationLateStart() { }
        public virtual void OnApplicationStart() { }
        public virtual void OnModSettingsApplied() { }

        public Incompatibility[] FindIncompatiblities(MelonGameAttribute game, string processName, string gameVersion, string mlVersion, string mlBuildHashCode, MelonPlatformAttribute.CompatiblePlatforms platform, MelonPlatformDomainAttribute.CompatibleDomains domain)
            => FindIncompatiblities(game, processName, gameVersion, SemVersion.Parse(mlVersion), mlBuildHashCode, platform, domain);

        public Incompatibility[] FindIncompatiblities(MelonGameAttribute game, string processName, string gameVersion, SemVersion mlVersion, string mlBuildHashCode, MelonPlatformAttribute.CompatiblePlatforms platform, MelonPlatformDomainAttribute.CompatibleDomains domain)
        {
            var result = new List<Incompatibility>();
            if (Games.Length != 0 && !Games.Any(x => x.IsCompatible(game)))
                result.Add(Incompatibility.Game);
            else
            {
                if (SupportedGameVersions.Length != 0 && !SupportedGameVersions.Any(x => x.Version == gameVersion))
                    result.Add(Incompatibility.GameVersion);
                if (SupportedProcesses.Length != 0 && !SupportedProcesses.Any(x => x.IsCompatible(processName)))
                    result.Add(Incompatibility.ProcessName);
                if (SupportedPlatforms != null && !SupportedPlatforms.IsCompatible(platform))
                    result.Add(Incompatibility.Platform);
                if (SupportedDomain != null && !SupportedDomain.IsCompatible(domain))
                    result.Add(Incompatibility.Domain);
            }
            if (SupportedMLVersion != null && !SupportedMLVersion.IsCompatible(mlVersion))
                result.Add(Incompatibility.MLVersion);
            else if (SupportedMLBuild != null && !SupportedMLBuild.IsCompatible(mlBuildHashCode))
                result.Add(Incompatibility.MLBuild);
            return result.ToArray();
        }

        public Incompatibility[] FindIncompatiblitiesFromContext()
            => FindIncompatiblities(MelonUtils.CurrentGameAttribute, Path.GetFileNameWithoutExtension(MelonEnvironment.GameExecutablePath), MelonUtils.GameVersion,
                Properties.BuildInfo.VersionNumber, MelonUtils.HashCode, MelonUtils.CurrentPlatform, MelonUtils.CurrentDomain);

        public static void PrintIncompatibilities(Incompatibility[] incompatibilities, MelonBase melon)
        {
            if (incompatibilities == null || incompatibilities.Length == 0)
                return;
            var reasons = incompatibilities.Select(x => x switch
            {
                Incompatibility.Game => "games " + string.Join(", ", melon.Games.Select(g => $"'{g.Name}' by {g.Developer}").ToArray()),
                Incompatibility.GameVersion => "game versions " + string.Join(", ", melon.SupportedGameVersions.Select(v => v.Version).ToArray()),
                Incompatibility.ProcessName => "processes " + string.Join(", ", melon.SupportedProcesses.Select(p => p.EXE_Name).ToArray()),
                Incompatibility.Platform => "platforms " + string.Join(", ", melon.SupportedPlatforms.Platforms.Select(p => p.ToString()).ToArray()),
                Incompatibility.Domain => "domain " + melon.SupportedDomain.Domain,
                Incompatibility.MLVersion => $"MelonLoader {melon.SupportedMLVersion.SemVer}{(melon.SupportedMLVersion.IsMinimum ? " or higher" : "")}",
                _ => "MelonLoader build " + melon.SupportedMLBuild.HashCode,
            });
            MelonLogger.Error($"'{melon.Info.Name} v{melon.Info.Version}' is incompatible; it supports only {string.Join("; ", reasons.ToArray())}.");
        }

        public bool Register()
        {
            if (Registered)
                return false;
            if (FindMelon(Info.Name, Info.Author) != null)
            {
                MelonLogger.Warning($"Failed to register {MelonTypeName} '{MelonAssembly.Location}': A Melon with the same Name and Author is already registered!");
                return false;
            }
            var incompatibilities = FindIncompatiblitiesFromContext();
            if (incompatibilities.Length != 0)
            {
                PrintIncompatibilities(incompatibilities, this);
                return false;
            }

            OnMelonInitializing.Invoke(this);
            LoggerInstance ??= new MelonLogger.Instance(string.IsNullOrEmpty(ID) ? Info.Name : $"{ID}:{Info.Name}", ConsoleColor);
            HarmonyInstance ??= new HarmonyLib.Harmony($"{MelonAssembly.Assembly.FullName}:{Info.Name}");
            Registered = true;
            RegisterCallbacks();
            try
            {
                OnEarlyInitializeMelon();
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Failed to register {MelonTypeName} '{MelonAssembly.Location}': Melon failed to initialize!\n{ex}");
                AbortRegister();
                return false;
            }
            if (!RegisterInternal())
            {
                AbortRegister();
                return false;
            }

            _registeredMelons.Add(this);
            MelonLogger.Msg($"{MelonTypeName} '{Info.Name}' v{Info.Version} by {Info.Author}{(AdditionalCredits == null ? "" : $" ({AdditionalCredits.Credits})")} loaded from {Path.GetFileName(MelonAssembly.Location)}.");
            OnRegister.Invoke();
            OnMelonRegistered.Invoke(this);

            if (MelonEvents.OnApplicationStart.Disposed)
                LoaderInitialized();
            else
                MelonEvents.OnApplicationStart.Subscribe(LoaderInitialized, Priority, true);
            if (MelonEvents.OnApplicationLateStart.Disposed)
                OnLateInitializeMelon();
            else
                MelonEvents.OnApplicationLateStart.Subscribe(OnLateInitializeMelon, Priority, true);
            return true;
        }

        void AbortRegister()
        {
            Registered = false;
            // Drops what RegisterCallbacks subscribed; an assembly holds only this one melon (LoadMelons).
            MelonAssembly.OnUnregister.Invoke();
        }

        internal void HarmonyInit()
        {
            if (MelonAssembly.HarmonyDontPatchAll)
                return;
            foreach (var type in MelonAssembly.Assembly.GetValidTypes())
            {
                try
                {
                    var patched = HarmonyInstance.CreateClassProcessor(type, false).Patch();
                    if (MelonDebug.IsEnabled() && patched != null && patched.Count > 0)
                        LoggerInstance.Msg("HarmonyInit PatchAll: " + type.FullName);
                }
                catch (Exception ex)
                {
                    LoggerInstance.Error("Failed to HarmonyInit PatchAll: " + type.FullName);
                    LoggerInstance.Error(ex);
                }
            }
        }

        void LoaderInitialized()
        {
            try
            {
                OnInitializeMelon();
            }
            catch (Exception ex)
            {
                LoggerInstance.Error(ex);
            }
        }

        private protected virtual bool RegisterInternal() => true;

        private protected virtual void UnregisterInternal() { }

        bool IsOverridden(string methodName)
        {
            var method = GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            return method != null && method.DeclaringType != typeof(MelonBase);
        }

        private protected virtual void RegisterCallbacks()
        {
            MelonEvents.OnApplicationQuit.Subscribe(OnApplicationQuit, Priority);
            if (IsOverridden(nameof(OnUpdate)))
                MelonEvents.OnUpdate.Subscribe(OnUpdate, Priority);
            if (IsOverridden(nameof(OnLateUpdate)))
                MelonEvents.OnLateUpdate.Subscribe(OnLateUpdate, Priority);
            if (IsOverridden(nameof(OnGUI)))
                MelonEvents.OnGUI.Subscribe(OnGUI, Priority);
            if (IsOverridden(nameof(OnFixedUpdate)))
                MelonEvents.OnFixedUpdate.Subscribe(OnFixedUpdate, Priority);
            MelonEvents.OnApplicationLateStart.Subscribe(OnApplicationLateStart, Priority);
            MelonPreferences.OnPreferencesLoaded.Subscribe(PrefsLoaded, Priority);
            MelonPreferences.OnPreferencesSaved.Subscribe(PrefsSaved, Priority);
        }

        void PrefsSaved(string path)
        {
            OnPreferencesSaved(path);
            OnPreferencesSaved();
            OnModSettingsApplied();
        }

        void PrefsLoaded(string path)
        {
            OnPreferencesLoaded(path);
            OnPreferencesLoaded();
        }

        public static MelonBase FindMelon(string melonName, string melonAuthor) => _registeredMelons.Find(x => x.Info.Name == melonName && x.Info.Author == melonAuthor);

        public void Unregister(string reason = null, bool silent = false)
        {
            if (Registered)
                MelonAssembly.UnregisterMelons(reason, silent);
        }

        internal void UnregisterInstance(string reason, bool silent)
        {
            if (!Registered)
                return;
            try
            {
                OnDeinitializeMelon();
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Failed to properly unregister {MelonTypeName} '{MelonAssembly.Location}': Melon failed to deinitialize!\n{ex}");
            }
            UnregisterInternal();
            _registeredMelons.Remove(this);
            HarmonyInstance.UnpatchSelf();
            Registered = false;
            if (!silent)
                MelonLogger.Msg($"{MelonTypeName} '{Info.Name}' deinitialized{(string.IsNullOrEmpty(reason) ? "" : $": {reason}")}.");
            OnUnregister.Invoke();
            OnMelonUnregistered.Invoke(this);
        }

        public static void ExecuteAll(LemonAction<MelonBase> func, bool unregisterOnFail = false, string unregistrationReason = null)
            => ExecuteList(func, _registeredMelons, unregisterOnFail, unregistrationReason);

        public static void ExecuteList<T>(LemonAction<T> func, List<T> melons, bool unregisterOnFail = false, string unregistrationReason = null) where T : MelonBase
        {
            var failed = new List<T>();
            foreach (var melon in melons.ToArray())
            {
                if (!melon.Registered)
                    continue;
                try
                {
                    func(melon);
                }
                catch (Exception ex)
                {
                    melon.LoggerInstance.Error(ex.ToString());
                    failed.Add(melon);
                }
            }
            if (unregisterOnFail)
                failed.ForEach(x => x.Unregister(unregistrationReason));
        }

        public static void SendMessageAll(string name, params object[] arguments)
        {
            foreach (var melon in _registeredMelons.ToArray())
            {
                if (!melon.Registered)
                    continue;
                try
                {
                    melon.SendMessage(name, arguments);
                }
                catch (Exception ex)
                {
                    melon.LoggerInstance.Error(ex.ToString());
                }
            }
        }

        public object SendMessage(string name, params object[] arguments)
        {
            var method = Info.SystemType.GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            return method?.Invoke(method.IsStatic ? null : this, arguments);
        }
    }

    public abstract class MelonTypeBase<T> : MelonBase where T : MelonTypeBase<T>
    {
        internal new static List<T> _registeredMelons = new List<T>();

        public new static ReadOnlyCollection<T> RegisteredMelons => _registeredMelons.AsReadOnly();

        public static string TypeName { get; protected internal set; }

        public sealed override string MelonTypeName => TypeName;

        static MelonTypeBase() => RuntimeHelpers.RunClassConstructor(typeof(T).TypeHandle);

        private protected override bool RegisterInternal()
        {
            if (!base.RegisterInternal())
                return false;
            _registeredMelons.Add((T)this);
            return true;
        }

        private protected override void UnregisterInternal() => _registeredMelons.Remove((T)this);

        public static void ExecuteAll(LemonAction<T> func, bool unregisterOnFail = false, string unregistrationReason = null)
            => ExecuteList(func, _registeredMelons, unregisterOnFail, unregistrationReason);
    }

    public abstract class MelonMod : MelonTypeBase<MelonMod>
    {
        static MelonMod() => TypeName = "Mod";

        private protected override bool RegisterInternal()
        {
            try
            {
                OnPreSupportModule();
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Failed to register {MelonTypeName} '{MelonAssembly.Location}': Melon failed to initialize in the deprecated OnPreSupportModule callback!\n{ex}");
                return false;
            }
            if (!base.RegisterInternal())
                return false;
            if (MelonEvents.MelonHarmonyInit.Disposed)
                HarmonyInit();
            else
                MelonEvents.MelonHarmonyInit.Subscribe(HarmonyInit, Priority, true);
            return true;
        }

        private protected override void RegisterCallbacks()
        {
            base.RegisterCallbacks();
            MelonEvents.OnSceneWasLoaded.Subscribe(OnSceneWasLoaded, Priority);
            MelonEvents.OnSceneWasInitialized.Subscribe(OnSceneWasInitialized, Priority);
            MelonEvents.OnSceneWasUnloaded.Subscribe(OnSceneWasUnloaded, Priority);
            MelonEvents.OnSceneWasLoaded.Subscribe((index, name) => OnLevelWasLoaded(index), Priority);
            MelonEvents.OnSceneWasInitialized.Subscribe((index, name) => OnLevelWasInitialized(index), Priority);
            MelonEvents.OnApplicationStart.Subscribe(OnApplicationStart, Priority);
        }

        public virtual void OnSceneWasLoaded(int buildIndex, string sceneName) { }
        public virtual void OnSceneWasInitialized(int buildIndex, string sceneName) { }
        public virtual void OnSceneWasUnloaded(int buildIndex, string sceneName) { }
        public virtual void OnLevelWasLoaded(int level) { }
        public virtual void OnLevelWasInitialized(int level) { }
    }

    public abstract class MelonPlugin : MelonTypeBase<MelonPlugin>
    {
        static MelonPlugin() => TypeName = "Plugin";

        private protected override void RegisterCallbacks()
        {
            base.RegisterCallbacks();
            MelonEvents.OnPreInitialization.Subscribe(OnPreInitialization, Priority);
            MelonEvents.OnApplicationEarlyStart.Subscribe(OnApplicationEarlyStart, Priority);
            MelonEvents.OnPreModsLoaded.Subscribe(OnPreModsLoaded, Priority);
            MelonEvents.OnPreModsLoaded.Subscribe(OnApplicationStart, Priority);
            MelonEvents.OnApplicationStart.Subscribe(OnApplicationStarted, Priority);
            MelonEvents.OnPreSupportModule.Subscribe(OnPreSupportModule, Priority);
        }

        private protected override bool RegisterInternal()
        {
            if (!base.RegisterInternal())
                return false;
            if (MelonEvents.MelonHarmonyEarlyInit.Disposed)
                HarmonyInit();
            else
                MelonEvents.MelonHarmonyEarlyInit.Subscribe(HarmonyInit, Priority, true);
            return true;
        }

        public virtual void OnPreInitialization() { }
        public virtual void OnApplicationEarlyStart() { }
        public virtual void OnPreModsLoaded() { }
        public virtual void OnApplicationStarted() { }
    }

    public static class Melon<T> where T : MelonBase
    {
        static T _instance;

        public static T Instance => _instance ??= MelonAssembly.FindMelonInstance<T>();

        public static MelonLogger.Instance Logger => Instance?.LoggerInstance;
    }

    public sealed class RottenMelon
    {
        public readonly Assembly assembly;
        public readonly Type type;
        public readonly string errorMessage;
        public readonly string exception;

        public RottenMelon(MelonAssembly assembly, string errorMessage) : this(assembly.Assembly, errorMessage, string.Empty) { }
        public RottenMelon(MelonAssembly assembly, string errorMessage, string exception) : this(assembly.Assembly, errorMessage, exception) { }
        public RottenMelon(MelonAssembly assembly, string errorMessage, Exception exception) : this(assembly.Assembly, errorMessage, exception?.ToString()) { }
        public RottenMelon(Type type, string errorMessage) : this(type, errorMessage, string.Empty) { }
        public RottenMelon(Type type, string errorMessage, string exception) : this(type.Assembly, errorMessage, exception) => this.type = type;
        public RottenMelon(Type type, string errorMessage, Exception exception) : this(type, errorMessage, exception?.ToString()) { }
        public RottenMelon(Assembly assembly, string errorMessage) : this(assembly, errorMessage, string.Empty) { }
        public RottenMelon(Assembly assembly, string errorMessage, Exception exception) : this(assembly, errorMessage, exception?.ToString()) { }

        public RottenMelon(Assembly assembly, string errorMessage, string exception)
        {
            this.assembly = assembly;
            this.errorMessage = errorMessage;
            this.exception = exception;
        }
    }

    public sealed class MelonAssembly
    {
        public static readonly MelonEvent<Assembly> OnAssemblyResolving = new MelonEvent<Assembly>();

        internal static List<MelonAssembly> loadedAssemblies = new List<MelonAssembly>();
        internal static readonly Dictionary<Assembly, MelonAssembly> loadedByAssembly = new Dictionary<Assembly, MelonAssembly>();

        internal static MelonAssembly FindByAssembly(Assembly assembly)
            => assembly != null && loadedByAssembly.TryGetValue(assembly, out var ma) ? ma : null;

        public static ReadOnlyCollection<MelonAssembly> LoadedAssemblies => loadedAssemblies.AsReadOnly();

        public readonly MelonEvent OnUnregister = new MelonEvent();

        readonly List<MelonBase> loadedMelons = new List<MelonBase>();
        readonly List<RottenMelon> rottenMelons = new List<RottenMelon>();
        bool melonsLoaded;
        string hash;

        public bool HarmonyDontPatchAll { get; private set; } = true;
        public string Hash => hash ??= MelonUtils.ComputeSimpleSHA256Hash(Location);
        public Assembly Assembly { get; private set; }
        public string Location { get; private set; }
        public ReadOnlyCollection<MelonBase> LoadedMelons => loadedMelons.AsReadOnly();
        public ReadOnlyCollection<RottenMelon> RottenMelons => rottenMelons.AsReadOnly();

        MelonAssembly(Assembly assembly, string location)
        {
            Assembly = assembly;
            Location = location ?? "";
        }

        public static T FindMelonInstance<T>() where T : MelonBase
        {
            foreach (var assembly in loadedAssemblies)
                foreach (var melon in assembly.loadedMelons)
                    if (melon is T result)
                        return result;
            return null;
        }

        public static MelonAssembly GetMelonAssemblyOfMember(MemberInfo member, object obj = null)
        {
            if (member == null)
                return null;
            if (obj is MelonBase melon)
                return melon.MelonAssembly;
            var assembly = member.DeclaringType?.Assembly;
            return FindByAssembly(assembly);
        }

        public static MelonAssembly LoadMelonAssembly(string path, bool loadMelons = true)
        {
            if (path == null)
            {
                MelonLogger.Error("Failed to load a Melon Assembly: Path cannot be null.");
                return null;
            }
            path = Path.GetFullPath(path);
            try
            {
#if IL2CPP
                var assembly = Assembly.LoadFrom(InteropNames.Prepare(path, MelonLoader.Utils.MelonEnvironment.Il2CppAssembliesDirectory));
#else
                var assembly = Assembly.LoadFrom(path);
#endif
                return LoadMelonAssembly(path, assembly, loadMelons);
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Failed to load Melon Assembly from '{path}':\n{ex}");
                return null;
            }
        }

        public static MelonAssembly LoadRawMelonAssembly(string path, byte[] assemblyData, byte[] symbolsData = null, bool loadMelons = true)
        {
            if (assemblyData == null)
            {
                MelonLogger.Error("Failed to load a Melon Assembly: assemblyData cannot be null.");
                return null;
            }
            try
            {
                return LoadMelonAssembly(path, symbolsData != null ? Assembly.Load(assemblyData, symbolsData) : Assembly.Load(assemblyData), loadMelons);
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Failed to load Melon Assembly from raw Assembly Data (length {assemblyData.Length}):\n{ex}");
                return null;
            }
        }

        public static MelonAssembly LoadMelonAssembly(string path, Assembly assembly, bool loadMelons = true)
        {
            if (assembly == null)
            {
                MelonLogger.Error("Failed to load a Melon Assembly: Assembly cannot be null.");
                return null;
            }
            if (path == null || !File.Exists(path))
                path = assembly.Location;
            var melonAssembly = loadedAssemblies.Find(x => x.Assembly.FullName == assembly.FullName);
            if (melonAssembly != null)
                return melonAssembly;

            OnAssemblyResolving.Invoke(assembly);
            melonAssembly = new MelonAssembly(assembly, path);
            loadedAssemblies.Add(melonAssembly);
            loadedByAssembly[assembly] = melonAssembly;
            if (loadMelons)
                melonAssembly.LoadMelons();
            return melonAssembly;
        }

        public void UnregisterMelons(string reason = null, bool silent = false)
        {
            foreach (var melon in loadedMelons)
                melon.UnregisterInstance(reason, silent);
            OnUnregister.Invoke();
        }

        public void LoadMelons()
        {
            if (melonsLoaded)
                return;
            melonsLoaded = true;
#if IL2CPP
            RegisterTypeInIl2Cpp.RegisterAssembly(Assembly);
#endif
            MelonEvents.OnApplicationDefiniteQuit.Subscribe(() => UnregisterMelons(null, true));

            var info = SafeGetAttribute<MelonInfoAttribute>();
            if (info?.SystemType != null && info.SystemType.IsSubclassOf(typeof(MelonBase)))
            {
                if (info.SystemType == typeof(MelonMod) || info.SystemType == typeof(MelonPlugin))
                    rottenMelons.Add(new RottenMelon(Assembly, info.SystemType.FullName + " cannot be used for MelonInfoAttribute.SystemType"));
                else
                {
                    MelonBase melon = null;
                    try
                    {
                        melon = (MelonBase)Activator.CreateInstance(info.SystemType, true);
                    }
                    catch (Exception ex)
                    {
                        rottenMelons.Add(new RottenMelon(info.SystemType, "Failed to create an instance of the Melon.", ex));
                    }
                    if (melon != null)
                    {
                        melon.Info = info;
                        melon.MelonAssembly = this;
                        melon.AdditionalCredits = SafeGetAttribute<MelonAdditionalCreditsAttribute>();
                        melon.Priority = SafeGetAttribute<MelonPriorityAttribute>()?.Priority ?? 0;
                        melon.ConsoleColor = SafeGetAttribute<MelonColorAttribute>()?.DrawingColor ?? MelonLogger.DefaultMelonColor;
                        melon.AuthorConsoleColor = SafeGetAttribute<MelonAuthorColorAttribute>()?.DrawingColor ?? MelonLogger.DefaultTextColor;
                        melon.SupportedProcesses = SafeGetAttributes<MelonProcessAttribute>();
                        melon.Games = SafeGetAttributes<MelonGameAttribute>();
                        melon.SupportedGameVersions = SafeGetAttributes<MelonGameVersionAttribute>();
                        melon.SupportedPlatforms = SafeGetAttribute<MelonPlatformAttribute>();
                        melon.SupportedDomain = SafeGetAttribute<MelonPlatformDomainAttribute>();
                        melon.SupportedMLVersion = SafeGetAttribute<VerifyLoaderVersionAttribute>();
                        melon.SupportedMLBuild = SafeGetAttribute<VerifyLoaderBuildAttribute>();
                        melon.OptionalDependencies = SafeGetAttribute<MelonOptionalDependenciesAttribute>();
                        melon.ID = SafeGetAttribute<MelonIDAttribute>()?.ID;
                        HarmonyDontPatchAll = SafeGetAttribute<HarmonyDontPatchAllAttribute>() != null;
                        loadedMelons.Add(melon);
                    }
                }
            }

            foreach (var rotten in rottenMelons)
                MelonLogger.Error($"Failed to load Melon '{rotten.type?.FullName ?? rotten.assembly?.GetName().Name}': {rotten.errorMessage}{(string.IsNullOrEmpty(rotten.exception) ? "" : "\n" + rotten.exception)}");
        }

        T SafeGetAttribute<T>() where T : Attribute => SafeGetAttributes<T>().FirstOrDefault();

        T[] SafeGetAttributes<T>() where T : Attribute
        {
            try
            {
                return Assembly.GetCustomAttributes(typeof(T), true).Cast<T>().ToArray();
            }
            catch (Exception ex)
            {
                rottenMelons.Add(new RottenMelon(Assembly, $"Failed to read {typeof(T).Name}.", ex));
                return new T[0];
            }
        }
    }
}
