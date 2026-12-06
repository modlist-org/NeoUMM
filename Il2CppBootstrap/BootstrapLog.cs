using System;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    internal sealed class BootstrapLog : ILogger, IDisposable
    {
        private readonly object _sync = new();
        private StreamWriter? _writer;
        private bool _disposed;

        public string? LogPath { get; }

        public BootstrapLog(string? gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot))
                return;

            try
            {
                var logDir = Path.Combine(gameRoot, "UnityModManager");
                Directory.CreateDirectory(logDir);
                LogPath = Path.Combine(logDir, "Bootstrap.log");
                var stream = new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = false,
                };
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }
            catch (Exception ex)
            {
                WriteStderr($"[Bootstrap] [Warn] Could not open log file '{LogPath}': {ex.Message}");
                _writer = null;
            }
        }

        public void Info(string message) => Write("Info", "Bootstrap", message);
        public void Warn(string message) => Write("Warn", "Bootstrap", message);
        public void Error(string message) => Write("Error", "Bootstrap", message);

        public void Error(string message, Exception ex) =>
            Write("Error", "Bootstrap", $"{message}: {ex}");

        public void Write(string level, string source, string message)
        {
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{source}] [{level}] {message}";
            var flushNow = !string.Equals(level, "Info", StringComparison.OrdinalIgnoreCase);
            lock (_sync)
            {
                if (_writer != null)
                {
                    try
                    {
                        _writer.WriteLine(line);
                        if (flushNow)
                            _writer.Flush();
                        return;
                    }
                    catch
                    {
                        // Fall through to stderr if disk write fails.
                    }
                }
            }
            WriteStderr(line);
        }

        public void Flush()
        {
            lock (_sync)
            {
                if (_writer == null)
                    return;
                try
                {
                    _writer.Flush();
                }
                catch
                {
                }
            }
        }

        private void OnProcessExit(object? sender, EventArgs e) => Flush();

        private static void WriteStderr(string line)
        {
            try
            {
                Console.Error.WriteLine(line);
            }
            catch
            {
                // Nothing left to report to.
            }
        }

        IDisposable ILogger.BeginScope<TState>(TState state) => NullScope.Instance;

        bool ILogger.IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        void ILogger.Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Information)
                return;

            var msg = formatter(state, exception);
            if (exception != null)
                msg = string.IsNullOrEmpty(msg) ? exception.ToString() : $"{msg}: {exception}";

            var level = logLevel switch
            {
                LogLevel.Warning => "Warn",
                LogLevel.Error => "Error",
                LogLevel.Critical => "Critical",
                _ => "Info",
            };
            Write(level, "Il2CppInterop", msg);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                try
                {
                    _writer?.Flush();
                }
                catch
                {
                }
                _writer?.Dispose();
                _writer = null;
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
