using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        /// <summary>
        /// Hot add, reload and unload: watches the Mods folder while the game runs. A new mod folder loads, a mod
        /// whose dll changes reloads, and a mod whose folder goes away unloads. A change only counts once it holds
        /// still for one scan, so a build or copy still writing is left alone.
        /// </summary>
        static class HotReload
        {
            // ponytail: polls every 2 s on the main thread; a FileSystemWatcher if many mods make the scan show up.
            const float Interval = 2f;
            static float sNextScan;
            // Dll path to the stamp it had when last loaded.
            static readonly Dictionary<string, long> sLoaded = new Dictionary<string, long>();
            // Changes seen in the last scan and in this one. A change seen in one scan but not the next is forgotten,
            // so missing, present, missing again starts over.
            static Dictionary<string, long> sPending = new Dictionary<string, long>();
            static Dictionary<string, long> sNext;
            // New folders that could not be used, until they change again.
            static readonly Dictionary<string, long> sRejected = new Dictionary<string, long>();
            // Mods whose folder went away but that refused to unload, until the folder comes back.
            static readonly HashSet<ModEntry> sRefused = new HashSet<ModEntry>();

            internal static void Poll()
            {
                if (!started || !Params.HotReload || string.IsNullOrEmpty(modsPath) || Time.realtimeSinceStartup < sNextScan)
                    return;
                sNextScan = Time.realtimeSinceStartup + Interval;
                try
                {
                    Scan();
                }
                catch (Exception e)
                {
                    Logger.LogException("HotReload", e);
                }
            }

            internal static void Scan()
            {
                sNext = new Dictionary<string, long>();
                try
                {
                    var up = new List<ModEntry>();
                    ScanMods(up);
                    AddFolders(up);
                    RetryDependents(up);
                }
                finally
                {
                    sPending = sNext;
                }
            }

            static void ScanMods(List<ModEntry> up)
            {
                foreach (var mod in modEntries.ToArray())
                {
                    var dir = mod.Path.TrimEnd(Path.DirectorySeparatorChar);
                    if (!Directory.Exists(dir))
                    {
                        if (!sRefused.Contains(mod) && Settled(dir, 0))
                            Remove(mod);
                        continue;
                    }
                    sRefused.Remove(mod);
                    if (!mod.HasAssembly)
                        continue;
                    if (string.IsNullOrEmpty(mod.Info.AssemblyName))
                    {
                        // Info.json came before its dll: take the name ReadMod would have, once the dll holds still.
                        var late = Path.Combine(dir, mod.Info.Id + ".dll");
                        var lateStamp = Stamp(late);
                        if (lateStamp == 0 || !Settled(late, lateStamp))
                            continue;
                        mod.Info.AssemblyName = mod.Info.Id + ".dll";
                        sLoaded[late] = lateStamp;
                        mod.Logger.Log("Dll arrived; loading.");
                        mod.RetryLoad();
                        if (mod.Active)
                            up.Add(mod);
                        continue;
                    }
                    var dll = Path.Combine(dir, mod.Info.AssemblyName);
                    var stamp = Stamp(dll);
                    if (!sLoaded.TryGetValue(dll, out var loaded))
                    {
                        sLoaded[dll] = stamp;
                        continue;
                    }
                    if (stamp != loaded && stamp != 0 && Settled(dll, stamp))
                    {
                        sLoaded[dll] = stamp;
                        mod.Logger.Log("Changed on disk; hot reloading.");
                        mod.ReloadFromDisk();
                        if (mod.Active)
                            up.Add(mod);
                    }
                }
            }

            // Every new folder is registered before any of them loads, so a mod can find a library that arrived
            // with it.
            static void AddFolders(List<ModEntry> up)
            {
                var known = new HashSet<string>(modEntries.Select(m => m.Path.TrimEnd(Path.DirectorySeparatorChar)), StringComparer.OrdinalIgnoreCase);
                var added = new List<ModEntry>();
                foreach (var dir in Directory.GetDirectories(modsPath))
                {
                    if (known.Contains(dir))
                        continue;
                    var stamp = FolderStamp(dir);
                    if (stamp == 0 || sRejected.TryGetValue(dir, out var rejected) && rejected == stamp || !Settled(dir, stamp))
                        continue;
                    var mod = ReadMod(dir, id => FindMod(id) != null);
                    if (mod == null)
                    {
                        sRejected[dir] = stamp;
                        continue;
                    }
                    sRejected.Remove(dir);
                    var saved = Params.ModParams.Find(x => x.Id == mod.Info.Id);
                    if (saved != null)
                    {
                        mod.Enabled = saved.Enabled;
                        mod.Hotkey = saved.Hotkey ?? new KeyBinding();
                    }
                    modEntries.Add(mod);
                    mod.Logger.Log("New mod folder; hot adding.");
                    added.Add(mod);
                }
                foreach (var mod in added)
                {
                    if (mod.Enabled)
                        mod.Active = true;
                    if (mod.Active)
                        up.Add(mod);
                }
            }

            // Mods waiting for one that came up get another try, and so on down the chain: App waits for Middle,
            // which waits for Lib. Each mod is tried again once it has a requirement that came up; disabled mods stay
            // off (RetryLoad skips them), and the seen set ends requirement cycles.
            static void RetryDependents(List<ModEntry> up)
            {
                var queue = new Queue<ModEntry>(up);
                var seen = new HashSet<ModEntry>(up);
                while (queue.Count > 0)
                {
                    var id = queue.Dequeue().Info.Id;
                    foreach (var mod in modEntries.ToArray())
                    {
                        if (seen.Contains(mod) || !mod.Requirements.ContainsKey(id))
                            continue;
                        mod.RetryLoad();
                        if (mod.Active && seen.Add(mod))
                            queue.Enqueue(mod);
                    }
                }
            }

            static void Remove(ModEntry mod)
            {
                mod.Logger.Log("Folder removed; hot unloading.");
                if (!mod.Unload())
                {
                    sRefused.Add(mod);
                    return;
                }
                modEntries.Remove(mod);
                countMods--;
                UI.Instance?.ResetModSettings();
            }

            // True once a changed stamp is the same as in the scan before.
            static bool Settled(string key, long stamp)
            {
                sNext[key] = stamp;
                if (sPending.TryGetValue(key, out var pending) && pending == stamp)
                {
                    sNext.Remove(key);
                    return true;
                }
                return false;
            }

            static long Stamp(string file)
            {
                var fi = new FileInfo(file);
                return fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ fi.Length : 0;
            }

            static long FolderStamp(string dir)
            {
                long stamp = 0;
                foreach (var file in Directory.GetFiles(dir))
                    stamp = stamp * 31 + Stamp(file);
                return stamp;
            }
        }
    }
}
