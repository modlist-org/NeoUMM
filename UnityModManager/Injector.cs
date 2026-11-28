using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using HarmonyLib;
#if IL2CPP
using Il2CppInterop.Runtime;
using UnityEngine.Events;
#endif

namespace UnityModManagerNet
{
    public class Injector
    {
        /// <summary>
        /// Starts NeoUMM now (doorstop false: an injected game assembly calls it once the engine is ready), or with the
        /// first scene (doorstop true).
        /// </summary>
        public static void Run(bool doorstop = false)
        {
            if (UnityModManager.initialized)
                return;

            try
            {
                _Run(doorstop);
            }
            catch (Exception e)
            {
#if IL2CPP
                UnityModManager.Logger.LogException("Injector", e);
#else
                Debug.LogException(e);
#endif
                UnityModManager.OpenUnityFileLog();
            }
        }

        private static void _Run(bool doorstop)
        {
            Console.WriteLine();
            Console.WriteLine();
            UnityModManager.Logger.Log("Injection...");

            if (!UnityModManager.Initialize())
            {
                UnityModManager.Logger.Log($"Cancel start due to an error.");
                UnityModManager.OpenUnityFileLog();
                return;
            }

            Fixes.Apply();

            if (doorstop)
                StartOnFirstScene();
            else
                Start();
        }

        /// <summary>
        /// The engine assembly: Unity loads it before the game's, and NeoUMM hooks it then (<see cref="Hook"/>).
        /// </summary>
        internal static string EngineAssembly()
        {
            var managedDir = Environment.GetEnvironmentVariable("DOORSTOP_MANAGED_FOLDER_DIR") ?? Path.GetDirectoryName(typeof(object).Assembly.Location);
            return File.Exists(Path.Combine(managedDir, "UnityEngine.CoreModule.dll")) ? "UnityEngine.CoreModule.dll" : "UnityEngine.dll";
        }

        /// <summary>
        /// As MelonLoader does, mods start when Unity first calls SceneManager.Internal_ActiveSceneChanged (the first
        /// scene becomes active), or else after Display.RecreateDisplayList. False when the engine has neither: mods then
        /// start with the first scene. Uses no Unity API, so it may run before any of the engine has.
        /// </summary>
        internal static bool Hook(Assembly engine)
        {
            try
            {
                var harmony = new HarmonyLib.Harmony(nameof(UnityModManager));
                var entry = new HarmonyMethod(typeof(Injector).GetMethod(nameof(Entrypoint), BindingFlags.Static | BindingFlags.NonPublic));
                var sceneChanged = engine.GetType("UnityEngine.SceneManagement.SceneManager", false)?.GetMethod("Internal_ActiveSceneChanged", BindingFlags.NonPublic | BindingFlags.Static);
                if (sceneChanged != null)
                {
                    harmony.Patch(sceneChanged, prefix: entry);
                    UnityModManager.Logger.Log("Mods start with SceneManager.Internal_ActiveSceneChanged.");
                    return true;
                }
                var displays = engine.GetType("UnityEngine.Display", false)?.GetMethod("RecreateDisplayList", BindingFlags.NonPublic | BindingFlags.Static);
                if (displays != null)
                {
                    harmony.Patch(displays, postfix: entry);
                    UnityModManager.Logger.Log("Mods start with Display.RecreateDisplayList.");
                    return true;
                }
            }
            catch (Exception e)
            {
                UnityModManager.Logger.LogException("Hook", e);
            }
            return false;
        }

        static bool entered;

        static void Entrypoint()
        {
            if (entered)
                return;
            entered = true;
            Run();
        }

#if IL2CPP
        static UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> firstSceneDelegate;
#endif

        static void StartOnFirstScene()
        {
            try
            {
#if IL2CPP
                firstSceneDelegate = DelegateSupport.ConvertDelegate<UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode>>(
                    new Action<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode>(OnFirstSceneLoaded));
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += firstSceneDelegate;
#else
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnFirstSceneLoaded;
#endif
                UnityModManager.Logger.Log("Mods will start with the first scene.");
            }
            catch (Exception e)
            {
                UnityModManager.Logger.Error("This Unity version has no SceneManager.sceneLoaded; mods don't start.");
                UnityModManager.Logger.LogException(e);
            }
        }

        static void OnFirstSceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
#if IL2CPP
            if (firstSceneDelegate != null)
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded -= firstSceneDelegate;
                firstSceneDelegate = null;
            }
#else
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnFirstSceneLoaded;
#endif
            Start();
        }

        static void Start()
        {
            UnityModManager.Start();
            if (!UnityModManager.UI.Load())
            {
                UnityModManager.Logger.Error($"Can't load UI.");
            }
            UnityModManager.UI.Instance?.FirstLaunch();
        }
    }
}
