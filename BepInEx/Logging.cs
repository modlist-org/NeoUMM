using System;
using System.Collections;
using System.Collections.Generic;

namespace BepInEx.Logging
{
    [Flags]
    public enum LogLevel
    {
        None = 0,
        Fatal = 1,
        Error = 2,
        Warning = 4,
        Message = 8,
        Info = 16,
        Debug = 32,
        All = Fatal | Error | Warning | Message | Info | Debug
    }

    public static class LogLevelExtensions
    {
        public static LogLevel GetHighestLevel(this LogLevel levels)
        {
            for (var level = LogLevel.Fatal; level <= LogLevel.Debug; level = (LogLevel)((int)level << 1))
                if ((levels & level) != 0)
                    return level;
            return LogLevel.None;
        }

        public static ConsoleColor GetConsoleColor(this LogLevel level) => level.GetHighestLevel() switch
        {
            LogLevel.Fatal => ConsoleColor.Red,
            LogLevel.Error => ConsoleColor.DarkRed,
            LogLevel.Warning => ConsoleColor.Yellow,
            LogLevel.Message => ConsoleColor.White,
            LogLevel.Debug => ConsoleColor.DarkGray,
            _ => ConsoleColor.Gray,
        };
    }

    public interface ILogSource : IDisposable
    {
        string SourceName { get; }
        event EventHandler<LogEventArgs> LogEvent;
    }

    public interface ILogListener : IDisposable
    {
        void LogEvent(object sender, LogEventArgs eventArgs);
    }

    public class LogEventArgs : EventArgs
    {
        public object Data { get; protected set; }
        public LogLevel Level { get; protected set; }
        public ILogSource Source { get; protected set; }

        public LogEventArgs(object data, LogLevel level, ILogSource source)
        {
            Data = data;
            Level = level;
            Source = source;
        }

        public override string ToString() => $"[{Level,-7}:{Source.SourceName,10}] {Data}";

        public string ToStringLine() => ToString() + Environment.NewLine;
    }

    public class ManualLogSource : ILogSource
    {
        public string SourceName { get; }

        public event EventHandler<LogEventArgs> LogEvent;

        public ManualLogSource(string sourceName) => SourceName = sourceName;

        public void Log(LogLevel level, object data) => LogEvent?.Invoke(this, new LogEventArgs(data, level, this));
        public void LogFatal(object data) => Log(LogLevel.Fatal, data);
        public void LogError(object data) => Log(LogLevel.Error, data);
        public void LogWarning(object data) => Log(LogLevel.Warning, data);
        public void LogMessage(object data) => Log(LogLevel.Message, data);
        public void LogInfo(object data) => Log(LogLevel.Info, data);
        public void LogDebug(object data) => Log(LogLevel.Debug, data);

        public void Dispose() { }
    }

    public static class Logger
    {
        // Copy-on-write, so a log call on another thread never sees a list mid-change.
        class Collection<T> : ICollection<T> where T : class
        {
            protected readonly object Lock = new object();
            protected List<T> Items = new List<T>();

            public int Count => Items.Count;
            public bool IsReadOnly => false;
            public IEnumerator<T> GetEnumerator() => Items.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => Items.GetEnumerator();
            public bool Contains(T item) => Items.Contains(item);
            public void CopyTo(T[] array, int arrayIndex) => Items.CopyTo(array, arrayIndex);

            public virtual void Add(T item)
            {
                if (item == null)
                    throw new ArgumentNullException(nameof(item));
                lock (Lock)
                    Items = new List<T>(Items) { item };
            }

            public virtual void Clear()
            {
                lock (Lock)
                    Items = new List<T>();
            }

            public virtual bool Remove(T item)
            {
                if (item == null)
                    return false;
                lock (Lock)
                {
                    var list = new List<T>(Items);
                    var removed = list.Remove(item);
                    Items = list;
                    return removed;
                }
            }

            internal List<T> Snapshot => Items;
        }

        sealed class SourceCollection : Collection<ILogSource>
        {
            public override void Add(ILogSource item)
            {
                base.Add(item);
                item.LogEvent += InternalLogEvent;
            }

            public override void Clear()
            {
                lock (Lock)
                    foreach (var source in Items)
                        source.LogEvent -= InternalLogEvent;
                base.Clear();
            }

            public override bool Remove(ILogSource item)
            {
                if (!base.Remove(item))
                    return false;
                item.LogEvent -= InternalLogEvent;
                return true;
            }
        }

        static readonly Collection<ILogListener> listeners = new Collection<ILogListener>();

        public static ICollection<ILogListener> Listeners => listeners;
        public static ICollection<ILogSource> Sources { get; } = new SourceCollection();

        static readonly ManualLogSource InternalLogSource = CreateLogSource("BepInEx");

        internal static void InternalLogEvent(object sender, LogEventArgs eventArgs)
        {
            foreach (var listener in listeners.Snapshot)
                listener.LogEvent(sender, eventArgs);
        }

        public static ManualLogSource CreateLogSource(string sourceName)
        {
            var source = new ManualLogSource(sourceName);
            Sources.Add(source);
            return source;
        }

        internal static void Log(LogLevel level, object data) => InternalLogSource.Log(level, data);
        internal static void LogFatal(object data) => Log(LogLevel.Fatal, data);
        internal static void LogError(object data) => Log(LogLevel.Error, data);
        internal static void LogWarning(object data) => Log(LogLevel.Warning, data);
        internal static void LogMessage(object data) => Log(LogLevel.Message, data);
        internal static void LogInfo(object data) => Log(LogLevel.Info, data);
        internal static void LogDebug(object data) => Log(LogLevel.Debug, data);
    }

    // Sends what BepInEx's console shows by default (everything but Debug) to the NeoUMM log.
    internal sealed class NeoUmmLogListener : ILogListener
    {
        readonly Func<Action<int, string, string>> getSink;

        public NeoUmmLogListener(Func<Action<int, string, string>> getSink) => this.getSink = getSink;

        public void LogEvent(object sender, LogEventArgs e)
        {
            if ((e.Level & (LogLevel.Fatal | LogLevel.Error | LogLevel.Warning | LogLevel.Message | LogLevel.Info)) == 0)
                return;
            var kind = (e.Level & (LogLevel.Fatal | LogLevel.Error)) != 0 ? 2 : (e.Level & LogLevel.Warning) != 0 ? 1 : 0;
            getSink()?.Invoke(kind, e.Source?.SourceName, e.Data?.ToString() ?? "null");
        }

        public void Dispose() { }
    }
}
