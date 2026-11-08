using System;
using System.Reflection;
using System.Reflection.Emit;

namespace HarmonyLib
{
	/// A <see cref="DynamicMethod"/> that Harmony emits into directly. Replaces MonoMod's DynamicMethodDefinition
	/// for methods built from scratch: that records the IL into a Cecil body and replays it into a DynamicMethod
	/// on Generate(), which was the largest part of Harmony's patching time on Mono. The result is the same
	/// kind of DynamicMethod MonoMod produced.
	///
	internal sealed class DirectMethod
	{
		// Mono's DynamicMethod constructor rejects by-ref return types (FieldRefAccess needs them),
		// so like MonoMod the method is created returning void and the field is set afterwards.
		static readonly FieldInfo returnTypeField = typeof(DynamicMethod).GetField("returnType", BindingFlags.Instance | BindingFlags.NonPublic)
			?? typeof(DynamicMethod).GetField("_returnType", BindingFlags.Instance | BindingFlags.NonPublic)
			?? typeof(DynamicMethod).GetField("m_returnType", BindingFlags.Instance | BindingFlags.NonPublic);

		readonly DynamicMethod method;

		internal DirectMethod(string name, Type returnType, Type[] parameterTypes)
		{
			returnType ??= typeof(void);
			var setLater = returnTypeField is not null;
			method = new DynamicMethod(name, setLater ? typeof(void) : returnType, parameterTypes ?? [], typeof(DirectMethod), true);
			if (setLater)
				returnTypeField.SetValue(method, returnType);
		}

		// position is 1 for the first parameter.
		internal void DefineParameter(int position, ParameterAttributes attributes, string name) => method.DefineParameter(position, attributes, name);

		internal ILGenerator GetILGenerator() => method.GetILGenerator();

		internal MethodInfo Generate() => method;
	}
}
