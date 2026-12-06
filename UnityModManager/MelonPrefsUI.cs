using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class UI
        {
            // In-game editor for MelonLoader's MelonPreferences. Talks to MelonLoader.dll by reflection so Mono and
            // IL2CPP share one path and MelonLoader.dll is never touched unless MelonLoader mods are running.
            internal static class MelonPrefs
            {
                const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                sealed class Api
                {
                    public readonly Assembly Assembly;
                    public readonly FieldInfo Categories;
                    public readonly FieldInfo ReflectiveCategories;
                    public readonly MethodInfo SaveAll;

                    public readonly PropertyInfo CatId, CatDisplayName, CatHidden, CatFile;
                    public readonly FieldInfo CatEntries, CatOwner;
                    public readonly MethodInfo CatSave, CatLoad;

                    public readonly PropertyInfo EntryId, EntryDisplayName, EntryDesc, EntryHidden, EntryValue, EntryDefault, EntryValidator;
                    public readonly MethodInfo EntryType, EntryReset;

                    public readonly PropertyInfo RefCatId, RefCatDisplayName, RefCatType, RefCatValue, RefCatFile;
                    public readonly FieldInfo RefCatOwner;
                    public readonly MethodInfo RefCatSave, RefCatLoad;

                    public readonly FieldInfo FilePath;
                    public readonly Type ValueRangeType;
                    public readonly PropertyInfo RangeMin, RangeMax;
                    public readonly MethodInfo ValidatorIsValid;

                    public readonly MethodInfo TomlWrite, TomlParseValue, TomlMembers, TomlGet, TomlSet;

                    public Api(Assembly asm)
                    {
                        Assembly = asm;
                        var prefs = asm.GetType("MelonLoader.MelonPreferences", false);
                        var cat = asm.GetType("MelonLoader.MelonPreferences_Category", false);
                        var entry = asm.GetType("MelonLoader.MelonPreferences_Entry", false);
                        var refCat = asm.GetType("MelonLoader.Preferences.MelonPreferences_ReflectiveCategory", false);
                        var prefFile = asm.GetType("MelonLoader.PrefFile", false);
                        var validator = asm.GetType("MelonLoader.Preferences.ValueValidator", false);
                        var toml = asm.GetType("MelonLoader.Toml", false);
                        ValueRangeType = asm.GetType("MelonLoader.Preferences.IValueRange", false);

                        Categories = prefs?.GetField("Categories", AnyStatic);
                        ReflectiveCategories = prefs?.GetField("ReflectiveCategories", AnyStatic);
                        SaveAll = prefs?.GetMethod("Save", AnyStatic, null, Type.EmptyTypes, null);

                        CatId = cat?.GetProperty("Identifier", AnyInstance);
                        CatDisplayName = cat?.GetProperty("DisplayName", AnyInstance);
                        CatHidden = cat?.GetProperty("IsHidden", AnyInstance);
                        CatFile = cat?.GetProperty("FileOrDefault", AnyInstance);
                        CatEntries = cat?.GetField("Entries", AnyInstance);
                        CatOwner = cat?.GetField("OwnerAssembly", AnyInstance);
                        CatSave = cat?.GetMethod("SaveToFile", AnyInstance, null, new[] { typeof(bool) }, null);
                        CatLoad = cat?.GetMethod("LoadFromFile", AnyInstance, null, new[] { typeof(bool) }, null);

                        EntryId = entry?.GetProperty("Identifier", AnyInstance);
                        EntryDisplayName = entry?.GetProperty("DisplayName", AnyInstance);
                        EntryDesc = entry?.GetProperty("Description", AnyInstance);
                        EntryHidden = entry?.GetProperty("IsHidden", AnyInstance);
                        EntryValue = entry?.GetProperty("BoxedValue", AnyInstance);
                        EntryDefault = entry?.GetProperty("BoxedDefaultValue", AnyInstance);
                        EntryValidator = entry?.GetProperty("Validator", AnyInstance);
                        EntryType = entry?.GetMethod("GetReflectedType", AnyInstance, null, Type.EmptyTypes, null);
                        EntryReset = entry?.GetMethod("ResetToDefault", AnyInstance, null, Type.EmptyTypes, null);

                        RefCatId = refCat?.GetProperty("Identifier", AnyInstance);
                        RefCatDisplayName = refCat?.GetProperty("DisplayName", AnyInstance);
                        RefCatType = refCat?.GetProperty("ReflectedType", AnyInstance);
                        RefCatValue = refCat?.GetProperty("CurrentValue", AnyInstance);
                        RefCatFile = refCat?.GetProperty("FileOrDefault", AnyInstance);
                        RefCatOwner = refCat?.GetField("OwnerAssembly", AnyInstance);
                        RefCatSave = refCat?.GetMethod("SaveToFile", AnyInstance, null, new[] { typeof(bool) }, null);
                        RefCatLoad = refCat?.GetMethod("LoadFromFile", AnyInstance, null, new[] { typeof(bool) }, null);

                        FilePath = prefFile?.GetField("FilePath", AnyInstance);
                        RangeMin = ValueRangeType?.GetProperty("MinValue", AnyInstance);
                        RangeMax = ValueRangeType?.GetProperty("MaxValue", AnyInstance);
                        ValidatorIsValid = validator?.GetMethod("IsValid", AnyInstance, null, new[] { typeof(object) }, null);

                        TomlWrite = toml?.GetMethod("Write", AnyStatic, null, new[] { typeof(object) }, null);
                        TomlParseValue = toml?.GetMethod("ParseValue", AnyStatic, null, new[] { typeof(string), typeof(Type) }, null);
                        TomlMembers = toml?.GetMethod("Members", AnyStatic, null, new[] { typeof(Type) }, null);
                        TomlGet = toml?.GetMethod("Get", AnyStatic, null, new[] { typeof(MemberInfo), typeof(object) }, null);
                        TomlSet = toml?.GetMethod("Set", AnyStatic, null, new[] { typeof(MemberInfo), typeof(object), typeof(object) }, null);
                    }

                    public bool Ready => Categories != null && CatEntries != null && EntryValue != null && EntryType != null;
                }

                internal sealed class CategoryView
                {
                    public string Key;
                    public string Identifier;
                    public string DisplayName;
                    public string FileName;
                    public bool IsReflective;
                    public Assembly OwnerAssembly;
                    public object Raw;
                    public List<EntryView> Entries = new List<EntryView>();
                }

                internal sealed class EntryView
                {
                    public string Key;
                    public string Identifier;
                    public string DisplayName;
                    public string Description;
                    public Type ValueType;
                    public object RawEntry;
                    public object ReflectiveOwner;
                    public MemberInfo ReflectiveMember;
                    public object Validator;
                    public bool CanReset => RawEntry != null;
                }

                sealed class Draft
                {
                    public object LastValue;
                    public string Text;
                    public bool Invalid;
                }

                static Api cachedApi;
                static string openKey;
                static string frameOpenKey;
                static string frameNextKey;
                static Dictionary<ExternalMod, List<CategoryView>> frameByMod;
                static List<CategoryView> frameUnmatched;
                static Assembly cachedFrameAsm;
                static int cachedFrameCatsFingerprint;
                static int cachedFrameModsFingerprint;
                static string cachedFrameFilter;
                static List<CategoryView> cachedAllCategories;
                static readonly List<CategoryView> singleCatScratch = new List<CategoryView>(1);
                static readonly Dictionary<string, Draft> drafts = new Dictionary<string, Draft>();
                static readonly Dictionary<string, KeyBinding> keyBindings = new Dictionary<string, KeyBinding>();

                static Api GetApi(Assembly asm)
                {
                    if (asm == null)
                        return null;
                    if (cachedApi != null && cachedApi.Assembly == asm)
                        return cachedApi.Ready ? cachedApi : null;
                    var api = new Api(asm);
                    cachedApi = api;
                    return api.Ready ? api : null;
                }

                internal static void SaveAll() => SaveAll(Melons.LoadedAssembly);

                internal static void SaveAll(Assembly asm)
                {
                    var api = GetApi(asm);
                    if (api == null || api.SaveAll == null)
                        return;
                    var cats = api.Categories.GetValue(null) as ICollection;
                    var refCats = api.ReflectiveCategories?.GetValue(null) as ICollection;
                    if ((cats == null || cats.Count == 0) && (refCats == null || refCats.Count == 0))
                        return;
                    api.SaveAll.Invoke(null, null);
                }

                internal static List<CategoryView> ReadCategories(Assembly asm, string filter)
                {
                    var result = new List<CategoryView>();
                    var api = GetApi(asm);
                    if (api == null)
                        return result;

                    var hasFilter = !string.IsNullOrEmpty(filter);

                    if (api.Categories.GetValue(null) is IList cats)
                    {
                        for (var i = 0; i < cats.Count; i++)
                        {
                            var cat = cats[i];
                            if (cat == null || (api.CatHidden?.GetValue(cat, null) is true))
                                continue;
                            var id = api.CatId?.GetValue(cat, null) as string ?? "";
                            var name = api.CatDisplayName?.GetValue(cat, null) as string;
                            if (string.IsNullOrEmpty(name))
                                name = id;
                            var catMatches = !hasFilter || Contains(name, filter) || Contains(id, filter);

                            if (!(api.CatEntries.GetValue(cat) is IList rawEntries) || rawEntries.Count == 0)
                                continue;

                            var entries = new List<EntryView>();
                            for (var j = 0; j < rawEntries.Count; j++)
                            {
                                var e = rawEntries[j];
                                if (e == null || (api.EntryHidden?.GetValue(e, null) is true))
                                    continue;
                                var eid = api.EntryId?.GetValue(e, null) as string ?? "";
                                var ename = api.EntryDisplayName?.GetValue(e, null) as string;
                                if (string.IsNullOrEmpty(ename))
                                    ename = eid;
                                if (!catMatches && !Contains(ename, filter) && !Contains(eid, filter))
                                    continue;
                                var type = api.EntryType.Invoke(e, null) as Type;
                                if (type == null)
                                    continue;
                                entries.Add(new EntryView
                                {
                                    Key = "c:" + id + "\0" + eid,
                                    Identifier = eid,
                                    DisplayName = ename,
                                    Description = api.EntryDesc?.GetValue(e, null) as string,
                                    ValueType = type,
                                    RawEntry = e,
                                    Validator = api.EntryValidator?.GetValue(e, null),
                                });
                            }
                            if (entries.Count == 0)
                                continue;

                            result.Add(new CategoryView
                            {
                                Key = "c:" + id,
                                Identifier = id,
                                DisplayName = name,
                                FileName = GetFileName(api, api.CatFile?.GetValue(cat, null)),
                                OwnerAssembly = api.CatOwner?.GetValue(cat) as Assembly,
                                Raw = cat,
                                Entries = entries,
                            });
                        }
                    }

                    if (api.ReflectiveCategories?.GetValue(null) is IList refCats && api.TomlMembers != null)
                    {
                        for (var i = 0; i < refCats.Count; i++)
                        {
                            var cat = refCats[i];
                            if (cat == null)
                                continue;
                            var id = api.RefCatId?.GetValue(cat, null) as string ?? "";
                            var name = api.RefCatDisplayName?.GetValue(cat, null) as string;
                            if (string.IsNullOrEmpty(name))
                                name = id;
                            var type = api.RefCatType?.GetValue(cat, null) as Type;
                            var owner = api.RefCatValue?.GetValue(cat, null);
                            if (type == null || owner == null)
                                continue;
                            var catMatches = !hasFilter || Contains(name, filter) || Contains(id, filter);

                            if (!(api.TomlMembers.Invoke(null, new object[] { type }) is IList members) || members.Count == 0)
                                continue;

                            var entries = new List<EntryView>();
                            for (var j = 0; j < members.Count; j++)
                            {
                                if (!(members[j] is MemberInfo member))
                                    continue;
                                if (!catMatches && !Contains(member.Name, filter))
                                    continue;
                                var mType = member is FieldInfo f ? f.FieldType : ((PropertyInfo)member).PropertyType;
                                entries.Add(new EntryView
                                {
                                    Key = "r:" + id + "\0" + member.Name,
                                    Identifier = member.Name,
                                    DisplayName = member.Name,
                                    ValueType = mType,
                                    ReflectiveOwner = owner,
                                    ReflectiveMember = member,
                                });
                            }
                            if (entries.Count == 0)
                                continue;

                            result.Add(new CategoryView
                            {
                                Key = "r:" + id,
                                Identifier = id,
                                DisplayName = name,
                                FileName = GetFileName(api, api.RefCatFile?.GetValue(cat, null)),
                                IsReflective = true,
                                OwnerAssembly = api.RefCatOwner?.GetValue(cat) as Assembly,
                                Raw = cat,
                                Entries = entries,
                            });
                        }
                    }

                    return result;
                }

                static string GetFileName(Api api, object prefFile)
                {
                    var path = prefFile != null ? api.FilePath?.GetValue(prefFile) as string : null;
                    return string.IsNullOrEmpty(path) ? null : Path.GetFileName(path);
                }

                static bool Contains(string haystack, string needle)
                    => !string.IsNullOrEmpty(haystack) && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

                static string Normalize(string text)
                {
                    if (string.IsNullOrEmpty(text))
                        return "";
                    var chars = new char[text.Length];
                    var len = 0;
                    for (var i = 0; i < text.Length; i++)
                    {
                        var c = text[i];
                        if (char.IsLetterOrDigit(c))
                            chars[len++] = char.ToLowerInvariant(c);
                    }
                    return new string(chars, 0, len);
                }

                static string ModKey(ExternalMod mod) => "m:" + (mod.Name ?? "") + "\0" + (mod.Assembly?.FullName ?? "");

                static void BuildOwnerMaps(IList<ExternalMod> mods, out Dictionary<Assembly, ExternalMod> byAssembly, out Dictionary<string, ExternalMod> byName)
                {
                    byAssembly = null;
                    byName = null;
                    if (mods == null || mods.Count == 0)
                        return;
                    byAssembly = new Dictionary<Assembly, ExternalMod>();
                    byName = new Dictionary<string, ExternalMod>(StringComparer.Ordinal);
                    for (var i = 0; i < mods.Count; i++)
                    {
                        var m = mods[i];
                        if (m.Loader != "MelonLoader")
                            continue;
                        if (m.Assembly != null && !byAssembly.ContainsKey(m.Assembly))
                            byAssembly[m.Assembly] = m;
                        var modName = Normalize(m.Name);
                        if (modName.Length > 0 && !byName.ContainsKey(modName))
                            byName[modName] = m;
                        var asmName = Normalize(m.Assembly?.GetName().Name);
                        if (asmName.Length > 0 && !byName.ContainsKey(asmName))
                            byName[asmName] = m;
                    }
                }

                static ExternalMod FindOwner(CategoryView cat, Dictionary<Assembly, ExternalMod> byAssembly, Dictionary<string, ExternalMod> byName)
                {
                    if (byAssembly == null)
                        return null;
                    if (cat.OwnerAssembly != null && byAssembly.TryGetValue(cat.OwnerAssembly, out var asmOwner))
                        return asmOwner;
                    var catId = Normalize(cat.Identifier);
                    if (catId.Length > 0 && byName.TryGetValue(catId, out var idOwner))
                        return idOwner;
                    var catName = Normalize(cat.DisplayName);
                    if (catName.Length > 0 && byName.TryGetValue(catName, out var nameOwner))
                        return nameOwner;
                    return null;
                }

                static int ComputeCategoriesFingerprint(Api api)
                {
                    unchecked
                    {
                        var h = 17;
                        if (api.Categories.GetValue(null) is IList cats)
                        {
                            h = h * 31 + cats.Count;
                            for (var i = 0; i < cats.Count; i++)
                            {
                                var cat = cats[i];
                                h = h * 31 + (cat != null ? RuntimeHelpers.GetHashCode(cat) : 0);
                                if (cat != null && api.CatEntries.GetValue(cat) is IList entries)
                                    h = h * 31 + entries.Count;
                            }
                        }
                        if (api.ReflectiveCategories?.GetValue(null) is IList refCats)
                        {
                            h = h * 31 + refCats.Count;
                            for (var i = 0; i < refCats.Count; i++)
                            {
                                var cat = refCats[i];
                                h = h * 31 + (cat != null ? RuntimeHelpers.GetHashCode(cat) : 0);
                            }
                        }
                        return h;
                    }
                }

                static int ComputeModsFingerprint(IList<ExternalMod> mods)
                {
                    if (mods == null)
                        return 0;
                    unchecked
                    {
                        var h = mods.Count;
                        for (var i = 0; i < mods.Count; i++)
                            h = h * 31 + (mods[i] != null ? RuntimeHelpers.GetHashCode(mods[i]) : 0);
                        return h;
                    }
                }

                static CategoryView FilterCategory(CategoryView cat, string filter)
                {
                    if (string.IsNullOrEmpty(filter) || Contains(cat.DisplayName, filter) || Contains(cat.Identifier, filter))
                        return cat;
                    var matched = new List<EntryView>();
                    for (var i = 0; i < cat.Entries.Count; i++)
                    {
                        var e = cat.Entries[i];
                        if (Contains(e.DisplayName, filter) || Contains(e.Identifier, filter))
                            matched.Add(e);
                    }
                    if (matched.Count == 0)
                        return null;
                    return new CategoryView
                    {
                        Key = cat.Key,
                        Identifier = cat.Identifier,
                        DisplayName = cat.DisplayName,
                        FileName = cat.FileName,
                        IsReflective = cat.IsReflective,
                        OwnerAssembly = cat.OwnerAssembly,
                        Raw = cat.Raw,
                        Entries = matched,
                    };
                }

                internal static void AssignCategories(Assembly asm, string filter, IList<ExternalMod> mods, out Dictionary<ExternalMod, List<CategoryView>> byMod, out List<CategoryView> unmatched)
                {
                    AssignFromCategories(ReadCategories(asm, null), filter, mods, out byMod, out unmatched);
                }

                static void AssignFromCategories(List<CategoryView> all, string filter, IList<ExternalMod> mods, out Dictionary<ExternalMod, List<CategoryView>> byMod, out List<CategoryView> unmatched)
                {
                    byMod = new Dictionary<ExternalMod, List<CategoryView>>();
                    unmatched = new List<CategoryView>();
                    var hasFilter = !string.IsNullOrEmpty(filter);
                    BuildOwnerMaps(mods, out var byAssembly, out var byName);

                    for (var i = 0; i < all.Count; i++)
                    {
                        var cat = all[i];
                        var owner = FindOwner(cat, byAssembly, byName);
                        if (owner != null)
                        {
                            var keep = !hasFilter || Contains(owner.Name, filter) ? cat : FilterCategory(cat, filter);
                            if (keep == null)
                                continue;
                            if (!byMod.TryGetValue(owner, out var list))
                                byMod[owner] = list = new List<CategoryView>();
                            list.Add(keep);
                        }
                        else
                        {
                            var keep = hasFilter ? FilterCategory(cat, filter) : cat;
                            if (keep != null)
                                unmatched.Add(keep);
                        }
                    }
                }

                internal static void BeginFrame(string filter, IList<ExternalMod> mods)
                {
                    frameOpenKey = openKey;
                    frameNextKey = openKey;
                    if (!Melons.Started)
                    {
                        frameByMod = null;
                        frameUnmatched = null;
                        return;
                    }
                    var api = GetApi(Melons.LoadedAssembly);
                    if (api == null)
                    {
                        frameByMod = null;
                        frameUnmatched = null;
                        return;
                    }
                    // Snapshot on Layout so mid-frame entry changes never shift control counts during Repaint.
                    if (Event.current.type == EventType.Layout || frameByMod == null)
                    {
                        var catsFp = ComputeCategoriesFingerprint(api);
                        var modsFp = ComputeModsFingerprint(mods);
                        if (frameByMod != null
                            && cachedFrameAsm == api.Assembly
                            && cachedFrameCatsFingerprint == catsFp
                            && cachedFrameModsFingerprint == modsFp
                            && string.Equals(cachedFrameFilter, filter, StringComparison.Ordinal))
                        {
                            return;
                        }
                        if (cachedAllCategories == null || cachedFrameAsm != api.Assembly || cachedFrameCatsFingerprint != catsFp)
                            cachedAllCategories = ReadCategories(api.Assembly, null);
                        AssignFromCategories(cachedAllCategories, filter, mods, out frameByMod, out frameUnmatched);
                        cachedFrameAsm = api.Assembly;
                        cachedFrameCatsFingerprint = catsFp;
                        cachedFrameModsFingerprint = modsFp;
                        cachedFrameFilter = filter;
                    }
                }

                internal static bool HasFor(ExternalMod mod)
                    => mod != null && frameByMod != null && frameByMod.TryGetValue(mod, out var list) && list.Count > 0;

                internal static bool IsOpen(ExternalMod mod) => frameOpenKey == ModKey(mod);

                internal static bool IsNextOpen(ExternalMod mod) => frameNextKey == ModKey(mod);

                internal static void SetNextOpen(ExternalMod mod, bool expanded)
                {
                    var key = ModKey(mod);
                    if (expanded != (frameNextKey == key))
                        frameNextKey = expanded ? key : null;
                }

                internal static void DrawModPanel(ExternalMod mod)
                {
                    var api = GetApi(Melons.LoadedAssembly);
                    if (api == null || frameByMod == null || !frameByMod.TryGetValue(mod, out var cats) || cats.Count == 0)
                        return;
                    DrawPanel(api, cats);
                }

                internal static void DrawUnmatched(ref int shown)
                {
                    var api = GetApi(Melons.LoadedAssembly);
                    if (api == null || frameUnmatched == null || frameUnmatched.Count == 0)
                        return;

                    GUILayout.Label("MelonPreferences", section);
                    for (var i = 0; i < frameUnmatched.Count; i++)
                    {
                        var cat = frameUnmatched[i];
                        shown++;
                        if (i > 0)
                            GUILayout.Box(GUIContent.none, divider);
                        DrawOrphanCategory(api, cat);
                    }
                }

                internal static void EndFrame()
                {
                    if (frameNextKey != frameOpenKey)
                        openKey = frameNextKey;
                }

                static void DrawOrphanCategory(Api api, CategoryView cat)
                {
                    var open = frameOpenKey == cat.Key;
                    var expanded = frameNextKey == cat.Key;

                    GUILayout.BeginHorizontal(row);
                    if (!forbidDisableMods)
                        GUILayoutUtility.GetRect(GUIContent.none, toggleSwitch);
                    GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(cat.DisplayName, modName, GUILayout.ExpandWidth(false)))
                        expanded = !expanded;
                    GUILayout.Label(cat.Entries.Count.ToString(CultureInfo.InvariantCulture), inlineMuted, GUILayout.ExpandWidth(false));
                    GUILayout.EndHorizontal();
                    GUILayout.EndVertical();
                    expanded = IconToggle(expanded, Icon.Options, T("mods.options"), chip, GUILayout.ExpandWidth(false));
                    GUILayout.EndHorizontal();

                    if (expanded != (frameNextKey == cat.Key))
                        frameNextKey = expanded ? cat.Key : null;

                    if (open)
                    {
                        singleCatScratch.Clear();
                        singleCatScratch.Add(cat);
                        DrawPanel(api, singleCatScratch);
                    }
                }

                static void DrawPanel(Api api, List<CategoryView> cats)
                {
                    GUILayout.BeginHorizontal();
                    if (!forbidDisableMods)
                        GUILayout.Space(toggleSwitch.fixedWidth + toggleSwitch.margin.right);
                    GUILayout.BeginVertical(panel);

                    var hasStandard = false;
                    var files = new List<string>();
                    for (var c = 0; c < cats.Count; c++)
                    {
                        var cat = cats[c];
                        if (!cat.IsReflective)
                            hasStandard = true;
                        if (!string.IsNullOrEmpty(cat.FileName) && !files.Contains(cat.FileName))
                            files.Add(cat.FileName);
                        if (cats.Count > 1)
                        {
                            if (c > 0)
                            {
                                GUILayout.Space(Scale(6));
                                GUILayout.Box(GUIContent.none, divider);
                                GUILayout.Space(Scale(6));
                            }
                            GUILayout.Label(cat.DisplayName, bold);
                        }
                        for (var i = 0; i < cat.Entries.Count; i++)
                            DrawEntry(api, cat.Entries[i]);
                    }

                    GUILayout.Space(Scale(6));
                    GUILayout.BeginHorizontal();
                    if (IconButton(Icon.Save, T("save"), primary, GUILayout.ExpandWidth(false)))
                    {
                        for (var c = 0; c < cats.Count; c++)
                            InvokeCategory(cats[c].IsReflective ? api.RefCatSave : api.CatSave, cats[c].Raw, true);
                    }
                    if (IconButton(Icon.Reload, T("mods.reload"), button, GUILayout.ExpandWidth(false)))
                    {
                        for (var c = 0; c < cats.Count; c++)
                        {
                            InvokeCategory(cats[c].IsReflective ? api.RefCatLoad : api.CatLoad, cats[c].Raw, true);
                            ClearDrafts(cats[c].Key);
                        }
                    }
                    if (hasStandard && IconButton(Icon.Reload, T("melon_prefs.reset_all"), button, GUILayout.ExpandWidth(false)))
                    {
                        for (var c = 0; c < cats.Count; c++)
                        {
                            if (cats[c].IsReflective)
                                continue;
                            for (var i = 0; i < cats[c].Entries.Count; i++)
                            {
                                try { api.EntryReset?.Invoke(cats[c].Entries[i].RawEntry, null); } catch { }
                            }
                            ClearDrafts(cats[c].Key);
                        }
                    }
                    GUILayout.FlexibleSpace();
                    if (files.Count > 0)
                        GUILayout.Label(string.Join(", ", files.ToArray()), inlineMuted, GUILayout.ExpandWidth(false));
                    GUILayout.EndHorizontal();

                    GUILayout.EndVertical();
                    GUILayout.EndHorizontal();
                }

                static void InvokeCategory(MethodInfo method, object target, bool printMsg)
                {
                    if (method == null || target == null)
                        return;
                    try
                    {
                        method.Invoke(target, new object[] { printMsg });
                    }
                    catch (Exception e)
                    {
                        Logger.LogException("MelonPreferences", e.InnerException ?? e);
                    }
                }

                static void DrawEntry(Api api, EntryView entry)
                {
                    var current = GetValue(api, entry);
                    var valueType = Nullable.GetUnderlyingType(entry.ValueType) ?? entry.ValueType;

                    GUILayout.BeginHorizontal();
                    GUILayout.Label(entry.DisplayName, settingLabel);

                    if (valueType == typeof(bool))
                    {
                        var val = current is bool b && b;
                        var next = GUILayout.Toggle(val, "", toggleSwitch);
                        if (next != val)
                            SetValue(api, entry, next);
                    }
                    else if (valueType == typeof(KeyCode))
                    {
                        DrawKeyCode(api, entry, current is KeyCode kc ? kc : KeyCode.None);
                    }
                    else if (valueType.IsEnum)
                    {
                        DrawEnum(api, entry, valueType, current);
                    }
                    else if (IsNumeric(valueType))
                    {
                        DrawNumeric(api, entry, valueType, current);
                    }
                    else if (valueType == typeof(string))
                    {
                        var text = current as string ?? "";
                        var edited = GUILayout.TextField(text, GUILayout.MinWidth(Scale(200)), GUILayout.ExpandWidth(true));
                        if (edited != text && IsValid(api, entry.Validator, edited))
                            SetValue(api, entry, edited);
                    }
                    else if (valueType == typeof(char))
                    {
                        var text = current is char ch ? ch.ToString() : "";
                        var edited = GUILayout.TextField(text, 1, GUILayout.Width(Scale(60)));
                        if (edited.Length == 1 && edited != text && IsValid(api, entry.Validator, edited[0]))
                            SetValue(api, entry, edited[0]);
                    }
                    else if (valueType == typeof(Color))
                    {
                        var c = current is Color col ? col : default;
                        if (DrawFloatGroup(entry.Key, new[] { "R", "G", "B", "A" }, new[] { c.r, c.g, c.b, c.a }, out var v))
                            SetValue(api, entry, new Color(v[0], v[1], v[2], v[3]));
                    }
                    else if (valueType == typeof(Color32))
                    {
                        var c = current is Color32 col ? col : default;
                        if (DrawByteGroup(entry.Key, new[] { "R", "G", "B", "A" }, new[] { c.r, c.g, c.b, c.a }, out var v))
                            SetValue(api, entry, new Color32 { r = v[0], g = v[1], b = v[2], a = v[3] });
                    }
                    else if (valueType == typeof(Vector2))
                    {
                        var vec = current is Vector2 v2 ? v2 : default;
                        if (DrawFloatGroup(entry.Key, new[] { "X", "Y" }, new[] { vec.x, vec.y }, out var v))
                            SetValue(api, entry, new Vector2(v[0], v[1]));
                    }
                    else if (valueType == typeof(Vector3))
                    {
                        var vec = current is Vector3 v3 ? v3 : default;
                        if (DrawFloatGroup(entry.Key, new[] { "X", "Y", "Z" }, new[] { vec.x, vec.y, vec.z }, out var v))
                            SetValue(api, entry, new Vector3(v[0], v[1], v[2]));
                    }
                    else if (valueType == typeof(Vector4))
                    {
                        var vec = current is Vector4 v4 ? v4 : default;
                        if (DrawFloatGroup(entry.Key, new[] { "X", "Y", "Z", "W" }, new[] { vec.x, vec.y, vec.z, vec.w }, out var v))
                            SetValue(api, entry, new Vector4(v[0], v[1], v[2], v[3]));
                    }
                    else if (valueType == typeof(Quaternion))
                    {
                        var q = current is Quaternion qv ? qv : default;
                        if (DrawFloatGroup(entry.Key, new[] { "X", "Y", "Z", "W" }, new[] { q.x, q.y, q.z, q.w }, out var v))
                            SetValue(api, entry, new Quaternion(v[0], v[1], v[2], v[3]));
                    }
                    else if (valueType == typeof(Rect))
                    {
                        var r = current is Rect rv ? rv : default;
                        if (DrawFloatGroup(entry.Key, new[] { "X", "Y", "W", "H" }, new[] { r.x, r.y, r.width, r.height }, out var v))
                            SetValue(api, entry, new Rect(v[0], v[1], v[2], v[3]));
                    }
                    else
                    {
                        DrawTomlFallback(api, entry, valueType, current);
                    }

                    if (entry.CanReset)
                    {
                        var defVal = api.EntryDefault?.GetValue(entry.RawEntry, null);
                        if (!Equals(current, defVal))
                        {
                            GUILayout.FlexibleSpace();
                            if (IconButton(Icon.Reload, T("melon_prefs.reset"), link, GUILayout.ExpandWidth(false)))
                            {
                                try { api.EntryReset?.Invoke(entry.RawEntry, null); } catch { }
                                ClearDrafts(entry.Key);
                            }
                        }
                    }

                    GUILayout.EndHorizontal();

                    if (!string.IsNullOrEmpty(entry.Description))
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Space(settingLabel.fixedWidth + settingLabel.margin.right);
                        GUILayout.Label(entry.Description, muted);
                        GUILayout.EndHorizontal();
                    }
                }

                static void DrawKeyCode(Api api, EntryView entry, KeyCode current)
                {
                    if (!keyBindings.TryGetValue(entry.Key, out var kb))
                    {
                        kb = new KeyBinding();
                        keyBindings[entry.Key] = kb;
                    }
                    if (kb.keyCode != current)
                        kb.Change(current);
                    DrawKeybindingSmart(kb, entry.DisplayName, changed =>
                    {
                        SetValue(api, entry, changed.keyCode);
                    }, true, button, GUILayout.ExpandWidth(false));
                }

                static void DrawEnum(Api api, EntryView entry, Type enumType, object current)
                {
                    var names = Enum.GetNames(enumType);
                    if (names.Length == 0)
                    {
                        DrawTomlFallback(api, entry, enumType, current);
                        return;
                    }
                    var unique = StableHash(entry.Key);
                    var isFlags = enumType.IsDefined(typeof(FlagsAttribute), false);
                    var underlying = Enum.GetUnderlyingType(enumType);
                    if (isFlags && FitsInInt32(underlying))
                    {
                        var mask = Convert.ToInt32(current ?? 0, CultureInfo.InvariantCulture);
                        PopupToggleMulti(mask, enumType, next =>
                        {
                            var val = Enum.ToObject(enumType, next);
                            if (IsValid(api, entry.Validator, val))
                                SetValue(api, entry, val);
                        }, entry.DisplayName, unique, button, GUILayout.ExpandWidth(false));
                        return;
                    }

                    var values = Enum.GetValues(enumType);
                    var index = -1;
                    for (var i = 0; i < values.Length; i++)
                    {
                        if (Equals(values.GetValue(i), current))
                        {
                            index = i;
                            break;
                        }
                    }
                    if (index < 0)
                    {
                        DrawTomlFallback(api, entry, enumType, current);
                        return;
                    }
                    PopupToggleGroup(index, names, next =>
                    {
                        var val = values.GetValue(next);
                        if (IsValid(api, entry.Validator, val))
                            SetValue(api, entry, val);
                    }, entry.DisplayName, unique, button, GUILayout.ExpandWidth(false));
                }

                static void DrawNumeric(Api api, EntryView entry, Type numType, object current)
                {
                    if (TryGetRange(api, entry.Validator, out var min, out var max))
                    {
                        var curF = Convert.ToSingle(current ?? 0, CultureInfo.InvariantCulture);
                        var clampedCur = curF < min ? min : curF > max ? max : curF;
                        var slid = Slider(clampedCur, min, max);
                        if (Math.Abs(slid - clampedCur) > 1e-6f)
                        {
                            var next = FromSlider(slid, numType, min, max);
                            SetValue(api, entry, next);
                            current = GetValue(api, entry);
                            drafts.Remove(entry.Key);
                        }
                        DrawNumberField(api, entry, entry.Key, numType, current, Scale(96));
                        return;
                    }
                    DrawNumberField(api, entry, entry.Key, numType, current, Scale(180));
                }

                static void DrawNumberField(Api api, EntryView entry, string draftKey, Type numType, object current, int width)
                {
                    var draft = GetDraft(draftKey, current, FormatNumber);
                    var edited = GUILayout.TextField(draft.Text, GUILayout.Width(width));
                    if (edited != draft.Text)
                    {
                        draft.Text = edited;
                        if (TryParseNumber(edited, numType, out var parsed) && IsValid(api, entry.Validator, parsed))
                        {
                            SetValue(api, entry, parsed);
                            draft.LastValue = GetValue(api, entry);
                            draft.Invalid = false;
                        }
                        else
                        {
                            draft.Invalid = true;
                        }
                    }
                    if (draft.Invalid)
                        IconLabel(Icon.Warning, "", inlineDanger, GUILayout.ExpandWidth(false));
                }

                static bool DrawFloatGroup(string keyPrefix, string[] labels, float[] values, out float[] result)
                {
                    result = values;
                    var changed = false;
                    var width = Scale(72);
                    for (var i = 0; i < labels.Length; i++)
                    {
                        GUILayout.Label(labels[i], inlineMuted, GUILayout.ExpandWidth(false));
                        var draft = GetDraft(keyPrefix + "\0" + labels[i], values[i], FormatNumber);
                        var edited = GUILayout.TextField(draft.Text, GUILayout.Width(width));
                        if (edited != draft.Text)
                        {
                            draft.Text = edited;
                            if (float.TryParse(edited, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && !float.IsNaN(parsed) && !float.IsInfinity(parsed))
                            {
                                values[i] = parsed;
                                draft.LastValue = parsed;
                                draft.Invalid = false;
                                changed = true;
                            }
                            else
                            {
                                draft.Invalid = true;
                            }
                        }
                    }
                    return changed;
                }

                static bool DrawByteGroup(string keyPrefix, string[] labels, byte[] values, out byte[] result)
                {
                    result = values;
                    var changed = false;
                    var width = Scale(52);
                    for (var i = 0; i < labels.Length; i++)
                    {
                        GUILayout.Label(labels[i], inlineMuted, GUILayout.ExpandWidth(false));
                        var draft = GetDraft(keyPrefix + "\0" + labels[i], values[i], FormatNumber);
                        var edited = GUILayout.TextField(draft.Text, GUILayout.Width(width));
                        if (edited != draft.Text)
                        {
                            draft.Text = edited;
                            if (byte.TryParse(edited, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                            {
                                values[i] = parsed;
                                draft.LastValue = parsed;
                                draft.Invalid = false;
                                changed = true;
                            }
                            else
                            {
                                draft.Invalid = true;
                            }
                        }
                    }
                    return changed;
                }

                static void DrawTomlFallback(Api api, EntryView entry, Type targetType, object current)
                {
                    var draft = GetDraft(entry.Key, current, v => FormatToml(api, v));
                    var edited = GUILayout.TextField(draft.Text, GUILayout.MinWidth(Scale(200)), GUILayout.ExpandWidth(true));
                    if (edited != draft.Text)
                    {
                        draft.Text = edited;
                        if (TryParseToml(api, edited, targetType, out var parsed) && IsValid(api, entry.Validator, parsed))
                        {
                            SetValue(api, entry, parsed);
                            draft.LastValue = GetValue(api, entry);
                            draft.Invalid = false;
                        }
                        else
                        {
                            draft.Invalid = true;
                        }
                    }
                    if (draft.Invalid)
                        IconLabel(Icon.Warning, "", inlineDanger, GUILayout.ExpandWidth(false));
                }

                static Draft GetDraft(string key, object current, Func<object, string> format)
                {
                    if (!drafts.TryGetValue(key, out var draft))
                    {
                        draft = new Draft { LastValue = current, Text = format(current) ?? "" };
                        drafts[key] = draft;
                    }
                    else if (!Equals(draft.LastValue, current))
                    {
                        draft.LastValue = current;
                        draft.Text = format(current) ?? "";
                        draft.Invalid = false;
                    }
                    return draft;
                }

                static void ClearDrafts(string keyPrefix)
                {
                    var toRemove = new List<string>();
                    foreach (var k in drafts.Keys)
                        if (k == keyPrefix || k.StartsWith(keyPrefix + "\0", StringComparison.Ordinal))
                            toRemove.Add(k);
                    for (var i = 0; i < toRemove.Count; i++)
                        drafts.Remove(toRemove[i]);
                }

                internal static object GetValue(Assembly asm, EntryView entry) => GetValue(GetApi(asm), entry);

                static object GetValue(Api api, EntryView entry)
                {
                    if (api == null)
                        return null;
                    try
                    {
                        if (entry.RawEntry != null)
                            return api.EntryValue.GetValue(entry.RawEntry, null);
                        return api.TomlGet?.Invoke(null, new object[] { entry.ReflectiveMember, entry.ReflectiveOwner });
                    }
                    catch
                    {
                        return null;
                    }
                }

                internal static void SetValue(Assembly asm, EntryView entry, object value) => SetValue(GetApi(asm), entry, value);

                static void SetValue(Api api, EntryView entry, object value)
                {
                    if (api == null)
                        return;
                    try
                    {
                        if (entry.RawEntry != null)
                            api.EntryValue.SetValue(entry.RawEntry, value, null);
                        else
                            api.TomlSet?.Invoke(null, new object[] { entry.ReflectiveMember, entry.ReflectiveOwner, value });
                    }
                    catch (Exception e)
                    {
                        Logger.LogException($"MelonPreferences '{entry.Identifier}'", e.InnerException ?? e);
                    }
                }

                static bool IsValid(Api api, object validator, object value)
                {
                    if (validator == null || api.ValidatorIsValid == null)
                        return true;
                    try
                    {
                        return api.ValidatorIsValid.Invoke(validator, new[] { value }) is true;
                    }
                    catch
                    {
                        return false;
                    }
                }

                internal static bool TryGetRange(Assembly asm, object validator, out float min, out float max)
                    => TryGetRange(GetApi(asm), validator, out min, out max);

                static bool TryGetRange(Api api, object validator, out float min, out float max)
                {
                    min = max = 0f;
                    if (api == null || validator == null || api.ValueRangeType == null || !api.ValueRangeType.IsInstanceOfType(validator))
                        return false;
                    try
                    {
                        var minD = Convert.ToDouble(api.RangeMin.GetValue(validator, null), CultureInfo.InvariantCulture);
                        var maxD = Convert.ToDouble(api.RangeMax.GetValue(validator, null), CultureInfo.InvariantCulture);
                        if (double.IsNaN(minD) || double.IsNaN(maxD) || double.IsInfinity(minD) || double.IsInfinity(maxD) || minD >= maxD)
                            return false;
                        if (minD < float.MinValue || maxD > float.MaxValue)
                            return false;
                        min = (float)minD;
                        max = (float)maxD;
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }

                internal static bool IsNumeric(Type type)
                    => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.Decimal;

                static bool IsInteger(Type type)
                    => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64;

                static bool FitsInInt32(Type type)
                    => Type.GetTypeCode(type) is TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32;

                internal static object FromSlider(float slid, Type targetType, float min, float max)
                {
                    var clamped = slid < min ? min : slid > max ? max : slid;
                    if (IsInteger(targetType))
                        return Convert.ChangeType(Math.Round(clamped), targetType, CultureInfo.InvariantCulture);
                    if (targetType == typeof(float))
                        return clamped;
                    return Convert.ChangeType(clamped, targetType, CultureInfo.InvariantCulture);
                }

                internal static string FormatNumber(object value)
                {
                    if (value == null)
                        return "";
                    if (value is float f)
                        return f.ToString("G7", CultureInfo.InvariantCulture);
                    if (value is double d)
                        return d.ToString("G15", CultureInfo.InvariantCulture);
                    return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                }

                internal static bool TryParseNumber(string text, Type type, out object result)
                {
                    result = null;
                    if (string.IsNullOrEmpty(text))
                        return false;
                    var inv = CultureInfo.InvariantCulture;
                    switch (Type.GetTypeCode(type))
                    {
                        case TypeCode.SByte: if (sbyte.TryParse(text, NumberStyles.Integer, inv, out var sb)) { result = sb; return true; } return false;
                        case TypeCode.Byte: if (byte.TryParse(text, NumberStyles.Integer, inv, out var b)) { result = b; return true; } return false;
                        case TypeCode.Int16: if (short.TryParse(text, NumberStyles.Integer, inv, out var s)) { result = s; return true; } return false;
                        case TypeCode.UInt16: if (ushort.TryParse(text, NumberStyles.Integer, inv, out var us)) { result = us; return true; } return false;
                        case TypeCode.Int32: if (int.TryParse(text, NumberStyles.Integer, inv, out var i)) { result = i; return true; } return false;
                        case TypeCode.UInt32: if (uint.TryParse(text, NumberStyles.Integer, inv, out var ui)) { result = ui; return true; } return false;
                        case TypeCode.Int64: if (long.TryParse(text, NumberStyles.Integer, inv, out var l)) { result = l; return true; } return false;
                        case TypeCode.UInt64: if (ulong.TryParse(text, NumberStyles.Integer, inv, out var ul)) { result = ul; return true; } return false;
                        case TypeCode.Single: if (float.TryParse(text, NumberStyles.Float, inv, out var f) && !float.IsNaN(f) && !float.IsInfinity(f)) { result = f; return true; } return false;
                        case TypeCode.Double: if (double.TryParse(text, NumberStyles.Float, inv, out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) { result = d; return true; } return false;
                        case TypeCode.Decimal: if (decimal.TryParse(text, NumberStyles.Number, inv, out var m)) { result = m; return true; } return false;
                        default: return false;
                    }
                }

                internal static string FormatToml(Assembly asm, object value) => FormatToml(GetApi(asm), value);

                static string FormatToml(Api api, object value)
                {
                    try
                    {
                        return api?.TomlWrite?.Invoke(null, new[] { value }) as string ?? "";
                    }
                    catch
                    {
                        return value?.ToString() ?? "";
                    }
                }

                internal static bool TryParseToml(Assembly asm, string text, Type type, out object result)
                    => TryParseToml(GetApi(asm), text, type, out result);

                static bool TryParseToml(Api api, string text, Type type, out object result)
                {
                    result = null;
                    if (api?.TomlParseValue == null || string.IsNullOrEmpty(text))
                        return false;
                    try
                    {
                        result = api.TomlParseValue.Invoke(null, new object[] { text, type });
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }

                static int StableHash(string text)
                {
                    unchecked
                    {
                        var h = 23;
                        for (var i = 0; i < text.Length; i++)
                            h = h * 31 + text[i];
                        return h == 0 ? 1 : h;
                    }
                }
            }
        }
    }
}
