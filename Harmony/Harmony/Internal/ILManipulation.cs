using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace HarmonyLib
{
	/// HarmonyX IL manipulators: patch methods that edit the original's code as a Mono.Cecil body through MonoMod's ILContext.
	/// They are kept with the transpilers, since UpdateWrapper and JALib pass only those down to MethodCopier, and are told
	/// apart by returning void. 0Harmony.ILManipulators.dll runs them: it is built against the public MonoMod.Utils and
	/// Mono.Cecil that HarmonyX mods compile against, while this assembly carries its own internal copies.
	///
	internal static class ILManipulation
	{
		internal static bool Is(MethodInfo method) => method.ReturnType == typeof(void);

		internal delegate List<CodeInstruction> Runner(MethodBase original, ILGenerator generator, LocalBuilder[] variables, List<CodeInstruction> codes, List<MethodInfo> manipulators);

		static Runner apply;

		internal static List<CodeInstruction> Apply(MethodBase original, ILGenerator generator, LocalBuilder[] variables, List<CodeInstruction> codes, List<MethodInfo> manipulators)
		{
			apply ??= (Runner)Delegate.CreateDelegate(typeof(Runner),
				Assembly.Load("0Harmony.ILManipulators").GetType("HarmonyLib.ILManipulatorRunner", true).GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic));
			return apply(original, generator, variables, codes, manipulators);
		}
	}
}
