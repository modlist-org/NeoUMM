using System;
using System.Linq;
using System.Text.RegularExpressions;
using MelonLoader.Logging;

namespace MelonLoader
{
    public class MelonLogger
    {
        public static readonly ColorARGB DefaultMelonColor = ColorARGB.Cyan;
        public static readonly ColorARGB DefaultTextColor = ColorARGB.LightGray;

        public static event Action<ConsoleColor, ConsoleColor, string, string> MsgCallbackHandler;
        public static event Action<ColorARGB, ColorARGB, string, string> MsgDrawingCallbackHandler;
        public static event Action<string, string> WarningCallbackHandler;
        public static event Action<string, string> ErrorCallbackHandler;

        public class Instance
        {
            readonly string Name;
            readonly ColorARGB Color;

            public Instance(string name) : this(name, DefaultMelonColor) { }
            public Instance(string name, ConsoleColor color) : this(name, ColorARGB.FromConsoleColor(color)) { }
            public Instance(string name, ColorARGB color)
            {
                Name = name;
                Color = color;
            }

            public void Msg(object obj) => SendMsg(Color, DefaultTextColor, Name, obj?.ToString());
            public void Msg(string txt) => SendMsg(Color, DefaultTextColor, Name, txt);
            public void Msg(string txt, params object[] args) => SendMsg(Color, DefaultTextColor, Name, string.Format(txt, args));
            public void Msg(ConsoleColor txt_color, object obj) => SendMsg(Color, ColorARGB.FromConsoleColor(txt_color), Name, obj?.ToString());
            public void Msg(ConsoleColor txt_color, string txt) => SendMsg(Color, ColorARGB.FromConsoleColor(txt_color), Name, txt);
            public void Msg(ConsoleColor txt_color, string txt, params object[] args) => SendMsg(Color, ColorARGB.FromConsoleColor(txt_color), Name, string.Format(txt, args));
            public void Msg(ColorARGB txt_color, object obj) => SendMsg(Color, txt_color, Name, obj?.ToString());
            public void Msg(ColorARGB txt_color, string txt) => SendMsg(Color, txt_color, Name, txt);
            public void Msg(ColorARGB txt_color, string txt, params object[] args) => SendMsg(Color, txt_color, Name, string.Format(txt, args));

            public void MsgPastel(object obj) => Msg(StripAnsi(obj?.ToString()));
            public void MsgPastel(string txt) => Msg(StripAnsi(txt));
            public void MsgPastel(string txt, params object[] args) => Msg(StripAnsi(string.Format(txt, args)));
            public void MsgPastel(ConsoleColor txt_color, object obj) => Msg(txt_color, StripAnsi(obj?.ToString()));
            public void MsgPastel(ConsoleColor txt_color, string txt) => Msg(txt_color, StripAnsi(txt));
            public void MsgPastel(ConsoleColor txt_color, string txt, params object[] args) => Msg(txt_color, StripAnsi(string.Format(txt, args)));
            public void MsgPastel(ColorARGB txt_color, object obj) => Msg(txt_color, StripAnsi(obj?.ToString()));
            public void MsgPastel(ColorARGB txt_color, string txt) => Msg(txt_color, StripAnsi(txt));
            public void MsgPastel(ColorARGB txt_color, string txt, params object[] args) => Msg(txt_color, StripAnsi(string.Format(txt, args)));

            public void Warning(object obj) => SendWarning(Name, obj?.ToString());
            public void Warning(string txt) => SendWarning(Name, txt);
            public void Warning(string txt, params object[] args) => SendWarning(Name, string.Format(txt, args));

            public void Error(object obj) => SendError(Name, obj?.ToString());
            public void Error(string txt) => SendError(Name, txt);
            public void Error(string txt, params object[] args) => SendError(Name, string.Format(txt, args));
            public void Error(string txt, Exception ex) => SendError(Name, $"{txt}\n{ex}");

            public void WriteSpacer() => Host.Log(0, null, "");
            public void WriteLine(int length = 30) => Msg(new string('-', length));
            public void WriteLine(ColorARGB color, int length = 30) => Msg(color, new string('-', length));
            public void BigError(string txt) => MelonLogger.BigError(Name, txt);
        }

        // Static calls name the melon whose code called them, as MelonLoader does.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void SendMsg(ColorARGB sectionColor, ColorARGB textColor, string section, string txt)
        {
            txt ??= "null";
            if (section == null)
            {
                var melon = MelonUtils.GetMelonFromStackTraceFast(2);
                if (melon?.Info != null)
                {
                    section = melon.Info.Name;
                    sectionColor = melon.ConsoleColor;
                }
            }
            Host.Log(0, section, txt);
            MsgCallbackHandler?.Invoke(sectionColor.ToConsoleColor(), textColor.ToConsoleColor(), section, txt);
            MsgDrawingCallbackHandler?.Invoke(sectionColor, textColor, section, txt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void SendWarning(string section, string txt)
        {
            txt ??= "null";
            section ??= MelonUtils.GetMelonFromStackTraceFast(2)?.Info?.Name;
            Host.Log(1, section, txt);
            WarningCallbackHandler?.Invoke(section, txt);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void SendError(string section, string txt)
        {
            txt ??= "null";
            section ??= MelonUtils.GetMelonFromStackTraceFast(2)?.Info?.Name;
            Host.Log(2, section, txt);
            ErrorCallbackHandler?.Invoke(section, txt);
        }

        static string StripAnsi(string txt) => txt == null ? null : Regex.Replace(txt, "\\x1B\\[(.*?)m", "");

        public static void Msg(object obj) => SendMsg(DefaultMelonColor, DefaultTextColor, null, obj?.ToString());
        public static void Msg(string txt) => SendMsg(DefaultMelonColor, DefaultTextColor, null, txt);
        public static void Msg(string txt, params object[] args) => SendMsg(DefaultMelonColor, DefaultTextColor, null, string.Format(txt, args));
        public static void Msg(ConsoleColor txt_color, object obj) => SendMsg(DefaultMelonColor, ColorARGB.FromConsoleColor(txt_color), null, obj?.ToString());
        public static void Msg(ConsoleColor txt_color, string txt) => SendMsg(DefaultMelonColor, ColorARGB.FromConsoleColor(txt_color), null, txt);
        public static void Msg(ConsoleColor txt_color, string txt, params object[] args) => SendMsg(DefaultMelonColor, ColorARGB.FromConsoleColor(txt_color), null, string.Format(txt, args));
        public static void MsgDirect(ColorARGB txt_color, string txt) => SendMsg(DefaultMelonColor, txt_color, null, txt);
        public static void Msg(ColorARGB txt_color, object obj) => SendMsg(DefaultMelonColor, txt_color, null, obj?.ToString());
        public static void Msg(ColorARGB txt_color, string txt) => SendMsg(DefaultMelonColor, txt_color, null, txt);
        public static void Msg(ColorARGB txt_color, string txt, params object[] args) => SendMsg(DefaultMelonColor, txt_color, null, string.Format(txt, args));

        public static void MsgPastel(object obj) => Msg(StripAnsi(obj?.ToString()));
        public static void MsgPastel(string txt) => Msg(StripAnsi(txt));
        public static void MsgPastel(string txt, params object[] args) => Msg(StripAnsi(string.Format(txt, args)));
        public static void MsgPastel(ConsoleColor txt_color, object obj) => Msg(txt_color, StripAnsi(obj?.ToString()));
        public static void MsgPastel(ConsoleColor txt_color, string txt) => Msg(txt_color, StripAnsi(txt));
        public static void MsgPastel(ConsoleColor txt_color, string txt, params object[] args) => Msg(txt_color, StripAnsi(string.Format(txt, args)));
        public static void MsgPastelDirect(ColorARGB txt_color, string txt) => MsgDirect(txt_color, StripAnsi(txt));
        public static void MsgPastel(ColorARGB txt_color, object obj) => Msg(txt_color, StripAnsi(obj?.ToString()));
        public static void MsgPastel(ColorARGB txt_color, string txt) => Msg(txt_color, StripAnsi(txt));
        public static void MsgPastel(ColorARGB txt_color, string txt, params object[] args) => Msg(txt_color, StripAnsi(string.Format(txt, args)));

        public static void Warning(object obj) => SendWarning(null, obj?.ToString());
        public static void Warning(string txt) => SendWarning(null, txt);
        public static void Warning(string txt, params object[] args) => SendWarning(null, string.Format(txt, args));

        public static void Error(object obj) => SendError(null, obj?.ToString());
        public static void Error(string txt) => SendError(null, txt);
        public static void Error(string txt, params object[] args) => SendError(null, string.Format(txt, args));
        public static void Error(string txt, Exception ex) => SendError(null, $"{txt}\n{ex}");

        public static void WriteLine(int length = 30) => Msg(new string('-', length));
        public static void WriteLine(ColorARGB color, int length = 30) => Msg(color, new string('-', length));

        public static void BigError(string namesection, string txt)
        {
            ErrorCallbackHandler?.Invoke(namesection, txt ?? "null");
            var bar = new string('=', 50);
            Host.Log(2, namesection, string.Join("\n", new[] { bar }.Concat((txt ?? "null").Split('\n')).Concat(new[] { bar }).ToArray()));
        }

        // Pre-0.3 names, still called by old mods.
        public static void Log(string txt) => Msg(txt);
        public static void Log(string txt, params object[] args) => Msg(txt, args);
        public static void Log(object obj) => Msg(obj);
        public static void Log(ConsoleColor color, string txt) => Msg(color, txt);
        public static void Log(ConsoleColor color, string txt, params object[] args) => Msg(color, txt, args);
        public static void Log(ConsoleColor color, object obj) => Msg(color, obj);
        public static void LogWarning(string txt) => Warning(txt);
        public static void LogWarning(string txt, params object[] args) => Warning(txt, args);
        public static void LogError(string txt) => Error(txt);
        public static void LogError(string txt, params object[] args) => Error(txt, args);
    }

    public static class MelonDebug
    {
        public static event Action<ConsoleColor, string> MsgCallbackHandler;
        public static event Action<string> ErrorCallbackHandler;

        // MelonLoader turns debug mode on with this launch option.
        static readonly bool enabled = Environment.GetCommandLineArgs().Contains("--melonloader.debug");

        public static bool IsEnabled() => enabled;

        public static void Msg(object obj) => Msg(obj?.ToString());
        public static void Msg(string txt, params object[] args) => Msg(string.Format(txt, args));

        public static void Msg(string txt)
        {
            if (!enabled)
                return;
            Host.Log(0, "DEBUG", txt);
            MsgCallbackHandler?.Invoke(MelonLogger.DefaultTextColor.ToConsoleColor(), txt);
        }

        public static void Error(string txt)
        {
            if (!enabled)
                return;
            Host.Log(2, "DEBUG", txt);
            ErrorCallbackHandler?.Invoke(txt);
        }
    }
}
