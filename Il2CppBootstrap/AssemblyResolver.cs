using System;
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
        private readonly string? _gameAssemblyPath;
        private readonly BootstrapLog? _log;
        private readonly ThreadLocal<HashSet<string>> _inProgress = new(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        private readonly object _nativeLock = new();
        private IntPtr _gameAssemblyHandle;
        private int _installed;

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

        private Assembly? Resolve(AssemblyLoadContext alc, AssemblyName assemblyName)
        {
            var simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName) ||
                simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return null;

            var active = _inProgress.Value!;
            if (!active.Add(simpleName))
                return null;

            try
            {
                // Return already-loaded assembly by simple name (handles stub v0.0.0.0 vs generated version differences).
                foreach (var loaded in alc.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }

                var path = FindAssemblyPath(simpleName);
                if (path == null)
                    return null;

                return alc.LoadFromAssemblyPath(path);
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
