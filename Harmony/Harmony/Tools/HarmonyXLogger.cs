using System;

namespace HarmonyLib.Tools
{
	/// <summary>HarmonyX's log: messages go to <see cref="MessageReceived"/>, filtered by <see cref="ChannelFilter"/></summary>
	///
	public static class Logger
	{
		/// <summary>A logged message</summary>
		///
		public class LogEventArgs : EventArgs
		{
			/// <summary>The channel</summary>
			///
			public LogChannel LogChannel { get; internal set; }

			/// <summary>The message</summary>
			///
			public string Message { get; internal set; }
		}

		/// <summary>Log channels</summary>
		///
		[Flags]
		public enum LogChannel
		{
			/// <summary>No channel</summary>
			None = 0,
			/// <summary>Information</summary>
			Info = 2,
			/// <summary>Generated IL</summary>
			IL = 4,
			/// <summary>Warnings</summary>
			Warn = 8,
			/// <summary>Errors</summary>
			Error = 0x10,
			/// <summary>Debug messages</summary>
			Debug = 0x20,
			/// <summary>All channels</summary>
			All = Info | IL | Warn | Error | Debug
		}

		/// <summary>The channels that are passed on</summary>
		///
		public static LogChannel ChannelFilter { get; set; } = LogChannel.Warn | LogChannel.Error;

		/// <summary>Receives the messages</summary>
		///
		public static event EventHandler<LogEventArgs> MessageReceived;

		internal static bool IsEnabledFor(LogChannel channel) => (channel & ChannelFilter) != 0;

		internal static void Log(LogChannel channel, Func<string> message, bool forcePropagation = false)
		{
			if (forcePropagation || IsEnabledFor(channel))
				LogText(channel, message(), true);
		}

		internal static void LogText(LogChannel channel, string message, bool forcePropagation = false)
		{
			if (!forcePropagation && !IsEnabledFor(channel))
				return;
			var handler = MessageReceived;
			if (handler is null)
			{
				// Nobody listens (no loader hooked it up); errors still must not vanish.
				if (channel == LogChannel.Error)
					Console.Error.WriteLine("[Harmony] " + message);
				return;
			}
			handler(null, new LogEventArgs { LogChannel = channel, Message = message });
		}
	}
}
