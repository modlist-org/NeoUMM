using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using dnlib.DotNet;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

// Top-level test plugin fixtures scanned by dnlib in PluginScannerTests.
namespace BepInEx.Il2Cpp.Tests.Fixtures
{
    public abstract class IntermediatePluginBase : BasePlugin { }

    [BepInPlugin("com.test.sample", "Sample Plugin", "1.2.3-beta.1")]
    [BepInDependency("com.test.core", ">=1.0.0")]
    [BepInDependency("com.test.optional", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInIncompatibility("com.test.bad")]
    [BepInProcess("MyGame.exe")]
    public class SamplePlugin : BasePlugin
    {
        public static bool Loaded { get; set; }
        public string CtorGuid { get; }
        public string CtorLocation { get; }

        public SamplePlugin()
        {
            CtorGuid = Info.Metadata.GUID;
            CtorLocation = Info.Location;
        }

        public override void Load() => Loaded = true;
    }

    [BepInPlugin("com.test.derived", "Derived Plugin", "2.0.0")]
    public class DerivedPlugin : IntermediatePluginBase
    {
        public override void Load() { }
    }

    [BepInPlugin("com.test.throwing", "Throwing Plugin", "1.0.0")]
    public class ThrowingPlugin : BasePlugin
    {
        public override void Load() => throw new InvalidOperationException("boom on load");
    }

    [BepInPlugin("bad guid with spaces", "Bad Guid", "1.0.0")]
    public class InvalidGuidPlugin : BasePlugin
    {
        public override void Load() { }
    }

    [BepInPlugin("com.test.notplugin", "Not A Plugin", "1.0.0")]
    public class PlainObjectWithAttr
    {
    }

    [BepInPlugin("com.test.abstract", "Abstract Plugin", "1.0.0")]
    public abstract class AbstractPlugin : BasePlugin { }
}

namespace BepInEx.Il2Cpp.Tests
{
    using BepInEx.Il2Cpp.Tests.Fixtures;

    public class HostContractTests
    {
        [Fact]
        public void HostExposesExactReflectionContract()
        {
            var hostType = typeof(Host);
            var start = hostType.GetMethod("Start", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            Assert.NotNull(start);
            var startParams = start.GetParameters().Select(p => p.ParameterType).ToArray();
            Assert.Equal(new[]
            {
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(List<string>),
                typeof(Func<string, bool>),
                typeof(Action<int, string, string>),
            }, startParams);

            var getLoaded = hostType.GetMethod("GetLoadedPlugins", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            Assert.NotNull(getLoaded);
            Assert.Equal(typeof(Tuple<string, string, string>[]), getLoaded.ReturnType);
            Assert.Empty(getLoaded.GetParameters());

            var getFailed = hostType.GetMethod("GetFailedPlugins", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            Assert.NotNull(getFailed);
            Assert.Equal(typeof(Tuple<string, string, string, string, string>[]), getFailed.ReturnType);
            Assert.Empty(getFailed.GetParameters());
        }
    }

    public class ConfigFileTests : IDisposable
    {
        readonly string _tempDir;

        public ConfigFileTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "neoumm-bepinex6-cfg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        enum TestMode { Low, Medium, High }

        [Flags]
        enum TestFlags { None = 0, A = 1, B = 2 }

        [Fact]
        public void RoundTripClampingEventsAndOrphans()
        {
            var cfgPath = Path.Combine(_tempDir, "com.test.cfg");
            File.WriteAllText(cfgPath, "[Legacy]\nUnboundKey = preserved_value\n[General]\nCount = 999\n");

            var meta = new BepInPlugin("com.test.cfg", "Cfg Test", "1.0.0");
            var cfg = new ConfigFile(cfgPath, false, meta);

            var changed = new List<string>();
            cfg.SettingChanged += (_, e) => changed.Add(e.ChangedSetting.Definition.Key);

            var count = cfg.Bind("General", "Count", 5, new ConfigDescription("Clamped count", new AcceptableValueRange<int>(1, 10)));
            var mode = cfg.Bind("General", "Mode", TestMode.Medium, "Mode setting");
            var flags = cfg.Bind("General", "Flags", TestFlags.A | TestFlags.B, "Flags setting");
            var choice = cfg.Bind("General", "Choice", "alpha", new ConfigDescription("Choice", new AcceptableValueList<string>("alpha", "beta")));
            var text = cfg.Bind("General", "WinPath", @"C:\Games\MyGame", "Path");
            var escaped = cfg.Bind("General", "Notes", "line1\nline2", "Notes");
            var ratio = cfg.Bind("General", "Ratio", 2.5f, "Ratio");
            var enabled = cfg.Bind("General", "Enabled", true, "Enabled");

            Assert.Equal(10, count.Value); // 999 clamped to MaxValue 10
            choice.Value = "invalid";
            Assert.Equal("alpha", choice.Value); // clamped to AcceptableValues[0]
            choice.Value = "beta";
            Assert.Equal("beta", choice.Value);
            Assert.Contains("Choice", changed);

            cfg.Save();

            // Reload into a fresh ConfigFile and verify all values + preserved orphan.
            var reloaded = new ConfigFile(cfgPath, false, meta);
            Assert.Equal(10, reloaded.Bind("General", "Count", 1, new ConfigDescription("", new AcceptableValueRange<int>(1, 10))).Value);
            Assert.Equal(TestMode.Medium, reloaded.Bind("General", "Mode", TestMode.Low).Value);
            Assert.Equal(TestFlags.A | TestFlags.B, reloaded.Bind("General", "Flags", TestFlags.None).Value);
            Assert.Equal("beta", reloaded.Bind("General", "Choice", "alpha", new ConfigDescription("", new AcceptableValueList<string>("alpha", "beta"))).Value);
            Assert.Equal(@"C:\Games\MyGame", reloaded.Bind("General", "WinPath", "").Value);
            Assert.Equal("line1\nline2", reloaded.Bind("General", "Notes", "").Value);
            Assert.Equal(2.5f, reloaded.Bind("General", "Ratio", 0f).Value);
            Assert.True(reloaded.Bind("General", "Enabled", false).Value);
            Assert.Equal("preserved_value", reloaded.Bind("Legacy", "UnboundKey", "default").Value);
        }
    }

    public class ChainloaderResolutionTests
    {
        static PluginInfo MakePlugin(
            string guid,
            string version = "1.0.0",
            BepInDependency[] deps = null,
            BepInIncompatibility[] incompats = null,
            BepInProcess[] procs = null)
        {
            return new PluginInfo
            {
                Metadata = new BepInPlugin(guid, guid, version),
                Dependencies = deps ?? Array.Empty<BepInDependency>(),
                Incompatibilities = incompats ?? Array.Empty<BepInIncompatibility>(),
                Processes = procs ?? Array.Empty<BepInProcess>(),
            };
        }

        [Fact]
        public void ResolvesDependenciesInTopologicalOrderAndPicksNewestVersion()
        {
            Paths.Set("/game/MyGame.exe", "/game", "/game/interop", "/game/BepInEx");
            var chainloader = new IL2CPPChainloader();
            var loadOrder = new List<string>();

            var list = new List<PluginInfo>
            {
                MakePlugin("com.b", "1.0.0", deps: new[] { new BepInDependency("com.a", ">=1.5.0") }),
                MakePlugin("com.a", "1.0.0"),
                MakePlugin("com.a", "2.0.0"),
                MakePlugin("com.c", "1.0.0", deps: new[] { new BepInDependency("com.missing.soft", BepInDependency.DependencyFlags.SoftDependency) }),
            };

            chainloader.Resolve(list, info => { loadOrder.Add($"{info.Metadata.GUID}@{info.Metadata.Version}"); return true; });

            Assert.Equal(new[] { "com.a@2.0.0", "com.b@1.0.0", "com.c@1.0.0" }, loadOrder);
            Assert.Empty(chainloader.Failed);
        }

        [Fact]
        public void HandlesProcessFilterIncompatibilityCycleMissingAndFailedDeps()
        {
            Paths.Set("/game/MyGame.exe", "/game", "/game/interop", "/game/BepInEx");
            var chainloader = new IL2CPPChainloader();
            var loaded = new List<string>();

            var list = new List<PluginInfo>
            {
                MakePlugin("com.good", "1.0.0", procs: new[] { new BepInProcess("mygame") }),
                MakePlugin("com.wrongproc", "1.0.0", procs: new[] { new BepInProcess("OtherGame.exe") }),
                MakePlugin("com.present", "1.0.0"),
                MakePlugin("com.incompat", "1.0.0", incompats: new[] { new BepInIncompatibility("com.present") }),
                MakePlugin("com.cycle1", "1.0.0", deps: new[] { new BepInDependency("com.cycle2") }),
                MakePlugin("com.cycle2", "1.0.0", deps: new[] { new BepInDependency("com.cycle1") }),
                MakePlugin("com.missingdep", "1.0.0", deps: new[] { new BepInDependency("com.nope", "2.0.0") }),
                MakePlugin("com.failsload", "1.0.0"),
                MakePlugin("com.needsfailed", "1.0.0", deps: new[] { new BepInDependency("com.failsload") }),
            };

            chainloader.Resolve(list, info =>
            {
                if (info.Metadata.GUID == "com.failsload")
                {
                    chainloader.Failed.Add(new FailedPlugin(info, "{{name}}", "init error"));
                    return false;
                }
                loaded.Add(info.Metadata.GUID);
                return true;
            });

            Assert.Contains("com.good", loaded);
            Assert.Contains("com.present", loaded);
            Assert.DoesNotContain("com.wrongproc", loaded);
            Assert.DoesNotContain("com.incompat", loaded);
            Assert.DoesNotContain("com.cycle1", loaded);
            Assert.DoesNotContain("com.cycle2", loaded);
            Assert.DoesNotContain("com.missingdep", loaded);
            Assert.DoesNotContain("com.needsfailed", loaded);

            Assert.Contains(chainloader.Failed, f => f.Info.Metadata.GUID == "com.incompat" && f.ProblemKey == "plugin.incompatible" && f.ProblemArg == "com.present");
            Assert.Contains(chainloader.Failed, f => f.Info.Metadata.GUID == "com.cycle1" && f.ProblemKey == "plugin.dependency");
            Assert.Contains(chainloader.Failed, f => f.Info.Metadata.GUID == "com.cycle2" && f.ProblemKey == "plugin.dependency");
            Assert.Contains(chainloader.Failed, f => f.Info.Metadata.GUID == "com.missingdep" && f.ProblemKey == "plugin.missing" && f.ProblemArg == "com.nope v2.0.0+");
            Assert.Contains(chainloader.Failed, f => f.Info.Metadata.GUID == "com.needsfailed" && f.ProblemKey == "plugin.dependency");
        }
    }

    public class PluginScannerAndLoadTests
    {
        [Fact]
        public void DnlibScannerFindsValidBasePluginSubclassesAndIgnoresInvalidOnes()
        {
            var assemblyPath = typeof(SamplePlugin).Assembly.Location;
            var found = PluginScanner.ScanAssembly(assemblyPath);

            var sample = Assert.Single(found, p => p.Metadata.GUID == "com.test.sample");
            Assert.Equal("Sample Plugin", sample.Metadata.Name);
            Assert.Equal(new Version(1, 2, 3), sample.Metadata.Version);
            Assert.Equal(typeof(SamplePlugin).FullName, sample.TypeName);
            Assert.Equal(2, sample.Dependencies.Count());
            Assert.Contains(sample.Dependencies, d => d.DependencyGUID == "com.test.core" && d.MinimumVersion == new Version(1, 0, 0) && d.Flags == BepInDependency.DependencyFlags.HardDependency);
            Assert.Contains(sample.Dependencies, d => d.DependencyGUID == "com.test.optional" && d.Flags == BepInDependency.DependencyFlags.SoftDependency);
            Assert.Single(sample.Incompatibilities, i => i.IncompatibilityGUID == "com.test.bad");
            Assert.Single(sample.Processes, p => p.ProcessName == "MyGame.exe");

            Assert.Single(found, p => p.Metadata.GUID == "com.test.derived");
            Assert.Single(found, p => p.Metadata.GUID == "com.test.throwing");

            Assert.DoesNotContain(found, p => p.Metadata.GUID == "bad guid with spaces");
            Assert.DoesNotContain(found, p => p.Metadata.GUID == "com.test.notplugin");
            Assert.DoesNotContain(found, p => p.Metadata.GUID == "com.test.abstract");
        }

        [Fact]
        public void DnlibScannerRejectsBepInEx5BaseUnityPluginAssembly()
        {
            var tmpDll = Path.Combine(Path.GetTempPath(), "neoumm-bep5-test-" + Guid.NewGuid().ToString("N") + ".dll");
            try
            {
                var module = new ModuleDefUser("Bep5Dummy.dll");
                var asm = new AssemblyDefUser("Bep5Dummy", new Version(1, 0, 0, 0));
                asm.Modules.Add(module);

                var bep5Ref = new AssemblyRefUser(new UTF8String("BepInEx"), new Version(5, 4, 23, 0));
                var baseUnityPluginRef = new TypeRefUser(module, "BepInEx", "BaseUnityPlugin", bep5Ref);
                var bepInPluginRef = new TypeRefUser(module, "BepInEx", "BepInPlugin", bep5Ref);
                var strSig = module.CorLibTypes.String;
                var attrCtor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, strSig, strSig, strSig), bepInPluginRef);

                var pluginType = new TypeDefUser("Dummy", "LegacyPlugin", baseUnityPluginRef)
                {
                    Attributes = dnlib.DotNet.TypeAttributes.Public | dnlib.DotNet.TypeAttributes.Class
                };
                var attr = new CustomAttribute(attrCtor);
                attr.ConstructorArguments.Add(new CAArgument(strSig, new UTF8String("com.legacy.mod")));
                attr.ConstructorArguments.Add(new CAArgument(strSig, new UTF8String("Legacy Mod")));
                attr.ConstructorArguments.Add(new CAArgument(strSig, new UTF8String("1.0.0")));
                pluginType.CustomAttributes.Add(attr);
                module.Types.Add(pluginType);
                module.Write(tmpDll);

                var found = PluginScanner.ScanAssembly(tmpDll);
                Assert.Empty(found);
            }
            finally
            {
                try { File.Delete(tmpDll); } catch { }
            }
        }

        [Fact]
        public void DiscoverLoadsFromModFoldersOnlyAndPluginPathPointsToMods()
        {
            var tmpRoot = Path.Combine(Path.GetTempPath(), "neoumm-bep6-disc-" + Guid.NewGuid().ToString("N"));
            var modDir = Path.Combine(tmpRoot, "Mods", "Sample");
            var legacyDir = Path.Combine(tmpRoot, "BepInEx", "plugins", "Legacy");
            Directory.CreateDirectory(modDir);
            Directory.CreateDirectory(legacyDir);
            try
            {
                Paths.Set("/game/MyGame.exe", tmpRoot, tmpRoot, Path.Combine(tmpRoot, "BepInEx"));
                Assert.Equal(Path.Combine(tmpRoot, "Mods"), Paths.PluginPath);

                var src = typeof(SamplePlugin).Assembly.Location;
                File.Copy(src, Path.Combine(modDir, "Sample.dll"));
                File.Copy(src, Path.Combine(legacyDir, "Legacy.dll"));

                var found = PluginScanner.Discover(new[] { modDir }, _ => true);
                Assert.NotEmpty(found);
                Assert.All(found, p => Assert.StartsWith(modDir, p.Location, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        [Fact]
        public void LoadPluginInstantiatesCallsLoadAndReportsViaHostTuples()
        {
            var tmpRoot = Path.Combine(Path.GetTempPath(), "neoumm-bep6-run-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);
            try
            {
                Paths.Set("/game/MyGame.exe", tmpRoot, tmpRoot, Path.Combine(tmpRoot, "BepInEx"));
                var chainloader = new IL2CPPChainloader();
                IL2CPPChainloader.Instance = chainloader;

                var scanned = PluginScanner.ScanAssembly(typeof(SamplePlugin).Assembly.Location);
                var sample = scanned.Single(p => p.Metadata.GUID == "com.test.sample");
                var throwing = scanned.Single(p => p.Metadata.GUID == "com.test.throwing");

                SamplePlugin.Loaded = false;
                Assert.True(chainloader.LoadPlugin(sample));
                Assert.True(SamplePlugin.Loaded);
                var sampleInstance = Assert.IsType<SamplePlugin>(sample.Instance);
                Assert.Equal("com.test.sample", sampleInstance.CtorGuid);
                Assert.Equal(sample.Location, sampleInstance.CtorLocation);

                // Standalone construction without Chainloader entry falls back to a fresh PluginInfo.
                IL2CPPChainloader.Instance = new IL2CPPChainloader();
                var standalone = new SamplePlugin();
                Assert.NotNull(standalone.Info);
                Assert.Equal("com.test.sample", standalone.CtorGuid);
                Assert.Same(standalone, standalone.Info.Instance);
                IL2CPPChainloader.Instance = chainloader;

                Assert.False(chainloader.LoadPlugin(throwing));

                var loaded = Host.GetLoadedPlugins();
                var loadedItem = Assert.Single(loaded);
                Assert.Equal(Tuple.Create("Sample Plugin", "1.2.3", "com.test.sample"), loadedItem);

                var failed = Host.GetFailedPlugins();
                var failedItem = Assert.Single(failed);
                Assert.Equal("Throwing Plugin", failedItem.Item1);
                Assert.Equal("1.0.0", failedItem.Item2);
                Assert.Equal("com.test.throwing", failedItem.Item3);
                Assert.Equal("{{name}}", failedItem.Item4);
                Assert.Equal("boom on load", failedItem.Item5);
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }
    }

    public class LoggingAndThreadingTests
    {
        sealed class CaptureListener : ILogListener
        {
            private readonly object _gate = new object();
            private readonly List<LogEventArgs> _events = new List<LogEventArgs>();
            public LogEventArgs[] Events { get { lock (_gate) return _events.ToArray(); } }
            public void LogEvent(object sender, LogEventArgs eventArgs) { lock (_gate) _events.Add(eventArgs); }
            public void Dispose() { }
        }

        [Fact]
        public void ManualLogSourceForwardsToLoggerListeners()
        {
            var listener = new CaptureListener();
            Logger.Listeners.Add(listener);
            try
            {
                var source = Logger.CreateLogSource("TestSource");
                source.LogWarning("warn-msg");
                Assert.Contains(listener.Events, e => e.Source.SourceName == "TestSource" && e.Level == LogLevel.Warning && (string)e.Data == "warn-msg");
                Logger.Sources.Remove(source);
            }
            finally
            {
                Logger.Listeners.Remove(listener);
            }
        }

        [Fact]
        public async Task ThreadingHelperRunsQueuedActionsOnUpdateAndHandlesExceptions()
        {
            var helper = ThreadingHelper.Instance;
            helper.InitializeMainThread();
            Assert.False(helper.InvokeRequired);

            var invokedFromBg = await Task.Run(() => helper.InvokeRequired);
            Assert.True(invokedFromBg);

            var ran = false;
            helper.StartSyncInvoke(() => throw new Exception("swallowed"));
            helper.StartSyncInvoke(() => ran = true);
            helper.Update();

            Assert.True(ran);
        }

        [Fact]
        public void PluginResolverTreatsTwoPartAndThreePartVersionsAsEqual()
        {
            var dep = new PluginInfo
            {
                Metadata = new BepInPlugin("com.test.dep", "Dep", "1.0"),
                Dependencies = Array.Empty<BepInDependency>(),
                Incompatibilities = Array.Empty<BepInIncompatibility>(),
                Processes = Array.Empty<BepInProcess>(),
            };
            var consumer = new PluginInfo
            {
                Metadata = new BepInPlugin("com.test.consumer", "Consumer", "1.0.0"),
                Dependencies = new[] { new BepInDependency("com.test.dep", ">=1.0.0") },
                Incompatibilities = Array.Empty<BepInIncompatibility>(),
                Processes = Array.Empty<BepInProcess>(),
            };

            var loaded = new List<string>();
            var chainloader = new IL2CPPChainloader();
            chainloader.Resolve(new List<PluginInfo> { consumer, dep }, info =>
            {
                loaded.Add(info.Metadata.GUID);
                return true;
            });

            Assert.Equal(new[] { "com.test.dep", "com.test.consumer" }, loaded);
            Assert.Empty(chainloader.DependencyErrors);
            Assert.Empty(chainloader.Failed);
        }
    }
}
