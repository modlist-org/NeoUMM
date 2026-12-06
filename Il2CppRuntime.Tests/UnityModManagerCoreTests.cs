using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Xunit;

namespace Il2CppRuntime.Tests
{
    internal sealed class UmmTestAlc : AssemblyLoadContext
    {
        private readonly string il2cppDir;
        private readonly string refLibsDir;

        public UmmTestAlc(string il2cppDir, string refLibsDir) : base(isCollectible: true)
        {
            this.il2cppDir = il2cppDir;
            this.refLibsDir = refLibsDir;
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (name == "mscorlib")
                return Default.LoadFromAssemblyName(new AssemblyName("mscorlib"));
            if (name == "UnityEngine.CoreModule")
                return LoadFromAssemblyPath(Path.Combine(refLibsDir, "UnityEngine.CoreModule-nstrip.dll"));
            if (name == "UnityEngine.IMGUIModule")
                return LoadFromAssemblyPath(TestPaths.Get("ImGuiStubPath"));
            if (name == "UnityEngine.TextRenderingModule")
                return LoadFromAssemblyPath(TestPaths.Get("TextRenderingStubPath"));
            if (name == "Il2Cppmscorlib")
                return LoadFromAssemblyPath(Path.Combine(refLibsDir, "Il2Cppmscorlib.dll"));

            var local = Path.Combine(il2cppDir, name + ".dll");
            if (File.Exists(local))
                return LoadFromAssemblyPath(local);
            return null;
        }
    }

    public sealed class UmmAssemblyFixture : IDisposable
    {
        private readonly string tempRoot;
        private readonly AssemblyLoadContext alc;
        public Assembly UmmAssembly { get; }

        public UmmAssemblyFixture()
        {
            tempRoot = Path.Combine(Path.GetTempPath(), "neoumm-core-tests-" + Guid.NewGuid().ToString("N"));
            var il2cppDir = Path.Combine(tempRoot, "il2cpp");
            Directory.CreateDirectory(il2cppDir);

            var ummBuildDir = TestPaths.Get("UmmNet6Dir");
            foreach (var dll in Directory.GetFiles(ummBuildDir, "*.dll"))
            {
                var fileName = Path.GetFileName(dll);
                File.Copy(dll, Path.Combine(il2cppDir, fileName), overwrite: true);
            }

            alc = new UmmTestAlc(il2cppDir, TestPaths.Get("RefLibsDir"));
            UmmAssembly = alc.LoadFromAssemblyPath(Path.Combine(il2cppDir, "UnityModManager.dll"));
        }

        public void Dispose()
        {
            alc.Unload();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    public class UnityModManagerCoreTests : IClassFixture<UmmAssemblyFixture>
    {
        private readonly Assembly umm;

        public UnityModManagerCoreTests(UmmAssemblyFixture fixture)
        {
            umm = fixture.UmmAssembly;
        }

        private Type UmmType(string fullName) => umm.GetType(fullName, throwOnError: true);

        [Fact]
        public void TinyJson_ParsesNullsDuplicatesEscapesAndWritesPrimitives()
        {
            var parserType = UmmType("TinyJson.JSONParser");
            var writerType = UmmType("TinyJson.JSONWriter");
            var fromJson = parserType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static);
            var toJson = writerType.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(fromJson);
            Assert.NotNull(toJson);

            // Null string & null primitive (no NRE)
            Assert.Null(fromJson.MakeGenericMethod(typeof(string)).Invoke(null, new object[] { "null" }));
            Assert.Equal(0, (int)fromJson.MakeGenericMethod(typeof(int)).Invoke(null, new object[] { "null" }));

            // Duplicate keys in Dictionary<string, int> and anonymous object (last wins, no ArgumentException)
            var dict = (Dictionary<string, int>)fromJson.MakeGenericMethod(typeof(Dictionary<string, int>))
                .Invoke(null, new object[] { "{\"a\":1,\"a\":2}" });
            Assert.Equal(2, dict["a"]);

            var anon = (Dictionary<string, object>)fromJson.MakeGenericMethod(typeof(object))
                .Invoke(null, new object[] { "{\"k\":\"first\",\"k\":\"second\"}" });
            Assert.Equal("second", anon["k"]);

            // Malformed unquoted null key does not throw ArgumentNullException
            var nullKeyDict = (Dictionary<string, int>)fromJson.MakeGenericMethod(typeof(Dictionary<string, int>))
                .Invoke(null, new object[] { "{null:1}" });
            Assert.NotNull(nullKeyDict);
            Assert.Empty(nullKeyDict);

            var nullKeyAnon = (Dictionary<string, object>)fromJson.MakeGenericMethod(typeof(object))
                .Invoke(null, new object[] { "{null:1}" });
            Assert.NotNull(nullKeyAnon);
            Assert.Empty(nullKeyAnon);

            // Escapes
            var escaped = (string)fromJson.MakeGenericMethod(typeof(string))
                .Invoke(null, new object[] { "\"a\\nb\\\"c\\\\d\\u0041\"" });
            Assert.Equal("a\nb\"c\\dA", escaped);

            // JSONWriter primitives
            Assert.Equal("1234567890123", (string)toJson.Invoke(null, new object[] { 1234567890123L }));
            Assert.Equal("42", (string)toJson.Invoke(null, new object[] { (uint)42 }));
            Assert.Equal("-7", (string)toJson.Invoke(null, new object[] { (short)-7 }));
            Assert.Equal("12.5", (string)toJson.Invoke(null, new object[] { 12.5m }));
            Assert.Equal("true", (string)toJson.Invoke(null, new object[] { true }));

            // JSONWriter escaped dictionary keys
            var keyDict = new Dictionary<string, int> { ["a\"b\\c"] = 1 };
            var json = (string)toJson.Invoke(null, new object[] { keyDict });
            Assert.Equal("{\"a\\\"b\\\\c\":1}", json);
        }

        [Fact]
        public void ParseVersion_HandlesStandardAndPrereleaseStrings()
        {
            var ummType = UmmType("UnityModManagerNet.UnityModManager");
            var parseVersion = ummType.GetMethod("ParseVersion", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(parseVersion);

            Assert.Equal(new Version(1, 2, 3), parseVersion.Invoke(null, new object[] { "1.2.3" }));
            Assert.Equal(new Version(1, 2, 3), parseVersion.Invoke(null, new object[] { "1.2.3-beta.1" }));
            Assert.Equal(new Version(2, 0), parseVersion.Invoke(null, new object[] { "2.0" }));
            Assert.Equal(new Version(1, 2, 3, 4), parseVersion.Invoke(null, new object[] { "1.2.3.4" }));
        }

        [Fact]
        public void TopoSort_OrdersDependenciesAndDetectsCycles()
        {
            var ummType = UmmType("UnityModManagerNet.UnityModManager");
            var modEntryType = UmmType("UnityModManagerNet.UnityModManager+ModEntry");
            var modInfoType = UmmType("UnityModManagerNet.UnityModManager+ModInfo");
            var topoSort = ummType.GetMethod("TopoSort", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(topoSort);

            object MakeEntry(string id, string[] loadAfter)
            {
                var info = Activator.CreateInstance(modInfoType);
                modInfoType.GetField("Id").SetValue(info, id);
                modInfoType.GetField("LoadAfter").SetValue(info, loadAfter ?? Array.Empty<string>());
                var entry = Activator.CreateInstance(modEntryType, new object[] { info, "" });
                return entry;
            }

            // A depends on B, B depends on C -> order must be C, B, A
            var entryA = MakeEntry("A", new[] { "B" });
            var entryB = MakeEntry("B", new[] { "C" });
            var entryC = MakeEntry("C", null);
            var dictType = typeof(Dictionary<,>).MakeGenericType(typeof(string), modEntryType);
            var modEntriesField = ummType.GetField("modEntries", BindingFlags.Public | BindingFlags.Static);
            var list = (System.Collections.IList)modEntriesField.GetValue(null);
            var saved = list.Cast<object>().ToList();
            var infoField = modEntryType.GetField("Info");
            var idField = modInfoType.GetField("Id");
            try
            {
                // A depends on B, B depends on C -> order must be C, B, A
                list.Clear();
                var mods = (System.Collections.IDictionary)Activator.CreateInstance(dictType);
                mods["A"] = entryA;
                mods["B"] = entryB;
                mods["C"] = entryC;
                topoSort.Invoke(null, new object[] { mods });

                var order = list.Cast<object>().Select(e => (string)idField.GetValue(infoField.GetValue(e))).ToArray();
                Assert.Equal(new[] { "C", "B", "A" }, order);

                // Cycle: X -> Y -> X should not infinite-loop
                list.Clear();
                var cycleMods = (System.Collections.IDictionary)Activator.CreateInstance(dictType);
                cycleMods["X"] = MakeEntry("X", new[] { "Y" });
                cycleMods["Y"] = MakeEntry("Y", new[] { "X" });
                topoSort.Invoke(null, new object[] { cycleMods });

                var cycleOrder = list.Cast<object>().Select(e => (string)idField.GetValue(infoField.GetValue(e))).ToArray();
                Assert.Contains("X", cycleOrder);
                Assert.Contains("Y", cycleOrder);
            }
            finally
            {
                list.Clear();
                foreach (var item in saved)
                    list.Add(item);
            }
        }

        [Fact]
        public void WriteAtomic_WritesAndPreservesOriginalOnFailure()
        {
            var utilsType = UmmType("UnityModManagerNet.Utils");
            var writeAtomic = utilsType.GetMethod("WriteAtomic", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(writeAtomic);

            var dir = Path.Combine(Path.GetTempPath(), "neoumm-atomic-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "test.txt");
            try
            {
                writeAtomic.Invoke(null, new object[] { file, (Action<Stream>)(s =>
                {
                    var bytes = Encoding.UTF8.GetBytes("v1");
                    s.Write(bytes, 0, bytes.Length);
                })});
                Assert.Equal("v1", File.ReadAllText(file));

                // Failing write must leave original file intact and clean up temp file
                var ex = Assert.Throws<TargetInvocationException>(() =>
                    writeAtomic.Invoke(null, new object[] { file, (Action<Stream>)(_ => throw new InvalidOperationException("boom")) }));
                Assert.IsType<InvalidOperationException>(ex.InnerException);
                Assert.Equal("v1", File.ReadAllText(file));
                Assert.Single(Directory.GetFiles(dir));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ParamLoad_And_ModSettingsLoad_HandleXsiNilWithoutReturningNull()
        {
            var dir = Path.Combine(Path.GetTempPath(), "neoumm-xml-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                // Param.Load with xsi:nil="true"
                var paramType = UmmType("UnityModManagerNet.UnityModManager+Param");
                var filepathProp = paramType.GetProperty("filepath", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.NotNull(filepathProp);
                var paramFile = (string)filepathProp.GetValue(null);
                Assert.False(string.IsNullOrEmpty(paramFile));
                var hadParamFile = File.Exists(paramFile);
                var oldParamContent = hadParamFile ? File.ReadAllText(paramFile) : null;
                try
                {
                    File.WriteAllText(paramFile, "<?xml version=\"1.0\" encoding=\"utf-8\"?><Param xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:nil=\"true\" />");
                    var loaded = paramType.GetMethod("Load", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
                    Assert.NotNull(loaded);
                }
                finally
                {
                    if (hadParamFile)
                        File.WriteAllText(paramFile, oldParamContent);
                    else if (File.Exists(paramFile))
                        File.Delete(paramFile);
                }

                // ModSettings.Load with xsi:nil="true"
                var modSettingsType = UmmType("UnityModManagerNet.UnityModManager+ModSettings");
                var modEntryType = UmmType("UnityModManagerNet.UnityModManager+ModEntry");
                var modInfoType = UmmType("UnityModManagerNet.UnityModManager+ModInfo");
                var info = Activator.CreateInstance(modInfoType);
                modInfoType.GetField("Id").SetValue(info, "NilTest");
                var entry = Activator.CreateInstance(modEntryType, new object[] { info, dir });
                File.WriteAllText(Path.Combine(dir, "Settings.xml"),
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?><ModSettings xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:nil=\"true\" />");

                var loadMethod = modSettingsType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Single(m => m.Name == "Load" && m.GetParameters().Length == 1)
                    .MakeGenericMethod(modSettingsType);
                var settings = loadMethod.Invoke(null, new[] { entry });
                Assert.NotNull(settings);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Lang_TranslationAndGameJsonKeyParity()
        {
            var uiType = UmmType("UnityModManagerNet.UnityModManager+UI");
            var tMethod = uiType.GetMethod("T", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(object[]) }, null);
            var tnMethod = uiType.GetMethod("Tn", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(int) }, null);
            Assert.NotNull(tMethod);
            Assert.NotNull(tnMethod);

            var sysLangField = uiType.GetField("systemLanguage", BindingFlags.NonPublic | BindingFlags.Static);
            var oldSysLang = sysLangField.GetValue(null);
            sysLangField.SetValue(null, "en");
            try
            {
                // Missing key falls back to key itself
                Assert.Equal("nonexistent.key", (string)tMethod.Invoke(null, new object[] { "nonexistent.key", Array.Empty<object>() }));
                Assert.Equal("nonexistent.plural.other", (string)tnMethod.Invoke(null, new object[] { "nonexistent.plural", 2 }));
            }
            finally
            {
                sysLangField.SetValue(null, oldSysLang);
            }

            // All lang/game/*.json files have identical key sets
            var repoRoot = Path.GetFullPath(Path.Combine(TestPaths.Get("UmmNet6Dir"), "..", "..", "..", ".."));
            var langDir = Path.Combine(repoRoot, "lang", "game");
            Assert.True(Directory.Exists(langDir), $"Expected lang/game directory at {langDir}");

            var parserType = UmmType("TinyJson.JSONParser");
            var fromJson = parserType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static)
                .MakeGenericMethod(typeof(Dictionary<string, string>));

            var files = Directory.GetFiles(langDir, "*.json").OrderBy(f => f).ToArray();
            Assert.True(files.Length >= 2, "Expected at least 2 language files in lang/game");

            // Normalize plural suffixes (.one/.other -> base key) since ko/zh-CN have no .one form.
            static HashSet<string> BaseKeys(Dictionary<string, string> dict) =>
                new HashSet<string>(dict.Keys.Select(k =>
                    k.EndsWith(".one", StringComparison.Ordinal) ? k.Substring(0, k.Length - 4)
                    : k.EndsWith(".other", StringComparison.Ordinal) ? k.Substring(0, k.Length - 6)
                    : k));

            var baseline = (Dictionary<string, string>)fromJson.Invoke(null, new object[] { File.ReadAllText(files[0]) });
            var baselineKeys = BaseKeys(baseline);
            for (var i = 1; i < files.Length; i++)
            {
                var other = (Dictionary<string, string>)fromJson.Invoke(null, new object[] { File.ReadAllText(files[i]) });
                var otherKeys = BaseKeys(other);
                Assert.True(baselineKeys.SetEquals(otherKeys),
                    $"Key mismatch between {Path.GetFileName(files[0])} and {Path.GetFileName(files[i])}");
            }
        }

        [Fact]
        public void Doorstop_UnpreloadDoorstop_PreservesMacApplicationSupportSpace()
        {
            var entryType = UmmType("Doorstop.Entrypoint");
            var unpreload = entryType.GetMethod("UnpreloadDoorstop", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(unpreload);

            var oldDyld = Environment.GetEnvironmentVariable("DYLD_INSERT_LIBRARIES");
            var oldLd = Environment.GetEnvironmentVariable("LD_PRELOAD");
            try
            {
                var steamOverlay = "/Users/player/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/gameoverlayrenderer.dylib";
                var doorstopMac = "/Users/player/Library/Application Support/Game/libdoorstop.dylib";
                Environment.SetEnvironmentVariable("DYLD_INSERT_LIBRARIES", $"{doorstopMac}:{steamOverlay}");
                Environment.SetEnvironmentVariable("LD_PRELOAD", "/opt/libdoorstop.so /usr/lib/libother.so");

                unpreload.Invoke(null, null);

                Assert.Equal(steamOverlay, Environment.GetEnvironmentVariable("DYLD_INSERT_LIBRARIES"));
                Assert.Equal("/usr/lib/libother.so", Environment.GetEnvironmentVariable("LD_PRELOAD"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("DYLD_INSERT_LIBRARIES", oldDyld);
                Environment.SetEnvironmentVariable("LD_PRELOAD", oldLd);
            }
        }

        [Fact]
        public void BepInExPlugins_IsPlugin_DetectsMarker()
        {
            var bepType = UmmType("UnityModManagerNet.UnityModManager+BepInExPlugins");
            var isPlugin = bepType.GetMethod("IsPlugin", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(isPlugin);

            var dir = Path.Combine(Path.GetTempPath(), "neoumm-bep-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var yesDll = Path.Combine(dir, "yes.dll");
                var noDll = Path.Combine(dir, "no.dll");
                File.WriteAllBytes(yesDll, Encoding.ASCII.GetBytes("header\0BepInPlugin\0footer"));
                File.WriteAllBytes(noDll, Encoding.ASCII.GetBytes("regular library bytes"));

                Assert.True((bool)isPlugin.Invoke(null, new object[] { yesDll }));
                Assert.False((bool)isPlugin.Invoke(null, new object[] { noDll }));
                Assert.False((bool)isPlugin.Invoke(null, new object[] { Path.Combine(dir, "missing.dll") }));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ParseNexusUrl_HandlesValidInvalidAndNull()
        {
            var ummType = UmmType("UnityModManagerNet.UnityModManager");
            var parseNexus = ummType.GetMethod("ParseNexusUrl", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(parseNexus);

            var args = new object[] { "https://www.nexusmods.com/skyrim/mods/12345", null, null };
            Assert.True((bool)parseNexus.Invoke(null, args));
            Assert.Equal("skyrim", args[1]);
            Assert.Equal("12345", args[2]);

            var nullArgs = new object[] { null, null, null };
            Assert.False((bool)parseNexus.Invoke(null, nullArgs));

            var invalidArgs = new object[] { "https://example.com/foo", null, null };
            Assert.False((bool)parseNexus.Invoke(null, invalidArgs));
        }

        [Fact]
        public void ModInfo_And_Release_NullSafeEqualsAndGetHashCode()
        {
            var modInfoType = UmmType("UnityModManagerNet.UnityModManager+ModInfo");
            var a = Activator.CreateInstance(modInfoType);
            var b = Activator.CreateInstance(modInfoType);
            Assert.True(a.Equals(b));
            Assert.Equal(a.GetHashCode(), b.GetHashCode());

            modInfoType.GetField("Id").SetValue(a, "mod-1");
            Assert.False(a.Equals(b));
            Assert.False(b.Equals(a));

            var releaseType = UmmType("UnityModManagerNet.UnityModManager+Repository+Release");
            var r1 = Activator.CreateInstance(releaseType);
            var r2 = Activator.CreateInstance(releaseType);
            Assert.True(r1.Equals(r2));
            Assert.Equal(r1.GetHashCode(), r2.GetHashCode());

            releaseType.GetField("Id").SetValue(r1, "rel-1");
            Assert.False(r1.Equals(r2));
            Assert.False(r2.Equals(r1));
        }

        [Fact]
        public void TinyJson_NegativeInt_UsesInvariantCulture()
        {
            var writerType = UmmType("TinyJson.JSONWriter");
            var parserType = UmmType("TinyJson.JSONParser");
            var toJson = writerType.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static);
            var fromJsonObj = parserType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static).MakeGenericMethod(typeof(object));

            var customCulture = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            customCulture.NumberFormat.NegativeSign = "\u2212";
            var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = customCulture;
            try
            {
                Assert.Equal("-7", (string)toJson.Invoke(null, new object[] { -7 }));
                Assert.Equal(-7, (int)fromJsonObj.Invoke(null, new object[] { "-7" }));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = prevCulture;
            }
        }

        [Fact]
        public void TinyJson_EscapedDictionaryKey_RoundTrips()
        {
            var writerType = UmmType("TinyJson.JSONWriter");
            var parserType = UmmType("TinyJson.JSONParser");
            var toJson = writerType.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static);
            var fromJsonDict = parserType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static).MakeGenericMethod(typeof(Dictionary<string, int>));
            var fromJsonObj = parserType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static).MakeGenericMethod(typeof(object));

            const string key = "a\"b\\c";
            var json = (string)toJson.Invoke(null, new object[] { new Dictionary<string, int> { [key] = 1 } });

            var typed = (Dictionary<string, int>)fromJsonDict.Invoke(null, new object[] { json });
            Assert.NotNull(typed);
            Assert.True(typed.ContainsKey(key));
            Assert.Equal(1, typed[key]);

            var anon = (Dictionary<string, object>)fromJsonObj.Invoke(null, new object[] { json });
            Assert.NotNull(anon);
            Assert.True(anon.ContainsKey(key));
            Assert.Equal(1, (int)anon[key]);
        }

        [Fact]
        public void FieldFontCandidates_StartsWithPlatformCjkFont()
        {
            var uiType = UmmType("UnityModManagerNet.UnityModManager+UI");
            var candidates = uiType.GetMethod("FieldFontCandidates", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(candidates);

            var winDefault = (string[])candidates.Invoke(null, new object[] { false, false, false });
            var winZh = (string[])candidates.Invoke(null, new object[] { true, false, false });
            var macDefault = (string[])candidates.Invoke(null, new object[] { false, true, false });
            var macZh = (string[])candidates.Invoke(null, new object[] { true, true, false });
            var linuxDefault = (string[])candidates.Invoke(null, new object[] { false, false, true });
            var linuxZh = (string[])candidates.Invoke(null, new object[] { true, false, true });

            Assert.Equal("Malgun Gothic", winDefault[0]);
            Assert.Equal("Microsoft YaHei", winZh[0]);
            Assert.Equal("Apple SD Gothic Neo", macDefault[0]);
            Assert.Equal("PingFang SC", macZh[0]);
            Assert.Equal("Noto Sans CJK KR", linuxDefault[0]);
            Assert.Equal("Noto Sans CJK SC", linuxZh[0]);
        }

        private sealed class SampleReflectivePrefs
        {
            public int Count = 3;
            public string Label = "hello";
        }

        [Fact]
        public void MelonPrefs_ReadsFiltersEditsAndSavesStandardAndReflectiveCategories()
        {
            // Ensure Default ALC resolves UnityEngine.CoreModule for MelonLoader.Toml.To when this class runs first.
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MelonAndHarmonyRound2Tests).TypeHandle);

            var prefsUi = UmmType("UnityModManagerNet.UnityModManager+UI+MelonPrefs");
            var readCategories = prefsUi.GetMethod("ReadCategories", BindingFlags.NonPublic | BindingFlags.Static);
            var getValue = prefsUi.GetMethod("GetValue", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly), prefsUi.GetNestedType("EntryView", BindingFlags.NonPublic) }, null);
            var setValue = prefsUi.GetMethod("SetValue", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly), prefsUi.GetNestedType("EntryView", BindingFlags.NonPublic), typeof(object) }, null);
            var tryGetRange = prefsUi.GetMethod("TryGetRange", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly), typeof(object), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() }, null);
            var formatToml = prefsUi.GetMethod("FormatToml", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly), typeof(object) }, null);
            var tryParseToml = prefsUi.GetMethod("TryParseToml", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly), typeof(string), typeof(Type), typeof(object).MakeByRefType() }, null);
            var saveAll = prefsUi.GetMethod("SaveAll", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly) }, null);
            Assert.NotNull(readCategories);

            var melonAsm = typeof(MelonLoader.MelonPreferences).Assembly;
            var dir = Path.Combine(Path.GetTempPath(), "neoumm-melonprefs-ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var cfgPath = Path.Combine(dir, "custom.cfg");
            var tag = Guid.NewGuid().ToString("N").Substring(0, 8);
            var catId = "UiTestCat_" + tag;
            var hiddenCatId = "UiTestHidden_" + tag;
            var refCatId = "UiTestRef_" + tag;
            var prevBase = MelonLoader.Host.BaseDirectory;
            var prevRoot = MelonLoader.Host.GameRootDirectory;
            MelonLoader.Host.BaseDirectory = dir;
            MelonLoader.Host.GameRootDirectory = dir;

            try
            {
                var cat = MelonLoader.MelonPreferences.CreateCategory(catId, "UI Test Category " + tag);
                cat.SetFilePath(cfgPath, autoload: false, printmsg: false);
                var range = new MelonLoader.Preferences.ValueRange<int>(1, 10);
                var numEntry = cat.CreateEntry("Volume", 5, "Master Volume", "0-10 volume", validator: range);
                cat.CreateEntry("Secret", true, is_hidden: true);
                var listEntry = cat.CreateEntry("Tags", new[] { "a", "b" });
                var hiddenCat = MelonLoader.MelonPreferences.CreateCategory(hiddenCatId, is_hidden: true);
                hiddenCat.CreateEntry("X", 1);
                var refCat = MelonLoader.MelonPreferences.CreateCategory<SampleReflectivePrefs>(refCatId, "Reflective " + tag);
                refCat.SetFilePath(cfgPath, autoload: false, printmsg: false);

                var observed = -1;
                numEntry.OnEntryValueChanged.Subscribe((_, next) => observed = next);

                var all = (System.Collections.IList)readCategories.Invoke(null, new object[] { melonAsm, "" });
                var catViewType = prefsUi.GetNestedType("CategoryView", BindingFlags.NonPublic);
                var entryViewType = prefsUi.GetNestedType("EntryView", BindingFlags.NonPublic);
                var catIdField = catViewType.GetField("Identifier");
                var catFileField = catViewType.GetField("FileName");
                var catEntriesField = catViewType.GetField("Entries");
                var entryIdField = entryViewType.GetField("Identifier");
                var entryValidatorField = entryViewType.GetField("Validator");

                // Hidden category is skipped; standard + reflective are returned.
                Assert.DoesNotContain(all.Cast<object>(), c => (string)catIdField.GetValue(c) == hiddenCatId);
                var stdView = all.Cast<object>().Single(c => (string)catIdField.GetValue(c) == catId);
                Assert.Equal("custom.cfg", (string)catFileField.GetValue(stdView));
                var stdEntries = ((System.Collections.IList)catEntriesField.GetValue(stdView)).Cast<object>().ToList();
                Assert.Equal(2, stdEntries.Count); // Secret (is_hidden) excluded
                Assert.DoesNotContain(stdEntries, e => (string)entryIdField.GetValue(e) == "Secret");

                // Range extraction & live edit through reflection bridge.
                var volView = stdEntries.Single(e => (string)entryIdField.GetValue(e) == "Volume");
                var rangeArgs = new object[] { melonAsm, entryValidatorField.GetValue(volView), 0f, 0f };
                Assert.True((bool)tryGetRange.Invoke(null, rangeArgs));
                Assert.Equal(1f, (float)rangeArgs[2]);
                Assert.Equal(10f, (float)rangeArgs[3]);

                setValue.Invoke(null, new object[] { melonAsm, volView, 8 });
                Assert.Equal(8, numEntry.Value);
                Assert.Equal(8, observed);
                Assert.Equal(8, getValue.Invoke(null, new object[] { melonAsm, volView }));

                // TOML fallback round-trip for string[].
                var tagsView = stdEntries.Single(e => (string)entryIdField.GetValue(e) == "Tags");
                var formatted = (string)formatToml.Invoke(null, new object[] { melonAsm, getValue.Invoke(null, new object[] { melonAsm, tagsView }) });
                Assert.Equal("[\"a\", \"b\"]", formatted);
                var parseArgs = new object[] { melonAsm, "[\"x\", \"y\", \"z\"]", typeof(string[]), null };
                Assert.True((bool)tryParseToml.Invoke(null, parseArgs));
                setValue.Invoke(null, new object[] { melonAsm, tagsView, parseArgs[3] });
                Assert.Equal(new[] { "x", "y", "z" }, listEntry.Value);

                // Filter by entry name finds the category with only the matching entry.
                var filtered = (System.Collections.IList)readCategories.Invoke(null, new object[] { melonAsm, "Master Volume" });
                var filteredStd = filtered.Cast<object>().Single(c => (string)catIdField.GetValue(c) == catId);
                var filteredEntries = ((System.Collections.IList)catEntriesField.GetValue(filteredStd)).Cast<object>().ToList();
                Assert.Single(filteredEntries);
                Assert.Equal("Volume", (string)entryIdField.GetValue(filteredEntries[0]));

                // Reflective category read/write & SaveAll persistence.
                var refView = all.Cast<object>().Single(c => (string)catIdField.GetValue(c) == refCatId);
                var refEntries = ((System.Collections.IList)catEntriesField.GetValue(refView)).Cast<object>().ToList();
                var countView = refEntries.Single(e => (string)entryIdField.GetValue(e) == "Count");
                setValue.Invoke(null, new object[] { melonAsm, countView, 42 });
                Assert.Equal(42, refCat.GetValue<SampleReflectivePrefs>().Count);

                saveAll.Invoke(null, new object[] { melonAsm });
                var savedText = File.ReadAllText(cfgPath);
                Assert.Contains("Volume = 8", savedText);
                Assert.Contains("Count = 42", savedText);
            }
            finally
            {
                MelonLoader.MelonPreferences.Categories.RemoveAll(c => c.Identifier == catId || c.Identifier == hiddenCatId);
                MelonLoader.MelonPreferences.ReflectiveCategories.RemoveAll(c => c.Identifier == refCatId);
                MelonLoader.Host.BaseDirectory = prevBase;
                MelonLoader.Host.GameRootDirectory = prevRoot;
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MelonPrefs_NumberParsingAndSliderConversion()
        {
            var prefsUi = UmmType("UnityModManagerNet.UnityModManager+UI+MelonPrefs");
            var tryParse = prefsUi.GetMethod("TryParseNumber", BindingFlags.NonPublic | BindingFlags.Static);
            var fromSlider = prefsUi.GetMethod("FromSlider", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(tryParse);
            Assert.NotNull(fromSlider);

            var intArgs = new object[] { "-42", typeof(int), null };
            Assert.True((bool)tryParse.Invoke(null, intArgs));
            Assert.Equal(-42, intArgs[2]);

            var ulongArgs = new object[] { ulong.MaxValue.ToString(), typeof(ulong), null };
            Assert.True((bool)tryParse.Invoke(null, ulongArgs));
            Assert.Equal(ulong.MaxValue, ulongArgs[2]);

            var nanArgs = new object[] { "NaN", typeof(float), null };
            Assert.False((bool)tryParse.Invoke(null, nanArgs));

            var badArgs = new object[] { "abc", typeof(int), null };
            Assert.False((bool)tryParse.Invoke(null, badArgs));

            Assert.Equal(4, fromSlider.Invoke(null, new object[] { 3.7f, typeof(int), 0f, 10f }));
            Assert.Equal(10, fromSlider.Invoke(null, new object[] { 99f, typeof(int), 0f, 10f }));
            Assert.Equal(2.5f, fromSlider.Invoke(null, new object[] { 2.5f, typeof(float), 0f, 10f }));
        }

        [Fact]
        public void TryParseGitHubRelease_DetectsNewerVersionOnly()
        {
            var uiType = UmmType("UnityModManagerNet.UnityModManager+UI");
            var parse = uiType.GetMethod("TryParseGitHubRelease", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(parse);

            var current = new Version(26, 0, 3);
            var newerArgs = new object[] { "{\"tag_name\":\"v26.1.0\",\"html_url\":\"https://github.com/modlist-org/NeoUMM/releases/tag/v26.1.0\"}", current, null, null };
            Assert.True((bool)parse.Invoke(null, newerArgs));
            Assert.Equal("26.1.0", newerArgs[2]);
            Assert.Equal("https://github.com/modlist-org/NeoUMM/releases/tag/v26.1.0", newerArgs[3]);

            var sameArgs = new object[] { "{\"tag_name\":\"v26.0.3\",\"html_url\":\"https://example.com\"}", current, null, null };
            Assert.False((bool)parse.Invoke(null, sameArgs));

            var badArgs = new object[] { "not json", current, null, null };
            Assert.False((bool)parse.Invoke(null, badArgs));
        }

        [Fact]
        public void MelonPrefs_AssignCategories_MatchesByOwnerAssemblyAndNameWithOrphanFallback()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MelonAndHarmonyRound2Tests).TypeHandle);

            var prefsUi = UmmType("UnityModManagerNet.UnityModManager+UI+MelonPrefs");
            var extModType = UmmType("UnityModManagerNet.UnityModManager+ExternalMod");
            var assign = prefsUi.GetMethod("AssignCategories", BindingFlags.NonPublic | BindingFlags.Static);
            var catViewType = prefsUi.GetNestedType("CategoryView", BindingFlags.NonPublic);
            var catIdField = catViewType.GetField("Identifier");
            Assert.NotNull(assign);

            var melonAsm = typeof(MelonLoader.MelonPreferences).Assembly;
            var dir = Path.Combine(Path.GetTempPath(), "neoumm-assign-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var tag = Guid.NewGuid().ToString("N").Substring(0, 8);
            var byAsmId = "UnrelatedSettings_" + tag;
            var byNameId = "ADOFAI_yt_dlp_" + tag;
            var orphanId = "OrphanCat_" + tag;
            var prevBase = MelonLoader.Host.BaseDirectory;
            var prevRoot = MelonLoader.Host.GameRootDirectory;
            MelonLoader.Host.BaseDirectory = dir;
            MelonLoader.Host.GameRootDirectory = dir;

            try
            {
                // Created from this test assembly -> OwnerAssembly == typeof(UnityModManagerCoreTests).Assembly.
                var asmCat = MelonLoader.MelonPreferences.CreateCategory(byAsmId, "General");
                asmCat.CreateEntry("Flag", true);

                // Clear OwnerAssembly to exercise normalized name fallback.
                var nameCat = MelonLoader.MelonPreferences.CreateCategory(byNameId, byNameId);
                nameCat.CreateEntry("Path", "");
                typeof(MelonLoader.MelonPreferences_Category).GetField("OwnerAssembly", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(nameCat, null);

                // Clear OwnerAssembly and use unmatched name -> orphan fallback.
                var orphanCat = MelonLoader.MelonPreferences.CreateCategory(orphanId, orphanId);
                orphanCat.CreateEntry("Val", 1);
                typeof(MelonLoader.MelonPreferences_Category).GetField("OwnerAssembly", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(orphanCat, null);

                var modByAsm = Activator.CreateInstance(extModType, "MelonLoader", "MyCustomMod", "1.0", "kind.mod", null, "Author", null, typeof(UnityModManagerCoreTests).Assembly);
                var modByName = Activator.CreateInstance(extModType, "MelonLoader", byNameId, "1.3.1", "kind.mod", null, "KkitutLab", null, null);
                var modList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(extModType))!;
                modList.Add(modByAsm);
                modList.Add(modByName);

                var args = new object[] { melonAsm, "", modList, null, null };
                assign.Invoke(null, args);

                var byMod = (System.Collections.IDictionary)args[3];
                var unmatched = ((System.Collections.IList)args[4]).Cast<object>().ToList();

                var asmModCats = ((System.Collections.IList)byMod[modByAsm]!).Cast<object>().ToList();
                Assert.Contains(asmModCats, c => (string)catIdField.GetValue(c) == byAsmId);

                var nameModCats = ((System.Collections.IList)byMod[modByName]!).Cast<object>().ToList();
                Assert.Contains(nameModCats, c => (string)catIdField.GetValue(c) == byNameId);

                Assert.Contains(unmatched, c => (string)catIdField.GetValue(c) == orphanId);
                Assert.DoesNotContain(unmatched, c => (string)catIdField.GetValue(c) == byAsmId || (string)catIdField.GetValue(c) == byNameId);
            }
            finally
            {
                MelonLoader.MelonPreferences.Categories.RemoveAll(c => c.Identifier == byAsmId || c.Identifier == byNameId || c.Identifier == orphanId);
                MelonLoader.Host.BaseDirectory = prevBase;
                MelonLoader.Host.GameRootDirectory = prevRoot;
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}
