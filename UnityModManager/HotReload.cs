using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        static class HotReload
        {
            const float Interval = 2f;
            const string Removed = "removed";
            static float sNextScan;
            static readonly StringComparer Paths = Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            static Dictionary<string, string> sPrevious = new Dictionary<string, string>(Paths);
            internal static bool Scanning { get; private set; }

            internal static void Poll()
            {
                if (!started || !Params.HotReload || string.IsNullOrEmpty(modsPath) || Time.realtimeSinceStartup < sNextScan)
                    return;
                sNextScan = Time.realtimeSinceStartup + Interval;
                try { Scan(); }
                catch (Exception e) { Logger.LogException("HotReload", e); }
            }

            internal static string Digest(Stream stream)
            {
                using (var hash = SHA256.Create())
                    return Convert.ToBase64String(hash.ComputeHash(stream));
            }

            internal static string Fingerprint(ModEntry mod)
            {
                if (!mod.HasAssembly)
                    return "";
                var path = mod.AssemblyPath;
                if (!File.Exists(path))
                    return null;
                using (var stream = File.OpenRead(path))
                    return Digest(stream);
            }

            internal static void Scan()
            {
                if (Scanning)
                    return;
                Scanning = true;
                var next = new Dictionary<string, string>(Paths);
                try
                {
                    var dirs = new HashSet<string>(Directory.GetDirectories(modsPath), Paths);
                    var known = new Dictionary<string, ModEntry>(Paths);
                    var ready = new Dictionary<ModEntry, string>();
                    foreach (var mod in modEntries.ToArray())
                    {
                        var dir = mod.Path.TrimEnd(Path.DirectorySeparatorChar);
                        known[dir] = mod;
                        if (dirs.Contains(dir))
                            continue;
                        if (Directory.Exists(dir))
                        {
                            dirs.Add(dir);
                            continue;
                        }
                        mod.InstallationMissing = true;
                        next[dir] = null;
                        if (sPrevious.TryGetValue(dir, out var before) && before == null && mod.RefusedChange != Removed)
                        {
                            try { Remove(mod, Removed); }
                            catch (Exception e) { mod.Logger.LogException("Removing mod", e); }
                        }
                    }

                    bool sort = false;
                    foreach (var dir in dirs)
                    {
                        try
                        {
                            known.TryGetValue(dir, out var old);
                            if (old?.RefusedChange == Removed)
                                old.RefusedChange = null;
                            var json = old != null && old.Manifest == null ? null : ReadManifest(dir);
                            if (json == null && (old == null || old.Manifest != null))
                            {
                                if (old != null)
                                    old.InstallationMissing = true;
                                continue;
                            }
                            var mod = old;
                            if (old == null || old.Manifest != json)
                            {
                                mod = old?.PendingReplacement;
                                if (mod == null || mod.Manifest != json)
                                    mod = ReadMod(dir, json);
                            }
                            else
                                old.PendingReplacement = null;
                            var digest = Fingerprint(mod);
                            var stamp = json + "\0" + mod.AssemblyPath + "\0" + digest;
                            if (mod.InstallationMissing)
                                stamp += "\0reinstalled";
                            next[dir] = stamp;
                            if (!sPrevious.TryGetValue(dir, out var previous) || previous != stamp)
                            {
                                if (old != null)
                                    old.RefusedChange = null;
                                continue;
                            }
                            if (old != null && old.RefusedChange != null && old.RefusedChange == (old == mod ? digest : stamp))
                                continue;

                            if (mod != old)
                            {
                                var owner = FindMod(mod.Info.Id);
                                if (owner != null && owner != old)
                                    continue;
                                var saved = Params.ModParams.Find(p => p.Id == mod.Info.Id);
                                mod.Enabled = owner?.Enabled ?? saved?.Enabled ?? true;
                                mod.Hotkey = owner?.Hotkey ?? saved?.Hotkey ?? new KeyBinding();
                                if (old != null)
                                {
                                    // A replacement must be usable before we give up the running installation.
                                    if (old.Started && mod.Enabled)
                                    {
                                        // Reuse the validated image if a dependent's settings cannot be saved yet.
                                        old.PendingReplacement = mod;
                                        if (digest == null || !mod.ReadyToStart(false, old))
                                            continue;
                                        if (!mod.Prepare(digest, old))
                                        {
                                            if (mod.FailedDigest == digest)
                                                old.RefusedChange = stamp;
                                            continue;
                                        }
                                    }
                                    if (!Remove(old, stamp))
                                        continue;
                                    old.PendingReplacement = null;
                                }
                                modListChanging?.Invoke();
                                modEntries.Add(mod);
                                countMods++;
                                sort = true;
                            }
                            ready[mod] = digest;
                        }
                        catch (Exception e) { Logger.LogException(dir, e); }
                    }
                    if (sort)
                        TopoSort(modEntries.ToDictionary(m => m.Info.Id));
                    // Rebuild the work list from the entries each scan. An inaccessible directory or a
                    // requirement arriving later must never lose a pending start.
                    foreach (var mod in modEntries.ToArray())
                    {
                        if (!mod.Enabled || !ready.TryGetValue(mod, out var digest))
                            continue;
                        try { mod.ApplyStableChange(digest); }
                        catch (Exception e) { mod.Logger.LogException("HotReload", e); }
                    }
                }
                finally
                {
                    sPrevious = next;
                    Scanning = false;
                }
            }

            static bool Remove(ModEntry mod, string change)
            {
                if (!mod.UnloadForChange(change))
                    return false;
                Params.Remember(mod);
                modEntries.Remove(mod);
                countMods--;
                return true;
            }
        }
    }
}
