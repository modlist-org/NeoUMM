using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEngine;
using UnityEngine.Events;
#if IL2CPP
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
#else
using UnityEngine.UI;
#endif
using HarmonyLib;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class UI : MonoBehaviour
        {
#if IL2CPP
            public UI(IntPtr ptr) : base(ptr) { }

            internal static GUI.WindowFunction WrapWindow(Action<int> fn)
                => DelegateSupport.ConvertDelegate<GUI.WindowFunction>(new Action<int>(id =>
                {
                    if (Instance != null && Instance.mGuiDisabled)
                        return;
                    // Windows are drawn from native code, outside OnGUI's guard.
                    try
                    {
                        fn(id);
                    }
                    catch (Exception e) when (Il2CppCompat.IsStripped(e))
                    {
                        Instance?.DisableGui(e);
                    }
                }));
#else
            internal static GUI.WindowFunction WrapWindow(Action<int> fn)
                => new GUI.WindowFunction(fn);
#endif

            internal static bool Load()
            {
                if (Instance) return true;

                try
                {
#if IL2CPP
                    if (!IsUiSupported())
                    {
                        Logger.Log("UnityEngine.IMGUIModule or UnityEngine.TextRenderingModule is missing or stripped in this game; skipping in-game UI. Mods will continue running.", "[Manager] [Warning] ");
                        return false;
                    }
                    if (!ClassInjector.IsTypeRegisteredInIl2Cpp<UI>())
                        ClassInjector.RegisterTypeInIl2Cpp<UI>();
                    var go = new GameObject { name = typeof(UI).FullName };
                    DontDestroyOnLoad(go);
                    go.AddComponent(Il2CppType.Of<UI>());
#else
                    new GameObject(typeof(UI).FullName, typeof(UI));
#endif

                    return true;
                }
                catch (Exception e)
                {
#if IL2CPP
                    Logger.LogException("UI.Load", e);
#else
                    Debug.LogException(e);
#endif
                }

                return false;
            }

            private static UI mInstance = null;

            static UI()
            {
                modListChanging = () =>
                {
                    modByIdCache = null;
                    Instance?.ResetModSettings();
                };
            }

            public static UI Instance
            {
                get { return mInstance; }
            }

            public static GUIStyle window = null;
            public static GUIStyle h1 = null;
            public static GUIStyle h2 = null;
            public static GUIStyle bold = null;
            /// <summary>
            /// [0.13.1]
            /// </summary>
            public static GUIStyle button = null;
            private static GUIStyle question = null;

            private static GUIStyle tooltipBox = null;

            private bool mFirstLaunched = false;
            private bool mInit = false;

            private bool mOpened = false;
            public bool Opened { get { return mOpened; } }

            private Rect mWindowRect = new Rect(0, 0, 0, 0);
            private Vector2 mWindowSize = Vector2.zero;
            private Vector2 mExpectedWindowSize = Vector2.zero;
            private int mScreenWidth;
            private int mScreenHeight;

            private GUIContent mTooltip = null;

            private float mUIScale = 1f;
            private const float MinScale = 0.75f, MaxScale = 1.5f;
            private float mExpectedUIScale = 1f;
            private bool mUIScaleChanged;

            private string[] mOSfonts = null;
            private string mModFilter = "";

            public int globalFontSize = 14;

            private void Awake()
            {
                Logger.Log("Spawning.");

                mInstance = this;
                DontDestroyOnLoad(this);
                mWindowSize = ClampWindowSize(new Vector2(Params.WindowWidth, Params.WindowHeight));
                mExpectedWindowSize = mWindowSize;
                mUIScale = Params.UIScale = Mathf.Clamp(Params.UIScale, MinScale, MaxScale);
                mExpectedUIScale = mUIScale;

                try
                {
                    var original = typeof(Screen).GetMethod("set_lockCursor");
                    if (original != null)
                    {
                        var harmony = new HarmonyLib.Harmony("UnityModManager.UI");
                        var prefix = typeof(Screen_lockCursor_Patch).GetMethod("Prefix", BindingFlags.Static | BindingFlags.NonPublic);
                        harmony.Patch(original, new HarmonyMethod(prefix));
                    }
                }
                catch (Exception e)
                {
                    Logger.Log($"Could not patch Screen.set_lockCursor (stripped or unsupported in this Unity version): {e.Message}", "[Manager] [Warning] ");
                }
            }

            private void Start()
            {
                CalculateWindowPos();
                FirstLaunch();
                // A successful repository check doesn't mean the installer reached the mod providers.
                if (Params.CheckUpdates == 2 || Params.CheckUpdates == 1 && Params.LastInstallerUpdateCheck.Date != DateTime.Today)
                    CheckInstallerUpdates(Params.AutoUpdate);
                if (Params.CheckUpdates == 2 || Params.CheckUpdates == 1 && Params.LastUpdateCheck.Date != DateTime.Today)
                    CheckModUpdates();
                if (Params.CheckUpdates != 0)
                {
                    CheckRelease();
                }
            }

            private void OnDestroy()
            {
                ClearExplore();
                Logger.Log("Destroying when exit.");
                SaveSettingsAndParams();
                Logger.WriteBuffers();
            }

            private void Update()
            {
                Installer.Poll();
                if (mUpdatesCurrentUntil > 0 && Time.realtimeSinceStartup >= mUpdatesCurrentUntil)
                    mUpdatesCurrentUntil = 0;
                PollLogExport();
                if (Opened)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }

                try
                {
                    KeyBinding.BindKeyboard();
                }
                catch (Exception e)
                {
                    Logger.LogException("BindKeyboard", e);
                }

                TickUpdate(Time.deltaTime);

                if (Params.WindowHotkeyUp())
                {
                    ToggleWindow();
                }

                if (mOpened && Param.EscapeHotkey.Up())
                {
                    if (mBranchMod != null)
                        mBranchMod = null;
                    else if (mDetailsWindow?.Opened == true)
                        mDetailsWindow.Close();
                    else
                        ToggleWindow();
                }

                foreach (var mod in modEntries)
                {
                    if (mod.Active && mod.Hotkey.Up())
                    {
                        var filter = string.IsNullOrEmpty(mod.Info.DisplayName) ? mod.Info.Id : mod.Info.DisplayName;
                        if (tabId == 0 && mOpened && !mFailedOnly && mModFilter == filter)
                        {
                            ToggleWindow(false);
                        }
                        else
                        {
                            tabId = 0;
                            mFailedOnly = false;
                            mModFilter = filter;
                            ToggleWindow(true);
                            var index = modEntries.FindIndex(x => x.Info.Id == mod.Info.Id);
                            if (index >= 0 && ShowModSettings != index)
                            {
                                ShowModSettings = index;
                            }
                        }
                        
                        break;
                    }
                }
            }

            private void FixedUpdate()
            {
                TickFixedUpdate(Time.fixedDeltaTime);
            }

            private void LateUpdate()
            {
                TickLateUpdate(Time.deltaTime);
            }

            private GUI.WindowFunction mWindowDelegate;
            private GUI.WindowFunction mLanguageListDelegate;
            private GUI.WindowFunction mLogModListDelegate;
#if IL2CPP
            private bool mGuiDisabled;
#endif

            private void OnGUI()
            {
#if IL2CPP
                if (mGuiDisabled)
                    return;
                try
                {
                    DrawGUI();
                }
                catch (Exception e) when (Il2CppCompat.IsStripped(e))
                {
                    DisableGui(e);
                }
            }

            // IMGUI members the game stripped and Il2CppInterop could not restore fail where they are used, so the window
            // is switched off at the first one instead of throwing every frame.
            [HideFromIl2Cpp]
            private void DisableGui(Exception e)
            {
                if (mGuiDisabled)
                    return;
                mGuiDisabled = true;
                Logger.Log($"In-game UI disabled: this game stripped IMGUI members NeoUMM could not restore ({e.GetType().Name}: {e.Message}). Mods will continue running.\n{e.StackTrace}", "[Manager] [Warning] ");
                // An open window would keep its input-blocking overlay over a game with nothing drawn on it.
                ToggleWindow(false);
            }

            private void DrawGUI()
            {
#endif
                if (!mInit)
                {
                    mInit = true;
#if IL2CPP
                    try
                    {
                        PrepareGUI();
                        ScaleGUI();
                    }
                    catch (Exception e)
                    {
                        DisableGui(e);
                        return;
                    }
#else
                    PrepareGUI();
                    ScaleGUI();
#endif
                }
                GUI.skin = mSkin;
                SetFieldFont();
#if IL2CPP
                Il2CppCompat.ClearScrollStack();
#endif

                bool anyRendered = false;
                if (mPopupList.Count > 0)
                {
                    mPopupToRemove.Clear();
                    foreach (var item in mPopupList)
                    {
                        item.DestroyCounter.Add(Time.frameCount);
                        if (item.DestroyCounter.Count > 1)
                        {
                            mPopupToRemove.Add(item);
                            continue;
                        }
                        if (item.Opened && !anyRendered)
                        {
                            item.Render();
                            anyRendered = true;
                        }
                    }
                    foreach (var item in mPopupToRemove)
                    {
                        mPopupList.Remove(item);
                    }
                }

                // Keep the event that closes the popup from reaching a row underneath.
                var detailsOpen = mDetailsWindow?.Opened == true;
                if (Window_GUI.mList.Count > 0)
                {
                    foreach (var item in Window_GUI.mList)
                    {
                        if (item.Opened)
                        {
                            item.Render();
                        }
                    }
                }

                if (mOpened)
                {
                    if (mBranchMod != null)
                    {
                        var e = Event.current;
                        if (tabs[tabId] != "Explore" || !mBranchList.Contains(e.mousePosition) &&
                            (e.type == EventType.ScrollWheel || e.type == EventType.MouseDown && !mBranchMod.BranchButton.Contains(e.mousePosition)))
                            mBranchMod = null;
                    }
                    if (mScreenWidth != Screen.width || mScreenHeight != Screen.height)
                    {
                        mScreenWidth = Screen.width;
                        mScreenHeight = Screen.height;
                        CalculateWindowPos();
                        mExpectedWindowSize = mWindowSize;
                    }
                    if (mUIScaleChanged)
                    {
                        mUIScaleChanged = false;
                        ScaleGUI();
                    }
                    var backgroundColor = GUI.backgroundColor;
                    var color = GUI.color;
                    GUI.backgroundColor = Color.white;
                    GUI.color = Color.white;
                    mWindowDelegate ??= WrapWindow(WindowFunction);
                    var enabled = GUI.enabled;
                    try
                    {
                        GUI.enabled = enabled && !detailsOpen;
                        mWindowRect = GUILayout.Window(0, mWindowRect, mWindowDelegate, "", window, GUILayout.Width(mWindowSize.x), GUILayout.Height(mWindowSize.y));
                    }
                    finally { GUI.enabled = enabled; }
                    mWindowRect.x = Mathf.Clamp((int)mWindowRect.x, 0, Mathf.Max(0, Screen.width - (int)mWindowRect.width));
                    mWindowRect.y = Mathf.Clamp((int)mWindowRect.y, 0, Mathf.Max(0, Screen.height - (int)mWindowRect.height));
                    DrawResizePreview(Vector2.zero);
                    if (mLanguageListOpen)
                        DrawLanguageList();
                    if (mLogModListOpen)
                        DrawLogModList();
                    if (mBranchMod != null)
                        DrawBranchList();
                    GUI.backgroundColor = backgroundColor;
                    GUI.color = color;
                }

                foreach (var mod in modEntries)
                {
                    if (mod.Active && mod.OnFixedGUI != null)
                    {
                        try
                        {
                            mod.OnFixedGUI.Invoke(mod);
                        }
                        catch (Exception e)
                        {
                            mod.Logger.LogException("OnFixedGUI", e);
                        }
                    }
                }
            }

            public int tabId = 0;
            public string[] tabs = { "Mods", "Explore", "Logs", "Settings" };

            private Vector2[] mScrollPosition = new Vector2[0];
            private Vector2 mScrollPositionMax = new Vector2();

            private int mPreviousShowModSettings = -1;
            private int mShowModSettings = -1;

            // Close before indexes change, while the old callbacks still exist.
            internal void ResetModSettings()
            {
                ShowModSettings = -1;
                mRowText?.Clear();
                mLogExportIndex = 0;
            }
            private int ShowModSettings {
                get { return mShowModSettings; }
                set
                {
                    Action<ModEntry> Hide = (mod) =>
                    {
                        if (mod.Active && mod.OnHideGUI != null && mod.OnGUI != null)
                        {
                            try
                            {
                                mod.OnHideGUI(mod);
                            }
#if IL2CPP
                            catch (Il2CppException ex) when (ex.Message != null && ex.Message.IndexOf("ExitGUIException", StringComparison.Ordinal) >= 0)
                            {
                            }
#else
                            catch (ExitGUIException)
                            {
                            }
#endif
                            catch (Exception ex)
                            {
                                mod.Logger.LogException("OnHideGUI", ex);
                            }
                        }
                    };

                    Action<ModEntry> Show = (mod) =>
                    {
                        if (mod.Active && mod.OnShowGUI != null && mod.OnGUI != null)
                        {
                            try
                            {
                                mod.OnShowGUI(mod);
                            }
#if IL2CPP
                            catch (Il2CppException ex) when (ex.Message != null && ex.Message.IndexOf("ExitGUIException", StringComparison.Ordinal) >= 0)
                            {
                            }
#else
                            catch (ExitGUIException)
                            {
                            }
#endif
                            catch (Exception ex)
                            {
                                mod.Logger.LogException("OnShowGUI", ex);
                            }
                        }
                    };

                    mShowModSettings = value;
                    if (mShowModSettings != mPreviousShowModSettings)
                    {
                        if (mShowModSettings == -1)
                        {
                            Hide(modEntries[mPreviousShowModSettings]);
                        }
                        else if (mPreviousShowModSettings == -1)
                        {
                            Show(modEntries[mShowModSettings]);
                        }
                        else 
                        {
                            Hide(modEntries[mPreviousShowModSettings]);
                            Show(modEntries[mShowModSettings]);
                        }
                        mPreviousShowModSettings = mShowModSettings;
                    }
                }
            }

            public static int Scale(int value)
            {
                if (!Instance)
                    return value;
                return (int)(value * Instance.mUIScale);
            }

            public static float Scale(float value)
            {
                if (!Instance)
                    return value;
                return value * Instance.mUIScale;
            }

            private void CalculateWindowPos()
            {
                mWindowSize = ClampWindowSize(mWindowSize);
                mWindowRect = CenteredWindow(mWindowSize);
            }

            private static Rect CenteredWindow(Vector2 size) => new Rect((Screen.width - (int)size.x) / 2,
                (Screen.height - (int)size.y) / 2, (int)size.x, (int)size.y);

            private bool SizeChanged() => (int)mExpectedWindowSize.x != (int)mWindowSize.x || (int)mExpectedWindowSize.y != (int)mWindowSize.y;

            // Unity draws windows above screen GUI and clips their contents, so paint in both coordinate spaces.
            private void DrawResizePreview(Vector2 origin)
            {
                if (Event.current.type != EventType.Repaint || tabs[tabId] != "Settings" || mSettingsPage != 1 || !SizeChanged())
                    return;
                var preview = CenteredWindow(mExpectedWindowSize);
                preview.x -= origin.x;
                preview.y -= origin.y;
                resizeOutline.Draw(preview, GUIContent.none, false, false, false, false);
                GUI.Label(new Rect(preview.x + Scale(10), preview.y + Scale(8), Scale(180), Scale(32)),
                    $"{(int)preview.width} × {(int)preview.height} px", tooltipBox);
            }

            private Vector2 ClampWindowSize(Vector2 orig)
            {
                return new Vector2(Mathf.Clamp((int)orig.x, Mathf.Min(960, Screen.width), Screen.width), Mathf.Clamp((int)orig.y, Mathf.Min(720, Screen.height), Screen.height));
            }

            private void WindowFunction(int windowId)
            {
                if (mDetailsWindow?.Opened == true && Event.current.type != EventType.Layout && Event.current.type != EventType.Repaint && Event.current.type != EventType.Used)
                    Event.current.Use();
                if (Event.current.type == EventType.Repaint)
                    mTooltip = null;
                // Unity's scroll views move 20px a notch, whatever the UI scale: every one in the window takes three times that.
                if (Event.current.type == EventType.ScrollWheel)
                    Event.current.delta *= Scale(3f);

                // A drag area takes every mouse press inside it from the controls after it: with Ctrl, the whole window
                // drags; otherwise the header does, registered after the tabs so they still get clicked.
                if (KeyBinding.Ctrl())
                    GUI.DragWindow(new Rect(0, 0, 10000, 10000));

                Action buttons = () => { };

                GUILayout.BeginHorizontal();
                GUILayout.Label($"<color={Html(cAccent)}>Neo</color>UMM", title, GUILayout.ExpandWidth(false));
                GUILayout.Label(version.ToString(3), versionLabel);
                GUILayout.FlexibleSpace();
                for (var i = 0; i < tabs.Length; i++)
                {
                    if (IconToggle(tabId == i, TabIcon(tabs[i]), T("tab." + tabs[i].ToLowerInvariant()), tab, GUILayout.ExpandWidth(false)) && tabId != i)
                        tabId = i;
                }
                GUILayout.EndHorizontal();
                GUI.DragWindow(new Rect(0, 0, 10000, Scale(52)));
                GUILayout.Space(Scale(8));
                GUILayout.Box(GUIContent.none, divider);

                if (mScrollPosition.Length != tabs.Length)
                    mScrollPosition = new Vector2[tabs.Length];

                DrawTab(tabId, ref buttons);

                GUILayout.FlexibleSpace();
                GUILayout.Box(GUIContent.none, divider);
                GUILayout.Space(Scale(10));
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("window.drag_hint"), hint, GUILayout.MinWidth(1));
                GUILayout.FlexibleSpace();
                buttons();
                if (IconButton(Icon.Save, T("save"), primary, GUILayout.ExpandWidth(false)))
                {
                    SaveSettingsAndParams();
                }
                if (IconButton(Icon.Close, T("close"), button, GUILayout.ExpandWidth(false)))
                {
                    ToggleWindow();
                }
                GUILayout.EndHorizontal();

                if (mDetailsWindow?.Opened == true)
                {
                    GUI.Box(new Rect(0, 0, mWindowRect.width, mWindowRect.height), "", exploreShade);
                }
                else if (mTooltip != null && Event.current.type == EventType.Repaint)
                {
                    var size =  tooltipBox.CalcSize(mTooltip) + Vector2.one * 10;
                    var pos = Event.current.mousePosition;
                    if (size.x + pos.x < mWindowRect.width)
                    {
                        GUI.Box(new Rect(pos.x + 20, pos.y - 25, size.x, size.y), mTooltip.text, tooltipBox);
                    }
                    else
                    {
                        GUI.Box(new Rect(pos.x - size.x, pos.y - 25, size.x, size.y), mTooltip.text, tooltipBox);
                    }
                }
                else
                {
                    GUI.Box(new Rect(-9999, 0, 0, 0), "");
                }
                DrawResizePreview(mWindowRect.position);
            }

            static List<string> mJoinList = new List<string>();
            string[] mLogLines;

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void DrawTab(int tabId, ref Action buttons)
            {
                switch (tabs[tabId])
                {
                    case "Mods":
                        DrawMods(tabId);
                        break;

                    case "Explore":
                        DrawExplore(tabId);
                        break;

                    case "Logs":
                        DrawLogs(tabId, ref buttons);
                        break;

                    case "Settings":
                        DrawSettings(tabId);
                        break;
                }
            }

            int mFailedCount, mTotalCount;
            bool mFailedOnly, mLogErrorsOnly;
            string mLogFilter = "";
            int mSettingsPage;

            private string SearchField(string name, string query, string prompt, float fraction)
            {
                GUI.SetNextControlName(name);
                var field = WithIcon(search);
                field.font = mSkin.textField.font;
                query = GUILayout.TextField(query, field, GUILayout.Width(Mathf.Min(Scale(320), mWindowSize.x * fraction)));
                var rect = GUILayoutUtility.GetLastRect();
                DrawIcon(Icon.Search, rect.x + field.padding.left, rect.center.y, search, cText3);
                if (query.Length == 0 && Event.current.type == EventType.Repaint && GUI.GetNameOfFocusedControl() != name)
                    GUI.Label(rect, prompt, WithIcon(placeholder));
                return query;
            }

            private void DrawMods(int tabId)
            {
                var mods = modEntries;
                GUILayout.Space(Scale(14));
                GUILayout.BeginHorizontal();
                var previous = mModFilter;
                mModFilter = SearchField("umm filter", mModFilter, T("mods.search"), 0.35f);
                if (mModFilter.Length > 0 && IconButton(Icon.Close, T("clear"), link, GUILayout.ExpandWidth(false)))
                    mModFilter = "";
                GUILayout.FlexibleSpace();
                // Counted once per frame on Layout; each OnGUI pass after it reuses the result.
                if (Event.current.type == EventType.Layout)
                {
                    mFailedCount = mods.Count(x => x.ErrorOnLoading) + externalMods.Count(x => x.Problem != null);
                    mTotalCount = mods.Count + externalMods.Count;
                    if (mFailedCount == 0)
                        mFailedOnly = false;
                }
                var failed = mFailedCount;
                var total = mTotalCount;
                var failedOnly = mFailedOnly;
                if (failed == 0)
                    GUILayout.Label(Tn("mods.count", total), inlineMuted, GUILayout.ExpandWidth(false));
                else
                {
                    GUILayout.BeginHorizontal(segments, GUILayout.ExpandWidth(false));
                    if (GUILayout.Toggle(!mFailedOnly, Tn("mods.count", total), segment, GUILayout.ExpandWidth(false)))
                        failedOnly = false;
                    if (IconToggle(failedOnly, Icon.Error, T("mods.failed_count", "count", failed), segment, GUILayout.ExpandWidth(false)))
                        failedOnly = true;
                    GUILayout.EndHorizontal();
                }
                if (failedOnly != mFailedOnly || previous != mModFilter)
                    mScrollPosition[tabId] = Vector2.zero;
                mFailedOnly = failedOnly;
                if (GUILayout.Button(T("mods.open_folder"), button, GUILayout.ExpandWidth(false)))
                    OpenFolder(modsPath);
                GUILayout.EndHorizontal();
                GUILayout.Space(Scale(6));
                DrawUpdates();

                mScrollPosition[tabId] = GUILayout.BeginScrollView(mScrollPosition[tabId]);
                // Opening or closing a mod waits for the next frame, so this frame draws what its Layout pass measured.
                var open = ShowModSettings;
                var next = open;
                var shown = 0;
                for (int i = 0, c = mods.Count; i < c; i++)
                {
                    if (mFailedOnly && !mods[i].ErrorOnLoading)
                        continue;
                    var name = string.IsNullOrEmpty(mods[i].Info.DisplayName) ? mods[i].Info.Id : mods[i].Info.DisplayName;
                    if (mModFilter.Length > 0 && name.IndexOf(mModFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    if (shown++ > 0)
                        GUILayout.Box(GUIContent.none, divider);
                    else if (externalMods.Count > 0)
                        GUILayout.Label("UnityModManager", section);
                    DrawMod(i, mods[i], name, open == i, ref next);
                }
                MelonPrefs.BeginFrame(mModFilter, externalMods);
                string loader = null;
                foreach (var mod in externalMods)
                {
                    if (mFailedOnly && mod.Problem == null)
                        continue;
                    if (mModFilter.Length > 0 && (mod.Name ?? "").IndexOf(mModFilter, StringComparison.OrdinalIgnoreCase) < 0 && !MelonPrefs.HasFor(mod))
                        continue;
                    shown++;
                    if (mod.Loader != loader)
                        GUILayout.Label(loader = mod.Loader, section);
                    else
                        GUILayout.Box(GUIContent.none, divider);
                    DrawExternalMod(mod);
                }
                if (!mFailedOnly)
                    MelonPrefs.DrawUnmatched(ref shown);
                MelonPrefs.EndFrame();
                if (total == 0 && shown == 0)
                    GUILayout.Label(T("mods.none", "path", modsPath), muted);
                else if (shown == 0)
                    GUILayout.Label(T("mods.no_match", "query", mModFilter), muted);
                GUILayout.EndScrollView();

                if (next != open)
                    ShowModSettings = next;
            }

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void DrawMod(int i, ModEntry mod, string name, bool open, ref int next)
            {
                var expandable = mod.OnGUI != null || mod.CanReload;
                var expanded = next == i;

                GUILayout.BeginHorizontal(row);
                if (!forbidDisableMods)
                {
                    var enabled = GUILayout.Toggle(mod.Enabled, "", toggleSwitch);
                    if (enabled != mod.Enabled)
                    {
                        mod.Enabled = enabled;
                        if (enabled || mod.Toggleable)
                            mod.Active = enabled;
                    }
                }

                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                GUILayout.BeginHorizontal();
                var nameStyle = mod.Enabled ? modName : modNameOff;
                if (!expandable)
                    GUILayout.Label(name, nameStyle, GUILayout.ExpandWidth(false));
                else if (GUILayout.Button(name, nameStyle, GUILayout.ExpandWidth(false)))
                    expanded = !expanded;
                GUILayout.Label(mod.Info.Version, inlineMuted, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                var details = RowText(mod, DetailsKey(mod), null);
                if (details != null)
                    GUILayout.Label(details, detail);
                GUILayout.EndVertical();

                if (mod.NewestVersion != null)
                    IconLabel(Icon.Update, T("mods.update_to", "version", mod.NewestVersion), inlineAccent, GUILayout.ExpandWidth(false));
                if (mod.SaveFailed)
                    IconLabel(Icon.Error, T("mods.save_failed"), inlineDanger, GUILayout.ExpandWidth(false));
                else if (mod.ErrorOnLoading)
                    IconLabel(Icon.Error, T("mods.failed"), inlineDanger, GUILayout.ExpandWidth(false));
                else if (mod.Active && !mod.Enabled)
                    IconLabel(Icon.Warning, T("mods.off_after_restart"), inlineWarn, GUILayout.ExpandWidth(false));
                else if (!mod.Active && mod.Enabled)
                    IconLabel(Icon.Warning, T("mods.not_loaded"), inlineWarn, GUILayout.ExpandWidth(false));
                if (!string.IsNullOrEmpty(mod.Info.HomePage) && IconButton(Icon.External, T("mods.home_page"), link, GUILayout.ExpandWidth(false)))
                    Application.OpenURL(mod.Info.HomePage);
                if (expandable)
                    expanded = IconToggle(expanded, Icon.Options, T("mods.options"), chip, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();

                if (expanded != (next == i))
                    next = expanded ? i : -1;

                if (!open)
                    return;
                GUILayout.BeginHorizontal();
                if (!forbidDisableMods)
                    GUILayout.Space(toggleSwitch.fixedWidth + toggleSwitch.margin.right);
                GUILayout.BeginVertical(panel);
                if (mod.CanReload)
                {
                    GUILayout.BeginHorizontal();
                    if (IconButton(Icon.Reload, T("mods.reload"), button, GUILayout.ExpandWidth(false)))
                        mod.Reload();
                    if (IconButton(Icon.Close, T("mods.unload"), button, GUILayout.ExpandWidth(false)) && mod.Unload())
                    {
                        mod.Enabled = false;
                        next = -1;
                    }
                    GUILayout.EndHorizontal();
                }
                if (mod.Active && mod.OnGUI != null)
                {
                    try
                    {
                        mod.OnGUI(mod);
                    }
#if IL2CPP
                    catch (Il2CppException ex) when (ex.Message != null && ex.Message.IndexOf("ExitGUIException", StringComparison.Ordinal) >= 0)
                    {
                        throw;
                    }
#else
                    catch (ExitGUIException)
                    {
                        throw;
                    }
#endif
                    catch (Exception e)
                    {
                        mod.Logger.LogException("OnGUI", e);
                        ShowModSettings = -1;
                        GUIUtility.ExitGUI();
                    }
                }
                else if (!mod.CanReload)
                {
                    GUILayout.Label(T("mods.turn_on_for_options"), muted);
                }
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
            }

            // Same row as a UMM mod, without the switch: MelonLoader and BepInEx have no way to turn one off.
            // MelonLoader mods with MelonPreferences show the same Options button and panel as UMM mods.
#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void DrawExternalMod(ExternalMod mod)
            {
                var expandable = MelonPrefs.HasFor(mod);
                var open = expandable && MelonPrefs.IsOpen(mod);
                var expanded = expandable && MelonPrefs.IsNextOpen(mod);

                GUILayout.BeginHorizontal(row);
                // The switch's own slot, margins included, so the name lines up with UMM mods.
                if (!forbidDisableMods)
                    GUILayoutUtility.GetRect(GUIContent.none, toggleSwitch);
                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                GUILayout.BeginHorizontal();
                var nameStyle = mod.Problem == null ? modName : modNameOff;
                if (!expandable)
                    GUILayout.Label(mod.Name, nameStyle, GUILayout.ExpandWidth(false));
                else if (GUILayout.Button(mod.Name, nameStyle, GUILayout.ExpandWidth(false)))
                    expanded = !expanded;
                GUILayout.Label(mod.Version, inlineMuted, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                GUILayout.Label(RowText(null, LanguageKey(), mod), detail);
                GUILayout.EndVertical();
                if (mod.Problem != null)
                    IconLabel(Icon.Error, T("mods.failed"), inlineDanger, GUILayout.ExpandWidth(false));
                if (expandable)
                    expanded = IconToggle(expanded, Icon.Options, T("mods.options"), chip, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();

                if (expandable)
                    MelonPrefs.SetNextOpen(mod, expanded);

                if (open)
                    MelonPrefs.DrawModPanel(mod);
            }

            private bool mLogModListOpen;
            private int mLogExportIndex;
            private Rect mLogModButton, mLogModList;
            private Vector2 mLogModListScroll;
            private readonly int mLogModListId = GetNextWindowId();

            private static int LogModCount => modEntries.Count + externalMods.Count;

            private static string LogModLabel(int index)
            {
                if (index < modEntries.Count)
                {
                    var m = modEntries[index];
                    return string.IsNullOrEmpty(m.Info.DisplayName) ? m.Info.Id : m.Info.DisplayName;
                }
                var ext = externalMods[index - modEntries.Count];
                return $"{ext.Name} ({ext.Loader})";
            }

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void DrawLogs(int tabId, ref Action buttons)
            {
                GUILayout.Space(Scale(8));
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("logs.mod_export"), inlineMuted, GUILayout.ExpandWidth(false));
                var count = LogModCount;
                if (count == 0)
                {
                    GUILayout.Label(T("logs.no_mods"), inlineMuted, GUILayout.ExpandWidth(false));
                }
                else
                {
                    if (mLogExportIndex >= count)
                        mLogExportIndex = 0;
                    if (DropdownButton(LogModLabel(mLogExportIndex), button, GUILayout.ExpandWidth(false)))
                        mLogModListOpen = !mLogModListOpen;
                    if (Event.current.type == EventType.Repaint)
                    {
                        var r = GUILayoutUtility.GetLastRect();
                        var p = GUIUtility.GUIToScreenPoint(r.position);
                        mLogModButton = new Rect(p.x, p.y, r.width, r.height);
                    }
                    if (IconButton(Icon.Logs, T("mods.export_log"), primary, GUILayout.ExpandWidth(false)))
                    {
                        mLogModListOpen = false;
                        if (mLogExportIndex < modEntries.Count)
                            ExportModLog(modEntries[mLogExportIndex]);
                        else
                            ExportModLog(externalMods[mLogExportIndex - modEntries.Count]);
                    }
                    if (mExportNotice != null && Time.realtimeSinceStartup < mExportNoticeUntil)
                    {
                        GUILayout.Space(Scale(8));
                        IconLabel(mExportError ? Icon.Error : Icon.Apply, mExportNotice, mExportError ? inlineDanger : inlineAccent, GUILayout.ExpandWidth(false));
                    }
                }
                GUILayout.EndHorizontal();

                GUILayout.Space(Scale(8));
                GUILayout.BeginHorizontal();
                var previous = mLogFilter;
                mLogFilter = SearchField("umm logs", mLogFilter, T("logs.search"), 0.4f);
                if (mLogFilter.Length > 0 && IconButton(Icon.Close, T("clear"), link, GUILayout.ExpandWidth(false)))
                    mLogFilter = "";
                GUILayout.FlexibleSpace();
                var errors = IconToggle(mLogErrorsOnly, Icon.Error, T("logs.errors"), segment, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                if (previous != mLogFilter || errors != mLogErrorsOnly)
                    mScrollPosition[tabId] = Vector2.zero;
                mLogErrorsOnly = errors;

                var scrollToBottom = false;
                if (Event.current.type == EventType.Repaint)
                {
                    scrollToBottom = mScrollPositionMax == mScrollPosition[tabId];
                }

                mScrollPosition[tabId] = GUILayout.BeginScrollView(mScrollPosition[tabId]);

                GUILayout.BeginVertical(panel);

                // Other threads log meanwhile, so Layout takes a copy and the passes after it draw that same copy.
                if (Event.current.type == EventType.Layout || mLogLines == null)
                    mLogLines = Logger.HistoryTail();
                var any = false;
                foreach (var line in mLogLines)
                {
                    var error = line.Contains("[Error]") || line.Contains("[Exception]");
                    if ((mLogErrorsOnly && !error) || (mLogFilter.Length > 0 && line.IndexOf(mLogFilter, StringComparison.OrdinalIgnoreCase) < 0))
                        continue;
                    any = true;
                    GUILayout.Label(line, error ? logError : logLine);
                }
                if (!any)
                    GUILayout.Label(T("logs.empty"), muted);

                GUILayout.EndVertical();

                var verticalHeight = 0f;
                if (Event.current.type == EventType.Repaint)
                {
                    Rect r = GUILayoutUtility.GetLastRect();
                    verticalHeight = r.height + r.y * 2;
                }

                GUILayout.EndScrollView();

                if (Event.current.type == EventType.Repaint)
                {
                    Rect r = GUILayoutUtility.GetLastRect();
                    mScrollPositionMax = new Vector2(0, Mathf.Max(0, verticalHeight - r.height));

                    if (scrollToBottom)
                    {
                        mScrollPosition[tabId] = mScrollPositionMax;
                    }
                }

                buttons += delegate
                {
                    if (IconButton(Icon.Delete, T("clear"), button, GUILayout.ExpandWidth(false)))
                    {
                        Logger.Clear();
                    }
                    if (IconButton(Icon.External, T("logs.open_detailed"), button, GUILayout.ExpandWidth(false)))
                    {
                        OpenUnityFileLog();
                    }
                };
            }

            private void DrawLogModList()
            {
                var mouse = Event.current.mousePosition;
                var count = LogModCount;
                if (count == 0 || tabs[tabId] != "Logs" || Event.current.type == EventType.MouseDown && !mLogModButton.Contains(mouse) && !mLogModList.Contains(mouse))
                {
                    mLogModListOpen = false;
                    return;
                }
                var b = mLogModButton;
                mLogModListDelegate ??= WrapWindow(id =>
                {
                    var total = LogModCount;
                    var scroll = total > 8;
                    if (scroll)
                        mLogModListScroll = GUILayout.BeginScrollView(mLogModListScroll, GUILayout.Height(Scale(260)));
                    for (var i = 0; i < total; i++)
                    {
                        if (GUILayout.Toggle(i == mLogExportIndex, LogModLabel(i), option) && i != mLogExportIndex)
                        {
                            mLogExportIndex = i;
                            mLogModListOpen = false;
                        }
                    }
                    if (scroll)
                        GUILayout.EndScrollView();
                });
                mLogModList = GUILayout.Window(mLogModListId, new Rect(b.x, b.yMax + Scale(4), 0, 0), mLogModListDelegate, "", dropdownList, GUILayout.MinWidth(Mathf.Max(b.width, Scale(220))));
                GUI.BringWindowToFront(mLogModListId);
            }

            private readonly object mExportLock = new object();
            private string mPendingExportPath;
            private string mPendingExportError;
            private string mExportNotice;
            private bool mExportError;
            private float mExportNoticeUntil;

            private void PollLogExport()
            {
                string path, error;
                lock (mExportLock)
                {
                    path = mPendingExportPath;
                    error = mPendingExportError;
                    mPendingExportPath = null;
                    mPendingExportError = null;
                }
                if (path != null)
                {
                    var shown = path;
                    var root = GameRootDir;
                    if (!string.IsNullOrEmpty(root) && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        shown = path.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    mExportNotice = T("mods.log_exported", "path", shown);
                    mExportError = false;
                    mExportNoticeUntil = Time.realtimeSinceStartup + 6f;
                    OpenFolder(Path.GetDirectoryName(path), path);
                }
                else if (error != null)
                {
                    mExportNotice = T("mods.log_export_failed", "error", error);
                    mExportError = true;
                    mExportNoticeUntil = Time.realtimeSinceStartup + 6f;
                }
            }

            private static void OpenFolder(string dir, string selectFile = null)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    return;
                try
                {
                    var target = "\"" + (selectFile ?? dir).Replace("\"", "\\\"") + "\"";
                    if (Path.DirectorySeparatorChar == '\\')
                    {
                        using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", (selectFile == null ? "" : "/select,") + target) { UseShellExecute = false })) { }
                        return;
                    }
                    if (IsMacPlatform())
                    {
                        using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("open", (selectFile == null ? "" : "-R ") + target) { UseShellExecute = false })) { }
                        return;
                    }
                    using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open", "\"" + dir.Replace("\"", "\\\"") + "\"") { UseShellExecute = false })) { }
                }
                catch
                {
                    try { Application.OpenURL(new Uri(dir).AbsoluteUri); } catch { }
                }
            }

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void ExportModLog(ModEntry mod)
            {
                var displayName = string.IsNullOrEmpty(mod.Info.DisplayName) ? mod.Info.Id : mod.Info.DisplayName;
                var targets = new List<string>();
                if (!string.IsNullOrEmpty(mod.Info.Id)) targets.Add(mod.Info.Id);
                if (!string.IsNullOrEmpty(mod.Info.DisplayName)) targets.Add(mod.Info.DisplayName);
                var status = $"Enabled={mod.Enabled}, Active={mod.Active}, ErrorOnLoading={mod.ErrorOnLoading}";
                StartModLogExport(mod.Info.Id, displayName, mod.Info.Version, "UnityModManager", status, targets);
            }

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void ExportModLog(ExternalMod mod)
            {
                var targets = new List<string>();
                if (!string.IsNullOrEmpty(mod.Name)) targets.Add(mod.Name);
                if (mod.Loader == "BepInEx" && !string.IsNullOrEmpty(mod.Detail)) targets.Add(mod.Detail);
                var status = mod.Problem == null ? "Loaded" : $"Failed ({mod.Problem})";
                StartModLogExport(mod.Name, mod.Name, mod.Version, mod.Loader, status, targets);
            }

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void StartModLogExport(string modId, string displayName, string modVersion, string loader, string status, List<string> targetTags)
            {
                var otherTags = new List<string>();
                var summary = new List<string>(modEntries.Count + externalMods.Count);
                for (var i = 0; i < modEntries.Count; i++)
                {
                    var m = modEntries[i];
                    if (!string.IsNullOrEmpty(m.Info.Id)) otherTags.Add(m.Info.Id);
                    if (!string.IsNullOrEmpty(m.Info.DisplayName)) otherTags.Add(m.Info.DisplayName);
                    var mName = string.IsNullOrEmpty(m.Info.DisplayName) ? m.Info.Id : m.Info.DisplayName;
                    var state = m.ErrorOnLoading ? "Failed" : m.Active ? "Active" : m.Enabled ? "NotLoaded" : "Disabled";
                    summary.Add($"[UMM] {mName} ({m.Info.Id}) v{m.Info.Version} ({state})");
                }
                for (var i = 0; i < externalMods.Count; i++)
                {
                    var e = externalMods[i];
                    if (!string.IsNullOrEmpty(e.Name)) otherTags.Add(e.Name);
                    if (e.Loader == "BepInEx" && !string.IsNullOrEmpty(e.Detail)) otherTags.Add(e.Detail);
                    summary.Add($"[{e.Loader}] {e.Name} v{e.Version}" + (e.Problem != null ? " (Failed)" : ""));
                }

                Logger.CaptureEnvironment(out var unityLogPath, out var gameName, out var gameVer, out var unityVer);
                var installedSummary = summary.ToArray();

                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        var outPath = Logger.ExportModLog(modId, displayName, modVersion, loader, status, targetTags, otherTags, installedSummary, unityLogPath, gameName, gameVer, unityVer);
                        Logger.Log($"Exported log for '{displayName}' to '{outPath}'.");
                        lock (mExportLock)
                        {
                            mPendingExportPath = outPath;
                            mPendingExportError = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException("ExportModLog", ex);
                        lock (mExportLock)
                        {
                            mPendingExportPath = null;
                            mPendingExportError = ex.Message;
                        }
                    }
                });
            }

            // A row's text, kept until what it is built from changes: the language and, for a UMM mod, its
            // custom requirements and the state of each mod it requires. The key is a hash of those, read without
            // allocating, so an unchanged row costs no strings per frame.
            private readonly Dictionary<object, KeyValuePair<int, string>> mRowText = new Dictionary<object, KeyValuePair<int, string>>();

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private string RowText(ModEntry mod, int key, ExternalMod external)
            {
                var owner = (object)mod ?? external;
                if (mRowText.TryGetValue(owner, out var cached) && cached.Key == key)
                    return cached.Value;
                var text = mod != null ? Details(mod) : About(external);
                mRowText[owner] = new KeyValuePair<int, string>(key, text);
                return text;
            }

            private static int LanguageKey() => CurrentLanguage.GetHashCode();

            private static readonly List<PopupWindow> mPopupToRemove = new List<PopupWindow>();
            private static Dictionary<string, ModEntry> modByIdCache;
            private static int modByIdCount = -1;

            private static ModEntry GetModById(string id)
            {
                if (modByIdCache == null || modByIdCount != modEntries.Count)
                {
                    modByIdCache ??= new Dictionary<string, ModEntry>(modEntries.Count, StringComparer.Ordinal);
                    modByIdCache.Clear();
                    for (var i = 0; i < modEntries.Count; i++)
                    {
                        var entry = modEntries[i];
                        if (entry?.Info?.Id != null && !modByIdCache.ContainsKey(entry.Info.Id))
                            modByIdCache[entry.Info.Id] = entry;
                    }
                    modByIdCount = modEntries.Count;
                }
                return id != null && modByIdCache.TryGetValue(id, out var found) ? found : null;
            }

            private static int DetailsKey(ModEntry mod)
            {
                unchecked
                {
                    var key = LanguageKey() * 31 + (mod.CustomRequirements?.GetHashCode() ?? 0);
                    foreach (var item in mod.Requirements)
                    {
                        var found = GetModById(item.Key);
                        key = key * 31 + (found == null ? 1 : found.Active ? 2 : 3);
                        key = key * 31 + (found?.Version?.GetHashCode() ?? 0);
                    }
                    return key;
                }
            }

            private static string About(ExternalMod mod) => mod.Problem != null
                ? $"<color={Html(cDanger)}>{T(mod.Problem, "name", mod.ProblemArg)}</color>"
                : mod.Author == null ? T(mod.Detail)
                : mod.Detail == "kind.mod" ? $"by {mod.Author}" : $"{T(mod.Detail)} by {mod.Author}";

            // Requirement problems in red; null when there is nothing to say.
            private static string Details(ModEntry mod)
            {
                var danger = Html(cDanger);
                if (mod.ManagerVersion > GetVersion())
                    return $"<color={danger}>{T("mods.needs_manager", "version", mod.Info.ManagerVersion)}</color>";
                if (gameVersion != VER_0 && mod.GameVersion > gameVersion)
                    return $"<color={danger}>{T("mods.needs_game", "version", mod.Info.GameVersion)}</color>";

                mJoinList.Clear();
                foreach (var item in mod.Requirements)
                {
                    var found = FindMod(item.Key);
                    var problem = found == null ? "requires.missing" : !found.Active ? "requires.inactive" : item.Value != null && item.Value > found.Version ? "requires.outdated" : null;
                    mJoinList.Add(problem == null ? item.Key : $"<color={danger}>{item.Key} ({T(problem)})</color>");
                }
                var requires = mJoinList.Count > 0 ? T("mods.requires", "mods", string.Join(", ", mJoinList.ToArray())) : null;
                if (string.IsNullOrEmpty(mod.CustomRequirements))
                    return requires;
                return requires == null ? mod.CustomRequirements : mod.CustomRequirements + "    " + requires;
            }

            private void DrawSettings(int tabId)
            {
                GUILayout.Space(Scale(10));
                GUILayout.BeginHorizontal(segments, GUILayout.ExpandWidth(false));
                if (ToggleGroup(ref mSettingsPage, new[] { T("settings.general"), T("settings.appearance"), T("settings.mod_hotkeys") }, segment, GUILayout.ExpandWidth(false)))
                {
                    mScrollPosition[tabId] = Vector2.zero;
                    mLanguageListOpen = false;
                }
                GUILayout.EndHorizontal();
                mScrollPosition[tabId] = GUILayout.BeginScrollView(mScrollPosition[tabId]);
                switch (mSettingsPage)
                {
                    case 0: DrawGeneralSettings(); break;
                    case 1: DrawAppearanceSettings(); break;
                    case 2: DrawModHotkeys(); break;
                }
                GUILayout.EndScrollView();
            }

            private void DrawGeneralSettings()
            {
                GUILayout.Space(Scale(12));
                GUILayout.BeginVertical(panel);
                Setting(T("language"));
                if (DropdownButton(LanguageName(Array.IndexOf(languageCodes, Params.Language)), button, GUILayout.ExpandWidth(false)))
                    mLanguageListOpen = !mLanguageListOpen;
                if (Event.current.type == EventType.Repaint)
                {
                    var r = GUILayoutUtility.GetLastRect();
                    var p = GUIUtility.GUIToScreenPoint(r.position);
                    mLanguageButton = new Rect(p.x, p.y, r.width, r.height);
                }
                GUILayout.EndHorizontal();

                var extras = Params.AdditionalHotkeys;
                for (int i = 0; i <= extras.Count; i++)
                {
                    var key = i == 0 ? Params.Hotkey : extras[i - 1];
                    Setting(i == 0 ? T("settings.hotkey") : "");
                    DrawKeybindingSmart(key, T("settings.umm_hotkey"), _ => Params.NormalizeHotkeys(), null, GUILayout.ExpandWidth(false));
                    if (i == 0 && key.keyCode == KeyCode.None)
                        GUILayout.Label(T("settings.hotkey_none"), valueLabel);
                    else if (IconButton(Icon.Close, T("clear"), button, GUILayout.ExpandWidth(false)))
                    {
                        key.Change(KeyCode.None);
                        Params.NormalizeHotkeys();
                    }
                    if (i == extras.Count && key.keyCode != KeyCode.None &&
                        GUILayout.Button(T("settings.hotkey_add"), button, GUILayout.ExpandWidth(false)))
                        extras.Add(new KeyBinding());
                    GUILayout.EndHorizontal();
                }

                Setting(T("settings.open_on_startup"));
                Params.ShowOnStart = GUILayout.Toggle(Params.ShowOnStart != 0, "", toggleSwitch) ? 1 : 0;
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();

                GUILayout.Label(T("settings.updates"), section);
                GUILayout.BeginVertical(panel);
                Setting(T("settings.check_updates"));
                GUILayout.BeginHorizontal(segments, GUILayout.ExpandWidth(false));
                ToggleGroup(Params.CheckUpdates, Array.ConvertAll(mCheckUpdateStrings, s => T(s)), i => { Params.CheckUpdates = i; }, segment, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                GUILayout.EndHorizontal();

                if (Installer.Available)
                {
                    Setting(T("settings.auto_update"));
                    Params.AutoUpdate = GUILayout.Toggle(Params.AutoUpdate, "", toggleSwitch);
                    GUILayout.Label(T("settings.auto_update_hint"), settingHint, GUILayout.MinWidth(1));
                    GUILayout.EndHorizontal();
                }

                Setting(T("settings.hot_reload"));
                Params.HotReload = GUILayout.Toggle(Params.HotReload, "", toggleSwitch);
                GUILayout.Label(T("settings.hot_reload_hint"), settingHint, GUILayout.MinWidth(1));
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();

            }

            private void DrawAppearanceSettings()
            {
                GUILayout.Label(T("settings.window"), section);
                GUILayout.BeginVertical(panel);
                Setting(T("settings.width"));
                mExpectedWindowSize.x = Slider(mExpectedWindowSize.x, Mathf.Min(Screen.width, 960), Screen.width);
                GUILayout.Label((int)mExpectedWindowSize.x + " px", valueLabel, GUILayout.Width(Scale(80)));
                GUILayout.EndHorizontal();
                Setting(T("settings.height"));
                mExpectedWindowSize.y = Slider(mExpectedWindowSize.y, Mathf.Min(Screen.height, 720), Screen.height);
                GUILayout.Label((int)mExpectedWindowSize.y + " px", valueLabel, GUILayout.Width(Scale(80)));
                GUILayout.EndHorizontal();
                Setting("");
                if (GUILayout.Button(T("settings.reset_size"), button, GUILayout.ExpandWidth(false)))
                    mExpectedWindowSize = ClampWindowSize(Vector2.zero);
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                if (Released() && SizeChanged())
                {
                    mWindowSize.x = (int)mExpectedWindowSize.x;
                    mWindowSize.y = (int)mExpectedWindowSize.y;
                    CalculateWindowPos();
                    Params.WindowWidth = mWindowSize.x;
                    Params.WindowHeight = mWindowSize.y;
                }

                GUILayout.Label(T("settings.appearance"), section);
                GUILayout.BeginVertical(panel);
                Setting(T("settings.font"));
                if (GUILayout.Button(string.IsNullOrEmpty(Params.UIFont) ? T(BuiltInFont) : Params.UIFont, button, GUILayout.ExpandWidth(false)))
                {
                    ShowFontPicker();
                }
                GUILayout.EndHorizontal();
                Setting(T("settings.scale"));
                mExpectedUIScale = Mathf.Round(Slider(mExpectedUIScale, MinScale, MaxScale) * 20f) / 20f;
                GUILayout.Label(Mathf.RoundToInt(mExpectedUIScale * 100) + "%", valueLabel, GUILayout.Width(Scale(80)));
                GUILayout.EndHorizontal();
                Setting("");
                if (GUILayout.Button(T("settings.reset_scale"), button, GUILayout.ExpandWidth(false)))
                    mExpectedUIScale = 1f;
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                if (Released() && mUIScale != mExpectedUIScale)
                {
                    mUIScaleChanged = true;
                    mUIScale = mExpectedUIScale;
                    Params.UIScale = mUIScale;
                }

            }

            private void DrawModHotkeys()
            {
                GUILayout.Space(Scale(12));
                var mods = modEntries;
                if (mods.Count == 0)
                {
                    GUILayout.Label(T("settings.no_hotkeys"), muted);
                    return;
                }
                GUILayout.BeginVertical(panel);
                for (int i = 0, c = mods.Count; i < c; i++)
                {
                    Setting(string.IsNullOrEmpty(mods[i].Info.DisplayName) ? mods[i].Info.Id : mods[i].Info.DisplayName);
                    DrawKeybindingSmart(mods[i].Hotkey, T("settings.hotkey"), null, GUILayout.ExpandWidth(false));
                    GUILayout.EndHorizontal();
                }

                GUILayout.EndVertical();
            }

            // Settings > Language: the list opens below its button as a window of its own, so it lies over the settings after
            // it and takes their clicks; a choice or a click anywhere else closes it.
            private bool mLanguageListOpen;
            private Rect mLanguageButton, mLanguageList;
            private readonly int mLanguageListId = GetNextWindowId();

            private static string LanguageName(int i) => i <= 0 ? T(languageNames[0]) : languageNames[i];

            private void DrawLanguageList()
            {
                var mouse = Event.current.mousePosition;
                if (tabs[tabId] != "Settings" || Event.current.type == EventType.MouseDown && !mLanguageButton.Contains(mouse) && !mLanguageList.Contains(mouse))
                {
                    mLanguageListOpen = false;
                    return;
                }
                var b = mLanguageButton;
                mLanguageListDelegate ??= WrapWindow(id =>
                {
                    var current = Mathf.Max(0, Array.IndexOf(languageCodes, Params.Language));
                    for (var i = 0; i < languageCodes.Length; i++)
                    {
                        if (GUILayout.Toggle(i == current, LanguageName(i), option) && i != current)
                        {
                            Params.Language = languageCodes[i];
                            ++mExploreRequest;
                            mExploreBusy = false;
                            ClearExplore();
                            mLanguageListOpen = false;
                            // Chinese has its own font: restyle with it.
                            mUIScaleChanged = true;
                        }
                    }
                });
                mLanguageList = GUILayout.Window(mLanguageListId, new Rect(b.x, b.yMax + Scale(4), 0, 0), mLanguageListDelegate, "", dropdownList, GUILayout.MinWidth(Mathf.Max(b.width, Scale(160))));
                GUI.BringWindowToFront(mLanguageListId);
            }

            // Starts a settings row; the caller adds its controls and ends the row.
            private static void Setting(string label)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(label, settingLabel);
            }

            // A slider's value or a reset takes effect once no control is held: resizing or rescaling the window while a
            // slider is dragged would move the slider under the mouse.
            private static bool Released() => GUIUtility.hotControl == 0;

            // A slider centred on a settings row.
            private static float Slider(float value, float min, float max)
            {
                var r = GUILayoutUtility.GetRect(GUIContent.none, sliderRow, GUILayout.ExpandWidth(true));
                if (min >= max)
                    return min;
                var h = GUI.skin.horizontalSlider.fixedHeight;
                return HorizontalSlider(new Rect(r.x, r.y + (r.height - h) / 2, r.width, h), value, min, max);
            }

            static readonly bool linuxSlider = IsLinuxPlatform();
            static float sliderGrabOffset;

            internal static float SliderDragValue(float x, float offset, float travel, float start, float end)
            {
                var fraction = Math.Max(0f, Math.Min(1f, (x - offset) / travel));
                return start + fraction * (end - start);
            }

            static float HorizontalSlider(Rect rect, float value, float start, float end)
            {
                if (!linuxSlider)
                    return GUI.HorizontalSlider(rect, value, start, end);

                var id = GUIUtility.GetControlID("NeoUMMSlider".GetHashCode(), FocusType.Passive, rect);
                var e = Event.current;
                var thumb = GUI.skin.horizontalSliderThumb;
                var travel = rect.width - thumb.fixedWidth;
                var fraction = start == end ? 0f : Mathf.Clamp01((value - start) / (end - start));
                var handle = new Rect(rect.x + fraction * travel, rect.center.y - thumb.fixedHeight / 2, thumb.fixedWidth, thumb.fixedHeight);
                var x = e.mousePosition.x - rect.x;
                switch (e.GetTypeForControl(id))
                {
                    case EventType.MouseDown:
                        if (!GUI.enabled || e.button != 0 || travel <= 0 || start == end || !rect.Contains(e.mousePosition))
                            return value;
                        GUIUtility.hotControl = id;
                        var grabbed = handle.Contains(e.mousePosition);
                        sliderGrabOffset = grabbed ? e.mousePosition.x - handle.x : thumb.fixedWidth / 2;
                        e.Use();
                        if (grabbed)
                            return value;
                        break;
                    case EventType.MouseMove:
                    case EventType.MouseDrag:
                        if (GUIUtility.hotControl != id || travel <= 0)
                            return value;
                        e.Use();
                        break;
                    case EventType.MouseUp:
                        if (GUIUtility.hotControl == id && e.button == 0)
                        {
                            GUIUtility.hotControl = 0;
                            e.Use();
                        }
                        return value;
                    case EventType.Repaint:
                        var active = GUIUtility.hotControl == id;
                        GUI.skin.horizontalSlider.Draw(rect, GUIContent.none, rect.Contains(e.mousePosition), active, false, false);
                        thumb.Draw(handle, GUIContent.none, handle.Contains(e.mousePosition), active, false, false);
                        return value;
                    default:
                        return value;
                }
                var next = SliderDragValue(x, sliderGrabOffset, travel, start, end);
                if (next != value)
                    GUI.changed = true;
                return next;
            }

            private void ShowFontPicker()
            {
                // Listing the OS fonts takes about a second with a few hundred installed, so it waits for this click.
                if (mOSfonts == null)
                {
#if IL2CPP
                    try
                    {
                        mOSfonts = Font.GetOSInstalledFontNames()?.ToArray() ?? Array.Empty<string>();
                    }
                    catch (Exception e)
                    {
                        Logger.Log($"Can't enumerate OS fonts: {e.Message}", "[Manager] [Warning] ");
                        mOSfonts = Array.Empty<string>();
                    }
#else
                    mOSfonts = Font.GetOSInstalledFontNames();
#endif
                }
                ShowWindow(static picker =>
                {
                    var ui = Instance;
                    if (ui == null)
                        return;
                    // The current font shows in the selected (accent) state.
                    var builtIn = string.IsNullOrEmpty(Params.UIFont);
                    if (GUILayout.Toggle(builtIn, T(BuiltInFont), option) != builtIn)
                        ui.SetFont(null, picker);
                    foreach (var font in ui.mOSfonts)
                    {
                        var current = font == Params.UIFont;
                        if (GUILayout.Toggle(current, font, option) != current)
                            ui.SetFont(font, picker);
                    }
                }, T("settings.font"), 0x4E554D46);
            }

#if IL2CPP
            [HideFromIl2Cpp]
#endif
            private void SetFont(string font, Window_GUI picker)
            {
                Params.UIFont = font;
                mUIScaleChanged = true;
                picker.Close();
            }

            private static string[] mCheckUpdateStrings = { "updates.never", "updates.daily", "updates.every_launch" };
            

            internal bool GameCursorVisible { get; set; }
            internal CursorLockMode GameCursorLockMode { get; set; }

            public void FirstLaunch()
            {
                if (mFirstLaunched || UnityModManager.Params.ShowOnStart == 0 && modEntries.All(x => !x.ErrorOnLoading))
                    return;

                ToggleWindow(true);
            }

            public void ToggleWindow()
            {
                ToggleWindow(!mOpened);
            }

            public void ToggleWindow(bool open)
            {
                if (open == mOpened)
                    return;
#if IL2CPP
                if (open && mGuiDisabled)
                    return;
#endif

                if (open)
                    mFirstLaunched = true;

                if (!open)
                {
                    mBranchMod = null;
                    mDetailsWindow?.Close();
                    var i = ShowModSettings;
                    ShowModSettings = -1;
                    mShowModSettings = i;
                }
                else
                {
                    ShowModSettings = mShowModSettings;
                }

                try
                {
                    mOpened = open;
                    BlockGameUI(open);
                    //if (!open)
                    //    SaveSettingsAndParams();
                    if (open)
                    {
                        GameCursorLockMode = Cursor.lockState;
                        GameCursorVisible = Cursor.visible;
                        
                        Cursor.visible = true;
                        Cursor.lockState = CursorLockMode.None;
                    }
                    else
                    {
                        Cursor.visible = GameCursorVisible;
                        Cursor.lockState = GameCursorLockMode;
                    }
                    GameScripts.OnToggleWindow(open);
                }
                catch (Exception e)
                {
                    Logger.LogException("ToggleWindow", e);
                }
            }

            private GameObject mCanvas = null;

            private void BlockGameUI(bool value)
            {
#if IL2CPP
                try
                {
                    if (value)
                    {
                        var canvasType = FindUnityType("UnityEngine.Canvas", "UnityEngine.UIModule", "UnityEngine");
                        var raycasterType = FindUnityType("UnityEngine.UI.GraphicRaycaster", "UnityEngine.UI");
                        var imageType = FindUnityType("UnityEngine.UI.Image", "UnityEngine.UI");
                        var rectTransformType = FindUnityType("UnityEngine.RectTransform", "UnityEngine.CoreModule", "UnityEngine");
                        if (canvasType == null || raycasterType == null || imageType == null || rectTransformType == null)
                            return;

                        mCanvas = new GameObject { name = "UMM blocking UI" };
                        DontDestroyOnLoad(mCanvas);
                        var canvas = CastIl2Cpp(mCanvas.AddComponent(Il2CppType.From(canvasType)), canvasType);
                        mCanvas.AddComponent(Il2CppType.From(raycasterType));
                        var renderModeProp = canvasType.GetProperty("renderMode", BindingFlags.Public | BindingFlags.Instance);
                        if (canvas != null && renderModeProp != null)
                            renderModeProp.SetValue(canvas, Enum.ToObject(renderModeProp.PropertyType, 0), null); // ScreenSpaceOverlay
                        if (canvas != null)
                            canvasType.GetProperty("sortingOrder", BindingFlags.Public | BindingFlags.Instance)?.SetValue(canvas, (int)Int16.MaxValue, null);

                        var panel = new GameObject { name = "Image" };
                        var image = CastIl2Cpp(panel.AddComponent(Il2CppType.From(imageType)), imageType);
                        panel.transform.SetParent(mCanvas.transform);
                        var rect = CastIl2Cpp(panel.GetComponent(Il2CppType.From(rectTransformType)), rectTransformType);
                        if (rect != null)
                        {
                            rectTransformType.GetProperty("anchorMin", BindingFlags.Public | BindingFlags.Instance)?.SetValue(rect, new Vector2(0, 0), null);
                            rectTransformType.GetProperty("anchorMax", BindingFlags.Public | BindingFlags.Instance)?.SetValue(rect, new Vector2(1, 1), null);
                            rectTransformType.GetProperty("offsetMin", BindingFlags.Public | BindingFlags.Instance)?.SetValue(rect, Vector2.zero, null);
                            rectTransformType.GetProperty("offsetMax", BindingFlags.Public | BindingFlags.Instance)?.SetValue(rect, Vector2.zero, null);
                        }
                        if (image != null)
                            imageType.GetProperty("color", BindingFlags.Public | BindingFlags.Instance)?.SetValue(image, new Color(0, 0, 0, 0.3f), null);
                    }
                    else if (mCanvas != null)
                    {
                        Destroy(mCanvas);
                        mCanvas = null;
                    }
                }
                catch (Exception e)
                {
                    Logger.Log($"Could not toggle blocking UI overlay: {e.Message}", "[Manager] [Warning] ");
                    if (mCanvas != null)
                    {
                        try { Destroy(mCanvas); } catch { }
                        mCanvas = null;
                    }
                }
#else
                try
                {
                    if (value)
                    {
                        mCanvas = new GameObject("UMM blocking UI", typeof(Canvas), typeof(GraphicRaycaster));
                        var canvas = mCanvas.GetComponent<Canvas>();
                        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                        canvas.sortingOrder = Int16.MaxValue;
                        DontDestroyOnLoad(mCanvas);
                        var panel = new GameObject("Image", typeof(Image));
                        panel.transform.SetParent(mCanvas.transform);
                        var rect = panel.GetComponent<RectTransform>();
                        rect.anchorMin = new Vector2(0, 0);
                        rect.anchorMax = new Vector2(1, 1);
                        rect.offsetMin = Vector2.zero;
                        rect.offsetMax = Vector2.zero;
                        panel.GetComponent<Image>().color = new Color(0, 0, 0, 0.3f);
                    }
                    else
                    {
                        if (mCanvas)
                            Destroy(mCanvas);
                    }
                }
                catch (Exception e)
                {
                    Logger.Log($"Could not toggle blocking UI: {e.Message}", "[Manager] [Warning] ");
                }
#endif
            }

#if IL2CPP
            private static object CastIl2Cpp(Component component, Type targetType)
            {
                if (component == null)
                    return null;
                return targetType.IsInstanceOfType(component)
                    ? component
                    : Activator.CreateInstance(targetType, component.Pointer);
            }

            private static Type FindUnityType(string fullName, params string[] assemblies)
            {
                foreach (var asmName in assemblies)
                {
                    var t = Type.GetType(fullName + ", " + asmName, false);
                    if (t != null)
                        return t;
                }
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = asm.GetType(fullName, false);
                    if (t != null)
                        return t;
                }
                return null;
            }
#endif

            private static RectOffset RectOffset(int left, int right, int top, int bottom)
            {
#if IL2CPP
                return new RectOffset { left = left, right = right, top = top, bottom = bottom };
#else
                return new RectOffset(left, right, top, bottom);
#endif
            }

            private static RectOffset RectOffset(int value)
            {
                return RectOffset(value, value, value, value);
            }

            private static RectOffset RectOffset(int x, int y)
            {
                return RectOffset(x, x, y, y);
            }

            private static int mLastWindowId = 0;

            public static int GetNextWindowId()
            {
                return ++mLastWindowId;
            }

            /// <summary>
            /// Renders question mark with a tooltip [0.25.0]
            /// </summary>
            public static void RenderTooltip(string str, GUIStyle style = null, params GUILayoutOption[] options)
            {
                BeginTooltip(str);
                EndTooltip(str, style, options);
            }

            /// <summary>
            /// Call after any GUILayout [0.28.2]
            /// </summary>
            public static void Tooltip(string str)
            {
                if (Event.current.type == EventType.Repaint && GUILayoutUtility.GetLastRect().Contains(Event.current.mousePosition))
                {
                    ShowTooltip(str);
                }
            }
        }

        //        [HarmonyPatch(typeof(Screen), "lockCursor", MethodType.Setter)]
        static class Screen_lockCursor_Patch
        {
            static bool Prefix(bool value)
            {
                if (UI.Instance != null && UI.Instance.Opened)
                {
                    if (value)
                    {
                        UI.Instance.GameCursorVisible = false;
                        UI.Instance.GameCursorLockMode = CursorLockMode.Locked;
                    }
                    else
                    {
                        UI.Instance.GameCursorLockMode = CursorLockMode.None;
                        UI.Instance.GameCursorVisible = true;
                    }
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    return false;
                }

                return true;
            }
        }
    }
}

