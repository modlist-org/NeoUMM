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
        /// Loads MelonLoader mods and plugins through NeoUMM's MelonLoader API, unless MelonLoader itself is installed.
        /// Every use of MelonLoader types is in a NoInlining method, so nothing loads the API until melons exist.
        /// </summary>
        static class Melons
        {
            static bool started;

            /// <summary>
            /// Plugins and MelonLoader's early events; runs before the UMM mods load.
            /// </summary>
            internal static void StartPlugins()
            {
                try
                {
                    var gameRoot = Path.GetDirectoryName(Application.dataPath);
                    var baseDirectory = Path.GetFullPath(Path.Combine(gameRoot, Config.MelonBaseDirectory ?? ""));
                    if (!HasMelons(Path.Combine(baseDirectory, "Mods")) && !HasMelons(Path.Combine(baseDirectory, "Plugins")))
                        return;
                    if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "MelonLoader"))
                    {
                        Logger.Log("MelonLoader is installed, so it loads the MelonLoader mods.");
                        return;
                    }
                    started = true;
                    StartPlugins(baseDirectory, gameRoot);
                }
                catch (Exception e)
                {
                    Logger.LogException("MelonLoader plugins", e);
                }
            }

            /// <summary>
            /// MelonLoader mods; runs after the UMM mods load.
            /// </summary>
            internal static void StartMods()
            {
                if (!started)
                    return;
                try
                {
                    StartModsCore();
                    ListMelons();
                }
                catch (Exception e)
                {
                    Logger.LogException("MelonLoader mods", e);
                }
            }

            // Plugins: DLLs in the folder and in subfolders with a manifest.json. Mods: each MelonLoader mod has its own
            // folder (UMM mods' folders have an Info.json); loose DLLs count too, so the loader can say they aren't loaded.
            static bool HasMelons(string dir)
                => Directory.Exists(dir) && (Directory.GetFiles(dir, "*.dll").Length > 0 || Directory.GetDirectories(dir).Any(d => File.Exists(Path.Combine(d, "manifest.json")) || (!Directory.GetFiles(d).Any(f => Path.GetFileName(f).ToLowerInvariant().StartsWith("info.json")) && Directory.GetFiles(d, "*.dll").Length > 0)));

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void StartPlugins(string baseDirectory, string gameRoot) => MelonLoader.Host.StartPlugins(baseDirectory, gameRoot, Log);

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void StartModsCore() => MelonLoader.Host.StartMods();

            // shortcut: lists only melons that registered; ones that failed are in the log only.
            [MethodImpl(MethodImplOptions.NoInlining)]
            static void ListMelons()
            {
                foreach (var melon in MelonLoader.MelonBase.RegisteredMelons)
                {
                    var kind = melon is MelonLoader.MelonPlugin ? "Plugin" : "Mod";
                    UI.externalMods.Add(new UI.ExternalMod("MelonLoader", melon.Info.Name, melon.Info.Version, kind, null, string.IsNullOrEmpty(melon.Info.Author) ? null : melon.Info.Author));
                }
            }

            internal static void Log(int kind, string section, string text)
            {
                var prefix = $"[{section ?? "MelonLoader"}] ";
                if (kind == 0)
                    Logger.Log(text, prefix);
                else if (kind == 1)
                    Logger.Log(text, prefix + "[Warning] ");
                else
                    Logger.Error(text, prefix + "[Error] ");
            }
        }
    }
}
