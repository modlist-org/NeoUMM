using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AssetRipper.Primitives;
using Cpp2IL.Core;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal sealed record DetectedUnityVersion(
        UnityVersion AssetVersion,
        Version SystemVersion,
        string RawString,
        string Source);

    internal static class UnityVersionDetector
    {
        private const uint Il2CppMetadataMagic = 0xFAB11BAFu;
        private static readonly Regex SuffixedVersionPattern = new(
            @"(?<!\d)(\d{1,4})\.(\d{1,2})\.(\d{1,3})([abfpcx]\d+[a-z0-9]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex BareVersionPattern = new(
            @"(?<!\d)(\d{1,4})\.(\d{1,2})\.(\d{1,3})([abfpcx]\d+[a-z0-9]*)?",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static DetectedUnityVersion Detect(GameLayout layout)
        {
            var ggmPath = Path.Combine(layout.DataDir, "globalgamemanagers");
            if (File.Exists(ggmPath))
            {
                var bytes = ReadPrefix(ggmPath, 4096);
                if (TryParseGlobalGameManagers(bytes, out var detected))
                    return detected;

                try
                {
                    var uv = Cpp2IlApi.GetVersionFromGlobalGameManagers(File.ReadAllBytes(ggmPath));
                    if (IsValid(uv))
                        return FromAssetVersion(uv, "globalgamemanagers(cpp2il)");
                }
                catch
                {
                    // Fall through to next source.
                }
            }

            var dataUnity3dPath = Path.Combine(layout.DataDir, "data.unity3d");
            if (File.Exists(dataUnity3dPath))
            {
                var bytes = ReadPrefix(dataUnity3dPath, 4096);
                if (TryParseDataUnity3D(bytes, out var detected))
                    return detected;

                try
                {
                    using var stream = File.OpenRead(dataUnity3dPath);
                    var uv = Cpp2IlApi.GetVersionFromDataUnity3D(stream);
                    if (IsValid(uv))
                        return FromAssetVersion(uv, "data.unity3d(cpp2il)");
                }
                catch
                {
                    // Fall through to next source.
                }
            }

            if (!string.IsNullOrEmpty(layout.UnityPlayerPath) && File.Exists(layout.UnityPlayerPath))
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(layout.UnityPlayerPath);
                    var candidate = !string.IsNullOrWhiteSpace(fvi.FileVersion) ? fvi.FileVersion : fvi.ProductVersion;
                    if (!string.IsNullOrWhiteSpace(candidate) && TryParseVersionString(candidate, "UnityPlayer", out var detected, allowBareVersion: true))
                        return detected;
                }
                catch
                {
                    // Non-PE binary (ELF/Mach-O) or missing version resource.
                }

                try
                {
                    var uv = Cpp2IlApi.DetermineUnityVersion(layout.UnityPlayerPath, layout.DataDir);
                    if (IsValid(uv))
                        return FromAssetVersion(uv, "Cpp2IlApi.DetermineUnityVersion");
                }
                catch
                {
                    // Fall through to metadata heuristic.
                }
            }

            if (File.Exists(layout.GlobalMetadataPath))
            {
                var header = ReadPrefix(layout.GlobalMetadataPath, 16);
                if (TryInferFromMetadataHeader(header, out var inferred))
                    return inferred;
            }

            // Last-resort baseline so bootstrap never aborts solely on version probing.
            return FromAssetVersion(new UnityVersion(2021, 3, 0, UnityVersionType.Final, 1), "fallback");
        }

        internal static bool TryParseGlobalGameManagers(ReadOnlySpan<byte> data, out DetectedUnityVersion result)
        {
            result = null!;
            if (data.Length < 24)
                return false;

            // Unity SerializedFile header: formatVersion is big-endian uint32 at offset 8.
            // Format >= 22 (Unity 2020.1+ large files) uses a 48-byte header; older formats use 20 bytes.
            var formatVersion = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            var versionOffset = formatVersion >= 22 && formatVersion < 100 ? 48 : 20;

            if (versionOffset < data.Length &&
                TryReadNullTerminatedAscii(data.Slice(versionOffset), 64, out var headerVersion) &&
                TryParseVersionString(headerVersion, "globalgamemanagers", out result))
            {
                return true;
            }

            // Fallback scan within the prefix for stripped/shifted headers.
            var ascii = Encoding.ASCII.GetString(data);
            return TryMatchUnityVersionInText(ascii, "globalgamemanagers(scan)", requireSuffix: true, out result);
        }

        internal static bool TryParseDataUnity3D(ReadOnlySpan<byte> data, out DetectedUnityVersion result)
        {
            result = null!;
            if (data.Length < 24)
                return false;

            // AssetBundle header: "UnityFS\0" | uint32 version | "5.x.x\0" | "<engineRevision>\0"
            if (!TryReadNullTerminatedAscii(data, 16, out var signature, out var pos))
                return false;

            if (signature is not ("UnityFS" or "UnityRaw" or "UnityWeb"))
                return false;

            pos += 4; // skip uint32 format version
            if (pos >= data.Length)
                return false;

            if (!TryReadNullTerminatedAscii(data.Slice(pos), 32, out _, out var playerLen))
                return false;

            pos += playerLen;
            if (pos >= data.Length)
                return false;

            if (TryReadNullTerminatedAscii(data.Slice(pos), 64, out var engineRev, out _) &&
                TryParseVersionString(engineRev, "data.unity3d", out result))
            {
                return true;
            }

            return false;
        }

        internal static bool TryInferFromMetadataHeader(ReadOnlySpan<byte> header, out DetectedUnityVersion result)
        {
            result = null!;
            if (header.Length < 8)
                return false;

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));
            if (magic != Il2CppMetadataMagic)
                return false;

            var metaVersion = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
            var uv = metaVersion switch
            {
                >= 31 => new UnityVersion(6000, 0, 0, UnityVersionType.Final, 1),
                >= 29 => new UnityVersion(2021, 3, 0, UnityVersionType.Final, 1),
                >= 27 => new UnityVersion(2020, 3, 0, UnityVersionType.Final, 1),
                >= 24 => new UnityVersion(2019, 4, 0, UnityVersionType.Final, 1),
                >= 23 => new UnityVersion(2018, 1, 0, UnityVersionType.Final, 1),
                >= 21 => new UnityVersion(2017, 1, 0, UnityVersionType.Final, 1),
                _ => default,
            };

            if (!IsValid(uv))
                return false;

            result = FromAssetVersion(uv, $"global-metadata(v{metaVersion})");
            return true;
        }

        internal static bool TryParseVersionString(
            string text,
            string source,
            out DetectedUnityVersion result,
            bool allowBareVersion = false)
        {
            result = null!;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var trimmed = text.Trim();
            if ((allowBareVersion || SuffixedVersionPattern.IsMatch(trimmed)) &&
                UnityVersion.TryParse(trimmed, out var parsed, out _) &&
                IsValid(parsed))
            {
                result = new DetectedUnityVersion(
                    parsed,
                    new Version(parsed.Major, parsed.Minor, parsed.Build),
                    trimmed,
                    source);
                return true;
            }

            return TryMatchUnityVersionInText(trimmed, source, requireSuffix: !allowBareVersion, out result);
        }

        private static bool TryMatchUnityVersionInText(
            string text,
            string source,
            bool requireSuffix,
            out DetectedUnityVersion result)
        {
            result = null!;
            var pattern = requireSuffix ? SuffixedVersionPattern : BareVersionPattern;
            foreach (Match m in pattern.Matches(text))
            {
                if (!ushort.TryParse(m.Groups[1].Value, out var major) ||
                    !ushort.TryParse(m.Groups[2].Value, out var minor) ||
                    !ushort.TryParse(m.Groups[3].Value, out var build))
                    continue;

                if (!IsPlausibleUnityMajor(major))
                    continue;

                var raw = m.Value;
                if (UnityVersion.TryParse(raw, out var uv, out _) && IsValid(uv))
                {
                    result = new DetectedUnityVersion(uv, new Version(uv.Major, uv.Minor, uv.Build), raw, source);
                    return true;
                }

                var fallbackUv = new UnityVersion(major, minor, build, UnityVersionType.Final, 1);
                result = new DetectedUnityVersion(fallbackUv, new Version(major, minor, build), raw, source);
                return true;
            }

            return false;
        }

        private static bool TryReadNullTerminatedAscii(ReadOnlySpan<byte> slice, int maxLen, out string value) =>
            TryReadNullTerminatedAscii(slice, maxLen, out value, out _);

        private static bool TryReadNullTerminatedAscii(
            ReadOnlySpan<byte> slice,
            int maxLen,
            out string value,
            out int bytesConsumed)
        {
            value = "";
            bytesConsumed = 0;
            var limit = Math.Min(slice.Length, maxLen);
            for (var i = 0; i < limit; i++)
            {
                var b = slice[i];
                if (b == 0)
                {
                    if (i == 0)
                        return false;
                    value = Encoding.ASCII.GetString(slice.Slice(0, i));
                    bytesConsumed = i + 1;
                    return true;
                }
                if (b < 0x20 || b > 0x7E)
                    return false;
            }
            return false;
        }

        private static bool IsValid(UnityVersion uv) => IsPlausibleUnityMajor(uv.Major);

        private static bool IsPlausibleUnityMajor(ushort major) =>
            (major >= 5 && major <= 9) || (major >= 2017 && major <= 2099) || (major >= 6000 && major <= 6999);

        private static DetectedUnityVersion FromAssetVersion(UnityVersion uv, string source) =>
            new(uv, new Version(uv.Major, uv.Minor, uv.Build), uv.ToString(), source);

        private static byte[] ReadPrefix(string path, int maxBytes)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = (int)Math.Min(fs.Length, maxBytes);
            var buf = new byte[len];
            var total = 0;
            while (total < len)
            {
                var read = fs.Read(buf, total, len - total);
                if (read == 0)
                    break;
                total += read;
            }
            return total == len ? buf : buf[..total];
        }
    }
}
