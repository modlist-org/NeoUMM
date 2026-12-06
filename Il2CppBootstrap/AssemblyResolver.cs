using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using Il2CppInterop.Runtime;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal sealed class AssemblyResolver
    {
        private readonly Dictionary<string, string>[] _dirIndices;
        private readonly ConcurrentDictionary<string, Assembly> _loadedCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly string? _gameAssemblyPath;
        private readonly BootstrapLog? _log;
        private readonly ThreadLocal<HashSet<string>> _inProgress = new(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        private readonly object _nativeLock = new();
        private IntPtr _gameAssemblyHandle;
        private int _installed;
        private int _loadedCacheSeeded;

        public AssemblyResolver(string il2cppDir, string interopDir, BootstrapLog? log = null, string? gameAssemblyPath = null)
        {
            _dirIndices = new[] { IndexDirectory(il2cppDir), IndexDirectory(interopDir) };
            _log = log;
            _gameAssemblyPath = gameAssemblyPath;
        }

        public void Install()
        {
            if (Interlocked.Exchange(ref _installed, 1) != 0)
                return;

            AssemblyLoadContext.Default.Resolving += Resolve;
            if (!string.IsNullOrEmpty(_gameAssemblyPath))
            {
                AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveUnmanaged;
                try
                {
                    NativeLibrary.SetDllImportResolver(typeof(IL2CPP).Assembly, ResolveDllImport);
                }
                catch (InvalidOperationException)
                {
                    // Resolver already registered for Il2CppInterop.Runtime.
                }
            }
        }

        private const string TpaKey = "TRUSTED_PLATFORM_ASSEMBLIES";

        /// <summary>
        /// Doorstop starts CoreCLR with only APP_PATHS, so TRUSTED_PLATFORM_ASSEMBLIES is unset. Mono.Cecil's
        /// netstandard resolver only looks there for framework assemblies, so HarmonyX's DelegateTypeFactory
        /// (used by every Il2CppInterop detour) fails to resolve System.Private.CoreLib. Must run before any
        /// Cecil resolve: Cecil caches the TPA map once per process.
        /// </summary>
        internal static int EnsureTrustedPlatformAssemblies(IEnumerable<string?> extraDirs)
        {
            var existing = AppContext.GetData(TpaKey) as string;
            var dirs = new List<string?> { Path.GetDirectoryName(typeof(object).Assembly.Location) };
            dirs.AddRange(extraDirs);
            var updated = BuildTrustedPlatformAssemblies(existing, dirs, out var added);
            if (added > 0)
                AppDomain.CurrentDomain.SetData(TpaKey, updated);
            return added;
        }

        /// <summary>Appends *.dll from <paramref name="dirs"/> whose simple names are not already listed; existing entries win.</summary>
        internal static string BuildTrustedPlatformAssemblies(string? existing, IEnumerable<string?> dirs, out int added)
        {
            added = 0;
            var entries = new List<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in (existing ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                entries.Add(path);
                names.Add(Path.GetFileNameWithoutExtension(path));
            }

            foreach (var dir in dirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    continue;

                foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    if (names.Add(Path.GetFileNameWithoutExtension(file)))
                    {
                        entries.Add(file);
                        added++;
                    }
                }
            }

            return string.Join(Path.PathSeparator, entries);
        }

        internal static bool IsGameAssemblyLibraryName(string? libraryName)
        {
            if (string.IsNullOrWhiteSpace(libraryName))
                return false;

            var name = Path.GetFileName(libraryName.Trim());
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            else if (name.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
                name = name[..^3];
            else if (name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                name = name[..^6];

            if (name.StartsWith("lib", StringComparison.OrdinalIgnoreCase) && name.Length > 3)
                name = name[3..];

            return string.Equals(name, "GameAssembly", StringComparison.OrdinalIgnoreCase);
        }

        internal string? FindAssemblyPath(string? simpleName)
        {
            if (string.IsNullOrWhiteSpace(simpleName) ||
                simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return null;

            foreach (var index in _dirIndices)
            {
                if (index.TryGetValue(simpleName, out var path))
                    return path;
            }

            return null;
        }

        internal IntPtr ResolveUnmanagedLibrary(string? libraryName)
        {
            if (string.IsNullOrEmpty(_gameAssemblyPath) || !IsGameAssemblyLibraryName(libraryName))
                return IntPtr.Zero;

            if (_gameAssemblyHandle != IntPtr.Zero)
                return _gameAssemblyHandle;

            lock (_nativeLock)
            {
                if (_gameAssemblyHandle != IntPtr.Zero)
                    return _gameAssemblyHandle;

                if (NativeLibrary.TryLoad(_gameAssemblyPath, out var handle))
                {
                    _gameAssemblyHandle = handle;
                    return handle;
                }

                _log?.Warn($"Failed to load native GameAssembly at '{_gameAssemblyPath}' for '{libraryName}'.");
                return IntPtr.Zero;
            }
        }

        private static Dictionary<string, string> IndexDirectory(string? dir)
        {
            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return index;

            foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(stem))
                    index.TryAdd(stem, file);
            }

            return index;
        }

        private IntPtr ResolveUnmanaged(Assembly assembly, string unmanagedDllName) =>
            ResolveUnmanagedLibrary(unmanagedDllName);

        private IntPtr ResolveDllImport(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
            ResolveUnmanagedLibrary(libraryName);

        private void EnsureLoadedCacheSeeded(AssemblyLoadContext alc)
        {
            if (Interlocked.CompareExchange(ref _loadedCacheSeeded, 1, 0) != 0)
                return;

            // Hook before enumerating so assemblies loaded concurrently during seeding are not missed.
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            foreach (var loaded in alc.Assemblies)
                CacheLoadedAssembly(loaded);
        }

        private void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly != null)
                CacheLoadedAssembly(args.LoadedAssembly);
        }

        private void CacheLoadedAssembly(Assembly assembly)
        {
            var name = assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name))
                _loadedCache.TryAdd(name, assembly);
        }

        internal Assembly? Resolve(AssemblyLoadContext alc, AssemblyName assemblyName)
        {
            var simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName) ||
                simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return null;

            EnsureLoadedCacheSeeded(alc);

            if (_loadedCache.TryGetValue(simpleName, out var cached))
                return cached;

            var active = _inProgress.Value!;
            if (!active.Add(simpleName))
                return null;

            try
            {
                var path = FindAssemblyPath(simpleName);
                if (path == null)
                    return null;

                var loadedAssembly = alc.LoadFromAssemblyPath(path);
                _loadedCache[simpleName] = loadedAssembly;
                CacheLoadedAssembly(loadedAssembly);
                return loadedAssembly;
            }
            catch (Exception ex)
            {
                _log?.Warn($"Failed to resolve assembly '{simpleName}': {ex.Message}");
                return null;
            }
            finally
            {
                active.Remove(simpleName);
            }
        }
    }
}
