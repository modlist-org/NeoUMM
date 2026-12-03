using System;
using System.IO;

namespace Doorstop
{
    public class Entrypoint
    {
        public static void Start()
        {
            UnpreloadDoorstop();
            UnityModManagerNet.UnityModManager.Installer.ApplyQueued();
            UnityModManagerNet.UnityModManager.Main();
        }

        /// <summary>
        /// run.sh preloads Doorstop into the game (LD_PRELOAD, DYLD_INSERT_LIBRARIES on macOS). It is loaded by now; a
        /// program a mod starts would get it too, and it breaks them: tar writes the archive to its output instead of
        /// extracting it, so ADOFAI Renderer's FFmpeg download hangs. Other preloads (the Steam overlay) stay.
        /// </summary>
        internal static void UnpreloadDoorstop()
        {
            foreach (var name in new[] { "LD_PRELOAD", "DYLD_INSERT_LIBRARIES" })
            {
                try
                {
                    var value = Environment.GetEnvironmentVariable(name);
                    if (string.IsNullOrEmpty(value) || value.IndexOf("doorstop", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    var kept = new System.Collections.Generic.List<string>();
                    var seps = name == "DYLD_INSERT_LIBRARIES" ? new[] { ':' } : new[] { ':', ' ' };
                    foreach (var lib in value.Split(seps, StringSplitOptions.RemoveEmptyEntries))
                        if (Path.GetFileName(lib).IndexOf("doorstop", StringComparison.OrdinalIgnoreCase) < 0)
                            kept.Add(lib);
                    Environment.SetEnvironmentVariable(name, kept.Count == 0 ? null : string.Join(":", kept.ToArray()));
                }
                catch (Exception)
                {
                    // Not worth failing the load over.
                }
            }
        }
    }
}
