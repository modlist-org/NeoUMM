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
        public void BuildTrustedPlatformAssemblies_AddsMissingDllsAndKeepsExisting()
        {
            var runtimeDir = CreateDir("tpa", "dotnet");
            var corlib = CreateFile("tpa", "dotnet", "System.Private.CoreLib.dll");
            CreateFile("tpa", "dotnet", "System.Runtime.dll");
            CreateFile("tpa", "dotnet", "readme.txt");
            var il2cppDir = CreateDir("tpa", "il2cpp");
            var harmony = CreateFile("tpa", "il2cpp", "0Harmony.dll");
            CreateFile("tpa", "il2cpp", "System.Runtime.dll");
            var existingRuntime = Path.Combine(_tempRoot, "elsewhere", "System.Runtime.dll");

            // Doorstop: TPA unset.
            var fromNull = AssemblyResolver.BuildTrustedPlatformAssemblies(null, new[] { runtimeDir, null, Path.Combine(_tempRoot, "missing"), il2cppDir }, out var addedFromNull)
                .Split(Path.PathSeparator);
            Assert.Equal(3, addedFromNull);
            Assert.Contains(corlib, fromNull);
            Assert.Contains(harmony, fromNull);
            Assert.Single(fromNull, p => Path.GetFileName(p) == "System.Runtime.dll");
            Assert.DoesNotContain(fromNull, p => p.EndsWith(".txt"));

            // Existing entries win over directory scans.
            var merged = AssemblyResolver.BuildTrustedPlatformAssemblies(existingRuntime, new[] { runtimeDir }, out var addedMerged)
                .Split(Path.PathSeparator);
            Assert.Equal(1, addedMerged);
            Assert.Equal(new[] { existingRuntime, corlib }, merged);

            AssemblyResolver.BuildTrustedPlatformAssemblies("", Array.Empty<string?>(), out var addedNone);
            Assert.Equal(0, addedNone);
        }

        [Fact]
        public void UnityBaseLibs_ExtractsFlatDllsOnlyAndLivesNextToInterop()
        {
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var name in new[] { "UnityEngine.CoreModule.dll", "../../escape.dll", "sub/UnityEngine.IMGUIModule.dll", "readme.txt" })
                {
                    using var w = new StreamWriter(zip.CreateEntry(name).Open());
                    w.Write(name);
                }
            }

            var dir = Path.Combine(_tempRoot, "libs", "6000.0.68");
            Assert.False(UnityBaseLibs.IsPresent(dir));
            UnityBaseLibs.ExtractTo(ms.ToArray(), dir);

            Assert.True(UnityBaseLibs.IsPresent(dir));
            Assert.Equal(new[] { "UnityEngine.CoreModule.dll", "UnityEngine.IMGUIModule.dll", "escape.dll" },
                Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
            Assert.False(File.Exists(Path.Combine(_tempRoot, "escape.dll")));

            Assert.Equal("6000.0.68", UnityBaseLibs.VersionString(new Version(6000, 0, 68)));
            Assert.Equal("2021.3.0", UnityBaseLibs.VersionString(new Version(2021, 3)));
            var layout = new GameLayout(_tempRoot, "", "", "", null, Path.Combine(_tempRoot, "NeoUMM", "interop"), "");
            Assert.Equal(Path.Combine(_tempRoot, "NeoUMM", "unity-libs", "6000.0.68"), UnityBaseLibs.GetDirectory(layout, new Version(6000, 0, 68)));
        }

        [Fact]
        public void UnityBaseLibs_RemembersVersionsTheSourceDoesNotHave()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            using var http = new System.Net.HttpListener();
            http.Prefixes.Add($"http://127.0.0.1:{port}/");
            http.Start();
            int requests = 0;
            var server = System.Threading.Tasks.Task.Run(() =>
            {
                while (http.IsListening)
                {
                    try
                    {
                        var ctx = http.GetContext();
                        System.Threading.Interlocked.Increment(ref requests);
                        ctx.Response.StatusCode = ctx.Request.Url!.AbsolutePath.Contains("missing") ? 404 : 500;
                        ctx.Response.Close();
                    }
                    catch (Exception)
                    {
                        return;
                    }
                }
            });

            using var log = new BootstrapLog(null);
            var missing = Path.Combine(_tempRoot, "libs", "1.2.3");
            Assert.False(UnityBaseLibs.TryDownload(missing, $"http://127.0.0.1:{port}/missing.zip", log, TimeSpan.FromSeconds(10)));
            Assert.True(File.Exists(UnityBaseLibs.UnavailableMarker(missing)));
            Assert.False(UnityBaseLibs.TryDownload(missing, $"http://127.0.0.1:{port}/missing.zip", log, TimeSpan.FromSeconds(10)));
            Assert.Equal(1, requests);

            // Other failures are transient: no marker, asked again next time.
            var broken = Path.Combine(_tempRoot, "libs", "4.5.6");
            Assert.False(UnityBaseLibs.TryDownload(broken, $"http://127.0.0.1:{port}/broken.zip", log, TimeSpan.FromSeconds(10)));
            Assert.False(File.Exists(UnityBaseLibs.UnavailableMarker(broken)));
            Assert.False(UnityBaseLibs.TryDownload(broken, $"http://127.0.0.1:{port}/broken.zip", log, TimeSpan.FromSeconds(10)));
            Assert.Equal(3, requests);
            Assert.False(Directory.Exists(missing) || Directory.Exists(broken));
            http.Stop();
        }

        [Fact]
        public void UnstripTranslatorPatch_AllocatesValueTypeArraysAsStructArrays()
        {
            // Patching itself needs the .NET 6 game runtime (legacy MonoMod); the transpiler is checked against the real IL.
            var target = typeof(Il2CppInterop.Generator.Utils.UnstripTranslator).GetMethod(nameof(Il2CppInterop.Generator.Utils.UnstripTranslator.TranslateMethod))!;
            var original = PatchProcessor.GetOriginalInstructions(target);
            var il = UnstripTranslatorPatch.Transpiler(original).ToList();
            Assert.True(UnstripTranslatorPatch.Matched);
            Assert.Equal(original.Count + 2, il.Count);
            var helper = typeof(UnstripTranslatorPatch).GetMethod(nameof(UnstripTranslatorPatch.StructArrayType))!;
            int call = il.FindIndex(c => c.Calls(helper));
            Assert.True(call > 2);
            Assert.True(il[call - 2].IsLdarg() && il[call - 1].IsLdloc());
            // The value-type branch now stores an array type and joins the newobj emission instead of returning false.
            Assert.True(il[call + 1].IsStloc());
            Assert.True(il[call + 2].Branches(out var join) && join != null);
            Assert.DoesNotContain(il.Skip(call).Take(3), c => c.opcode == OpCodes.Leave || c.opcode == OpCodes.Leave_S);

            var pass80 = typeof(Il2CppInterop.Generator.Passes.Pass80UnstripMethods).GetMethod(nameof(Il2CppInterop.Generator.Passes.Pass80UnstripMethods.DoPass))!;
            var pass80Original = PatchProcessor.GetOriginalInstructions(pass80);
            var pass80Il = UnstripTranslatorPatch.CtorTranspiler(pass80Original).ToList();
            Assert.True(UnstripTranslatorPatch.CtorsMatched);
            var skip = typeof(UnstripTranslatorPatch).GetMethod(nameof(UnstripTranslatorPatch.SkipConstructor))!;
            int skipCall = pass80Il.FindIndex(c => c.Calls(skip));
            Assert.True(pass80Il[skipCall - 2].IsLdloc() && pass80Il[skipCall - 1].IsLdloc() && pass80Il[skipCall + 1].Branches(out _));
            Assert.DoesNotContain(pass80Il, c => c.opcode == OpCodes.Callvirt && c.operand is MethodInfo m && m.Name == "get_IsConstructor");

            var structArray = UnstripTranslatorPatch.StructArrayType(
                new Il2CppInterop.Generator.Utils.RuntimeAssemblyReferences(new AsmResolver.DotNet.ModuleDefinition("Probe"), null!),
                new AsmResolver.DotNet.ModuleDefinition("Probe2").CorLibTypeFactory.Int32);
            Assert.Equal("Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray`1<System.Int32>", structArray.FullName);
        }

        [Fact]
        public void InteropSpanFixer_PinsStringsAndArraysThroughSystemSpans()
        {
            using var module = Mono.Cecil.ModuleDefinition.CreateModule("SpanProbe", Mono.Cecil.ModuleKind.Dll);
            var il2cppCorlib = new Mono.Cecil.AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(il2cppCorlib);
            Mono.Cecil.GenericInstanceType Il2CppSpan(string name, Mono.Cecil.TypeReference element)
            {
                var open = new Mono.Cecil.TypeReference("Il2CppSystem", name, module, il2cppCorlib);
                open.GenericParameters.Add(new Mono.Cecil.GenericParameter("T", open));
                var span = new Mono.Cecil.GenericInstanceType(open);
                span.GenericArguments.Add(element);
                return span;
            }
            var type = new Mono.Cecil.TypeDefinition("Probe", "Spans", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);

            // As Il2CppInterop unstrips `fixed (char* p = s.AsSpan())`: returns p[0] * 1000 + length.
            var chars = Il2CppSpan("ReadOnlySpan`1", module.TypeSystem.Char);
            var inAttr = new Mono.Cecil.TypeReference("Il2CppSystem.Runtime.InteropServices", "InAttribute", module, il2cppCorlib);
            var asSpan = new Mono.Cecil.MethodReference("AsSpan", chars, new Mono.Cecil.TypeReference("Il2CppSystem", "MemoryExtensions", module, il2cppCorlib));
            asSpan.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.String));
            var pin = new Mono.Cecil.MethodReference("GetPinnableReference",
                new Mono.Cecil.RequiredModifierType(inAttr, new Mono.Cecil.ByReferenceType(chars.ElementType.GenericParameters[0])), chars) { HasThis = true };
            var length = new Mono.Cecil.MethodReference("get_Length", module.TypeSystem.Int32, chars) { HasThis = true };
            var str = new Mono.Cecil.MethodDefinition("First", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Int32);
            str.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.String));
            str.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(chars));
            str.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(new Mono.Cecil.PinnedType(new Mono.Cecil.ByReferenceType(module.TypeSystem.Char))));
            var il = str.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, asSpan);
            il.Emit(Mono.Cecil.Cil.OpCodes.Stloc_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, str.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, pin);
            il.Emit(Mono.Cecil.Cil.OpCodes.Stloc_1);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloc_1);
            il.Emit(Mono.Cecil.Cil.OpCodes.Conv_U);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldind_U2);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4, 1000);
            il.Emit(Mono.Cecil.Cil.OpCodes.Mul);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, str.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, length);
            il.Emit(Mono.Cecil.Cil.OpCodes.Add);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(str);

            // `new Span<int>(il2cppArray).Length`, initialised through the local's address.
            var ints = Il2CppSpan("Span`1", module.TypeSystem.Int32);
            var arrayParam = new Mono.Cecil.GenericInstanceType(module.ImportReference(typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<>)));
            arrayParam.GenericArguments.Add(ints.ElementType.GenericParameters[0]);
            var ctor = new Mono.Cecil.MethodReference(".ctor", module.TypeSystem.Void, ints) { HasThis = true };
            ctor.Parameters.Add(new Mono.Cecil.ParameterDefinition(arrayParam));
            var intsLength = new Mono.Cecil.MethodReference("get_Length", module.TypeSystem.Int32, ints) { HasThis = true };
            var arr = new Mono.Cecil.MethodDefinition("Count", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Int32);
            arr.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.ImportReference(typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<int>))));
            arr.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(ints));
            il = arr.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, arr.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, ctor);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, arr.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, intsLength);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(arr);

            // A span member the fixer doesn't know: the method is left as generated.
            var unknown = new Mono.Cecil.MethodDefinition("Unknown", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Void);
            unknown.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.String));
            unknown.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(chars));
            il = unknown.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, asSpan);
            il.Emit(Mono.Cecil.Cil.OpCodes.Stloc_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, unknown.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, new Mono.Cecil.MethodReference("ToArray", module.TypeSystem.Object, chars) { HasThis = true });
            il.Emit(Mono.Cecil.Cil.OpCodes.Pop);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(unknown);

            Assert.Equal((2, 1, 3), InteropSpanFixer.FixModule(module));
            Assert.True(str.Body.InitLocals && arr.Body.InitLocals && unknown.Body.InitLocals);
            Assert.Equal("Il2CppSystem.ReadOnlySpan`1<System.Char>", unknown.Body.Variables[0].VariableType.FullName);

            var image = new MemoryStream();
            module.Write(image);
            image.Position = 0;
            var probe = new AssemblyLoadContext("span-probe", isCollectible: true).LoadFromStream(image).GetType("Probe.Spans")!;
            Assert.Equal('h' * 1000 + 2, probe.GetMethod("First")!.Invoke(null, new object[] { "hi" }));
            Assert.Equal(0, probe.GetMethod("Count")!.Invoke(null, new object?[] { null }));
        }

        [Fact]
        public void InteropSpanFixer_GivesSpanTakingMethodsSystemSpanOverloadsForArrayCallers()
        {
            using var module = Mono.Cecil.ModuleDefinition.CreateModule("TwinProbe", Mono.Cecil.ModuleKind.Dll);
            var il2cppCorlib = new Mono.Cecil.AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(il2cppCorlib);
            Mono.Cecil.TypeReference Open(string name)
            {
                var open = new Mono.Cecil.TypeReference("Il2CppSystem", name, module, il2cppCorlib);
                open.GenericParameters.Add(new Mono.Cecil.GenericParameter("T", open));
                return open;
            }
            Mono.Cecil.GenericInstanceType Of(Mono.Cecil.TypeReference open, Mono.Cecil.TypeReference element)
            {
                var span = new Mono.Cecil.GenericInstanceType(open);
                span.GenericArguments.Add(element);
                return span;
            }
            var openSpan = Open("Span`1");
            var openReadOnly = Open("ReadOnlySpan`1");
            var ints = Of(openReadOnly, module.TypeSystem.Int32);
            var type = new Mono.Cecil.TypeDefinition("Probe", "Clip", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);

            // As AudioClip.SetData(clip, ReadOnlySpan<float>, offset): pins its span parameter, returns its length.
            var inAttr = new Mono.Cecil.TypeReference("Il2CppSystem.Runtime.InteropServices", "InAttribute", module, il2cppCorlib);
            var pin = new Mono.Cecil.MethodReference("GetPinnableReference",
                new Mono.Cecil.RequiredModifierType(inAttr, new Mono.Cecil.ByReferenceType(openReadOnly.GenericParameters[0])), ints) { HasThis = true };
            var length = new Mono.Cecil.MethodReference("get_Length", module.TypeSystem.Int32, ints) { HasThis = true };
            var leaf = new Mono.Cecil.MethodDefinition("SetData", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Int32);
            leaf.Parameters.Add(new Mono.Cecil.ParameterDefinition("data", Mono.Cecil.ParameterAttributes.None, ints));
            leaf.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(ints));
            var il = leaf.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Stloc_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, leaf.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, pin);
            il.Emit(Mono.Cecil.Cil.OpCodes.Pop);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarga_S, leaf.Parameters[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, length);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(leaf);

            // As AudioClip.SetData(float[], offset): SetData(array.AsSpan()), through Span's implicit conversion.
            var arrayOfT = new Mono.Cecil.GenericInstanceType(module.ImportReference(typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<>)));
            var asSpanOpen = new Mono.Cecil.MethodReference("AsSpan", module.TypeSystem.Void, new Mono.Cecil.TypeReference("Il2CppSystem", "MemoryExtensions", module, il2cppCorlib));
            var t = new Mono.Cecil.GenericParameter("T", asSpanOpen);
            asSpanOpen.GenericParameters.Add(t);
            asSpanOpen.ReturnType = Of(openSpan, t);
            arrayOfT.GenericArguments.Add(t);
            asSpanOpen.Parameters.Add(new Mono.Cecil.ParameterDefinition(arrayOfT));
            var asSpan = new Mono.Cecil.GenericInstanceMethod(asSpanOpen);
            asSpan.GenericArguments.Add(module.TypeSystem.Int32);
            var intSpan = Of(openSpan, module.TypeSystem.Int32);
            var toReadOnly = new Mono.Cecil.MethodReference("op_Implicit", Of(openReadOnly, openSpan.GenericParameters[0]), intSpan);
            toReadOnly.Parameters.Add(new Mono.Cecil.ParameterDefinition(Of(openSpan, openSpan.GenericParameters[0])));
            var caller = new Mono.Cecil.MethodDefinition("SetArray", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Int32);
            caller.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.ImportReference(typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<int>))));
            il = caller.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, asSpan);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, toReadOnly);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, leaf);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(caller);

            // A wrapper of the game's own method passes the span to IL2CPP as an object: no overload.
            var native = new Mono.Cecil.MethodDefinition("LoadImage", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Void);
            native.Parameters.Add(new Mono.Cecil.ParameterDefinition("data", Mono.Cecil.ParameterAttributes.None, ints));
            il = native.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Box, ints);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(typeof(Il2CppInterop.Runtime.IL2CPP).GetMethod("Il2CppObjectBaseToPtrNotNull")));
            il.Emit(Mono.Cecil.Cil.OpCodes.Pop);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(native);

            InteropSpanFixer.FixModule(module);
            Assert.Single(type.Methods, m => m.Name == "LoadImage");
            var twin = type.Methods.Single(m => m.Name == "SetData" && m != leaf);
            Assert.Equal("System.ReadOnlySpan`1<System.Int32>", twin.Parameters[0].ParameterType.FullName);
            Assert.Equal("Il2CppSystem.ReadOnlySpan`1<System.Int32>", leaf.Parameters[0].ParameterType.FullName);
            Assert.Contains(caller.Body.Instructions, i => i.Operand == twin);
            Assert.DoesNotContain(caller.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference m && m.DeclaringType.Namespace == "Il2CppSystem");

            var image = new MemoryStream();
            module.Write(image);
            image.Position = 0;
            var probe = new AssemblyLoadContext("twin-probe", isCollectible: true).LoadFromStream(image).GetType("Probe.Clip")!;
            Assert.Equal(0, probe.GetMethod("SetArray")!.Invoke(null, new object?[] { null }));
        }

        [Fact]
        public void InteropSpanFixer_RestoresStrippedRectOffsetConstructor()
        {
            using var module = Mono.Cecil.ModuleDefinition.CreateModule("RectOffsetProbe", Mono.Cecil.ModuleKind.Dll);
            var type = new Mono.Cecil.TypeDefinition("UnityEngine", "RectOffset", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, module.TypeSystem.Object);
            module.Types.Add(type);
            var objectCtor = module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes));
            var ctor = new Mono.Cecil.MethodDefinition(".ctor", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.HideBySig | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            var il = ctor.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, objectCtor);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(ctor);
            foreach (var name in new[] { "left", "right", "top", "bottom" })
            {
                var field = new Mono.Cecil.FieldDefinition(name, Mono.Cecil.FieldAttributes.Public, module.TypeSystem.Int32);
                type.Fields.Add(field);
                var setter = new Mono.Cecil.MethodDefinition("set_" + name, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.SpecialName, module.TypeSystem.Void);
                setter.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.Int32));
                il = setter.Body.GetILProcessor();
                il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
                il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_1);
                il.Emit(Mono.Cecil.Cil.OpCodes.Stfld, field);
                il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
                type.Methods.Add(setter);
            }

            Assert.Equal(1, InteropSpanFixer.RestoreConstructors(module));
            Assert.Equal(0, InteropSpanFixer.RestoreConstructors(module));

            var image = new MemoryStream();
            module.Write(image);
            image.Position = 0;
            var probe = new AssemblyLoadContext("rectoffset-probe", isCollectible: true).LoadFromStream(image).GetType("UnityEngine.RectOffset")!;
            var value = Activator.CreateInstance(probe, 1, 2, 3, 4)!;
            Assert.Equal(new object[] { 1, 2, 3, 4 }, new[] { "left", "right", "top", "bottom" }.Select(n => probe.GetField(n)!.GetValue(value)).ToArray());
        }

        [Fact]
        public void InteropSpanFixer_UnmarshalsReturnedArraysInManagedCode()
        {
            using var module = Mono.Cecil.ModuleDefinition.CreateModule("ArrayProbe", Mono.Cecil.ModuleKind.Dll);
            var valueType = module.ImportReference(typeof(ValueType));
            var wrapper = new Mono.Cecil.TypeDefinition("UnityEngine.Bindings", "BlittableArrayWrapper",
                Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Sealed | Mono.Cecil.TypeAttributes.SequentialLayout, valueType);
            wrapper.Fields.Add(new Mono.Cecil.FieldDefinition("data", Mono.Cecil.FieldAttributes.Public, module.TypeSystem.IntPtr));
            wrapper.Fields.Add(new Mono.Cecil.FieldDefinition("size", Mono.Cecil.FieldAttributes.Public, module.TypeSystem.Int32));
            var flags = new Mono.Cecil.FieldDefinition("updateFlags", Mono.Cecil.FieldAttributes.Public, module.TypeSystem.Int32);
            wrapper.Fields.Add(flags);
            module.Types.Add(wrapper);

            // As generated: an IL2CPP invoke that crashes in-game; here it throws so a missed rewrite fails the test.
            var unmarshal = new Mono.Cecil.MethodDefinition("Unmarshal", Mono.Cecil.MethodAttributes.Public, module.TypeSystem.Void);
            var t = new Mono.Cecil.GenericParameter("T", unmarshal);
            unmarshal.GenericParameters.Add(t);
            var arrayOfT = new Mono.Cecil.GenericInstanceType(module.ImportReference(typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<>)));
            arrayOfT.GenericArguments.Add(t);
            unmarshal.Parameters.Add(new Mono.Cecil.ParameterDefinition(new Mono.Cecil.ByReferenceType(arrayOfT)));
            var il = unmarshal.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Newobj, module.ImportReference(typeof(InvalidOperationException).GetConstructor(Type.EmptyTypes)));
            il.Emit(Mono.Cecil.Cil.OpCodes.Throw);
            wrapper.Methods.Add(unmarshal);

            var type = new Mono.Cecil.TypeDefinition("Probe", "Arrays", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);
            var get = new Mono.Cecil.MethodDefinition("Get", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Object);
            get.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.Int32));
            get.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(wrapper));
            get.Body.Variables.Add(new Mono.Cecil.Cil.VariableDefinition(module.ImportReference(typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>))));
            var call = new Mono.Cecil.GenericInstanceMethod(unmarshal);
            call.GenericArguments.Add(module.TypeSystem.Int32);
            il = get.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, get.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            il.Emit(Mono.Cecil.Cil.OpCodes.Stfld, flags);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, get.Body.Variables[0]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloca_S, get.Body.Variables[1]);
            il.Emit(Mono.Cecil.Cil.OpCodes.Call, call);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldloc_1);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            type.Methods.Add(get);

            Assert.False(get.Body.InitLocals);
            Assert.Equal((1, 0, 1), InteropSpanFixer.FixModule(module));
            Assert.True(get.Body.InitLocals);
            Assert.Equal(nameof(InteropSpans.UnmarshalBlittable), ((Mono.Cecil.MethodReference)get.Body.Instructions[5].Operand).Name);

            var image = new MemoryStream();
            module.Write(image);
            image.Position = 0;
            var probe = new AssemblyLoadContext("array-probe", isCollectible: true).LoadFromStream(image).GetType("Probe.Arrays")!;
            // NoUpdateNeeded keeps the caller's array; DataIsNull clears it. Copying cases need a live IL2CPP domain.
            Assert.Null(probe.GetMethod("Get")!.Invoke(null, new object[] { 0 }));
            Assert.Null(probe.GetMethod("Get")!.Invoke(null, new object[] { 5 }));
        }

        [Fact]
        public void InteropSpanFixer_ConvertsManagedStringsAndBoxesPassedAsIl2CppObjects()
        {
            using var module = Mono.Cecil.ModuleDefinition.CreateModule("BoxProbe", Mono.Cecil.ModuleKind.Dll);
            var il2cppCorlib = new Mono.Cecil.AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(il2cppCorlib);
            var il2cppObject = new Mono.Cecil.TypeReference("Il2CppSystem", "Object", module, il2cppCorlib);
            var il2cppException = new Mono.Cecil.TypeReference("Il2CppSystem", "Exception", module, il2cppCorlib);
            var debug = new Mono.Cecil.TypeReference("UnityEngine", "Debug", module, il2cppCorlib);
            var log = new Mono.Cecil.MethodReference("Log", module.TypeSystem.Void, debug);
            log.Parameters.Add(new Mono.Cecil.ParameterDefinition(il2cppObject));
            var logString = new Mono.Cecil.MethodReference("LogString", module.TypeSystem.Void, debug);
            logString.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.String));
            var exceptionCtor = new Mono.Cecil.MethodReference(".ctor", module.TypeSystem.Void, il2cppException) { HasThis = true };
            exceptionCtor.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.String));
            var type = new Mono.Cecil.TypeDefinition("Probe", "Boxes", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);
            Mono.Cecil.MethodDefinition Method(string name, Mono.Cecil.TypeReference parameter, Action<Mono.Cecil.Cil.ILProcessor> body)
            {
                var method = new Mono.Cecil.MethodDefinition(name, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Void);
                method.Parameters.Add(new Mono.Cecil.ParameterDefinition(parameter));
                body(method.Body.GetILProcessor());
                type.Methods.Add(method);
                return method;
            }
            var literal = Method("Literal", module.TypeSystem.Int32, il => { il.Emit(Mono.Cecil.Cil.OpCodes.Ldstr, "x"); il.Emit(Mono.Cecil.Cil.OpCodes.Call, log); il.Emit(Mono.Cecil.Cil.OpCodes.Ret); });
            var boxed = Method("Boxed", module.TypeSystem.Int32, il => { il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0); il.Emit(Mono.Cecil.Cil.OpCodes.Box, module.TypeSystem.Int32); il.Emit(Mono.Cecil.Cil.OpCodes.Call, log); il.Emit(Mono.Cecil.Cil.OpCodes.Ret); });
            var argument = Method("Argument", module.TypeSystem.String, il => { il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0); il.Emit(Mono.Cecil.Cil.OpCodes.Call, log); il.Emit(Mono.Cecil.Cil.OpCodes.Ret); });
            var thrown = Method("Thrown", module.TypeSystem.Int32, il => { il.Emit(Mono.Cecil.Cil.OpCodes.Ldstr, "m"); il.Emit(Mono.Cecil.Cil.OpCodes.Newobj, exceptionCtor); il.Emit(Mono.Cecil.Cil.OpCodes.Throw); });
            // Left alone: a string parameter, and a value whose producer depends on the branch taken.
            var typed = Method("Typed", module.TypeSystem.Int32, il => { il.Emit(Mono.Cecil.Cil.OpCodes.Ldstr, "x"); il.Emit(Mono.Cecil.Cil.OpCodes.Call, logString); il.Emit(Mono.Cecil.Cil.OpCodes.Ret); });
            var merged = Method("Merged", module.TypeSystem.Int32, il =>
            {
                var other = il.Create(Mono.Cecil.Cil.OpCodes.Ldstr, "b");
                var call = il.Create(Mono.Cecil.Cil.OpCodes.Call, log);
                il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
                il.Emit(Mono.Cecil.Cil.OpCodes.Brtrue, other);
                il.Emit(Mono.Cecil.Cil.OpCodes.Ldstr, "a");
                il.Emit(Mono.Cecil.Cil.OpCodes.Br, call);
                il.Append(other);
                il.Append(call);
                il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            });

            Assert.Equal((4, 0, 0), InteropSpanFixer.FixModule(module));
            string Called(Mono.Cecil.MethodDefinition m, int index) => ((Mono.Cecil.MethodReference)m.Body.Instructions[index].Operand).Name;
            Assert.Equal(nameof(InteropSpans.StringToIl2Cpp), Called(literal, 1));
            Assert.Equal("Log", Called(literal, 2));
            var box = (Mono.Cecil.GenericInstanceMethod)boxed.Body.Instructions[1].Operand;
            Assert.Equal(nameof(InteropSpans.BoxToIl2Cpp), box.Name);
            Assert.Equal(new[] { "System.Int32", "Il2CppSystem.Object" }, box.GenericArguments.Select(a => a.FullName));
            Assert.Equal(nameof(InteropSpans.StringToIl2Cpp), Called(argument, 1));
            Assert.Equal(nameof(InteropSpans.Il2CppThrowable), Called(thrown, 2));
            Assert.Equal(Mono.Cecil.Cil.OpCodes.Throw, thrown.Body.Instructions[3].OpCode);
            Assert.Equal(3, typed.Body.Instructions.Count);
            Assert.Equal(7, merged.Body.Instructions.Count);
        }

        [Fact]
        public void EnsureTrustedPlatformAssemblies_PublishesToAppContextForCecil()
        {
            var dll = CreateFile("tpa-ensure", $"NeoUMM.TpaProbe.{Guid.NewGuid():N}.dll");

            Assert.Equal(1, AssemblyResolver.EnsureTrustedPlatformAssemblies(new[] { Path.GetDirectoryName(dll) }));
            // Cecil reads AppDomain.CurrentDomain.GetData("TRUSTED_PLATFORM_ASSEMBLIES").
            var tpa = (string)AppDomain.CurrentDomain.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
            Assert.Contains(dll, tpa.Split(Path.PathSeparator));
            Assert.Contains(typeof(object).Assembly.Location, tpa.Split(Path.PathSeparator));
            Assert.Equal(0, AssemblyResolver.EnsureTrustedPlatformAssemblies(new[] { Path.GetDirectoryName(dll) }));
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

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int NativeTargetSub(int a, int b)
        {
            var x = a * 2 - a;
            var y = b * 2 - b;
            return x - y;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int NativeTargetMul(int a, int b)
        {
            var x = a * 2 - a;
            var y = b * 2 - b;
            return x * y;
        }

        // Il2CppInterop's Hook<T>.ApplyHook does this: it keeps the trampoline delegate and drops the IDetour.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference ApplyAndDrop(MonoModDetourProvider provider, IntPtr target, NativeAddDelegate hook, out NativeAddDelegate original)
        {
            var detour = provider.Create(target, hook);
            original = detour.GenerateTrampoline<NativeAddDelegate>();
            detour.Apply();
            return new WeakReference(detour);
        }

        [Fact]
        public unsafe void MonoModDetourProvider_KeepsTrampolineOfDroppedDetourAcrossGc()
        {
            delegate* unmanaged[Cdecl]<int, int, int> sub = &NativeTargetSub;
            delegate* unmanaged[Cdecl]<int, int, int> mul = &NativeTargetMul;
            // Compile both first so the detours patch their code rather than a precode stub.
            Assert.Equal(1, sub(3, 2));
            Assert.Equal(6, mul(3, 2));
            var provider = new MonoModDetourProvider();

            NativeAddDelegate? subOriginal = null;
            NativeAddDelegate subHook = (a, b) => 1000 + subOriginal!(a, b);
            var dropped = ApplyAndDrop(provider, (IntPtr)sub, subHook, out var subTrampoline);
            subOriginal = subTrampoline;
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            // A later detour must not be handed the dropped one's trampoline memory.
            NativeAddDelegate? mulOriginal = null;
            NativeAddDelegate mulHook = (a, b) => 2000 + mulOriginal!(a, b);
            using (var mulDetour = provider.Create((IntPtr)mul, mulHook))
            {
                mulOriginal = mulDetour.GenerateTrampoline<NativeAddDelegate>();
                mulDetour.Apply();
                try
                {
                    Assert.True(dropped.IsAlive);
                    Assert.Equal(1001, sub(3, 2));
                    Assert.Equal(2006, mul(3, 2));
                }
                finally
                {
                    (dropped.Target as IDisposable)?.Dispose();
                }
            }
            Assert.Equal(1, sub(3, 2));
            Assert.Equal(6, mul(3, 2));
            GC.KeepAlive(subHook);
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
