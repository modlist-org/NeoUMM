using System;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;

namespace Semver
{
    /// <summary>A semantic version, with the API of the semver library MelonLoader embeds.</summary>
    [Serializable]
    public sealed class SemVersion : IComparable<SemVersion>, IComparable, ISerializable
    {
        static readonly Regex ParseEx = new Regex(@"^(?<major>\d+)(?>\.(?<minor>\d+))?(?>\.(?<patch>\d+))?(?>\-(?<pre>[0-9A-Za-z\-\.]+))?(?>\+(?<build>[0-9A-Za-z\-\.]+))?$", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant);

        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public string Prerelease { get; }
        public string Build { get; }

        public SemVersion(int major, int minor = 0, int patch = 0, string prerelease = "", string build = "")
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            Prerelease = prerelease ?? "";
            Build = build ?? "";
        }

        public SemVersion(Version version)
        {
            if (version == null)
                throw new ArgumentNullException(nameof(version));
            Major = version.Major;
            Minor = version.Minor;
            Patch = version.Revision >= 0 ? version.Revision : 0;
            Prerelease = "";
            Build = version.Build > 0 ? version.Build.ToString(CultureInfo.InvariantCulture) : "";
        }

        SemVersion(SerializationInfo info, StreamingContext context) : this(Parse(info.GetString("SemVersion"))) { }

        SemVersion(SemVersion v) : this(v.Major, v.Minor, v.Patch, v.Prerelease, v.Build) { }

        public static SemVersion Parse(string version, bool strict = false)
        {
            var match = ParseEx.Match(version ?? "");
            if (!match.Success)
                throw new ArgumentException($"Invalid version '{version}'.", nameof(version));
            int Part(string name)
            {
                var group = match.Groups[name];
                if (group.Success)
                    return int.Parse(group.Value, CultureInfo.InvariantCulture);
                if (strict)
                    throw new InvalidOperationException($"Invalid version (no {name} version given in strict mode)");
                return 0;
            }
            return new SemVersion(int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture), Part("minor"), Part("patch"), match.Groups["pre"].Value, match.Groups["build"].Value);
        }

        public static bool TryParse(string version, out SemVersion semver, bool strict = false)
        {
            try
            {
                semver = Parse(version, strict);
                return true;
            }
            catch (Exception)
            {
                semver = null;
                return false;
            }
        }

        public static bool Equals(SemVersion versionA, SemVersion versionB) => versionA is null ? versionB is null : versionA.Equals(versionB);

        public static int Compare(SemVersion versionA, SemVersion versionB) => versionA is null ? (versionB is null ? 0 : -1) : versionA.CompareTo(versionB);

        public SemVersion Change(int? major = null, int? minor = null, int? patch = null, string prerelease = null, string build = null)
            => new SemVersion(major ?? Major, minor ?? Minor, patch ?? Patch, prerelease ?? Prerelease, build ?? Build);

        public override string ToString()
            => $"{Major}.{Minor}.{Patch}{(Prerelease.Length > 0 ? "-" + Prerelease : "")}{(Build.Length > 0 ? "+" + Build : "")}";

        public int CompareTo(object obj) => CompareTo((SemVersion)obj);

        public int CompareTo(SemVersion other)
        {
            var result = CompareByPrecedence(other);
            return result != 0 || other is null ? result : CompareComponent(Build, other.Build);
        }

        public bool PrecedenceMatches(SemVersion other) => CompareByPrecedence(other) == 0;

        public int CompareByPrecedence(SemVersion other)
        {
            if (other is null)
                return 1;
            var result = Major.CompareTo(other.Major);
            if (result == 0)
                result = Minor.CompareTo(other.Minor);
            if (result == 0)
                result = Patch.CompareTo(other.Patch);
            return result != 0 ? result : CompareComponent(Prerelease, other.Prerelease, true);
        }

        // Dot-separated identifiers: numbers compare numerically and sort before text; with nonemptyIsLower, a release beats its prereleases.
        static int CompareComponent(string a, string b, bool nonemptyIsLower = false)
        {
            var aEmpty = string.IsNullOrEmpty(a);
            var bEmpty = string.IsNullOrEmpty(b);
            if (aEmpty && bEmpty)
                return 0;
            if (aEmpty)
                return nonemptyIsLower ? 1 : -1;
            if (bEmpty)
                return nonemptyIsLower ? -1 : 1;
            var aParts = a.Split('.');
            var bParts = b.Split('.');
            for (var i = 0; i < Math.Min(aParts.Length, bParts.Length); i++)
            {
                var aIsNum = int.TryParse(aParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var aNum);
                var bIsNum = int.TryParse(bParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bNum);
                var result = aIsNum && bIsNum ? aNum.CompareTo(bNum) : aIsNum ? -1 : bIsNum ? 1 : string.CompareOrdinal(aParts[i], bParts[i]);
                if (result != 0)
                    return result;
            }
            return aParts.Length.CompareTo(bParts.Length);
        }

        public override bool Equals(object obj)
            => obj is SemVersion other && Major == other.Major && Minor == other.Minor && Patch == other.Patch
                && string.Equals(Prerelease, other.Prerelease, StringComparison.Ordinal) && string.Equals(Build, other.Build, StringComparison.Ordinal);

        public override int GetHashCode() => ToString().GetHashCode();

        public void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            if (info == null)
                throw new ArgumentNullException(nameof(info));
            info.AddValue("SemVersion", ToString());
        }

        public static implicit operator SemVersion(string version) => Parse(version);

        public static bool operator ==(SemVersion left, SemVersion right) => Equals(left, right);
        public static bool operator !=(SemVersion left, SemVersion right) => !Equals(left, right);
        public static bool operator >(SemVersion left, SemVersion right) => Compare(left, right) > 0;
        public static bool operator >=(SemVersion left, SemVersion right) => Equals(left, right) || Compare(left, right) > 0;
        public static bool operator <(SemVersion left, SemVersion right) => Compare(left, right) < 0;
        public static bool operator <=(SemVersion left, SemVersion right) => Equals(left, right) || Compare(left, right) < 0;
    }
}
