using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SRE = System.Reflection.Emit;

namespace HarmonyLib
{
	/// Runs HarmonyX IL manipulators for 0Harmony (see ILManipulation there). Converts the transpiled code to a Mono.Cecil
	/// body, lets the manipulators edit it through ILContext as HarmonyX does, and converts it back.
	///
	static class ILManipulatorRunner
	{
		static readonly Dictionary<short, SRE.OpCode> sreOpCodes = [];
		static readonly Dictionary<short, OpCode> cecilOpCodes = [];

		static ILManipulatorRunner()
		{
			foreach (var field in typeof(SRE.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
			{
				var opcode = (SRE.OpCode)field.GetValue(null);
				sreOpCodes[opcode.Value] = opcode;
			}
			foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
			{
				var opcode = (OpCode)field.GetValue(null);
				cecilOpCodes[opcode.Value] = opcode;
			}
		}

		static int? Index(object operand) => operand is byte or sbyte or short or ushort or int ? Convert.ToInt32(operand) : null;

		static List<CodeInstruction> Apply(MethodBase original, SRE.ILGenerator generator, SRE.LocalBuilder[] variables, List<CodeInstruction> codes, List<MethodInfo> manipulators)
		{
			variables ??= [];
			using var module = ModuleDefinition.CreateModule("HarmonyILManipulators", new ModuleParameters { Kind = ModuleKind.Dll, ReflectionImporterProvider = MMReflectionImporter.Provider });

			// What each imported reference came from, so unchanged operands convert back to the very same objects.
			var reflection = new Dictionary<MemberReference, object>();
			TypeReference ImportType(Type type)
			{
				var reference = module.ImportReference(type);
				reflection[reference] = type;
				return reference;
			}
			object Import(object operand)
			{
				try
				{
					MemberReference reference = operand switch
					{
						Type type => module.ImportReference(type),
						MethodBase method => module.ImportReference(method),
						FieldInfo field => module.ImportReference(field),
						_ => null,
					};
					if (reference is null)
						return operand;
					reflection[reference] = operand;
					return reference;
				}
				catch (Exception)
				{
					// Left as is (e.g. a dynamic method Cecil can't import); it converts back unchanged.
					return operand;
				}
			}
			object Reflect(MemberReference reference) => reflection.TryGetValue(reference, out var member) ? member : reference.ResolveReflection();

			// Static with "this" as the first parameter, like MonoMod's DynamicMethodDefinition that HarmonyX manipulates,
			// so parameter indices are IL argument indices.
			var holder = new TypeDefinition("", "HarmonyILManipulators", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, module.TypeSystem.Object);
			module.Types.Add(holder);
			var method = new MethodDefinition(original.Name, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static | Mono.Cecil.MethodAttributes.HideBySig, ImportType((original as MethodInfo)?.ReturnType ?? typeof(void)));
			holder.Methods.Add(method);
			if (original.IsStatic is false)
			{
				var self = original.DeclaringType;
				method.Parameters.Add(new ParameterDefinition("this", Mono.Cecil.ParameterAttributes.None, ImportType(self.IsValueType ? self.MakeByRefType() : self)));
			}
			foreach (var parameter in original.GetParameters())
				method.Parameters.Add(new ParameterDefinition(parameter.Name, (Mono.Cecil.ParameterAttributes)parameter.Attributes, ImportType(parameter.ParameterType)));
			var body = method.Body;

			var locals = new Dictionary<SRE.LocalBuilder, VariableDefinition>();
			VariableDefinition Local(SRE.LocalBuilder local)
			{
				if (locals.TryGetValue(local, out var variable) is false)
				{
					var type = ImportType(local.LocalType);
					variable = new VariableDefinition(local.IsPinned ? new PinnedType(type) : type);
					body.Variables.Add(variable);
					locals[local] = variable;
				}
				return variable;
			}
			foreach (var variable in variables)
				_ = Local(variable);

			// Code
			var instructions = codes.Select(_ => Instruction.Create(OpCodes.Nop)).ToList();
			var targets = new Dictionary<SRE.Label, Instruction>();
			for (var i = 0; i < codes.Count; i++)
				foreach (var label in codes[i].labels ?? [])
					targets[label] = instructions[i];
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				var instruction = instructions[i];
				instruction.OpCode = cecilOpCodes[code.opcode.Value];
				var operandType = instruction.OpCode.OperandType;
				instruction.Operand = code.operand switch
				{
					SRE.Label label when targets.TryGetValue(label, out var target) => target,
					SRE.Label[] labels when labels.All(targets.ContainsKey) => labels.Select(label => targets[label]).ToArray(),
					SRE.LocalBuilder local => Local(local),
					_ when operandType is OperandType.InlineArg or OperandType.ShortInlineArg && Index(code.operand) is int arg && arg < method.Parameters.Count => method.Parameters[arg],
					_ when operandType is OperandType.InlineVar or OperandType.ShortInlineVar && Index(code.operand) is int local && local < variables.Length => Local(variables[local]),
					_ => Import(code.operand),
				};
				body.Instructions.Add(instruction);
			}

			// Exception blocks, which Harmony marks on the instructions where they begin and end
			var open = new Stack<List<ExceptionHandler>>();
			var tryStarts = new Stack<Instruction>();
			for (var i = 0; i < codes.Count; i++)
			{
				var instruction = instructions[i];
				static bool PendingFilter(ExceptionHandler handler) => handler is { HandlerType: ExceptionHandlerType.Filter, HandlerStart: null };
				// Harmony marks only where a filter starts; its handler starts after the endfilter.
				if (i > 0 && codes[i - 1].opcode == SRE.OpCodes.Endfilter && open.Count > 0 && open.Peek().LastOrDefault() is { } filter && PendingFilter(filter))
					filter.HandlerStart = instruction;
				foreach (var block in codes[i].blocks ?? [])
				{
					if (block.blockType == ExceptionBlockType.BeginExceptionBlock)
					{
						open.Push([]);
						tryStarts.Push(instruction);
						continue;
					}
					if (block.blockType == ExceptionBlockType.EndExceptionBlock || open.Count == 0)
						continue;
					var handlers = open.Peek();
					var last = handlers.LastOrDefault();
					// ILGenerator style: BeginCatchBlock ends a filter and starts its handler.
					if (block.blockType == ExceptionBlockType.BeginCatchBlock && last is not null && PendingFilter(last))
					{
						last.HandlerStart = instruction;
						continue;
					}
					if (last is not null)
						last.HandlerEnd = instruction;
					var kind = block.blockType switch
					{
						ExceptionBlockType.BeginCatchBlock => ExceptionHandlerType.Catch,
						ExceptionBlockType.BeginExceptFilterBlock => ExceptionHandlerType.Filter,
						ExceptionBlockType.BeginFinallyBlock => ExceptionHandlerType.Finally,
						_ => ExceptionHandlerType.Fault,
					};
					handlers.Add(new ExceptionHandler(kind)
					{
						TryStart = tryStarts.Peek(),
						TryEnd = handlers.Count > 0 ? handlers[0].TryEnd : instruction,
						FilterStart = kind == ExceptionHandlerType.Filter ? instruction : null,
						HandlerStart = kind == ExceptionHandlerType.Filter ? null : instruction,
						CatchType = kind == ExceptionHandlerType.Catch ? ImportType(block.catchType ?? typeof(object)) : null,
					});
				}
				foreach (var block in codes[i].blocks ?? [])
				{
					if (block.blockType != ExceptionBlockType.EndExceptionBlock || open.Count == 0)
						continue;
					var handlers = open.Pop();
					_ = tryStarts.Pop();
					if (handlers.Count > 0)
						handlers[handlers.Count - 1].HandlerEnd = i + 1 < instructions.Count ? instructions[i + 1] : null;
					foreach (var handler in handlers)
						body.ExceptionHandlers.Add(handler);
				}
			}

			// Like HarmonyX, every ret becomes a jump to one final ret: the retLabel, where the original's code returns with
			// the result on the stack. Harmony later turns that ret into a jump to the postfixes.
			var ret = Instruction.Create(OpCodes.Ret);
			foreach (var instruction in body.Instructions.Where(instruction => instruction.OpCode == OpCodes.Ret))
			{
				instruction.OpCode = OpCodes.Br;
				instruction.Operand = ret;
			}
			foreach (var handler in body.ExceptionHandlers.Where(handler => handler.HandlerEnd is null))
				handler.HandlerEnd = ret;
			body.Instructions.Add(ret);

			// Not disposed: that would clear the references (e.g. EmitDelegate's delegates) the patched code still uses,
			// just as an applied ILHook keeps its context.
			new ILContext(method) { ReferenceBag = RuntimeILReferenceBag.Instance }
				.Invoke(il =>
				{
					var retLabel = il.DefineLabel(ret);
					foreach (var manipulator in manipulators)
					{
						// HarmonyX's rules, including that one parameter can get several of these
						var parameters = manipulator.GetParameters();
						var args = new List<object>();
						foreach (var type in parameters.Select(p => p.ParameterType))
						{
							if (type.IsAssignableFrom(typeof(ILContext))) args.Add(il);
							if (type.IsAssignableFrom(typeof(MethodBase))) args.Add(original);
							if (type.IsAssignableFrom(typeof(ILLabel))) args.Add(retLabel);
						}
						if (args.Count < parameters.Length)
							throw new InvalidOperationException($"IL manipulator {manipulator.FullDescription()} has a parameter that is not ILContext, MethodBase or ILLabel from {typeof(ILContext).Assembly.GetName()}");
						_ = manipulator.Invoke(null, [.. args]);
					}
				});

			// Drop code nothing jumps to that follows a jump, return or throw, such as code inserted before the final ret.
			// Mono compiles unreachable code in Harmony's dynamic methods (not in HarmonyX's) and rejects it if its stack
			// is invalid. This also takes the final ret back out of code that ends in throw, as Harmony expects.
			var entries = new HashSet<Instruction>(body.ExceptionHandlers.SelectMany(handler => new[] { handler.TryStart, handler.HandlerStart, handler.FilterStart }).Where(instruction => instruction is not null));
			foreach (var instruction in body.Instructions)
			{
				if (instruction.Operand is Instruction target)
					_ = entries.Add(target);
				else if (instruction.Operand is Instruction[] cases)
					entries.UnionWith(cases);
			}
			var dead = new HashSet<Instruction>();
			var reachable = true;
			foreach (var instruction in body.Instructions)
			{
				reachable |= entries.Contains(instruction);
				if (reachable is false)
					_ = dead.Add(instruction);
				else if (instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
					reachable = false;
			}
			if (dead.Count > 0)
			{
				Instruction Alive(Instruction instruction)
				{
					while (instruction is not null && dead.Contains(instruction))
						instruction = instruction.Next;
					return instruction;
				}
				foreach (var handler in body.ExceptionHandlers)
				{
					handler.TryEnd = Alive(handler.TryEnd);
					handler.HandlerEnd = Alive(handler.HandlerEnd);
				}
				foreach (var instruction in dead)
					_ = body.Instructions.Remove(instruction);
			}

			// Back to Harmony's code; instructions that survived keep their labels.
			var origin = new Dictionary<Instruction, CodeInstruction>();
			for (var i = 0; i < codes.Count; i++)
				origin[instructions[i]] = codes[i];
			var result = new List<CodeInstruction>(body.Instructions.Count);
			var codeOf = new Dictionary<Instruction, CodeInstruction>();
			foreach (var instruction in body.Instructions)
			{
				var code = new CodeInstruction(sreOpCodes[instruction.OpCode.Value]);
				if (origin.TryGetValue(instruction, out var from) && from.labels is not null)
					code.labels.AddRange(from.labels);
				codeOf[instruction] = code;
				result.Add(code);
			}

			SRE.Label LabelOf(Instruction target)
			{
				if (codeOf.TryGetValue(target, out var code) is false)
					throw new InvalidOperationException($"An IL manipulator of {original.FullDescription()} jumps to an instruction that is not in the method: {target}");
				if (code.labels.Count == 0)
					code.labels.Add(generator.DefineLabel());
				return code.labels[0];
			}
			var builders = locals.ToDictionary(pair => pair.Value, pair => pair.Key);
			SRE.LocalBuilder LocalOf(VariableDefinition variable)
			{
				if (builders.TryGetValue(variable, out var local) is false)
				{
					var type = variable.VariableType is PinnedType pinned ? pinned.ElementType : variable.VariableType;
					builders[variable] = local = generator.DeclareLocal((Type)Reflect(type), variable.IsPinned);
				}
				return local;
			}
			foreach (var instruction in body.Instructions)
				codeOf[instruction].operand = instruction.Operand switch
				{
					Instruction target => LabelOf(target),
					Instruction[] cases => cases.Select(LabelOf).ToArray(),
					VariableDefinition variable => LocalOf(variable),
					// Harmony's emitter writes as many bytes as the operand's type has.
					ParameterDefinition parameter => instruction.OpCode.OperandType == OperandType.ShortInlineArg ? (byte)parameter.Index : (short)parameter.Index,
					MemberReference reference => Reflect(reference),
					var operand => operand,
				};

			// Handlers of one try region share one exception block: try{}catch(A){}catch(B){}, not nested trys.
			foreach (var group in body.ExceptionHandlers.GroupBy(handler => new { handler.TryStart, handler.TryEnd }))
			{
				codeOf[group.Key.TryStart].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
				codeOf[group.Last().HandlerEnd?.Previous ?? body.Instructions[body.Instructions.Count - 1]].blocks.Add(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock));
				foreach (var handler in group)
				{
					var type = handler.HandlerType switch
					{
						ExceptionHandlerType.Catch => ExceptionBlockType.BeginCatchBlock,
						ExceptionHandlerType.Filter => ExceptionBlockType.BeginExceptFilterBlock,
						ExceptionHandlerType.Finally => ExceptionBlockType.BeginFinallyBlock,
						_ => ExceptionBlockType.BeginFaultBlock,
					};
					var start = handler.HandlerType == ExceptionHandlerType.Filter ? handler.FilterStart : handler.HandlerStart;
					codeOf[start].blocks.Add(new ExceptionBlock(type, type == ExceptionBlockType.BeginCatchBlock ? (Type)Reflect(handler.CatchType) : null));
					if (handler.HandlerType == ExceptionHandlerType.Filter && handler.HandlerStart != null)
						codeOf[handler.HandlerStart].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginCatchBlock, null));
				}
			}
			return result;
		}
	}
}
