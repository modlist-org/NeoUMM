#if IL2CPP
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace UnityModManagerNet
{
    /// <summary>
    /// IMGUI members an IL2CPP game stripped and Il2CppInterop could not restore. Il2CppInterop never restores
    /// constructors or fields of types the game kept, and turns bodies it can't translate into stubs that throw
    /// "Method unstripping failed". Each such member is replaced here, only where the game actually lacks it, so
    /// GUILayout works for the manager and for mods.
    /// </summary>
    static class Il2CppCompat
    {
        const string UnstripFailed = "Method unstripping failed";

        public static bool IsStripped(Exception e) =>
            e is MissingMemberException || e is TypeLoadException || e is NotSupportedException && e.Message == UnstripFailed;

        static bool applied;
        static Harmony harmony;

        public static void Apply()
        {
            if (applied)
                return;
            applied = true;
            harmony = new Harmony("UnityModManager.Il2CppCompat");
            int count = 0;

            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            MethodInfo M(Type t, string name, params Type[] args) => t?.GetMethod(name, all, null, args, null);
            var options = typeof(Il2CppReferenceArray<GUILayoutOption>);

            // Il2CppInterop boxes these values as .NET objects and hands them to the game as IL2CPP ones, which crashes it.
            foreach (var (name, type) in new[] { ("MinWidth", typeof(float)), ("MaxWidth", typeof(float)), ("MinHeight", typeof(float)), ("MaxHeight", typeof(float)), ("ExpandWidth", typeof(bool)), ("ExpandHeight", typeof(bool)) })
                count += Replace(M(typeof(GUILayout), name, type), name + "Prefix", always: true);

            // Stubs that throw: replaced in place.
            count += Replace(M(typeof(GUILayoutGroup), "GetNext"), nameof(GetNextPrefix));
            count += Replace(M(typeof(GUILayoutGroup), "GetLast"), nameof(GetLastPrefix));
            count += Replace(M(typeof(GUILayoutGroup), "PeekNext"), nameof(PeekNextPrefix));
            count += Replace(M(typeof(GUILayoutGroup), "Add", typeof(GUILayoutEntry)), nameof(AddPrefix));
            getUnbalanced = M(typeof(GUILayoutUtility), "get_unbalancedgroupscount");
            setUnbalanced = M(typeof(GUILayoutUtility), "set_unbalancedgroupscount", typeof(int));
            var unbalancedCount = Replace(getUnbalanced, nameof(GetUnbalancedPrefix))
                + Replace(setUnbalanced, nameof(SetUnbalancedPrefix));
            unbalancedPatched = unbalancedCount > 0;
            count += unbalancedCount;
            count += Replace(M(typeof(GUILayoutUtility), "DoGetRect", typeof(GUIContent), typeof(GUIStyle), options), nameof(DoGetRectContentPrefix));
            count += Replace(M(typeof(GUILayout), "Space", typeof(float)), nameof(SpacePrefix));
            count += Replace(M(typeof(GUILayout), "FlexibleSpace"), nameof(FlexibleSpacePrefix));
            count += Replace(M(typeof(GUI), "BeginScrollView", typeof(Rect), typeof(Vector2), typeof(Rect), typeof(bool), typeof(bool), typeof(GUIStyle), typeof(GUIStyle), typeof(GUIStyle)), nameof(BeginScrollViewPrefix));
            count += Replace(M(typeof(GUI), "EndScrollView", typeof(bool)), nameof(EndScrollViewPrefix));
            count += Replace(M(typeof(GUI), "Slider", typeof(Rect), typeof(float), typeof(float), typeof(float), typeof(float), typeof(GUIStyle), typeof(GUIStyle), typeof(bool), typeof(int), typeof(GUIStyle)), nameof(SliderPrefix));
            count += Replace(M(typeof(GUI), "Scroller", typeof(Rect), typeof(float), typeof(float), typeof(float), typeof(float), typeof(GUIStyle), typeof(GUIStyle), typeof(GUIStyle), typeof(GUIStyle), typeof(bool)), nameof(ScrollerPrefix));
            count += Replace(M(typeof(GUIStateObjects), "GetStateObject", typeof(Il2CppSystem.Type), typeof(int)), nameof(GetStateObjectPrefix));
            count += Replace(M(typeof(GUIStateObjects), "QueryStateObject", typeof(Il2CppSystem.Type), typeof(int)), nameof(QueryStateObjectPrefix));
            count += Replace(M(typeof(TextEditor), "get_m_HasFocus"), nameof(GetHasFocusPrefix));
            count += Replace(M(typeof(TextEditor), "set_m_HasFocus", typeof(bool)), nameof(SetHasFocusPrefix));
            count += Replace(M(typeof(TextEditor), "SaveBackup"), nameof(SaveBackupPrefix));
            count += Replace(M(typeof(TextEditor), "Undo"), nameof(UndoPrefix));
            count += Replace(M(typeof(GUIContent), "Temp", typeof(Il2CppStringArray)), nameof(TempTextsPrefix));
            count += Replace(M(typeof(GUIContent), "Temp", typeof(Il2CppReferenceArray<Texture>)), nameof(TempImagesPrefix));
            count += Replace(M(typeof(GUILayout), "Toolbar", typeof(int), typeof(Il2CppReferenceArray<GUIContent>), typeof(Il2CppStructArray<bool>), typeof(GUIStyle), typeof(GUIStyle),
                typeof(GUIStyle), typeof(GUIStyle), typeof(GUI.ToolbarButtonSize), options), nameof(LayoutToolbarPrefix));
            count += Replace(M(typeof(GUI), "DoButtonGrid", typeof(Rect), typeof(int), typeof(Il2CppReferenceArray<GUIContent>), typeof(Il2CppStringArray), typeof(int), typeof(GUIStyle),
                typeof(GUIStyle), typeof(GUIStyle), typeof(GUIStyle), typeof(GUI.ToolbarButtonSize), typeof(Il2CppStructArray<bool>)), nameof(DoButtonGridPrefix));

            // Bodies that reference stripped constructors fail to compile, so they can't be patched; their callers are
            // pointed at a replacement with the same signature instead.
            count += Redirect(M(typeof(GUILayoutUtility), "BeginLayoutGroup", typeof(GUIStyle), options, typeof(Il2CppSystem.Type)), nameof(BeginLayoutGroup));
            count += Redirect(M(typeof(GUILayoutUtility), "DoGetRect", typeof(float), typeof(float), typeof(float), typeof(float), typeof(GUIStyle), options), nameof(DoGetRect));
            count += Redirect(M(typeof(GUILayout), "DoWindow", typeof(int), typeof(Rect), typeof(GUI.WindowFunction), typeof(GUIContent), typeof(GUIStyle), options), nameof(DoWindow));
            count += Redirect(M(typeof(GUILayoutUtility), "BeginLayoutArea", typeof(GUIStyle), typeof(Il2CppSystem.Type)), nameof(BeginLayoutArea));
            count += Replace(M(typeof(GUILayout), "BeginArea", typeof(Rect), typeof(GUIContent), typeof(GUIStyle)), nameof(BeginAreaPrefix));
            count += Redirect(M(typeof(GUI).Assembly.GetType("UnityEngine.GUIGridSizer"), "GetRect", typeof(Il2CppReferenceArray<GUIContent>), typeof(int), typeof(GUIStyle), options), nameof(GridRect));
            count += Redirect(M(typeof(GUILayoutUtility), "DoGetAspectRect", typeof(float), options), nameof(DoGetAspectRect));
            // Unity 6 passes strings to the engine as spans, which Il2CppInterop can't pin.
            count += Redirect(M(typeof(GUI), "SetNextControlName", typeof(string)), nameof(SetNextControlName));
            count += Redirect(M(typeof(GUI), "FocusControl", typeof(string)), nameof(FocusControl));
            count += Redirect(M(typeof(GUI), "Internal_SetTooltip", typeof(string)), nameof(SetTooltip));

            PatchRedirectedCallers();

            if (count > 0)
                UnityModManager.Logger.Log($"Restored {count} IMGUI members this game stripped.");
        }

        // A managed body Il2CppInterop generated, rather than a call into the game's own code.
        static bool IsUnstripped(MethodInfo method) =>
            method != null && Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method) == null;

        static bool IsFailedStub(MethodInfo method)
        {
            if (!IsUnstripped(method))
                return false;
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il == null)
                return false;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x72) // ldstr
                    continue;
                try
                {
                    if (method.Module.ResolveString(BitConverter.ToInt32(il, i + 1)) == UnstripFailed)
                        return true;
                }
                catch (ArgumentException)
                {
                }
            }
            return false;
        }

        static MethodInfo Own(string name) => typeof(Il2CppCompat).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);

        static int Replace(MethodInfo original, string prefix, bool always = false)
        {
            try
            {
                if (always ? !IsUnstripped(original) : !IsFailedStub(original))
                    return 0;
                harmony.Patch(original, new HarmonyMethod(Own(prefix)));
                return 1;
            }
            catch (Exception e)
            {
                Warn(original, e);
                return 0;
            }
        }

        static readonly Dictionary<MethodBase, MethodInfo> redirects = new Dictionary<MethodBase, MethodInfo>();
        static readonly Dictionary<(Module, int), MethodInfo> redirectsByToken = new Dictionary<(Module, int), MethodInfo>();

        static int Redirect(MethodInfo original, string replacement)
        {
            try
            {
                if (!IsUnstripped(original))
                    return 0;
                try
                {
                    RuntimeHelpers.PrepareMethod(original.MethodHandle);
                    return 0;
                }
                catch (Exception e) when (e is MissingMemberException || e is TypeLoadException || e is BadImageFormatException)
                {
                }

                var target = Own(replacement);
                redirects[original] = target;
                redirectsByToken[(original.Module, original.MetadataToken)] = target;
                return 1;
            }
            catch (Exception e)
            {
                Warn(original, e);
                return 0;
            }
        }

        static IEnumerable<CodeInstruction> RedirectTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var code in instructions)
            {
                if (code.operand is MethodBase called && redirectsByToken.TryGetValue((called.Module, called.MetadataToken), out var target))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = target;
                }
                yield return code;
            }
        }

        static Dictionary<short, OpCode> opcodes;

        static readonly HashSet<Assembly> scannedAssemblies = new HashSet<Assembly>();
        static string interopDir;

        // Patches every method that calls a redirected one: in the redirected methods' assemblies, in this one, and in
        // mods (any non-interop assembly using IMGUI), including those loaded later.
        static void PatchRedirectedCallers()
        {
            if (redirects.Count == 0)
                return;
            opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(f => (OpCode)f.GetValue(null)).ToDictionary(o => o.Value);
            interopDir = DirectoryOf(typeof(GUI).Assembly);
            AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
            {
                try
                {
                    if (IsModAssembly(args.LoadedAssembly))
                        PatchCallers(args.LoadedAssembly);
                }
                catch (Exception e)
                {
                    Warn(null, e);
                }
            };
            foreach (var assembly in redirects.Keys.Select(m => m.Module.Assembly).Append(typeof(Il2CppCompat).Assembly)
                .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(IsModAssembly)).Distinct().ToList())
                PatchCallers(assembly);
        }

        static string DirectoryOf(Assembly assembly)
        {
            try
            {
                return string.IsNullOrEmpty(assembly.Location) ? null : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(assembly.Location));
            }
            catch (Exception)
            {
                return null;
            }
        }

        static bool IsModAssembly(Assembly assembly)
        {
            if (assembly.IsDynamic || assembly == typeof(Il2CppCompat).Assembly)
                return false;
            var dir = DirectoryOf(assembly);
            if (dir != null && string.Equals(dir, interopDir, StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                return assembly.GetReferencedAssemblies().Any(a => a.Name == "UnityEngine.IMGUIModule");
            }
            catch (Exception)
            {
                return false;
            }
        }

        static void PatchCallers(Assembly assembly)
        {
            lock (scannedAssemblies)
            {
                if (!scannedAssemblies.Add(assembly))
                    return;
            }
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types.Where(t => t != null).ToArray();
            }
            var transpiler = new HarmonyMethod(Own(nameof(RedirectTranspiler)));
            var tokenCacheByModule = new Dictionary<Module, Dictionary<int, bool>>();
            foreach (var type in types)
            {
                if (type == typeof(Il2CppCompat) || type.ContainsGenericParameters)
                    continue;
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (method.IsAbstract || method.ContainsGenericParameters || redirects.ContainsKey(method) || !CallsRedirected(method, tokenCacheByModule))
                        continue;
                    try
                    {
                        harmony.Patch(method, transpiler: transpiler);
                    }
                    catch (Exception e)
                    {
                        Warn(method, e);
                    }
                }
            }
        }

        static bool CallsRedirected(MethodInfo method, Dictionary<Module, Dictionary<int, bool>> tokenCacheByModule)
        {
            byte[] il;
            try
            {
                il = method.GetMethodBody()?.GetILAsByteArray();
            }
            catch (Exception)
            {
                return false;
            }
            if (il == null)
                return false;
            var module = method.Module;
            if (!tokenCacheByModule.TryGetValue(module, out var tokenCache))
                tokenCacheByModule[module] = tokenCache = new Dictionary<int, bool>();
            for (int i = 0; i < il.Length;)
            {
                short value = il[i++];
                if (value == 0xFE && i < il.Length)
                    value = (short)(0xFE00 | il[i++]);
                if (!opcodes.TryGetValue(value, out var op))
                    return false;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        i += 1;
                        break;
                    case OperandType.InlineVar:
                        i += 2;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        i += 8;
                        break;
                    case OperandType.InlineSwitch:
                        i += 4 + 4 * BitConverter.ToInt32(il, i);
                        break;
                    case OperandType.InlineMethod:
                        var token = BitConverter.ToInt32(il, i);
                        if (!tokenCache.TryGetValue(token, out var isRedirected))
                        {
                            // Generated bodies call even their own module through member references, so tokens are resolved.
                            try
                            {
                                isRedirected = module.ResolveMethod(token) is MethodInfo called && redirects.ContainsKey(called);
                            }
                            catch (Exception)
                            {
                                isRedirected = false;
                            }
                            tokenCache[token] = isRedirected;
                        }
                        if (isRedirected)
                            return true;
                        i += 4;
                        break;
                    default:
                        i += 4;
                        break;
                }
            }
            return false;
        }

        static void Warn(MethodInfo method, Exception e) =>
            UnityModManager.Logger.Log($"Can't replace stripped {method?.DeclaringType?.Name}.{method?.Name} ({e.GetType().Name}: {e.Message}).", "[Manager] [Warning] ");

        #region GUILayoutGroup / GUILayoutUtility

        static int unbalancedGroups;

        static bool GetUnbalancedPrefix(ref int __result)
        {
            __result = unbalancedGroups;
            return false;
        }

        static bool SetUnbalancedPrefix(int value)
        {
            unbalancedGroups = value;
            return false;
        }

        static bool AddPrefix(GUILayoutGroup __instance, GUILayoutEntry e)
        {
            __instance.entries.Add(e);
            return false;
        }

        static string CursorError(GUILayoutGroup group) =>
            $"Getting control {group.m_Cursor}'s position in a group with only {group.entries.Count} controls when doing {Event.current.rawType}";

        static bool GetNextPrefix(GUILayoutGroup __instance, ref GUILayoutEntry __result)
        {
            var entries = __instance.entries;
            int cursor = __instance.m_Cursor;
            if (cursor < entries.Count)
            {
                __result = entries[cursor];
                __instance.m_Cursor = cursor + 1;
                return false;
            }
            if (Event.current.type == EventType.Repaint)
                throw new ArgumentException(CursorError(__instance) + "\nAborting");
            __result = GUILayoutGroup.none;
            return false;
        }

        static bool PeekNextPrefix(GUILayoutGroup __instance, ref Rect __result)
        {
            var entries = __instance.entries;
            int cursor = __instance.m_Cursor;
            if (cursor < entries.Count)
            {
                __result = entries[cursor].rect;
                return false;
            }
            if (Event.current.type == EventType.Repaint)
                throw new ArgumentException(CursorError(__instance) + "\nAborting");
            __result = GUILayoutEntry.kDummyRect;
            return false;
        }

        static bool GetLastPrefix(GUILayoutGroup __instance, ref Rect __result)
        {
            var entries = __instance.entries;
            int cursor = __instance.m_Cursor;
            __result = GUILayoutEntry.kDummyRect;
            if (cursor > 0 && cursor <= entries.Count)
                __result = entries[cursor - 1].rect;
            else if (Event.current.type == EventType.Repaint)
                Debug.LogError(cursor == 0 ? "You cannot call GetLast immediately after beginning a group." : CursorError(__instance));
            return false;
        }

        static MethodInfo getUnbalanced, setUnbalanced;
        static bool unbalancedPatched;

        static void IncrementUnbalancedGroups()
        {
            if (unbalancedPatched)
                unbalancedGroups++;
            else if (getUnbalanced != null && setUnbalanced != null)
                setUnbalanced.Invoke(null, new object[] { (int)getUnbalanced.Invoke(null, null) + 1 });
        }

        static GUILayoutGroup BeginLayoutGroup(GUIStyle style, Il2CppReferenceArray<GUILayoutOption> options, Il2CppSystem.Type layoutType)
        {
            IncrementUnbalancedGroups();
            var current = GUILayoutUtility.current;
            GUILayoutGroup group;
            var type = Event.current.type;
            if (type == EventType.Layout || type == EventType.Used)
            {
                group = GUILayoutUtility.CreateGUILayoutGroupInstanceOfType(layoutType);
                group.style = style;
                if (options != null)
                    group.ApplyOptions(options);
                current.topLevel.Add(group);
            }
            else
            {
                group = current.topLevel.GetNext()?.TryCast<GUILayoutGroup>();
                if (group == null)
                    throw new ArgumentException("GUILayout: Mismatched LayoutGroup." + type);
                group.ResetCursor();
            }
            current.layoutGroups.Push(group);
            current.topLevel = group;
            return group;
        }

        static GUILayoutGroup BeginLayoutArea(GUIStyle style, Il2CppSystem.Type layoutType)
        {
            IncrementUnbalancedGroups();
            var current = GUILayoutUtility.current;
            GUILayoutGroup group;
            var type = Event.current.type;
            if (type == EventType.Layout || type == EventType.Used)
            {
                group = GUILayoutUtility.CreateGUILayoutGroupInstanceOfType(layoutType);
                group.style = style;
                current.windows.Add(group);
            }
            else
            {
                group = current.windows.GetNext()?.TryCast<GUILayoutGroup>();
                if (group == null)
                    throw new ArgumentException("GUILayout: Mismatched LayoutGroup." + type);
                group.ResetCursor();
            }
            current.layoutGroups.Push(group);
            current.topLevel = group;
            return group;
        }

        static bool BeginAreaPrefix(Rect screenRect, GUIContent content, GUIStyle style)
        {
            var group = BeginLayoutArea(style, Il2CppType.Of<GUILayoutGroup>());
            if (Event.current.type == EventType.Layout)
            {
                group.resetCoords = true;
                group.minWidth = group.maxWidth = screenRect.width;
                group.minHeight = group.maxHeight = screenRect.height;
                group.rect = Rect.MinMaxRect(screenRect.xMin, screenRect.yMin, group.rect.xMax, group.rect.yMax);
            }
            GUI.BeginGroup(group.rect, content, style);
            return false;
        }

        static GUILayoutEntry NewEntry(float minWidth, float maxWidth, float minHeight, float maxHeight, GUIStyle style, Il2CppReferenceArray<GUILayoutOption> options)
        {
            var entry = new GUILayoutEntry(minWidth, maxWidth, minHeight, maxHeight, style);
            if (options != null)
                entry.ApplyOptions(options);
            return entry;
        }

        static Rect DoGetRect(float minWidth, float maxWidth, float minHeight, float maxHeight, GUIStyle style, Il2CppReferenceArray<GUILayoutOption> options)
        {
            switch (Event.current.type)
            {
                case EventType.Layout:
                    GUILayoutUtility.current.topLevel.Add(NewEntry(minWidth, maxWidth, minHeight, maxHeight, style, options));
                    return new Rect(0, 0, maxWidth, maxHeight);
                case EventType.Used:
                    return GUILayoutUtility.kDummyRect;
                default:
                    return GUILayoutUtility.current.topLevel.GetNext().rect;
            }
        }

        static bool DoGetRectContentPrefix(GUIContent content, GUIStyle style, Il2CppReferenceArray<GUILayoutOption> options, ref Rect __result)
        {
            switch (Event.current.type)
            {
                case EventType.Layout:
                    GUILayoutEntry entry;
                    if (style.isHeightDependantOnWidth && WordWrapEntry.TryCreate(style, content, options, out var wrap))
                    {
                        entry = wrap;
                    }
                    else
                    {
                        var constraints = Vector2.zero;
                        if (options != null)
                        {
                            for (int i = 0; i < options.Length; i++)
                            {
                                var option = options[i];
                                if (option.type == GUILayoutOption.Type.maxHeight)
                                    constraints.y = option.value.Unbox<float>();
                                else if (option.type == GUILayoutOption.Type.maxWidth)
                                    constraints.x = option.value.Unbox<float>();
                            }
                        }
                        var size = style.CalcSizeWithConstraints(content, constraints);
                        size.x = Mathf.Ceil(size.x);
                        size.y = Mathf.Ceil(size.y);
                        entry = NewEntry(size.x, size.x, size.y, size.y, style, options);
                    }
                    GUILayoutUtility.current.topLevel.Add(entry);
                    __result = GUILayoutUtility.kDummyRect;
                    break;
                case EventType.Used:
                    __result = GUILayoutUtility.kDummyRect;
                    break;
                default:
                    __result = GUILayoutUtility.current.topLevel.GetNext().rect;
                    break;
            }
            return false;
        }

        /// <summary>
        /// A label whose height depends on the width layout gives it (GUIWordWrapSizer, which the game stripped). An
        /// injected subclass, so the game's native layout code calls its CalcWidth/CalcHeight.
        /// </summary>
        public sealed class WordWrapEntry : GUILayoutEntry
        {
            static bool? registered;

            GUIContent content;
            float forcedMinHeight, forcedMaxHeight;

            public WordWrapEntry(IntPtr pointer) : base(pointer) { }

            public WordWrapEntry() : base(ClassInjector.DerivedConstructorPointer<WordWrapEntry>())
            {
                ClassInjector.DerivedConstructorBody(this);
            }

            [HideFromIl2Cpp]
            public static bool TryCreate(GUIStyle style, GUIContent content, Il2CppReferenceArray<GUILayoutOption> options, out GUILayoutEntry result)
            {
                result = null;
                if (!Register<WordWrapEntry>(ref registered, "Wrapped labels will not wrap"))
                    return false;

                // The native constructor never runs for an injected type, so its field initialisers are repeated here.
                var entry = new WordWrapEntry
                {
                    content = new GUIContent(content.text, content.image, content.tooltip),
                    rect = new Rect(0, 0, 0, 0),
                    consideredForMargin = true,
                };
                entry.style = style ?? GUIStyle.none;
                if (options != null)
                    entry.ApplyOptions(options);
                entry.forcedMinHeight = entry.minHeight;
                entry.forcedMaxHeight = entry.maxHeight;
                result = entry;
                return true;
            }

            public override void CalcWidth()
            {
                if (minWidth != 0 && maxWidth != 0)
                    return;
                style.CalcMinMaxWidth(content, out var min, out var max);
                if (minWidth == 0)
                    minWidth = Mathf.Ceil(min);
                if (maxWidth == 0)
                    maxWidth = Mathf.Ceil(max);
            }

            public override void CalcHeight()
            {
                if (forcedMinHeight != 0 && forcedMaxHeight != 0)
                    return;
                var height = Mathf.Ceil(style.CalcHeight(content, rect.width));
                minHeight = forcedMinHeight != 0 ? forcedMinHeight : height;
                maxHeight = forcedMaxHeight != 0 ? forcedMaxHeight : height;
            }
        }

        static bool Register<T>(ref bool? registered, string failure) where T : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase
        {
            if (registered == null)
            {
                try
                {
                    if (!ClassInjector.IsTypeRegisteredInIl2Cpp<T>())
                        ClassInjector.RegisterTypeInIl2Cpp<T>();
                    registered = true;
                }
                catch (Exception e)
                {
                    registered = false;
                    UnityModManager.Logger.Log($"{failure} ({e.Message}).", "[Manager] [Warning] ");
                }
            }
            return registered == true;
        }

        /// <summary>GUIAspectSizer, which the game stripped: an entry whose height follows its width.</summary>
        public sealed class AspectEntry : GUILayoutEntry
        {
            static bool? registered;

            float aspect;

            public AspectEntry(IntPtr pointer) : base(pointer) { }

            public AspectEntry() : base(ClassInjector.DerivedConstructorPointer<AspectEntry>())
            {
                ClassInjector.DerivedConstructorBody(this);
            }

            [HideFromIl2Cpp]
            public static GUILayoutEntry Create(float aspect, Il2CppReferenceArray<GUILayoutOption> options)
            {
                if (!Register<AspectEntry>(ref registered, "GUILayoutUtility.GetAspectRect will not keep its aspect"))
                    return NewEntry(0, 0, 0, 0, GUIStyle.none, options);
                var entry = new AspectEntry { aspect = aspect, rect = new Rect(0, 0, 0, 0), consideredForMargin = true };
                entry.style = GUIStyle.none;
                if (options != null)
                    entry.ApplyOptions(options);
                return entry;
            }

            public override void CalcHeight() => minHeight = maxHeight = rect.width / aspect;
        }

        static Rect DoGetAspectRect(float aspect, Il2CppReferenceArray<GUILayoutOption> options)
        {
            switch (Event.current.type)
            {
                case EventType.Layout:
                    GUILayoutUtility.current.topLevel.Add(AspectEntry.Create(aspect, options));
                    return GUILayoutUtility.kDummyRect;
                case EventType.Used:
                    return GUILayoutUtility.kDummyRect;
                default:
                    return GUILayoutUtility.current.topLevel.GetNext().rect;
            }
        }

        // GUIGridSizer.GetRect; the sizer only sets its size once, so a plain entry does.
        static Rect GridRect(Il2CppReferenceArray<GUIContent> contents, int xCount, GUIStyle style, Il2CppReferenceArray<GUILayoutOption> options)
        {
            switch (Event.current.type)
            {
                case EventType.Layout:
                    GUILayoutUtility.current.topLevel.Add(NewGridEntry(contents, xCount, style, options));
                    return new Rect(0, 0, 0, 0);
                case EventType.Used:
                    return GUILayoutEntry.kDummyRect;
                default:
                    return GUILayoutUtility.current.topLevel.GetNext().rect;
            }
        }

        // GUIGridSizer's constructor, quirks included.
        static GUILayoutEntry NewGridEntry(Il2CppReferenceArray<GUIContent> contents, int xCount, GUIStyle buttonStyle, Il2CppReferenceArray<GUILayoutOption> options)
        {
            var entry = new GUILayoutEntry(0, 0, 0, 0, GUIStyle.none);
            entry.ApplyStyleSettings(buttonStyle);
            if (options != null)
                entry.ApplyOptions(options);
            int count = contents.Length;
            if (xCount == 0 || count == 0)
                return entry;
            int rows = count / xCount + (count % xCount != 0 ? 1 : 0);
            float spacingX = Mathf.Max(buttonStyle.margin.left, buttonStyle.margin.right) * (xCount - 1);
            float spacingY = Mathf.Max(buttonStyle.margin.top, buttonStyle.margin.bottom) * (rows - 1);
            float minW = -1, maxW = -1, minH = -1, maxH = -1;
            if (buttonStyle.fixedWidth != 0)
                minW = maxW = buttonStyle.fixedWidth;
            if (buttonStyle.fixedHeight != 0)
                minH = maxH = buttonStyle.fixedHeight;
            if (minW == -1)
            {
                if (entry.minWidth != 0)
                    minW = (entry.minWidth - spacingX) / xCount;
                if (entry.maxWidth != 0)
                    maxW = (entry.maxWidth - spacingX) / xCount;
            }
            if (minH == -1)
            {
                if (entry.minHeight != 0)
                    minH = (entry.minHeight - spacingY) / rows;
                if (entry.maxHeight != 0)
                    maxH = (entry.maxHeight - spacingY) / rows;
            }
            if (minH == -1 || maxH == -1 || minW == -1 || maxW == -1)
            {
                float height = 0, width = 0;
                for (int i = 0; i < count; i++)
                {
                    var size = buttonStyle.CalcSize(contents[i]);
                    width = Mathf.Max(width, size.x);
                    height = Mathf.Max(height, size.y);
                }
                if (minW == -1)
                    minW = maxW != -1 ? Mathf.Min(width, maxW) : width;
                if (maxW == -1)
                    maxW = minW != -1 ? Mathf.Max(width, minW) : width;
                if (minH == -1)
                    minH = maxH != -1 ? Mathf.Min(height, maxH) : height;
                if (maxH == -1)
                {
                    if (minH != -1)
                        entry.maxHeight = Mathf.Max(entry.maxHeight, minH);
                    maxH = entry.maxHeight;
                }
            }
            entry.minWidth = minW * xCount + spacingX;
            entry.maxWidth = maxW * xCount + spacingX;
            entry.minHeight = minH * rows + spacingY;
            entry.maxHeight = maxH * rows + spacingY;
            return entry;
        }

        #endregion

        #region GUILayout

        static GUILayoutOption Option(GUILayoutOption.Type type, float value) =>
            new GUILayoutOption(type, new Il2CppSystem.Single { m_value = value }.BoxIl2CppObject());

        static GUILayoutOption Option(GUILayoutOption.Type type, bool value) =>
            new GUILayoutOption(type, new Il2CppSystem.Int32 { m_value = value ? 1 : 0 }.BoxIl2CppObject());

        static bool MinWidthPrefix(float minWidth, ref GUILayoutOption __result)
        {
            __result = Option(GUILayoutOption.Type.minWidth, minWidth);
            return false;
        }

        static bool MaxWidthPrefix(float maxWidth, ref GUILayoutOption __result)
        {
            __result = Option(GUILayoutOption.Type.maxWidth, maxWidth);
            return false;
        }

        static bool MinHeightPrefix(float minHeight, ref GUILayoutOption __result)
        {
            __result = Option(GUILayoutOption.Type.minHeight, minHeight);
            return false;
        }

        static bool MaxHeightPrefix(float maxHeight, ref GUILayoutOption __result)
        {
            __result = Option(GUILayoutOption.Type.maxHeight, maxHeight);
            return false;
        }

        static bool ExpandWidthPrefix(bool expand, ref GUILayoutOption __result)
        {
            __result = Option(GUILayoutOption.Type.stretchWidth, expand);
            return false;
        }

        static bool ExpandHeightPrefix(bool expand, ref GUILayoutOption __result)
        {
            __result = Option(GUILayoutOption.Type.stretchHeight, expand);
            return false;
        }

        static GUIStyle spaceStyle;

        static bool FlexibleSpacePrefix()
        {
            LayoutSpace(0, true);
            return false;
        }

        static bool SpacePrefix(float pixels)
        {
            LayoutSpace(pixels, false);
            return false;
        }

        static void LayoutSpace(float pixels, bool flexible)
        {
            spaceStyle ??= new GUIStyle { stretchWidth = false };
            var top = GUILayoutUtility.current.topLevel;
            var options = new Il2CppReferenceArray<GUILayoutOption>(1);
            if (flexible)
            {
                var option = top.isVertical ? GUILayout.ExpandHeight(true) : GUILayout.ExpandWidth(true);
                option.value = new Il2CppSystem.Int32 { m_value = 10000 }.BoxIl2CppObject();
                options[0] = option;
                DoGetRect(0, 0, 0, 0, spaceStyle, options);
            }
            else if (top.isVertical)
            {
                options[0] = GUILayout.Height(pixels);
                DoGetRect(0, 0, pixels, pixels, spaceStyle, options);
            }
            else
            {
                options[0] = GUILayout.Width(pixels);
                DoGetRect(pixels, pixels, 0, 0, spaceStyle, options);
            }

            if (Event.current.type == EventType.Layout)
                top.entries[top.entries.Count - 1].consideredForMargin = false;
        }

        static readonly Dictionary<int, (LayoutedWindow state, GUI.WindowFunction del)> windowCache = new Dictionary<int, (LayoutedWindow, GUI.WindowFunction)>();

        static Rect DoWindow(int id, Rect screenRect, GUI.WindowFunction func, GUIContent content, GUIStyle style, Il2CppReferenceArray<GUILayoutOption> options)
        {
            if (!windowCache.TryGetValue(id, out var entry))
            {
                var state = new LayoutedWindow();
                entry = (state, DelegateSupport.ConvertDelegate<GUI.WindowFunction>(new Action<int>(state.DoWindow)));
                windowCache[id] = entry;
            }
            entry.state.Func = func;
            entry.state.ScreenRect = screenRect;
            entry.state.Options = options;
            entry.state.Style = style;
            return GUI.Window(id, screenRect, entry.del, content, style);
        }

        // GUI.Window with a function that sets the window's layout group up before drawing it.
        sealed class LayoutedWindow
        {
            public GUI.WindowFunction Func;
            public Rect ScreenRect;
            public Il2CppReferenceArray<GUILayoutOption> Options;
            public GUIStyle Style;

            public void DoWindow(int windowID)
            {
                var group = GUILayoutUtility.current.topLevel;
                if (Event.current.type == EventType.Layout)
                {
                    group.resetCoords = true;
                    group.rect = ScreenRect;
                    if (Options != null)
                        group.ApplyOptions(Options);
                    group.isWindow = true;
                    group.windowID = windowID;
                    group.style = Style;
                }
                else
                {
                    group.ResetCursor();
                }
                int scrollDepth = scrollStack.Count;
                try
                {
                    Func.Invoke(windowID);
                }
                finally
                {
                    while (scrollStack.Count > scrollDepth)
                        scrollStack.Pop();
                }
            }
        }

        #endregion

        #region Toolbars and selection grids

        static bool TempTextsPrefix(Il2CppStringArray texts, ref Il2CppReferenceArray<GUIContent> __result)
        {
            __result = new Il2CppReferenceArray<GUIContent>(texts.Length);
            for (int i = 0; i < texts.Length; i++)
                __result[i] = new GUIContent(texts[i]);
            return false;
        }

        static bool TempImagesPrefix(Il2CppReferenceArray<Texture> images, ref Il2CppReferenceArray<GUIContent> __result)
        {
            __result = new Il2CppReferenceArray<GUIContent>(images.Length);
            for (int i = 0; i < images.Length; i++)
                __result[i] = new GUIContent(string.Empty, images[i], string.Empty);
            return false;
        }

        static bool LayoutToolbarPrefix(int selected, Il2CppReferenceArray<GUIContent> contents, Il2CppStructArray<bool> enabled, GUIStyle style, GUIStyle firstStyle,
            GUIStyle midStyle, GUIStyle lastStyle, GUI.ToolbarButtonSize buttonSize, Il2CppReferenceArray<GUILayoutOption> options, ref int __result)
        {
            int count = contents.Length;
            var size = Vector2.zero;
            float spacing = 0;
            GUIStyle current = count > 1 ? firstStyle : style, next = count > 1 ? midStyle : style, last = count > 1 ? lastStyle : style;
            for (int i = 0; i < count; i++)
            {
                if (i == count - 2)
                    next = last;
                var item = current.CalcSize(contents[i]);
                size.x = buttonSize == GUI.ToolbarButtonSize.Fixed ? Mathf.Max(size.x, item.x) : size.x + item.x;
                size.y = Mathf.Max(size.y, item.y);
                spacing += i == count - 1 ? current.margin.right : Mathf.Max(current.margin.right, next.margin.left);
                current = next;
            }
            size.x = buttonSize == GUI.ToolbarButtonSize.Fixed ? size.x * count + spacing : size.x + spacing;
            __result = GUI.Toolbar(GUILayoutUtility.GetRect(size.x, size.y, style, options), selected, contents, null, style, firstStyle, midStyle, lastStyle, buttonSize, enabled);
            return false;
        }

        static bool DoButtonGridPrefix(Rect position, int selected, Il2CppReferenceArray<GUIContent> contents, Il2CppStringArray controlNames, int itemsPerRow, GUIStyle style,
            GUIStyle firstStyle, GUIStyle midStyle, GUIStyle lastStyle, GUI.ToolbarButtonSize buttonSize, Il2CppStructArray<bool> contentsEnabled, ref int __result)
        {
            __result = selected;
            int count = contents.Length;
            if (count == 0)
                return false;
            if (itemsPerRow <= 0)
            {
                Debug.LogWarning("You are trying to create a SelectionGrid with zero or less elements to be displayed in the horizontal direction. Set itemsPerRow to a positive value.");
                return false;
            }
            if (contentsEnabled != null && contentsEnabled.Length != count)
                throw new ArgumentException("contentsEnabled");

            int rows = (count + itemsPerRow - 1) / itemsPerRow;
            float width = style.fixedWidth != 0 ? style.fixedWidth : (position.width - GUI.CalcTotalHorizSpacing(itemsPerRow, style, firstStyle, midStyle, lastStyle)) / itemsPerRow;
            float height = style.fixedHeight != 0 ? style.fixedHeight : (position.height - Mathf.Max(style.margin.top, style.margin.bottom) * (rows - 1)) / rows;
            var rects = CalcGridRects(position, contents, itemsPerRow, width, height, style, firstStyle, midStyle, lastStyle, buttonSize);

            var e = Event.current;
            GUIStyle selectedStyle = null;
            int selectedId = 0;
            for (int i = 0; i < count; i++)
            {
                bool wasEnabled = GUI.enabled;
                GUI.enabled &= contentsEnabled == null || contentsEnabled[i];
                var rect = rects[i];
                var content = contents[i];
                if (controlNames != null)
                    SetNextControlName(controlNames[i]);
                int id = GUIUtility.GetControlID(GUI.s_ButtonGridHash, FocusType.Passive, rect);
                if (i == selected)
                    selectedId = id;
                switch (e.GetTypeForControl(id))
                {
                    case EventType.MouseDown:
                        if (rect.Contains(e.mousePosition))
                        {
                            GUIUtility.hotControl = id;
                            e.Use();
                        }
                        break;
                    case EventType.MouseDrag:
                        if (GUIUtility.hotControl == id)
                            e.Use();
                        break;
                    case EventType.MouseUp:
                        if (GUIUtility.hotControl == id)
                        {
                            GUIUtility.hotControl = 0;
                            e.Use();
                            GUI.changed = true;
                            GUI.enabled = wasEnabled;
                            __result = i;
                            return false;
                        }
                        break;
                    case EventType.Repaint:
                        var itemStyle = count == 1 ? style : i == 0 ? firstStyle : i == count - 1 ? lastStyle : midStyle;
                        bool hover = rect.Contains(e.mousePosition), active = GUIUtility.hotControl == id;
                        if (selected != i)
                            itemStyle.Draw(rect, content, GUI.enabled && hover && (active || GUIUtility.hotControl == 0), GUI.enabled && active, false, false);
                        else
                            selectedStyle = itemStyle;
                        if (hover)
                        {
                            GUIUtility.mouseUsed = true;
                            if (!string.IsNullOrEmpty(content.tooltip))
                                GUIStyle.SetMouseTooltip(content.tooltip, rect);
                        }
                        break;
                }
                GUI.enabled = wasEnabled;
            }
            if (selectedStyle != null)
            {
                var rect = rects[selected];
                bool hover = rect.Contains(e.mousePosition), active = GUIUtility.hotControl == selectedId;
                bool wasEnabled = GUI.enabled;
                GUI.enabled &= contentsEnabled == null || contentsEnabled[selected];
                selectedStyle.Draw(rect, contents[selected], GUI.enabled && hover && (active || GUIUtility.hotControl == 0), GUI.enabled && active, true, false);
                GUI.enabled = wasEnabled;
            }
            return false;
        }

        static Rect[] CalcGridRects(Rect position, Il2CppReferenceArray<GUIContent> contents, int xCount, float elemWidth, float elemHeight, GUIStyle style,
            GUIStyle firstStyle, GUIStyle midStyle, GUIStyle lastStyle, GUI.ToolbarButtonSize buttonSize)
        {
            int count = contents.Length, column = 0;
            float x = position.xMin, y = position.yMin;
            var current = count > 1 ? firstStyle : style;
            var rects = new Rect[count];
            for (int i = 0; i < count; i++)
            {
                float width = buttonSize == GUI.ToolbarButtonSize.Fixed ? elemWidth : current.CalcSize(contents[i]).x;
                rects[i] = GUIUtility.AlignRectToDevice(new Rect(x, y, width, elemHeight));
                var next = i == count - 2 || i == xCount - 2 ? lastStyle : midStyle;
                x = rects[i].xMax + Mathf.Max(current.margin.right, next.margin.left);
                if (++column >= xCount)
                {
                    column = 0;
                    y += elemHeight + Mathf.Max(style.margin.top, style.margin.bottom);
                    x = position.xMin;
                    next = firstStyle;
                }
                current = next;
            }
            return rects;
        }

        #endregion

        #region GUI: scroll views, scrollbars, sliders

        sealed class ScrollState
        {
            public Vector2 scroll;
            public bool apply, wheelInside;
            public Rect position, viewRect, visibleRect;
        }

        static readonly Dictionary<int, ScrollState> scrollStates = new Dictionary<int, ScrollState>();
        static readonly Stack<ScrollState> scrollStack = new Stack<ScrollState>();

        static bool BeginScrollViewPrefix(Rect position, Vector2 scrollPosition, Rect viewRect, bool alwaysShowHorizontal, bool alwaysShowVertical,
            GUIStyle horizontalScrollbar, GUIStyle verticalScrollbar, GUIStyle background, ref Vector2 __result)
        {
            int id = GUIUtility.GetControlID(GUI.s_ScrollviewHash, FocusType.Passive);
            if (!scrollStates.TryGetValue(id, out var state))
                scrollStates[id] = state = new ScrollState();
            if (state.apply)
            {
                scrollPosition = state.scroll;
                state.apply = false;
            }

            var e = Event.current;
            var clip = position;
            bool needH = alwaysShowHorizontal, needV = alwaysShowVertical;
            if (e.type != EventType.Layout && e.type != EventType.Used)
            {
                if (needH || viewRect.width > clip.width)
                {
                    clip.height -= horizontalScrollbar.fixedHeight + horizontalScrollbar.margin.top;
                    needH = true;
                }
                if (needV || viewRect.height > clip.height)
                {
                    clip.width -= verticalScrollbar.fixedWidth + verticalScrollbar.margin.left;
                    needV = true;
                    if (!needH && viewRect.width > clip.width)
                    {
                        clip.height -= horizontalScrollbar.fixedHeight + horizontalScrollbar.margin.top;
                        needH = true;
                    }
                }
                if (e.type == EventType.Repaint && background != GUIStyle.none)
                    background.Draw(position, position.Contains(e.mousePosition), false, needH && needV, false);
            }

            // Every event takes the same control IDs, shown or not, so the controls after this one keep theirs.
            if (needH && horizontalScrollbar != GUIStyle.none)
            {
                scrollPosition.x = GUI.HorizontalScrollbar(new Rect(position.x, position.yMax - horizontalScrollbar.fixedHeight, clip.width, horizontalScrollbar.fixedHeight),
                    scrollPosition.x, Mathf.Min(clip.width, viewRect.width), 0, viewRect.width, horizontalScrollbar);
            }
            else
            {
                SkipScrollbarIds();
                scrollPosition.x = horizontalScrollbar != GUIStyle.none ? 0 : Mathf.Clamp(scrollPosition.x, 0, Mathf.Max(viewRect.width - position.width, 0));
            }
            if (needV && verticalScrollbar != GUIStyle.none)
            {
                scrollPosition.y = GUI.VerticalScrollbar(new Rect(clip.xMax + verticalScrollbar.margin.left, clip.y, verticalScrollbar.fixedWidth, clip.height),
                    scrollPosition.y, Mathf.Min(clip.height, viewRect.height), 0, viewRect.height, verticalScrollbar);
            }
            else
            {
                SkipScrollbarIds();
                scrollPosition.y = verticalScrollbar != GUIStyle.none ? 0 : Mathf.Clamp(scrollPosition.y, 0, Mathf.Max(viewRect.height - position.height, 0));
            }

            state.position = position;
            // Read before the clip changes the event's coordinates.
            state.wheelInside = e.type == EventType.ScrollWheel && position.Contains(e.mousePosition);
            state.viewRect = viewRect;
            state.visibleRect = new Rect(0, 0, clip.width, clip.height);
            state.scroll = scrollPosition;
            scrollStack.Push(state);
            GUIClip.Push(clip, new Vector2(Mathf.Round(-scrollPosition.x - viewRect.x), Mathf.Round(-scrollPosition.y - viewRect.y)), Vector2.zero, false);
            __result = scrollPosition;
            return false;
        }

        static void SkipScrollbarIds()
        {
            GUIUtility.GetControlID(GUI.s_SliderHash, FocusType.Passive);
            GUIUtility.GetControlID(GUI.s_RepeatButtonHash, FocusType.Passive);
            GUIUtility.GetControlID(GUI.s_RepeatButtonHash, FocusType.Passive);
        }

        static bool EndScrollViewPrefix(bool handleScrollWheel)
        {
            if (scrollStack.Count == 0)
                return false;
            var state = scrollStack.Pop();
            GUIClip.Pop();
            var e = Event.current;
            if (handleScrollWheel && e.type == EventType.ScrollWheel && state.wheelInside)
            {
                var delta = e.delta;
                state.scroll.x = Mathf.Clamp(state.scroll.x + delta.x * 20, 0, Mathf.Max(state.viewRect.width - state.visibleRect.width, 0));
                state.scroll.y = Mathf.Clamp(state.scroll.y + delta.y * 20, 0, Mathf.Max(state.viewRect.height - state.visibleRect.height, 0));
                state.apply = true;
                e.Use();
            }
            return false;
        }

        internal static void ClearScrollStack() => scrollStack.Clear();

        static float Clamp(float value, float min, float max) => value > max ? Mathf.Max(max, min) : value < min ? min : value;

        static bool ScrollerPrefix(Rect position, float value, float size, float leftValue, float rightValue, GUIStyle slider, GUIStyle thumb,
            GUIStyle leftButton, GUIStyle rightButton, bool horiz, ref float __result)
        {
            int id = GUIUtility.GetControlID(GUI.s_SliderHash, FocusType.Passive, position);
            Rect track, less, more;
            if (horiz)
            {
                less = new Rect(position.x, position.y, leftButton.fixedWidth, position.height);
                more = new Rect(position.xMax - rightButton.fixedWidth, position.y, rightButton.fixedWidth, position.height);
                track = new Rect(position.x + less.width, position.y, position.width - less.width - more.width, position.height);
            }
            else
            {
                less = new Rect(position.x, position.y, position.width, leftButton.fixedHeight);
                more = new Rect(position.x, position.yMax - rightButton.fixedHeight, position.width, rightButton.fixedHeight);
                track = new Rect(position.x, position.y + less.height, position.width, position.height - less.height - more.height);
            }
            value = DoSlider(track, value, size, leftValue, rightValue, slider, thumb, horiz, id);
            float direction = leftValue < rightValue ? 1 : -1;
            if (RepeatButton(less, leftButton))
                value -= 10 * direction;
            if (RepeatButton(more, rightButton))
                value += 10 * direction;
            __result = leftValue < rightValue ? Clamp(value, leftValue, rightValue - size) : Clamp(value, rightValue, leftValue - size);
            return false;
        }

        static float nextRepeat;

        static bool RepeatButton(Rect rect, GUIStyle style)
        {
            int id = GUIUtility.GetControlID(GUI.s_RepeatButtonHash, FocusType.Passive, rect);
            var e = Event.current;
            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (e.button == 0 && rect.Contains(e.mousePosition))
                    {
                        GUIUtility.hotControl = id;
                        e.Use();
                        nextRepeat = Time.realtimeSinceStartup + 0.25f;
                        return true;
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id)
                    {
                        GUIUtility.hotControl = 0;
                        e.Use();
                    }
                    break;
                case EventType.Repaint:
                    bool hover = rect.Contains(e.mousePosition);
                    style.Draw(rect, GUIContent.none, id, false, hover);
                    if (GUIUtility.hotControl == id && hover && Time.realtimeSinceStartup >= nextRepeat)
                    {
                        nextRepeat = Time.realtimeSinceStartup + 0.03f;
                        return true;
                    }
                    break;
            }
            return false;
        }

        static bool SliderPrefix(Rect position, float value, float size, float start, float end, GUIStyle slider, GUIStyle thumb, bool horiz, int id,
            GUIStyle thumbExtent, ref float __result)
        {
            if (id == 0)
                id = GUIUtility.GetControlID(GUI.s_SliderHash, FocusType.Passive, position);
            __result = DoSlider(position, value, size, start, end, slider, thumb, horiz, id);
            return false;
        }

        // Only one control can be dragged at a time.
        static float dragStartMouse, dragStartValue;

        static float DoSlider(Rect position, float value, float size, float start, float end, GUIStyle slider, GUIStyle thumb, bool horiz, int id)
        {
            if (slider == null || thumb == null)
                return value;
            var e = Event.current;
            float min = Mathf.Min(start, end), max = Mathf.Max(start, end) - size;
            float thumbSize = horiz
                ? (thumb.fixedWidth != 0 ? thumb.fixedWidth : thumb.padding.horizontal)
                : (thumb.fixedHeight != 0 ? thumb.fixedHeight : thumb.padding.vertical);
            float length = horiz ? position.width - slider.padding.horizontal : position.height - slider.padding.vertical;
            float pixelsPerValue = (length - thumbSize) / (end == start ? 1 : end - start);
            float mouse = horiz ? e.mousePosition.x - position.x : e.mousePosition.y - position.y;

            Rect ThumbRect()
            {
                var area = thumb.margin.Remove(slider.padding.Remove(position));
                float offset = ((start < end ? Clamp(value, min, max) : Clamp(value, min, max) + size) - start) * pixelsPerValue;
                float extent = Mathf.Abs(size * pixelsPerValue) + thumbSize;
                return horiz
                    ? new Rect(area.x + offset, area.y, extent, thumb.fixedHeight != 0 ? thumb.fixedHeight : area.height)
                    : new Rect(area.x, area.y + offset, thumb.fixedWidth != 0 ? thumb.fixedWidth : area.width, extent);
            }

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (e.button != 0 || start == end || !position.Contains(e.mousePosition))
                        return value;
                    GUIUtility.hotControl = id;
                    e.Use();
                    dragStartMouse = mouse;
                    var thumbRect = ThumbRect();
                    if (thumbRect.Contains(e.mousePosition))
                    {
                        dragStartValue = Clamp(value, min, max);
                        return value;
                    }
                    GUI.changed = true;
                    if (size != 0)
                    {
                        // A scrollbar's trough moves a page towards the click.
                        float page = size * 0.9f * (start > end ? -1 : 1);
                        float bound = horiz ? thumbRect.xMax - position.x : thumbRect.yMax - position.y;
                        value = Clamp(mouse > bound ? value + page : value - page, min, max);
                    }
                    else if (pixelsPerValue != 0)
                    {
                        value = Clamp((mouse - thumbSize * 0.5f) / pixelsPerValue + start, min, max);
                    }
                    dragStartValue = value;
                    return value;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id || pixelsPerValue == 0)
                        return value;
                    e.Use();
                    GUI.changed = true;
                    return Clamp(dragStartValue + (mouse - dragStartMouse) / pixelsPerValue, min, max);
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id)
                    {
                        e.Use();
                        GUIUtility.hotControl = 0;
                    }
                    return value;
                case EventType.Repaint:
                    bool hover = position.Contains(e.mousePosition);
                    slider.Draw(position, GUIContent.none, id, false, hover);
                    if (value >= min && value <= Mathf.Max(start, end))
                        thumb.Draw(ThumbRect(), GUIContent.none, id, false, hover);
                    return value;
            }
            return value;
        }

        #endregion

        #region Text fields

        static readonly Dictionary<int, Il2CppSystem.Object> stateObjects = new Dictionary<int, Il2CppSystem.Object>();
        static readonly HashSet<IntPtr> focusedEditors = new HashSet<IntPtr>();

        static bool GetStateObjectPrefix(Il2CppSystem.Type t, int controlID, ref Il2CppSystem.Object __result)
        {
            if (!stateObjects.TryGetValue(controlID, out var value) || !value.GetIl2CppType().Equals(t))
                stateObjects[controlID] = value = Il2CppSystem.Activator.CreateInstance(t);
            __result = value;
            return false;
        }

        static bool QueryStateObjectPrefix(Il2CppSystem.Type t, int controlID, ref Il2CppSystem.Object __result)
        {
            __result = stateObjects.TryGetValue(controlID, out var value) && t.IsInstanceOfType(value) ? value : null;
            return false;
        }

        static bool GetHasFocusPrefix(TextEditor __instance, ref bool __result)
        {
            __result = focusedEditors.Contains(__instance.Pointer);
            return false;
        }

        static bool SetHasFocusPrefix(TextEditor __instance, bool value)
        {
            if (value)
                focusedEditors.Add(__instance.Pointer);
            else
                focusedEditors.Remove(__instance.Pointer);
            return false;
        }

        // Undo state, whose fields the game stripped.
        // shortcut: keyed by native pointer and never pruned (one small entry per text field clicked); clear on editor finalisation if it ever matters.
        static readonly Dictionary<IntPtr, (string text, int cursor, int select)> backups = new Dictionary<IntPtr, (string, int, int)>();

        static bool SaveBackupPrefix(TextEditor __instance)
        {
            backups[__instance.Pointer] = (__instance.text, __instance.cursorIndex, __instance.selectIndex);
            return false;
        }

        static bool UndoPrefix(TextEditor __instance)
        {
            if (backups.TryGetValue(__instance.Pointer, out var backup))
            {
                __instance.text = backup.text;
                __instance.cursorIndex = backup.cursor;
                __instance.selectIndex = backup.select;
            }
            return false;
        }

        #endregion

        #region Strings for the engine

        static void SetNextControlName(string name) => CallWithString("UnityEngine.GUI::SetNextControlName_Injected", name);
        static void FocusControl(string name) => CallWithString("UnityEngine.GUI::FocusControl_Injected", name);
        static void SetTooltip(string value) => CallWithString("UnityEngine.GUI::Internal_SetTooltip_Injected", value);

        static readonly Dictionary<string, StringCall> icalls = new Dictionary<string, StringCall>();
        static readonly Dictionary<string, StringPtrCall> ptrIcalls = new Dictionary<string, StringPtrCall>();

        delegate void StringCall(ref ManagedSpanWrapper value);
        delegate void StringPtrCall(IntPtr value);
        // The engine's side of Unity 6's string marshalling: null and "" are told apart by the pointer.
        static void CallWithString(string icall, string value)
        {
            if (!icalls.TryGetValue(icall, out var call))
            {
                var ptr = IL2CPP.il2cpp_resolve_icall(icall);
                call = ptr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<StringCall>(ptr) : null;
                icalls[icall] = call;
            }
            if (call == null)
            {
                var fallbackName = icall.EndsWith("_Injected", StringComparison.Ordinal)
                    ? icall.Substring(0, icall.Length - "_Injected".Length)
                    : icall;
                if (!ptrIcalls.TryGetValue(fallbackName, out var ptrCall))
                {
                    var ptr = IL2CPP.il2cpp_resolve_icall(fallbackName);
                    ptrCall = ptr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<StringPtrCall>(ptr) : null;
                    ptrIcalls[fallbackName] = ptrCall;
                }
                ptrCall?.Invoke(IL2CPP.ManagedStringToIl2Cpp(value));
                return;
            }
            if (string.IsNullOrEmpty(value))
            {
                var empty = new ManagedSpanWrapper { begin = value == null ? IntPtr.Zero : (IntPtr)1 };
                call(ref empty);
                return;
            }
            var pin = GCHandle.Alloc(value, GCHandleType.Pinned);
            try
            {
                var span = new ManagedSpanWrapper { begin = pin.AddrOfPinnedObject(), length = value.Length };
                call(ref span);
            }
            finally
            {
                pin.Free();
            }
        }

        #endregion

        #region Constructors

        static bool? styleCopyCtor, fontPathCtor, dynamicFontMethod, hasCharacterMethod;

        /// <summary><c>new GUIStyle(other)</c>.</summary>
        public static GUIStyle CopyStyle(GUIStyle other)
        {
            if (styleCopyCtor != false)
            {
                try
                {
                    var style = NewStyle(other);
                    styleCopyCtor = true;
                    return style;
                }
                catch (MissingMethodException)
                {
                    styleCopyCtor = false;
                }
            }
            return CopyStyleByBody(other);
        }

        /// <summary><c>new Font(path)</c> for a font file.</summary>
        public static Font LoadFont(string path)
        {
            if (fontPathCtor != false)
            {
                try
                {
                    var font = NewFont(path);
                    fontPathCtor = true;
                    return font;
                }
                catch (MissingMethodException)
                {
                    fontPathCtor = false;
                }
            }
            return LoadFontByBody(path);
        }

        /// <summary><c>Font.CreateDynamicFontFromOSFont(names, size)</c>; returns null if the game stripped it.</summary>
        public static Font CreateDynamicFont(string[] names, int size)
        {
            if (dynamicFontMethod == false)
                return null;
            try
            {
                var font = NewDynamicFont(names, size);
                dynamicFontMethod = true;
                return font;
            }
            catch (Exception e) when (IsStripped(e))
            {
                dynamicFontMethod = false;
                return null;
            }
        }

        /// <summary><c>font.HasCharacter(c)</c>; returns false if the game stripped it so callers fall back safely.</summary>
        public static bool HasCharacter(Font font, char c)
        {
            if (hasCharacterMethod == false)
                return false;
            try
            {
                var has = FontHasCharacter(font, c);
                hasCharacterMethod = true;
                return has;
            }
            catch (Exception e) when (IsStripped(e))
            {
                hasCharacterMethod = false;
                return false;
            }
        }

        // Separate methods: a missing constructor fails the JIT of its caller, which must be able to catch it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static GUIStyle NewStyle(GUIStyle other) => new GUIStyle(other);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static Font NewFont(string path) => new Font(path);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static Font NewDynamicFont(string[] names, int size) => Font.CreateDynamicFontFromOSFont(new Il2CppStringArray(names), size);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool FontHasCharacter(Font font, char c) => font.HasCharacter(c);

        // The constructors' bodies: a fresh object bound to new native data.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static GUIStyle CopyStyleByBody(GUIStyle other)
        {
            var copy = new GUIStyle(IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<GUIStyle>.NativeClassPtr));
            copy.m_Ptr = GUIStyle.Internal_Copy(copy, other);
            return copy;
        }

        // Called as icalls: Unity 6's unstripped Font.Internal_CreateFontFromPath needs Span members Il2CppInterop lacks.
        static Font LoadFontByBody(string path)
        {
            var font = new Font(IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<Font>.NativeClassPtr));
            var injected = IL2CPP.il2cpp_resolve_icall("UnityEngine.Font::Internal_CreateFontFromPath_Injected");
            if (injected != IntPtr.Zero)
            {
                var chars = Marshal.StringToHGlobalUni(path);
                try
                {
                    var span = new ManagedSpanWrapper { begin = chars, length = path.Length };
                    Marshal.GetDelegateForFunctionPointer<CreateFontFromSpan>(injected)(font.Pointer, ref span);
                }
                finally
                {
                    Marshal.FreeHGlobal(chars);
                }
            }
            else
            {
                IL2CPP.ResolveICall<CreateFontFromString>("UnityEngine.Font::Internal_CreateFontFromPath")(font.Pointer, IL2CPP.ManagedStringToIl2Cpp(path));
            }
            return font;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ManagedSpanWrapper
        {
            public IntPtr begin;
            public int length;
        }

        delegate void CreateFontFromSpan(IntPtr self, ref ManagedSpanWrapper path);
        delegate void CreateFontFromString(IntPtr self, IntPtr path);

        #endregion
    }
}
#endif
