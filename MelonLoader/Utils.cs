using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HarmonyLib;
using MelonLoader.Utils;
using Semver;

namespace MelonLoader.Properties
{
    public static class BuildInfo
    {
        public const string Name = "MelonLoader";
        public const string Description = "The World's First Universal Mod Loader for Unity Games compatible with both Il2Cpp and Mono.";
        public const string Author = "Lava Gang";
        public const string Company = "discord.gg/2Wn3N2P";
        public static string Version { get; } = "0.7.3";
        public static SemVersion VersionNumber { get; } = new SemVersion(0, 7, 3);
    }
}

namespace MelonLoader
{
    public static class BuildInfo
    {
        public static string Name => Properties.BuildInfo.Name;
        public static string Description => Properties.BuildInfo.Description;
        public static string Author => Properties.BuildInfo.Author;
        public static string Company => Properties.BuildInfo.Company;
        public static string Version => Properties.BuildInfo.Version;
        public static SemVersion VersionNumber => Properties.BuildInfo.VersionNumber;
    }

    public class MelonCoroutines
    {
#if IL2CPP
        sealed class CoroEntry
        {
            public readonly IEnumerator Root;
            public readonly Stack<IEnumerator> Stack = new Stack<IEnumerator>();
            public bool WaitFixedUpdate;
            public bool WaitEndOfFrame;
            public Func<bool> WaitCondition;
            public bool Stopped;

            public CoroEntry(IEnumerator root)
            {
                Root = root;
                Stack.Push(root);
            }
        }

        static readonly object sync = new object();
        static readonly List<CoroEntry> active = new List<CoroEntry>();
        static readonly List<CoroEntry> pending = new List<CoroEntry>();

        public static object Start(IEnumerator routine)
        {
            if (routine == null)
                return null;
            var entry = new CoroEntry(routine);
            lock (sync)
                pending.Add(entry);
            return entry;
        }

        public static void Stop(object coroutineToken)
        {
            if (coroutineToken == null)
                return;
            lock (sync)
            {
                for (var i = pending.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(pending[i], coroutineToken) || ReferenceEquals(pending[i].Root, coroutineToken))
                    {
                        pending[i].Stopped = true;
                        pending.RemoveAt(i);
                    }
                for (var i = 0; i < active.Count; i++)
                    if (ReferenceEquals(active[i], coroutineToken) || ReferenceEquals(active[i].Root, coroutineToken))
                        active[i].Stopped = true;
            }
        }

        internal static void ProcessUpdate()
        {
            DrainPending();
            StepAll(fixedUpdate: false, endOfFrame: false);
        }

        internal static void ProcessFixedUpdate()
        {
            DrainPending();
            StepAll(fixedUpdate: true, endOfFrame: false);
        }

        internal static void ProcessEndOfFrame() => StepAll(fixedUpdate: false, endOfFrame: true);

        static void DrainPending()
        {
            lock (sync)
            {
                if (pending.Count == 0)
                    return;
                active.AddRange(pending);
                pending.Clear();
            }
        }

        static void StepAll(bool fixedUpdate, bool endOfFrame)
        {
            if (active.Count == 0)
                return;
            var count = active.Count;
            for (var i = 0; i < count; i++)
            {
                var entry = active[i];
                if (entry.Stopped)
                    continue;
                if (fixedUpdate)
                {
                    if (!entry.WaitFixedUpdate)
                        continue;
                    entry.WaitFixedUpdate = false;
                }
                else if (endOfFrame)
                {
                    if (!entry.WaitEndOfFrame)
                        continue;
                    entry.WaitEndOfFrame = false;
                }
                else
                {
                    if (entry.WaitFixedUpdate || entry.WaitEndOfFrame)
                        continue;
                    if (entry.WaitCondition != null)
                    {
                        bool stillWaiting;
                        try
                        {
                            stillWaiting = entry.WaitCondition();
                        }
                        catch (Exception ex)
                        {
                            MelonLogger.Error($"Exception in coroutine wait condition: {ex}");
                            entry.Stopped = true;
                            continue;
                        }
                        if (stillWaiting)
                            continue;
                        entry.WaitCondition = null;
                    }
                }
                Advance(entry);
            }
            lock (sync)
            {
                for (var i = active.Count - 1; i >= 0; i--)
                    if (active[i].Stopped)
                        active.RemoveAt(i);
            }
        }

        static void Advance(CoroEntry entry)
        {
            while (!entry.Stopped && entry.Stack.Count > 0)
            {
                var current = entry.Stack.Peek();
                bool hasNext;
                try
                {
                    hasNext = current.MoveNext();
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"Exception in coroutine: {ex}");
                    entry.Stopped = true;
                    return;
                }
                if (!hasNext)
                {
                    entry.Stack.Pop();
                    continue;
                }
                var yielded = current.Current;
                if (yielded == null)
                    return;
                if (yielded is IEnumerator nested)
                {
                    entry.Stack.Push(nested);
                    continue;
                }
                if (yielded is CoroEntry child)
                {
                    entry.WaitCondition = () => !child.Stopped;
                    return;
                }
                ClassifyYield(entry, yielded);
                return;
            }
            entry.Stopped = true;
        }

        static void ClassifyYield(CoroEntry entry, object yielded)
        {
            // Guard each optional Unity yield type behind a NoInlining helper so stripped games never fail to JIT.
            var fullName = yielded.GetType().FullName;
            if (fullName == "UnityEngine.WaitForFixedUpdate")
            {
                entry.WaitFixedUpdate = true;
                return;
            }
            if (fullName == "UnityEngine.WaitForEndOfFrame")
            {
                entry.WaitEndOfFrame = true;
                return;
            }
            if (fullName == "UnityEngine.WaitForSeconds")
            {
                SetWaitForSeconds(entry, yielded);
                return;
            }
            if (fullName == "UnityEngine.WaitForSecondsRealtime")
            {
                SetWaitForSecondsRealtime(entry, yielded);
                return;
            }
            if (fullName == "UnityEngine.WaitUntil")
            {
                SetWaitUntil(entry, yielded);
                return;
            }
            if (fullName == "UnityEngine.WaitWhile")
            {
                SetWaitWhile(entry, yielded);
                return;
            }
            try
            {
                TrySetAsyncOperation(entry, yielded);
            }
            catch (TypeLoadException)
            {
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SetWaitForSeconds(CoroEntry entry, object yielded)
        {
            var seconds = ((UnityEngine.WaitForSeconds)yielded).m_Seconds;
            if (seconds > 0f)
            {
                var until = UnityEngine.Time.time + seconds;
                entry.WaitCondition = () => UnityEngine.Time.time < until;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SetWaitForSecondsRealtime(CoroEntry entry, object yielded)
        {
            var wait = (UnityEngine.WaitForSecondsRealtime)yielded;
            entry.WaitCondition = () => wait.keepWaiting;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SetWaitUntil(CoroEntry entry, object yielded)
        {
            var wait = (UnityEngine.WaitUntil)yielded;
            entry.WaitCondition = () => wait.keepWaiting;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SetWaitWhile(CoroEntry entry, object yielded)
        {
            var wait = (UnityEngine.WaitWhile)yielded;
            entry.WaitCondition = () => wait.keepWaiting;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void TrySetAsyncOperation(CoroEntry entry, object yielded)
        {
            if (yielded is UnityEngine.AsyncOperation op)
                entry.WaitCondition = () => !op.isDone;
        }
#else
        // Routines started before the host exists run once it does, as in MelonLoader.
        internal static readonly List<IEnumerator> queue = new List<IEnumerator>();

        public static object Start(IEnumerator routine)
        {
            if (Host.component == null)
            {
                queue.Add(routine);
                return routine;
            }
            return Host.component.StartCoroutine(routine);
        }

        public static void Stop(object coroutineToken)
        {
            if (Host.component == null)
                queue.Remove(coroutineToken as IEnumerator);
            else if (coroutineToken is UnityEngine.Coroutine coroutine)
                Host.component.StopCoroutine(coroutine);
            else if (coroutineToken is IEnumerator routine)
                Host.component.StopCoroutine(routine);
        }
#endif
    }

    public static class MelonHandler
    {
        public static string PluginsDirectory => MelonEnvironment.PluginsDirectory;
        public static string ModsDirectory => MelonEnvironment.ModsDirectory;
        public static List<MelonPlugin> Plugins => MelonTypeBase<MelonPlugin>.RegisteredMelons.ToList();
        public static List<MelonMod> Mods => MelonTypeBase<MelonMod>.RegisteredMelons.ToList();

        public static void LoadFromFile(string filelocation, bool is_plugin) => LoadFromFile(filelocation);
        public static void LoadFromByteArray(byte[] filedata, string filelocation) => LoadFromByteArray(filedata, null, filelocation);
        public static void LoadFromByteArray(byte[] filedata, string filelocation, bool is_plugin) => LoadFromByteArray(filedata, null, filelocation);
        public static void LoadFromAssembly(Assembly asm, string filelocation, bool is_plugin) => LoadFromAssembly(asm, filelocation);

        public static string GetMelonHash(MelonBase melonBase) => melonBase.MelonAssembly.Hash;
        public static bool IsMelonAlreadyLoaded(string name) => MelonBase._registeredMelons.Exists(x => x.Info.Name == name);
        public static bool IsPluginAlreadyLoaded(string name) => MelonTypeBase<MelonPlugin>._registeredMelons.Exists(x => x.Info.Name == name);
        public static bool IsModAlreadyLoaded(string name) => MelonTypeBase<MelonMod>._registeredMelons.Exists(x => x.Info.Name == name);

        public static void LoadFromFile(string filepath, string symbolspath = null) => Register(MelonAssembly.LoadMelonAssembly(filepath));
        public static void LoadFromByteArray(byte[] filedata, byte[] symbolsdata = null, string filepath = null) => Register(MelonAssembly.LoadRawMelonAssembly(filepath, filedata, symbolsdata));
        public static void LoadFromAssembly(Assembly asm, string filepath = null) => Register(MelonAssembly.LoadMelonAssembly(filepath, asm));

        static void Register(MelonAssembly melonAssembly)
        {
            if (melonAssembly != null)
                MelonBase.RegisterSorted(melonAssembly.LoadedMelons);
        }
    }

    public static class MelonUtils
    {
        public static MelonPlatformAttribute.CompatiblePlatforms CurrentPlatform { get; } =
            IsWindows ? (IntPtr.Size == 4 ? MelonPlatformAttribute.CompatiblePlatforms.WINDOWS_X86 : MelonPlatformAttribute.CompatiblePlatforms.WINDOWS_X64)
            : IsMac ? MelonPlatformAttribute.CompatiblePlatforms.MAC : MelonPlatformAttribute.CompatiblePlatforms.LINUX;
#if IL2CPP
        public static MelonPlatformDomainAttribute.CompatibleDomains CurrentDomain => MelonPlatformDomainAttribute.CompatibleDomains.IL2CPP;
#else
        public static MelonPlatformDomainAttribute.CompatibleDomains CurrentDomain => MelonPlatformDomainAttribute.CompatibleDomains.MONO;
#endif
        static MelonGameAttribute currentGame;
        // Lazy: Unity's API answers on the main thread only.
        public static MelonGameAttribute CurrentGameAttribute => currentGame ??= new MelonGameAttribute(GameDeveloper, GameName);
        // Not MelonLoader's build, so it matches no VerifyLoaderBuild hash.
        public static string HashCode => "";

        public static PlatformID GetPlatform => Environment.OSVersion.Platform;
#if IL2CPP
        public static bool IsUnix => OperatingSystem.IsLinux();
        public static bool IsWindows => OperatingSystem.IsWindows();
        public static bool IsMac => OperatingSystem.IsMacOS();
#else
        public static bool IsWindows => GetPlatform is PlatformID.Win32NT or PlatformID.Win32S or PlatformID.Win32Windows or PlatformID.WinCE;
        public static bool IsMac => GetPlatform == PlatformID.MacOSX || (GetPlatform == PlatformID.Unix && Directory.Exists("/System/Library/CoreServices"));
        public static bool IsUnix => GetPlatform == PlatformID.Unix && !IsMac;
#endif

        public static string BaseDirectory => MelonEnvironment.MelonBaseDirectory;
        public static string GameDirectory => MelonEnvironment.GameRootDirectory;
        public static string MelonLoaderDirectory => MelonEnvironment.MelonLoaderDirectory;
        public static string UserDataDirectory => MelonEnvironment.UserDataDirectory;
        public static string UserLibsDirectory => MelonEnvironment.UserLibsDirectory;

        public static string GameDeveloper => Or(UnityEngine.Application.companyName);
        public static string GameName => Or(UnityEngine.Application.productName);
        public static string GameVersion => Or(UnityEngine.Application.version);

        static string Or(string value) => string.IsNullOrEmpty(value) ? "UNKNOWN" : value;

        public static T Clamp<T>(T value, T min, T max) where T : IComparable<T> => value.CompareTo(min) < 0 ? min : value.CompareTo(max) > 0 ? max : value;

        public static bool IsGame32Bit() => IntPtr.Size == 4;
#if IL2CPP
        public static bool IsGameIl2Cpp() => true;
#else
        public static bool IsGameIl2Cpp() => false;
#endif
        public static bool IsOldMono() => false;
        public static bool IsUnderWineOrSteamProton() => IsWindows && Environment.GetEnvironmentVariable("WINEPREFIX") != null;
        public static string GetPathAncestor(string path, int parentLevel)
        {
            for (var i = 0; i < parentLevel && path != null; i++)
                path = Path.GetDirectoryName(path);
            return path;
        }

        public static string GetUnityVersion() => UnityEngine.Application.unityVersion;
        public static string GetApplicationPath() => MelonEnvironment.GameExecutablePath;
        public static string GetGameDataDirectory() => MelonEnvironment.UnityGameDataDirectory;
        public static string GetManagedDirectory() => MelonEnvironment.UnityGameManagedDirectory;
        public static void SetConsoleTitle(string title) { }
        public static string GetFileProductName(string filepath) => FileVersionInfo.GetVersionInfo(filepath).ProductName;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MelonBase GetMelonFromStackTrace() => GetMelonFromStackTraceFast(1);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static MelonBase GetMelonFromStackTraceFast(int skip)
        {
            if (MelonAssembly.loadedByAssembly.Count == 0)
                return null;
            var ours = typeof(MelonUtils).Assembly;
            var nextSkip = skip;
            for (var probe = 0; probe < 2; probe++)
            {
                var method = new StackFrame(nextSkip, false).GetMethod();
                if (method == null)
                    return null;
                nextSkip++;
                var assembly = method.DeclaringType?.Assembly;
                if (assembly == null || assembly == ours)
                    continue;
                var ma = MelonAssembly.FindByAssembly(assembly);
                if (ma != null && ma.LoadedMelons.Count > 0)
                    return ma.LoadedMelons[0];
                break;
            }
            var frames = new StackTrace(nextSkip, false).GetFrames();
            if (frames == null)
                return null;
            for (var i = 0; i < frames.Length; i++)
            {
                var assembly = frames[i].GetMethod()?.DeclaringType?.Assembly;
                if (assembly == null || assembly == ours)
                    continue;
                var ma = MelonAssembly.FindByAssembly(assembly);
                if (ma != null && ma.LoadedMelons.Count > 0)
                    return ma.LoadedMelons[0];
            }
            return null;
        }

        public static MelonBase GetMelonFromStackTrace(StackTrace st, bool allFrames = false)
        {
            if (MelonAssembly.loadedByAssembly.Count == 0)
                return null;
            var frames = st.GetFrames();
            if (frames == null)
                return null;
            var limit = allFrames ? frames.Length : Math.Min(3, frames.Length);
            for (var i = 0; i < limit; i++)
            {
                var assembly = frames[i].GetMethod()?.DeclaringType?.Assembly;
                var ma = assembly == null ? null : MelonAssembly.FindByAssembly(assembly);
                if (ma != null && ma.LoadedMelons.Count > 0)
                    return ma.LoadedMelons[0];
            }
            return null;
        }

        public static string ComputeSimpleSHA256Hash(string filePath) => File.Exists(filePath) ? SHA256.Create().ComputeHash(File.ReadAllBytes(filePath)).ToString("X2") : null;
        public static string ComputeSimpleSHA512Hash(string filePath) => File.Exists(filePath) ? SHA512.Create().ComputeHash(File.ReadAllBytes(filePath)).ToString("X2") : null;

        public static string ToString(this byte[] data) => string.Concat(data.Select(x => x.ToString()).ToArray());
        public static string ToString(this byte[] data, string format) => string.Concat(data.Select(x => x.ToString(format)).ToArray());
        public static string ToString(this byte[] data, IFormatProvider provider) => string.Concat(data.Select(x => x.ToString(provider)).ToArray());
        public static string ToString(this byte[] data, string format, IFormatProvider provider) => string.Concat(data.Select(x => x.ToString(format, provider)).ToArray());

        public static T PullAttributeFromAssembly<T>(Assembly asm, bool inherit = false) where T : Attribute => PullAttributesFromAssembly<T>(asm, inherit).FirstOrDefault();

        public static T[] PullAttributesFromAssembly<T>(Assembly asm, bool inherit = false) where T : Attribute
        {
            try
            {
                return asm.GetCustomAttributes(typeof(T), inherit).Cast<T>().ToArray();
            }
            catch (Exception)
            {
                return new T[0];
            }
        }

        public static bool IsTypeEqualToName(Type type1, string type2) => type1.Name == type2 || type1.BaseType != null && IsTypeEqualToName(type1.BaseType, type2);
        public static bool IsTypeEqualToFullName(Type type1, string type2) => type1.FullName == type2 || type1.BaseType != null && IsTypeEqualToFullName(type1.BaseType, type2);

        public static string MakePlural(this string str, int amount) => amount == 1 ? str : str + "s";

        public static IEnumerable<Type> GetValidTypes(this Assembly asm) => GetValidTypes(asm, null);

        public static IEnumerable<Type> GetValidTypes(this Assembly asm, LemonFunc<Type, bool> predicate)
        {
            IEnumerable<Type> types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            catch (Exception)
            {
                types = new Type[0];
            }
            return types.Where(x => x != null && (predicate == null || predicate(x)));
        }

        public static Type GetValidType(this Assembly asm, string typeName) => GetValidType(asm, typeName, null);
        public static Type GetValidType(this Assembly asm, string typeName, LemonFunc<Type, bool> predicate) => asm.GetValidTypes(x => x.FullName == typeName && (predicate == null || predicate(x))).FirstOrDefault();

        public static bool IsNotImplemented(this MethodBase methodBase)
        {
            var body = methodBase.GetMethodBody()?.GetILAsByteArray();
            // newobj NotImplementedException::.ctor; throw
            return body != null && body.Length == 6 && body[0] == 0x73 && body[5] == 0x7A
                && methodBase.Module.ResolveMethod(BitConverter.ToInt32(body, 1))?.DeclaringType == typeof(NotImplementedException);
        }

        public static bool IsManagedDLL(string path)
        {
            if (!string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                AssemblyName.GetAssemblyName(path);
                return true;
            }
            catch (FileLoadException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void TryPatchAll(this Harmony harmony, Assembly assembly) => TryPatchAll(harmony, assembly, false);

        public static List<MethodInfo> TryPatchAll(this Harmony harmony, Assembly assembly, bool allowUnannotatedType)
            => assembly.GetValidTypes().SelectMany(type => TryPatchAll(harmony, type, allowUnannotatedType) ?? new List<MethodInfo>()).ToList();

        public static void TryPatchAll(this Harmony harmony, Type type) => TryPatchAll(harmony, type, false);

        public static List<MethodInfo> TryPatchAll(this Harmony harmony, Type type, bool allowUnannotatedType)
        {
            try
            {
                return harmony.CreateClassProcessor(type, allowUnannotatedType).Patch();
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"Failed to apply Harmony patches of {type.FullName}: {ex}");
                return null;
            }
        }

        public static HarmonyMethod ToNewHarmonyMethod(this MethodInfo methodInfo) => methodInfo == null ? null : new HarmonyMethod(methodInfo);

        public static bool ContainsExtension(this string path) => !string.IsNullOrEmpty(Path.GetExtension(path));
    }
}

namespace MelonLoader.Utils
{
    public static class MelonEnvironment
    {
#if IL2CPP
        public static bool IsDotnetRuntime => true;
        public static bool IsMonoRuntime => false;
#else
        public static bool IsDotnetRuntime => false;
        public static bool IsMonoRuntime => true;
#endif
        public static string MelonBaseDirectory => Host.BaseDirectory;
        public static string GameExecutablePath { get; } = ResolveGameExecutablePath();

        static string ResolveGameExecutablePath()
        {
            var env = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH");
            if (!string.IsNullOrEmpty(env))
                return env;
            try
            {
                return Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
        public static string MelonLoaderDirectory => Path.Combine(MelonBaseDirectory, "MelonLoader");
        public static string GameRootDirectory => Host.GameRootDirectory;
        public static string DependenciesDirectory => Path.Combine(MelonLoaderDirectory, "Dependencies");
        public static string SupportModuleDirectory => Path.Combine(DependenciesDirectory, "SupportModules");
        public static string CompatibilityLayerDirectory => Path.Combine(DependenciesDirectory, "CompatibilityLayers");
        public static string Il2CppAssemblyGeneratorDirectory => Path.Combine(DependenciesDirectory, "Il2CppAssemblyGenerator");
        public static string ModsDirectory => Host.ModsDirectory ?? Path.Combine(MelonBaseDirectory, "Mods");
        // NeoUMM keeps everything of a MelonLoader mod in its own folder in Mods/: a mod asking for these gets that folder.
        public static string PluginsDirectory => Host.CallerFolder() ?? Path.Combine(MelonBaseDirectory, "Plugins");
        public static string UserLibsDirectory => Host.CallerFolder() ?? Path.Combine(MelonBaseDirectory, "UserLibs");
        public static string UserDataDirectory => Path.Combine(MelonBaseDirectory, "UserData");
        public static string MelonLoaderLogsDirectory => Path.Combine(MelonLoaderDirectory, "Logs");
#if IL2CPP
        public static string OurRuntimeDirectory => Path.Combine(MelonLoaderDirectory, "net6");
#else
        public static string OurRuntimeDirectory => Path.Combine(MelonLoaderDirectory, "net35");
#endif
        public static string GameExecutableName => Path.GetFileNameWithoutExtension(GameExecutablePath);
        public static string UnityGameDataDirectory => UnityEngine.Application.dataPath;
        public static string UnityGameManagedDirectory => Path.Combine(UnityGameDataDirectory, "Managed");
        public static string Il2CppDataDirectory => Path.Combine(UnityGameDataDirectory, "il2cpp_data");
        public static string UnityPlayerPath => Path.Combine(GameRootDirectory, "UnityPlayer.dll");
        public static string MelonManagedDirectory => Path.Combine(DependenciesDirectory, "Mono");
#if IL2CPP
        public static string Il2CppAssembliesDirectory => Path.Combine(MelonBaseDirectory, "NeoUMM", "interop");
#else
        public static string Il2CppAssembliesDirectory => Path.Combine(MelonLoaderDirectory, "Il2CppAssemblies");
#endif
    }
}
