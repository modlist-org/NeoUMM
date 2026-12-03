#if IL2CPP
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;

namespace MelonLoader
{
    /// <summary>
    /// MelonLoader generates the game's interop assemblies with Il2CppInterop's OptOut prefix mode: every top-level
    /// namespace and assembly name not starting with "Assembly-CSharp" or "Unity" gets "Il2Cpp" (TMPro → Il2CppTMPro,
    /// DOTween → Il2CppDOTween). NeoUMM's interop, shared with BepInEx and UMM mods, uses the default OptIn mode, which
    /// prefixes only names starting with System, mscorlib, Microsoft, Mono or I18N. A MelonLoader mod's references into
    /// the interop are renamed to NeoUMM's names; the result is cached next to the mod's file, so Assembly.Location
    /// stays in the mod's folder.
    /// </summary>
    internal static class InteropNames
    {
        const string Prefix = "Il2Cpp";
        // Il2CppInterop's GeneratorOptions.NamespacesAndAssembliesToPrefix, which OptIn mode (NeoUMM's) prefixes.
        static readonly string[] OptInPrefixed = { "System", "mscorlib", "Microsoft", "Mono", "I18N" };

        /// <summary>
        /// NeoUMM's name for a namespace or assembly name in MelonLoader's interop. A MelonLoader name starting with
        /// "Il2Cpp" was always prefixed (unprefixed ones start with "Assembly-CSharp" or "Unity"), so the rest is the
        /// game's name; NeoUMM prefixes that only in OptIn mode's cases.
        /// </summary>
        internal static string ToNeoUmm(string name)
        {
            if (name == null || !name.StartsWith(Prefix, StringComparison.Ordinal))
                return name;
            var original = name.Substring(Prefix.Length);
            return OptInPrefixed.Any(p => original.StartsWith(p, StringComparison.Ordinal)) ? name : original;
        }

        // Assemblies resolve on any thread; one at a time keeps the cache files and these fields consistent.
        static readonly object gate = new object();
        static readonly Dictionary<string, string> preparedCache = new Dictionary<string, string>(StringComparer.Ordinal);
        static string interopNamesDir;
        static HashSet<string> interopNames;
        static string interopStamp;

        /// <summary>
        /// The file to load for a MelonLoader mod or library at <paramref name="path"/>: the file itself when it doesn't
        /// reference MelonLoader's interop names, else a renamed copy, <c>&lt;file&gt;.&lt;hash&gt;.cache</c> beside it.
        /// </summary>
        internal static string Prepare(string path, string interopDir)
        {
            lock (gate)
                return PrepareLocked(path, interopDir);
        }

        static string PrepareLocked(string path, string interopDir)
        {
            try
            {
                if (!Directory.Exists(interopDir) || IsIn(path, interopDir))
                    return path;
                if (interopNamesDir != interopDir)
                {
                    interopNamesDir = interopDir;
                    var names = Directory.GetFiles(interopDir, "*.dll").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n, StringComparer.Ordinal).ToList();
                    interopNames = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                    interopStamp = string.Join("|", names);
                }
                var info = new FileInfo(path);
                var key = $"{info.LastWriteTimeUtc.Ticks}|{info.Length}|{typeof(InteropNames).Assembly.ManifestModule.ModuleVersionId}|{interopStamp}";
                var memKey = path + "\0" + key;
                if (preparedCache.TryGetValue(memKey, out var cachedPath) && (cachedPath == path || File.Exists(cachedPath)))
                    return cachedPath;
                string hash;
                using (var md5 = MD5.Create())
                    hash = BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(key)), 0, 4).Replace("-", "").ToLowerInvariant();
                var cache = path + "." + hash + ".cache";
                if (File.Exists(cache))
                    return preparedCache[memKey] = cache;
                foreach (var old in Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".*.cache"))
                    try { File.Delete(old); } catch (Exception) { }

                using var resolver = new DefaultAssemblyResolver();
                resolver.AddSearchDirectory(Path.GetDirectoryName(path));
                resolver.AddSearchDirectory(interopDir);
                resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(InteropNames).Assembly.Location));
                using var module = ModuleDefinition.ReadModule(new MemoryStream(File.ReadAllBytes(path)), new ReaderParameters { AssemblyResolver = resolver, MetadataResolver = new MelonNamesResolver(resolver) });
                var renamed = Rename(module, interopNames);
                if (renamed == 0)
                    return preparedCache[memKey] = path;
                var tmp = cache + ".tmp." + Environment.ProcessId;
                try
                {
                    module.Write(tmp);
                    File.Move(tmp, cache, overwrite: true);
                }
                catch
                {
                    try { File.Delete(tmp); } catch (Exception) { }
                    throw;
                }
                MelonLogger.Msg($"{Path.GetFileName(path)}: renamed {renamed} name(s) for NeoUMM's interop (MelonLoader's Il2CppTMPro → TMPro; a library named like an interop assembly → {ManagedPrefix}<name>).");
                return preparedCache[memKey] = cache;
            }
            catch (Exception ex)
            {
                // shortcut: a mod folder that can't be written loads the file as is; load it from memory if that shows up.
                MelonLogger.Warning($"Could not rename {Path.GetFileName(path)}'s references to MelonLoader's interop names; it loads as is: {ex.Message}");
                return path;
            }
        }

        static bool IsIn(string path, string dir)
            => Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The name a MelonLoader mod's reference to assembly <paramref name="name"/> gets under NeoUMM, and whether it
        /// is one of the game's interop assemblies. MelonLoader's interop names start with "Il2Cpp", "Unity" or
        /// "Assembly-CSharp"; any other name the interop has (Newtonsoft.Json, which MelonLoader calls
        /// Il2CppNewtonsoft.Json) is a library the mod brings, renamed so both load.
        /// </summary>
        internal static (string Name, bool Interop) Classify(string name, ICollection<string> interop)
        {
            var mapped = ToNeoUmm(name);
            if (!interop.Contains(mapped))
                return (name, false);
            if (name.StartsWith(Prefix, StringComparison.Ordinal) || name.StartsWith("Unity", StringComparison.Ordinal) || name.StartsWith("Assembly-CSharp", StringComparison.Ordinal))
                return (mapped, true);
            return (ManagedPrefix + name, false);
        }

        /// <summary>Prefix of a mod's library renamed because the game's interop has an assembly of its name.</summary>
        internal const string ManagedPrefix = "NeoUMM.Managed.";

        /// <summary>
        /// Renames <paramref name="module"/>'s references into the interop assemblies in <paramref name="interop"/>
        /// to NeoUMM's names, and its references to (and its own name, for) libraries named like an interop assembly;
        /// returns how many changed.
        /// </summary>
        internal static int Rename(ModuleDefinition module, ICollection<string> interop)
        {
            // Decided by the original names, before any reference is renamed.
            var scopes = module.AssemblyReferences.ToDictionary(r => r, r => Classify(r.Name, interop));
            bool IsInterop(IMetadataScope scope)
                => scope is AssemblyNameReference reference && (scopes.TryGetValue(reference, out var c) ? c.Interop : Classify(reference.Name, interop).Interop);

            var count = 0;
            // ToNeoUmm isn't idempotent (Il2CppIl2CppX → Il2CppX → X), so each reference is renamed once.
            var done = new HashSet<TypeReference>();
            void Fix(TypeReference type)
            {
                switch (type)
                {
                    case null:
                        return;
                    case TypeSpecification spec:
                        Fix(spec.ElementType);
                        if (type is GenericInstanceType generic)
                            foreach (var argument in generic.GenericArguments)
                                Fix(argument);
                        return;
                    case GenericParameter:
                        return;
                }
                if (type.DeclaringType != null)
                {
                    Fix(type.DeclaringType);
                    return;
                }
                if (!IsInterop(type.Scope) || !done.Add(type))
                    return;
                var ns = ToNeoUmm(type.Namespace);
                if (ns != type.Namespace)
                {
                    type.Namespace = ns;
                    count++;
                }
            }

            foreach (var type in module.GetTypeReferences())
                Fix(type);

            // typeof() in attributes is stored as an assembly-qualified type name; reading the arguments makes Cecil
            // write them anew, with the renamed references.
            var own = module.Assembly?.Name;
            var ownName = own == null ? (Name: null, Interop: false) : Classify(own.Name, interop);
            var markers = new[] { Prefix }
                .Concat(scopes.Where(s => s.Value.Name != s.Key.Name).Select(s => s.Key.Name))
                .Concat(ownName.Name != null && ownName.Name != own.Name ? new[] { own.Name } : new string[0])
                .Distinct().Select(Encoding.UTF8.GetBytes).ToList();
            foreach (var provider in AttributeProviders(module))
                foreach (var attribute in provider.CustomAttributes)
                {
                    try
                    {
                        var blob = attribute.GetBlob();
                        if (!markers.Any(m => Contains(blob, m)))
                            continue;
                        foreach (var argument in attribute.ConstructorArguments)
                            FixArgument(argument, Fix);
                        foreach (var named in attribute.Fields.Concat(attribute.Properties))
                            FixArgument(named.Argument, Fix);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"{module.Name}: can't read an attribute on {provider}: {ex.Message}");
                    }
                }

            foreach (var pair in scopes)
                if (pair.Value.Name != pair.Key.Name)
                {
                    pair.Key.Name = pair.Value.Name;
                    count++;
                }
            if (own != null && !ownName.Interop && ownName.Name != own.Name)
            {
                own.Name = ownName.Name;
                count++;
            }
            return count;
        }

        /// <summary>
        /// Resolves a type by MelonLoader's names too: an attribute's enum argument (Il2CppDG.Tweening.Ease in
        /// Il2CppDOTween) is resolved for its underlying type while it is read, before it can be renamed.
        /// </summary>
        internal sealed class MelonNamesResolver : MetadataResolver
        {
            public MelonNamesResolver(IAssemblyResolver resolver) : base(resolver) { }

            public override TypeDefinition Resolve(TypeReference type)
            {
                try
                {
                    var found = base.Resolve(type);
                    if (found != null)
                        return found;
                }
                catch (AssemblyResolutionException) { }
                var top = type.GetElementType();
                while (top.DeclaringType != null)
                    top = top.DeclaringType;
                if (top.Scope is not AssemblyNameReference scope || ToNeoUmm(scope.Name) == scope.Name && ToNeoUmm(top.Namespace) == top.Namespace)
                    return null;
                var assembly = new AssemblyNameReference(ToNeoUmm(scope.Name), scope.Version);
                // The namespace may already be renamed (a type reference of the module); ToNeoUmm isn't idempotent.
                foreach (var ns in new[] { top.Namespace, ToNeoUmm(top.Namespace) }.Distinct())
                {
                    try
                    {
                        var found = base.Resolve(Clone(type.GetElementType(), ns, assembly));
                        if (found != null)
                            return found;
                    }
                    catch (AssemblyResolutionException) { }
                }
                return null;
            }

            static TypeReference Clone(TypeReference type, string ns, IMetadataScope scope)
                => type.DeclaringType == null
                    ? new TypeReference(ns, type.Name, type.Module, scope, type.IsValueType)
                    : new TypeReference(type.Namespace, type.Name, type.Module, scope, type.IsValueType) { DeclaringType = Clone(type.DeclaringType, ns, scope) };
        }

        static void FixArgument(CustomAttributeArgument argument, Action<TypeReference> fix)
        {
            // A boxed enum's type is written by name: Il2CppDG.Tweening.Ease in an object argument.
            fix(argument.Type);
            switch (argument.Value)
            {
                case TypeReference type:
                    fix(type);
                    break;
                case CustomAttributeArgument boxed:
                    FixArgument(boxed, fix);
                    break;
                case CustomAttributeArgument[] array:
                    foreach (var element in array)
                        FixArgument(element, fix);
                    break;
            }
        }

        static IEnumerable<ICustomAttributeProvider> AttributeProviders(ModuleDefinition module)
        {
            if (module.Assembly != null)
                yield return module.Assembly;
            yield return module;
            foreach (var type in module.GetTypes())
            {
                yield return type;
                foreach (var p in type.GenericParameters) yield return p;
                foreach (var m in type.Methods)
                {
                    yield return m;
                    yield return m.MethodReturnType;
                    foreach (var p in m.Parameters) yield return p;
                    foreach (var p in m.GenericParameters) yield return p;
                }
                foreach (var f in type.Fields) yield return f;
                foreach (var p in type.Properties) yield return p;
                foreach (var e in type.Events) yield return e;
            }
        }

        static bool Contains(byte[] data, byte[] value)
        {
            if (data == null)
                return false;
            for (var i = 0; i + value.Length <= data.Length; i++)
            {
                var j = 0;
                while (j < value.Length && data[i + j] == value[j])
                    j++;
                if (j == value.Length)
                    return true;
            }
            return false;
        }
    }
}
#endif
