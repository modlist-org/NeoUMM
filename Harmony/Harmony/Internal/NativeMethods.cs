using MonoMod.Core;
using MonoMod.Core.Platforms;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace HarmonyLib
{
	/// Patching of methods the runtime implements itself (InternalCall), which have no IL to copy.
	/// The copied "original" calls the method's code through <see cref="entries"/>: the method's own entry point
	/// until it is detoured, then the detour's trampoline, which runs the original code.
	///
	internal static class NativeMethods
	{
		internal static IntPtr[] entries = new IntPtr[8];
		static readonly Dictionary<MethodBase, int> slots = [];
		static readonly Dictionary<MethodBase, (ICoreNativeDetour detour, IDisposable[] pins)> detours = [];

		internal static bool IsNative(MethodBase method) => (method.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) != 0;

		static IntPtr EntryPoint(MethodBase method) => PlatformTriple.Current.Runtime.GetMethodHandle(method).GetFunctionPointer();

		internal static int Slot(MethodBase method)
		{
			lock (slots)
			{
				if (slots.TryGetValue(method, out var slot))
					return slot;
				slot = slots.Count;
				if (slot == entries.Length)
				{
					var grown = new IntPtr[entries.Length * 2];
					Array.Copy(entries, grown, entries.Length);
					entries = grown;
				}
				entries[slot] = EntryPoint(method);
				slots[method] = slot;
				return slot;
			}
		}

		internal static void Detour(MethodBase original, MethodBase replacement)
		{
			lock (slots)
			{
				var slot = Slot(original);
				if (detours.TryGetValue(original, out var old))
				{
					// Point the slot away from the trampoline before disposing frees it.
					entries[slot] = EntryPoint(original);
					old.detour.Dispose();
					foreach (var p in old.pins) p?.Dispose();
					_ = detours.Remove(original);
				}

				// Same preparation as MonoMod's managed detours.
				var triple = PlatformTriple.Current;
				var target = triple.GetRealDetourTarget(original, replacement);
				IDisposable[] pins = [triple.PinMethodIfNeeded(original), triple.PinMethodIfNeeded(target)];
				triple.Compile(original);
				var from = triple.GetNativeMethodBody(original);
				triple.Compile(target);
				var to = triple.Runtime.GetMethodHandle(target).GetFunctionPointer();

				var detour = DetourFactory.Current.CreateNativeDetour(from, to);
				if (detour.HasOrigEntrypoint is false)
				{
					detour.Dispose();
					foreach (var p in pins) p?.Dispose();
					throw new NotSupportedException($"Cannot call the original of native method {original.FullDescription()} on this platform");
				}
				entries[slot] = detour.OrigEntrypoint;
				detours[original] = (detour, pins);
			}
		}
	}
}
