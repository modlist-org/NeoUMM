using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Il2CppInterop.Common;
using Il2CppInterop.HarmonySupport;
using Il2CppInterop.Runtime.Startup;
using NeoUMM.Il2Cpp.Bootstrap;

namespace Doorstop
{
    public class Entrypoint
    {
        private static int _started;
        private static BootstrapLog? _log;
        private static AssemblyResolver? _resolver;

        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;

            UnpreloadDoorstop();

            string? gameRoot = null;
            try
            {
                var asmLocation = typeof(Entrypoint).Assembly.Location;
                var il2cppDir = !string.IsNullOrEmpty(asmLocation) ? Path.GetDirectoryName(Path.GetFullPath(asmLocation)) : null;
                gameRoot = GameLayout.ResolveGameRoot(asmLocation, Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH"));

                _log = new BootstrapLog(gameRoot);
                _log.Info($"NeoUMM IL2CPP bootstrap starting (root='{gameRoot}').");

                ApplyQueuedPending(gameRoot, _log);

                var layout = GameLayout.Discover(gameRoot, il2cppDir);
                _log.Info($"Layout discovered: data='{layout.DataDir}', assembly='{layout.GameAssemblyPath}', metadata='{layout.GlobalMetadataPath}'.");

                var unityVersion = UnityVersionDetector.Detect(layout);
                _log.Info($"Detected Unity version {unityVersion.RawString} (parsed={unityVersion.SystemVersion}, source={unityVersion.Source}).");

                try
                {
                    var tpaAdded = AssemblyResolver.EnsureTrustedPlatformAssemblies(new[] { layout.Il2CppDir });
                    if (tpaAdded > 0)
                        _log.Info($"Added {tpaAdded} assemblies to TRUSTED_PLATFORM_ASSEMBLIES for Mono.Cecil resolution.");
                }
                catch (Exception ex)
                {
                    // Best effort: without it Harmony detours fail, but interop/runtime startup can still proceed.
                    _log.Warn($"Could not extend TRUSTED_PLATFORM_ASSEMBLIES; Harmony patches may fail: {ex.Message}");
                }

                InteropGenerator.EnsureGenerated(layout, unityVersion, _log);

                _resolver = new AssemblyResolver(layout.Il2CppDir, layout.InteropDir, _log, layout.GameAssemblyPath);
                _resolver.Install();

                Il2CppInteropRuntime.Create(new RuntimeConfiguration
                {
                    UnityVersion = unityVersion.SystemVersion,
                    DetourProvider = new MonoModDetourProvider(),
                })
                .AddLogger(_log)
                .AddHarmonySupport()
                .Start();

                _log.Info("Il2CppInteropRuntime started with Harmony support.");

                UnityInitHook.Install(layout, unityVersion, _log);
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.Error("Fatal error during NeoUMM IL2CPP bootstrap", ex);
                }
                else
                {
                    try { Console.Error.WriteLine($"[NeoUMM.Il2Cpp.Bootstrap] Fatal error (root='{gameRoot}'): {ex}"); } catch { }
                }
            }
        }

        /// <summary>
        /// Strips Doorstop from LD_PRELOAD / DYLD_INSERT_LIBRARIES so child processes spawned by mods or
        /// the NeoUMM helper do not inherit the preload (matching UnityModManager/Doorstop.cs).
        /// </summary>
        internal static void UnpreloadDoorstop()
        {
            foreach (var name in new[] { "LD_PRELOAD", "DYLD_INSERT_LIBRARIES" })
            {
                try
                {
                    var value = Environment.GetEnvironmentVariable(name);
                    if (string.IsNullOrEmpty(value) || value.IndexOf("doorstop", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    var kept = new List<string>();
                    var separators = name == "DYLD_INSERT_LIBRARIES" ? new[] { ':' } : new[] { ':', ' ' };
                    foreach (var lib in value.Split(separators, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (Path.GetFileName(lib).IndexOf("doorstop", StringComparison.OrdinalIgnoreCase) < 0)
                            kept.Add(lib);
                    }

                    Environment.SetEnvironmentVariable(name, kept.Count == 0 ? null : string.Join(":", kept));
                }
                catch
                {
                    // Not worth failing the load over.
                }
            }
        }

        /// <summary>
        /// Applies queued installer operations (NeoUMM/pending.json) before interop or mods load
        /// (matching UnityModManager/Explore.cs Installer.ApplyQueued).
        /// </summary>
        internal static void ApplyQueuedPending(string gameRoot, BootstrapLog log)
        {
            try
            {
                var pendingPath = Path.Combine(gameRoot, "NeoUMM", "pending.json");
                if (!File.Exists(pendingPath))
                    return;

                var program = Path.Combine(
                    gameRoot,
                    "NeoUMM",
                    "bin",
                    Path.DirectorySeparatorChar == '\\' ? "neoumm.exe" : "neoumm");

                if (!File.Exists(program))
                {
                    log.Warn($"Found '{pendingPath}' but installer helper '{program}' is missing.");
                    return;
                }

                log.Info("Applying queued installer changes (apply-pending --boot)...");
                var info = new ProcessStartInfo(program)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = gameRoot,
                };
                info.ArgumentList.Add("--cli");
                info.ArgumentList.Add("--game");
                info.ArgumentList.Add(gameRoot);
                info.ArgumentList.Add("apply-pending");
                info.ArgumentList.Add("--boot");

                using var proc = Process.Start(info);
                if (proc == null)
                {
                    log.Warn("Could not start installer helper process.");
                    return;
                }

                var err = new StringBuilder();
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null)
                        lock (err) err.AppendLine(e.Data);
                };
                proc.BeginErrorReadLine();

                string? output = null;
                var readThread = new Thread(() =>
                {
                    try
                    {
                        output = proc.StandardOutput.ReadToEnd();
                    }
                    catch
                    {
                        // Process may be killed or disposed on timeout.
                    }
                }) { IsBackground = true };
                readThread.Start();

                if (!proc.WaitForExit(60000))
                {
                    try { proc.Kill(); } catch { }
                    readThread.Join(1000);
                    log.Warn("Could not apply queued changes: timed out.");
                    return;
                }

                // Parameterless WaitForExit drains async ErrorDataReceived callbacks after the timed wait succeeds.
                proc.WaitForExit();
                readThread.Join(2000);
                string errText;
                lock (err) errText = err.ToString().Trim();

                if (proc.ExitCode == 0)
                {
                    var trimmed = (output ?? "").Trim();
                    log.Info(string.IsNullOrEmpty(trimmed) ? "Queued installer changes applied." : trimmed);
                }
                else
                {
                    log.Warn($"Could not apply queued changes (exit {proc.ExitCode}): {errText}");
                }
            }
            catch (Exception ex)
            {
                log.Warn($"Could not apply queued changes: {ex.Message}");
            }
        }
    }
}
