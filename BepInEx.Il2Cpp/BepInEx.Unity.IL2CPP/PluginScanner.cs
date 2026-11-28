using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using Logger = BepInEx.Logging.Logger;

namespace BepInEx.Unity.IL2CPP
{
    internal static class PluginScanner
    {
        static readonly Regex AllowedGuidRegex = new Regex(@"^[a-zA-Z0-9\._\-]+$");

        const string BasePluginFullName = "BepInEx.Unity.IL2CPP.BasePlugin";
        const string BepInPluginAttr = "BepInEx.BepInPlugin";
        const string BepInDependencyAttr = "BepInEx.BepInDependency";
        const string BepInIncompatibilityAttr = "BepInEx.BepInIncompatibility";
        const string BepInProcessAttr = "BepInEx.BepInProcess";

        // Known non-IL2CPP base types to reject immediately without loading the assembly.
        static readonly HashSet<string> ExcludedBaseTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Object",
            "System.ValueType",
            "System.Enum",
            "System.Attribute",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.ScriptableObject",
            "BepInEx.BaseUnityPlugin",
            "BepInEx.Unity.Mono.BaseUnityPlugin",
        };

        internal static List<PluginInfo> Discover(IEnumerable<string> modFolders, Func<string, bool> isPlugin)
        {
            var result = new List<PluginInfo>();
            var folders = new List<string>();
            if (modFolders != null)
            {
                foreach (var dir in modFolders)
                {
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        folders.Add(Path.GetFullPath(dir));
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in folders)
            {
                foreach (var file in Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories))
                {
                    var fullFile = Path.GetFullPath(file);
                    if (!seen.Add(fullFile))
                        continue;
                    try
                    {
                        if (isPlugin != null && !isPlugin(fullFile))
                            continue;
                        result.AddRange(ScanAssembly(fullFile));
                    }
                    catch (BadImageFormatException ex)
                    {
                        Logger.LogDebug($"Skipping {fullFile} because it is not a valid .NET assembly: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError($"Failed to scan {fullFile}: {ex}");
                    }
                }
            }
            return result;
        }

        internal static List<PluginInfo> ScanAssembly(string filePath)
        {
            var plugins = new List<PluginInfo>();
            using var module = ModuleDefMD.Load(filePath);
            foreach (var type in module.Types)
            {
                var info = TryReadPluginInfo(type, filePath);
                if (info != null)
                    plugins.Add(info);
            }
            return plugins;
        }

        static PluginInfo TryReadPluginInfo(TypeDef type, string filePath)
        {
            if (type.IsNested || type.IsInterface || type.IsAbstract || !type.HasCustomAttributes)
                return null;

            var pluginAttr = type.CustomAttributes.Find(BepInPluginAttr);
            if (pluginAttr == null)
                return null;

            if (!CouldInheritBasePlugin(type))
                return null;

            var metadata = ReadPluginMetadata(pluginAttr, type.FullName);
            if (metadata == null)
                return null;

            var dependencies = new List<BepInDependency>();
            var incompatibilities = new List<BepInIncompatibility>();
            var processes = new List<BepInProcess>();

            foreach (var attr in type.CustomAttributes)
            {
                var attrName = attr.AttributeType?.FullName;
                if (attrName == BepInDependencyAttr)
                {
                    var dep = ReadDependency(attr);
                    if (dep != null)
                        dependencies.Add(dep);
                }
                else if (attrName == BepInIncompatibilityAttr)
                {
                    var inc = ReadIncompatibility(attr);
                    if (inc != null)
                        incompatibilities.Add(inc);
                }
                else if (attrName == BepInProcessAttr)
                {
                    var proc = ReadProcess(attr);
                    if (proc != null)
                        processes.Add(proc);
                }
            }

            return new PluginInfo
            {
                Metadata = metadata,
                Dependencies = dependencies,
                Incompatibilities = incompatibilities,
                Processes = processes,
                Location = filePath,
                TypeName = type.FullName,
            };
        }

        // Walks BaseType within the same module; if the chain exits to another assembly, accepts
        // BasePlugin directly or an external custom base class (verified by reflection on load).
        static bool CouldInheritBasePlugin(TypeDef type)
        {
            var current = type.BaseType;
            var depth = 0;
            while (current != null && depth++ < 32)
            {
                var fullName = current.FullName;
                if (fullName == BasePluginFullName)
                    return true;
                if (ExcludedBaseTypes.Contains(fullName))
                    return false;
                if (current is TypeDef localDef)
                {
                    current = localDef.BaseType;
                    continue;
                }
                if (current is TypeSpec spec && spec.TypeSig is ClassOrValueTypeSig cv && cv.TypeDef != null)
                {
                    current = cv.TypeDef.BaseType;
                    continue;
                }
                // External base class in another assembly (not Object/MonoBehaviour/BaseUnityPlugin):
                // defer final IsAssignableFrom(typeof(BasePlugin)) check to load time.
                return true;
            }
            return false;
        }

        static BepInPlugin ReadPluginMetadata(CustomAttribute attr, string typeName)
        {
            if (attr.ConstructorArguments.Count < 3)
            {
                Logger.LogWarning($"Skipping type [{typeName}] because [BepInPlugin] has fewer than 3 arguments.");
                return null;
            }
            var guid = ReadStringArg(attr.ConstructorArguments[0]);
            var name = ReadStringArg(attr.ConstructorArguments[1]);
            var version = ReadStringArg(attr.ConstructorArguments[2]);

            var metadata = new BepInPlugin(guid, name, version);
            if (string.IsNullOrEmpty(metadata.GUID) || !AllowedGuidRegex.IsMatch(metadata.GUID))
            {
                Logger.LogWarning($"Skipping type [{typeName}] because its GUID [{metadata.GUID}] is of an illegal format.");
                return null;
            }
            if (metadata.Version == null)
            {
                Logger.LogWarning($"Skipping type [{typeName}] because its version [{version}] is invalid.");
                return null;
            }
            if (metadata.Name == null)
            {
                Logger.LogWarning($"Skipping type [{typeName}] because its name is null.");
                return null;
            }
            return metadata;
        }

        static BepInDependency ReadDependency(CustomAttribute attr)
        {
            if (attr.ConstructorArguments.Count == 0)
                return null;
            var guid = ReadStringArg(attr.ConstructorArguments[0]);
            if (string.IsNullOrEmpty(guid))
                return null;
            if (attr.ConstructorArguments.Count == 1)
                return new BepInDependency(guid);

            var second = attr.ConstructorArguments[1];
            if (second.Value is UTF8String || second.Value is string)
                return new BepInDependency(guid, ReadStringArg(second));
            if (second.Value != null)
                return new BepInDependency(guid, (BepInDependency.DependencyFlags)Convert.ToInt32(second.Value));
            return new BepInDependency(guid);
        }

        static BepInIncompatibility ReadIncompatibility(CustomAttribute attr)
        {
            if (attr.ConstructorArguments.Count == 0)
                return null;
            var guid = ReadStringArg(attr.ConstructorArguments[0]);
            return string.IsNullOrEmpty(guid) ? null : new BepInIncompatibility(guid);
        }

        static BepInProcess ReadProcess(CustomAttribute attr)
        {
            if (attr.ConstructorArguments.Count == 0)
                return null;
            var name = ReadStringArg(attr.ConstructorArguments[0]);
            return string.IsNullOrEmpty(name) ? null : new BepInProcess(name);
        }

        static string ReadStringArg(CAArgument arg) => arg.Value switch
        {
            UTF8String u => u.String,
            string s => s,
            null => null,
            _ => arg.Value.ToString(),
        };
    }
}
