using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace HarmonyLib
{
	internal class PatchJobs<T>
	{
		internal class Job
		{
			internal MethodBase original;
			internal T replacement;
			internal List<HarmonyMethod> prefixes = [];
			internal List<HarmonyMethod> postfixes = [];
			internal List<HarmonyMethod> transpilers = [];
			internal List<HarmonyMethod> finalizers = [];
			internal List<HarmonyMethod> innerprefixes = [];
			internal List<HarmonyMethod> innerpostfixes = [];

			internal void AddPatch(AttributePatch patch)
			{
				switch (patch.type)
				{
					case HarmonyPatchType.Prefix:
						prefixes.Add(patch.info);
						break;
					case HarmonyPatchType.Postfix:
						postfixes.Add(patch.info);
						break;
					case HarmonyPatchType.Transpiler:
					case HarmonyPatchType.ILManipulator:
						transpilers.Add(patch.info);
						break;
					case HarmonyPatchType.Finalizer:
						finalizers.Add(patch.info);
						break;
					case HarmonyPatchType.InnerPrefix:
						innerprefixes.Add(patch.info);
						break;
					case HarmonyPatchType.InnerPostfix:
						innerpostfixes.Add(patch.info);
						break;
				}
			}
		}

		internal Dictionary<MethodBase, Job> state = [];

		internal Job GetJob(MethodBase method)
		{
			if (method is null) return null;
			if (state.TryGetValue(method, out var job) is false)
			{
				job = new Job() { original = method };
				state[method] = job;
			}
			return job;
		}

		internal List<Job> GetJobs()
		{
			return [.. state.Values.Where(job =>
				job.prefixes.Count +
				job.postfixes.Count +
				job.transpilers.Count +
				job.finalizers.Count +
				job.innerprefixes.Count +
				job.innerpostfixes.Count
				> 0
			)];
		}

		internal List<T> GetReplacements() => [.. state.Values.Select(job => job.replacement)];
	}

	// AttributePatch contains all information for a patch defined by attributes
	//
	internal class AttributePatch
	{
		static readonly HarmonyPatchType[] allPatchTypes = [
			HarmonyPatchType.Prefix,
			HarmonyPatchType.Postfix,
			HarmonyPatchType.Transpiler,
			HarmonyPatchType.Finalizer,
			HarmonyPatchType.ReversePatch,
			HarmonyPatchType.InnerPrefix,
			HarmonyPatchType.InnerPostfix,
			HarmonyPatchType.ILManipulator,
		];

		internal HarmonyMethod info;
		internal HarmonyPatchType? type;

		internal static AttributePatch Create(MethodInfo patch)
		{
			if (patch is null)
				throw new NullReferenceException("Patch method cannot be null");

			var allAttributes = patch.GetCustomAttributes(true);
			var methodName = patch.Name;
			var type = GetPatchType(methodName, allAttributes);
			if (type is null)
				return null;

			if (type != HarmonyPatchType.ReversePatch && patch.IsStatic is false)
				throw new ArgumentException("Patch method " + patch.FullDescription() + " must be static");

			var list = allAttributes
				.Where(attr => attr.GetType().BaseType.FullName == PatchTools.harmonyAttributeFullName)
				.Select(attr =>
				{
					var f_info = AccessTools.Field(attr.GetType(), nameof(HarmonyAttribute.info));
					return f_info.GetValue(attr);
				})
				.Select(AccessTools.MakeDeepCopy<HarmonyMethod>)
				.ToList();
			var info = HarmonyMethod.Merge(list);
			info.method = patch;

			return new AttributePatch() { info = info, type = type };
		}

		static HarmonyPatchType? GetPatchType(string methodName, object[] allAttributes)
		{
			var harmonyAttributes = new HashSet<string>(allAttributes
				.Select(attr => attr.GetType().FullName)
				.Where(name => name.StartsWith("Harmony")));

			HarmonyPatchType? type = null;
			foreach (var patchType in allPatchTypes)
			{
				var name = patchType.ToString();
				if (name == methodName || harmonyAttributes.Contains($"HarmonyLib.Harmony{name}"))
				{
					type = patchType;
					break;
				}
			}
			return type;
		}

		// HarmonyX semantics: several complete [HarmonyPatch] targets on one method patch each target, sharing the
		// method's other Harmony attributes. Harmony 2 merged them, so only the last target counted.
		internal static List<AttributePatch> CreateAll(MethodInfo patch, bool collectIncomplete)
		{
			var single = Create(patch);
			if (single is null)
				return [];

			var infos = patch.GetCustomAttributes(true)
				.Where(attr => attr.GetType().BaseType.FullName == PatchTools.harmonyAttributeFullName)
				.Select(attr => AccessTools.MakeDeepCopy<HarmonyMethod>(AccessTools.Field(attr.GetType(), nameof(HarmonyAttribute.info)).GetValue(attr)))
				.ToList();
			bool Complete(HarmonyMethod m) => (collectIncomplete || m.declaringType is not null) && m.methodName is not null;
			static bool Same(HarmonyMethod a, HarmonyMethod b) => a.declaringType == b.declaringType && a.methodName == b.methodName
				&& (a.argumentTypes ?? []).SequenceEqual(b.argumentTypes ?? []);

			var incomplete = infos.Where(m => !Complete(m)).ToList();
			var shared = HarmonyMethod.Merge(incomplete);
			var targets = infos.Where(m => Complete(m) && !Same(m, shared)).ToList();
			if (targets.Count <= 1)
				return [single];
			return [.. targets.Select(target =>
			{
				var info = HarmonyMethod.Merge([.. incomplete, target]);
				info.method = patch;
				return new AttributePatch { info = info, type = single.type };
			})];
		}
	}
}
