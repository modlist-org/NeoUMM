using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Il2CppRuntime.Tests
{
    // Own fixture, so these tests get their own copy of UMM's static mod list.
    public sealed class HotReloadTests : IClassFixture<UmmAssemblyFixture>, IDisposable
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        readonly Type umm, entryType, infoType, hotReload;
        readonly IList modEntries;
        readonly object[] saved;
        readonly string mods;

        public HotReloadTests(UmmAssemblyFixture fixture)
        {
            var asm = fixture.UmmAssembly;
            umm = asm.GetType("UnityModManagerNet.UnityModManager", true);
            entryType = asm.GetType("UnityModManagerNet.UnityModManager+ModEntry", true);
            infoType = asm.GetType("UnityModManagerNet.UnityModManager+ModInfo", true);
            hotReload = asm.GetType("UnityModManagerNet.UnityModManager+HotReload", true);
            modEntries = (IList)umm.GetField("modEntries", Any).GetValue(null);
            saved = modEntries.Cast<object>().ToArray();
            modEntries.Clear();
            mods = Path.Combine(Path.GetTempPath(), "neoumm-hot-" + Guid.NewGuid().ToString("N"), "Mods");
            Directory.CreateDirectory(mods);
            umm.GetProperty("modsPath", Any).SetValue(null, mods);
            var config = umm.GetProperty("Config", Any);
            var gameInfo = Activator.CreateInstance(config.PropertyType);
            config.PropertyType.GetField("ModInfo").SetValue(gameInfo, "Info.json");
            config.SetValue(null, gameInfo);
        }

        public void Dispose()
        {
            modEntries.Clear();
            foreach (var e in saved)
                modEntries.Add(e);
            try { Directory.Delete(Path.GetDirectoryName(mods), true); } catch { }
        }

        object Entry(string id, params string[] requires)
        {
            var info = Activator.CreateInstance(infoType);
            infoType.GetField("Id").SetValue(info, id);
            infoType.GetField("Version").SetValue(info, "1.0.0");
            infoType.GetField("Requirements").SetValue(info, requires);
            var entry = Activator.CreateInstance(entryType, info, Path.Combine(mods, id) + Path.DirectorySeparatorChar);
            modEntries.Add(entry);
            return entry;
        }

        object Get(object entry, string name) =>
            (object)entryType.GetField(name, Any)?.GetValue(entry) ?? entryType.GetProperty(name, Any).GetValue(entry);
        void Set(object entry, string name, object value) => entryType.GetField(name, Any).SetValue(entry, value);
        object Call(object entry, string name, params object[] args) => entryType.GetMethod(name, Any).Invoke(entry, args);
        void Activate(object entry) => entryType.GetProperty("Active").SetValue(entry, true);
        bool Active(object entry) => (bool)Get(entry, "Active");
        bool Started(object entry) => (bool)Get(entry, "mStarted");
        void Scan() => hotReload.GetMethod("Scan", Any).Invoke(null, null);

        void WriteMod(string id, params string[] requires)
        {
            var dir = Directory.CreateDirectory(Path.Combine(mods, id)).FullName;
            var reqs = string.Join(",", requires.Select(r => "\"" + r + "\""));
            File.WriteAllText(Path.Combine(dir, "Info.json"), "{\"Id\":\"" + id + "\",\"Version\":\"1.0.0\",\"Requirements\":[" + reqs + "]}");
        }

        object Find(string id) => umm.GetMethod("FindMod", Any).Invoke(null, new object[] { id });

        [Fact]
        public void Unload_RequirementCycle_UnloadsBothWithoutRecursingForever()
        {
            var a = Entry("A", "B");
            var b = Entry("B", "A");
            Set(a, "mStarted", true);
            Set(b, "mStarted", true);

            Assert.True((bool)Call(a, "Unload"));
            Assert.False(Started(a));
            Assert.False(Started(b));
        }

        [Fact]
        public void Reload_LibraryWithStartedDependent_IsRefusedBeforeAnythingStops()
        {
            var lib = Entry("Lib");
            var child = Entry("Child", "Lib");
            Activate(child);
            Assert.True(Active(lib));
            Assert.True(Active(child));

            Assert.False((bool)Call(lib, "Reload"));
            Assert.True(Started(lib));
            Assert.True(Active(lib));
            Assert.True(Active(child));
        }

        [Fact]
        public void Unload_Library_UnloadsDependentFirstAndRetryBringsItBack()
        {
            var lib = Entry("Lib");
            var child = Entry("Child", "Lib");
            Activate(child);

            Assert.True((bool)Call(lib, "Unload"));
            Assert.False(Active(child));
            Assert.False(Started(lib));

            Call(child, "RetryLoad");
            Assert.True(Active(child));
            Assert.True(Active(lib));
        }

        [Fact]
        public void Scan_RemovedFolderWhoseUnloadIsRefused_KeepsEveryFileInTheReplacement()
        {
            var mod = Entry("Kept");
            Set(mod, "mStarted", true);
            var dir = Path.Combine(mods, "Kept");
            var replacement = Path.Combine(dir, "new.txt");
            Func<object, bool> refuse = _ =>
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(replacement, "replacement");
                return false;
            };
            var onUnload = entryType.GetField("OnUnload");
            onUnload.SetValue(mod, Delegate.CreateDelegate(onUnload.FieldType, refuse.Target, refuse.Method));

            Scan();
            Scan();

            Assert.True(File.Exists(replacement));
            Assert.Contains(mod, modEntries.Cast<object>());
        }

        [Fact]
        public void Scan_FolderMissingPresentMissing_WaitsForTwoMissingScansInARow()
        {
            var mod = Entry("Flicker");
            var dir = Path.Combine(mods, "Flicker");

            Scan();                          // missing
            Directory.CreateDirectory(dir);
            Scan();                          // back
            Directory.Delete(dir);
            Scan();                          // missing once
            Assert.Contains(mod, modEntries.Cast<object>());

            Scan();                          // missing twice in a row
            Assert.DoesNotContain(mod, modEntries.Cast<object>());
        }

        [Fact]
        public void Scan_DependentArrivingBeforeItsLibrary_LoadsOnceTheLibraryArrives()
        {
            WriteMod("Child", "Lib");
            Scan();
            Scan();
            var child = Find("Child");
            Assert.NotNull(child);
            Assert.False(Active(child));

            WriteMod("Lib");
            Scan();
            Scan();
            Assert.True(Active(Find("Lib")));
            Assert.True(Active(child));
        }

        [Fact]
        public void Scan_DependentAndLibraryInOneBatch_BothLoad()
        {
            WriteMod("Child", "Lib");
            WriteMod("Lib");
            Scan();
            Scan();
            Assert.True(Active(Find("Child")));
            Assert.True(Active(Find("Lib")));
        }

        [Fact]
        public void ReloadFromDisk_DisabledMod_StaysOff()
        {
            var mod = Entry("Off");
            Set(mod, "Enabled", false);
            Set(mod, "mErrorOnLoading", true);

            Call(mod, "ReloadFromDisk");
            Assert.False(Active(mod));
            Assert.False(Started(mod));
        }

        void OnUnload(object entry, Func<object, bool> f)
        {
            var field = entryType.GetField("OnUnload");
            field.SetValue(entry, Delegate.CreateDelegate(field.FieldType, f.Target, f.Method));
        }

        void OnSaveGUI(object entry, Action<object> f)
        {
            var field = entryType.GetField("OnSaveGUI");
            field.SetValue(entry, Delegate.CreateDelegate(field.FieldType, f.Target, f.Method));
        }

        [Fact]
        public void Unload_RefusedByTheLibrary_LeavesItAndItsDependentRunning()
        {
            var lib = Entry("Lib");
            var child = Entry("Child", "Lib");
            Activate(child);
            OnUnload(lib, _ => false);

            Assert.False((bool)Call(lib, "Unload"));
            Assert.True(Active(lib));
            Assert.True(Started(child));
            Assert.True(Active(child));
        }

        [Fact]
        public void Unload_RefusedWithNoDependents_StaysActive()
        {
            var mod = Entry("Solo");
            Activate(mod);
            OnUnload(mod, _ => false);

            Assert.False((bool)Call(mod, "Unload"));
            Assert.True(Started(mod));
            Assert.True(Active(mod));
        }

        [Fact]
        public void Unload_RefusedByALaterDependent_StartsTheEarlierOnesAgain()
        {
            var lib = Entry("Lib");
            var middle = Entry("Middle", "Lib");
            var app = Entry("App", "Middle");
            Activate(app);
            OnUnload(middle, _ => false);

            Assert.False((bool)Call(lib, "Unload"));
            Assert.True(Active(lib));
            Assert.True(Active(middle));
            Assert.True(Active(app));
        }

        [Fact]
        public void Scan_RemovedLibrary_SavesTheDependentWhoseFolderStaysButNotTheLibrary()
        {
            WriteMod("Lib");
            WriteMod("Child", "Lib");
            Scan();
            Scan();
            var lib = Find("Lib");
            var child = Find("Child");
            Assert.True(Active(child));
            int libSaves = 0, childSaves = 0;
            OnSaveGUI(lib, _ => libSaves++);
            OnSaveGUI(child, _ => childSaves++);

            Directory.Delete(Path.Combine(mods, "Lib"), true);
            Scan();
            Scan();

            Assert.Equal(1, childSaves);
            Assert.Equal(0, libSaves);
            Assert.False(Directory.Exists(Path.Combine(mods, "Lib")));
        }

        [Fact]
        public void Scan_LibraryComingBack_RestartsIndirectDependents()
        {
            WriteMod("Lib");
            WriteMod("Middle", "Lib");
            WriteMod("App", "Middle");
            Scan();
            Scan();
            var app = Find("App");
            Assert.True(Active(app));

            Directory.Delete(Path.Combine(mods, "Lib"), true);
            Scan();
            Scan();
            Assert.False(Active(app));

            WriteMod("Lib");
            Scan();
            Scan();
            Assert.True(Active(Find("Lib")));
            Assert.True(Active(Find("Middle")));
            Assert.True(Active(app));
        }

        [Fact]
        public void Scan_LibraryComingBack_LeavesADisabledDependentOff()
        {
            WriteMod("Lib");
            WriteMod("Child", "Lib");
            Scan();
            Scan();
            var child = Find("Child");
            Directory.Delete(Path.Combine(mods, "Lib"), true);
            Scan();
            Scan();
            Set(child, "Enabled", false);

            WriteMod("Lib");
            Scan();
            Scan();
            Assert.True(Active(Find("Lib")));
            Assert.False(Active(child));
        }

        [Fact]
        public void Scan_DllCopiedAfterInfoJson_IsFoundAndLoaded()
        {
            var dir = Directory.CreateDirectory(Path.Combine(mods, "Late")).FullName;
            File.WriteAllText(Path.Combine(dir, "Info.json"), "{\"Id\":\"Late\",\"Version\":\"1.0.0\",\"EntryMethod\":\"Late.Load\"}");
            Scan();
            Scan();
            var late = Find("Late");
            Assert.NotNull(late);
            Assert.False(Active(late));

            WriteLateDll(Path.Combine(dir, "Late.dll"));
            Scan();
            Scan();
            Assert.Equal("Late.dll", infoType.GetField("AssemblyName").GetValue(Get(late, "Info")));
            Assert.True(Active(late));
        }

        [Fact]
        public void Scan_MetadataOnlyMod_StillLoads()
        {
            WriteMod("Meta");
            Scan();
            Scan();
            Assert.True(Active(Find("Meta")));
        }

        // A dll with one parameterless entry method, `static bool Late.Load() => true`.
        static void WriteLateDll(string path)
        {
            var module = new dnlib.DotNet.ModuleDefUser("Late.dll") { Kind = dnlib.DotNet.ModuleKind.Dll };
            new dnlib.DotNet.AssemblyDefUser("Late", new Version(1, 0)).Modules.Add(module);
            var type = new dnlib.DotNet.TypeDefUser("", "Late", module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes = dnlib.DotNet.TypeAttributes.Public | dnlib.DotNet.TypeAttributes.Abstract | dnlib.DotNet.TypeAttributes.Sealed,
            };
            module.Types.Add(type);
            var load = new dnlib.DotNet.MethodDefUser("Load", dnlib.DotNet.MethodSig.CreateStatic(module.CorLibTypes.Boolean),
                dnlib.DotNet.MethodImplAttributes.IL | dnlib.DotNet.MethodImplAttributes.Managed,
                dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static | dnlib.DotNet.MethodAttributes.HideBySig);
            load.Body = new dnlib.DotNet.Emit.CilBody();
            load.Body.Instructions.Add(dnlib.DotNet.Emit.OpCodes.Ldc_I4_1.ToInstruction());
            load.Body.Instructions.Add(dnlib.DotNet.Emit.OpCodes.Ret.ToInstruction());
            type.Methods.Add(load);
            module.Write(path);
        }

        static void Prefix() { }
        static void Postfix() { }
        static void Transpiler() { }
        static void Finalizer() { }
        static void Manipulator() { }

        [Fact]
        public void AllPatches_IncludesIlManipulators()
        {
            var harmonyAsm = entryType.Assembly.GetReferencedAssemblies().First(n => n.Name == "0Harmony");
            var harmony = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "0Harmony"
                && System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(a) == System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(entryType.Assembly))
                ?? System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(entryType.Assembly).LoadFromAssemblyName(harmonyAsm);
            var patchType = harmony.GetType("HarmonyLib.Patch", true);
            var patchesType = harmony.GetType("HarmonyLib.Patches", true);

            Array Patches(string name)
            {
                var method = typeof(HotReloadTests).GetMethod(name, Any);
                var ctor = patchType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
                var args = ctor.GetParameters().Select(p =>
                    p.ParameterType == typeof(MethodInfo) ? method
                    : p.ParameterType == typeof(int) ? 0
                    : p.ParameterType == typeof(string) ? "test"
                    : p.ParameterType == typeof(string[]) ? Array.Empty<string>()
                    : p.ParameterType == typeof(bool) ? (object)false
                    : null).ToArray();
                var array = Array.CreateInstance(patchType, 1);
                array.SetValue(ctor.Invoke(args), 0);
                return array;
            }

            // HarmonyX keeps IL manipulators in their own list, passed after the finalizers.
            var patchesCtor = patchesType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
            var names = new[] { "Prefix", "Postfix", "Transpiler", "Finalizer", "Manipulator" };
            var lists = patchesCtor.GetParameters().Select((p, i) => i < names.Length ? Patches(names[i]) : Array.CreateInstance(patchType, 0)).ToArray();
            var info = patchesCtor.Invoke(lists);

            var all = ((IEnumerable)entryType.GetMethod("AllPatches", Any).Invoke(null, new[] { info })).Cast<object>()
                .Select(p => ((MethodInfo)patchType.GetProperty("PatchMethod").GetValue(p)).Name).ToArray();
            Assert.Equal(names.OrderBy(n => n), all.OrderBy(n => n));
        }
    }
}
