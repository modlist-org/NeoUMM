namespace HarmonyLib
{
	/// The API Harmony 2.3 has and HarmonyX (MelonLoader's and BepInEx's 0Harmony) does not. Each such member is
	/// marked [Obsolete(HarmonyX.Missing)], so a mod built against this 0Harmony gets a warning where it would fail
	/// to load under plain MelonLoader or BepInEx. It runs under NeoUMM and UMM either way.
	///
	internal static class HarmonyX
	{
		internal const string Missing = "Not in HarmonyX: a mod using this fails to load under plain MelonLoader or BepInEx (it works under NeoUMM and UMM).";
	}
}
