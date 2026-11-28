using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using HarmonyLib;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal static class UnityInitHook
    {
        private const string HarmonyId = "NeoUMM.Il2Cpp.Bootstrap.Init";
        private static readonly BindingFlags AllStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private static GameLayout? _layout;
        private static DetectedUnityVersion? _unityVersion;
        private static BootstrapLog? _log;
        private static Harmony? _harmony;
        private static int _triggered;

        public static void Install(GameLayout layout, DetectedUnityVersion unityVersion, BootstrapLog log)
        {
            _layout = layout;
            _unityVersion = unityVersion;
            _log = log;

            var coreModule = TryLoadUnityCoreModule(log);
            if (coreModule == null)
            {
                log.Warn("UnityEngine.CoreModule could not be loaded; starting UnityModManager immediately.");
                TriggerStart();
                return;
            }

            var (target, asPrefix) = FindInitMethod(coreModule, log);
            if (target == null)
            {
                log.Warn("Neither SceneManager.Internal_ActiveSceneChanged nor Display.RecreateDisplayList found; starting UnityModManager immediately.");
                TriggerStart();
                return;
            }

            try
            {
                _harmony = new Harmony(HarmonyId);
                var callback = new HarmonyMethod(typeof(UnityInitHook).GetMethod(nameof(OnUnityInit), AllStatic));
                if (asPrefix)
                    _harmony.Patch(target, prefix: callback);
                else
                    _harmony.Patch(target, postfix: callback);
                log.Info($"Hooked {target.DeclaringType?.FullName}.{target.Name} ({(asPrefix ? "prefix" : "postfix")}) for main-thread UnityModManager startup.");
            }
            catch (Exception ex)
            {
                log.Error($"Failed to hook {target.DeclaringType?.FullName}.{target.Name}; starting UnityModManager immediately", ex);
                TriggerStart();
            }
        }

        private static Assembly? TryLoadUnityCoreModule(BootstrapLog log)
        {
            try
            {
                return AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("UnityEngine.CoreModule"));
            }
            catch (Exception ex)
            {
                log.Warn($"Failed to load UnityEngine.CoreModule: {ex.Message}");
                return null;
            }
        }

        internal static (MethodInfo? Method, bool AsPrefix) FindInitMethod(Assembly coreModule, BootstrapLog log)
        {
            var sceneManager = coreModule.GetType("UnityEngine.SceneManagement.SceneManager", throwOnError: false);
            var sceneMethod = sceneManager?.GetMethod("Internal_ActiveSceneChanged", AllStatic);
            if (sceneMethod != null)
                return (sceneMethod, true);

            log.Warn("SceneManager.Internal_ActiveSceneChanged not found; trying Display.RecreateDisplayList.");
            var display = coreModule.GetType("UnityEngine.Display", throwOnError: false);
            return (display?.GetMethod("RecreateDisplayList", AllStatic), false);
        }

        private static void OnUnityInit() => TriggerStart();

        private static void TriggerStart()
        {
            // Keep the Harmony detour installed and rooted; unpatching inside the native detour
            // callback would dispose MonoModDetour while its stub is still on the call stack.
            if (Interlocked.Exchange(ref _triggered, 1) != 0)
                return;

            var log = _log;
            var layout = _layout;
            var unityVersion = _unityVersion;

            if (layout == null || unityVersion == null)
                return;

            try
            {
                var ummPath = Path.Combine(layout.Il2CppDir, "UnityModManager.dll");
                if (!File.Exists(ummPath))
                {
                    log?.Error($"UnityModManager.dll not found at '{ummPath}'.");
                    return;
                }

                log?.Info($"Loading '{ummPath}' and invoking UnityModManager.StartIl2Cpp...");
                var ummAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(ummPath);
                var ummType = ummAsm.GetType("UnityModManagerNet.UnityModManager", throwOnError: false);
                var startMethod = ummType?.GetMethod(
                    "StartIl2Cpp",
                    BindingFlags.Public | BindingFlags.Static,
                    binder: null,
                    types: new[] { typeof(string), typeof(string), typeof(string) },
                    modifiers: null);

                if (startMethod == null)
                {
                    log?.Error("UnityModManagerNet.UnityModManager.StartIl2Cpp(string, string, string) was not found.");
                    return;
                }

                startMethod.Invoke(null, new object[] { layout.GameRoot, layout.InteropDir, unityVersion.RawString });
                log?.Info("UnityModManager.StartIl2Cpp returned.");
            }
            catch (TargetInvocationException ex)
            {
                log?.Error("UnityModManager.StartIl2Cpp threw an exception", ex.InnerException ?? ex);
            }
            catch (Exception ex)
            {
                log?.Error("Failed to start UnityModManager", ex);
            }
        }
    }
}
