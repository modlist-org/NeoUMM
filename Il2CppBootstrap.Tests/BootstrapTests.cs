using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using Doorstop;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using NeoUMM.Il2Cpp.Bootstrap;
using Xunit;

namespace Il2CppBootstrap.Tests
{
    public sealed class BootstrapTests : IDisposable
    {
        private readonly string _tempRoot;

        public BootstrapTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "neoumm-il2cpp-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
            }
        }

        [Fact]
        public void ResolveGameRoot_FromStandardIl2CppPath_ReturnsGameRoot()
        {
            var gameRoot = Path.Combine(_tempRoot, "MyGame");
            var dll = Path.Combine(gameRoot, "UnityModManager", "il2cpp", "NeoUMM.Il2Cpp.Bootstrap.dll");

            Assert.Equal(gameRoot, GameLayout.ResolveGameRoot(dll));
        }

        [Fact]
        public void ResolveGameRoot_FromMacDoorstopProcessPath_ReturnsBundleParent()
        {
            var gameRoot = Path.Combine(_tempRoot, "MacGame");
            var proc = Path.Combine(gameRoot, "MyGame.app", "Contents", "MacOS", "MyGame");

            Assert.Equal(gameRoot, GameLayout.ResolveGameRoot(null, proc));
        }

        [Fact]
        public void Discover_WindowsLayout_FindsAllPaths()
        {
            var root = CreateDir("win-game");
            var data = CreateDir("win-game", "TestGame_Data");
            var meta = CreateFile("win-game", "TestGame_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            var asm = CreateFile("win-game", "GameAssembly.dll");
            var player = CreateFile("win-game", "UnityPlayer.dll");

            var layout = GameLayout.Discover(root);

            Assert.Equal(root, layout.GameRoot);
            Assert.Equal(data, layout.DataDir);
            Assert.Equal(asm, layout.GameAssemblyPath);
            Assert.Equal(meta, layout.GlobalMetadataPath);
            Assert.Equal(player, layout.UnityPlayerPath);
            Assert.Equal(Path.Combine(root, "NeoUMM", "interop"), layout.InteropDir);
            Assert.Equal(Path.Combine(root, "UnityModManager", "il2cpp"), layout.Il2CppDir);
        }

        [Fact]
        public void Discover_LinuxLayout_PrefersDataDirWithMetadata()
        {
            var root = CreateDir("linux-game");
            CreateDir("linux-game", "AAA_Unrelated_Data");
            var data = CreateDir("linux-game", "ZGame_Data");
            var meta = CreateFile("linux-game", "ZGame_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            var asm = CreateFile("linux-game", "GameAssembly.so");

            var layout = GameLayout.Discover(root);

            Assert.Equal(data, layout.DataDir);
            Assert.Equal(asm, layout.GameAssemblyPath);
            Assert.Equal(meta, layout.GlobalMetadataPath);
            Assert.Null(layout.UnityPlayerPath);
        }

        [Fact]
        public void Discover_MacAppBundleLayout_FindsBundlePaths()
        {
            var root = CreateDir("mac-game");
            var data = CreateDir("mac-game", "CoolGame.app", "Contents", "Resources", "Data");
            var meta = CreateFile("mac-game", "CoolGame.app", "Contents", "Resources", "Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            var asm = CreateFile("mac-game", "CoolGame.app", "Contents", "Frameworks", "GameAssembly.dylib");
            var player = CreateFile("mac-game", "CoolGame.app", "Contents", "Frameworks", "UnityPlayer.dylib");

            var layout = GameLayout.Discover(root);

            Assert.Equal(root, layout.GameRoot);
            Assert.Equal(data, layout.DataDir);
            Assert.Equal(asm, layout.GameAssemblyPath);
            Assert.Equal(meta, layout.GlobalMetadataPath);
            Assert.Equal(player, layout.UnityPlayerPath);
        }

        [Fact]
        public void Discover_MissingMetadata_ThrowsFileNotFound()
        {
            var root = CreateDir("broken-game");
            CreateDir("broken-game", "Broken_Data");
            CreateFile("broken-game", "GameAssembly.dll");

            Assert.Throws<FileNotFoundException>(() => GameLayout.Discover(root));
        }

        [Theory]
        [InlineData(17u, 20, "2019.4.40f1", 2019, 4, 40)]
        [InlineData(22u, 48, "2022.3.42f1", 2022, 3, 42)]
        [InlineData(22u, 48, "6000.0.23f1", 6000, 0, 23)]
        public void TryParseGlobalGameManagers_ParsesHeaderVersions(
            uint formatVersion,
            int versionOffset,
            string versionText,
            int expectedMajor,
            int expectedMinor,
            int expectedBuild)
        {
            var buf = new byte[versionOffset + versionText.Length + 16];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), formatVersion);
            Encoding.ASCII.GetBytes(versionText, buf.AsSpan(versionOffset));

            var ok = UnityVersionDetector.TryParseGlobalGameManagers(buf, out var detected);

            Assert.True(ok);
            Assert.Equal(new Version(expectedMajor, expectedMinor, expectedBuild), detected.SystemVersion);
            Assert.Equal(versionText, detected.RawString);
            Assert.Equal(expectedMajor, detected.AssetVersion.Major);
            Assert.Equal(expectedMinor, detected.AssetVersion.Minor);
            Assert.Equal(expectedBuild, detected.AssetVersion.Build);
        }

        [Fact]
        public void TryParseDataUnity3D_ParsesUnityFSHeader()
        {
            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            var verBytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(verBytes, 7u);
            ms.Write(verBytes);
            ms.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            ms.Write(Encoding.ASCII.GetBytes("2021.3.16f1\0"));

            var ok = UnityVersionDetector.TryParseDataUnity3D(ms.ToArray(), out var detected);

            Assert.True(ok);
            Assert.Equal(new Version(2021, 3, 16), detected.SystemVersion);
            Assert.Equal("2021.3.16f1", detected.RawString);
            Assert.Equal("data.unity3d", detected.Source);
        }

        [Theory]
        [InlineData(24, 2019, 4)]
        [InlineData(27, 2020, 3)]
        [InlineData(29, 2021, 3)]
        [InlineData(31, 6000, 0)]
        public void TryInferFromMetadataHeader_MapsKnownVersions(int metaVer, int expectedMajor, int expectedMinor)
        {
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0xFAB11BAFu);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), metaVer);

            var ok = UnityVersionDetector.TryInferFromMetadataHeader(header, out var detected);

            Assert.True(ok);
            Assert.Equal(expectedMajor, detected.SystemVersion.Major);
            Assert.Equal(expectedMinor, detected.SystemVersion.Minor);
        }

        [Fact]
        public void TryInferFromMetadataHeader_RejectsWrongMagic()
        {
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0x12345678u);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 29);

            Assert.False(UnityVersionDetector.TryInferFromMetadataHeader(header, out _));
        }

        [Fact]
        public void Detect_FallsBackFromMissingAssetsToMetadataHeader()
        {
            var root = CreateDir("ver-fallback");
            CreateDir("ver-fallback", "Game_Data");
            var asm = CreateFile("ver-fallback", "GameAssembly.so");
            var meta = CreateFile("ver-fallback", "Game_Data", "il2cpp_data", "Metadata", "global-metadata.dat");

            var header = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0xFAB11BAFu);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 29);
            File.WriteAllBytes(meta, header);

            var layout = GameLayout.Discover(root);
            var detected = UnityVersionDetector.Detect(layout);

            Assert.Equal(new Version(2021, 3, 0), detected.SystemVersion);
            Assert.Equal("global-metadata(v29)", detected.Source);
            Assert.Equal(asm, layout.GameAssemblyPath);
        }

        [Fact]
        public void InteropCache_ComputeHash_IsDeterministicAndInvalidatesOnInputs()
        {
            var asm = CreateFile("cache", "GameAssembly.dll");
            var meta = CreateFile("cache", "global-metadata.dat");
            File.WriteAllBytes(asm, new byte[200_000]);
            File.WriteAllText(meta, "metadata-v1");

            var h1 = InteropCache.ComputeHash(asm, meta, "2021.3.16f1");
            var h2 = InteropCache.ComputeHash(asm, meta, "2021.3.16f1");
            Assert.Equal(h1, h2);
            Assert.Equal(64, h1.Length);

            // Unity version change invalidates hash.
            Assert.NotEqual(h1, InteropCache.ComputeHash(asm, meta, "2022.3.10f1"));

            // Generator stamp change invalidates hash.
            Assert.NotEqual(h1, InteropCache.ComputeHash(asm, meta, "2021.3.16f1", "other-gen"));

            // Tail byte change in large GameAssembly invalidates hash.
            var modified = File.ReadAllBytes(asm);
            modified[^1] = 0xAB;
            File.WriteAllBytes(asm, modified);
            var h3 = InteropCache.ComputeHash(asm, meta, "2021.3.16f1");
            Assert.NotEqual(h1, h3);

            // Metadata content change invalidates hash.
            File.WriteAllText(meta, "metadata-v2");
            Assert.NotEqual(h3, InteropCache.ComputeHash(asm, meta, "2021.3.16f1"));
        }

        [Fact]
        public void InteropCache_CommitAndValidate_SwapsAtomicallyAndReplacesOld()
        {
            var interopDir = Path.Combine(_tempRoot, "swap", "NeoUMM", "interop");
            var staging1 = Path.Combine(_tempRoot, "swap", "NeoUMM", "interop.tmp.1");
            Directory.CreateDirectory(staging1);
            File.WriteAllText(Path.Combine(staging1, "Il2Cppmscorlib.dll"), "v1");

            InteropCache.CommitStagingDirectory(staging1, interopDir, "abc123");
            Assert.False(Directory.Exists(staging1));
            Assert.True(InteropCache.IsCacheValid(interopDir, "abc123"));
            Assert.False(InteropCache.IsCacheValid(interopDir, "def456"));

            // Replace existing interopDir with new staging output.
            var staging2 = Path.Combine(_tempRoot, "swap", "NeoUMM", "interop.tmp.2");
            Directory.CreateDirectory(staging2);
            File.WriteAllText(Path.Combine(staging2, "Il2Cppmscorlib.dll"), "v2");

            InteropCache.CommitStagingDirectory(staging2, interopDir, "def456");
            Assert.True(InteropCache.IsCacheValid(interopDir, "def456"));
            Assert.Equal("v2", File.ReadAllText(Path.Combine(interopDir, "Il2Cppmscorlib.dll")));

            // Deleting Il2Cppmscorlib.dll invalidates cache even though .hash still matches.
            File.Delete(Path.Combine(interopDir, "Il2Cppmscorlib.dll"));
            Assert.False(InteropCache.IsCacheValid(interopDir, "def456"));
        }

        [Fact]
        public void AssemblyResolver_SearchesIl2CppDirBeforeInteropDir()
        {
            var il2cppDir = CreateDir("res", "il2cpp");
            var interopDir = CreateDir("res", "interop");
            var harmonyInIl2Cpp = CreateFile("res", "il2cpp", "0Harmony.dll");
            CreateFile("res", "interop", "0Harmony.dll");
            var unityInInterop = CreateFile("res", "interop", "UnityEngine.CoreModule.dll");

            var resolver = new AssemblyResolver(il2cppDir, interopDir);

            Assert.Equal(harmonyInIl2Cpp, resolver.FindAssemblyPath("0Harmony"));
            Assert.Equal(unityInInterop, resolver.FindAssemblyPath("UnityEngine.CoreModule"));
            Assert.Equal(unityInInterop, resolver.FindAssemblyPath("unityengine.coremodule"));
            Assert.Null(resolver.FindAssemblyPath("DoesNotExist"));
        }

        [Fact]
        public void UnpreloadDoorstop_StripsDoorstopAndPreservesOtherPreloads()
        {
            const string envVar = "LD_PRELOAD";
            var prev = Environment.GetEnvironmentVariable(envVar);
            try
            {
                Environment.SetEnvironmentVariable(envVar, "/opt/steam/gameoverlayrenderer.so:/game/libdoorstop.so:/usr/lib/other.so");
                Entrypoint.UnpreloadDoorstop();
                Assert.Equal("/opt/steam/gameoverlayrenderer.so:/usr/lib/other.so", Environment.GetEnvironmentVariable(envVar));

                Environment.SetEnvironmentVariable(envVar, "/game/libdoorstop_x64.so");
                Entrypoint.UnpreloadDoorstop();
                Assert.Null(Environment.GetEnvironmentVariable(envVar));
            }
            finally
            {
                Environment.SetEnvironmentVariable(envVar, prev);
            }
        }

        [Fact]
        public void UnpreloadDoorstop_DyldInsertLibraries_PreservesPathsWithSpaces()
        {
            const string envVar = "DYLD_INSERT_LIBRARIES";
            var prev = Environment.GetEnvironmentVariable(envVar);
            try
            {
                Environment.SetEnvironmentVariable(
                    envVar,
                    "/Users/player/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/gameoverlayrenderer.dylib:/game/libdoorstop.dylib:/Users/player/My Tools/extra.dylib");
                Entrypoint.UnpreloadDoorstop();
                Assert.Equal(
                    "/Users/player/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/gameoverlayrenderer.dylib:/Users/player/My Tools/extra.dylib",
                    Environment.GetEnvironmentVariable(envVar));

                Environment.SetEnvironmentVariable(envVar, "/Users/player/My Game/libdoorstop.dylib");
                Entrypoint.UnpreloadDoorstop();
                Assert.Null(Environment.GetEnvironmentVariable(envVar));
            }
            finally
            {
                Environment.SetEnvironmentVariable(envVar, prev);
            }
        }

        [Fact]
        public void Discover_MacAppBundleLayout_SkipsIncompleteAppBundle()
        {
            var root = CreateDir("mac-multi-app");
            // Alphabetically first helper app has Data, but lacks GameAssembly.dylib / metadata.
            CreateDir("mac-multi-app", "AAA_CrashHandler.app", "Contents", "Resources", "Data");
            var data = CreateDir("mac-multi-app", "ZGame.app", "Contents", "Resources", "Data");
            var meta = CreateFile("mac-multi-app", "ZGame.app", "Contents", "Resources", "Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            var asm = CreateFile("mac-multi-app", "ZGame.app", "Contents", "Frameworks", "GameAssembly.dylib");

            var layout = GameLayout.Discover(root);

            Assert.Equal(data, layout.DataDir);
            Assert.Equal(asm, layout.GameAssemblyPath);
            Assert.Equal(meta, layout.GlobalMetadataPath);
        }

        [Fact]
        public void TryParseGlobalGameManagers_RawScanRequiresUnitySuffix()
        {
            // Stripped header containing only a bare game version like 5.2.1 or 6.0.0 must not match.
            var stripped = new byte[128];
            Encoding.ASCII.GetBytes("GameVersion 5.2.1 and 6.0.0", stripped.AsSpan(64));
            Assert.False(UnityVersionDetector.TryParseGlobalGameManagers(stripped, out _));

            // Shifted header with a real suffixed Unity version still matches via scan.
            var shifted = new byte[128];
            Encoding.ASCII.GetBytes("2022.3.10f1", shifted.AsSpan(72));
            Assert.True(UnityVersionDetector.TryParseGlobalGameManagers(shifted, out var detected));
            Assert.Equal(new Version(2022, 3, 10), detected.SystemVersion);
            Assert.Equal("globalgamemanagers(scan)", detected.Source);

            // Bare major.minor.build remains allowed for UnityPlayer FileVersionInfo.
            Assert.True(UnityVersionDetector.TryParseVersionString("2022.3.42.12345", "UnityPlayer", out var playerVer, allowBareVersion: true));
            Assert.Equal(new Version(2022, 3, 42), playerVer.SystemVersion);
            Assert.False(UnityVersionDetector.TryParseVersionString("5.2.1", "globalgamemanagers", out _, allowBareVersion: false));
        }

        [Fact]
        public void BootstrapLog_WritesInsideUnityModManagerDirectory()
        {
            var root = CreateDir("log-game");
            string expectedPath;
            using (var log = new BootstrapLog(root))
            {
                expectedPath = Path.Combine(root, "UnityModManager", "Bootstrap.log");
                Assert.Equal(expectedPath, log.LogPath);
                log.Info("hello bootstrap");
            }

            Assert.True(File.Exists(expectedPath));
            Assert.Contains("hello bootstrap", File.ReadAllText(expectedPath));
        }

        [Fact]
        public void AssemblyResolver_SkipsSatelliteResourcesAndResolvesUnmanagedGameAssembly()
        {
            var il2cppDir = CreateDir("res-unmanaged", "il2cpp");
            var interopDir = CreateDir("res-unmanaged", "interop");
            CreateFile("res-unmanaged", "il2cpp", "Foo.resources.dll");

            // Match name variants cleanly without touching unrelated native libraries.
            Assert.True(AssemblyResolver.IsGameAssemblyLibraryName("GameAssembly"));
            Assert.True(AssemblyResolver.IsGameAssemblyLibraryName("GameAssembly.dll"));
            Assert.True(AssemblyResolver.IsGameAssemblyLibraryName("GameAssembly.so"));
            Assert.True(AssemblyResolver.IsGameAssemblyLibraryName("GameAssembly.dylib"));
            Assert.True(AssemblyResolver.IsGameAssemblyLibraryName("libGameAssembly.so"));
            Assert.True(AssemblyResolver.IsGameAssemblyLibraryName("libGameAssembly.dylib"));
            Assert.False(AssemblyResolver.IsGameAssemblyLibraryName("UnityPlayer"));
            Assert.False(AssemblyResolver.IsGameAssemblyLibraryName("GameAssemblyHelper"));

            // Find an existing native shared library on the host to verify real NativeLibrary.TryLoad resolution.
            var hostNativeLib = Directory.EnumerateFiles(
                    RuntimeEnvironment.GetRuntimeDirectory(),
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "*.dll"
                    : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "*.dylib"
                    : "*.so")
                .First(p => NativeLibrary.TryLoad(p, out var h) && FreeAndReturnTrue(h));

            var resolver = new AssemblyResolver(il2cppDir, interopDir, log: null, gameAssemblyPath: hostNativeLib);
            Assert.Null(resolver.FindAssemblyPath("Foo.resources"));
            Assert.Equal(IntPtr.Zero, resolver.ResolveUnmanagedLibrary("UnityPlayer"));

            var handle = resolver.ResolveUnmanagedLibrary("GameAssembly");
            Assert.NotEqual(IntPtr.Zero, handle);
            Assert.Equal(handle, resolver.ResolveUnmanagedLibrary("GameAssembly.dylib"));
        }

        [Fact]
        public void UnityInitHook_FindInitMethod_FallbackOrder()
        {
            using var log = new BootstrapLog(null);

            var withBoth = BuildDynamicCoreModule(includeSceneManager: true, includeDisplay: true);
            var (m1, asPrefix1) = UnityInitHook.FindInitMethod(withBoth, log);
            Assert.NotNull(m1);
            Assert.Equal("Internal_ActiveSceneChanged", m1!.Name);
            Assert.True(asPrefix1);

            var displayOnly = BuildDynamicCoreModule(includeSceneManager: false, includeDisplay: true);
            var (m2, asPrefix2) = UnityInitHook.FindInitMethod(displayOnly, log);
            Assert.NotNull(m2);
            Assert.Equal("RecreateDisplayList", m2!.Name);
            Assert.False(asPrefix2);

            var neither = BuildDynamicCoreModule(includeSceneManager: false, includeDisplay: false);
            var (m3, asPrefix3) = UnityInitHook.FindInitMethod(neither, log);
            Assert.Null(m3);
            Assert.False(asPrefix3);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NativeAddDelegate(int a, int b);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int NativeTargetAdd(int a, int b)
        {
            var x = a * 2 - a;
            var y = b * 2 - b;
            return x + y;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ManagedHarmonyTarget(int x) => x + 10;

        private static void ManagedHarmonyPostfix(ref int __result) => __result *= 2;

        private sealed class CapturingMethodPatcher : MethodPatcher
        {
            public MethodBase? LastReplacement { get; set; }

            public CapturingMethodPatcher(MethodBase original) : base(original) { }

            public override DynamicMethodDefinition PrepareOriginal() => new(Original);

            public override MethodBase DetourTo(MethodBase replacement)
            {
                LastReplacement = replacement;
                return replacement;
            }

            public override DynamicMethodDefinition CopyOriginal() => new(Original);
        }

        private sealed class Net8TestRuntimePlatform : IDetourRuntimePlatform
        {
            public MethodBase GetIdentifiable(MethodBase method) => method;
            public IntPtr GetNativeStart(MethodBase method)
            {
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                return method.MethodHandle.GetFunctionPointer();
            }
            public MethodInfo CreateCopy(MethodBase method) => new DynamicMethodDefinition(method).Generate();
            public bool TryCreateCopy(MethodBase method, out MethodInfo dm)
            {
                dm = CreateCopy(method);
                return true;
            }
            public void Pin(MethodBase method) { }
            public void Unpin(MethodBase method) { }
            public MethodBase GetDetourTarget(MethodBase from, MethodBase to) => to;
            public uint TryMemAllocScratchCloseTo(IntPtr target, out IntPtr ptr, int size) { ptr = IntPtr.Zero; return 0; }
            public bool OnMethodCompiledWillBeCalled => false;
            public event OnMethodCompiledEvent? OnMethodCompiled { add { } remove { } }
        }

        [Fact]
        public unsafe void MonoModDetourProvider_AndHarmonyX_CoexistInSameProcess()
        {
            // Verify default ALC keeps MonoMod.Utils 22.7.31.1 intact (required by HarmonyX 2.10.2 + MonoMod.RuntimeDetour 22.7.31.1).
            Assert.Equal(new Version(22, 7, 31, 1), typeof(PlatformHelper).Assembly.GetName().Version);
            Assert.NotEqual(Platform.Unknown, PlatformHelper.Current);

            var prevDmdType = Environment.GetEnvironmentVariable("MONOMOD_DMD_TYPE");
            if (Environment.Version.Major >= 7)
            {
                // Legacy MonoMod.Utils/RuntimeDetour 22.7.31.1 targets .NET 6 (the IL2CPP game host);
                // on .NET 8+ test hosts, use the public Cecil DMD backend and a minimal runtime platform shim.
                Environment.SetEnvironmentVariable("MONOMOD_DMD_TYPE", "cecil");
                DetourHelper.Runtime = new Net8TestRuntimePlatform();
            }

            var targetMethod = typeof(BootstrapTests).GetMethod(nameof(ManagedHarmonyTarget), BindingFlags.NonPublic | BindingFlags.Static)!;
            var postfixMethod = typeof(BootstrapTests).GetMethod(nameof(ManagedHarmonyPostfix), BindingFlags.NonPublic | BindingFlags.Static)!;
            CapturingMethodPatcher? patcher = null;

            void ResolvePatcher(object? _, PatchManager.PatcherResolverEventArgs args)
            {
                if (args.Original == targetMethod)
                    args.MethodPatcher = patcher = new CapturingMethodPatcher(args.Original);
            }

            PatchManager.ResolvePatcher += ResolvePatcher;
            var harmony = new Harmony("neoumm.coexist.test");
            try
            {
                // 1. HarmonyX 2.10.2 patches a managed method BEFORE MonoModDetourProvider loads MonoMod.Core.
                harmony.Patch(targetMethod, postfix: new HarmonyMethod(postfixMethod));
                Assert.NotNull(patcher?.LastReplacement);
                Assert.Equal(30, (int)patcher!.LastReplacement!.Invoke(null, new object[] { 5 })!);
                harmony.UnpatchSelf();

                // 2. MonoModDetourProvider (MonoMod.Core 1.4.0-prerelease.3 in isolated ALC) native detour lifecycle.
                delegate* unmanaged[Cdecl]<int, int, int> nativePtr = &NativeTargetAdd;
                Assert.Equal(7, nativePtr(3, 4));

                var provider = new MonoModDetourProvider();
                NativeAddDelegate? trampoline = null;
                NativeAddDelegate hook = (a, b) => 1000 + trampoline!(a, b);

                using (var detour = provider.Create((IntPtr)nativePtr, hook))
                {
                    // Trampoline is available before Apply() as well as after Apply().
                    Assert.NotEqual(IntPtr.Zero, detour.OriginalTrampoline);
                    trampoline = detour.GenerateTrampoline<NativeAddDelegate>();
                    Assert.Equal(7, trampoline(3, 4));
                    Assert.Equal(7, nativePtr(3, 4));

                    detour.Apply();
                    Assert.Equal(7, trampoline(3, 4));
                    Assert.Equal(1007, nativePtr(3, 4));
                }

                // Disposed detour restores original native function.
                Assert.Equal(7, nativePtr(3, 4));

                // Verify MonoMod.Core 1.4.0 + MonoMod.Utils 25.1.0 live ONLY in the isolated ALC,
                // while AssemblyLoadContext.Default still holds MonoMod.Utils 22.7.31.1.
                var coreAlc = Assert.Single(AssemblyLoadContext.All, alc => alc.Name == "NeoUMM.MonoModCore");
                Assert.Contains(coreAlc.Assemblies, a => a.GetName().Name == "MonoMod.Core");
                Assert.Contains(coreAlc.Assemblies, a => a.GetName().Name == "MonoMod.Utils" && a.GetName().Version?.Major == 25);
                Assert.DoesNotContain(AssemblyLoadContext.Default.Assemblies, a => a.GetName().Name == "MonoMod.Core");
                Assert.Equal(new Version(22, 7, 31, 1), typeof(PlatformHelper).Assembly.GetName().Version);

                // 3. HarmonyX 2.10.2 STILL patches cleanly AFTER MonoModDetourProvider loaded MonoMod.Core.
                patcher!.LastReplacement = null;
                harmony.Patch(targetMethod, postfix: new HarmonyMethod(postfixMethod));
                Assert.NotNull(patcher.LastReplacement);
                Assert.Equal(30, (int)patcher.LastReplacement!.Invoke(null, new object[] { 5 })!);
            }
            finally
            {
                harmony.UnpatchSelf();
                PatchManager.ResolvePatcher -= ResolvePatcher;
                Environment.SetEnvironmentVariable("MONOMOD_DMD_TYPE", prevDmdType);
            }
        }

        private static bool FreeAndReturnTrue(IntPtr handle)
        {
            NativeLibrary.Free(handle);
            return true;
        }

        private static Assembly BuildDynamicCoreModule(bool includeSceneManager, bool includeDisplay)
        {
            var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(
                new AssemblyName("FakeUnityEngineCore_" + Guid.NewGuid().ToString("N")),
                AssemblyBuilderAccess.Run);
            var modBuilder = asmBuilder.DefineDynamicModule("Main");

            if (includeSceneManager)
            {
                var sm = modBuilder.DefineType("UnityEngine.SceneManagement.SceneManager", TypeAttributes.Public | TypeAttributes.Class);
                var m = sm.DefineMethod("Internal_ActiveSceneChanged", MethodAttributes.Private | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
                m.GetILGenerator().Emit(OpCodes.Ret);
                sm.CreateType();
            }

            if (includeDisplay)
            {
                var d = modBuilder.DefineType("UnityEngine.Display", TypeAttributes.Public | TypeAttributes.Class);
                var m = d.DefineMethod("RecreateDisplayList", MethodAttributes.Private | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
                m.GetILGenerator().Emit(OpCodes.Ret);
                d.CreateType();
            }

            return asmBuilder;
        }

        private string CreateDir(params string[] parts)
        {
            var path = Path.Combine(new[] { _tempRoot }.Concat(parts).ToArray());
            Directory.CreateDirectory(path);
            return path;
        }

        private string CreateFile(params string[] parts)
        {
            var path = Path.Combine(new[] { _tempRoot }.Concat(parts).ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Array.Empty<byte>());
            return path;
        }
    }
}
