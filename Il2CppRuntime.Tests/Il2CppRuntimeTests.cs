using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using MelonLoader;
using Xunit;
using DnFieldAttributes = dnlib.DotNet.FieldAttributes;
using DnMethodAttributes = dnlib.DotNet.MethodAttributes;
using DnMethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using DnPropertyAttributes = dnlib.DotNet.PropertyAttributes;
using DnTypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Il2CppRuntime.Tests
{
    public class MelonCoroutinesTests
    {
        [Fact]
        public void AdvancesNestedEnumeratorsAcrossFrames()
        {
            var events = new List<string>();

            IEnumerator Inner()
            {
                events.Add("inner-1");
                yield return null;
                events.Add("inner-2");
            }

            IEnumerator Outer()
            {
                events.Add("outer-1");
                yield return Inner();
                events.Add("outer-2");
                yield return null;
                events.Add("outer-3");
            }

            MelonCoroutines.Start(Outer());
            Assert.Empty(events);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "outer-1", "inner-1" }, events);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "outer-1", "inner-1", "inner-2", "outer-2" }, events);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "outer-1", "inner-1", "inner-2", "outer-2", "outer-3" }, events);

            // Extra frames do not re-run finished coroutine.
            MelonCoroutines.ProcessUpdate();
            Assert.Equal(5, events.Count);
        }

        [Fact]
        public void StopWorksByTokenAndByEnumeratorBothPendingAndActive()
        {
            var ticks = new List<string>();

            IEnumerator Loop(string tag)
            {
                for (var i = 0; i < 10; i++)
                {
                    ticks.Add($"{tag}-{i}");
                    yield return null;
                }
            }

            // Pending stop by token
            var pendingByToken = MelonCoroutines.Start(Loop("pt"));
            MelonCoroutines.Stop(pendingByToken);

            // Pending stop by root enumerator
            var pendingEnum = Loop("pe");
            MelonCoroutines.Start(pendingEnum);
            MelonCoroutines.Stop(pendingEnum);

            // Active stop by token and by root enumerator
            var activeToken = MelonCoroutines.Start(Loop("at"));
            var activeEnum = Loop("ae");
            MelonCoroutines.Start(activeEnum);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "at-0", "ae-0" }, ticks);

            MelonCoroutines.Stop(activeToken);
            MelonCoroutines.Stop(activeEnum);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "at-0", "ae-0" }, ticks);
        }

        [Fact]
        public void YieldingChildTokenWaitsUntilChildCompletes()
        {
            var log = new List<string>();

            IEnumerator Child()
            {
                log.Add("child-1");
                yield return null;
                log.Add("child-2");
            }

            IEnumerator Parent()
            {
                log.Add("parent-start");
                yield return MelonCoroutines.Start(Child());
                log.Add("parent-after");
            }

            MelonCoroutines.Start(Parent());

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "parent-start" }, log);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "parent-start", "child-1" }, log);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "parent-start", "child-1", "child-2" }, log);

            MelonCoroutines.ProcessUpdate();
            Assert.Equal(new[] { "parent-start", "child-1", "child-2", "parent-after" }, log);
        }

        [Fact]
        public void ExceptionInOneCoroutineDoesNotStopSiblings()
        {
            var healthy = new List<int>();

            IEnumerator Broken()
            {
                yield return null;
                throw new InvalidOperationException("coro boom");
            }

            IEnumerator Healthy()
            {
                healthy.Add(1);
                yield return null;
                healthy.Add(2);
                yield return null;
                healthy.Add(3);
            }

            MelonCoroutines.Start(Broken());
            MelonCoroutines.Start(Healthy());

            MelonCoroutines.ProcessUpdate();
            MelonCoroutines.ProcessUpdate();
            MelonCoroutines.ProcessUpdate();

            Assert.Equal(new[] { 1, 2, 3 }, healthy);
        }

        [Fact]
        public void WaitUntilWaitWhileFixedUpdateAndEndOfFramePollCorrectlyInIsolatedAlc()
        {
            var melonDll = Path.Combine(TestPaths.Get("MelonNet6Dir"), "MelonLoader.dll");
            Assert.True(File.Exists(melonDll), $"Missing {melonDll}");

            var alc = new MockUnityCoreAlc(melonDll);
            try
            {
                var melonAsm = alc.LoadFromAssemblyPath(melonDll);
                var corosType = melonAsm.GetType("MelonLoader.MelonCoroutines", throwOnError: true);
                var start = corosType.GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
                var processUpdate = corosType.GetMethod("ProcessUpdate", BindingFlags.NonPublic | BindingFlags.Static);
                var processFixed = corosType.GetMethod("ProcessFixedUpdate", BindingFlags.NonPublic | BindingFlags.Static);
                var processEof = corosType.GetMethod("ProcessEndOfFrame", BindingFlags.NonPublic | BindingFlags.Static);

                var waitUntilObj = alc.Create("UnityEngine.WaitUntil");
                var waitWhileObj = alc.Create("UnityEngine.WaitWhile");
                var waitFixedObj = alc.Create("UnityEngine.WaitForFixedUpdate");
                var waitEofObj = alc.Create("UnityEngine.WaitForEndOfFrame");

                var stages = new List<string>();
                IEnumerator Routine()
                {
                    stages.Add("start");
                    yield return waitUntilObj;
                    stages.Add("after-until");
                    yield return waitWhileObj;
                    stages.Add("after-while");
                    yield return waitFixedObj;
                    stages.Add("after-fixed");
                    yield return waitEofObj;
                    stages.Add("after-eof");
                }

                start.Invoke(null, new object[] { Routine() });

                // Frame 1: runs to WaitUntil (keepWaiting == true)
                alc.SetKeepWaiting(waitUntilObj, true);
                alc.SetKeepWaiting(waitWhileObj, true);
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start" }, stages);

                // Frame 2: WaitUntil still waiting
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start" }, stages);

                // Frame 3: WaitUntil clears -> advances to WaitWhile
                alc.SetKeepWaiting(waitUntilObj, false);
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until" }, stages);

                // Frame 4: WaitWhile still waiting
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until" }, stages);

                // Frame 5: WaitWhile clears -> advances to WaitForFixedUpdate
                alc.SetKeepWaiting(waitWhileObj, false);
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until", "after-while" }, stages);

                // Regular Update must NOT resume WaitForFixedUpdate
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until", "after-while" }, stages);

                // FixedUpdate resumes -> advances to WaitForEndOfFrame
                processFixed.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until", "after-while", "after-fixed" }, stages);

                // Regular Update must NOT resume WaitForEndOfFrame
                processUpdate.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until", "after-while", "after-fixed" }, stages);

                // EndOfFrame resumes and finishes
                processEof.Invoke(null, null);
                Assert.Equal(new[] { "start", "after-until", "after-while", "after-fixed", "after-eof" }, stages);
            }
            finally
            {
                alc.Unload();
            }
        }

        sealed class MockUnityCoreAlc : AssemblyLoadContext
        {
            readonly string _melonDir;
            readonly Assembly _mockUnityCore;

            public MockUnityCoreAlc(string melonDllPath) : base(isCollectible: true)
            {
                _melonDir = Path.GetDirectoryName(melonDllPath);
                using var ms = BuildMockUnityCorePe();
                _mockUnityCore = LoadFromStream(ms);
            }

            public object Create(string fullName)
                => Activator.CreateInstance(_mockUnityCore.GetType(fullName, throwOnError: true));

            public void SetKeepWaiting(object waitObj, bool value)
                => waitObj.GetType().GetField("KeepWaiting").SetValue(waitObj, value);

            protected override Assembly Load(AssemblyName assemblyName)
            {
                if (assemblyName.Name == "UnityEngine.CoreModule")
                    return _mockUnityCore;
                if (assemblyName.Name == "mscorlib")
                    return Default.LoadFromAssemblyName(new AssemblyName("mscorlib"));
                var candidate = Path.Combine(_melonDir, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                    return LoadFromAssemblyPath(candidate);
                return null;
            }

            static MemoryStream BuildMockUnityCorePe()
            {
                var module = new ModuleDefUser("UnityEngine.CoreModule.dll");
                var asm = new AssemblyDefUser("UnityEngine.CoreModule", new Version(0, 0, 0, 0));
                asm.Modules.Add(module);

                var objRef = module.CorLibTypes.Object.TypeDefOrRef;
                var objCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void), objRef);

                AddKeepWaitingType(module, objRef, objCtor, "WaitUntil");
                AddKeepWaitingType(module, objRef, objCtor, "WaitWhile");
                AddKeepWaitingType(module, objRef, objCtor, "WaitForSecondsRealtime");
                AddEmptyType(module, objRef, objCtor, "WaitForFixedUpdate");
                AddEmptyType(module, objRef, objCtor, "WaitForEndOfFrame");
                AddWaitForSeconds(module, objRef, objCtor);
                AddTime(module, objRef);
                AddAsyncOperation(module, objRef, objCtor);

                var ms = new MemoryStream();
                module.Write(ms);
                ms.Position = 0;
                return ms;
            }

            static MethodDef CreateDefaultCtor(ModuleDefUser module, IMethod objCtor)
            {
                var ctor = new MethodDefUser(
                    ".ctor",
                    MethodSig.CreateInstance(module.CorLibTypes.Void),
                    DnMethodImplAttributes.IL | DnMethodImplAttributes.Managed,
                    DnMethodAttributes.Public | DnMethodAttributes.HideBySig | DnMethodAttributes.SpecialName | DnMethodAttributes.RTSpecialName);
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                body.Instructions.Add(OpCodes.Call.ToInstruction(objCtor));
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                ctor.Body = body;
                return ctor;
            }

            static void AddEmptyType(ModuleDefUser module, ITypeDefOrRef objRef, IMethod objCtor, string name)
            {
                var type = new TypeDefUser("UnityEngine", name, objRef)
                {
                    Attributes = DnTypeAttributes.Public | DnTypeAttributes.Class
                };
                type.Methods.Add(CreateDefaultCtor(module, objCtor));
                module.Types.Add(type);
            }

            static void AddKeepWaitingType(ModuleDefUser module, ITypeDefOrRef objRef, IMethod objCtor, string name)
            {
                var type = new TypeDefUser("UnityEngine", name, objRef)
                {
                    Attributes = DnTypeAttributes.Public | DnTypeAttributes.Class
                };
                var field = new FieldDefUser("KeepWaiting", new FieldSig(module.CorLibTypes.Boolean), DnFieldAttributes.Public);
                type.Fields.Add(field);
                type.Methods.Add(CreateDefaultCtor(module, objCtor));

                var getter = new MethodDefUser(
                    "get_keepWaiting",
                    MethodSig.CreateInstance(module.CorLibTypes.Boolean),
                    DnMethodImplAttributes.IL | DnMethodImplAttributes.Managed,
                    DnMethodAttributes.Public | DnMethodAttributes.HideBySig | DnMethodAttributes.SpecialName);
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                body.Instructions.Add(OpCodes.Ldfld.ToInstruction(field));
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                getter.Body = body;
                type.Methods.Add(getter);

                var prop = new PropertyDefUser("keepWaiting", PropertySig.CreateInstance(module.CorLibTypes.Boolean), (DnPropertyAttributes)0)
                {
                    GetMethod = getter
                };
                type.Properties.Add(prop);
                module.Types.Add(type);
            }

            static void AddWaitForSeconds(ModuleDefUser module, ITypeDefOrRef objRef, IMethod objCtor)
            {
                var type = new TypeDefUser("UnityEngine", "WaitForSeconds", objRef)
                {
                    Attributes = DnTypeAttributes.Public | DnTypeAttributes.Class
                };
                type.Fields.Add(new FieldDefUser("m_Seconds", new FieldSig(module.CorLibTypes.Single), DnFieldAttributes.Public));
                type.Methods.Add(CreateDefaultCtor(module, objCtor));
                module.Types.Add(type);
            }

            static void AddTime(ModuleDefUser module, ITypeDefOrRef objRef)
            {
                var type = new TypeDefUser("UnityEngine", "Time", objRef)
                {
                    Attributes = DnTypeAttributes.Public | DnTypeAttributes.Class
                };
                var getter = new MethodDefUser(
                    "get_time",
                    MethodSig.CreateStatic(module.CorLibTypes.Single),
                    DnMethodImplAttributes.IL | DnMethodImplAttributes.Managed,
                    DnMethodAttributes.Public | DnMethodAttributes.Static | DnMethodAttributes.HideBySig | DnMethodAttributes.SpecialName);
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Ldc_R4.ToInstruction(0f));
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                getter.Body = body;
                type.Methods.Add(getter);

                type.Properties.Add(new PropertyDefUser("time", PropertySig.CreateStatic(module.CorLibTypes.Single), (DnPropertyAttributes)0) { GetMethod = getter });
                module.Types.Add(type);
            }

            static void AddAsyncOperation(ModuleDefUser module, ITypeDefOrRef objRef, IMethod objCtor)
            {
                var type = new TypeDefUser("UnityEngine", "AsyncOperation", objRef)
                {
                    Attributes = DnTypeAttributes.Public | DnTypeAttributes.Class
                };
                type.Methods.Add(CreateDefaultCtor(module, objCtor));
                var getter = new MethodDefUser(
                    "get_isDone",
                    MethodSig.CreateInstance(module.CorLibTypes.Boolean),
                    DnMethodImplAttributes.IL | DnMethodImplAttributes.Managed,
                    DnMethodAttributes.Public | DnMethodAttributes.HideBySig | DnMethodAttributes.SpecialName);
                var body = new CilBody();
                body.Instructions.Add(OpCodes.Ldc_I4_1.ToInstruction());
                body.Instructions.Add(OpCodes.Ret.ToInstruction());
                getter.Body = body;
                type.Methods.Add(getter);

                type.Properties.Add(new PropertyDefUser("isDone", PropertySig.CreateInstance(module.CorLibTypes.Boolean), (DnPropertyAttributes)0) { GetMethod = getter });
                module.Types.Add(type);
            }
        }
    }

    public class RegisterTypeInIl2CppTests
    {
        [RegisterTypeInIl2Cpp(false)]
        abstract class AbstractGrandBase { }

        [RegisterTypeInIl2Cpp(true)]
        abstract class AbstractBase : AbstractGrandBase { }

        [RegisterTypeInIl2Cpp]
        sealed class ConcreteDerived : AbstractBase { }

        [RegisterTypeInIl2Cpp]
        static class StaticClassWithAttr { }

        [RegisterTypeInIl2Cpp]
        class GenericWithAttr<T> { }

        class UnattributedClass { }

        [Fact]
        public void RegistersAbstractBaseClassesBeforeConcreteSubclasses()
        {
            var registered = new List<(Type Type, bool LogSuccess)>();
            RegisterTypeInIl2Cpp.CollectAttributedTypes(typeof(ConcreteDerived), (t, attr) => registered.Add((t, attr._logSuccess)));

            Assert.Equal(
                new[] { typeof(AbstractGrandBase), typeof(AbstractBase), typeof(ConcreteDerived) },
                registered.Select(x => x.Type).ToArray());
            Assert.False(registered[0].LogSuccess);
            Assert.True(registered[1].LogSuccess);
            Assert.True(registered[2].LogSuccess);
        }

        [Fact]
        public void SkipsStaticOpenGenericAndUnattributedTypes()
        {
            var registered = new List<Type>();
            RegisterTypeInIl2Cpp.CollectAttributedTypes(typeof(StaticClassWithAttr), (t, _) => registered.Add(t));
            RegisterTypeInIl2Cpp.CollectAttributedTypes(typeof(GenericWithAttr<>), (t, _) => registered.Add(t));
            RegisterTypeInIl2Cpp.CollectAttributedTypes(typeof(UnattributedClass), (t, _) => registered.Add(t));
            RegisterTypeInIl2Cpp.CollectAttributedTypes(null, (t, _) => registered.Add(t));

            Assert.Empty(registered);
        }
    }

    public class StrippedUnityModulesStartupTests
    {
        [Theory]
        [InlineData(false, false)] // Both IMGUI and TextRendering missing (plus InputLegacy missing)
        [InlineData(true, false)]  // Only TextRendering missing
        [InlineData(false, true)]  // Only IMGUI missing
        public void StartIl2CppRunsCleanlyAndFlushesLogWhenUiModulesAreStripped(bool includeImGui, bool includeTextRendering)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "neoumm-stripped-test-" + Guid.NewGuid().ToString("N"));
            var ummDir = Path.Combine(tempRoot, "UnityModManager");
            var il2cppDir = Path.Combine(ummDir, "il2cpp");
            var interopDir = Path.Combine(tempRoot, "NeoUMM", "interop");
            Directory.CreateDirectory(il2cppDir);
            Directory.CreateDirectory(interopDir);

            try
            {
                // Copy UnityModManager net6.0 runtime output into an isolated game layout so ManagerDir/Log.txt live in tempRoot.
                var ummBuildDir = TestPaths.Get("UmmNet6Dir");
                Assert.True(Directory.Exists(ummBuildDir), $"Missing {ummBuildDir}");
                foreach (var dll in Directory.GetFiles(ummBuildDir, "*.dll"))
                {
                    var fileName = Path.GetFileName(dll);
                    if (fileName.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                        || fileName.Equals("Il2Cppmscorlib.dll", StringComparison.OrdinalIgnoreCase))
                        continue;
                    File.Copy(dll, Path.Combine(il2cppDir, fileName), overwrite: true);
                }

                var alc = new StrippedUnityAlc(
                    il2cppDir,
                    TestPaths.Get("RefLibsDir"),
                    includeImGui ? TestPaths.Get("ImGuiStubPath") : null,
                    includeTextRendering ? TestPaths.Get("TextRenderingStubPath") : null);
                try
                {
                    var ummAsm = alc.LoadFromAssemblyPath(Path.Combine(il2cppDir, "UnityModManager.dll"));
                    var ummType = ummAsm.GetType("UnityModManagerNet.UnityModManager", throwOnError: true);

                    // IsUiSupported must return false without throwing whenever either UI module is stripped.
                    var isUiSupported = ummType.GetMethod("IsUiSupported", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.False((bool)isUiSupported.Invoke(null, null));

                    // Accessing externalMods must not touch UI or trigger TypeInitializationException.
                    var externalModsField = ummType.GetField("externalMods", BindingFlags.NonPublic | BindingFlags.Static);
                    var externalMods = externalModsField.GetValue(null);
                    Assert.NotNull(externalMods);

                    // StartIl2Cpp must complete without crashing even with IMGUI/TextRendering/InputLegacy stripped.
                    var startIl2Cpp = ummType.GetMethod("StartIl2Cpp", BindingFlags.Public | BindingFlags.Static);
                    startIl2Cpp.Invoke(null, new object[] { tempRoot, interopDir, "2022.3.10f1" });

                    var startedField = ummType.GetField("started", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.True((bool)startedField.GetValue(null));

                    // Log.txt must be flushed after StartIl2Cpp even when UI is skipped.
                    var logPath = Path.Combine(ummDir, "Log.txt");
                    Assert.True(File.Exists(logPath), "Expected Log.txt to be flushed after StartIl2Cpp.");
                    var logText = File.ReadAllText(logPath);
                    Assert.Contains("Runtime: IL2CPP (.NET 6).", logText);
                    Assert.Contains("Legacy Input is disabled.", logText);
                    Assert.Contains("FINISH.", logText);
                    Assert.Contains("skipping in-game UI", logText);
                    Assert.DoesNotContain("StartIl2Cpp:", logText);

                    var mods = (string)ummType.GetProperty("modsPath").GetValue(null);
                    var scan = ummAsm.GetType("UnityModManagerNet.UnityModManager+HotReload")
                        .GetMethod("Scan", BindingFlags.NonPublic | BindingFlags.Static);
                    var find = ummType.GetMethod("FindMod");
                    foreach (var id in new[] { "Headless", "Next" })
                    {
                        var dir = Directory.CreateDirectory(Path.Combine(mods, id)).FullName;
                        File.WriteAllText(Path.Combine(dir, "Info.json"), "{\"Id\":\"" + id + "\",\"Version\":\"1.0.0\"}");
                        scan.Invoke(null, null);
                        scan.Invoke(null, null);
                        Assert.NotNull(find.Invoke(null, new object[] { id }));
                        Directory.Delete(dir, true);
                        scan.Invoke(null, null);
                        scan.Invoke(null, null);
                        Assert.Null(find.Invoke(null, new object[] { id }));
                    }
                }
                finally
                {
                    alc.Unload();
                }
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ExportModLogCombinesTargetModLogsAndFilteredGameLog()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "neoumm-log-export-test-" + Guid.NewGuid().ToString("N"));
            var ummDir = Path.Combine(tempRoot, "UnityModManager");
            var il2cppDir = Path.Combine(ummDir, "il2cpp");
            var outDir = Path.Combine(ummDir, "Logs");
            Directory.CreateDirectory(il2cppDir);

            try
            {
                var ummBuildDir = TestPaths.Get("UmmNet6Dir");
                foreach (var dll in Directory.GetFiles(ummBuildDir, "*.dll"))
                {
                    var fileName = Path.GetFileName(dll);
                    if (fileName.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                        || fileName.Equals("Il2Cppmscorlib.dll", StringComparison.OrdinalIgnoreCase))
                        continue;
                    File.Copy(dll, Path.Combine(il2cppDir, fileName), overwrite: true);
                }

                var managerLog = Path.Combine(ummDir, "Log.txt");
                File.WriteAllLines(managerLog, new[]
                {
                    "[Manager] Initialize.",
                    "[Manager] Reading file 'Mods/Alpha/Info.json'.",
                    "[Alpha] Version '1.0.0'. Loading.",
                    "[Alpha] [Exception] NullReferenceException - boom",
                    "  at Alpha.Main.Run () [0x00000]",
                    "[Beta] Version '2.0.0'. Loading.",
                    "[Beta] Something unrelated.",
                    "[Manager] Reading file 'Mods/Beta/Info.json'.",
                    "[id1:Alpha] Melon-tagged line.",
                    "[AlphaPlus] Not Alpha."
                });

                var playerLog = Path.Combine(tempRoot, "Player.log");
                File.WriteAllLines(playerLog, new[]
                {
                    "Mono path[0] = 'Game_Data/Managed'",
                    "[Alpha] Printed to stdout",
                    "[Beta] [Exception] TargetInvocationException - boom",
                    "System.Reflection.TargetInvocationException: boom",
                    "  at Beta.Main.Load () [0x00000]",
                    "   --- End of inner exception stack trace ---",
                    "Go to Menu",
                    "NullReferenceException: Game error",
                    "  at Game.Loop ()"
                });

                var alc = new StrippedUnityAlc(il2cppDir, TestPaths.Get("RefLibsDir"), null, null);
                try
                {
                    var ummAsm = alc.LoadFromAssemblyPath(Path.Combine(il2cppDir, "UnityModManager.dll"));
                    var loggerType = ummAsm.GetType("UnityModManagerNet.UnityModManager+Logger", throwOnError: true);
                    var exportMethod = loggerType.GetMethod("ExportModLog", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.NotNull(exportMethod);

                    // Keep Player.log open with ReadWrite share to mirror Unity holding Player.log open.
                    using var holdPlayerLog = new FileStream(playerLog, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                    var exportedPath = (string)exportMethod.Invoke(null, new object[]
                    {
                        "Alpha/Mod",
                        "Alpha",
                        "1.0.0",
                        "UnityModManager",
                        "Enabled=True, Active=True, ErrorOnLoading=False",
                        new[] { "Alpha" },
                        new[] { "Alpha", "Beta", "AlphaPlus" },
                        new[] { "[UMM] Alpha (Alpha) v1.0.0 (Active)", "[UMM] Beta (Beta) v2.0.0 (Active)" },
                        playerLog,
                        "TestGame",
                        "1.2.3",
                        "2022.3.10f1",
                        managerLog,
                        outDir
                    });

                    Assert.True(File.Exists(exportedPath));
                    Assert.StartsWith("Alpha_Mod_", Path.GetFileName(exportedPath));

                    var text = File.ReadAllText(exportedPath);
                    Assert.Contains("Mod: Alpha (Alpha/Mod) v1.0.0 [UnityModManager]", text);
                    Assert.Contains("Game: TestGame 1.2.3 (Unity 2022.3.10f1", text);
                    Assert.Contains("[Manager] Reading file 'Mods/Alpha/Info.json'.", text);
                    Assert.Contains("[Alpha] Version '1.0.0'. Loading.", text);
                    Assert.Contains("  at Alpha.Main.Run () [0x00000]", text);
                    Assert.Contains("[id1:Alpha] Melon-tagged line.", text);
                    Assert.Contains("Mono path[0] = 'Game_Data/Managed'", text);
                    Assert.Contains("NullReferenceException: Game error", text);
                    Assert.Contains("[Alpha] Printed to stdout", text);

                    Assert.DoesNotContain("[Beta] Something unrelated.", text);
                    Assert.DoesNotContain("at Beta.Main.Load", text);
                    Assert.DoesNotContain("TargetInvocationException: boom", text);
                    Assert.DoesNotContain("[AlphaPlus] Not Alpha.", text);
                    Assert.DoesNotContain("[Manager] Reading file 'Mods/Beta/Info.json'.", text);
                }
                finally
                {
                    alc.Unload();
                }
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MelonTomlTrailingBackslashThrowsFormatException()
        {
            Assert.Throws<FormatException>(() => MelonLoader.Toml.Parse("a = \"foo\\"));
            Assert.Throws<FormatException>(() => MelonLoader.Toml.Parse("a = \"\"\"foo\\"));
        }

        [Fact]
        public void MelonSemVersionTreatsLeadingDashPrereleaseAsAlphanumeric()
        {
            var numeric = Semver.SemVersion.Parse("1.0.0-0");
            var dashed = Semver.SemVersion.Parse("1.0.0--1");
            Assert.True(numeric < dashed);
            Assert.True(dashed > numeric);
        }

        [Fact]
        public void MelonUtilsPlatformFlagsMatchOperatingSystem()
        {
            Assert.Equal(OperatingSystem.IsMacOS(), MelonLoader.MelonUtils.IsMac);
            Assert.Equal(OperatingSystem.IsWindows(), MelonLoader.MelonUtils.IsWindows);
            Assert.Equal(OperatingSystem.IsLinux(), MelonLoader.MelonUtils.IsUnix);
            Assert.NotNull(MelonLoader.Utils.MelonEnvironment.GameExecutablePath);
        }

        sealed class StrippedUnityAlc : AssemblyLoadContext
        {
            readonly string _il2cppDir;
            readonly string _refLibsDir;
            readonly string _imGuiStubPath;
            readonly string _textRenderingStubPath;

            public StrippedUnityAlc(string il2cppDir, string refLibsDir, string imGuiStubPath, string textRenderingStubPath)
                : base(isCollectible: true)
            {
                _il2cppDir = il2cppDir;
                _refLibsDir = refLibsDir;
                _imGuiStubPath = imGuiStubPath;
                _textRenderingStubPath = textRenderingStubPath;
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                var name = assemblyName.Name;
                if (name == "mscorlib")
                    return Default.LoadFromAssemblyName(new AssemblyName("mscorlib"));
                if (name == "UnityEngine.IMGUIModule")
                    return _imGuiStubPath != null ? LoadFromAssemblyPath(_imGuiStubPath) : null;
                if (name == "UnityEngine.TextRenderingModule")
                    return _textRenderingStubPath != null ? LoadFromAssemblyPath(_textRenderingStubPath) : null;
                if (name == "UnityEngine.InputLegacyModule")
                    return null;
                if (name == "UnityEngine.CoreModule")
                    return LoadFromAssemblyPath(Path.Combine(_refLibsDir, "UnityEngine.CoreModule-nstrip.dll"));
                if (name == "Il2Cppmscorlib")
                    return LoadFromAssemblyPath(Path.Combine(_refLibsDir, "Il2Cppmscorlib.dll"));

                var local = Path.Combine(_il2cppDir, name + ".dll");
                if (File.Exists(local))
                    return LoadFromAssemblyPath(local);
                return null;
            }
        }
    }

    static class TestPaths
    {
        public static string Get(string key)
        {
            var value = typeof(TestPaths).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == key)?.Value;
            Assert.False(string.IsNullOrEmpty(value), $"Missing AssemblyMetadata '{key}'.");
            return Path.GetFullPath(value);
        }
    }
}
