using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using HarmonyLib;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Passes;
using Il2CppInterop.Generator.Utils;

namespace NeoUMM.Il2Cpp.Bootstrap
{
    /// <summary>
    /// Il2CppInterop's unstripper gives up on a body that allocates an array of a value type (<c>new int[0]</c>,
    /// <c>new Keyframe[2]</c>), although it already maps those arrays to <c>Il2CppStructArray&lt;T&gt;</c> everywhere else;
    /// Mesh.triangles/GetTriangles and AnimationCurve.Linear/EaseInOut throw "Method unstripping failed" because of it.
    /// This makes <c>newarr</c> of a value type allocate an <c>Il2CppStructArray&lt;T&gt;</c>, like it does for references.
    /// It also restores constructors of blittable structs the game stripped (<c>new Keyframe(t, v)</c>, <c>new Vector4(x, y, z)</c>
    /// otherwise fail with MissingMethodException): unlike a class's, a blittable struct's constructor is plain field stores.
    /// </summary>
    internal static class UnstripTranslatorPatch
    {
        private static bool _applied;

        /// <summary>Patches the unstripper; returns false if its IL isn't the expected shape (that part is then left as is).</summary>
        public static bool Apply(Action<string> warn)
        {
            if (_applied)
                return _matched && _ctorsMatched;
            _applied = true;
            var harmony = new Harmony("NeoUMM.Il2Cpp.Bootstrap.Unstrip");
            harmony.Patch(AccessTools.Method(typeof(UnstripTranslator), nameof(UnstripTranslator.TranslateMethod)),
                transpiler: new HarmonyMethod(typeof(UnstripTranslatorPatch), nameof(Transpiler)));
            if (!_matched)
                warn("UnstripTranslator.TranslateMethod has an unexpected shape; value-type arrays stay unsupported in unstripped methods.");
            harmony.Patch(AccessTools.Method(typeof(Pass80UnstripMethods), nameof(Pass80UnstripMethods.DoPass)),
                transpiler: new HarmonyMethod(typeof(UnstripTranslatorPatch), nameof(CtorTranspiler)));
            if (!_ctorsMatched)
                warn("Pass80UnstripMethods.DoPass has an unexpected shape; constructors of structs the game stripped stay missing.");
            return _matched && _ctorsMatched;
        }

        private static bool _matched, _ctorsMatched;

        internal static bool Matched => _matched;

        internal static bool CtorsMatched => _ctorsMatched;

        // Blittable structs the game kept, and structs it stripped entirely (restored as plain .NET structs, without an OriginalType).
        public static bool SkipConstructor(MethodDefinition method, TypeRewriteContext type) =>
            method.IsConstructor && (method.IsStatic || !type.NewType.IsValueType
                || type.OriginalType != null && type.ComputedTypeSpecifics != TypeRewriteContext.TypeSpecifics.BlittableStruct);

        // if (unityMethod.IsConstructor) continue;   becomes   if (SkipConstructor(unityMethod, processedType)) continue;
        internal static IEnumerable<CodeInstruction> CtorTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var tryGetType = AccessTools.Method(typeof(AssemblyRewriteContext), nameof(AssemblyRewriteContext.TryGetTypeByName));
            var isConstructor = AccessTools.PropertyGetter(typeof(MethodDefinition), nameof(MethodDefinition.IsConstructor));
            int t = code.FindIndex(c => c.Calls(tryGetType));
            int k = code.FindIndex(c => c.Calls(isConstructor));
            if (t < 0 || !code[t + 1].IsStloc() || k <= t || !code[k - 1].IsLdloc() || code[k + 1].opcode != OpCodes.Brtrue && code[k + 1].opcode != OpCodes.Brtrue_S
                || code.FindIndex(k + 1, c => c.Calls(isConstructor)) >= 0)
                return code;
            var load = code[t + 1].opcode == OpCodes.Stloc_S || code[t + 1].opcode == OpCodes.Stloc
                ? new CodeInstruction(code[t + 1].opcode == OpCodes.Stloc_S ? OpCodes.Ldloc_S : OpCodes.Ldloc, code[t + 1].operand)
                : new CodeInstruction(code[t + 1].opcode == OpCodes.Stloc_0 ? OpCodes.Ldloc_0 : code[t + 1].opcode == OpCodes.Stloc_1 ? OpCodes.Ldloc_1 : code[t + 1].opcode == OpCodes.Stloc_2 ? OpCodes.Ldloc_2 : OpCodes.Ldloc_3);
            code[k] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(UnstripTranslatorPatch), nameof(SkipConstructor))).WithLabels(code[k].labels);
            code.Insert(k, load);
            _ctorsMatched = true;
            return code;
        }

        public static ITypeDefOrRef StructArrayType(RuntimeAssemblyReferences imports, TypeSignature element) =>
            imports.Il2CppStructArray.MakeGenericInstanceType(element).ToTypeDefOrRef();

        // In the Newarr branch:   if (targetType.IsValueType) return false;   else if (string) arr = Il2CppStringArray; else ...
        // becomes                  if (targetType.IsValueType) { arr = StructArrayType(imports, targetType); goto newobj; }
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var conv = AccessTools.Field(typeof(AsmResolver.PE.DotNet.Cil.CilOpCodes), nameof(AsmResolver.PE.DotNet.Cil.CilOpCodes.Conv_I8));
            var isValueType = AccessTools.PropertyGetter(typeof(TypeSignature), nameof(TypeSignature.IsValueType));
            var stringArray = AccessTools.PropertyGetter(typeof(RuntimeAssemblyReferences), nameof(RuntimeAssemblyReferences.Il2CppStringArray));
            for (int i = 0; i + 12 < code.Count; i++)
            {
                // ldsfld Conv_I8 ... ldloc targetType; callvirt IsValueType; brfalse; ldc.i4.0; stloc result; leave
                if (!code[i].LoadsField(conv))
                    continue;
                int v = code.FindIndex(i, c => c.Calls(isValueType));
                if (v < 1 || v > i + 6 || !code[v - 1].IsLdloc() || !IsBrfalse(code[v + 1].opcode)
                    || code[v + 2].opcode != OpCodes.Ldc_I4_0 || !code[v + 3].IsStloc() || code[v + 4].opcode != OpCodes.Leave && code[v + 4].opcode != OpCodes.Leave_S)
                    break;
                // string branch: ldarg imports; callvirt get_Il2CppStringArray; callvirt ToTypeDefOrRef; stloc arr; br join
                int s = code.FindIndex(v, c => c.Calls(stringArray));
                if (s < 1 || s > v + 12 || !code[s - 1].IsLdarg() || !code[s + 2].IsStloc() || !(code[s + 3].Branches(out var join) && join != null))
                    break;

                var replacement = new[]
                {
                    code[s - 1].Clone(), // imports
                    code[v - 1].Clone(), // targetType
                    new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(UnstripTranslatorPatch), nameof(StructArrayType))),
                    code[s + 2].Clone(), // stloc il2cppTypeArray
                    new CodeInstruction(OpCodes.Br, join.Value),
                };
                replacement[0].labels.AddRange(code[v + 2].labels);
                code.RemoveRange(v + 2, 3);
                code.InsertRange(v + 2, replacement);
                _matched = true;
                break;
            }
            return code;
        }

        private static bool IsBrfalse(OpCode op) => op == OpCodes.Brfalse || op == OpCodes.Brfalse_S;
    }
}
