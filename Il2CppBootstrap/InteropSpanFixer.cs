using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppInterop.Runtime.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    /// <summary>
    /// Il2CppInterop rebuilds engine methods a game stripped from Unity's managed libraries. Unity 6 bindings pass
    /// strings and arrays to the engine by pinning spans, but Il2CppSystem spans are reference wrappers without
    /// GetPinnableReference, so those bodies fail to compile (MissingMethodException) - e.g. AssetBundle.LoadFromFile,
    /// GUI.SetNextControlName, ScreenCapture.CaptureScreenshot. This points them at System spans over the same memory:
    /// the managed string's chars, or the IL2CPP array's elements.
    /// </summary>
    internal static class InteropSpanFixer
    {
        private const string ReadOnlySpanName = "Il2CppSystem.ReadOnlySpan`1";
        private const string SpanName = "Il2CppSystem.Span`1";

        /// <summary>Rewrites the Unity interop assemblies in <paramref name="dir"/>; returns (fixed, skipped, zeroed-locals) method counts.</summary>
        public static (int Fixed, int Skipped, int ZeroedLocals) FixDirectory(string dir)
        {
            var files = Directory.GetFiles(dir, "UnityEngine*.dll");
            if (files.Length == 0)
                return (0, 0, 0);

            Array.Sort(files, StringComparer.Ordinal);
            int fixedCount = 0, skipped = 0, zeroed = 0;
            // Preload all UnityEngine*.dll bytes keyed by filename before parallel writes so no thread reads a file being rewritten.
            var rawBytes = new ConcurrentDictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
                rawBytes[Path.GetFileName(path)] = File.ReadAllBytes(path);

            // Each worker thread keeps its own Cecil AssemblyDefinition cache (Cecil's lazy metadata reads are not thread-safe)
            // while sharing raw file bytes to avoid duplicate disk reads.
            Parallel.ForEach(
                files,
                () => new InMemoryResolver(dir, rawBytes),
                (path, _, resolver) =>
                {
                    var bytes = rawBytes[Path.GetFileName(path)]!;
                    using var module = ModuleDefinition.ReadModule(new MemoryStream(bytes), new ReaderParameters { AssemblyResolver = resolver });
                    var (f, s, z) = FixModule(module);
                    f += RestoreConstructors(module);
                    Interlocked.Add(ref skipped, s);
                    if (f != 0 || z != 0)
                    {
                        module.Write(path);
                        Interlocked.Add(ref fixedCount, f);
                        Interlocked.Add(ref zeroed, z);
                    }
                    return resolver;
                },
                resolver => resolver.Dispose());

            return (fixedCount, skipped, zeroed);
        }

        /// <summary>
        /// Il2CppInterop never restores constructors of types the game kept, and games strip ones mods call. Each is
        /// rebuilt from the parameterless constructor and the property setters; returns how many were added.
        /// </summary>
        // shortcut: only RectOffset(left, right, top, bottom) (Overlayer needs it); add others as mods hit them.
        internal static int RestoreConstructors(ModuleDefinition module)
        {
            var type = module.GetType("UnityEngine.RectOffset");
            var setters = new[] { "set_left", "set_right", "set_top", "set_bottom" }
                .Select(n => type?.Methods.FirstOrDefault(m => m.Name == n && !m.IsStatic && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32)).ToArray();
            var parameterless = type?.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
            if (type == null || parameterless == null || setters.Any(s => s == null)
                || type.Methods.Any(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 4 && m.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Int32)))
                return 0;
            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            foreach (var name in new[] { "left", "right", "top", "bottom" })
                ctor.Parameters.Add(new ParameterDefinition(name, ParameterAttributes.None, module.TypeSystem.Int32));
            var il = ctor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, parameterless);
            for (var i = 0; i < setters.Length; i++)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg, ctor.Parameters[i]);
                il.Emit(OpCodes.Call, setters[i]);
            }
            il.Emit(OpCodes.Ret);
            type.Methods.Add(ctor);
            return 1;
        }

        internal static (int Fixed, int Skipped, int ZeroedLocals) FixModule(ModuleDefinition module)
        {
            int fixedCount = 0, skipped = 0, zeroed = 0;
            Refs? refs = null;
            var twins = AddSystemSpanTwins(module, ref refs);
            fixedCount += twins.Count;
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;
                    // Il2CppInterop's unstripper drops `.locals init`, so e.g. the BlittableArrayWrapper a getter hands the
                    // engine holds stack garbage that the engine reads as an output buffer (Mesh.bindposes memcpy'd to it).
                    if (method.Body.HasVariables && !method.Body.InitLocals)
                    {
                        method.Body.InitLocals = true;
                        zeroed++;
                    }
                    bool changed = FixArrayUnmarshal(method, ref refs, module);
                    if (FixManagedObjectsPassedToIl2Cpp(method, ref refs, module))
                        changed = true;
                    if (FixThrownIl2CppObjects(method, ref refs, module))
                        changed = true;
                    if (UsesIl2CppSpans(method))
                    {
                        refs ??= new Refs(module);
                        if (TryFix(method, refs, twins))
                            changed = true;
                        else
                            skipped++;
                    }
                    if (changed)
                        fixedCount++;
                }
            }
            return (fixedCount, skipped, zeroed);
        }

        // Unity 6 returns arrays through BlittableArrayWrapper.Unmarshal<T>; as generated that invokes the IL2CPP generic
        // (value-type instantiations the game never compiled) on a managed struct pointer and constructs the abstract
        // Il2CppArrayBase<T>, which crashes the game (e.g. Mesh.bindposes, ImageConversion.EncodeToPNG, Screen.resolutions).
        private static bool FixArrayUnmarshal(MethodDefinition method, ref Refs? refs, ModuleDefinition module)
        {
            bool changed = false;
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Call || ins.Operand is not GenericInstanceMethod m || m.Name != "Unmarshal"
                    || m.DeclaringType.FullName != "UnityEngine.Bindings.BlittableArrayWrapper" || m.GenericArguments.Count != 1
                    || m.Parameters.Count != 1 || !IsByRefIl2CppArray(m.Parameters[0].ParameterType))
                    continue;
                var element = m.GenericArguments[0];
                bool valueType;
                try
                {
                    valueType = element.IsValueType || element.Resolve()?.IsValueType == true;
                }
                catch (Exception)
                {
                    valueType = false;
                }
                if (!valueType)
                    continue;
                refs ??= new Refs(module);
                ins.Operand = refs.Helper(nameof(InteropSpans.UnmarshalBlittable), m.DeclaringType, element);
                changed = true;
            }
            return changed;
        }

        // The unstripper keeps `ldstr` and `box T` as they are, so a managed string or boxed value reaches a parameter typed
        // Il2CppSystem.Object and is read as an IL2CPP object - e.g. AudioSource.minVolume's Debug.LogError("...") or
        // Vector2Int[5]'s String.Format("{0}", (object)index) crash the game. Convert those values to IL2CPP objects.
        private static bool FixManagedObjectsPassedToIl2Cpp(MethodDefinition method, ref Refs? refs, ModuleDefinition module)
        {
            var code = method.Body.Instructions;
            HashSet<Instruction>? targets = null;
            var boxes = new List<(Instruction Box, TypeReference Slot)>();
            var strings = new List<(Instruction Producer, TypeReference Slot)>();
            for (int i = 0; i < code.Count; i++)
            {
                foreach (var (depth, slot) in Il2CppObjectSlots(method, code[i]))
                {
                    targets ??= BranchTargets(method.Body);
                    var producer = FindProducer(method, code, i, depth, targets);
                    if (producer == null || boxes.Any(b => b.Box == producer) || strings.Any(s => s.Producer == producer))
                        continue;
                    if (producer.OpCode == OpCodes.Box && producer.Operand is TypeReference boxed && !boxed.IsGenericParameter && IsPlainValueType(boxed))
                        boxes.Add((producer, slot));
                    else if (ProducesString(method, producer))
                        strings.Add((producer, slot));
                }
            }
            if (boxes.Count == 0 && strings.Count == 0)
                return false;
            refs ??= new Refs(module);
            foreach (var (box, slot) in boxes)
            {
                box.OpCode = OpCodes.Call;
                box.Operand = refs.Helper(nameof(InteropSpans.BoxToIl2Cpp), (TypeReference)box.Operand, module.ImportReference(slot));
            }
            if (strings.Count > 0)
            {
                var il = method.Body.GetILProcessor();
                foreach (var (producer, slot) in strings)
                    il.InsertAfter(producer, Instruction.Create(OpCodes.Call, refs.Helper(nameof(InteropSpans.StringToIl2Cpp), module.ImportReference(slot))));
                WidenShortBranches(method.Body);
            }
            return true;
        }

        // Unstripped bodies throw Il2CppSystem exceptions, which .NET wraps in a RuntimeWrappedException that hides the
        // message ("An object that does not derive from System.Exception..."); throw them as Il2CppException like calls do.
        private static bool FixThrownIl2CppObjects(MethodDefinition method, ref Refs? refs, ModuleDefinition module)
        {
            var code = method.Body.Instructions;
            if (!code.Any(i => i.OpCode == OpCodes.Throw))
                return false;
            var targets = BranchTargets(method.Body);
            var throws = new List<Instruction>();
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].OpCode != OpCodes.Throw || FindProducer(method, code, i, 0, targets) is not { } producer)
                    continue;
                TypeReference? thrown = producer.Operand switch
                {
                    MethodReference m when producer.OpCode == OpCodes.Newobj => m.DeclaringType,
                    MethodReference m when producer.OpCode == OpCodes.Call || producer.OpCode == OpCodes.Callvirt => m.ReturnType,
                    _ => LocalLoaded(method, producer)?.VariableType,
                };
                if (thrown != null && IsIl2CppObjectType(thrown))
                    throws.Add(code[i]);
            }
            if (throws.Count == 0)
                return false;
            var il = method.Body.GetILProcessor();
            var convert = module.ImportReference(typeof(InteropSpans).GetMethod(nameof(InteropSpans.Il2CppThrowable)));
            foreach (var ins in throws)
            {
                // Rewrite in place so branches to the throw also convert.
                ins.OpCode = OpCodes.Call;
                ins.Operand = convert;
                il.InsertAfter(ins, Instruction.Create(OpCodes.Throw));
            }
            WidenShortBranches(method.Body);
            return true;
        }

        private static void WidenShortBranches(MethodBody body)
        {
            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode.OperandType != OperandType.ShortInlineBrTarget)
                    continue;
                ins.OpCode = ins.OpCode.Code switch
                {
                    Code.Br_S => OpCodes.Br,
                    Code.Brfalse_S => OpCodes.Brfalse,
                    Code.Brtrue_S => OpCodes.Brtrue,
                    Code.Beq_S => OpCodes.Beq,
                    Code.Bge_S => OpCodes.Bge,
                    Code.Bgt_S => OpCodes.Bgt,
                    Code.Ble_S => OpCodes.Ble,
                    Code.Blt_S => OpCodes.Blt,
                    Code.Bne_Un_S => OpCodes.Bne_Un,
                    Code.Bge_Un_S => OpCodes.Bge_Un,
                    Code.Bgt_Un_S => OpCodes.Bgt_Un,
                    Code.Ble_Un_S => OpCodes.Ble_Un,
                    Code.Blt_Un_S => OpCodes.Blt_Un,
                    Code.Leave_S => OpCodes.Leave,
                    _ => ins.OpCode,
                };
            }
        }

        private static bool IsPlainValueType(TypeReference type)
        {
            if (type is GenericInstanceType || type.IsArray || type.IsByReference || type.IsPointer)
                return false;
            try
            {
                return type.IsValueType || type.IsPrimitive || type.Resolve()?.IsValueType == true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Slots (stack depth from the top, expected type) of `ins` that take an IL2CPP reference type.
        private static IEnumerable<(int Depth, TypeReference Type)> Il2CppObjectSlots(MethodDefinition method, Instruction ins)
        {
            switch (ins.Operand)
            {
                case MethodReference m when ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Newobj:
                    for (int k = 0; k < m.Parameters.Count; k++)
                    {
                        if (IsIl2CppObjectType(m.Parameters[k].ParameterType))
                            yield return (m.Parameters.Count - 1 - k, m.Parameters[k].ParameterType);
                    }
                    if (m.HasThis && ins.OpCode != OpCodes.Newobj && IsIl2CppObjectType(m.DeclaringType))
                        yield return (m.Parameters.Count, m.DeclaringType);
                    break;
                case FieldReference f when ins.OpCode == OpCodes.Stfld || ins.OpCode == OpCodes.Stsfld:
                    if (IsIl2CppObjectType(f.FieldType))
                        yield return (0, f.FieldType);
                    break;
                default:
                    if (ins.OpCode == OpCodes.Ret && IsIl2CppObjectType(method.ReturnType))
                        yield return (0, method.ReturnType);
                    else if (LocalStored(method, ins) is { } local && IsIl2CppObjectType(local.VariableType))
                        yield return (0, local.VariableType);
                    break;
            }
        }

        private static readonly Dictionary<string, bool> Il2CppObjectTypes = new();

        // Il2CppInterop's wrapper classes (Il2CppSystem.Object and everything deriving from it), never System types.
        private static bool IsIl2CppObjectType(TypeReference type)
        {
            if (type.IsValueType || type.IsGenericParameter || type.IsArray || type.IsByReference || type.IsPointer || type is GenericInstanceType
                || type.MetadataType == MetadataType.String || type.MetadataType == MetadataType.Object)
                return false;
            static bool InIl2CppCorlib(TypeReference t) => t.Scope switch
            {
                AssemblyNameReference a => a.Name == "Il2Cppmscorlib",
                ModuleDefinition m => m.Assembly?.Name.Name == "Il2Cppmscorlib",
                _ => false,
            };
            if (InIl2CppCorlib(type))
                return true;
            lock (Il2CppObjectTypes)
            {
                if (Il2CppObjectTypes.TryGetValue(type.FullName, out var known))
                    return known;
            }
            bool result = false;
            try
            {
                // Stops at Il2CppSystem.Object / Il2CppObjectBase without resolving Il2CppInterop.Runtime itself.
                for (var t = type; t != null && !result; t = t.Resolve()?.BaseType)
                    result = InIl2CppCorlib(t) || t.FullName == "Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase";
            }
            catch (Exception)
            {
            }
            lock (Il2CppObjectTypes)
                Il2CppObjectTypes[type.FullName] = result;
            return result;
        }

        private static HashSet<Instruction> BranchTargets(MethodBody body)
        {
            var targets = new HashSet<Instruction>();
            foreach (var ins in body.Instructions)
            {
                if (ins.Operand is Instruction target)
                    targets.Add(target);
                else if (ins.Operand is Instruction[] cases)
                    targets.UnionWith(cases);
            }
            foreach (var h in body.ExceptionHandlers)
            {
                foreach (var boundary in new[] { h.TryStart, h.TryEnd, h.HandlerStart, h.HandlerEnd, h.FilterStart })
                {
                    if (boundary != null)
                        targets.Add(boundary);
                }
            }
            return targets;
        }

        // The single instruction that pushed the value `depth` slots below the top of the stack before code[index], found
        // by walking back through straight-line code; null if control flow merges in between or it can't be told.
        private static Instruction? FindProducer(MethodDefinition method, IList<Instruction> code, int index, int depth, HashSet<Instruction> targets)
        {
            if (targets.Contains(code[index]))
                return null;
            int need = depth;
            for (int j = index - 1; j >= 0; j--)
            {
                var x = code[j];
                var flow = x.OpCode.FlowControl;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch || flow == FlowControl.Return || flow == FlowControl.Throw || x.OpCode == OpCodes.Jmp)
                    return null;
                if (!StackEffect(method, x, out int pop, out int push))
                    return null;
                if (need < push)
                    return push == 1 ? x : null;
                need += pop - push;
                if (targets.Contains(x))
                    return null;
            }
            return null;
        }

        private static bool StackEffect(MethodDefinition method, Instruction x, out int pop, out int push)
        {
            pop = push = 0;
            if (x.OpCode == OpCodes.Calli)
                return false;
            if (x.Operand is MethodReference m && (x.OpCode == OpCodes.Call || x.OpCode == OpCodes.Callvirt || x.OpCode == OpCodes.Newobj))
            {
                pop = m.Parameters.Count + (m.HasThis && x.OpCode != OpCodes.Newobj ? 1 : 0);
                push = x.OpCode == OpCodes.Newobj || m.ReturnType.MetadataType != MetadataType.Void ? 1 : 0;
                return true;
            }
            if (x.OpCode == OpCodes.Ret)
            {
                pop = method.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
                return true;
            }
            switch (x.OpCode.StackBehaviourPop)
            {
                case StackBehaviour.Pop0: break;
                case StackBehaviour.Pop1: case StackBehaviour.Popi: case StackBehaviour.Popref: pop = 1; break;
                case StackBehaviour.Pop1_pop1: case StackBehaviour.Popi_pop1: case StackBehaviour.Popi_popi: case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4: case StackBehaviour.Popi_popr8: case StackBehaviour.Popref_pop1: case StackBehaviour.Popref_popi: pop = 2; break;
                case StackBehaviour.Popi_popi_popi: case StackBehaviour.Popref_popi_popi: case StackBehaviour.Popref_popi_popi8: case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8: case StackBehaviour.Popref_popi_popref: pop = 3; break;
                default: return false;
            }
            switch (x.OpCode.StackBehaviourPush)
            {
                case StackBehaviour.Push0: break;
                case StackBehaviour.Push1: case StackBehaviour.Pushi: case StackBehaviour.Pushi8: case StackBehaviour.Pushr4: case StackBehaviour.Pushr8: case StackBehaviour.Pushref: push = 1; break;
                case StackBehaviour.Push1_push1: push = 2; break;
                default: return false;
            }
            return true;
        }

        private static bool ProducesString(MethodDefinition method, Instruction x)
        {
            if (x.OpCode == OpCodes.Ldstr)
                return true;
            TypeReference? type = x.Operand switch
            {
                MethodReference m when x.OpCode == OpCodes.Call || x.OpCode == OpCodes.Callvirt => m.ReturnType,
                FieldReference f when x.OpCode == OpCodes.Ldfld || x.OpCode == OpCodes.Ldsfld => f.FieldType,
                _ => LocalLoaded(method, x)?.VariableType ?? ArgumentLoaded(method, x)?.ParameterType,
            };
            return type?.MetadataType == MetadataType.String;
        }

        private static VariableDefinition? LocalLoaded(MethodDefinition method, Instruction x) => x.OpCode.Code switch
        {
            Code.Ldloc_0 => method.Body.Variables[0],
            Code.Ldloc_1 => method.Body.Variables[1],
            Code.Ldloc_2 => method.Body.Variables[2],
            Code.Ldloc_3 => method.Body.Variables[3],
            Code.Ldloc or Code.Ldloc_S => x.Operand as VariableDefinition,
            _ => null,
        };

        private static VariableDefinition? LocalStored(MethodDefinition method, Instruction x) => x.OpCode.Code switch
        {
            Code.Stloc_0 => method.Body.Variables[0],
            Code.Stloc_1 => method.Body.Variables[1],
            Code.Stloc_2 => method.Body.Variables[2],
            Code.Stloc_3 => method.Body.Variables[3],
            Code.Stloc or Code.Stloc_S => x.Operand as VariableDefinition,
            _ => null,
        };

        private static ParameterDefinition? ArgumentLoaded(MethodDefinition method, Instruction x)
        {
            int index = x.OpCode.Code switch
            {
                Code.Ldarg_0 => 0,
                Code.Ldarg_1 => 1,
                Code.Ldarg_2 => 2,
                Code.Ldarg_3 => 3,
                Code.Ldarg or Code.Ldarg_S => x.Operand is ParameterDefinition p ? p.Sequence : -1,
                _ => -1,
            };
            if (index < 0)
                return null;
            if (method.HasThis)
                index--;
            return index >= 0 && index < method.Parameters.Count ? method.Parameters[index] : null;
        }

        private static bool IsByRefIl2CppArray(TypeReference type) =>
            type is ByReferenceType byRef && byRef.ElementType is GenericInstanceType git
            && git.ElementType.FullName == typeof(Il2CppArrayBase<>).FullName;

        private static bool IsSpan(TypeReference? type, out GenericInstanceType instance)
        {
            instance = null!;
            if (type is not GenericInstanceType git || git.GenericArguments.Count != 1)
                return false;
            var name = git.ElementType.FullName;
            if (name != ReadOnlySpanName && name != SpanName)
                return false;
            instance = git;
            return true;
        }

        private static bool IsAsSpanOfString(MethodReference m) =>
            m.Name == "AsSpan" && m.DeclaringType.FullName == "Il2CppSystem.MemoryExtensions"
            && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.String;

        private static bool UsesIl2CppSpans(MethodDefinition method)
        {
            if (method.Body.Variables.Any(v => IsSpan(v.VariableType, out _)))
                return true;
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.Operand is MethodReference m && (IsSpan(m.DeclaringType, out _) || IsAsSpanOfString(m) || IsAsSpanOfIl2CppArray(m)
                    || m.Parameters.Any(p => IsSpan(p.ParameterType, out _))))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A method taking Il2CppSystem spans (AudioClip.SetData(clip, ReadOnlySpan&lt;float&gt;, offset)) can't be fixed in
        /// place: that would change its identity. It gets an overload taking System spans instead, fixed like any other
        /// body, and the module's callers that build their spans from IL2CPP arrays (AudioClip.SetData(float[], offset))
        /// call that. Overloads whose bodies can't be fixed, or call one that can't, are dropped.
        /// </summary>
        private static Dictionary<MethodDefinition, MethodDefinition> AddSystemSpanTwins(ModuleDefinition module, ref Refs? refs)
        {
            var twins = new Dictionary<MethodDefinition, MethodDefinition>();
            foreach (var type in module.GetTypes())
            {
                if (type.HasGenericParameters)
                    continue;
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody || method.HasGenericParameters || method.IsConstructor || IsSpan(method.ReturnType, out _)
                        || !method.Parameters.Any(p => IsSpan(p.ParameterType, out _)) || CallsIntoIl2Cpp(method))
                        continue;
                    refs ??= new Refs(module);
                    var twin = CloneWithSystemSpans(method, refs);
                    if (twin != null && !type.Methods.Any(m => m.Name == twin.Name && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(twin.Parameters.Select(p => p.ParameterType.FullName))))
                        twins[method] = twin;
                }
            }
            if (twins.Count == 0)
                return twins;
            bool dropped;
            do
            {
                dropped = false;
                foreach (var pair in twins.ToList())
                    if (!TryFix(pair.Value, refs!, twins, apply: false))
                    {
                        twins.Remove(pair.Key);
                        dropped = true;
                    }
            } while (dropped);
            foreach (var pair in twins)
            {
                TryFix(pair.Value, refs!, twins);
                pair.Key.DeclaringType.Methods.Add(pair.Value);
            }
            return twins;
        }

        // A generated wrapper of the game's own method hands its arguments, spans too, to IL2CPP as objects: it needs
        // the Il2CppSystem span (LoadImage(tex, ReadOnlySpan<byte>, markNonReadable)).
        private static bool CallsIntoIl2Cpp(MethodDefinition method) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.DeclaringType.FullName == typeof(IL2CPP).FullName
                || i.Operand is FieldReference f && f.Name.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal));

        private static MethodDefinition? CloneWithSystemSpans(MethodDefinition method, Refs refs)
        {
            var attributes = method.Attributes & ~(MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.NewSlot | MethodAttributes.Final | MethodAttributes.CheckAccessOnOverride);
            var twin = new MethodDefinition(method.Name, attributes, method.ReturnType)
            {
                ImplAttributes = method.ImplAttributes,
                HasThis = method.HasThis,
                ExplicitThis = method.ExplicitThis,
                CallingConvention = method.CallingConvention,
            };
            foreach (var p in method.Parameters)
                twin.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, IsSpan(p.ParameterType, out var span)
                    ? refs.SystemSpan(span.ElementType.FullName == ReadOnlySpanName, span.GenericArguments[0])
                    : p.ParameterType));
            var body = twin.Body;
            body.InitLocals = method.Body.InitLocals;
            body.MaxStackSize = method.Body.MaxStackSize;
            foreach (var v in method.Body.Variables)
                body.Variables.Add(new VariableDefinition(v.VariableType));
            var map = new Dictionary<Instruction, Instruction>();
            foreach (var ins in method.Body.Instructions)
            {
                var copy = Instruction.Create(OpCodes.Nop);
                copy.OpCode = ins.OpCode;
                copy.Operand = ins.Operand;
                map[ins] = copy;
                body.Instructions.Add(copy);
            }
            foreach (var copy in body.Instructions)
            {
                switch (copy.Operand)
                {
                    case Instruction target:
                        copy.Operand = map[target];
                        break;
                    case Instruction[] targets:
                        copy.Operand = targets.Select(t => map[t]).ToArray();
                        break;
                    case VariableDefinition v:
                        copy.Operand = body.Variables[v.Index];
                        break;
                    case ParameterDefinition p:
                        // `this` named explicitly needs the declaring type; generated bodies use ldarg.0.
                        if (p.Index < 0)
                            return null;
                        copy.Operand = twin.Parameters[p.Index];
                        break;
                }
            }
            Instruction? Map(Instruction? i) => i == null ? null : map[i];
            foreach (var h in method.Body.ExceptionHandlers)
                body.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
                {
                    TryStart = Map(h.TryStart), TryEnd = Map(h.TryEnd), HandlerStart = Map(h.HandlerStart), HandlerEnd = Map(h.HandlerEnd),
                    FilterStart = Map(h.FilterStart), CatchType = h.CatchType,
                });
            return twin;
        }

        private static bool IsAsSpanOfIl2CppArray(MethodReference m) =>
            m is GenericInstanceMethod { GenericArguments.Count: 1 } && m.Name == "AsSpan" && m.DeclaringType.FullName == "Il2CppSystem.MemoryExtensions"
            && m.Parameters.Count == 1 && IsIl2CppArray(m.Parameters[0].ParameterType);

        private static bool TryFix(MethodDefinition method, Refs refs, IReadOnlyDictionary<MethodDefinition, MethodDefinition>? twins = null, bool apply = true)
        {
            // Spans in the signature would change the method's identity; leave those alone.
            if (IsSpan(method.ReturnType, out _) || method.Parameters.Any(p => IsSpan(p.ParameterType, out _)))
                return false;

            var replacements = new List<(Instruction Ins, OpCode OpCode, MethodReference Target)>();
            var typeReplacements = new List<(Instruction Ins, TypeReference Type)>();
            foreach (var ins in method.Body.Instructions)
            {
                // Il2CppInterop instantiates generic methods (e.g. Unmarshal.UnmarshalUnityObject<AssetBundle>) through the
                // IL2CPP class of each argument; for a class the game stripped entirely that crashes the process, where
                // the body as generated only throws.
                if (ins.Operand is GenericInstanceMethod generic && generic.GenericArguments.Any(a => !refs.HasNativeClass(a)))
                    return false;
                if (ins.Operand is not MethodReference m)
                {
                    if (ins.Operand is TypeReference t && IsSpan(t, out var spanType))
                    {
                        if (ins.OpCode != OpCodes.Initobj)
                            return false;
                        typeReplacements.Add((ins, refs.SystemSpan(spanType.ElementType.FullName == ReadOnlySpanName, spanType.GenericArguments[0])));
                    }
                    continue;
                }
                if (IsAsSpanOfString(m))
                {
                    replacements.Add((ins, OpCodes.Call, refs.AsSpanOfString));
                    continue;
                }
                if (IsAsSpanOfIl2CppArray(m))
                {
                    var elem = ((GenericInstanceMethod)m).GenericArguments[0];
                    if (elem.IsGenericParameter || !IsPlainValueType(elem))
                        return false;
                    replacements.Add((ins, OpCodes.Call, refs.Helper(nameof(InteropSpans.NewSpan), elem)));
                    continue;
                }
                if (twins != null && m is not GenericInstanceMethod && m.DeclaringType is not GenericInstanceType && m.Parameters.Any(p => IsSpan(p.ParameterType, out _)))
                {
                    MethodDefinition? called = m as MethodDefinition;
                    try { called ??= m.Resolve(); } catch (Exception) { }
                    if (called != null && twins.TryGetValue(called, out var twin))
                    {
                        replacements.Add((ins, ins.OpCode, twin));
                        continue;
                    }
                }
                if (!IsSpan(m.DeclaringType, out var span))
                {
                    // Another method taking or returning an Il2CppSystem span can't be handed a System one.
                    if (IsSpan(m.ReturnType, out _) || m.Parameters.Any(p => IsSpan(p.ParameterType, out _)))
                        return false;
                    continue;
                }
                bool readOnly = span.ElementType.FullName == ReadOnlySpanName;
                var element = span.GenericArguments[0];
                switch (m.Name)
                {
                    case "GetPinnableReference" when m.Parameters.Count == 0 && ins.OpCode == OpCodes.Call:
                        replacements.Add((ins, OpCodes.Call, refs.GetPinnableReference(readOnly, element)));
                        break;
                    case "get_Length" when m.Parameters.Count == 0 && ins.OpCode == OpCodes.Call:
                        replacements.Add((ins, OpCodes.Call, refs.GetLength(readOnly, element)));
                        break;
                    case "op_Implicit" when !readOnly && m.Parameters.Count == 1 && IsSpan(m.Parameters[0].ParameterType, out _) && IsSpan(m.ReturnType, out _):
                        replacements.Add((ins, OpCodes.Call, refs.Helper(nameof(InteropSpans.AsReadOnlySpan), element)));
                        break;
                    case ".ctor" when m.Parameters.Count == 1 && IsIl2CppArray(m.Parameters[0].ParameterType):
                        if (element.IsGenericParameter || !IsPlainValueType(element))
                            return false;
                        // `call .ctor` initialises a local through its address; `newobj` leaves a new span on the stack.
                        if (ins.OpCode == OpCodes.Call)
                            replacements.Add((ins, OpCodes.Call, refs.Helper(readOnly ? nameof(InteropSpans.InitReadOnlySpan) : nameof(InteropSpans.InitSpan), element)));
                        else if (ins.OpCode == OpCodes.Newobj)
                            replacements.Add((ins, OpCodes.Call, refs.Helper(readOnly ? nameof(InteropSpans.NewReadOnlySpan) : nameof(InteropSpans.NewSpan), element)));
                        else
                            return false;
                        break;
                    default:
                        return false;
                }
            }

            if (!apply)
                return true;
            foreach (var (ins, opCode, target) in replacements)
            {
                ins.OpCode = opCode;
                ins.Operand = target;
            }
            foreach (var (ins, type) in typeReplacements)
                ins.Operand = type;
            foreach (var variable in method.Body.Variables)
            {
                if (IsSpan(variable.VariableType, out var span))
                    variable.VariableType = refs.SystemSpan(span.ElementType.FullName == ReadOnlySpanName, span.GenericArguments[0]);
            }
            return true;
        }

        // Reads referenced assemblies into memory: Windows won't let a module be rewritten while a resolver holds it open.
        private sealed class InMemoryResolver : DefaultAssemblyResolver
        {
            private readonly string _dir;
            private readonly ConcurrentDictionary<string, byte[]?> _rawBytes;
            private readonly object _sync = new();
            private readonly Dictionary<string, AssemblyDefinition> _cache = new(StringComparer.OrdinalIgnoreCase);

            public InMemoryResolver(string dir, ConcurrentDictionary<string, byte[]?>? rawBytes = null)
            {
                _dir = dir;
                _rawBytes = rawBytes ?? new ConcurrentDictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
                AddSearchDirectory(dir);
            }

            public override AssemblyDefinition Resolve(AssemblyNameReference name)
            {
                lock (_sync)
                {
                    if (_cache.TryGetValue(name.Name, out var cached))
                        return cached;
                    var fileName = name.Name + ".dll";
                    var bytes = _rawBytes.GetOrAdd(fileName, fn =>
                    {
                        var path = Path.Combine(_dir, fn);
                        return File.Exists(path) ? File.ReadAllBytes(path) : null;
                    });
                    if (bytes == null)
                        return base.Resolve(name);
                    var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes), new ReaderParameters { AssemblyResolver = this });
                    _cache[name.Name] = assembly;
                    return assembly;
                }
            }

            protected override void Dispose(bool disposing)
            {
                lock (_sync)
                {
                    foreach (var assembly in _cache.Values)
                        assembly.Dispose();
                    _cache.Clear();
                }
                base.Dispose(disposing);
            }
        }

        private static bool IsIl2CppArray(TypeReference type) =>
            type is GenericInstanceType git && git.ElementType.FullName == typeof(Il2CppArrayBase<>).FullName;

        private sealed class Refs
        {
            private readonly ModuleDefinition _module;
            private readonly TypeReference _span, _readOnlySpan, _in;

            public readonly MethodReference AsSpanOfString;

            public Refs(ModuleDefinition module)
            {
                _module = module;
                _span = module.ImportReference(typeof(Span<>));
                _readOnlySpan = module.ImportReference(typeof(ReadOnlySpan<>));
                _in = module.ImportReference(typeof(InAttribute));
                AsSpanOfString = module.ImportReference(typeof(MemoryExtensions).GetMethod(nameof(MemoryExtensions.AsSpan), new[] { typeof(string) }));
            }

            private readonly Dictionary<string, bool> _nativeClasses = new();

            // Interop types the game has set their IL2CPP class pointer in their static constructor; fully unstripped ones don't.
            public bool HasNativeClass(TypeReference type)
            {
                if (type.IsGenericParameter)
                    return true;
                if (_nativeClasses.TryGetValue(type.FullName, out var known))
                    return known;
                bool result = true;
                try
                {
                    var definition = type.Resolve();
                    if (definition != null && definition.Module.Assembly.Name.Name.StartsWith("UnityEngine", StringComparison.Ordinal))
                    {
                        result = definition.Methods.Any(m => m.IsConstructor && m.IsStatic && m.HasBody && m.Body.Instructions.Any(i =>
                            i.Operand is MethodReference called && called.DeclaringType.Name == "IL2CPP"
                            && (called.Name == "GetIl2CppClass" || called.Name == "GetIl2CppNestedType")));
                    }
                }
                catch (Exception)
                {
                }
                _nativeClasses[type.FullName] = result;
                return result;
            }

            public GenericInstanceType SystemSpan(bool readOnly, TypeReference element)
            {
                var span = new GenericInstanceType(readOnly ? _readOnlySpan : _span);
                span.GenericArguments.Add(element);
                return span;
            }

            // ReadOnlySpan<T>: ref readonly T GetPinnableReference(); Span<T>: ref T GetPinnableReference().
            public MethodReference GetPinnableReference(bool readOnly, TypeReference element)
            {
                TypeReference ret = new ByReferenceType((readOnly ? _readOnlySpan : _span).GenericParameters[0]);
                if (readOnly)
                    ret = new RequiredModifierType(_in, ret);
                return new MethodReference("GetPinnableReference", ret, SystemSpan(readOnly, element)) { HasThis = true };
            }

            public MethodReference GetLength(bool readOnly, TypeReference element) =>
                new MethodReference("get_Length", _module.TypeSystem.Int32, SystemSpan(readOnly, element)) { HasThis = true };

            public MethodReference Helper(string name, params TypeReference[] genericArguments)
            {
                var method = new GenericInstanceMethod(_module.ImportReference(typeof(InteropSpans).GetMethod(name)));
                foreach (var argument in genericArguments)
                    method.GenericArguments.Add(argument);
                return method;
            }
        }
    }

    /// <summary>Spans over IL2CPP arrays, for interop bodies rewritten by <see cref="InteropSpanFixer"/>.</summary>
    public static unsafe class InteropSpans
    {
        // Il2CppArray: object header (klass, monitor), bounds, max_length, then the elements.
        private static readonly int DataOffset = 4 * IntPtr.Size;

        public static Span<T> NewSpan<T>(Il2CppArrayBase<T>? array) =>
            array == null ? default : new Span<T>((void*)(array.Pointer + DataOffset), array.Length);

        public static ReadOnlySpan<T> NewReadOnlySpan<T>(Il2CppArrayBase<T>? array) => NewSpan(array);

        public static ReadOnlySpan<T> AsReadOnlySpan<T>(Span<T> span) => span;

        public static void InitSpan<T>(ref Span<T> span, Il2CppArrayBase<T>? array) => span = NewSpan(array);

        public static void InitReadOnlySpan<T>(ref ReadOnlySpan<T> span, Il2CppArrayBase<T>? array) => span = NewSpan(array);

        // UnityEngine.Bindings.BlittableArrayWrapper's layout.
        private struct ArrayWrapper
        {
            public void* Data;
            public int Size;
            public int UpdateFlags;
        }

        private static IntPtr _freeNativeOwnedMemory;

        /// <summary>Managed port of Unity 6 BlittableArrayWrapper.Unmarshal; <typeparamref name="TWrapper"/> is the interop BlittableArrayWrapper.</summary>
        public static void UnmarshalBlittable<TWrapper, T>(ref TWrapper wrapper, ref Il2CppArrayBase<T>? array)
            where TWrapper : struct
            where T : unmanaged
        {
            ref var w = ref Unsafe.As<TWrapper, ArrayWrapper>(ref wrapper);
            switch (w.UpdateFlags)
            {
                case 1: // SizeChanged
                case 2: // DataIsNativePointer
                    array = Copy<T>(w.Data, w.Size);
                    break;
                case 3: // DataIsNativeOwnedMemory: data points at { void* data }, freed by the engine allocator.
                    if (w.Data == null)
                    {
                        array = null;
                        break;
                    }
                    try
                    {
                        array = Copy<T>(*(void**)w.Data, w.Size);
                    }
                    finally
                    {
                        if (_freeNativeOwnedMemory == IntPtr.Zero)
                            _freeNativeOwnedMemory = IL2CPP.il2cpp_resolve_icall("UnityEngine.Bindings.BindingsAllocator::FreeNativeOwnedMemory");
                        // shortcut: leaks the buffer if the engine doesn't expose the icall, rather than risk a wrong free.
                        if (_freeNativeOwnedMemory != IntPtr.Zero)
                            ((delegate* unmanaged<void*, void>)_freeNativeOwnedMemory)(w.Data);
                    }
                    break;
                case 4: // DataIsEmpty
                    array = new Il2CppStructArray<T>(0);
                    break;
                case 5: // DataIsNull
                    array = null;
                    break;
            }
        }

        /// <summary>An IL2CPP exception object as the managed exception interop calls raise for it.</summary>
        public static Exception Il2CppThrowable(Il2CppObjectBase? exception) =>
            exception == null ? new NullReferenceException() : new Il2CppInterop.Runtime.Il2CppException(exception.Pointer);

        /// <summary>A managed string as the IL2CPP object an interop parameter of type <typeparamref name="TObj"/> expects.</summary>
        public static TObj? StringToIl2Cpp<TObj>(string? value) where TObj : Il2CppObjectBase =>
            value == null ? null : Il2CppObjectPool.Get<TObj>(IL2CPP.ManagedStringToIl2Cpp(value));

        /// <summary>Boxes <paramref name="value"/> in the IL2CPP domain, for an interop parameter of type <typeparamref name="TObj"/>.</summary>
        public static TObj BoxToIl2Cpp<T, TObj>(T value) where T : struct where TObj : Il2CppObjectBase
        {
            var klass = Il2CppClassPointerStore<T>.NativeClassPtr;
            if (klass == IntPtr.Zero)
                throw new NotSupportedException($"{typeof(T)} has no IL2CPP class to box it with.");
            return Il2CppObjectPool.Get<TObj>(IL2CPP.il2cpp_value_box(klass, (IntPtr)Unsafe.AsPointer(ref value)));
        }

        private static Il2CppStructArray<T> Copy<T>(void* data, int size) where T : unmanaged
        {
            var array = new Il2CppStructArray<T>(size);
            new ReadOnlySpan<T>(data, size).CopyTo(array.AsSpan());
            return array;
        }
    }
}

namespace System.Runtime.CompilerServices
{
    // Il2CppInterop.ReferenceLibs' UnityEngine.CoreModule-nstrip also defines this, which hides the corlib one from `unmanaged`.
    internal sealed class IsUnmanagedAttribute : Attribute
    {
    }
}
