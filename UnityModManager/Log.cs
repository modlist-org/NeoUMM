using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class ModEntry
        {
            public class ModLogger
            {
                protected readonly string Prefix;
                protected readonly string PrefixError;
                protected readonly string PrefixCritical;
                protected readonly string PrefixWarning;
                protected readonly string PrefixException;

                public ModLogger(string Id)
                {
                    Prefix = $"[{Id}] ";
                    PrefixError = $"[{Id}] [Error] ";
                    PrefixCritical = $"[{Id}] [Critical] ";
                    PrefixWarning = $"[{Id}] [Warning] ";
                    PrefixException = $"[{Id}] [Exception] ";
                }

                public void Log(string str)
                {
                    UnityModManager.Logger.Log(str, Prefix);
                }

                public void Error(string str)
                {
                    UnityModManager.Logger.Log(str, PrefixError);
                }

                public void Critical(string str)
                {
                    UnityModManager.Logger.Log(str, PrefixCritical);
                }

                public void Warning(string str)
                {
                    UnityModManager.Logger.Log(str, PrefixWarning);
                }

                public void NativeLog(string str)
                {
                    UnityModManager.Logger.NativeLog(str, Prefix);
                }

                /// <summary>
                /// [0.17.0]
                /// </summary>
                public void LogException(string key, Exception e)
                {
                    UnityModManager.Logger.LogException(key, e, PrefixException);
                }

                /// <summary>
                /// [0.17.0]
                /// </summary>
                public void LogException(Exception e)
                {
                    UnityModManager.Logger.LogException(null, e, PrefixException);
                }
            }
        }

        public static class Logger
        {
            const string Prefix = "[Manager] ";
            const string PrefixError = "[Manager] [Error] ";
            const string PrefixException = "[Manager] [Exception] ";

            public static readonly string filepath = Path.Combine(ManagerDir, "Log.txt");

            public static void NativeLog(string str)
            {
                NativeLog(str, Prefix);
            }

            public static void NativeLog(string str, string prefix)
            {
                Write(prefix + str, true);
            }

            public static void Log(string str)
            {
                Log(str, Prefix);
            }

            public static void Log(string str, string prefix)
            {
                Write(prefix + str);
            }

            public static void Error(string str)
            {
                Error(str, PrefixError);
            }

            public static void Error(string str, string prefix)
            {
                Write(prefix + str);
            }

            /// <summary>
            /// [0.17.0]
            /// </summary>
            public static void LogException(Exception e)
            {
                LogException(null, e, PrefixException);
            }

            /// <summary>
            /// [0.17.0]
            /// </summary>
            public static void LogException(string key, Exception e)
            {
                LogException(key, e, PrefixException);
            }

            /// <summary>
            /// [0.17.0]
            /// </summary>
            public static void LogException(string key, Exception e, string prefix)
            {
                if (string.IsNullOrEmpty(key))
                    Write($"{prefix}{e.GetType().Name} - {e.Message}");
                else
                    Write($"{prefix}{key}: {e.GetType().Name} - {e.Message}");
                Console.WriteLine(e.ToString());
            }
            
            private static bool hasErrors;
            private static int bufferCapacity = 100;
            private static List<string> buffer = new List<string>(bufferCapacity);
            internal static int historyCapacity = 200;
            internal static List<string> history = new List<string>(historyCapacity * 2);

            private static void Write(string str, bool onlyNative = false)
            {
                if (str == null)
                    return;

                Console.WriteLine(str);

                if (onlyNative)
                    return;

                // Boot logs from a background thread while the main thread may log too.
                lock (buffer)
                {
                    buffer.Add(str);
                    history.Add(str);

                    if (history.Count >= historyCapacity * 2)
                    {
                        history.RemoveRange(0, history.Count - historyCapacity);
                    }
                }
            }

            internal static string[] HistoryTail()
            {
                lock (buffer)
                {
                    var start = Math.Max(0, history.Count - historyCapacity);
                    return history.GetRange(start, history.Count - start).ToArray();
                }
            }

            private static float timer;

            internal static void Watcher(float dt)
            {
                if (buffer.Count >= bufferCapacity || timer > 0.5f)
                {
                    WriteBuffers();
                }
                else
                {
                    timer += dt;
                }
            }

            internal static void WriteBuffers()
            {
                lock (buffer)
                    WriteBuffersLocked();
            }

            private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
            private static StreamWriter logWriter;

            static void CloseLogWriterLocked()
            {
                if (logWriter != null)
                {
                    try { logWriter.Dispose(); } catch { }
                    logWriter = null;
                }
            }

            static void WriteBuffersLocked()
            {
                try
                {
                    if (buffer.Count > 0 && !hasErrors)
                    {
                        if (logWriter == null)
                        {
                            var fs = new FileStream(filepath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                            logWriter = new StreamWriter(fs, Utf8NoBom);
                        }
                        for (var i = 0; i < buffer.Count; i++)
                        {
                            logWriter.WriteLine(buffer[i]);
                        }
                        logWriter.Flush();
                    }
                }
                catch (UnauthorizedAccessException e)
                {
                    CloseLogWriterLocked();
                    hasErrors = true;
                    Console.WriteLine(PrefixException + e.ToString());
                    Console.WriteLine(Prefix + "Uncheck the read-only box from the UnityModManager folder.");
                    history.Add(PrefixException + e.ToString());
                    history.Add(Prefix + "Uncheck the read-only box from the UnityModManager folder.");
                }
                catch (Exception e)
                {
                    CloseLogWriterLocked();
                    Console.WriteLine(PrefixException + e.ToString());
                    history.Add(PrefixException + e.ToString());
                }

                buffer.Clear();
                timer = 0;
            }

            public static void Clear()
            {
                lock (buffer)
                {
                    buffer.Clear();
                    history.Clear();
                    CloseLogWriterLocked();
                    if (File.Exists(filepath) && !hasErrors)
                    {
                        try
                        {
                            File.Delete(filepath);
                        }
                        catch (UnauthorizedAccessException e)
                        {
                            hasErrors = true;
                            Console.WriteLine(PrefixException + e.ToString());
                            Console.WriteLine(Prefix + "Uncheck the read-only box from the UnityModManager folder.");
                            history.Add(PrefixException + e.ToString());
                            history.Add(Prefix + "Uncheck the read-only box from the UnityModManager folder.");
                        }
                        catch (Exception e)
                        {
                            hasErrors = true;
                            Console.WriteLine(PrefixException + e.ToString());
                            history.Add(PrefixException + e.ToString());
                        }
                    }
                }
            }

            static readonly string[] LoaderTags = { "Manager", "MelonLoader", "BepInEx", "Harmony" };

            internal static bool TryReadTag(string line, out string tag)
            {
                tag = null;
                if (string.IsNullOrEmpty(line) || line[0] != '[')
                    return false;
                var end = line.IndexOf(']', 1);
                if (end <= 1 || end + 1 >= line.Length || line[end + 1] != ' ')
                    return false;
                tag = line.Substring(1, end - 1);
                return true;
            }

            static bool IsLoaderTag(string tag)
            {
                for (var i = 0; i < LoaderTags.Length; i++)
                    if (string.Equals(tag, LoaderTags[i], StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }

            static bool MatchesTag(string tag, HashSet<string> tags)
            {
                if (tags == null || tags.Count == 0 || string.IsNullOrEmpty(tag))
                    return false;
                if (tags.Contains(tag))
                    return true;
                // MelonLoader instances with an explicit ID log as [ID:Name].
                var colon = tag.IndexOf(':');
                return colon > 0 && colon + 1 < tag.Length && tags.Contains(tag.Substring(colon + 1));
            }

            static bool ContainsMention(string line, HashSet<string> terms)
            {
                foreach (var term in terms)
                {
                    if (string.IsNullOrEmpty(term))
                        continue;
                    var start = 0;
                    while (start <= line.Length - term.Length)
                    {
                        var at = line.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
                        if (at < 0)
                            break;
                        var beforeOk = at == 0 || !char.IsLetterOrDigit(line[at - 1]);
                        var end = at + term.Length;
                        var afterOk = end >= line.Length || !char.IsLetterOrDigit(line[end]);
                        if (beforeOk && afterOk)
                            return true;
                        start = at + 1;
                    }
                }
                return false;
            }

            internal static List<string> ExtractModLogLines(IEnumerable<string> lines, ICollection<string> targetTags)
            {
                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (targetTags != null)
                    foreach (var t in targetTags)
                        if (!string.IsNullOrEmpty(t))
                            targets.Add(t);

                var result = new List<string>();
                if (lines == null || targets.Count == 0)
                    return result;

                var inMatch = false;
                foreach (var line in lines)
                {
                    if (line == null)
                        continue;
                    if (TryReadTag(line, out var tag))
                    {
                        inMatch = MatchesTag(tag, targets) || (IsLoaderTag(tag) && ContainsMention(line, targets));
                        if (inMatch)
                            result.Add(line);
                    }
                    else if (inMatch)
                    {
                        result.Add(line);
                    }
                }
                return result;
            }

            static bool LooksLikeExceptionLine(string line)
            {
                if (string.IsNullOrEmpty(line))
                    return false;
                if (char.IsWhiteSpace(line[0])
                    || line.StartsWith("File name:", StringComparison.Ordinal)
                    || line.StartsWith("Fusion log:", StringComparison.Ordinal)
                    || line.StartsWith("Rethrow as ", StringComparison.Ordinal))
                    return true;
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    return false;
                var head = line.Substring(0, colon);
                return head.IndexOf(' ') < 0 && (head.EndsWith("Exception", StringComparison.Ordinal) || head.EndsWith("Error", StringComparison.Ordinal));
            }

            internal static IEnumerable<string> FilterGameLogLines(IEnumerable<string> lines, ICollection<string> targetTags, ICollection<string> otherTags)
            {
                var others = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (otherTags != null)
                    foreach (var t in otherTags)
                        if (!string.IsNullOrEmpty(t) && !IsLoaderTag(t))
                            others.Add(t);
                if (targetTags != null)
                    foreach (var t in targetTags)
                        if (!string.IsNullOrEmpty(t))
                            others.Remove(t);

                if (lines == null)
                    yield break;

                var skippingOtherTrace = false;
                foreach (var line in lines)
                {
                    if (line == null)
                        continue;
                    if (TryReadTag(line, out var tag))
                    {
                        if (MatchesTag(tag, others))
                        {
                            skippingOtherTrace = true;
                            continue;
                        }
                        skippingOtherTrace = false;
                        yield return line;
                        continue;
                    }
                    if (skippingOtherTrace && LooksLikeExceptionLine(line))
                        continue;
                    skippingOtherTrace = false;
                    yield return line;
                }
            }

            internal static string FindUnityLogPath(string consoleLogPath, string persistentDataPath, string dataPath, string companyName, string productName)
            {
                if (!string.IsNullOrEmpty(consoleLogPath) && File.Exists(consoleLogPath))
                    return consoleLogPath;

                var files = new[] { "Player.log", "output_log.txt" };
                var folders = new List<string>();
                if (!string.IsNullOrEmpty(persistentDataPath))
                    folders.Add(persistentDataPath);
                if (!string.IsNullOrEmpty(dataPath))
                    folders.Add(dataPath);
                if (IsMacPlatform() && !string.IsNullOrEmpty(companyName) && !string.IsNullOrEmpty(productName))
                {
                    var home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                    if (!string.IsNullOrEmpty(home))
                        folders.Add(Path.Combine(Path.Combine(Path.Combine(Path.Combine(home, "Library"), "Logs"), companyName), productName));
                }

                foreach (var folder in folders)
                {
                    foreach (var file in files)
                    {
                        var candidate = Path.Combine(folder, file);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
                return null;
            }

            static string SafeApplicationProperty(string name)
            {
                try
                {
                    return typeof(Application).GetProperty(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null) as string;
                }
                catch
                {
                    return null;
                }
            }

            // Must be called on Unity's main thread.
            internal static void CaptureEnvironment(out string unityLogPath, out string gameName, out string gameVer, out string unityVer)
            {
                string persistent = null, data = null;
                try { persistent = Application.persistentDataPath; } catch { }
                try { data = Application.dataPath; } catch { }
                var consoleLog = SafeApplicationProperty("consoleLogPath");
                var company = SafeApplicationProperty("companyName");
                string product = null;
                try { product = Application.productName; } catch { }
                unityLogPath = FindUnityLogPath(consoleLog, persistent, data, company, product);
                gameName = !string.IsNullOrEmpty(Config?.Name) ? Config.Name : (product ?? "");
                gameVer = SafeApplicationProperty("version") ?? (gameVersion != null ? gameVersion.ToString() : "");
                unityVer = null;
                try { unityVer = Application.unityVersion; } catch { }
                if (string.IsNullOrEmpty(unityVer) && unityVersion != null)
                    unityVer = unityVersion.ToString();
            }

            static string SafeFileName(string raw)
            {
                if (string.IsNullOrEmpty(raw))
                    return "mod";
                var invalid = Path.GetInvalidFileNameChars();
                var sb = new StringBuilder(raw.Length);
                foreach (var ch in raw)
                {
                    if (ch < 32 || ch == '/' || ch == '\\' || ch == ':' || Array.IndexOf(invalid, ch) >= 0)
                        sb.Append('_');
                    else
                        sb.Append(ch);
                }
                var cleaned = sb.ToString().Trim(' ', '.');
                return cleaned.Length == 0 ? "mod" : cleaned;
            }

            static IEnumerable<string> ReadLinesShared(string path)
            {
                // Unity keeps Player.log open for writing on Windows, so FileShare.ReadWrite is required.
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                        yield return line;
                }
            }

            internal static string ExportModLog(
                string modId,
                string displayName,
                string modVersion,
                string loader,
                string status,
                ICollection<string> targetTags,
                ICollection<string> otherTags,
                string[] installedSummary,
                string unityLogPath,
                string gameName,
                string gameVer,
                string unityVer,
                string managerLogPath = null,
                string outputDir = null)
            {
                if (string.IsNullOrEmpty(managerLogPath))
                {
                    WriteBuffers();
                    managerLogPath = filepath;
                }
                if (string.IsNullOrEmpty(outputDir))
                    outputDir = Path.Combine(ManagerDir, "Logs");

                Directory.CreateDirectory(outputDir);
                var safeName = SafeFileName(string.IsNullOrEmpty(modId) ? displayName : modId);
                var outPath = Path.Combine(outputDir, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

                IEnumerable<string> sourceLines;
                if (!string.IsNullOrEmpty(managerLogPath) && File.Exists(managerLogPath))
                {
                    sourceLines = ReadLinesShared(managerLogPath);
                }
                else
                {
                    lock (buffer)
                        sourceLines = history.ToArray();
                }

                var modLines = ExtractModLogLines(sourceLines, targetTags);

                using (var writer = new StreamWriter(outPath, false, new UTF8Encoding(false)))
                {
                    writer.WriteLine("=== NeoUMM Mod Log Export ===");
                    writer.WriteLine($"Exported: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    var label = string.IsNullOrEmpty(displayName) ? modId : displayName;
                    var idPart = !string.IsNullOrEmpty(modId) && !string.Equals(modId, label, StringComparison.Ordinal) ? $" ({modId})" : "";
                    writer.WriteLine($"Mod: {label}{idPart} v{modVersion} [{loader}]");
                    if (!string.IsNullOrEmpty(status))
                        writer.WriteLine($"Status: {status}");
                    writer.WriteLine($"Game: {gameName} {gameVer} (Unity {unityVer}, NeoUMM {version})");
                    writer.WriteLine($"OS: {Environment.OSVersion}");
                    if (installedSummary != null && installedSummary.Length > 0)
                    {
                        writer.WriteLine($"Installed Mods ({installedSummary.Length}):");
                        for (var i = 0; i < installedSummary.Length; i++)
                            writer.WriteLine("- " + installedSummary[i]);
                    }
                    writer.WriteLine();
                    writer.WriteLine($"=== Mod Log: {label} ===");
                    if (modLines.Count == 0)
                    {
                        writer.WriteLine("(no mod-specific log lines)");
                    }
                    else
                    {
                        for (var i = 0; i < modLines.Count; i++)
                            writer.WriteLine(modLines[i]);
                    }
                    writer.WriteLine();
                    if (!string.IsNullOrEmpty(unityLogPath) && File.Exists(unityLogPath))
                    {
                        writer.WriteLine($"=== Game Log ({unityLogPath}) ===");
                        foreach (var line in FilterGameLogLines(ReadLinesShared(unityLogPath), targetTags, otherTags))
                            writer.WriteLine(line);
                    }
                    else
                    {
                        writer.WriteLine("=== Game Log ===");
                        writer.WriteLine("(Unity game log not found)");
                    }
                }

                return outPath;
            }
        }
    }
}
