using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
#if IL2CPP
using System.Runtime.Loader;
#endif
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        /// <summary>
        /// Loads BepInEx 5 (Mono) or BepInEx 6 (IL2CPP) plugins through NeoUMM's BepInEx API, unless BepInEx itself is installed.
        /// Every use of BepInEx types is in a NoInlining method, so nothing loads the API until plugins exist.
        /// </summary>
        static class BepInExPlugins
        {
#if IL2CPP
            static Assembly bepinAssembly;
#endif

            /// <summary>
            /// Runs after the UMM mods and MelonLoader mods load.
            /// </summary>
            internal static void Start()
            {
                try
                {
#if IL2CPP
                    var gameRoot = !string.IsNullOrEmpty(Il2CppGameRoot) ? Il2CppGameRoot : Path.GetDirectoryName(Application.dataPath);
#else
                    var gameRoot = Path.GetDirectoryName(Application.dataPath);
#endif
                    var root = Path.GetFullPath(Path.Combine(gameRoot, "BepInEx"));
                    var modFolders = ModFolders();
                    if (modFolders.Count == 0)
                        return;
#if IL2CPP
                    if (FindLoadedAssemblyByName("BepInEx") != null || FindLoadedAssemblyByName("BepInEx.Unity.IL2CPP") != null)
#else
                    if (FindLoadedAssemblyByName("BepInEx") != null)
#endif
                    {
                        Logger.Log("BepInEx is installed, so it loads the BepInEx plugins.");
                        return;
                    }
#if IL2CPP
                    var interopDir = !string.IsNullOrEmpty(Il2CppInteropDir) ? Il2CppInteropDir : Path.Combine(gameRoot, "NeoUMM", "interop");
                    Start(root, gameRoot, interopDir, modFolders);
#else
                    Start(root, gameRoot, Path.Combine(Application.dataPath, "Managed"), modFolders);
#endif
                    ListPlugins();
                }
                catch (Exception e)
                {
                    Logger.LogException("BepInEx plugins", e);
                }
            }

            static List<string> modFolders;

            // The folders in modsPath holding a BepInEx plugin: the NeoUMM installer puts each plugin in its own. Skips
            // the folders MelonLoader's host skips, and a UMM mod's folder (it has an Info.json). Scanned once: the
            // MelonLoader side gets this list too.
            internal static List<string> ModFolders()
            {
                if (modFolders != null)
                    return modFolders;
                modFolders = new List<string>();
                if (!Directory.Exists(modsPath))
                    return modFolders;
                foreach (var dir in Directory.GetDirectories(modsPath))
                {
                    var name = Path.GetFileName(dir);
                    if (name.StartsWith("~") || name.StartsWith(".") || name == "Broken" || name == "Retired" || name == "Disabled"
                        || File.Exists(Path.Combine(dir, "Info.json"))
                        || File.Exists(Path.Combine(dir, "info.json"))
                        || File.Exists(Path.Combine(dir, "Info.json.disabled"))
                        || File.Exists(Path.Combine(dir, "info.json.disabled")))
                        continue;
                    if (Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Any(IsPlugin))
                        modFolders.Add(dir);
                }
                return modFolders;
            }

            // A DLL naming BepInEx's plugin attribute, read here so that a game without plugins never loads BepInEx.dll.
            static readonly byte[] marker = System.Text.Encoding.ASCII.GetBytes("BepInPlugin\0");

            internal static bool IsPlugin(string dll)
            {
                try
                {
                    using (var fs = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                    {
                        var buffer = new byte[65536];
                        var read = fs.Read(buffer, 0, buffer.Length);
                        if (read < marker.Length)
                            return false;
                        if (IsNativePe(buffer, read))
                            return false;
                        if (IndexOf(buffer, read, marker) >= 0)
                            return true;

                        var overlap = marker.Length - 1;
                        while (true)
                        {
                            Buffer.BlockCopy(buffer, read - overlap, buffer, 0, overlap);
                            var n = fs.Read(buffer, overlap, buffer.Length - overlap);
                            if (n <= 0)
                                return false;
                            read = overlap + n;
                            if (IndexOf(buffer, read, marker) >= 0)
                                return true;
                        }
                    }
                }
                catch
                {
                    return false;
                }
            }

            // Returns true only when the buffer holds a valid PE header whose CLR data directory is empty (native DLL).
            static bool IsNativePe(byte[] data, int length)
            {
                if (length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
                    return false;
                var peOffset = BitConverter.ToInt32(data, 0x3C);
                if (peOffset < 0 || peOffset + 24 + 2 > length)
                    return false;
                if (data[peOffset] != (byte)'P' || data[peOffset + 1] != (byte)'E' || data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
                    return false;
                var optOffset = peOffset + 24;
                var magic = BitConverter.ToUInt16(data, optOffset);
                int clrDirOffset;
                if (magic == 0x10B) // PE32
                    clrDirOffset = optOffset + 208;
                else if (magic == 0x20B) // PE32+
                    clrDirOffset = optOffset + 224;
                else
                    return false;
                if (clrDirOffset + 8 > length)
                    return false;
                var clrRva = BitConverter.ToUInt32(data, clrDirOffset);
                var clrSize = BitConverter.ToUInt32(data, clrDirOffset + 4);
                return clrRva == 0 || clrSize == 0;
            }

            static int IndexOf(byte[] data, int length, byte[] pattern)
            {
#if NET6_0_OR_GREATER
                return data.AsSpan(0, length).IndexOf(pattern);
#else
                var first = pattern[0];
                var patLen = pattern.Length;
                var limit = length - patLen;
                var pos = 0;
                while (pos <= limit)
                {
                    var idx = Array.IndexOf(data, first, pos, limit - pos + 1);
                    if (idx < 0)
                        return -1;
                    var j = 1;
                    while (j < patLen && data[idx + j] == pattern[j])
                        j++;
                    if (j == patLen)
                        return idx;
                    pos = idx + 1;
                }
                return -1;
#endif
            }

#if IL2CPP
            static void Start(string root, string gameRoot, string interopDir, List<string> modFolders)
            {
                var dllPath = Path.Combine(Il2CppDir, "BepInEx.Unity.IL2CPP.dll");
                if (!File.Exists(dllPath))
                {
                    Logger.Log($"BepInEx.Unity.IL2CPP.dll not found at '{dllPath}'; skipping BepInEx plugins.");
                    return;
                }
                bepinAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(dllPath);
                var hostType = bepinAssembly.GetType("BepInEx.Unity.IL2CPP.Host", false);
                var startMethod = hostType?.GetMethod("Start", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(string), typeof(string), typeof(string), typeof(List<string>), typeof(Func<string, bool>), typeof(Action<int, string, string>) }, null);
                if (startMethod == null)
                {
                    Logger.Error("BepInEx.Unity.IL2CPP.Host.Start not found in BepInEx.Unity.IL2CPP.dll.");
                    return;
                }
                startMethod.Invoke(null, new object[]
                {
                    root,
                    gameRoot,
                    interopDir,
                    modFolders,
                    new Func<string, bool>(IsPlugin),
                    new Action<int, string, string>((kind, section, text) => Melons.Log(kind, section ?? "BepInEx", text))
                });
            }

            static void ListPlugins()
            {
                if (bepinAssembly == null)
                    return;
                var hostType = bepinAssembly.GetType("BepInEx.Unity.IL2CPP.Host", false);
                if (hostType == null)
                    return;
                var loadedMethod = hostType.GetMethod("GetLoadedPlugins", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (loadedMethod?.Invoke(null, null) is Tuple<string, string, string>[] loaded)
                {
                    foreach (var info in loaded)
                        externalMods.Add(new ExternalMod("BepInEx", info.Item1, info.Item2, info.Item3, null));
                }
                var failedMethod = hostType.GetMethod("GetFailedPlugins", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (failedMethod?.Invoke(null, null) is Tuple<string, string, string, string, string>[] failed)
                {
                    foreach (var info in failed)
                        externalMods.Add(new ExternalMod("BepInEx", info.Item1, info.Item2, info.Item3, info.Item4, null, info.Item5));
                }
            }
#else
            [MethodImpl(MethodImplOptions.NoInlining)]
            static void Start(string root, string gameRoot, string managed, List<string> modFolders) => BepInEx.Bootstrap.Host.Start(root, gameRoot, managed, modFolders, IsPlugin, (kind, section, text) => Melons.Log(kind, section ?? "BepInEx", text));

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void ListPlugins()
            {
                foreach (var info in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
                    externalMods.Add(new ExternalMod("BepInEx", info.Metadata.Name, info.Metadata.Version.ToString(), info.Metadata.GUID, null));
                foreach (var failed in BepInEx.Bootstrap.Chainloader.Failed)
                    externalMods.Add(new ExternalMod("BepInEx", failed.Key.Metadata.Name, failed.Key.Metadata.Version.ToString(), failed.Key.Metadata.GUID, failed.Value[0], null, failed.Value[1]));
            }
#endif
        }
    }
}
