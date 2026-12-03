using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using NeoUMM.Il2Cpp.Bootstrap;
using Xunit;

namespace Il2CppBootstrap.Tests
{
    public sealed class InteropSpanFixerRound2Tests
    {
        [Fact]
        public void InteropSpanFixer_WidensShortBranchesWhenInsertingInstructions()
        {
            using var module = ModuleDefinition.CreateModule("BranchProbe", ModuleKind.Dll);
            var il2cppCorlib = new AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(il2cppCorlib);
            var il2cppObject = new TypeReference("Il2CppSystem", "Object", module, il2cppCorlib);
            var debug = new TypeReference("UnityEngine", "Debug", module, il2cppCorlib);
            var log = new MethodReference("Log", module.TypeSystem.Void, debug);
            log.Parameters.Add(new ParameterDefinition(il2cppObject));

            var type = new TypeDefinition("Probe", "Branches", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);
            var method = new MethodDefinition("LongSpan", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
            type.Methods.Add(method);

            var il = method.Body.GetILProcessor();
            var target = il.Create(OpCodes.Ret);
            // br.s spanning 125 bytes before insertion, pushed past +127 bytes once StringToIl2Cpp (5 bytes) is inserted.
            il.Emit(OpCodes.Br_S, target);
            il.Emit(OpCodes.Ldstr, "hello");
            il.Emit(OpCodes.Call, log);
            for (int i = 0; i < 115; i++)
                il.Emit(OpCodes.Nop);
            il.Append(target);

            Assert.Equal((1, 0, 0), InteropSpanFixer.FixModule(module));
            Assert.Equal(OpCodes.Br, method.Body.Instructions[0].OpCode);

            // Round-trip through Cecil writer/reader to verify the branch offset does not wrap negative.
            using var ms = new MemoryStream();
            module.Write(ms);
            ms.Position = 0;
            using var reread = ModuleDefinition.ReadModule(ms);
            var rereadMethod = reread.GetType("Probe.Branches").Methods.Single(m => m.Name == "LongSpan");
            var first = rereadMethod.Body.Instructions[0];
            Assert.Equal(OpCodes.Br, first.OpCode);
            Assert.Same(rereadMethod.Body.Instructions[^1], first.Operand);
        }

        [Fact]
        public void InteropSpanFixer_SkipsNonBlittableReferenceTypeArraySpans()
        {
            using var module = ModuleDefinition.CreateModule("RefSpanProbe", ModuleKind.Dll);
            var il2cppCorlib = new AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            var interopRuntime = new AssemblyNameReference("Il2CppInterop.Runtime", new Version(1, 0, 0, 0));
            module.AssemblyReferences.Add(il2cppCorlib);
            module.AssemblyReferences.Add(interopRuntime);

            var il2cppSpan = new TypeReference("Il2CppSystem", "Span`1", module, il2cppCorlib, true);
            il2cppSpan.GenericParameters.Add(new GenericParameter("T", il2cppSpan));
            var il2cppArrayBase = new TypeReference("Il2CppInterop.Runtime.InteropTypes.Arrays", "Il2CppArrayBase`1", module, interopRuntime);
            il2cppArrayBase.GenericParameters.Add(new GenericParameter("T", il2cppArrayBase));

            var spanOfString = new GenericInstanceType(il2cppSpan);
            spanOfString.GenericArguments.Add(module.TypeSystem.String);
            var arrayOfString = new GenericInstanceType(il2cppArrayBase);
            arrayOfString.GenericArguments.Add(module.TypeSystem.String);

            var spanCtor = new MethodReference(".ctor", module.TypeSystem.Void, spanOfString) { HasThis = true };
            spanCtor.Parameters.Add(new ParameterDefinition(arrayOfString));

            var type = new TypeDefinition("Probe", "RefSpans", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);
            var method = new MethodDefinition("SpanOfStrings", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
            method.Parameters.Add(new ParameterDefinition(arrayOfString));
            var il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, spanCtor);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            type.Methods.Add(method);

            Assert.Equal((0, 1, 0), InteropSpanFixer.FixModule(module));
            Assert.Equal(OpCodes.Newobj, method.Body.Instructions[1].OpCode);
        }

        [Fact]
        public void InteropSpanFixer_DoesNotRewriteAcrossConditionalBranch()
        {
            using var module = ModuleDefinition.CreateModule("CondBranchProbe", ModuleKind.Dll);
            var il2cppCorlib = new AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(il2cppCorlib);
            var il2cppObject = new TypeReference("Il2CppSystem", "Object", module, il2cppCorlib);
            var debug = new TypeReference("UnityEngine", "Debug", module, il2cppCorlib);
            var log = new MethodReference("Log", module.TypeSystem.Void, debug);
            log.Parameters.Add(new ParameterDefinition(il2cppObject));

            var type = new TypeDefinition("Probe", "CondBranches", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
            module.Types.Add(type);
            var acceptString = new MethodDefinition("AcceptString", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
            acceptString.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
            acceptString.Body.GetILProcessor().Emit(OpCodes.Ret);
            type.Methods.Add(acceptString);

            var method = new MethodDefinition("BranchWithStringOnStack", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            type.Methods.Add(method);

            var il = method.Body.GetILProcessor();
            var useStr = il.Create(OpCodes.Call, acceptString);
            il.Emit(OpCodes.Ldstr, "x");
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse_S, useStr);
            il.Emit(OpCodes.Call, log);
            il.Emit(OpCodes.Ret);
            il.Append(useStr);
            il.Emit(OpCodes.Ret);

            Assert.Equal((0, 0, 0), InteropSpanFixer.FixModule(module));
            Assert.DoesNotContain(method.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "StringToIl2Cpp");
        }
    }
}
