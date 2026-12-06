using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using Logger = BepInEx.Logging.Logger;

namespace BepInEx.Unity.IL2CPP
{
    /// <summary>NeoUMM's stand-in for BepInEx 6 IL2CPP preloader/host, invoked via reflection by UnityModManager.</summary>
    public static class Host
    {
        static Action<int, string, string> sink;
        static readonly Dictionary<string, string> dllIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, Assembly> loadedCache = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        static readonly object resolveLock = new object();
        static bool resolverHooked;
        static NeoUmmLogListener logListener;

        public static void Start(
            string bepinRoot,
            string gameRoot,
            string interopDir,
            List<string> modFolders,
            Func<string, bool> isPlugin,
            Action<int, string, string> sink)
        {
            Host.sink = sink;
            if (logListener == null)
            {
                logListener = new NeoUmmLogListener(() => Host.sink);
                Logger.Listeners.Add(logListener);
            }

            var executable = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH");
            if (string.IsNullOrEmpty(executable))
            {
                try { executable = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty; }
                catch { executable = string.Empty; }
            }

            Paths.Set(executable, gameRoot, interopDir, bepinRoot);
            Logger.LogMessage($"BepInEx 6 IL2CPP API 6.0.0.0 for NeoUMM. BepInEx folder: {Paths.BepInExRootPath}");

            UnityTomlConverters.Register();

            var folders = modFolders ?? new List<string>();
            foreach (var dir in folders)
                Native.Prepare(dir);

            dllIndex.Clear();
            var roots = new[] { Paths.BepInExAssemblyDirectory, Paths.PatcherPluginPath }
                .Concat(folders)
                .Concat(string.IsNullOrEmpty(interopDir) ? Array.Empty<string>() : new[] { interopDir });
            foreach (var dir in roots)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    continue;
                IndexDirectory(dir);
                foreach (var sub in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                    IndexDirectory(sub);
            }

            lock (resolveLock)
            {
                loadedCache.Clear();
                foreach (var a in AssemblyLoadContext.Default.Assemblies)
                    CacheAssembly(a);
            }

            if (!resolverHooked)
            {
                resolverHooked = true;
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                AssemblyLoadContext.Default.Resolving += ResolveAssembly;
            }

            ThreadingHelper.Instance.InitializeMainThread();
            IL2CPPChainloader.Instance = new IL2CPPChainloader();
            IL2CPPChainloader.Instance.Execute(folders, isPlugin);
        }

        public static Tuple<string, string, string>[] GetLoadedPlugins()
        {
            var chainloader = IL2CPPChainloader.Instance;
            if (chainloader == null)
                return Array.Empty<Tuple<string, string, string>>();
            return chainloader.Plugins.Values
                .Select(info => Tuple.Create(info.Metadata.Name, info.Metadata.Version.ToString(), info.Metadata.GUID))
                .ToArray();
        }

        public static Tuple<string, string, string, string, string>[] GetFailedPlugins()
        {
            var chainloader = IL2CPPChainloader.Instance;
            if (chainloader == null)
                return Array.Empty<Tuple<string, string, string, string, string>>();
            return chainloader.Failed
                .Select(f => Tuple.Create(f.Info.Metadata.Name, f.Info.Metadata.Version.ToString(), f.Info.Metadata.GUID, f.ProblemKey, f.ProblemArg))
                .ToArray();
        }

        static void IndexDirectory(string dir)
        {
            foreach (var file in Directory.GetFiles(dir, "*.dll"))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                if (!dllIndex.ContainsKey(key))
                    dllIndex[key] = file;
            }
        }

        static void CacheAssembly(Assembly assembly)
        {
            var name = assembly?.GetName().Name;
            if (!string.IsNullOrEmpty(name) && !loadedCache.ContainsKey(name))
                loadedCache[name] = assembly;
        }

        static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            lock (resolveLock)
                CacheAssembly(args.LoadedAssembly);
        }

        static Assembly ResolveAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (string.IsNullOrEmpty(name))
                return null;
            if (name == "BepInEx.Core")
                return typeof(BepInPlugin).Assembly;
            if (name == "BepInEx.Unity.IL2CPP")
                return typeof(BasePlugin).Assembly;

            lock (resolveLock)
            {
                if (loadedCache.TryGetValue(name, out var cached))
                    return cached;
            }

            if (dllIndex.TryGetValue(name, out var path))
            {
                try
                {
                    var asm = context.LoadFromAssemblyPath(Path.GetFullPath(path));
                    lock (resolveLock)
                        loadedCache[name] = asm;
                    return asm;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }
    }

    internal sealed class ThreadingHelperComponent : MonoBehaviour
    {
        public ThreadingHelperComponent(IntPtr ptr) : base(ptr) { }

        void Update() => ThreadingHelper.Instance.Update();
    }

    internal static class UnityTomlConverters
    {
        static bool registered;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Register()
        {
            if (registered)
                return;
            registered = true;
            try
            {
                RegisterCore();
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Failed to register Unity TomlTypeConverters - " + ex.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RegisterCore()
        {
            TomlTypeConverter.AddConverter(typeof(Color), new TypeConverter
            {
                ConvertToString = (obj, _) => ColorToHex((Color)obj),
                ConvertToObject = (str, _) => HexToColor(str),
            });
            TomlTypeConverter.AddConverter(typeof(Vector2), new TypeConverter
            {
                ConvertToString = (obj, _) => { var v = (Vector2)obj; return string.Format(CultureInfo.InvariantCulture, "{{ \"x\":{0}, \"y\":{1} }}", v.x, v.y); },
                ConvertToObject = (str, _) => { var d = ParseFloats(str); return new Vector2(Get(d, "x"), Get(d, "y")); },
            });
            TomlTypeConverter.AddConverter(typeof(Vector3), new TypeConverter
            {
                ConvertToString = (obj, _) => { var v = (Vector3)obj; return string.Format(CultureInfo.InvariantCulture, "{{ \"x\":{0}, \"y\":{1}, \"z\":{2} }}", v.x, v.y, v.z); },
                ConvertToObject = (str, _) => { var d = ParseFloats(str); return new Vector3(Get(d, "x"), Get(d, "y"), Get(d, "z")); },
            });
            TomlTypeConverter.AddConverter(typeof(Vector4), new TypeConverter
            {
                ConvertToString = (obj, _) => { var v = (Vector4)obj; return string.Format(CultureInfo.InvariantCulture, "{{ \"x\":{0}, \"y\":{1}, \"z\":{2}, \"w\":{3} }}", v.x, v.y, v.z, v.w); },
                ConvertToObject = (str, _) => { var d = ParseFloats(str); return new Vector4(Get(d, "x"), Get(d, "y"), Get(d, "z"), Get(d, "w")); },
            });
            TomlTypeConverter.AddConverter(typeof(Quaternion), new TypeConverter
            {
                ConvertToString = (obj, _) => { var q = (Quaternion)obj; return string.Format(CultureInfo.InvariantCulture, "{{ \"x\":{0}, \"y\":{1}, \"z\":{2}, \"w\":{3} }}", q.x, q.y, q.z, q.w); },
                ConvertToObject = (str, _) => { var d = ParseFloats(str); return new Quaternion(Get(d, "x"), Get(d, "y"), Get(d, "z"), Get(d, "w")); },
            });
            TomlTypeConverter.AddConverter(typeof(Rect), new TypeConverter
            {
                ConvertToString = (obj, _) => { var r = (Rect)obj; return string.Format(CultureInfo.InvariantCulture, "{{ \"x\":{0}, \"y\":{1}, \"width\":{2}, \"height\":{3} }}", r.x, r.y, r.width, r.height); },
                ConvertToObject = (str, _) =>
                {
                    var d = ParseFloats(str);
                    var w = d.TryGetValue("width", out var wv) ? wv : Get(d, "z");
                    var h = d.TryGetValue("height", out var hv) ? hv : Get(d, "w");
                    return new Rect(Get(d, "x"), Get(d, "y"), w, h);
                },
            });
        }

        static string ColorToHex(Color c)
        {
            byte Clamp(float f) => (byte)Math.Clamp((int)Math.Round(f * 255f), 0, 255);
            return $"{Clamp(c.r):X2}{Clamp(c.g):X2}{Clamp(c.b):X2}{Clamp(c.a):X2}";
        }

        static Color HexToColor(string s)
        {
            var hex = (s ?? string.Empty).Trim().TrimStart('#');
            if (hex.Length != 6 && hex.Length != 8)
                throw new FormatException("Invalid color string, expected hex #RRGGBB or #RRGGBBAA");
            var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
            var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
            var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
            var a = hex.Length == 8 ? byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f : 1f;
            return new Color(r, g, b, a);
        }

        static Dictionary<string, float> ParseFloats(string s)
        {
            var dict = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(s))
                return dict;
            foreach (var part in s.Trim('{', '}').Replace(" ", "").Split(','))
            {
                var pair = part.Split(':');
                if (pair.Length == 2 && float.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                    dict[pair[0].Trim('"')] = val;
            }
            return dict;
        }

        static float Get(Dictionary<string, float> d, string key) => d.TryGetValue(key, out var v) ? v : 0f;
    }
}
