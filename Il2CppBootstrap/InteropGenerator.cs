using System;
using System.Diagnostics;
using System.IO;
using Cpp2IL.Core;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Il2CppInterop.Common;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using Cpp2IlLogger = Cpp2IL.Core.Logging.Logger;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal static class InteropGenerator
    {
        public static void EnsureGenerated(GameLayout layout, DetectedUnityVersion unityVersion, BootstrapLog log)
        {
            var unityLibsDir = UnityBaseLibs.GetDirectory(layout, unityVersion.SystemVersion);
            string Hash(bool unstripped) => InteropCache.ComputeHash(
                layout.GameAssemblyPath,
                layout.GlobalMetadataPath,
                unityVersion.RawString,
                InteropCache.GeneratorStamp + (unstripped ? "|unstripped" : ""));

            // Missing libs are retried every launch so a stripped cache built offline gets replaced once online.
            var haveLibs = UnityBaseLibs.IsPresent(unityLibsDir)
                || UnityBaseLibs.TryDownload(unityLibsDir, unityVersion.SystemVersion, log, TimeSpan.FromSeconds(30));
            var hash = Hash(haveLibs);

            if (InteropCache.IsCacheValid(layout.InteropDir, hash))
            {
                log.Info($"Interop cache hit ({hash[..12]}{(haveLibs ? ", unstripped" : ", stripped")}) at '{layout.InteropDir}'.");
                log.Flush();
                return;
            }

            log.Info($"Interop cache miss ({hash[..12]}); generating interop assemblies for Unity {unityVersion.RawString}...");
            log.Flush();
            var sw = Stopwatch.StartNew();

            var parent = Path.GetDirectoryName(Path.GetFullPath(layout.InteropDir)) ?? layout.GameRoot;
            Directory.CreateDirectory(parent);
            var stagingDir = Path.Combine(parent, $"interop.tmp.{Environment.ProcessId}");
            InteropCache.TryDeleteDirectory(stagingDir);
            Directory.CreateDirectory(stagingDir);

            void OnCpp2IlInfo(string msg, string src) => log.Write("Info", $"Cpp2IL/{src}", msg.TrimEnd());
            void OnCpp2IlWarn(string msg, string src) => log.Write("Warn", $"Cpp2IL/{src}", msg.TrimEnd());
            void OnCpp2IlError(string msg, string src) => log.Write("Error", $"Cpp2IL/{src}", msg.TrimEnd());

            Cpp2IlLogger.InfoLog += OnCpp2IlInfo;
            Cpp2IlLogger.WarningLog += OnCpp2IlWarn;
            Cpp2IlLogger.ErrorLog += OnCpp2IlError;

            try
            {
                Cpp2IlApi.Init(Path.Combine(layout.Il2CppDir, "cpp2il-plugins"));
                Cpp2IlApi.InitializeLibCpp2Il(
                    layout.GameAssemblyPath,
                    layout.GlobalMetadataPath,
                    unityVersion.AssetVersion,
                    allowUserToInputAddresses: false);

                var appContext = Cpp2IlApi.CurrentAppContext
                    ?? throw new InvalidOperationException("Cpp2IL failed to initialize ApplicationAnalysisContext.");

                new AttributeInjectorProcessingLayer().Process(appContext, null);

                var assemblies = new AsmResolverDllOutputFormatEmpty().BuildAssemblies(appContext);
                log.Info($"Cpp2IL extracted {assemblies.Count} dummy assemblies in {sw.ElapsedMilliseconds} ms.");
                log.Flush();

                var genOptions = new GeneratorOptions
                {
                    Source = assemblies,
                    OutputDir = stagingDir,
                    GameAssemblyPath = layout.GameAssemblyPath,
                    UnityBaseLibsDir = haveLibs ? unityLibsDir : null,
                    Parallel = true,
                };

                if (haveLibs)
                {
                    try
                    {
                        UnstripTranslatorPatch.Apply(log.Warn);
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"Could not extend the unstripper ({ex.GetBaseException().Message}); unstripped methods allocating value-type arrays will throw.");
                    }
                }

                using var generator = Il2CppInteropGenerator.Create(genOptions)
                    .AddLogger(log)
                    .AddInteropAssemblyGenerator();
                generator.Run();

                try
                {
                    var (fixedSpans, skippedSpans, zeroedLocals) = InteropSpanFixer.FixDirectory(stagingDir);
                    log.Info($"Rewrote {fixedSpans} unstripped engine methods to pass strings/arrays through System spans ({skippedSpans} left as generated); zero-initialised locals in {zeroedLocals}.");
                }
                catch (Exception ex)
                {
                    log.Warn($"Could not rewrite span-based engine methods ({ex.GetBaseException().Message}); some unstripped Unity APIs taking strings or arrays will throw MissingMethodException.");
                }

                InteropCache.CommitStagingDirectory(stagingDir, layout.InteropDir, hash);
                log.Info($"Interop generation complete in {sw.ElapsedMilliseconds} ms -> '{layout.InteropDir}'.");
                log.Flush();
            }
            catch
            {
                InteropCache.TryDeleteDirectory(stagingDir);
                throw;
            }
            finally
            {
                log.Flush();
                Cpp2IlLogger.InfoLog -= OnCpp2IlInfo;
                Cpp2IlLogger.WarningLog -= OnCpp2IlWarn;
                Cpp2IlLogger.ErrorLog -= OnCpp2IlError;
                try
                {
                    Cpp2IlApi.ResetInternalState();
                }
                catch
                {
                    // Ignore cleanup errors if initialization aborted early.
                }
            }
        }
    }
}
