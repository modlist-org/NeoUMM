using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public static void OpenUnityFileLog()
        {
            var folders = new string[] { Application.persistentDataPath, Application.dataPath };
            var files = new string[] { "Player.log", "output_log.txt" };
            foreach (var folder in folders)
            {
                if (string.IsNullOrEmpty(folder))
                    continue;
                foreach (var file in files)
                {
                    var filepath = Path.Combine(folder, file);
                    if (File.Exists(filepath))
                    {
                        Application.OpenURL(filepath);
                        return;
                    }
                }
            }
        }

        static readonly Regex NexusUrlRegex = new Regex(@"https:\/\/www\.nexusmods\.com\/(\w+)\/mods\/(\d+)", RegexOptions.IgnoreCase);

        public static Version ParseVersion(string str)
        {
            if (string.IsNullOrEmpty(str))
                return new Version();

            // Pre-release and build suffixes ("1.0.0-rc1", "1.0.0+abc") are not part of the number.
            var end = str.Length;
            for (var i = 0; i < str.Length; i++)
            {
                if (str[i] == '-' || str[i] == '+')
                {
                    end = i;
                    break;
                }
            }

            int p0 = 0, p1 = 0, p2 = 0, p3 = 0;
            var segCount = 0;
            var pos = 0;
            while (pos <= end)
            {
                var dot = pos;
                while (dot < end && str[dot] != '.')
                    dot++;

                if (segCount < 4)
                {
                    // First digit run in segment, so "v1.2" still reads as 1.2.
                    var val = 0;
                    var inDigits = false;
                    var overflow = false;
                    for (var i = pos; i < dot; i++)
                    {
                        var c = str[i];
                        if (c >= '0' && c <= '9')
                        {
                            inDigits = true;
                            var d = c - '0';
                            if (val > (int.MaxValue - d) / 10)
                            {
                                overflow = true;
                                break;
                            }
                            val = val * 10 + d;
                        }
                        else if (inDigits)
                        {
                            break;
                        }
                    }
                    if (overflow)
                        val = 0;
                    switch (segCount)
                    {
                        case 0: p0 = val; break;
                        case 1: p1 = val; break;
                        case 2: p2 = val; break;
                        case 3: p3 = val; break;
                    }
                }
                segCount++;
                if (dot >= end)
                    break;
                pos = dot + 1;
            }

            switch (segCount <= 2 ? 2 : segCount >= 4 ? 4 : segCount)
            {
                case 2: return new Version(p0, p1);
                case 3: return new Version(p0, p1, p2);
                default: return new Version(p0, p1, p2, p3);
            }
        }

        public static bool ParseNexusUrl(string url, out string game, out string id)
        {
            game = null;
            id = null;
            if (string.IsNullOrEmpty(url))
                return false;
            var match = NexusUrlRegex.Match(url);
            if (match.Success)
            {
                game = match.Groups[1].Value;
                id = match.Groups[2].Value;
                return true;
            }
            return false;
        }

        public static bool IsUnixPlatform()
        {
            int p = (int)Environment.OSVersion.Platform;
            return (p == 4) || (p == 6) || (p == 128);
        }

        public static bool IsMacPlatform()
        {
#if IL2CPP
            return OperatingSystem.IsMacOS();
#else
            int p = (int)Environment.OSVersion.Platform;
            return (p == 6) || ((p == 4 || p == 128) && Directory.Exists("/System/Library/CoreServices"));
#endif
        }

        public static bool IsLinuxPlatform()
        {
#if IL2CPP
            return OperatingSystem.IsLinux();
#else
            return IsUnixPlatform() && !IsMacPlatform();
#endif
        }
    }

    /// <summary>
    /// [0.18.0]
    /// </summary>
    public interface ICopyable
    {
    }

    /// <summary>
    /// [0.18.0]
    /// </summary>
    [Flags]
    public enum CopyFieldMask { Any = 0, Matching = 1, Public = 2, Serialized = 4, SkipNotSerialized = 8, OnlyCopyAttr = 16 };

    /// <summary>
    /// [0.18.0]
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false)]
    public class CopyFieldsAttribute : Attribute
    {
        public CopyFieldMask Mask;

        public CopyFieldsAttribute(CopyFieldMask Mask)
        {
            this.Mask = Mask;
        }
    }

    /// <summary>
    /// [0.18.0]
    /// </summary>
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = false)]
    public class CopyAttribute : Attribute
    {
        public string Alias;

        public CopyAttribute()
        {
        }

        public CopyAttribute(string Alias)
        {
            this.Alias = Alias;
        }
    }

    public static partial class Extensions
    {
        /// <summary>
        /// [0.18.0]
        /// </summary>
        public static void CopyFieldsTo<T1,T2>(this T1 from, ref T2 to) 
            where T1 : ICopyable, new()
            where T2 : new()
        {
            object obj = to;
            Utils.CopyFields<T1,T2>(from, obj, CopyFieldMask.OnlyCopyAttr);
            to = (T2)obj;
        }
    }

    public static partial class Utils
    {
        /// <summary>
        /// Writes to a temp file first so a failed write leaves the existing file intact.
        /// </summary>
        internal static void WriteAtomic(string path, Action<Stream> write)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Create(tmp))
                {
                    write(stream);
                }
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
            if (File.Exists(path))
            {
                // One step where the platform can; File.Replace is missing on some old Mono builds.
                try
                {
                    File.Replace(tmp, path, null);
                    return;
                }
                catch (Exception e) when (e is NotImplementedException || e is PlatformNotSupportedException || e is IOException)
                {
                }
                File.Delete(path);
            }
            File.Move(tmp, path);
        }

        /// <summary>
        /// [0.18.0]
        /// </summary>
        public static void CopyFields<T1, T2>(object from, object to, CopyFieldMask defaultMask)
            where T1 : new()
            where T2 : new()
        {
            CopyFieldMask mask = defaultMask;
            foreach (CopyFieldsAttribute attr in typeof(T1).GetCustomAttributes(typeof(CopyFieldsAttribute), false))
            {
                mask = attr.Mask;
            }

            var fields = typeof(T1).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (var f in fields)
            {
                CopyAttribute a = new CopyAttribute();
                var attributes = f.GetCustomAttributes(typeof(CopyAttribute), false);
                if (attributes.Length > 0)
                {
                    foreach (CopyAttribute a_ in attributes)
                    {
                        a = a_;
                    }
                }
                else
                {
                    if ((mask & CopyFieldMask.OnlyCopyAttr) == 0 && ((mask & CopyFieldMask.SkipNotSerialized) == 0 || !f.IsNotSerialized)
                        && ((mask & CopyFieldMask.Public) > 0 && f.IsPublic
#if !IL2CPP
                        || (mask & CopyFieldMask.Serialized) > 0 && f.GetCustomAttributes(typeof(SerializeField), false).Length > 0
#endif
                        || (mask & CopyFieldMask.Public) == 0 && (mask & CopyFieldMask.Serialized) == 0))
                    {
                    }
                    else
                    {
                        continue;
                    }
                }

                if (string.IsNullOrEmpty(a.Alias))
                    a.Alias = f.Name;

                var f2 = typeof(T2).GetField(a.Alias, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (f2 == null)
                {
                    if ((mask & CopyFieldMask.Matching) == 0)
                        UnityModManager.Logger.Error($"Field '{typeof(T2).Name}.{a.Alias}' not found");
                    continue;
                }
                if (f.FieldType != f2.FieldType)
                {
                    UnityModManager.Logger.Error($"Fields '{typeof(T1).Name}.{f.Name}' and '{typeof(T2).Name}.{f2.Name}' have different types");
                    continue;
                }
                f2.SetValue(to, f.GetValue(from));
            }
        }
    }
}
