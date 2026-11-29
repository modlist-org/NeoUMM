using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Il2CppInterop.Runtime.Injection;
using Il2CppIDetour = Il2CppInterop.Runtime.Injection.IDetour;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    /// <summary>
    /// Il2CppInterop <see cref="IDetourProvider"/> backed by MonoMod.Core (1.4.0-prerelease.3)
    /// loaded in an isolated <see cref="AssemblyLoadContext"/> so its MonoMod.Utils 25.x dependency
    /// never conflicts with HarmonyX 2.10.2's MonoMod.Utils 22.7.31.1 in the default load context.
    /// </summary>
    internal sealed class MonoModDetourProvider : IDetourProvider
    {
        private delegate IDisposable CreateDetourFn(
            IntPtr source,
            IntPtr target,
            out Action apply,
            out Func<IntPtr> getOrigEntrypoint);

        private static readonly Lazy<CreateDetourFn> BridgeCreate = new(LoadBridge, isThreadSafe: true);

        // Il2CppInterop's injection hooks (Hook<T>.ApplyHook) drop the IDetour and keep only the trampoline delegate. MonoMod.Core
        // frees a trampoline's memory from its allocation's finalizer, so after a GC the next detour reused the slot and e.g.
        // GenericMethod::GetMethod's original ran MetadataCache::GetTypeInfoFromTypeDefinitionIndex - crashing the game.
        private static readonly HashSet<MonoModDetour> LiveDetours = new();

        public Il2CppIDetour Create<TDelegate>(IntPtr original, TDelegate target) where TDelegate : Delegate
        {
            if (original == IntPtr.Zero)
                throw new ArgumentException("Original native pointer cannot be zero.", nameof(original));
            if (target == null)
                throw new ArgumentNullException(nameof(target));

            var detour = new MonoModDetour(original, target);
            lock (LiveDetours)
                LiveDetours.Add(detour);
            return detour;
        }

        internal static int LiveDetourCount
        {
            get
            {
                lock (LiveDetours)
                    return LiveDetours.Count;
            }
        }

        private static CreateDetourFn LoadBridge()
        {
            var alc = new MonoModCoreLoadContext();
            var bridgeAsm = alc.LoadFromAssemblyName(new AssemblyName("NeoUMM.Il2Cpp.NativeDetour"));
            var bridgeType = bridgeAsm.GetType("NeoUMM.Il2Cpp.NativeDetour.CoreNativeDetourBridge", throwOnError: true)!;
            var createMethod = bridgeType.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException(bridgeType.FullName, "Create");
            return createMethod.CreateDelegate<CreateDetourFn>();
        }

        private sealed class MonoModCoreLoadContext : AssemblyLoadContext
        {
            private const string ResourcePrefix = "NeoUMM.MonoModCore.";
            private readonly Assembly _hostAssembly = typeof(MonoModDetourProvider).Assembly;

            public MonoModCoreLoadContext() : base("NeoUMM.MonoModCore", isCollectible: false)
            {
            }

            protected override Assembly? Load(AssemblyName assemblyName)
            {
                if (string.IsNullOrEmpty(assemblyName.Name))
                    return null;

                var resourceName = ResourcePrefix + assemblyName.Name + ".dll";
                using var stream = _hostAssembly.GetManifestResourceStream(resourceName);
                return stream != null ? LoadFromStream(stream) : null;
            }
        }

        private sealed class MonoModDetour : Il2CppIDetour
        {
            // Keep target delegate rooted so GC never collects its unmanaged stub while detoured.
            private readonly Delegate _targetDelegate;
            private readonly IDisposable _handle;
            private readonly Action _apply;
            private readonly Func<IntPtr> _getOrigEntrypoint;
            private readonly object _trampolineLock = new();
            private Delegate? _trampolineDelegate;
            private bool _disposed;

            public IntPtr Target { get; }
            public IntPtr Detour { get; }

            public IntPtr OriginalTrampoline
            {
                get
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(MonoModDetour));
                    var orig = _getOrigEntrypoint();
                    if (orig == IntPtr.Zero)
                        throw new InvalidOperationException("Original native trampoline is unavailable before the detour is applied or on an unsupported platform.");
                    return orig;
                }
            }

            public MonoModDetour(IntPtr original, Delegate targetDelegate)
            {
                _targetDelegate = targetDelegate;
                Target = original;
                Detour = Marshal.GetFunctionPointerForDelegate(targetDelegate);
                _handle = BridgeCreate.Value(original, Detour, out _apply, out _getOrigEntrypoint);
            }

            public void Apply()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(MonoModDetour));
                _apply();
            }

            public T GenerateTrampoline<T>() where T : Delegate
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(MonoModDetour));

                var orig = OriginalTrampoline;
                if (typeof(T) == _targetDelegate.GetType())
                {
                    if (_trampolineDelegate != null)
                        return (T)_trampolineDelegate;

                    lock (_trampolineLock)
                    {
                        _trampolineDelegate ??= Marshal.GetDelegateForFunctionPointer<T>(orig);
                        return (T)_trampolineDelegate;
                    }
                }

                return Marshal.GetDelegateForFunctionPointer<T>(orig);
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                _handle.Dispose();
                lock (LiveDetours)
                    LiveDetours.Remove(this);
            }
        }
    }
}
