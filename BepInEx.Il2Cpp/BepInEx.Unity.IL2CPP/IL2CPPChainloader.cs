using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using Logger = BepInEx.Logging.Logger;

namespace BepInEx.Unity.IL2CPP
{
    internal readonly struct FailedPlugin
    {
        public PluginInfo Info { get; }
        public string ProblemKey { get; }
        public string ProblemArg { get; }

        public FailedPlugin(PluginInfo info, string problemKey, string problemArg)
        {
            Info = info;
            ProblemKey = problemKey;
            ProblemArg = problemArg;
        }
    }

    public class IL2CPPChainloader
    {
        public static IL2CPPChainloader Instance { get; internal set; } = new IL2CPPChainloader();

        public Dictionary<string, PluginInfo> Plugins { get; } = new Dictionary<string, PluginInfo>();

        public List<string> DependencyErrors { get; } = new List<string>();

        internal List<FailedPlugin> Failed { get; } = new List<FailedPlugin>();

        internal GameObject ManagerObject { get; set; }

        internal void EnsureManagerObject()
        {
            if (ManagerObject != null)
                return;
            ManagerObject = new GameObject();
            ManagerObject.name = "BepInEx_IL2CPP_Manager";
            UnityEngine.Object.DontDestroyOnLoad(ManagerObject);
            ManagerObject.hideFlags = HideFlags.HideAndDontSave;
        }

        public static T AddUnityComponent<T>() where T : Il2CppObjectBase
        {
            var chainloader = Instance ?? (Instance = new IL2CPPChainloader());
            chainloader.EnsureManagerObject();
            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<T>())
                ClassInjector.RegisterTypeInIl2Cpp<T>();
            var component = chainloader.ManagerObject.AddComponent(Il2CppType.Of<T>());
            return component.Cast<T>();
        }

        public T AddComponent<T>() where T : Il2CppObjectBase => AddUnityComponent<T>();

        public T AddPlugin<T>() where T : BasePlugin, new()
        {
            var type = typeof(T);
            var metadata = MetadataHelper.GetMetadata(type)
                ?? throw new InvalidOperationException($"Type {type.FullName} is missing [BepInPlugin].");
            var info = new PluginInfo
            {
                Metadata = metadata,
                Dependencies = MetadataHelper.GetDependencies(type).ToList(),
                Incompatibilities = MetadataHelper.GetIncompatibilities(type).ToList(),
                Processes = MetadataHelper.GetAttributes<BepInProcess>(type),
                Location = type.Assembly.Location,
                TypeName = type.FullName,
            };
            Plugins[metadata.GUID] = info;
            try
            {
                var plugin = new T();
                plugin.Info = info;
                info.Instance = plugin;
                plugin.Load();
                return plugin;
            }
            catch
            {
                Plugins.Remove(metadata.GUID);
                throw;
            }
        }

        internal void Execute(List<string> modFolders, Func<string, bool> isPlugin)
        {
            try
            {
                Logger.LogMessage("IL2CPP Chainloader started");
                EnsureManagerObject();
                try
                {
                    AddUnityComponent<ThreadingHelperComponent>();
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"Failed to attach ThreadingHelper component: {ex.Message}");
                }

                var list = PluginScanner.Discover(modFolders, isPlugin);
                Logger.LogInfo($"{list.Count} plugin{(list.Count == 1 ? "" : "s")} to load");
                Resolve(list, LoadPlugin);
            }
            catch (Exception ex)
            {
                Logger.LogFatal("Error occurred starting IL2CPP chainloader");
                Logger.LogFatal(ex.ToString());
            }
            Logger.LogMessage("IL2CPP Chainloader startup complete");
        }

        internal bool LoadPlugin(PluginInfo info)
        {
            try
            {
                Logger.LogInfo($"Loading [{info}]");
                var assembly = LoadPluginAssembly(info.Location);
                var type = assembly.GetType(info.TypeName, throwOnError: true);
                if (!typeof(BasePlugin).IsAssignableFrom(type))
                {
                    Logger.LogWarning($"Skipping [{info}] because {info.TypeName} does not inherit from BasePlugin");
                    return false;
                }

                Plugins[info.Metadata.GUID] = info;
                var instance = (BasePlugin)Activator.CreateInstance(type);
                instance.Info = info;
                info.Instance = instance;
                instance.Load();
                return true;
            }
            catch (Exception ex)
            {
                Plugins.Remove(info.Metadata.GUID);
                var root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                Logger.LogError($"Error loading [{info}] : {root.Message}");
                Logger.LogDebug(root);
                Failed.Add(new FailedPlugin(info, "{{name}}", root.Message));
                return false;
            }
        }

        static Assembly LoadPluginAssembly(string location)
        {
            var fullPath = Path.GetFullPath(location);
            foreach (var loaded in AssemblyLoadContext.Default.Assemblies)
            {
                if (!loaded.IsDynamic && string.Equals(loaded.Location, fullPath, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
        }

        // Which plugins load, and in what order: newest of each GUID, matching process filter,
        // without incompatibilities, cycles, or missing/failed hard dependencies.
        internal void Resolve(List<PluginInfo> list, Func<PluginInfo, bool> load)
            => PluginResolver.Resolve(list, DependencyErrors, (info, key, arg) => Failed.Add(new FailedPlugin(info, key, arg)), load);
    }
}
