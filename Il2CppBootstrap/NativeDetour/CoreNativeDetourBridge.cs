using System;
using MonoMod.Core.Platforms;
using MonoMod.Core.Utils;

namespace NeoUMM.Il2Cpp.NativeDetour
{
    public static class CoreNativeDetourBridge
    {
        private static readonly Lazy<(ISystem System, IArchitecture Arch)> Backend = new(CreateBackend, isThreadSafe: true);

        private static (ISystem System, IArchitecture Arch) CreateBackend()
        {
            // Use ISystem + IArchitecture directly (without IRuntime) so MonoMod.Core handles
            // OS memory protection (including macOS Mach vm_protect / W^X / sys_icache_invalidate)
            // and instruction-relocating alt-entry trampolines without installing a CoreCLR JIT hook.
            var system = PlatformTriple.CreateCurrentSystem();
            var arch = PlatformTriple.CreateCurrentArchitecture(system);

            if (system is IInitialize<IArchitecture> sysInitArch)
                sysInitArch.Initialize(arch);
            if (system is IInitialize sysInit)
                sysInit.Initialize();

            if (arch is IInitialize<ISystem> archInitSys)
                archInitSys.Initialize(system);
            if (arch is IInitialize archInit)
                archInit.Initialize();

            return (system, arch);
        }

        public static IDisposable Create(
            IntPtr source,
            IntPtr target,
            out Action apply,
            out Func<IntPtr> getOrigEntrypoint)
        {
            var (system, arch) = Backend.Value;
            var handle = new DetourHandle(system, arch, source, target);
            apply = handle.Apply;
            getOrigEntrypoint = handle.GetOrigEntrypoint;
            return handle;
        }

        private sealed class DetourHandle : IDisposable
        {
            private readonly ISystem _system;
            private readonly IArchitecture _arch;
            private readonly IntPtr _source;
            private readonly IntPtr _target;
            private readonly object _sync = new();
            private byte[]? _detourBytes;
            private int _detourLength;
            private byte[]? _backup;
            private IDisposable? _allocHandle;
            private IDisposable? _altHandle;
            private IntPtr _origEntrypoint;
            private bool _applied;
            private bool _disposed;

            public DetourHandle(ISystem system, IArchitecture arch, IntPtr source, IntPtr target)
            {
                _system = system;
                _arch = arch;
                _source = source;
                _target = target;
            }

            public IntPtr GetOrigEntrypoint()
            {
                lock (_sync)
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(DetourHandle));
                    EnsurePrepared();
                    return _origEntrypoint;
                }
            }

            public void Apply()
            {
                lock (_sync)
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(DetourHandle));
                    if (_applied)
                        return;

                    EnsurePrepared();
                    var backup = new byte[_detourLength];
                    _system.PatchData(PatchTargetKind.Executable, _source, _detourBytes.AsSpan(0, _detourLength), backup);
                    _backup = backup;
                    _applied = true;
                }
            }

            private void EnsurePrepared()
            {
                if (_detourBytes != null)
                    return;

                if ((_arch.Features & ArchitectureFeature.CreateAltEntryPoint) == 0)
                    throw new PlatformNotSupportedException($"Architecture {_arch.Target} does not support alternate entrypoints for native detours.");

                var info = _arch.ComputeDetourInfo(_source, _target, maxSizeHint: -1);
                var detourBytes = new byte[info.Size];
                IDisposable? allocHandle = null;
                IDisposable? altHandle = null;
                try
                {
                    var written = _arch.GetDetourBytes(info, detourBytes, out allocHandle);
                    var origEntry = _arch.AltEntryFactory.CreateAlternateEntrypoint(_source, _source, written, out altHandle);

                    _detourBytes = detourBytes;
                    _detourLength = written;
                    _allocHandle = allocHandle;
                    _altHandle = altHandle;
                    _origEntrypoint = origEntry;
                }
                catch
                {
                    altHandle?.Dispose();
                    (allocHandle ?? info.InternalData)?.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                lock (_sync)
                {
                    if (_disposed)
                        return;
                    _disposed = true;

                    try
                    {
                        if (_applied && _backup != null)
                        {
                            _system.PatchData(PatchTargetKind.Executable, _source, _backup, default);
                            _applied = false;
                        }
                    }
                    finally
                    {
                        _altHandle?.Dispose();
                        _allocHandle?.Dispose();
                        _altHandle = null;
                        _allocHandle = null;
                        _origEntrypoint = IntPtr.Zero;
                        _detourBytes = null;
                        _backup = null;
                    }
                }
            }
        }
    }
}
