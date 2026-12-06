using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using MelonLoader;
using Xunit;
using Xunit.Abstractions;

namespace Il2CppRuntime.Tests
{
    public class PerformanceOptimizationTests : IClassFixture<UmmAssemblyFixture>
    {
        private readonly Assembly _umm;
        private readonly ITestOutputHelper _output;

        public PerformanceOptimizationTests(UmmAssemblyFixture fixture, ITestOutputHelper output)
        {
            _umm = fixture.UmmAssembly;
            _output = output;
        }

        private Type UmmType(string fullName) => _umm.GetType(fullName, throwOnError: true)!;

        // ------------------------------------------------------------------
        // 1. TinyJson (JSONParser.FromJson / JSONWriter.ToJson)
        // ------------------------------------------------------------------

        public enum SampleKind { Alpha = 0, Beta = 1, Gamma = 2 }

        public struct SamplePoint
        {
            public int X;
            public int Y;
        }

        public class NestedNode
        {
            public string Name;
            public SampleKind Kind;
            public SamplePoint Point;
            public List<int> Numbers;
            public Dictionary<string, string> Tags;
            public NestedNode Child;
        }

        [Fact]
        public void TinyJson_CorrectnessEdgeCasesPoolReuseAndThroughput()
        {
            var parserType = UmmType("TinyJson.JSONParser");
            var writerType = UmmType("TinyJson.JSONWriter");
            var fromJsonGeneric = parserType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static)!;
            var toJson = writerType.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static)!;

            var fromJsonNode = fromJsonGeneric.MakeGenericMethod(typeof(NestedNode));
            var fromJsonString = fromJsonGeneric.MakeGenericMethod(typeof(string));
            var fromJsonDict = fromJsonGeneric.MakeGenericMethod(typeof(Dictionary<string, object>));

            // Escaped strings & unicode \uXXXX
            var escaped = (string)fromJsonString.Invoke(null, new object[] { "\"line1\\nline2\\t\\\"q\\\"\\\\slash\\/\\u0041\\u03A9\"" })!;
            Assert.Equal("line1\nline2\t\"q\"\\slash/A\u03A9", escaped);

            // Unescaped fast-path string
            var plain = (string)fromJsonString.Invoke(null, new object[] { "\"fast_path_plain_ascii_12345\"" })!;
            Assert.Equal("fast_path_plain_ascii_12345", plain);

            // Deeply nested object with arrays, dicts, structs, enums, nulls
            var original = new NestedNode
            {
                Name = "root",
                Kind = SampleKind.Gamma,
                Point = new SamplePoint { X = 10, Y = -20 },
                Numbers = new List<int> { 1, 2, 3, 42 },
                Tags = new Dictionary<string, string> { ["plain"] = "value", ["esc\"key"] = "a\nb" },
                Child = new NestedNode
                {
                    Name = "level1",
                    Kind = SampleKind.Beta,
                    Point = new SamplePoint { X = 3, Y = 4 },
                    Numbers = new List<int>(),
                    Tags = null,
                    Child = new NestedNode { Name = "level2", Kind = SampleKind.Alpha, Child = null }
                }
            };

            var serialized = (string)toJson.Invoke(null, new object[] { original })!;
            var parsed = (NestedNode)fromJsonNode.Invoke(null, new object[] { serialized })!;

            Assert.Equal("root", parsed.Name);
            Assert.Equal(SampleKind.Gamma, parsed.Kind);
            Assert.Equal(10, parsed.Point.X);
            Assert.Equal(-20, parsed.Point.Y);
            Assert.Equal(new[] { 1, 2, 3, 42 }, parsed.Numbers);
            Assert.Equal("value", parsed.Tags["plain"]);
            Assert.Equal("a\nb", parsed.Tags["esc\"key"]);
            Assert.NotNull(parsed.Child);
            Assert.Equal("level1", parsed.Child.Name);
            Assert.Equal(SampleKind.Beta, parsed.Child.Kind);
            Assert.Null(parsed.Child.Tags);
            Assert.NotNull(parsed.Child.Child);
            Assert.Equal("level2", parsed.Child.Child.Name);
            Assert.Null(parsed.Child.Child.Child);

            // Deeply nested anonymous JSON (12 levels)
            var deepJson = string.Concat(Enumerable.Repeat("{\"a\":[", 12)) + "99" + string.Concat(Enumerable.Repeat("]}", 12));
            var deepObj = (Dictionary<string, object>)fromJsonDict.Invoke(null, new object[] { deepJson })!;
            object cur = deepObj;
            for (var i = 0; i < 12; i++)
            {
                var d = Assert.IsType<Dictionary<string, object>>(cur);
                var arr = Assert.IsType<List<object>>(d["a"]);
                cur = arr[0];
            }
            Assert.Equal(99, Convert.ToInt32(cur));

            // Pool reuse + throughput check (5,000 round-trips)
            const int iterations = 5000;
            // Warmup
            for (var i = 0; i < 50; i++)
            {
                var s = (string)toJson.Invoke(null, new object[] { original })!;
                _ = fromJsonNode.Invoke(null, new object[] { s });
            }

            var sw = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                var s = (string)toJson.Invoke(null, new object[] { original })!;
                var p = (NestedNode)fromJsonNode.Invoke(null, new object[] { s })!;
                if (i % 1000 == 0)
                {
                    Assert.Equal("root", p.Name);
                    Assert.Equal("level2", p.Child.Child.Name);
                }
            }
            sw.Stop();
            var opsPerSec = iterations / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);
            _output.WriteLine($"TinyJson round-trip: {iterations} ops in {sw.ElapsedMilliseconds} ms ({opsPerSec:N0} ops/s)");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"TinyJson too slow: {sw.Elapsed}");
        }

        // ------------------------------------------------------------------
        // 2. Utils.ParseVersion
        // ------------------------------------------------------------------

        [Fact]
        public void ParseVersion_EdgeCasesAndThroughput()
        {
            var ummType = UmmType("UnityModManagerNet.UnityModManager");
            var parseVersionMethod = ummType.GetMethod("ParseVersion", BindingFlags.Public | BindingFlags.Static)!;
            var parseVersion = (Func<string, Version>)Delegate.CreateDelegate(typeof(Func<string, Version>), parseVersionMethod);

            // Standard semver, pre-release, build metadata, 1-4 segments
            Assert.Equal(new Version(1, 2, 3), parseVersion("1.2.3"));
            Assert.Equal(new Version(1, 2, 3), parseVersion("1.2.3-beta"));
            Assert.Equal(new Version(1, 2, 3), parseVersion("1.2.3-rc.1+build.42"));
            Assert.Equal(new Version(1, 2, 3), parseVersion("1.2.3+abc"));
            Assert.Equal(new Version(5, 0), parseVersion("5"));
            Assert.Equal(new Version(2, 0), parseVersion("2.0"));
            Assert.Equal(new Version(1, 2, 3, 4), parseVersion("1.2.3.4"));
            Assert.Equal(new Version(1, 2), parseVersion("v1.2"));

            // Invalid / empty / non-digit / overflow inputs
            Assert.Equal(new Version(), parseVersion(null));
            Assert.Equal(new Version(), parseVersion(""));
            Assert.Equal(new Version(0, 0), parseVersion("not-a-version"));
            Assert.Equal(new Version(0, 1), parseVersion("999999999999999999.1"));

            // Throughput check (50,000 calls)
            var samples = new[] { "1.2.3", "1.2.3-beta.1", "2.0+meta", "10.20.30.40", "v3.4.5", "" };
            for (var i = 0; i < 100; i++)
                _ = parseVersion(samples[i % samples.Length]);

            const int iterations = 50000;
            var sw = Stopwatch.StartNew();
            var checksum = 0;
            for (var i = 0; i < iterations; i++)
                checksum += parseVersion(samples[i % samples.Length]).Major;
            sw.Stop();

            Assert.True(checksum > 0);
            var opsPerSec = iterations / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);
            _output.WriteLine($"ParseVersion: {iterations} ops in {sw.ElapsedMilliseconds} ms ({opsPerSec:N0} ops/s)");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"ParseVersion too slow: {sw.Elapsed}");
        }

        // ------------------------------------------------------------------
        // 3. BepInExPlugins marker scan & ModFolders
        // ------------------------------------------------------------------

        [Fact]
        public void BepInExPlugins_MarkerScan_ChunkBoundaryNativePeSkipAndInfoJson()
        {
            var ummType = UmmType("UnityModManagerNet.UnityModManager");
            var bepinType = ummType.GetNestedType("BepInExPlugins", BindingFlags.NonPublic)!;
            var isPluginMethod = bepinType.GetMethod("IsPlugin", BindingFlags.NonPublic | BindingFlags.Static)!;
            var modFoldersMethod = bepinType.GetMethod("ModFolders", BindingFlags.NonPublic | BindingFlags.Static)!;
            var modFoldersField = bepinType.GetField("modFolders", BindingFlags.NonPublic | BindingFlags.Static)!;
            var modsPathProp = ummType.GetProperty("modsPath", BindingFlags.Public | BindingFlags.Static)!;

            var tempDir = Path.Combine(Path.GetTempPath(), "neoumm-bepin-scan-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevModsPath = modsPathProp.GetValue(null);
            var prevModFolders = modFoldersField.GetValue(null);
            try
            {
                var marker = Encoding.ASCII.GetBytes("BepInPlugin\0");

                // 1) Chunk-boundary marker match: place marker spanning the 65536-byte boundary
                var boundaryDll = Path.Combine(tempDir, "boundary.dll");
                var boundaryBytes = new byte[70000];
                Array.Copy(marker, 0, boundaryBytes, 65531, marker.Length); // 5 bytes in chunk 0, 7 bytes in chunk 1
                File.WriteAllBytes(boundaryDll, boundaryBytes);
                Assert.True((bool)isPluginMethod.Invoke(null, new object[] { boundaryDll })!);

                // 2) Native PE32+ fast-skip: valid MZ + PE32+ header with CLR dir (RVA=0, Size=0) + marker later
                var nativeDll = Path.Combine(tempDir, "native.dll");
                var nativeBytes = BuildMinimalPe(is64Bit: true, hasClr: false, size: 4096);
                Array.Copy(marker, 0, nativeBytes, 1024, marker.Length);
                File.WriteAllBytes(nativeDll, nativeBytes);
                Assert.False((bool)isPluginMethod.Invoke(null, new object[] { nativeDll })!);

                // 3) Managed PE32+ (non-zero CLR dir) with marker matches true
                var managedDll = Path.Combine(tempDir, "managed.dll");
                var managedBytes = BuildMinimalPe(is64Bit: true, hasClr: true, size: 4096);
                Array.Copy(marker, 0, managedBytes, 1024, marker.Length);
                File.WriteAllBytes(managedDll, managedBytes);
                Assert.True((bool)isPluginMethod.Invoke(null, new object[] { managedDll })!);

                // 4) Non-matching file
                var plainDll = Path.Combine(tempDir, "plain.dll");
                File.WriteAllBytes(plainDll, new byte[4096]);
                Assert.False((bool)isPluginMethod.Invoke(null, new object[] { plainDll })!);

                // 5) ModFolders() skips Info.json folders and includes BepInEx plugin folders
                var modsRoot = Path.Combine(tempDir, "Mods");
                var ummModDir = Path.Combine(modsRoot, "UmmMod");
                var bepinModDir = Path.Combine(modsRoot, "BepInMod");
                var disabledDir = Path.Combine(modsRoot, "~SkippedMod");
                Directory.CreateDirectory(ummModDir);
                Directory.CreateDirectory(bepinModDir);
                Directory.CreateDirectory(disabledDir);

                File.WriteAllText(Path.Combine(ummModDir, "Info.json"), "{\"Id\":\"UmmMod\"}");
                File.Copy(managedDll, Path.Combine(ummModDir, "Plugin.dll"));
                File.Copy(managedDll, Path.Combine(bepinModDir, "Plugin.dll"));
                File.Copy(managedDll, Path.Combine(disabledDir, "Plugin.dll"));

                modsPathProp.SetValue(null, modsRoot);
                modFoldersField.SetValue(null, null);
                var folders = (List<string>)modFoldersMethod.Invoke(null, null)!;
                Assert.Single(folders);
                Assert.Equal(bepinModDir, folders[0]);
            }
            finally
            {
                modsPathProp.SetValue(null, prevModsPath);
                modFoldersField.SetValue(null, prevModFolders);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private static byte[] BuildMinimalPe(bool is64Bit, bool hasClr, int size)
        {
            var data = new byte[size];
            data[0] = (byte)'M';
            data[1] = (byte)'Z';
            var peOffset = 0x80;
            BitConverter.GetBytes(peOffset).CopyTo(data, 0x3C);
            data[peOffset] = (byte)'P';
            data[peOffset + 1] = (byte)'E';
            var optOffset = peOffset + 24;
            BitConverter.GetBytes((ushort)(is64Bit ? 0x20B : 0x10B)).CopyTo(data, optOffset);
            if (hasClr)
            {
                var clrOffset = optOffset + (is64Bit ? 224 : 208);
                BitConverter.GetBytes(0x2000u).CopyTo(data, clrOffset);
                BitConverter.GetBytes(0x48u).CopyTo(data, clrOffset + 4);
            }
            return data;
        }

        // ------------------------------------------------------------------
        // 4. BepInEx ConfigFile.Bind<T> & KeyboardShortcut
        // ------------------------------------------------------------------

        [Fact]
        public void BepInEx_ConfigFileBindAndKeyboardShortcut()
        {
            var bepinDir = TestPaths.Get("BepInExNet35Dir");
            var libDir = TestPaths.Get("LibDir");
            var alc = new AssemblyLoadContext("bepin-perf-test", isCollectible: true);
            var tempDir = Path.Combine(Path.GetTempPath(), "neoumm-bepin-cfg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                alc.Resolving += (ctx, name) =>
                {
                    if (name.Name == "mscorlib")
                        return AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("mscorlib"));
                    var p1 = Path.Combine(bepinDir, name.Name + ".dll");
                    if (File.Exists(p1)) return ctx.LoadFromAssemblyPath(p1);
                    var p2 = Path.Combine(libDir, name.Name + ".dll");
                    if (File.Exists(p2)) return ctx.LoadFromAssemblyPath(p2);
                    return null;
                };

                var bepinAsm = alc.LoadFromAssemblyPath(Path.Combine(bepinDir, "BepInEx.dll"));
                var unityAsm = alc.LoadFromAssemblyPath(Path.Combine(libDir, "UnityEngine.dll"));
                var configFileType = bepinAsm.GetType("BepInEx.Configuration.ConfigFile", throwOnError: true)!;
                var settingChangedEvent = configFileType.GetEvent("SettingChanged")!;
                var bindMethod = configFileType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .First(m => m.Name == "Bind" && m.IsGenericMethod && m.GetParameters().Length == 4
                                && m.GetParameters()[0].ParameterType == typeof(string)
                                && m.GetParameters()[3].ParameterType == typeof(string));
                var bindInt = bindMethod.MakeGenericMethod(typeof(int));

                // Pre-populate a .cfg with an orphaned non-default value
                var cfgPath = Path.Combine(tempDir, "test.cfg");
                File.WriteAllText(cfgPath, "[General]\nCount = 99\n");

                var cfg = Activator.CreateInstance(configFileType, cfgPath, false)!;
                var handlerType = settingChangedEvent.EventHandlerType!;
                var handler = Delegate.CreateDelegate(handlerType, this,
                    typeof(PerformanceOptimizationTests).GetMethod(nameof(CountSettingChanged), BindingFlags.NonPublic | BindingFlags.Instance)!);
                _settingChangedCounter = 0;
                settingChangedEvent.AddEventHandler(cfg, handler);

                // Bind orphaned key whose value (99) differs from default (10):
                // SettingChanged must fire, and because orphanValue == entry.GetSerializedValue(),
                // Save() should not be needed (file content remains intact).
                var entry = bindInt.Invoke(cfg, new object[] { "General", "Count", 10, "Item count" })!;
                var valueProp = entry.GetType().GetProperty("Value")!;
                Assert.Equal(99, (int)valueProp.GetValue(entry)!);
                Assert.True(_settingChangedCounter >= 1, "SettingChanged should fire when binding non-default orphan value");

                // Bind a brand-new key: writes valid .cfg once (verify file contains both entries)
                var entry2 = bindInt.Invoke(cfg, new object[] { "General", "NewKey", 7, "New setting" })!;
                Assert.Equal(7, (int)entry2.GetType().GetProperty("Value")!.GetValue(entry2)!);
                var cfgText = File.ReadAllText(cfgPath);
                Assert.Contains("Count = 99", cfgText);
                Assert.Contains("NewKey = 7", cfgText);

                // KeyboardShortcut construction, modifiers, serialization, equality, and Empty short-circuit
                var keyCodeType = unityAsm.GetType("UnityEngine.KeyCode", throwOnError: true)!;
                var shortcutType = bepinAsm.GetType("BepInEx.Configuration.KeyboardShortcut", throwOnError: true)!;

                var keyNone = Enum.Parse(keyCodeType, "None");
                var keyA = Enum.Parse(keyCodeType, "A");
                var keyLeftCtrl = Enum.Parse(keyCodeType, "LeftControl");
                var keyLeftShift = Enum.Parse(keyCodeType, "LeftShift");

                var ctor = shortcutType.GetConstructor(new[] { keyCodeType, keyCodeType.MakeArrayType() })!;
                var serialize = shortcutType.GetMethod("Serialize")!;
                var deserialize = shortcutType.GetMethod("Deserialize", BindingFlags.Public | BindingFlags.Static)!;
                var mainKeyProp = shortcutType.GetProperty("MainKey")!;
                var modifiersProp = shortcutType.GetProperty("Modifiers")!;
                var isDown = shortcutType.GetMethod("IsDown")!;
                var isPressed = shortcutType.GetMethod("IsPressed")!;
                var isUp = shortcutType.GetMethod("IsUp")!;

                // Modifiers are deduplicated and sorted; mainKey excluded from modifiers
                var modsArr = Array.CreateInstance(keyCodeType, 3);
                modsArr.SetValue(keyLeftShift, 0);
                modsArr.SetValue(keyLeftCtrl, 1);
                modsArr.SetValue(keyLeftShift, 2);
                var shortcut = ctor.Invoke(new object[] { keyA, modsArr })!;
                Assert.Equal(keyA, mainKeyProp.GetValue(shortcut));
                var mods = ((System.Collections.IEnumerable)modifiersProp.GetValue(shortcut)!).Cast<object>().ToArray();
                Assert.Equal(2, mods.Length);

                // Serialize & Deserialize round-trip preserves equality and hash code
                var serialized = (string)serialize.Invoke(shortcut, null)!;
                var roundTripped = deserialize.Invoke(null, new object[] { serialized })!;
                Assert.Equal(shortcut, roundTripped);
                Assert.Equal(shortcut.GetHashCode(), roundTripped.GetHashCode());

                // KeyCode.None with modifiers throws ArgumentException
                var oneMod = Array.CreateInstance(keyCodeType, 1);
                oneMod.SetValue(keyLeftCtrl, 0);
                var ex = Assert.Throws<TargetInvocationException>(() => ctor.Invoke(new object[] { keyNone, oneMod }));
                Assert.IsType<ArgumentException>(ex.InnerException);

                // KeyboardShortcut.Empty short-circuits IsDown/IsPressed/IsUp to false
                var emptyShortcut = shortcutType.GetField("Empty", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
                Assert.False((bool)isDown.Invoke(emptyShortcut, null)!);
                Assert.False((bool)isPressed.Invoke(emptyShortcut, null)!);
                Assert.False((bool)isUp.Invoke(emptyShortcut, null)!);
            }
            finally
            {
                alc.Unload();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private int _settingChangedCounter;
        private void CountSettingChanged(object sender, EventArgs e) => _settingChangedCounter++;

        // ------------------------------------------------------------------
        // 5. MelonLoader.MelonLogger + MelonBase IsOverridden
        // ------------------------------------------------------------------

        private sealed class EmptyLifecycleMelon : MelonMod { }

        private sealed class UpdateOnlyMelon : MelonMod
        {
            public override void OnUpdate() { }
        }

        [Fact]
        public void MelonLoader_LifecycleIsOverriddenAndStaticLoggerThroughput()
        {
            // Verify IsOverridden reflection logic on MelonBase
            var isOverridden = typeof(MelonBase).GetMethod("IsOverridden", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var emptyMelon = new EmptyLifecycleMelon();
            var updateMelon = new UpdateOnlyMelon();

            Assert.False((bool)isOverridden.Invoke(emptyMelon, new object[] { nameof(MelonBase.OnUpdate) })!);
            Assert.False((bool)isOverridden.Invoke(emptyMelon, new object[] { nameof(MelonBase.OnLateUpdate) })!);
            Assert.False((bool)isOverridden.Invoke(emptyMelon, new object[] { nameof(MelonBase.OnGUI) })!);
            Assert.False((bool)isOverridden.Invoke(emptyMelon, new object[] { nameof(MelonBase.OnFixedUpdate) })!);

            Assert.True((bool)isOverridden.Invoke(updateMelon, new object[] { nameof(MelonBase.OnUpdate) })!);
            Assert.False((bool)isOverridden.Invoke(updateMelon, new object[] { nameof(MelonBase.OnLateUpdate) })!);
            Assert.False((bool)isOverridden.Invoke(updateMelon, new object[] { nameof(MelonBase.OnGUI) })!);
            Assert.False((bool)isOverridden.Invoke(updateMelon, new object[] { nameof(MelonBase.OnFixedUpdate) })!);

            // Static MelonLogger.Msg resolves cleanly and hits high throughput over 10,000 calls
            var received = 0;
            Action<ConsoleColor, ConsoleColor, string, string> cb = (_, _, _, msg) =>
            {
                if (msg != null) received++;
            };
            MelonLogger.MsgCallbackHandler += cb;
            try
            {
                // Warmup
                for (var i = 0; i < 50; i++)
                    MelonLogger.Msg("warmup");

                received = 0;
                const int iterations = 10000;
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < iterations; i++)
                    MelonLogger.Msg("perf-msg");
                sw.Stop();

                Assert.Equal(iterations, received);
                var opsPerSec = iterations / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);
                _output.WriteLine($"MelonLogger.Msg (static): {iterations} ops in {sw.ElapsedMilliseconds} ms ({opsPerSec:N0} ops/s)");
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"MelonLogger.Msg too slow: {sw.Elapsed}");
            }
            finally
            {
                MelonLogger.MsgCallbackHandler -= cb;
            }
        }
    }
}
