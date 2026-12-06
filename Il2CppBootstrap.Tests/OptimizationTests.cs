using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using NeoUMM.Il2Cpp.Bootstrap;
using Xunit;
using Xunit.Abstractions;

namespace Il2CppBootstrap.Tests
{
    public sealed class OptimizationTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly ITestOutputHelper _output;

        public OptimizationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "neoumm-il2cpp-opt-tests-" + Guid.NewGuid().ToString("N"));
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
        public void InteropCache_SampledMetadata_InvalidatesOnHeadMidTailLengthAndMtime()
        {
            var asm = Path.Combine(_tempRoot, "GameAssembly.dll");
            var meta = Path.Combine(_tempRoot, "global-metadata.dat");
            File.WriteAllBytes(asm, new byte[1024]);

            // Larger than 3 * 64KB (192KB) so head/middle/tail sampling is exercised.
            var data = new byte[512 * 1024];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(meta, data);
            var fixedMtime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(meta, fixedMtime);

            var baseline = InteropCache.ComputeHash(asm, meta, "2022.3.42f1");

            // Head byte change (with identical mtime & length).
            data[16] ^= 0xFF;
            File.WriteAllBytes(meta, data);
            File.SetLastWriteTimeUtc(meta, fixedMtime);
            Assert.NotEqual(baseline, InteropCache.ComputeHash(asm, meta, "2022.3.42f1"));
            data[16] ^= 0xFF;

            // Middle byte change (with identical mtime & length).
            var midOffset = (data.Length - 64 * 1024) / 2 + 16;
            data[midOffset] ^= 0xFF;
            File.WriteAllBytes(meta, data);
            File.SetLastWriteTimeUtc(meta, fixedMtime);
            Assert.NotEqual(baseline, InteropCache.ComputeHash(asm, meta, "2022.3.42f1"));
            data[midOffset] ^= 0xFF;

            // Tail byte change (with identical mtime & length).
            data[^16] ^= 0xFF;
            File.WriteAllBytes(meta, data);
            File.SetLastWriteTimeUtc(meta, fixedMtime);
            Assert.NotEqual(baseline, InteropCache.ComputeHash(asm, meta, "2022.3.42f1"));
            data[^16] ^= 0xFF;

            // Restoring original bytes + mtime reproduces baseline.
            File.WriteAllBytes(meta, data);
            File.SetLastWriteTimeUtc(meta, fixedMtime);
            Assert.Equal(baseline, InteropCache.ComputeHash(asm, meta, "2022.3.42f1"));

            // Mtime change invalidates even with identical bytes.
            File.SetLastWriteTimeUtc(meta, fixedMtime.AddSeconds(5));
            Assert.NotEqual(baseline, InteropCache.ComputeHash(asm, meta, "2022.3.42f1"));

            // Length change invalidates.
            Array.Resize(ref data, data.Length + 1);
            File.WriteAllBytes(meta, data);
            File.SetLastWriteTimeUtc(meta, fixedMtime);
            Assert.NotEqual(baseline, InteropCache.ComputeHash(asm, meta, "2022.3.42f1"));
        }

        [Fact]
        public void InteropCache_SampledMetadata_50MB_IsMuchFasterThanFullSha256()
        {
            var asm = Path.Combine(_tempRoot, "GameAssembly.dll");
            var meta = Path.Combine(_tempRoot, "global-metadata-50mb.dat");
            File.WriteAllBytes(asm, new byte[256 * 1024]);

            // Create a 50MB synthetic metadata file.
            const int size = 50 * 1024 * 1024;
            var chunk = new byte[1024 * 1024];
            new Random(7).NextBytes(chunk);
            using (var fs = new FileStream(meta, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                for (int i = 0; i < size / chunk.Length; i++)
                    fs.Write(chunk, 0, chunk.Length);
            }

            // Warm up.
            _ = InteropCache.ComputeHash(asm, meta, "6000.0.23f1");

            var fullSw = Stopwatch.StartNew();
            using (var fs = new FileStream(meta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buf = new byte[64 * 1024];
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                    sha.AppendData(buf, 0, read);
                _ = sha.GetHashAndReset();
            }
            fullSw.Stop();

            var sampledSw = Stopwatch.StartNew();
            var hash = InteropCache.ComputeHash(asm, meta, "6000.0.23f1");
            sampledSw.Stop();

            Assert.Equal(64, hash.Length);
            var speedup = fullSw.Elapsed.TotalMilliseconds / Math.Max(0.01, sampledSw.Elapsed.TotalMilliseconds);
            _output.WriteLine($"50MB metadata: full SHA-256={fullSw.Elapsed.TotalMilliseconds:F2}ms, sampled={sampledSw.Elapsed.TotalMilliseconds:F2}ms, speedup={speedup:F1}x");
            Assert.True(sampledSw.Elapsed < fullSw.Elapsed, $"Expected sampled ({sampledSw.ElapsedMilliseconds}ms) < full ({fullSw.ElapsedMilliseconds}ms)");
        }

        [Fact]
        public void InteropSpanFixer_FixDirectory_ParallelFixesMultipleUnityEngineAssemblies()
        {
            var dir = Path.Combine(_tempRoot, "interop");
            Directory.CreateDirectory(dir);

            const int assemblyCount = 8;
            for (int i = 0; i < assemblyCount; i++)
            {
                var name = $"UnityEngine.Synthetic{i}Module";
                using var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)), name + ".dll", ModuleKind.Dll);
                var type = new TypeDefinition("UnityEngine", $"SynthType{i}", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, asm.MainModule.TypeSystem.Object);
                var method = new MethodDefinition("DoWork", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, asm.MainModule.TypeSystem.Int32);
                method.Body.InitLocals = false;
                method.Body.Variables.Add(new VariableDefinition(asm.MainModule.TypeSystem.Int32));
                var il = method.Body.GetILProcessor();
                il.Emit(OpCodes.Ldloc_0);
                il.Emit(OpCodes.Ret);
                type.Methods.Add(method);
                asm.MainModule.Types.Add(type);
                asm.Write(Path.Combine(dir, name + ".dll"));
            }

            var (fixedCount, skipped, zeroedLocals) = InteropSpanFixer.FixDirectory(dir);

            Assert.Equal(0, fixedCount);
            Assert.Equal(0, skipped);
            Assert.Equal(assemblyCount, zeroedLocals);

            // Verify every rewritten assembly now has InitLocals = true.
            for (int i = 0; i < assemblyCount; i++)
            {
                using var mod = ModuleDefinition.ReadModule(Path.Combine(dir, $"UnityEngine.Synthetic{i}Module.dll"));
                var method = mod.GetType($"UnityEngine.SynthType{i}").Methods[0];
                Assert.True(method.Body.InitLocals);
            }
        }

        [Fact]
        public void BootstrapLog_BuffersInfo_AndFlushesOnWarnErrorAndDispose()
        {
            var gameRoot = Path.Combine(_tempRoot, "log-game");
            Directory.CreateDirectory(gameRoot);

            string logPath;
            using (var log = new BootstrapLog(gameRoot))
            {
                logPath = log.LogPath!;
                Assert.NotNull(logPath);

                log.Info("buffered-info-line");
                // Warn must flush immediately (bringing the buffered info line with it).
                log.Warn("immediate-warn-line");

                var afterWarn = ReadSharedText(logPath);
                Assert.Contains("buffered-info-line", afterWarn);
                Assert.Contains("immediate-warn-line", afterWarn);

                log.Info("after-warn-info");
                log.Flush();
                var afterExplicitFlush = ReadSharedText(logPath);
                Assert.Contains("after-warn-info", afterExplicitFlush);

                log.Info("final-info-before-dispose");
            }

            var afterDispose = ReadSharedText(logPath);
            Assert.Contains("final-info-before-dispose", afterDispose);
        }

        [Fact]
        public void AssemblyResolver_CachesAlreadyLoadedAssembliesBySimpleName()
        {
            var resolver = new AssemblyResolver(_tempRoot, _tempRoot);
            var targetName = typeof(InteropCache).Assembly.GetName().Name!;

            var first = resolver.Resolve(AssemblyLoadContext.Default, new AssemblyName(targetName));
            var second = resolver.Resolve(AssemblyLoadContext.Default, new AssemblyName(targetName.ToUpperInvariant()));

            Assert.Same(typeof(InteropCache).Assembly, first);
            Assert.Same(first, second);

            // Fast repeated lookups from cache.
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 10_000; i++)
                Assert.Same(first, resolver.Resolve(AssemblyLoadContext.Default, new AssemblyName(targetName)));
            sw.Stop();
            _output.WriteLine($"10,000 cached AssemblyResolver.Resolve calls: {sw.Elapsed.TotalMilliseconds:F2}ms");
        }

        private static string ReadSharedText(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }
    }
}
