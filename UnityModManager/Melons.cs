using System;
using System.Collections;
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
        /// Loads MelonLoader mods and plugins through NeoUMM's MelonLoader API, unless MelonLoader itself is installed.
        /// Every use of MelonLoader types is in a NoInlining method, so nothing loads the API until melons exist.
        /// </summary>
        static class Melons
        {
            static bool started;
            internal static bool Started => started;
#if IL2CPP
            static Assembly melonAssembly;
            internal static Assembly LoadedAssembly => started ? melonAssembly : null;
#else
            internal static Assembly LoadedAssembly => started ? GetMonoAssembly() : null;

            [MethodImpl(MethodImplOptions.NoInlining)]
            static Assembly GetMonoAssembly() => typeof(MelonLoader.MelonPreferences).Assembly;
#endif

            /// <summary>
            /// Plugins and MelonLoader's early events; runs before the UMM mods load.
            /// </summary>
            internal static void StartPlugins()
            {
                try
                {
#if IL2CPP
                    var gameRoot = !string.IsNullOrEmpty(Il2CppGameRoot) ? Il2CppGameRoot : Path.GetDirectoryName(Application.dataPath);
#else
                    var gameRoot = Path.GetDirectoryName(Application.dataPath);
#endif
                    var baseDirectory = Path.GetFullPath(gameRoot);
                    if (!HasMelons(modsPath))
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
                => Directory.Exists(dir) && (Directory.GetFiles(dir, "*.dll").Length > 0 || Directory.GetDirectories(dir).Any(d =>
                {
                    var name = Path.GetFileName(d);
                    if (name.StartsWith("~") || name.StartsWith(".") || name == "Broken" || name == "Retired" || name == "Disabled")
                        return false;
                    return File.Exists(Path.Combine(d, "manifest.json"))
                        || (!Directory.GetFiles(d).Any(f => Path.GetFileName(f).ToLowerInvariant().StartsWith("info.json"))
                            && Directory.GetFiles(d, "*.dll").Length > 0
                            && !BepInExPlugins.ModFolders().Contains(d));
                }));

#if IL2CPP
            static void StartPlugins(string baseDirectory, string gameRoot)
            {
                var dllPath = Path.Combine(Il2CppDir, "MelonLoader.dll");
                if (!File.Exists(dllPath))
                {
                    Logger.Log($"MelonLoader.dll not found at '{dllPath}'; skipping MelonLoader mods.");
                    started = false;
                    return;
                }
                melonAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(dllPath);
                var hostType = melonAssembly.GetType("MelonLoader.Host", false);
                var startPlugins = hostType?.GetMethod("StartPlugins", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null,
                    new[] { typeof(string), typeof(string), typeof(string), typeof(ICollection<string>), typeof(Action<int, string, string>) }, null);
                if (startPlugins == null)
                {
                    Logger.Error("MelonLoader.Host.StartPlugins not found in MelonLoader.dll.");
                    started = false;
                    return;
                }
                startPlugins.Invoke(null, new object[] { baseDirectory, gameRoot, modsPath, (ICollection<string>)BepInExPlugins.ModFolders(), new Action<int, string, string>(Log) });
            }

            static void StartModsCore()
            {
                var startMods = melonAssembly?.GetType("MelonLoader.Host", false)?.GetMethod("StartMods", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                startMods?.Invoke(null, null);
            }

            // shortcut: lists only melons that registered; ones that failed are in the log only.
            static void ListMelons()
            {
                if (melonAssembly == null)
                    return;
                var melonBaseType = melonAssembly.GetType("MelonLoader.MelonBase", false);
                var melonPluginType = melonAssembly.GetType("MelonLoader.MelonPlugin", false);
                var registeredProp = melonBaseType?.GetProperty("RegisteredMelons", BindingFlags.Public | BindingFlags.Static);
                if (registeredProp?.GetValue(null, null) is not IEnumerable registered)
                    return;
                foreach (var melon in registered)
                {
                    if (melon == null)
                        continue;
                    var info = melon.GetType().GetProperty("Info", BindingFlags.Public | BindingFlags.Instance)?.GetValue(melon, null);
                    if (info == null)
                        continue;
                    var infoType = info.GetType();
                    var name = ReadMember(infoType, info, "Name");
                    var ver = ReadMember(infoType, info, "Version");
                    var author = ReadMember(infoType, info, "Author");
                    var kind = melonPluginType != null && melonPluginType.IsInstanceOfType(melon) ? "kind.plugin" : "kind.mod";
                    var asm = melon.GetType().GetProperty("Assembly", BindingFlags.Public | BindingFlags.Instance)?.GetValue(melon, null) as Assembly;
                    externalMods.Add(new ExternalMod("MelonLoader", name, ver, kind, null, string.IsNullOrEmpty(author) ? null : author, null, asm));
                }
            }

            static string ReadMember(Type type, object instance, string name)
            {
                var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (prop != null)
                    return prop.GetValue(instance, null)?.ToString();
                var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
                return field?.GetValue(instance)?.ToString();
            }
#else
            [MethodImpl(MethodImplOptions.NoInlining)]
            static void StartPlugins(string baseDirectory, string gameRoot) => MelonLoader.Host.StartPlugins(baseDirectory, gameRoot, modsPath, BepInExPlugins.ModFolders(), Log);

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void StartModsCore() => MelonLoader.Host.StartMods();

            // shortcut: lists only melons that registered; ones that failed are in the log only.
            [MethodImpl(MethodImplOptions.NoInlining)]
            static void ListMelons()
            {
                foreach (var melon in MelonLoader.MelonBase.RegisteredMelons)
                {
                    var kind = melon is MelonLoader.MelonPlugin ? "kind.plugin" : "kind.mod";
                    externalMods.Add(new ExternalMod("MelonLoader", melon.Info.Name, melon.Info.Version, kind, null, string.IsNullOrEmpty(melon.Info.Author) ? null : melon.Info.Author, null, melon.MelonAssembly?.Assembly));
                }
            }
#endif

            internal static void SavePreferences()
            {
                if (!started)
                    return;
                try
                {
                    UI.MelonPrefs.SaveAll();
                }
                catch (Exception e)
                {
                    Logger.LogException("MelonPreferences.Save", e);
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
