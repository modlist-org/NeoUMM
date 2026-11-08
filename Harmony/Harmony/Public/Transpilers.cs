using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace HarmonyLib
{
	/// <summary>A collection of commonly used transpilers</summary>
	/// 
	public static class Transpilers
	{
		/// <summary>A transpiler that replaces all occurrences of a given method with another one using the same signature</summary>
		/// <param name="instructions">The enumeration of <see cref="CodeInstruction"/> to act on</param>
		/// <param name="from">Method or constructor to search for</param>
		/// <param name="to">Method or constructor to replace with</param>
		/// <returns>Modified enumeration of <see cref="CodeInstruction"/></returns>
		///
		public static IEnumerable<CodeInstruction> MethodReplacer(this IEnumerable<CodeInstruction> instructions, MethodBase from, MethodBase to)
		{
			if (from is null)
				throw new ArgumentException("Unexpected null argument", nameof(from));
			if (to is null)
				throw new ArgumentException("Unexpected null argument", nameof(to));

			foreach (var instruction in instructions)
			{
				var method = instruction.operand as MethodBase;
				if (method == from)
				{
					instruction.opcode = to.IsConstructor ? OpCodes.Newobj : OpCodes.Call;
					instruction.operand = to;
				}
				yield return instruction;
			}
		}

		/// <summary>A transpiler that alters instructions that match a predicate by calling an action</summary>
		/// <param name="instructions">The enumeration of <see cref="CodeInstruction"/> to act on</param>
		/// <param name="predicate">A predicate selecting the instructions to change</param>
		/// <param name="action">An action to apply to matching instructions</param>
		/// <returns>Modified enumeration of <see cref="CodeInstruction"/></returns>
		///
		public static IEnumerable<CodeInstruction> Manipulator(this IEnumerable<CodeInstruction> instructions, Func<CodeInstruction, bool> predicate, Action<CodeInstruction> action)
		{
			if (predicate is null)
				throw new ArgumentNullException(nameof(predicate));
			if (action is null)
				throw new ArgumentNullException(nameof(action));

			return instructions.Select(instruction =>
			{
				if (predicate(instruction))
					action(instruction);
				return instruction;
			}).AsEnumerable();
		}

		/// <summary>A transpiler that logs a text at the beginning of the method</summary>
		/// <param name="instructions">The instructions to act on</param>
		/// <param name="text">The log text</param>
		/// <returns>Modified enumeration of <see cref="CodeInstruction"/></returns>
		///
		public static IEnumerable<CodeInstruction> DebugLogger(this IEnumerable<CodeInstruction> instructions, string text)
		{
			yield return new CodeInstruction(OpCodes.Ldstr, text);
			yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FileLog), nameof(FileLog.Debug)));
			foreach (var instruction in instructions) yield return instruction;
		}

		// Delegates called by EmitDelegate stubs. Replaced, never mutated, so running game code reads it without a lock.
		static Delegate[] emittedDelegates = [];
		static readonly object emittedDelegatesLock = new();

		/// <summary>An instruction that calls a delegate, closures included (HarmonyX)</summary>
		/// <typeparam name="T">The delegate type</typeparam>
		/// <param name="action">The delegate; it takes what is on the stack and leaves its result</param>
		/// <returns>A call instruction</returns>
		///
		public static CodeInstruction EmitDelegate<T>(T action) where T : Delegate
		{
			if (action.Method.IsStatic && action.Target is null)
				return new CodeInstruction(OpCodes.Call, action.Method);

			int index;
			lock (emittedDelegatesLock)
			{
				index = emittedDelegates.Length;
				var delegates = new Delegate[index + 1];
				Array.Copy(emittedDelegates, delegates, index);
				delegates[index] = action;
				emittedDelegates = delegates;
			}

			var invoke = typeof(T).GetMethod("Invoke");
			var parameters = invoke.GetParameters().Select(p => p.ParameterType).ToArray();
			var stub = new DynamicMethod(action.Method.Name, invoke.ReturnType, parameters, typeof(Transpilers), true);
			var il = stub.GetILGenerator();
			il.Emit(OpCodes.Ldsfld, AccessTools.Field(typeof(Transpilers), nameof(emittedDelegates)));
			il.Emit(OpCodes.Ldc_I4, index);
			il.Emit(OpCodes.Ldelem_Ref);
			il.Emit(OpCodes.Castclass, typeof(T));
			for (var i = 0; i < parameters.Length; i++)
				il.Emit(OpCodes.Ldarg, (short)i);
			il.Emit(OpCodes.Callvirt, invoke);
			il.Emit(OpCodes.Ret);
			return new CodeInstruction(OpCodes.Call, stub);
		}
	}
}
