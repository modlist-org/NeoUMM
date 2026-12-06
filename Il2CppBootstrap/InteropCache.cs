using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal static class InteropCache
    {
        public const string HashFileName = ".hash";
        public const string GeneratorStamp = "neoumm-interop-v12|cpp2il=2022.1.0-development.1452|interop=1.5.3";
        private const int HeaderSampleBytes = 64 * 1024;

        /// <summary>
        /// Computes a deterministic SHA-256 fingerprint combining GameAssembly (length, UTC mtime,
        /// header+tail bytes), global-metadata.dat (length, UTC mtime, header+middle+tail bytes),
        /// Unity version, and generator stamp.
        /// </summary>
        public static string ComputeHash(
            string gameAssemblyPath,
            string globalMetadataPath,
            string unityVersion,
            string generatorStamp = GeneratorStamp)
        {
            var asmInfo = new FileInfo(gameAssemblyPath);
            if (!asmInfo.Exists)
                throw new FileNotFoundException("GameAssembly not found.", gameAssemblyPath);

            var metaInfo = new FileInfo(globalMetadataPath);
            if (!metaInfo.Exists)
                throw new FileNotFoundException("global-metadata.dat not found.", globalMetadataPath);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            AppendUtf8(sha, generatorStamp);
            AppendUtf8(sha, "|unity=");
            AppendUtf8(sha, unityVersion);
            AppendUtf8(sha, $"|asm_len={asmInfo.Length}|asm_mtime={asmInfo.LastWriteTimeUtc.Ticks}|asm_sample=");
            AppendFileHeaderAndTail(sha, gameAssemblyPath, asmInfo.Length);
            AppendUtf8(sha, $"|meta_len={metaInfo.Length}|meta_mtime={metaInfo.LastWriteTimeUtc.Ticks}|meta_sample=");
            AppendFileHeadMidTail(sha, globalMetadataPath, metaInfo.Length);

            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        public static bool IsCacheValid(string interopDir, string expectedHash)
        {
            var hashPath = Path.Combine(interopDir, HashFileName);
            if (!File.Exists(hashPath))
                return false;

            // Ensure core generated assembly is actually present alongside the hash marker.
            if (!File.Exists(Path.Combine(interopDir, "Il2Cppmscorlib.dll")))
                return false;

            try
            {
                var actual = File.ReadAllText(hashPath).Trim();
                return string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Writes .hash into <paramref name="stagingDir"/> and swaps it into <paramref name="interopDir"/>.
        /// </summary>
        public static void CommitStagingDirectory(string stagingDir, string interopDir, string hash)
        {
            File.WriteAllText(Path.Combine(stagingDir, HashFileName), hash + "\n", Encoding.UTF8);

            var parent = Path.GetDirectoryName(Path.GetFullPath(interopDir));
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            var backupDir = interopDir + ".old." + Environment.ProcessId;
            TryDeleteDirectory(backupDir);

            try
            {
                if (Directory.Exists(interopDir))
                    Directory.Move(interopDir, backupDir);

                Directory.Move(stagingDir, interopDir);
                TryDeleteDirectory(backupDir);
            }
            catch
            {
                // Restore previous interop dir if the swap failed mid-way.
                if (!Directory.Exists(interopDir) && Directory.Exists(backupDir))
                {
                    try { Directory.Move(backupDir, interopDir); } catch { }
                }
                throw;
            }
        }

        public static void TryDeleteDirectory(string path)
        {
            if (!Directory.Exists(path))
                return;
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp/backup directories.
            }
        }

        private static void AppendUtf8(IncrementalHash sha, string text) =>
            sha.AppendData(Encoding.UTF8.GetBytes(text));

        private static void AppendFileHeaderAndTail(IncrementalHash sha, string path, long length)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[Math.Min(HeaderSampleBytes, Math.Max(1, length))];

            if (length <= HeaderSampleBytes * 2L)
            {
                AppendStream(sha, fs);
                return;
            }

            AppendExact(sha, fs, buffer, HeaderSampleBytes);
            fs.Seek(-HeaderSampleBytes, SeekOrigin.End);
            AppendExact(sha, fs, buffer, HeaderSampleBytes);
        }

        private static void AppendFileHeadMidTail(IncrementalHash sha, string path, long length)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (length <= HeaderSampleBytes * 3L)
            {
                AppendStream(sha, fs);
                return;
            }

            var buffer = new byte[HeaderSampleBytes];
            AppendExact(sha, fs, buffer, HeaderSampleBytes);
            fs.Seek((length - HeaderSampleBytes) / 2, SeekOrigin.Begin);
            AppendExact(sha, fs, buffer, HeaderSampleBytes);
            fs.Seek(-HeaderSampleBytes, SeekOrigin.End);
            AppendExact(sha, fs, buffer, HeaderSampleBytes);
        }

        private static void AppendStream(IncrementalHash sha, Stream stream)
        {
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                sha.AppendData(buffer, 0, read);
        }

        private static void AppendExact(IncrementalHash sha, Stream stream, byte[] buffer, int count)
        {
            var remaining = count;
            while (remaining > 0)
            {
                var read = stream.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read == 0)
                    break;
                sha.AppendData(buffer, 0, read);
                remaining -= read;
            }
        }
    }
}
