using System;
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
                    if (!Directory.Exists(plugins) || Directory.GetFiles(plugins, "*.dll", SearchOption.AllDirectories).Length == 0)
                        return;
                    if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "BepInEx"))
                    {
                        Logger.Log("BepInEx is installed, so it loads the BepInEx plugins.");
                        return;
                    }
                    Start(root, gameRoot, Path.Combine(Application.dataPath, "Managed"));
                    ListPlugins();
                }
                catch (Exception e)
                {
                    Logger.LogException("BepInEx plugins", e);
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void Start(string root, string gameRoot, string managed) => BepInEx.Bootstrap.Host.Start(root, gameRoot, managed, (kind, section, text) => Melons.Log(kind, section ?? "BepInEx", text));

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
