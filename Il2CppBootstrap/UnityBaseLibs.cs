using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    /// <summary>
    /// Managed Unity libraries for the game's Unity version. Il2CppInterop uses them to restore engine members the
    /// game's build stripped (e.g. Time.fixedDeltaTime, Cursor.visible, Resolution.width), which UnityModManager needs.
    /// </summary>
    internal static class UnityBaseLibs
    {
        // Same source BepInEx 6 uses.
        public const string SourceUrl = "https://unity.bepinex.dev/libraries/{0}.zip";
        private const string MarkerAssembly = "UnityEngine.CoreModule.dll";

        public static string GetDirectory(GameLayout layout, Version unityVersion) =>
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(layout.InteropDir)) ?? layout.GameRoot,
                "unity-libs", VersionString(unityVersion));

        public static string VersionString(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        public static bool IsPresent(string dir) => File.Exists(Path.Combine(dir, MarkerAssembly));

        // Written when the source has no libraries for this version, so later launches don't ask again.
        internal static string UnavailableMarker(string dir) => dir + ".unavailable";

        /// <summary>Downloads and extracts the libraries into <paramref name="dir"/>; returns false (logged) on any failure.</summary>
        public static bool TryDownload(string dir, Version unityVersion, BootstrapLog log, TimeSpan timeout) =>
            TryDownload(dir, string.Format(SourceUrl, VersionString(unityVersion)), log, timeout);

        internal static bool TryDownload(string dir, string url, BootstrapLog log, TimeSpan timeout)
        {
            var marker = UnavailableMarker(dir);
            if (File.Exists(marker))
            {
                log.Warn($"No Unity base libraries at '{url}' (checked earlier); interop keeps the game's stripped engine API. Put the DLLs in '{dir}', or delete '{marker}' to check again.");
                return false;
            }
            var staging = dir + ".tmp." + Environment.ProcessId;
            try
            {
                log.Info($"Downloading Unity base libraries from '{url}' to unstrip engine members...");
                using var http = new HttpClient { Timeout = timeout };
                var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                ExtractTo(bytes, staging);
                if (!IsPresent(staging))
                    throw new InvalidDataException($"archive has no {MarkerAssembly}");

                InteropCache.TryDeleteDirectory(dir);
                Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
                Directory.Move(staging, dir);
                log.Info($"Unity base libraries ready at '{dir}'.");
                return true;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                log.Warn($"No Unity base libraries for this version at '{url}'; interop will keep the game's stripped engine API, so parts of UnityModManager may fail. Put the DLLs in '{dir}' to fix this.");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                    File.WriteAllText(marker, url);
                }
                catch (Exception)
                {
                }
                return false;
            }
            catch (Exception ex)
            {
                // Network errors are retried next launch.
                log.Warn($"Could not get Unity base libraries ({ex.GetBaseException().Message}); interop will keep the game's stripped engine API, so parts of UnityModManager may fail. Put the DLLs from {url} in '{dir}' to fix this offline.");
                return false;
            }
            finally
            {
                InteropCache.TryDeleteDirectory(staging);
            }
        }

        internal static void ExtractTo(byte[] zip, string dir)
        {
            InteropCache.TryDeleteDirectory(dir);
            Directory.CreateDirectory(dir);
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                // Flat archive of DLLs; take file names only so entries can't escape dir.
                var name = Path.GetFileName(entry.FullName);
                if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    entry.ExtractToFile(Path.Combine(dir, name), overwrite: true);
            }
        }
    }
}
