using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using Xunit;

namespace BepInEx.Il2Cpp.Tests
{
    public sealed class BepInExRound2RegressionTests : IDisposable
    {
        private readonly string _tempRoot;

        public BepInExRound2RegressionTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "bepinex-r2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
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

        [Fact]
        public void LoadPlugins_CaseMismatchedDependencyGuid_LoadsOnce()
        {
            var lib = new PluginInfo
            {
                Metadata = new BepInPlugin("com.Test.Lib", "Lib", "1.0.0"),
                Dependencies = Array.Empty<BepInDependency>(),
                Incompatibilities = Array.Empty<BepInIncompatibility>(),
            };
            var consumer = new PluginInfo
            {
                Metadata = new BepInPlugin("com.aaa.Consumer", "Consumer", "1.0.0"),
                Dependencies = new[] { new BepInDependency("com.test.lib") },
                Incompatibilities = Array.Empty<BepInIncompatibility>(),
            };

            var loaded = new List<string>();
            var errors = new List<string>();
            PluginResolver.Resolve(
                new List<PluginInfo> { consumer, lib },
                errors,
                (_, _, _) => { },
                info => { loaded.Add(info.Metadata.GUID); return true; });

            Assert.Empty(errors);
            Assert.Equal(new[] { "com.Test.Lib", "com.aaa.Consumer" }, loaded);
        }

        [Fact]
        public void ConfigFile_Reload_PreservesOrphanedEntriesWhenSaveOnConfigSetTrue()
        {
            var cfgPath = Path.Combine(_tempRoot, "reload.cfg");
            var cfg = new ConfigFile(cfgPath, saveOnInit: false);
            var bound = cfg.Bind("A", "BoundKey", 1);
            Assert.True(cfg.SaveOnConfigSet);

            File.WriteAllText(cfgPath, "[A]\nBoundKey = 2\n\n[Z]\nOrphanKey = secret\n");
            cfg.Reload();

            Assert.Equal(2, bound.Value);
            var disk = File.ReadAllText(cfgPath);
            Assert.Contains("OrphanKey = secret", disk);
        }

        [Fact]
        public void TomlTypeConverter_NegativeIntegers_RoundTripUnderNordicLocale()
        {
            var prev = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI");
                Assert.Equal("-5", TomlTypeConverter.ConvertToString(-5, typeof(int)));
                Assert.Equal(-5, TomlTypeConverter.ConvertToValue<int>(TomlTypeConverter.ConvertToString(-5, typeof(int))));
                Assert.Equal("-123456789012", TomlTypeConverter.ConvertToString(-123456789012L, typeof(long)));
                Assert.Equal(-123456789012L, TomlTypeConverter.ConvertToValue<long>(TomlTypeConverter.ConvertToString(-123456789012L, typeof(long))));
                Assert.Equal((short)-42, TomlTypeConverter.ConvertToValue<short>(TomlTypeConverter.ConvertToString((short)-42, typeof(short))));
                Assert.Equal((sbyte)-7, TomlTypeConverter.ConvertToValue<sbyte>(TomlTypeConverter.ConvertToString((sbyte)-7, typeof(sbyte))));
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = prev;
            }
        }

        [Theory]
        [InlineData("<2.0.0")]
        [InlineData("<=2.0.0")]
        [InlineData(" < 1.5.0 ")]
        public void BepInDependency_ParseMinimumVersion_UpperBoundReturnsZero(string range)
        {
            Assert.Equal(new Version(0, 0), BepInDependency.ParseMinimumVersion(range));
        }

        [Fact]
        public void ConfigFile_Reload_TrimsSectionAndSkipsInvalidLines()
        {
            var cfgPath = Path.Combine(_tempRoot, "spaces.cfg");
            File.WriteAllText(cfgPath, "[ General ]\nValidKey = 42\nbad[key] = 1\n");

            var cfg = new ConfigFile(cfgPath, saveOnInit: false);
            var entry = cfg.Bind("General", "ValidKey", 0);
            Assert.Equal(42, entry.Value);
        }
    }
}
