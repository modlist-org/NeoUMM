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
                    var root = Path.GetFullPath(Path.Combine(gameRoot, Config.BepInExDirectory ?? "BepInEx"));
                    var plugins = Path.Combine(root, "plugins");
                    var modFolders = ModFolders(Path.Combine(gameRoot, "Mods"));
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

            [MethodImpl(MethodImplOptions.NoInlining)]
            // The folders in Mods/ holding a BepInEx plugin: the NeoUMM installer puts each plugin in its own. A UMM mod's
            // folder (it has an Info.json) isn't one.
            static List<string> ModFolders(string mods)
            {
                var result = new List<string>();
                if (!Directory.Exists(mods))
                    return result;
                foreach (var dir in Directory.GetDirectories(mods))
                {
                    var name = Path.GetFileName(dir);
                    if (name.StartsWith("~") || name.StartsWith(".") || File.Exists(Path.Combine(dir, "Info.json")) || File.Exists(Path.Combine(dir, "Info.json.disabled")))
                        continue;
                    if (HoldsPlugin(dir))
                        result.Add(dir);
                }
                return result;
            }

            // A DLL naming BepInEx's plugin attribute, read here so that a game without plugins never loads BepInEx.dll.
            static readonly byte[] marker = System.Text.Encoding.ASCII.GetBytes("BepInPlugin\0");

            internal static bool HoldsPlugin(string dir) => Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Any(f => Contains(File.ReadAllBytes(f), marker));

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
            static void Start(string root, string gameRoot, string managed, List<string> modFolders) => BepInEx.Bootstrap.Host.Start(root, gameRoot, managed, modFolders, (kind, section, text) => Melons.Log(kind, section ?? "BepInEx", text));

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
