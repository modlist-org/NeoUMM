using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        /// <summary>
        /// Loads BepInEx 5 plugins through NeoUMM's BepInEx API, unless BepInEx itself is installed.
        /// Every use of BepInEx types is in a NoInlining method, so nothing loads the API until plugins exist.
        /// </summary>
        static class BepInExPlugins
        {
            /// <summary>
            /// Runs after the UMM mods and MelonLoader mods load.
            /// </summary>
            internal static void Start()
            {
                try
                {
                    var gameRoot = Path.GetDirectoryName(Application.dataPath);
                    var root = Path.GetFullPath(Path.Combine(gameRoot, "BepInEx"));
                    var plugins = Path.Combine(root, "plugins");
                    var modFolders = ModFolders();
                    if ((!Directory.Exists(plugins) || Directory.GetFiles(plugins, "*.dll", SearchOption.AllDirectories).Length == 0) && modFolders.Count == 0)
                        return;
                    if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "BepInEx"))
                    {
                        Logger.Log("BepInEx is installed, so it loads the BepInEx plugins.");
                        return;
                    }
                    Start(root, gameRoot, Path.Combine(Application.dataPath, "Managed"), modFolders);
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
                        || Directory.GetFiles(dir).Any(f => { var n = Path.GetFileName(f).ToLowerInvariant(); return n == "info.json" || n == "info.json.disabled"; }))
                        continue;
                    if (Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Any(IsPlugin))
                        modFolders.Add(dir);
                }
                return modFolders;
            }

            // A DLL naming BepInEx's plugin attribute, read here so that a game without plugins never loads BepInEx.dll.
            static readonly byte[] marker = System.Text.Encoding.ASCII.GetBytes("BepInPlugin\0");

            internal static bool IsPlugin(string dll) => Contains(File.ReadAllBytes(dll), marker);

            static bool Contains(byte[] data, byte[] pattern)
            {
                for (var i = 0; i + pattern.Length <= data.Length; i++)
                {
                    var j = 0;
                    while (j < pattern.Length && data[i + j] == pattern[j])
                        j++;
                    if (j == pattern.Length)
                        return true;
                }
                return false;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void Start(string root, string gameRoot, string managed, List<string> modFolders) => BepInEx.Bootstrap.Host.Start(root, gameRoot, managed, modFolders, IsPlugin, (kind, section, text) => Melons.Log(kind, section ?? "BepInEx", text));

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void ListPlugins()
            {
                foreach (var info in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
                    UI.externalMods.Add(new UI.ExternalMod("BepInEx", info.Metadata.Name, info.Metadata.Version.ToString(), info.Metadata.GUID, null));
                foreach (var failed in BepInEx.Bootstrap.Chainloader.Failed)
                    UI.externalMods.Add(new UI.ExternalMod("BepInEx", failed.Key.Metadata.Name, failed.Key.Metadata.Version.ToString(), failed.Key.Metadata.GUID, failed.Value[0], null, failed.Value[1]));
            }
        }
    }
}
