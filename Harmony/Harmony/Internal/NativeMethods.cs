using MonoMod.Core.Platforms;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace HarmonyLib
{
	/// Patching of methods the runtime implements itself (InternalCall), which have no IL to copy.
	/// The copied "original" calls the method's code through <see cref="entries"/>: the method's own entry point
	/// until it is detoured, then the detour's trampoline, which runs the original code.
	///
	internal static class NativeMethods
	{
		sealed class Entry(SimpleNativeDetour simple, IDisposable altHandle, IDisposable origPin, IDisposable targetPin)
		{
			internal readonly SimpleNativeDetour simple = simple;
			internal readonly IDisposable altHandle = altHandle;
			internal readonly IDisposable origPin = origPin;
			internal IDisposable targetPin = targetPin;
		}

		internal static IntPtr[] entries = new IntPtr[8];
		static readonly Dictionary<MethodBase, int> slots = [];
		static readonly Dictionary<MethodBase, Entry> detours = [];
		// Superseded trampolines and method pins are kept alive so concurrent callers never hit unmapped or unpinned code.
		static readonly List<IDisposable> retired = [];

		internal static bool IsNative(MethodBase method) => method is MethodInfo && (method.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) != 0;

		static IntPtr EntryPoint(MethodBase method)
		{
			if (method.ContainsGenericParameters)
				throw new ArgumentException($"Cannot compile open generic native method {method.FullDescription()}", nameof(method));
			return PlatformTriple.Current.Runtime.GetMethodHandle(method).GetFunctionPointer();
		}

		internal static int Slot(MethodBase method)
		{
			var key = PlatformTriple.Current.GetIdentifiable(method);
			lock (slots)
			{
				if (slots.TryGetValue(key, out var slot))
					return slot;
				slot = slots.Count;
				if (slot == entries.Length)
				{
					var grown = new IntPtr[entries.Length * 2];
					Array.Copy(entries, grown, entries.Length);
					// Release copied entries before publishing the grown array on weak memory models (ARM64).
					Thread.MemoryBarrier();
					entries = grown;
				}
				entries[slot] = EntryPoint(key);
				Thread.MemoryBarrier();
				slots[key] = slot;
				return slot;
			}
		}

		static bool CanRetargetInPlace(ArchitectureKind arch, SimpleNativeDetour detour, IntPtr to)
		{
			if (arch == ArchitectureKind.Arm64)
				return true;
			if (arch is ArchitectureKind.x86 or ArchitectureKind.x86_64)
			{
				// 6-byte Abs32/Rel32Ind64 and 14-byte Abs64 retarget without growing; 5-byte Rel32 stays 5 bytes while |delta| <= int.MaxValue.
				if (detour.DetourBackup.Length != 5)
					return true;
				var delta = (long)to - ((long)detour.Source + 5);
				return delta is > int.MinValue and <= int.MaxValue;
			}
			return false;
		}

		internal static void Detour(MethodBase original, MethodBase replacement)
		{
			var triple = PlatformTriple.Current;
			original = triple.GetIdentifiable(original);
			lock (slots)
			{
				if (!triple.SupportedFeatures.Has(ArchitectureFeature.CreateAltEntryPoint))
					throw new NotSupportedException($"Cannot call the original of native method {original.FullDescription()} on this platform");

				var slot = Slot(original);
				var argMap = original.IsStatic || !replacement.IsStatic ? AbiArgumentMap.Identity : AbiArgumentMap.InstanceToStatic;
				var target = triple.GetRealDetourTarget(original, replacement, argMap);
				var targetPin = triple.PinMethodIfNeeded(target);
				try
				{
					triple.Compile(target);
					var to = triple.Runtime.GetMethodHandle(target).GetFunctionPointer();

					if (detours.TryGetValue(original, out var old))
					{
						if (CanRetargetInPlace(triple.Architecture.Target, old.simple, to))
						{
							// Keep the existing trampoline and slot entry untouched while redirecting the hook.
							old.simple.ChangeTarget(to);
							if (old.targetPin is not null)
								retired.Add(old.targetPin);
							old.targetPin = targetPin;
							return;
						}

						// Undo the old jump first while its trampoline stays live so concurrent callers never recurse.
						old.simple.Dispose();
						if (old.altHandle is not null)
							retired.Add(old.altHandle);
						if (old.targetPin is not null)
							retired.Add(old.targetPin);
						old.origPin?.Dispose();
						_ = detours.Remove(original);
					}

					_ = triple.TryDisableInlining(original);
					var origPin = triple.PinMethodIfNeeded(original);
					try
					{
						triple.Compile(original);
						var from = triple.GetNativeMethodBody(original);
						// Publishes entries[slot] = altEntry via Volatile.Write before patching `from`.
						var detour = triple.CreateNativeDetour(from, to, ref entries[slot]);
						if (!detour.HasAltEntry)
						{
							detour.Simple.Dispose();
							detour.AltHandle?.Dispose();
							entries[slot] = from;
							Thread.MemoryBarrier();
							throw new NotSupportedException($"Cannot call the original of native method {original.FullDescription()} on this platform");
						}
						detours[original] = new Entry(detour.Simple, detour.AltHandle, origPin, targetPin);
					}
					catch
					{
						origPin?.Dispose();
						throw;
					}
				}
				catch
				{
					targetPin?.Dispose();
					throw;
				}
			}
		}
	}
}
