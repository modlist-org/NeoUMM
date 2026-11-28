using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal sealed record GameLayout(
        string GameRoot,
        string DataDir,
        string GameAssemblyPath,
        string GlobalMetadataPath,
        string? UnityPlayerPath,
        string InteropDir,
        string Il2CppDir)
    {
        /// <summary>
        /// Infers the game root directory from the bootstrap assembly path (expected at
        /// &lt;gameRoot&gt;/UnityModManager/il2cpp/NeoUMM.Il2Cpp.Bootstrap.dll), Doorstop's process path, or cwd.
        /// </summary>
        public static string ResolveGameRoot(string? assemblyLocation, string? doorstopProcessPath = null)
        {
            if (!string.IsNullOrEmpty(assemblyLocation))
            {
                var il2cppDir = Path.GetDirectoryName(Path.GetFullPath(assemblyLocation));
                if (!string.IsNullOrEmpty(il2cppDir))
                {
                    var parent = Path.GetDirectoryName(il2cppDir);
                    if (!string.IsNullOrEmpty(parent) &&
                        string.Equals(Path.GetFileName(il2cppDir), "il2cpp", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileName(parent), "UnityModManager", StringComparison.OrdinalIgnoreCase))
                    {
                        var root = Path.GetDirectoryName(parent);
                        if (!string.IsNullOrEmpty(root))
                            return root;
                    }
                    if (!string.IsNullOrEmpty(parent))
                        return parent;
                }
            }

            if (!string.IsNullOrEmpty(doorstopProcessPath))
            {
                var procDir = Path.GetDirectoryName(Path.GetFullPath(doorstopProcessPath));
                if (!string.IsNullOrEmpty(procDir))
                {
                    // macOS app bundle: <gameRoot>/<Game>.app/Contents/MacOS/<Game>
                    if (string.Equals(Path.GetFileName(procDir), "MacOS", StringComparison.OrdinalIgnoreCase))
                    {
                        var contents = Path.GetDirectoryName(procDir);
                        var app = contents != null ? Path.GetDirectoryName(contents) : null;
                        var outer = app != null ? Path.GetDirectoryName(app) : null;
                        if (!string.IsNullOrEmpty(outer) &&
                            app!.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                            return outer;
                    }
                    return procDir;
                }
            }

            return Directory.GetCurrentDirectory();
        }

        public static GameLayout Discover(string gameRoot, string? il2cppDirOverride = null)
        {
            if (string.IsNullOrWhiteSpace(gameRoot))
                throw new ArgumentException("Game root path cannot be empty.", nameof(gameRoot));

            var root = Path.GetFullPath(gameRoot);
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException($"Game root directory does not exist: {root}");

            var il2cppDir = !string.IsNullOrEmpty(il2cppDirOverride)
                ? Path.GetFullPath(il2cppDirOverride)
                : Path.Combine(root, "UnityModManager", "il2cpp");
            var interopDir = Path.Combine(root, "NeoUMM", "interop");

            if (TryDiscoverMacApp(root, out var macData, out var macAsm, out var macMeta, out var macPlayer))
                return new GameLayout(root, macData, macAsm, macMeta, macPlayer, interopDir, il2cppDir);

            var dataDir = FindStandardDataDir(root)
                ?? throw new DirectoryNotFoundException($"Could not locate Unity *_Data directory under '{root}'.");

            var gameAssembly = FindStandardGameAssembly(root)
                ?? throw new FileNotFoundException($"Could not locate GameAssembly binary under '{root}'.");

            var metadata = FindMetadata(dataDir)
                ?? throw new FileNotFoundException($"Could not locate global-metadata.dat under '{dataDir}'.");

            var unityPlayer = FindFirstExisting(root, "UnityPlayer.dll", "UnityPlayer.so");

            return new GameLayout(root, dataDir, gameAssembly, metadata, unityPlayer, interopDir, il2cppDir);
        }

        private static bool TryDiscoverMacApp(
            string root,
            out string dataDir,
            out string gameAssembly,
            out string metadata,
            out string? unityPlayer)
        {
            dataDir = "";
            gameAssembly = "";
            metadata = "";
            unityPlayer = null;

            IEnumerable<string> appDirs = root.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? new[] { root }
                : Directory.EnumerateDirectories(root, "*.app", SearchOption.TopDirectoryOnly)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

            foreach (var appDir in appDirs)
            {
                var candidateData = Path.Combine(appDir, "Contents", "Resources", "Data");
                if (!Directory.Exists(candidateData))
                    continue;

                var frameworks = Path.Combine(appDir, "Contents", "Frameworks");
                var macos = Path.Combine(appDir, "Contents", "MacOS");
                var candidateAsm = FindFirstExisting(frameworks, "GameAssembly.dylib")
                    ?? FindFirstExisting(macos, "GameAssembly.dylib");
                var candidateMeta = FindMetadata(candidateData);

                if (candidateAsm == null || candidateMeta == null)
                    continue;

                dataDir = candidateData;
                gameAssembly = candidateAsm;
                metadata = candidateMeta;
                unityPlayer = FindFirstExisting(frameworks, "UnityPlayer.dylib");
                return true;
            }

            return false;
        }

        private static string? FindStandardDataDir(string root)
        {
            var candidates = Directory.EnumerateDirectories(root, "*_Data", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (candidates.Length == 0)
                return null;

            // Prefer a *_Data directory that actually contains IL2CPP metadata.
            foreach (var dir in candidates)
            {
                if (FindMetadata(dir) != null)
                    return dir;
            }

            foreach (var dir in candidates)
            {
                if (File.Exists(Path.Combine(dir, "globalgamemanagers")) ||
                    File.Exists(Path.Combine(dir, "data.unity3d")))
                    return dir;
            }

            return candidates[0];
        }

        private static string? FindStandardGameAssembly(string root)
        {
            // Prefer current OS binary first, then fall back for Proton/Wine or cross-platform layouts.
            var names = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                ? new[] { "GameAssembly.so", "GameAssembly.dll" }
                : new[] { "GameAssembly.dll", "GameAssembly.so" };
            return FindFirstExisting(root, names);
        }

        private static string? FindMetadata(string dataDir)
        {
            var standard = Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat");
            if (File.Exists(standard))
                return standard;

            var legacy = Path.Combine(dataDir, "Managed", "Metadata", "global-metadata.dat");
            return File.Exists(legacy) ? legacy : null;
        }

        private static string? FindFirstExisting(string dir, params string[] names)
        {
            if (!Directory.Exists(dir))
                return null;

            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path))
                    return path;
            }
            return null;
        }
    }
}
