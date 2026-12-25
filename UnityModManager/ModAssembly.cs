using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using dnlib.DotNet;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class ModEntry
        {
#if IL2CPP
            // Bind ModEntry to this manager before the default context can supply a different copy.
            sealed class BootstrapContext : System.Runtime.Loader.AssemblyLoadContext
            {
                internal BootstrapContext() : base(isCollectible: true) { }

                protected override Assembly Load(AssemblyName name) =>
                    name.Name == typeof(ModEntry).Assembly.GetName().Name ? typeof(ModEntry).Assembly : null;
            }
#endif

            sealed class Image
            {
                internal Assembly Assembly;
                internal Assembly BootstrapProvider;
                internal MethodInfo Entry;
                internal string OriginalName, Digest, CachePath;

                // LoadFile does not probe the provider's directory. Only bind this bootstrap's own request.
                internal Assembly ResolveProvider(object sender, ResolveEventArgs args)
                {
                    // RequestingAssembly is absent from the net35 reference assemblies.
                    if (!ReferenceEquals(typeof(ResolveEventArgs).GetProperty("RequestingAssembly")?.GetValue(args, null), Assembly))
                        return null;
                    var request = new AssemblyName(args.Name);
                    var provider = BootstrapProvider.GetName();
                    if (request.Name != provider.Name || request.Version == null || request.CultureInfo?.Name != provider.CultureInfo?.Name ||
                        request.Version.Major != provider.Version.Major || request.Version > provider.Version ||
                        !(request.GetPublicKeyToken() ?? new byte[0]).SequenceEqual(provider.GetPublicKeyToken() ?? new byte[0]))
                        return null;
                    return BootstrapProvider;
                }
            }

            Image mRunning, mPrepared;
            // CLR binding survives removal. Record identities UMM retired or redirected to another copy.
            static readonly HashSet<string> Retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
#if !IL2CPP
            static readonly HashSet<string> LoadedBootstrapPaths = new HashSet<string>(StringComparer.Ordinal);
#endif

            internal string AssemblyPath
            {
                get
                {
                    if (!HasAssembly)
                        return null;
                    var i = Array.IndexOf(CachedCommandLineArgs, $"--umm-{Info.Id}-assembly-path");
                    if (i >= 0 && i + 1 < CachedCommandLineArgs.Length)
                        return System.IO.Path.GetFullPath(CachedCommandLineArgs[i + 1]);
                    return System.IO.Path.Combine(Path, string.IsNullOrEmpty(Info.AssemblyName) ? Info.Id + ".dll" : Info.AssemblyName);
                }
            }

            internal bool Prepare(string expected, ModEntry replacing)
            {
                if (!HasAssembly)
                    return true;
                string digest = null;
                try
                {
                    var path = AssemblyPath;
                    var bytes = File.ReadAllBytes(path);
                    using (var stream = new MemoryStream(bytes))
                        digest = HotReload.Digest(stream);
                    if (expected != null && digest != expected)
                        return false;
                    if (string.IsNullOrEmpty(Info.AssemblyName))
                        Info.AssemblyName = Info.Id + ".dll";
                    mPrepared = ReadImage(path, bytes, digest, replacing);
                    return true;
                }
                catch (Exception e)
                {
                    if (e is MissingMethodException || e is BadImageFormatException)
                        FailedDigest = digest;
                    Logger.LogException("Preparing " + Info.EntryMethod, e);
#if IL2CPP
                    WarnIfMonoIncompatible(e);
#endif
                    if (!Started)
                        mErrorOnLoading = true;
                    return false;
                }
            }

            bool HasBootstrapEntry(ModuleDefMD module)
            {
                int dot = Info.EntryMethod.LastIndexOf('.');
                if (dot <= 0)
                    return false;
                var type = module.Find(Info.EntryMethod.Substring(0, dot), true);
                var name = Info.EntryMethod.Substring(dot + 1);
                return type != null && type.Methods.Any(m => m.Name == name && m.IsStatic && !m.HasGenericParameters &&
                    m.MethodSig.Params.Count == 1 && m.MethodSig.Params[0].ReflectionFullName == typeof(ModEntry).FullName &&
                    (m.ReturnType.ElementType == ElementType.Void || m.ReturnType.ElementType == ElementType.Boolean));
            }

            Assembly FindBootstrapProvider(ModuleDefMD module, string path)
            {
                // Some libraries ship the same entry DLL in their own folder and in each consumer.
                foreach (var id in Requirements.Keys.Concat(LoadAfter))
                {
                    var provider = FindMod(id);
                    if (provider == null || provider == this || !provider.Active || provider.mRunning == null)
                        continue;
                    var copy = System.IO.Path.Combine(provider.Path, System.IO.Path.GetFileName(path));
                    if (!File.Exists(copy) || !module.GetAssemblyRefs().Any(r => r.Name == provider.mRunning.OriginalName) ||
                        !HasBootstrapEntry(module))
                        continue;
                    try
                    {
                        using (var other = ModuleDefMD.Load(File.ReadAllBytes(copy)))
                            if (other.Assembly?.Name == module.Assembly.Name && HasBootstrapEntry(other))
                                return provider.mRunning.Assembly;
                    }
                    catch (BadImageFormatException) { } // An unrelated native DLL is not a bootstrap.
                }
                return null;
            }

            Image ReadImage(string path, byte[] bytes, string digest, ModEntry replacing)
            {
                string original;
                Assembly provider;
                Guid? mvid;
                using (var module = ModuleDefMD.Load(bytes))
                {
                    original = module.Assembly.Name;
                    provider = FindBootstrapProvider(module, path);
                    var owner = modEntries.Find(m => m != replacing && m.mRunning != null &&
                        string.Equals(m.mRunning.OriginalName, original, StringComparison.OrdinalIgnoreCase) &&
                        (provider == null || m.mRunning.BootstrapProvider != provider || m.Info.EntryMethod != Info.EntryMethod));
                    if (owner != null)
                        throw new InvalidOperationException($"'{original}' is already in use by '{owner.Info.Id}'.");
                    // The provider may reference its own copy; other consumers cannot bind by name.
                    if (provider != null && modEntries.Any(m => m.mRunning != null && m.mRunning.Assembly != provider &&
                        m.mRunning.Assembly.GetReferencedAssemblies().Any(r => string.Equals(r.Name, original, StringComparison.OrdinalIgnoreCase))))
                        throw new InvalidOperationException($"Cannot isolate referenced assembly '{original}'.");
                    foreach (var mod in modEntries)
                        if (mod.mRunning?.BootstrapProvider != null && module.GetAssemblyRefs().Any(r =>
                            string.Equals(mod.mRunning.OriginalName, r.Name, StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidOperationException($"Cannot bind private bootstrap '{mod.mRunning.OriginalName}'.");
                    // Another mod may claim or retire a prepared image while a settings save is pending.
                    if (mPrepared?.Digest == digest && mPrepared.BootstrapProvider == provider && File.Exists(mPrepared.CachePath) &&
                        !Retired.Contains(mPrepared.Assembly.GetName().Name) &&
                        !mPrepared.Assembly.GetReferencedAssemblies().Any(r => Retired.Contains(r.Name)))
                        return mPrepared;
                    bool rename = provider == null && (Retired.Contains(original) ||
                        string.Equals(replacing?.mRunning?.OriginalName, original, StringComparison.OrdinalIgnoreCase));
                    foreach (var reference in module.GetAssemblyRefs())
                    {
                        if (replacing?.mRunning != null &&
                            string.Equals(replacing.mRunning.OriginalName, reference.Name, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"Still references the old '{reference.Name}'. Restart the game.");
                        if (!Retired.Contains(reference.Name))
                            continue;
                        // Only rebind an unambiguous, explicitly required, unsigned library of the same version.
                        var targets = modEntries.Where(m => m.Active && m.mRunning != null &&
                            string.Equals(m.mRunning.OriginalName, reference.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (targets.Length != 1 || !Requirements.ContainsKey(targets[0].Info.Id)
                            || targets[0] == replacing || targets[0].Assembly.GetName().Version != reference.Version
                            || !PublicKeyBase.IsNullOrEmpty2(reference.PublicKeyOrToken)
                            || targets[0].Assembly.GetName().GetPublicKeyToken()?.Length > 0)
                            throw new InvalidOperationException($"Cannot safely bind '{reference.Name}'. Restart the game.");
                        reference.Name = targets[0].Assembly.GetName().Name;
                        rename = true;
                    }
                    if (rename)
                    {
                        if (module.Assembly.HasPublicKey)
                            throw new InvalidOperationException($"Cannot rewrite signed assembly '{original}'. Restart the game.");
                        module.Assembly.Name = original + ".NeoUMM." + Guid.NewGuid().ToString("N");
                        // Harmony identifies methods by module id and token.
                        module.Mvid = Guid.NewGuid();
                        using (var stream = new MemoryStream())
                        {
                            module.Write(stream);
                            bytes = stream.ToArray();
                        }
                    }
                    mvid = module.Mvid;
                }

                // Keep Location and relative probing intact. Never delete a mod's own cache files.
                string cache;
                using (var stream = new MemoryStream(bytes))
                    cache = path + ".neoumm." + HotReload.Digest(stream).Replace('/', '_') + ".cache";
                if (provider != null)
                {
                    cache = System.IO.Path.GetFullPath(cache);
#if !IL2CPP
                    // Mono caches LoadFile by path even after a mod is removed and reinstalled.
                    if (LoadedBootstrapPaths.Contains(cache))
                        cache = System.IO.Path.GetFullPath(path) + ".neoumm." + Guid.NewGuid().ToString("N") + ".cache";
#endif
                }
                if (!File.Exists(cache))
                {
                    var temp = cache + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllBytes(temp, bytes);
                        File.Move(temp, cache);
                    }
                    finally { File.Delete(temp); }
                    var pdb = System.IO.Path.ChangeExtension(path, ".pdb");
                    if (File.Exists(pdb))
                        File.Copy(pdb, System.IO.Path.ChangeExtension(cache, ".pdb"));
                }
                else if (!File.ReadAllBytes(cache).SequenceEqual(bytes))
                    throw new IOException($"Cache conflict at '{cache}'.");
                Assembly assembly;
                if (provider == null)
                    assembly = Assembly.LoadFrom(cache);
                else
                {
#if IL2CPP
                    // LoadFile permanently roots each copy on CoreCLR.
                    assembly = new BootstrapContext().LoadFromAssemblyPath(cache);
#else
                    assembly = Assembly.LoadFile(cache);
                    LoadedBootstrapPaths.Add(cache);
#endif
                }
                if ((mvid != null && assembly.ManifestModule.ModuleVersionId != mvid) ||
                    (provider != null && (mvid == null || assembly.Location != cache)))
                    throw new FileLoadException($"Another copy of '{original}' is already loaded. Restart the game.");
                try
                {
                    int dot = Info.EntryMethod.LastIndexOf('.');
                    if (dot <= 0)
                        throw new MissingMethodException(Info.EntryMethod);
                    var type = assembly.GetType(Info.EntryMethod.Substring(0, dot), true);
                    var name = Info.EntryMethod.Substring(dot + 1);
                    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    var entry = type.GetMethod(name, flags, null, new[] { typeof(ModEntry) }, null)
                        ?? type.GetMethod(name, flags, null, Type.EmptyTypes, null);
                    if (entry == null || entry.ContainsGenericParameters ||
                        entry.ReturnType != typeof(bool) && entry.ReturnType != typeof(void))
                        throw new MissingMethodException($"Expected static void or bool {Info.EntryMethod}(ModEntry) or {Info.EntryMethod}().");
                    return new Image { Assembly = assembly, Entry = entry, OriginalName = original, Digest = digest, CachePath = cache, BootstrapProvider = provider };
                }
                catch
                {
                    // This image is already in the AppDomain. Retrying every scan would load endless copies.
                    FailedDigest = digest;
                    if (provider == null)
                        Retired.Add(assembly.GetName().Name);
                    throw;
                }
            }
        }
    }
}
