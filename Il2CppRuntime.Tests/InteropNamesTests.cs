using System;
using System.IO;
using System.Linq;
using MelonLoader;
using Mono.Cecil;
using Xunit;

namespace Il2CppRuntime.Tests
{
    public class InteropNamesTests
    {
        [Theory]
        [InlineData("Il2CppTMPro", "TMPro")]
        [InlineData("Il2CppDOTween", "DOTween")]
        [InlineData("Il2Cpp", "")]
        [InlineData("Il2CppIl2CppFoo", "Il2CppFoo")]
        [InlineData("Il2CppSystem.Collections.Generic", "Il2CppSystem.Collections.Generic")]
        [InlineData("Il2Cppmscorlib", "Il2Cppmscorlib")]
        [InlineData("Il2CppMono.Security", "Il2CppMono.Security")]
        [InlineData("Il2CppMicrosoft.Win32", "Il2CppMicrosoft.Win32")]
        [InlineData("Il2CppI18N", "Il2CppI18N")]
        [InlineData("UnityEngine", "UnityEngine")]
        [InlineData("Assembly-CSharp", "Assembly-CSharp")]
        [InlineData("", "")]
        [InlineData(null, null)]
        public void MapsMelonLoaderNamesToNeoUmmNames(string melon, string neoUmm)
            => Assert.Equal(neoUmm, InteropNames.ToNeoUmm(melon));

        [Theory]
        [InlineData("Il2CppDOTween", "DOTween", true)]
        [InlineData("Unity.TextMeshPro", "Unity.TextMeshPro", true)]
        [InlineData("Assembly-CSharp", "Assembly-CSharp", true)]
        [InlineData("Il2Cppmscorlib", "Il2Cppmscorlib", true)]
        [InlineData("Il2CppNewtonsoft.Json", "Newtonsoft.Json", true)]
        [InlineData("Newtonsoft.Json", "NeoUMM.Managed.Newtonsoft.Json", false)]
        [InlineData("Il2CppInterop.Runtime", "Il2CppInterop.Runtime", false)]
        [InlineData("ClearScript.Core", "ClearScript.Core", false)]
        public void ClassifiesAssemblyReferences(string melon, string neoUmm, bool interop)
            => Assert.Equal((neoUmm, interop), InteropNames.Classify(melon, new[] { "DOTween", "Unity.TextMeshPro", "Assembly-CSharp", "Il2Cppmscorlib", "Newtonsoft.Json" }));

        [Fact]
        public void RenamesOnlyReferencesIntoTheInterop()
        {
            var module = ModuleDefinition.CreateModule("Mod", new ModuleParameters { Kind = ModuleKind.Dll });
            var tmp = new AssemblyNameReference("Unity.TextMeshPro", new Version(0, 0, 0, 0));
            var dotween = new AssemblyNameReference("Il2CppDOTween", new Version(0, 0, 0, 0));
            var corlib = new AssemblyNameReference("Il2Cppmscorlib", new Version(0, 0, 0, 0));
            var game = new AssemblyNameReference("Assembly-CSharp", new Version(0, 0, 0, 0));
            var runtime = new AssemblyNameReference("Il2CppInterop.Runtime", new Version(1, 0, 0, 0));
            var notInterop = new AssemblyNameReference("Il2CppSomeLibrary", new Version(1, 0, 0, 0));
            var json = new AssemblyNameReference("Newtonsoft.Json", new Version(13, 0, 0, 0));
            foreach (var r in new[] { tmp, dotween, corlib, game, runtime, notInterop, json })
                module.AssemblyReferences.Add(r);

            var text = new TypeReference("Il2CppTMPro", "TMP_Text", module, tmp);
            var tween = new TypeReference("Il2CppDG.Tweening", "Tween", module, dotween);
            var obj = new TypeReference("Il2CppSystem", "Object", module, corlib);
            var global = new TypeReference("Il2Cpp", "GlobalThing", module, game);
            var nested = new TypeReference("", "Inner", module, game) { DeclaringType = global };
            var objectBase = new TypeReference("Il2CppInterop.Runtime.InteropTypes", "Il2CppObjectBase", module, runtime);
            var other = new TypeReference("Il2CppSomeLibrary", "Thing", module, notInterop);
            var list = new GenericInstanceType(new TypeReference("Il2CppSystem.Collections.Generic", "List`1", module, corlib));
            list.ElementType.GenericParameters.Add(new GenericParameter(list.ElementType));
            list.GenericArguments.Add(text);

            var type = new TypeDefinition("Mod", "Holder", TypeAttributes.Public | TypeAttributes.Class, module.TypeSystem.Object);
            module.Types.Add(type);
            var token = new TypeReference("Newtonsoft.Json.Linq", "JToken", module, json);
            foreach (var (name, fieldType) in new[] { ("a", module.ImportReference(text)), ("b", tween), ("c", obj), ("d", nested), ("e", objectBase), ("f", other), ("g", list), ("h", token) })
                type.Fields.Add(new FieldDefinition(name, FieldAttributes.Public, fieldType));
            // An attribute holding typeof(Il2CppTMPro.TMP_Text), like [RegisterTypeInIl2CppWithInterfaces(typeof(...))].
            var typeRef = module.ImportReference(typeof(Type));
            var ctor = new MethodReference(".ctor", module.TypeSystem.Void, module.ImportReference(typeof(ObsoleteAttribute))) { HasThis = true };
            ctor.Parameters.Add(new ParameterDefinition(typeRef));
            var attribute = new CustomAttribute(ctor);
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(typeRef, new TypeReference("Il2CppTMPro", "TMP_InputField", module, tmp)));
            type.CustomAttributes.Add(attribute);
            var jsonAttribute = new CustomAttribute(ctor);
            jsonAttribute.ConstructorArguments.Add(new CustomAttributeArgument(typeRef, new TypeReference("Newtonsoft.Json.Converters", "StringEnumConverter", module, json)));
            type.Fields[0].CustomAttributes.Add(jsonAttribute);

            var bytes = new MemoryStream();
            module.Write(bytes);
            using var read = ModuleDefinition.ReadModule(new MemoryStream(bytes.ToArray()));
            Assert.True(InteropNames.Rename(read, new[] { "Unity.TextMeshPro", "DOTween", "Il2Cppmscorlib", "Assembly-CSharp", "Newtonsoft.Json" }) > 0);
            var renamed = new MemoryStream();
            read.Write(renamed);
            using var result = ModuleDefinition.ReadModule(new MemoryStream(renamed.ToArray()));

            var fields = result.Types.Single(t => t.Name == "Holder").Fields.ToDictionary(f => f.Name, f => f.FieldType);
            Assert.Equal("TMPro.TMP_Text", fields["a"].FullName);
            Assert.Equal("Unity.TextMeshPro", fields["a"].Scope.Name);
            Assert.Equal("DG.Tweening.Tween", fields["b"].FullName);
            Assert.Equal("DOTween", fields["b"].Scope.Name);
            Assert.Equal("Il2CppSystem.Object", fields["c"].FullName);
            Assert.Equal("GlobalThing/Inner", fields["d"].FullName);
            Assert.Equal("Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase", fields["e"].FullName);
            Assert.Equal("Il2CppSomeLibrary.Thing", fields["f"].FullName);
            Assert.Equal("Il2CppSomeLibrary", fields["f"].Scope.Name);
            Assert.Equal("Il2CppSystem.Collections.Generic.List`1<TMPro.TMP_Text>", fields["g"].FullName);
            var typeArgument = (TypeReference)result.Types.Single(t => t.Name == "Holder").CustomAttributes.Single().ConstructorArguments.Single().Value;
            Assert.Equal("TMPro.TMP_InputField", typeArgument.FullName);
            Assert.Equal("Unity.TextMeshPro", typeArgument.Scope.Name);
            Assert.DoesNotContain(result.AssemblyReferences, r => r.Name == "Il2CppDOTween");
            // The mod's own Newtonsoft.Json, not the game's interop one of that name.
            Assert.Equal("Newtonsoft.Json.Linq.JToken", fields["h"].FullName);
            Assert.Equal("NeoUMM.Managed.Newtonsoft.Json", fields["h"].Scope.Name);
            var converter = (TypeReference)result.Types.Single(t => t.Name == "Holder").Fields.Single(f => f.Name == "a").CustomAttributes.Single().ConstructorArguments.Single().Value;
            Assert.Equal("NeoUMM.Managed.Newtonsoft.Json", converter.Scope.Name);
        }

        [Fact]
        public void PrepareCachesARenamedCopyAndLeavesOtherFilesAlone()
        {
            var dir = Path.Combine(Path.GetTempPath(), "neoumm-interopnames-" + Guid.NewGuid().ToString("N"));
            var interop = Path.Combine(dir, "interop");
            var mod = Path.Combine(dir, "Mods", "Mod");
            Directory.CreateDirectory(interop);
            Directory.CreateDirectory(mod);
            try
            {
                File.WriteAllBytes(Path.Combine(interop, "Unity.TextMeshPro.dll"), new byte[0]);
                File.WriteAllBytes(Path.Combine(interop, "Newtonsoft.Json.dll"), new byte[0]);
                var withRefs = Path.Combine(mod, "Mod.dll");
                var plain = Path.Combine(mod, "Plain.dll");
                Write(withRefs, "Mod", m => new TypeReference("Il2CppTMPro", "TMP_Text", m, Add(m, "Unity.TextMeshPro")));
                Write(plain, "Plain", m => m.TypeSystem.String);

                var first = InteropNames.Prepare(withRefs, interop);
                Assert.NotEqual(withRefs, first);
                Assert.Equal(mod, Path.GetDirectoryName(first));
                Assert.EndsWith(".cache", first);
                using (var cached = ModuleDefinition.ReadModule(first))
                    Assert.Contains(cached.GetTypeReferences(), t => t.FullName == "TMPro.TMP_Text");
                Assert.Equal(first, InteropNames.Prepare(withRefs, interop));
                Assert.Equal(plain, InteropNames.Prepare(plain, interop));
                Assert.Empty(Directory.GetFiles(mod, "Plain.dll.*.cache"));

                // A library named like an interop assembly gets its own name.
                var json = Path.Combine(mod, "Newtonsoft.Json.dll");
                Write(json, "Newtonsoft.Json", m => m.TypeSystem.String);
                var renamedJson = InteropNames.Prepare(json, interop);
                Assert.NotEqual(json, renamedJson);
                using (var cached = ModuleDefinition.ReadModule(renamedJson))
                    Assert.Equal("NeoUMM.Managed.Newtonsoft.Json", cached.Assembly.Name.Name);

                // A changed file gets a new copy; the old one goes.
                File.SetLastWriteTimeUtc(withRefs, DateTime.UtcNow.AddMinutes(1));
                var second = InteropNames.Prepare(withRefs, interop);
                Assert.NotEqual(first, second);
                Assert.False(File.Exists(first));
                Assert.True(File.Exists(second));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void RenamesTypeofNextToAnEnumOfARenamedInteropAssembly()
        {
            var dir = Path.Combine(Path.GetTempPath(), "neoumm-interopnames-" + Guid.NewGuid().ToString("N"));
            var interop = Path.Combine(dir, "interop");
            var mod = Path.Combine(dir, "Mods", "Mod");
            Directory.CreateDirectory(interop);
            Directory.CreateDirectory(mod);
            try
            {
                // The game's DOTween as NeoUMM names it (DOTween.dll, DG.Tweening.Ease) and as MelonLoader does, to build the mod.
                var melonInterop = Path.Combine(dir, "melon");
                Directory.CreateDirectory(melonInterop);
                foreach (var (assemblyName, ns, target) in new[] { ("DOTween", "DG.Tweening", interop), ("Il2CppDOTween", "Il2CppDG.Tweening", melonInterop) })
                    using (var dotween = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(assemblyName, new Version(0, 0, 0, 0)), assemblyName, ModuleKind.Dll))
                    {
                        var m = dotween.MainModule;
                        var ease = new TypeDefinition(ns, "Ease", TypeAttributes.Public | TypeAttributes.Sealed, m.ImportReference(typeof(Enum)));
                        ease.Fields.Add(new FieldDefinition("value__", FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName, m.TypeSystem.Int32));
                        m.Types.Add(ease);
                        dotween.Write(Path.Combine(target, assemblyName + ".dll"));
                    }
                File.WriteAllBytes(Path.Combine(interop, "Unity.TextMeshPro.dll"), new byte[0]);

                // [Obsolete(typeof(Il2CppTMPro.TMP_Text), Il2CppDG.Tweening.Ease)]-like: a typeof next to a MelonLoader-named enum.
                var path = Path.Combine(mod, "Mod.dll");
                using var melonResolver = new DefaultAssemblyResolver();
                melonResolver.AddSearchDirectory(melonInterop);
                using (var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Mod", new Version(1, 0, 0, 0)), "Mod", new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = melonResolver }))
                {
                    var m = assembly.MainModule;
                    var easeRef = new TypeReference("Il2CppDG.Tweening", "Ease", m, Add(m, "Il2CppDOTween"), true);
                    var typeRef = m.ImportReference(typeof(Type));
                    var ctor = new MethodReference(".ctor", m.TypeSystem.Void, m.ImportReference(typeof(ObsoleteAttribute))) { HasThis = true };
                    ctor.Parameters.Add(new ParameterDefinition(typeRef));
                    ctor.Parameters.Add(new ParameterDefinition(easeRef));
                    ctor.Parameters.Add(new ParameterDefinition(m.TypeSystem.Object));
                    var attribute = new CustomAttribute(ctor);
                    attribute.ConstructorArguments.Add(new CustomAttributeArgument(typeRef, new TypeReference("Il2CppTMPro", "TMP_Text", m, Add(m, "Unity.TextMeshPro"))));
                    attribute.ConstructorArguments.Add(new CustomAttributeArgument(easeRef, 3));
                    // A boxed enum is stored with its type's name.
                    attribute.ConstructorArguments.Add(new CustomAttributeArgument(m.TypeSystem.Object, new CustomAttributeArgument(easeRef, 4)));
                    var type = new TypeDefinition("Mod", "Holder", TypeAttributes.Public | TypeAttributes.Class, m.TypeSystem.Object);
                    type.CustomAttributes.Add(attribute);
                    m.Types.Add(type);
                    assembly.Write(path);
                }

                var prepared = InteropNames.Prepare(path, interop);
                Assert.NotEqual(path, prepared);
                var blob = File.ReadAllBytes(prepared);
                Assert.False(ContainsUtf8(blob, "Il2CppTMPro"), "typeof(Il2CppTMPro.TMP_Text) was left in the attribute");
                Assert.False(ContainsUtf8(blob, "Il2CppDG"), "the boxed Il2CppDG.Tweening.Ease was left in the attribute");
                using var interopResolver = new DefaultAssemblyResolver();
                interopResolver.AddSearchDirectory(interop);
                using var result = ModuleDefinition.ReadModule(prepared, new ReaderParameters { AssemblyResolver = interopResolver });
                var args = result.Types.Single(t => t.Name == "Holder").CustomAttributes.Single().ConstructorArguments;
                Assert.Equal("TMPro.TMP_Text", ((TypeReference)args[0].Value).FullName);
                Assert.Equal("DG.Tweening.Ease", args[1].Type.FullName);
                Assert.Equal(3, args[1].Value);
                var boxed = (CustomAttributeArgument)args[2].Value;
                Assert.Equal("DG.Tweening.Ease", boxed.Type.FullName);
                Assert.Equal("DOTween", boxed.Type.Scope.Name);
                Assert.Equal(4, boxed.Value);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static bool ContainsUtf8(byte[] data, string value)
        {
            var needle = System.Text.Encoding.UTF8.GetBytes(value);
            for (var i = 0; i + needle.Length <= data.Length; i++)
                if (data.AsSpan(i, needle.Length).SequenceEqual(needle))
                    return true;
            return false;
        }

        static AssemblyNameReference Add(ModuleDefinition module, string name)
        {
            var reference = new AssemblyNameReference(name, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(reference);
            return reference;
        }

        static void Write(string path, string name, Func<ModuleDefinition, TypeReference> fieldType)
        {
            using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)), name, ModuleKind.Dll);
            var module = assembly.MainModule;
            var type = new TypeDefinition(name, "Holder", TypeAttributes.Public | TypeAttributes.Class, module.TypeSystem.Object);
            type.Fields.Add(new FieldDefinition("a", FieldAttributes.Public, fieldType(module)));
            module.Types.Add(type);
            assembly.Write(path);
        }
    }
}
