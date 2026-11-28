using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using Il2CppInterop.Runtime.InteropTypes;

[assembly: InternalsVisibleTo("BepInEx.Il2Cpp.Tests")]

namespace BepInEx.Unity.IL2CPP
{
    public abstract class BasePlugin
    {
        public ManualLogSource Log { get; }
        public ConfigFile Config { get; }
        public PluginInfo Info { get; internal set; }

        protected BasePlugin()
        {
            var type = GetType();
            var metadata = MetadataHelper.GetMetadata(type)
                ?? throw new InvalidOperationException($"Can't create an instance of {type.FullName} because it inherits from BasePlugin and the BepInPlugin attribute is missing.");
            if (IL2CPPChainloader.Instance != null && IL2CPPChainloader.Instance.Plugins.TryGetValue(metadata.GUID, out var info))
            {
                Info = info;
            }
            else
            {
                Info = new PluginInfo
                {
                    Metadata = metadata,
                    Instance = this,
                    Dependencies = MetadataHelper.GetDependencies(type).ToList(),
                    Incompatibilities = MetadataHelper.GetIncompatibilities(type).ToList(),
                    Processes = MetadataHelper.GetAttributes<BepInProcess>(type),
                    Location = type.Assembly.Location,
                    TypeName = type.FullName,
                };
            }
            Log = Logger.CreateLogSource(metadata.Name);
            var configDir = string.IsNullOrEmpty(Paths.ConfigPath) ? Path.GetTempPath() : Paths.ConfigPath;
            Config = new ConfigFile(Utility.CombinePaths(configDir, metadata.GUID + ".cfg"), false, metadata);
        }

        public abstract void Load();

        public virtual bool Unload() => false;

        public T AddComponent<T>() where T : Il2CppObjectBase => IL2CPPChainloader.AddUnityComponent<T>();
    }
}
