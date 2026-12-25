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

        void Stable()
        {
            Scan();
            Scan();
        }

        string DllMod(string id, string extra = "", string file = "mod.dll")
        {
            var dir = Directory.CreateDirectory(Path.Combine(mods, id)).FullName;
            File.WriteAllText(Path.Combine(dir, "Info.json"),
                $"{{\"Id\":\"{id}\",\"Version\":\"1.0.0\",\"AssemblyName\":\"{file}\",\"EntryMethod\":\"Late.Load\"{extra}}}");
            var path = Path.Combine(dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return path;
        }

        static void Build(string path, string id, Action<dnlib.DotNet.ModuleDefMD> edit = null)
        {
            WriteLateDll(path);
            using var module = dnlib.DotNet.ModuleDefMD.Load(File.ReadAllBytes(path));
            module.Assembly.Name = id;
            edit?.Invoke(module);
            module.Write(path);
        }

        [Fact]
        public void HotReload_IsOptIn()
        {
            var param = umm.GetProperty("Params", Any).PropertyType;
            Assert.False((bool)param.GetField("HotReload").GetValue(Activator.CreateInstance(param)));
        }

        [Fact]
        public void Scan_LockedManifestDoesNotLoseOtherRegistrationsOrDependentRecovery()
        {
            WriteMod("Waiting", "Recovered");
            Stable();
            WriteMod("Locked");
            WriteMod("Recovered");
            WriteMod("Independent");
            Scan();
            using (File.Open(Path.Combine(mods, "Locked", "Info.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Scan();
                Assert.Null(Find("Locked"));
                Assert.True(Active(Find("Independent")));
                Assert.True(Active(Find("Waiting")));
            }
            Stable();
            Assert.True(Active(Find("Locked")));
        }

        [Fact]
        public void Scan_MissingIndirectDependencyBlocksOnlyRequiredConsumers()
        {
            WriteMod("App", "Middle");
            WriteMod("Middle", "Absent");
            Build(DllMod("Optional", ",\"LoadAfter\":[\"Middle\"]"), "Optional");
            Stable();
            Assert.False(Started(Find("App")));
            Assert.False(Started(Find("Middle")));
            Assert.True(Active(Find("Optional")));
            Directory.Delete(Path.Combine(mods, "Middle"), true);
            Stable();
            Assert.Null(Find("Middle"));
            Assert.False(Active(Find("App")));
        }

        [Fact]
        public void Scan_ReplacementUsesNewIdAndUnsavedChoiceWithoutWritingOldSettings()
        {
            WriteMod("Off");
            Stable();
            Set(Find("Off"), "Enabled", false);
            Directory.Delete(Path.Combine(mods, "Off"), true);
            WriteMod("Old");
            Stable();
            var dir = Path.Combine(mods, "Old");
            var settings = Path.Combine(dir, "settings");
            OnSaveGUI(Find("Old"), _ => File.WriteAllText(settings, "old"));
            Directory.Delete(dir, true);
            Scan();
            Build(DllMod("Off"), "Off");
            Directory.Move(Path.Combine(mods, "Off"), dir);
            File.WriteAllText(settings, "new");
            Stable();
            Assert.Null(Find("Old"));
            Assert.False((bool)Get(Find("Off"), "Enabled"));
            Assert.False(Started(Find("Off")));
            Assert.Equal("new", File.ReadAllText(settings));
        }

        [Fact]
        public void Scan_IdenticalReinstallBetweenPollsRetiresTheOldSettingsOwner()
        {
            var path = DllMod("Reinstall");
            Build(path, "Reinstall");
            Stable();
            var mod = Find("Reinstall");
            var old = Get(mod, "Assembly");
            var bytes = File.ReadAllBytes(path);
            var file = Path.Combine(Path.GetDirectoryName(path), "Settings.xml");
            OnSaveGUI(mod, _ => File.WriteAllText(file, "stale"));
            Directory.Delete(Path.GetDirectoryName(path), true);
            File.WriteAllBytes(DllMod("Reinstall"), bytes);
            File.WriteAllText(file, "new");
            Scan();
            Assert.Same(old, Get(mod, "Assembly"));
            Scan();
            Assert.Equal("new", File.ReadAllText(file));
            Assert.NotSame(old, Get(mod, "Assembly"));
            OnSaveGUI(mod, _ => File.WriteAllText(file, "current"));
            Assert.True((bool)Call(mod, "SaveBeforeUnload"));
            Assert.Equal("current", File.ReadAllText(file));
        }

        [Fact]
        public void Scan_MetadataReplacementChecksRequirementsBeforeStoppingOldImage()
        {
            WriteMod("Split");
            Stable();
            var old = Find("Split");
            Build(DllMod("Split", ",\"Requirements\":[\"Missing\"]"), "Split");
            Stable();
            Assert.Same(old, Find("Split"));
            Assert.True(Active(old));
            WriteMod("Missing");
            Stable();
            Scan();
            Assert.False(Started(old));
            Assert.True((bool)Get(Find("Split"), "HasAssembly"));
            Assert.True(Active(Find("Split")));
        }

        [Fact]
        public void Scan_ReplacementCannotDependOnTheInstallationItWouldRemove()
        {
            WriteMod("Provider");
            WriteMod("User", "Provider");
            Stable();
            var original = Find("Provider");
            WriteMod("Provider", "User");
            Stable();
            Assert.Same(original, Find("Provider"));
            Assert.True(Active(original));
            Assert.True(Active(Find("User")));
        }

        [Fact]
        public void Scan_MalformedRequirementsCannotBypassDependencyChecks()
        {
            WriteMod("Strict");
            Stable();
            var original = Find("Strict");
            Build(DllMod("Strict", ",\"Requirements\":\"Missing\""), "Strict");
            Stable();
            Assert.Same(original, Find("Strict"));
            Assert.True(Active(original));
        }

        [Fact]
        public void Scan_SaveFailureCanRecoverWithoutAnotherBuild()
        {
            var path = DllMod("TransientSave");
            Build(path, "TransientSave");
            Stable();
            var mod = Find("TransientSave");
            var previous = Get(mod, "Assembly");
            OnSaveGUI(mod, _ => throw new IOException("disk full"));
            Build(path, "TransientSave");
            Stable();
            Assert.Same(previous, Get(mod, "Assembly"));
            OnSaveGUI(mod, _ => { });
            Stable();
            Assert.NotSame(previous, Get(mod, "Assembly"));
            Assert.False((bool)Get(mod, "SaveFailed"));
        }

        [Fact]
        public void Scan_ReplacementWaitingForChildSaveReusesThePreparedAssembly()
        {
            var path = DllMod("SaveLib");
            Build(path, "SaveLib");
            WriteMod("SaveChild", "SaveLib");
            Stable();
            var lib = Find("SaveLib");
            OnSaveGUI(Find("SaveChild"), _ => throw new IOException("disk full"));
            Build(DllMod("SaveLib", ",\"DisplayName\":\"updated\""), "SaveLib");
            Stable();
            var dir = Path.GetDirectoryName(path);
            var caches = Directory.GetFiles(dir, "*.cache");
            Stable();
            Assert.Equal(caches, Directory.GetFiles(dir, "*.cache"));
            Assert.True(Active(lib));
            OnSaveGUI(Find("SaveChild"), _ => { });
            Stable();
            Assert.NotSame(lib, Find("SaveLib"));
            Assert.True(Active(Find("SaveChild")));
        }

        [Fact]
        public void Scan_OldUnloadCannotSaveSettingsIntoNewInstallation()
        {
            WriteMod("Original");
            Stable();
            var mod = Find("Original");
            var settingsType = umm.Assembly.GetType("UnityModManagerNet.UnityModManager+ModSettings");
            var settings = Activator.CreateInstance(settingsType);
            OnUnload(mod, m =>
            {
                settingsType.GetMethod("Save", new[] { entryType }).Invoke(settings, new[] { m });
                return true;
            });
            var dir = Path.Combine(mods, "Original");
            File.WriteAllText(Path.Combine(dir, "Info.json"), "{\"Id\":\"Replacement\"}");
            var file = Path.Combine(dir, "Settings.xml");
            File.WriteAllText(file, "new");
            Stable();
            Assert.True(Active(Find("Replacement")));
            Assert.Equal("new", File.ReadAllText(file));
        }

        [Fact]
        public void Load_FailedActivationReportsFailureUntilExplicitRetry()
        {
            var mod = Entry("RefusesActivation");
            var allow = false;
            Func<object, bool, bool> toggle = (_, enabled) => !enabled || allow;
            var field = entryType.GetField("OnToggle");
            field.SetValue(mod, Delegate.CreateDelegate(field.FieldType, toggle.Target, toggle.Method));
            Assert.False((bool)Call(mod, "Load"));
            Assert.True((bool)Get(mod, "ErrorOnLoading"));
            Assert.False((bool)Call(mod, "Load"));
            allow = true;
            Activate(mod);
            Assert.True(Active(mod));
            Assert.False((bool)Get(mod, "ErrorOnLoading"));
        }

        [Fact]
        public void Scan_UnrelatedUnloadDoesNotRepeatARefusedRemoval()
        {
            WriteMod("Refusal");
            WriteMod("Other");
            Stable();
            var calls = 0;
            OnUnload(Find("Refusal"), _ => { calls++; return false; });
            Directory.Delete(Path.Combine(mods, "Refusal"), true);
            Stable();
            Directory.Delete(Path.Combine(mods, "Other"), true);
            Stable();
            Scan();
            Assert.Equal(1, calls);
        }

        [Fact]
        public void Scan_PendingReplacementCannotTakeAnAssemblyClaimedDuringSaveFailure()
        {
            WriteMod("ProviderBefore");
            WriteMod("PendingChild", "ProviderBefore");
            Stable();
            var provider = Find("ProviderBefore");
            var child = Find("PendingChild");
            OnSaveGUI(child, _ => throw new IOException("disk full"));
            var path = DllMod("ProviderBefore");
            Build(path, "Claimed");
            Stable();
            Assert.True((bool)Get(child, "SaveFailed"));
            File.Copy(path, DllMod("OtherOwner"));
            Stable();
            Assert.True(Active(Find("OtherOwner")));
            OnSaveGUI(child, _ => { });
            Stable();
            Assert.Same(provider, Find("ProviderBefore"));
            Assert.True(Active(provider));
            Assert.True(Active(child));
        }

        [Fact]
        public void Scan_TwoEntriesCannotOwnTheSameAssembly()
        {
            var path = DllMod("FirstOwner");
            Build(path, "SameAssembly");
            Stable();
            File.Copy(path, DllMod("SecondOwner"));
            Stable();
            Assert.True(Active(Find("FirstOwner")));
            Assert.False(Started(Find("SecondOwner")));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Scan_BootstrapsLoadTheirOwnCopiesAndReloadIndependently(bool preload)
        {
            string library = "Provider" + Guid.NewGuid().ToString("N");
            string bootstrap = library + ".Entry";
            string file = bootstrap + ".dll";
            void Reference(dnlib.DotNet.ModuleDefMD md, string name, bool invoke = false)
            {
                var type = new dnlib.DotNet.TypeRefUser(md, "", "Late",
                    new dnlib.DotNet.AssemblyRefUser(name, new Version(1, 0, 0, 0)));
                if (!invoke)
                {
                    md.Types.Last().Fields.Add(new dnlib.DotNet.FieldDefUser("Ref",
                        new dnlib.DotNet.FieldSig(new dnlib.DotNet.ClassSig(type)), dnlib.DotNet.FieldAttributes.Static));
                    return;
                }
                var call = new dnlib.DotNet.MemberRefUser(md, "Load",
                    dnlib.DotNet.MethodSig.CreateStatic(md.CorLibTypes.Boolean), type);
                md.Types.Last().Methods.First().Body.Instructions[0] = dnlib.DotNet.Emit.OpCodes.Call.ToInstruction(call);
            }
            void Stub(dnlib.DotNet.ModuleDefMD md)
            {
                Reference(md, library, invoke: true);
                md.Types.Last().Methods.First().MethodSig.Params.Add(new dnlib.DotNet.ClassSig(new dnlib.DotNet.Importer(md).Import(entryType)));
            }
            var provider = DllMod(library, file: library + ".dll");
            Build(provider, library, md => Reference(md, bootstrap));
            var copy = Path.Combine(mods, library, file);
            Build(copy, bootstrap, Stub);
            if (preload)
                Assembly.LoadFrom(copy);
            var first = DllMod("First", $",\"LoadAfter\":[\"{library}\"]", file);
            var second = DllMod("Second", $",\"Requirements\":[\"{library}\"]", file);
            Build(first, bootstrap, Stub);
            Build(second, bootstrap, Stub);
            Stable();
            var a = Find("First");
            var b = Find("Second");
            Assert.True(Active(a));
            Assert.True(Active(b));
            var old = (Assembly)Get(a, "Assembly");
            var other = (Assembly)Get(b, "Assembly");
            Assert.StartsWith(first + ".neoumm.", old.Location);
            Assert.StartsWith(second + ".neoumm.", other.Location);
            Assert.True((bool)Call(a, "Reload"));
            Assert.NotSame(old, Get(a, "Assembly"));
            Assert.True(Active(b));
            Assert.Same(other, Get(b, "Assembly"));
            Build(DllMod("Ambiguous"), "Ambiguous", md => Reference(md, bootstrap));
            Stable();
            Assert.False(Started(Find("Ambiguous")));
        }

        [Fact]
        public void Scan_UnresolvableEntryTypeDoesNotLoadAnotherImageEveryPoll()
        {
            var path = DllMod("BrokenType");
            Build(path, "BrokenType", md => md.Types.Last().BaseType = new dnlib.DotNet.TypeRefUser(
                md, "", "UnknownBase", new dnlib.DotNet.AssemblyRefUser("MissingTypes")));
            Stable();
            var caches = Directory.GetFiles(Path.GetDirectoryName(path), "*.cache");
            Assert.False(Started(Find("BrokenType")));
            Stable();
            Assert.Equal(caches, Directory.GetFiles(Path.GetDirectoryName(path), "*.cache"));
        }

        [Fact]
        public void Toggle_RequiredModCannotStopDuringChildActivation()
        {
            var lib = Entry("Required");
            var child = Entry("Consumer", "Required");
            Func<object, bool, bool> toggle = (_, enabled) =>
            {
                if (enabled)
                    entryType.GetProperty("Active").SetValue(lib, false);
                return true;
            };
            var field = entryType.GetField("OnToggle");
            field.SetValue(child, Delegate.CreateDelegate(field.FieldType, toggle.Target, toggle.Method));
            Activate(child);
            Assert.True(Active(lib));
            Assert.True(Active(child));
        }

        [Fact]
        public void Scan_WaitsForNestedDllAndForStableContentsBeforeRetryingADependent()
        {
            var path = DllMod("Nested", ",\"Requirements\":[\"Pending\"]", "lib/Nested.dll");
            Stable();
            var mod = Find("Nested");
            WriteMod("Pending");
            Scan();
            Build(path, "Nested");
            Scan();
            Assert.False(Active(mod));
            Scan();
            Assert.True(Active(mod));
            Assert.True(modEntries.IndexOf(Find("Pending")) < modEntries.IndexOf(mod));
        }

        [Fact]
        public void Scan_BadImageAndLockedReplacementKeepRunningThenRecoverWithPreservedTimestamp()
        {
            var path = DllMod("Swap");
            var custom = path + ".custom.cache.json";
            File.WriteAllText(custom, "user data");
            Build(path, "Swap");
            var timestamp = File.GetLastWriteTimeUtc(path);
            Stable();
            var mod = Find("Swap");
            var assembly = Get(mod, "Assembly");
            File.WriteAllText(path, "incomplete");
            Stable();
            Assert.True(Active(mod));
            Assert.Same(assembly, Get(mod, "Assembly"));
            Build(path, "Swap");
            File.SetLastWriteTimeUtc(path, timestamp);
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Stable();
            Assert.Same(assembly, Get(mod, "Assembly"));
            Stable();
            var updated = (Assembly)Get(mod, "Assembly");
            Assert.NotSame(assembly, updated);
            Assert.NotEmpty(updated.Location);
            Assert.Equal("user data", File.ReadAllText(custom));
            Assert.True((bool)Call(mod, "Reload"));
            var manual = Get(mod, "Assembly");
            Stable();
            Assert.Same(manual, Get(mod, "Assembly"));
        }

        [Fact]
        public void Scan_InvalidEntrySignatureNeverStartsAndFixedImageCanRetry()
        {
            var path = DllMod("Invalid");
            Build(path, "Invalid", md => md.Types.Last().Methods.Last().MethodSig.RetType = md.CorLibTypes.Int32);
            Stable();
            var mod = Find("Invalid");
            Assert.True((bool)Get(mod, "ErrorOnLoading"));
            Assert.False((bool)Get(mod, "Loaded"));
            Assert.False(Started(mod));
            Build(path, "Invalid");
            Stable();
            Assert.True(Active(mod));
            Assert.False((bool)Get(mod, "ErrorOnLoading"));
        }

        [Fact]
        public void Reload_SaveFailureKeepsCallbacksAndRunningImage()
        {
            Build(DllMod("Save"), "Save");
            Stable();
            var mod = Find("Save");
            var image = Get(mod, "Assembly");
            OnSaveGUI(mod, _ => throw new IOException("disk full"));
            Assert.False((bool)Call(mod, "Reload"));
            Assert.Same(image, Get(mod, "Assembly"));
            Assert.True(Active(mod));
            Assert.NotNull(Get(mod, "OnSaveGUI"));
            Assert.True((bool)Get(mod, "SaveFailed"));
        }

        [Fact]
        public void Unload_SettingsApiReportsWriteFailuresEvenWhenModDoesNotRethrow()
        {
            WriteMod("NoSpace");
            Stable();
            var mod = Find("NoSpace");
            Directory.CreateDirectory(Path.Combine(mods, "NoSpace", "Settings.xml"));
            var settingsType = umm.Assembly.GetType("UnityModManagerNet.UnityModManager+ModSettings");
            var settings = Activator.CreateInstance(settingsType);
            OnSaveGUI(mod, m => settingsType.GetMethod("Save", new[] { entryType }).Invoke(settings, new[] { m }));
            Assert.False((bool)Call(mod, "Unload"));
            Assert.True(Active(mod));
            Assert.True((bool)Get(mod, "SaveFailed"));
        }

        [Fact]
        public void Unload_SaveFailureInUnloadCallbackKeepsModRunningUntilSaveSucceeds()
        {
            WriteMod("SaveOnUnload");
            Stable();
            var mod = Find("SaveOnUnload");
            var path = Path.Combine(mods, "SaveOnUnload", "Settings.xml");
            Directory.CreateDirectory(path);
            var type = umm.GetNestedType("ModSettings");
            var settings = Activator.CreateInstance(type);
            void Save() => type.GetMethod("Save", new[] { entryType }).Invoke(settings, new[] { mod });
            OnUnload(mod, _ => { Save(); return true; });
            Assert.False((bool)Call(mod, "Unload"));
            Assert.True(Active(mod));
            Assert.True((bool)Get(mod, "SaveFailed"));
            Directory.Delete(path);
            Save();
            Assert.True((bool)Call(mod, "Unload"));
            Assert.False(Started(mod));
        }

        [Fact]
        public void Unload_RejectsReentrantActivationAndNotifiesListenersOnce()
        {
            Build(DllMod("Reenter"), "Reenter");
            Stable();
            var mod = Find("Reenter");
            OnUnload(mod, entry => { Activate(entry); return true; });
            var changes = 0;
            Action<object, bool> observe = (entry, enabled) => { if (entry == mod && !enabled) changes++; };
            var evt = umm.GetEvent("toggleModsListen");
            var listener = Delegate.CreateDelegate(evt.EventHandlerType, observe.Target, observe.Method);
            evt.AddEventHandler(null, listener);
            try
            {
                Assert.True((bool)Call(mod, "Unload"));
                Assert.False(Active(mod));
                Assert.False(Started(mod));
                Assert.False((bool)Get(mod, "Loaded"));
                Assert.Equal(1, changes);
            }
            finally { evt.RemoveEventHandler(null, listener); }
        }

        [Fact]
        public void Scan_DuplicateIdAndManualUnloadAfterRefusalCanRecover()
        {
            WriteMod("Repeat");
            Stable();
            var original = Find("Repeat");
            var alt = Directory.CreateDirectory(Path.Combine(mods, "alt")).FullName;
            File.Copy(Path.Combine(mods, "Repeat", "Info.json"), Path.Combine(alt, "Info.json"));
            Stable();
            Assert.Same(original, Find("Repeat"));
            OnUnload(original, _ => false);
            Directory.Delete(Path.Combine(mods, "Repeat"), true);
            Stable();
            Assert.True(Active(original));
            OnUnload(original, _ => true);
            Assert.True((bool)Call(original, "Unload"));
            Stable();
            Assert.NotSame(original, Find("Repeat"));
            Assert.True(Active(Find("Repeat")));
        }

        [Fact]
        public void Unload_RefusalRestoresPreviousImageEvenWhenDisabledAndDiskIsIncomplete()
        {
            WriteMod("Parent");
            var path = DllMod("Kid", ",\"Requirements\":[\"Parent\"]");
            Build(path, "Kid");
            Stable();
            var child = Find("Kid");
            Set(child, "Enabled", false);
            var original = Get(child, "Assembly");
            OnUnload(Find("Parent"), _ => false);
            File.WriteAllText(path, "");
            Assert.False((bool)Call(Find("Parent"), "Unload"));
            Assert.Same(original, Get(child, "Assembly"));
            Assert.True(Active(child));
            Assert.False((bool)Get(child, "Enabled"));
        }

        [Fact]
        public void Unload_FailedReactivationDoesNotStartDependent()
        {
            var lib = Entry("Broken");
            var child = Entry("NeedsBroken", "Broken");
            Activate(child);
            Func<object, bool, bool> toggle = (_, enable) => !enable;
            var field = entryType.GetField("OnToggle");
            field.SetValue(lib, Delegate.CreateDelegate(field.FieldType, toggle.Target, toggle.Method));
            OnUnload(lib, _ => false);
            Assert.False((bool)Call(lib, "Unload"));
            Assert.False(Active(lib));
            Assert.False(Active(child));
            Assert.False(Started(child));
        }

        [Fact]
        public void Scan_ReenablesAlreadyLoadedChildAfterItsRequirementReturns()
        {
            var param = umm.GetProperty("Params", Any).GetValue(null);
            var watching = param.GetType().GetField("HotReload");
            var previous = watching.GetValue(param);
            watching.SetValue(param, true);
            try
            {
                WriteMod("PausedLib");
                WriteMod("PausedChild", "PausedLib");
                Stable();
                var child = Find("PausedChild");
                var lib = Find("PausedLib");
                foreach (var item in new[] { child, lib })
                {
                    Set(item, "Enabled", false);
                    entryType.GetProperty("Active").SetValue(item, false);
                }
                Set(child, "Enabled", true);
                Activate(child);
                Assert.False(Active(child));
                Assert.False(Active(lib));
                Set(lib, "Enabled", true);
                Activate(lib);
                Stable();
                Assert.True(Active(child));
            }
            finally { watching.SetValue(param, previous); }
        }

        [Fact]
        public void Save_StandaloneRetryClearsFailureAndAllowsUnload()
        {
            WriteMod("DirectSave");
            Stable();
            var mod = Find("DirectSave");
            var path = Path.Combine(mods, "DirectSave", "Settings.xml");
            Directory.CreateDirectory(path);
            var type = umm.Assembly.GetType("UnityModManagerNet.UnityModManager+ModSettings");
            var settings = Activator.CreateInstance(type);
            void Save() => type.GetMethod("Save", new[] { entryType }).Invoke(settings, new[] { mod });
            Save();
            Assert.True((bool)Get(mod, "SaveFailed"));
            Assert.False((bool)Call(mod, "Unload"));
            Directory.Delete(path);
            Save();
            Assert.True(File.Exists(path));
            Assert.False((bool)Get(mod, "SaveFailed"));
            Assert.True((bool)Call(mod, "Unload"));
        }

        [Fact]
        public void ManualReenableRestoresDependentsOnlyWhenAllRequirementsAreReady()
        {
            WriteMod("Left");
            WriteMod("Right");
            WriteMod("Both", "Left", "Right");
            Stable();
            var left = Find("Left");
            var right = Find("Right");
            Assert.True((bool)Call(left, "Unload"));
            Set(left, "Enabled", false);
            Assert.True((bool)Call(right, "Unload"));
            Activate(right);
            Stable();
            Assert.False(Active(Find("Both")));
            Assert.False(Active(left));
            Set(left, "Enabled", true);
            Activate(left);
            Assert.True(Active(Find("Both")));
        }

        [Fact]
        public void Scan_ReinstalledLibraryRebindsExistingAndNewConsumers()
        {
            void Consumer(string id)
            {
                Build(DllMod(id, ",\"Requirements\":[\"Api\"]"), id, md =>
                {
                    var api = new dnlib.DotNet.TypeRefUser(md, "", "Late",
                        new dnlib.DotNet.AssemblyRefUser("Api", new Version(1, 0, 0, 0)));
                    var getter = new dnlib.DotNet.MemberRefUser(md, "Value",
                        dnlib.DotNet.MethodSig.CreateStatic(md.CorLibTypes.Boolean), api);
                    var read = new dnlib.DotNet.MethodDefUser("Read", dnlib.DotNet.MethodSig.CreateStatic(md.CorLibTypes.Boolean),
                        dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
                    read.Body = new dnlib.DotNet.Emit.CilBody();
                    read.Body.Instructions.Add(dnlib.DotNet.Emit.OpCodes.Call.ToInstruction(getter));
                    read.Body.Instructions.Add(dnlib.DotNet.Emit.OpCodes.Ret.ToInstruction());
                    md.Types.Last().Methods.Add(read);
                });
            }
            bool Read(string id) => (bool)((Assembly)Get(Find(id), "Assembly")).GetType("Late").GetMethod("Read").Invoke(null, null);
            void Library(bool value)
            {
                Build(DllMod("Api"), "Api", md =>
                {
                    var method = new dnlib.DotNet.MethodDefUser("Value", dnlib.DotNet.MethodSig.CreateStatic(md.CorLibTypes.Boolean),
                        dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
                    method.Body = new dnlib.DotNet.Emit.CilBody();
                    method.Body.Instructions.Add((value ? dnlib.DotNet.Emit.OpCodes.Ldc_I4_1 : dnlib.DotNet.Emit.OpCodes.Ldc_I4_0).ToInstruction());
                    method.Body.Instructions.Add(dnlib.DotNet.Emit.OpCodes.Ret.ToInstruction());
                    md.Types.Last().Methods.Add(method);
                });
            }
            Library(false);
            Consumer("Existing");
            Stable();
            Assert.True(Active(Find("Existing")));
            Assert.False(Read("Existing"));
            Directory.Delete(Path.Combine(mods, "Api"), true);
            Stable();
            Library(true);
            Consumer("New");
            Stable();
            Assert.True(Active(Find("Api")));
            Assert.True(Active(Find("Existing")));
            Assert.True(Read("Existing"));
            Assert.True(Active(Find("New")));
            Assert.True(Read("New"));
        }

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
