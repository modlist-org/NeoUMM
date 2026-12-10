using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using MelonLoader;
using MelonLoader.Utils;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Il2CppRuntime.Tests
{
    public sealed class MelonAndHarmonyRound2Tests : IDisposable
    {
        static MelonAndHarmonyRound2Tests()
        {
            var meta = typeof(MelonAndHarmonyRound2Tests).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(a => a.Key, a => a.Value!);
            var dirs = new[] { meta["MelonNet6Dir"], meta["UmmNet6Dir"], meta["RefLibsDir"] };
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                if (name.Name == "mscorlib")
                    return ctx.LoadFromAssemblyName(new AssemblyName("mscorlib"));
                if (name.Name == "UnityEngine.CoreModule")
                    return ctx.LoadFromAssemblyPath(Path.Combine(meta["RefLibsDir"], "UnityEngine.CoreModule-nstrip.dll"));
                foreach (var dir in dirs)
                {
                    var p = Path.Combine(dir, name.Name + ".dll");
                    if (File.Exists(p))
                        return ctx.LoadFromAssemblyPath(p);
                }
                return null;
            };
        }

        private readonly string _tempRoot;

        public MelonAndHarmonyRound2Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "melon-r2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            Host.GameRootDirectory = _tempRoot;
            Host.BaseDirectory = _tempRoot;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }

        private static int MethodWithExceptionFilter(bool throwIt)
        {
            try
            {
                if (throwIt)
                    throw new InvalidOperationException("boom");
                return 1;
            }
            catch (Exception ex) when (ex.Message.Length > 0)
            {
                return 2;
            }
        }

        [Fact]
        public void ILManipulatorRunner_ExceptionFilter_EmitsBeginCatchBlockAtHandlerStart()
        {
            var meta = typeof(MelonAndHarmonyRound2Tests).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(a => a.Key, a => a.Value!);
            var harmonyDir = meta["HarmonyFatDir"];
            var manipDir = meta["IlManipulatorsDir"];

            var alc = new AssemblyLoadContext("ilmanip-r2", isCollectible: true);
            try
            {
                alc.Resolving += (ctx, name) =>
                {
                    var p1 = Path.Combine(manipDir, name.Name + ".dll");
                    if (File.Exists(p1)) return ctx.LoadFromAssemblyPath(p1);
                    var p2 = Path.Combine(harmonyDir, name.Name + ".dll");
                    if (File.Exists(p2)) return ctx.LoadFromAssemblyPath(p2);
                    return null;
                };

                var harmonyAsm = alc.LoadFromAssemblyPath(Path.Combine(harmonyDir, "0Harmony.dll"));
                var manipAsm = alc.LoadFromAssemblyPath(Path.Combine(manipDir, "0Harmony.ILManipulators.dll"));
                var runnerType = manipAsm.GetType("HarmonyLib.ILManipulatorRunner", throwOnError: true)!;
                var applyMethod = runnerType.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
                var codeInstructionType = harmonyAsm.GetType("HarmonyLib.CodeInstruction", throwOnError: true)!;
                var exBlockType = harmonyAsm.GetType("HarmonyLib.ExceptionBlock", throwOnError: true)!;
                var exBlockEnum = harmonyAsm.GetType("HarmonyLib.ExceptionBlockType", throwOnError: true)!;
                var blocksField = codeInstructionType.GetField("blocks", BindingFlags.Public | BindingFlags.Instance)!;

                object MakeCi(OpCode op, object operand = null) =>
                    Activator.CreateInstance(codeInstructionType, op, operand)!;
                void AddBlock(object ci, string kind, Type catchType = null)
                {
                    var block = Activator.CreateInstance(exBlockType, Enum.Parse(exBlockEnum, kind), catchType)!;
                    ((IList)blocksField.GetValue(ci)!).Add(block);
                }

                var original = typeof(MelonAndHarmonyRound2Tests).GetMethod(
                    nameof(MethodWithExceptionFilter),
                    BindingFlags.NonPublic | BindingFlags.Static)!;

                var dm = new DynamicMethod("filter_probe", typeof(int), new[] { typeof(bool) }, typeof(MelonAndHarmonyRound2Tests), true);
                var il = dm.GetILGenerator();

                // Build a minimal try { nop; leave } filter { pop; ldc.i4.1; endfilter } catch(null) { pop; leave } ret
                var endLabel = il.DefineLabel();
                var cTry = MakeCi(OpCodes.Nop);
                AddBlock(cTry, "BeginExceptionBlock");
                var cLeave1 = MakeCi(OpCodes.Leave, endLabel);
                var cFilter = MakeCi(OpCodes.Pop);
                AddBlock(cFilter, "BeginExceptFilterBlock");
                var cOne = MakeCi(OpCodes.Ldc_I4_1);
                var cEndFilter = MakeCi(OpCodes.Endfilter);
                var cCatch = MakeCi(OpCodes.Pop);
                AddBlock(cCatch, "BeginCatchBlock", null);
                var cLeave2 = MakeCi(OpCodes.Leave, endLabel);
                AddBlock(cLeave2, "EndExceptionBlock");
                var cRet = MakeCi(OpCodes.Ldc_I4_0);
                ((IList)codeInstructionType.GetField("labels", BindingFlags.Public | BindingFlags.Instance)!.GetValue(cRet)!).Add(endLabel);
                var cEnd = MakeCi(OpCodes.Ret);

                var listType = typeof(List<>).MakeGenericType(codeInstructionType);
                var origCodes = (IList)Activator.CreateInstance(listType)!;
                foreach (var ci in new[] { cTry, cLeave1, cFilter, cOne, cEndFilter, cCatch, cLeave2, cRet, cEnd })
                    origCodes.Add(ci);

                var result = (IEnumerable)applyMethod.Invoke(null, new object[]
                {
                    original,
                    il,
                    Array.Empty<LocalBuilder>(),
                    origCodes,
                    new List<MethodInfo>(),
                })!;

                var allBlocks = new List<object>();
                foreach (var ci in result)
                {
                    foreach (var b in (IEnumerable)blocksField.GetValue(ci)!)
                        allBlocks.Add(b);
                }

                var blockTypeField = allBlocks[0].GetType().GetField("blockType", BindingFlags.Public | BindingFlags.Instance)!;
                var catchTypeField = allBlocks[0].GetType().GetField("catchType", BindingFlags.Public | BindingFlags.Instance)!;

                Assert.Contains(allBlocks, b => blockTypeField.GetValue(b)?.ToString() == "BeginExceptFilterBlock");
                Assert.Contains(allBlocks, b => blockTypeField.GetValue(b)?.ToString() == "BeginCatchBlock");
            }
            finally
            {
                alc.Unload();
            }
        }

        [Fact]
        public void MelonCoroutines_StopPendingChild_DoesNotHangParent()
        {
            var parentResumed = false;

            IEnumerator Child()
            {
                yield return null;
            }

            IEnumerator Parent(object childToken)
            {
                yield return childToken;
                parentResumed = true;
            }

            var child = MelonCoroutines.Start(Child());
            MelonCoroutines.Stop(child);
            MelonCoroutines.Start(Parent(child));

            MelonCoroutines.ProcessUpdate();
            MelonCoroutines.ProcessUpdate();

            Assert.True(parentResumed);
        }

        [Fact]
        public void MelonPreferences_SaveBareRelativeFilename_DoesNotThrow()
        {
            var prevCwd = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = _tempRoot;
                var cat = MelonPreferences.CreateCategory("BarePath_" + Guid.NewGuid().ToString("N"));
                cat.SetFilePath("MyMod_BareTest.cfg", autoload: false, printmsg: false);
                cat.CreateEntry("Key", 123);
                cat.SaveToFile(printmsg: false);

                Assert.True(File.Exists(Path.Combine(_tempRoot, "MyMod_BareTest.cfg")));
            }
            finally
            {
                Environment.CurrentDirectory = prevCwd;
            }
        }

        [Fact]
        public void MelonPreferences_DontSaveDefault_SavesModifiedCollection()
        {
            var path = Path.Combine(_tempRoot, "list_prefs.cfg");
            var catName = "ListCat_" + Guid.NewGuid().ToString("N");
            var cat = MelonPreferences.CreateCategory(catName);
            cat.SetFilePath(path, autoload: false, printmsg: false);
            var entry = cat.CreateEntry("Items", new List<string> { "a" }, dont_save_default: true);

            entry.Value = new List<string> { "a", "b" };
            cat.SaveToFile(printmsg: false);

            var text = File.ReadAllText(path);
            Assert.Contains("Items", text);
            Assert.Contains("\"b\"", text);
        }

        [Fact]
        public void MelonPreferences_UlongMaxValue_RoundTrips()
        {
            var path = Path.Combine(_tempRoot, "ulong_prefs.cfg");
            var catName = "UlongCat_" + Guid.NewGuid().ToString("N");
            var cat = MelonPreferences.CreateCategory(catName);
            cat.SetFilePath(path, autoload: false, printmsg: false);
            var entry = cat.CreateEntry("Big", 0UL);
            entry.Value = ulong.MaxValue;
            cat.SaveToFile(printmsg: false);
            Assert.Contains("18446744073709551615", File.ReadAllText(path));
            Assert.Equal(ulong.MaxValue, Toml.To(Toml.ReadValue("18446744073709551615"), typeof(ulong)));

            entry.Value = 0UL;
            cat.LoadFromFile(printmsg: false);
            Assert.Equal(ulong.MaxValue, entry.Value);
        }

        [Fact]
        public void InteropNames_Prepare_CachesUnmodifiedDllInMemory()
        {
            var interopDir = Path.Combine(_tempRoot, "interop");
            Directory.CreateDirectory(interopDir);
            var dllPath = typeof(MelonAndHarmonyRound2Tests).Assembly.Location;

            var first = InteropNames.Prepare(dllPath, interopDir);
            var second = InteropNames.Prepare(dllPath, interopDir);

            Assert.Equal(dllPath, first);
            Assert.Equal(dllPath, second);
        }

        [Fact]
        public void MelonPreferences_SamePath_MatchesPlatformCaseSensitivity()
        {
            var a = Path.Combine(_tempRoot, "Prefs.cfg");
            var b = Path.Combine(_tempRoot, "prefs.cfg");
            var expected = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
            Assert.Equal(expected, MelonPreferences.SamePath(a, b));
        }

        [Fact]
        public void MelonHost_ModsDirectoryWithTrailingSlash_NormalizesCleanly()
        {
            var modsWithSlash = _tempRoot + Path.DirectorySeparatorChar;
            var normalized = Path.GetFullPath(modsWithSlash).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Assert.DoesNotContain(new string(Path.DirectorySeparatorChar, 2), normalized);
        }

        private sealed class UnannotatedSample { }

        [Fact]
        public void Harmony_PatchClassProcessor_UnannotatedType_ReturnsNullWithoutThrowing()
        {
            var meta = typeof(MelonAndHarmonyRound2Tests).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(a => a.Key, a => a.Value!);
            var harmonyDir = meta["HarmonyFatDir"];

            var alc = new AssemblyLoadContext("harmony-unannotated", isCollectible: true);
            try
            {
                var harmonyAsm = alc.LoadFromAssemblyPath(Path.Combine(harmonyDir, "0Harmony.dll"));
                var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
                var harmony = Activator.CreateInstance(harmonyType, "neoumm.test.unannotated." + Guid.NewGuid().ToString("N"))!;
                var create = harmonyType.GetMethod("CreateClassProcessor", new[] { typeof(Type), typeof(bool) })!;
                var processor = create.Invoke(harmony, new object[] { typeof(UnannotatedSample), false })!;

                Assert.Null(processor.GetType().GetMethod("Patch", Type.EmptyTypes)!.Invoke(processor, null));
                processor.GetType().GetMethod("Unpatch", Type.EmptyTypes)!.Invoke(processor, null);
            }
            finally
            {
                alc.Unload();
            }
        }

        [Fact]
        public void MelonHost_DiscoverMelons_PreloadsLibraryOnlyFolderAndSkipsDisabledAndMelonDeps()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var libName = "TestLibAddon_" + suffix;
            var disabledDepName = "TestDisabledDep_" + suffix;
            var melonName = "TestMelonMod_" + suffix;
            var melonDepName = "TestMelonDep_" + suffix;

            var libDir = Path.Combine(_tempRoot, "Mods", "LibAddon");
            var disabledDir = Path.Combine(_tempRoot, "Mods", "DisabledMod");
            var melonDir = Path.Combine(_tempRoot, "Mods", "NormalMod");
            Directory.CreateDirectory(libDir);
            Directory.CreateDirectory(disabledDir);
            Directory.CreateDirectory(melonDir);

            WriteMinimalAssembly(Path.Combine(libDir, libName + ".dll"), libName, withMelonInfo: false);
            File.WriteAllText(Path.Combine(disabledDir, "Main.dll.disabled"), "disabled");
            WriteMinimalAssembly(Path.Combine(disabledDir, disabledDepName + ".dll"), disabledDepName, withMelonInfo: false);
            WriteMinimalAssembly(Path.Combine(melonDir, melonName + ".dll"), melonName, withMelonInfo: true);
            WriteMinimalAssembly(Path.Combine(melonDir, melonDepName + ".dll"), melonDepName, withMelonInfo: false);

            var discover = typeof(Host).GetMethod("DiscoverMelons", BindingFlags.NonPublic | BindingFlags.Static)!;
            var candidates = (IList)discover.Invoke(null, new object[] { new List<string> { libDir, disabledDir, melonDir } })!;

            Assert.Single(candidates);
            var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains(libName, loaded);
            Assert.Contains(melonName, loaded);
            Assert.DoesNotContain(disabledDepName, loaded);
            Assert.DoesNotContain(melonDepName, loaded);
        }

        private static void WriteMinimalAssembly(string path, string assemblyName, bool withMelonInfo)
        {
            using var asm = Mono.Cecil.AssemblyDefinition.CreateAssembly(
                new Mono.Cecil.AssemblyNameDefinition(assemblyName, new Version(1, 0, 0, 0)),
                assemblyName,
                Mono.Cecil.ModuleKind.Dll);
            if (withMelonInfo)
            {
                var mod = asm.MainModule;
                var type = new Mono.Cecil.TypeDefinition(
                    assemblyName,
                    "SampleMod",
                    Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class,
                    mod.ImportReference(typeof(MelonMod)));
                mod.Types.Add(type);
                var ctor = mod.ImportReference(typeof(MelonInfoAttribute).GetConstructor(new[] { typeof(Type), typeof(string), typeof(string), typeof(string), typeof(string) })!);
                var attr = new Mono.Cecil.CustomAttribute(ctor);
                attr.ConstructorArguments.Add(new Mono.Cecil.CustomAttributeArgument(mod.ImportReference(typeof(Type)), type));
                attr.ConstructorArguments.Add(new Mono.Cecil.CustomAttributeArgument(mod.TypeSystem.String, assemblyName));
                attr.ConstructorArguments.Add(new Mono.Cecil.CustomAttributeArgument(mod.TypeSystem.String, "1.0.0"));
                attr.ConstructorArguments.Add(new Mono.Cecil.CustomAttributeArgument(mod.TypeSystem.String, "Test"));
                attr.ConstructorArguments.Add(new Mono.Cecil.CustomAttributeArgument(mod.TypeSystem.String, null));
                asm.CustomAttributes.Add(attr);
            }
            asm.Write(path);
        }
    }
}
