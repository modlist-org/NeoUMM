using System;

namespace UnityEngine
{
    public enum EventType
    {
        MouseDown = 0,
        MouseUp = 1,
        MouseMove = 2,
        MouseDrag = 3,
        KeyDown = 4,
        KeyUp = 5,
        ScrollWheel = 6,
        Repaint = 7,
        Layout = 8,
        DragUpdated = 9,
        DragPerform = 10,
        Ignore = 11,
        Used = 12,
        ValidateCommand = 13,
        ExecuteCommand = 14,
        DragExited = 15,
        ContextClick = 16,
        MouseEnterWindow = 20,
        MouseLeaveWindow = 21
    }

    public enum TextClipping
    {
        Overflow = 0,
        Clip = 1
    }

    public enum FocusType
    {
        Native = 0,
        Keyboard = 1,
        Passive = 2
    }

    public sealed class GUILayoutOption : Il2CppSystem.Object
    {
        public GUILayoutOption(IntPtr pointer) : base(pointer) { }
        public GUILayoutOption(Type type, Il2CppSystem.Object value) : base(IntPtr.Zero) { }

        public enum Type
        {
            fixedWidth,
            fixedHeight,
            minWidth,
            maxWidth,
            minHeight,
            maxHeight,
            stretchWidth,
            stretchHeight,
            alignStart,
            alignMiddle,
            alignEnd,
            alignJustify,
            equalSize,
            spacing
        }

        public Type type { get => throw null; set => throw null; }
        public Il2CppSystem.Object value { get => throw null; set => throw null; }
    }

    // Internal in Unity; public in generated interop. Used to rebuild members a game stripped (see Il2CppCompat).
    public class GUILayoutEntry : Il2CppSystem.Object
    {
        public GUILayoutEntry(IntPtr pointer) : base(pointer) { }
        public GUILayoutEntry(float _minWidth, float _maxWidth, float _minHeight, float _maxHeight, GUIStyle _style) : base(IntPtr.Zero) { }

        public static Rect kDummyRect { get => throw null; set => throw null; }

        public float minWidth { get => throw null; set => throw null; }
        public float maxWidth { get => throw null; set => throw null; }
        public float minHeight { get => throw null; set => throw null; }
        public float maxHeight { get => throw null; set => throw null; }
        public bool consideredForMargin { get => throw null; set => throw null; }
        public Rect rect { get => throw null; set => throw null; }
        public GUIStyle style { get => throw null; set => throw null; }

        public virtual void CalcWidth() => throw null;
        public virtual void CalcHeight() => throw null;
        public virtual void ApplyOptions(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GUILayoutOption> options) => throw null;
        public virtual void ApplyStyleSettings(GUIStyle style) => throw null;
    }

    public class GUILayoutGroup : GUILayoutEntry
    {
        public GUILayoutGroup(IntPtr pointer) : base(pointer) { }

        public Il2CppSystem.Collections.Generic.List<GUILayoutEntry> entries { get => throw null; set => throw null; }
        public bool isVertical { get => throw null; set => throw null; }
        public bool resetCoords { get => throw null; set => throw null; }
        public bool isWindow { get => throw null; set => throw null; }
        public int windowID { get => throw null; set => throw null; }
        public int m_Cursor { get => throw null; set => throw null; }

        public static GUILayoutEntry none { get => throw null; set => throw null; }

        public override void ApplyOptions(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GUILayoutOption> options) => throw null;
        public void ResetCursor() => throw null;
        public GUILayoutEntry GetNext() => throw null;
        public void Add(GUILayoutEntry e) => throw null;
    }

    public class GUIContent : Il2CppSystem.Object
    {
        public GUIContent(IntPtr pointer) : base(pointer) { }
        public GUIContent() : base(IntPtr.Zero) { }
        public GUIContent(string text) : base(IntPtr.Zero) { }
        public GUIContent(string text, Texture image, string tooltip) : base(IntPtr.Zero) { }

        public static GUIContent none { get => throw null; set => throw null; }
        public string text { get => throw null; set => throw null; }
        public Texture image { get => throw null; set => throw null; }
        public string tooltip { get => throw null; set => throw null; }
    }

    public sealed class GUIStyleState : Il2CppSystem.Object
    {
        public GUIStyleState(IntPtr pointer) : base(pointer) { }
        public GUIStyleState() : base(IntPtr.Zero) { }

        public Texture2D background { get => throw null; set => throw null; }
        public Color textColor { get => throw null; set => throw null; }
    }

    public sealed class GUIStyle : Il2CppSystem.Object
    {
        public GUIStyle(IntPtr pointer) : base(pointer) { }
        public GUIStyle() : base(IntPtr.Zero) { }
        public GUIStyle(GUIStyle other) : base(IntPtr.Zero) { }

        public IntPtr m_Ptr { get => throw null; set => throw null; }
        public static IntPtr Internal_Copy(GUIStyle self, GUIStyle other) => throw null;

        public static implicit operator GUIStyle(string str) => throw null;

        public static GUIStyle none { get => throw null; }
        public bool isHeightDependantOnWidth { get => throw null; }

        public string name { get => throw null; set => throw null; }
        public Font font { get => throw null; set => throw null; }
        public FontStyle fontStyle { get => throw null; set => throw null; }
        public int fontSize { get => throw null; set => throw null; }
        public bool richText { get => throw null; set => throw null; }
        public bool wordWrap { get => throw null; set => throw null; }
        public bool stretchWidth { get => throw null; set => throw null; }
        public bool stretchHeight { get => throw null; set => throw null; }
        public float fixedWidth { get => throw null; set => throw null; }
        public float fixedHeight { get => throw null; set => throw null; }
        public TextAnchor alignment { get => throw null; set => throw null; }
        public TextClipping clipping { get => throw null; set => throw null; }
        public Vector2 contentOffset { get => throw null; set => throw null; }
        public RectOffset border { get => throw null; set => throw null; }
        public RectOffset padding { get => throw null; set => throw null; }
        public RectOffset margin { get => throw null; set => throw null; }
        public RectOffset overflow { get => throw null; set => throw null; }
        public GUIStyleState normal { get => throw null; set => throw null; }
        public GUIStyleState hover { get => throw null; set => throw null; }
        public GUIStyleState active { get => throw null; set => throw null; }
        public GUIStyleState focused { get => throw null; set => throw null; }
        public GUIStyleState onNormal { get => throw null; set => throw null; }
        public GUIStyleState onHover { get => throw null; set => throw null; }
        public GUIStyleState onActive { get => throw null; set => throw null; }
        public GUIStyleState onFocused { get => throw null; set => throw null; }

        public Vector2 CalcSize(GUIContent content) => throw null;
        public float CalcHeight(GUIContent content, float width) => throw null;
        public Vector2 CalcSizeWithConstraints(GUIContent content, Vector2 constraints) => throw null;
        public void CalcMinMaxWidth(GUIContent content, out float minWidth, out float maxWidth) => throw null;
        public void Draw(Rect position, bool isHover, bool isActive, bool on, bool hasKeyboardFocus) => throw null;
        public void Draw(Rect position, GUIContent content, int controlID, bool on, bool hover) => throw null;
        public void Draw(Rect position, GUIContent content, bool isHover, bool isActive, bool on, bool hasKeyboardFocus) => throw null;
        public static void SetMouseTooltip(string tooltip, Rect screenRect) => throw null;
    }

    public sealed class GUISettings : Il2CppSystem.Object
    {
        public GUISettings(IntPtr pointer) : base(pointer) { }

        public Color cursorColor { get => throw null; set => throw null; }
        public Color selectionColor { get => throw null; set => throw null; }
    }

    public sealed class GUISkin : ScriptableObject
    {
        public GUISkin(IntPtr pointer) : base(pointer) { }

        public Font font { get => throw null; set => throw null; }
        public GUIStyle box { get => throw null; set => throw null; }
        public GUIStyle label { get => throw null; set => throw null; }
        public GUIStyle textField { get => throw null; set => throw null; }
        public GUIStyle textArea { get => throw null; set => throw null; }
        public GUIStyle button { get => throw null; set => throw null; }
        public GUIStyle toggle { get => throw null; set => throw null; }
        public GUIStyle window { get => throw null; set => throw null; }
        public GUIStyle horizontalSlider { get => throw null; set => throw null; }
        public GUIStyle horizontalSliderThumb { get => throw null; set => throw null; }
        public GUIStyle horizontalScrollbar { get => throw null; set => throw null; }
        public GUIStyle horizontalScrollbarThumb { get => throw null; set => throw null; }
        public GUIStyle verticalScrollbar { get => throw null; set => throw null; }
        public GUIStyle verticalScrollbarThumb { get => throw null; set => throw null; }
        public GUISettings settings { get => throw null; }
    }

    public sealed class Event : Il2CppSystem.Object
    {
        public Event(IntPtr pointer) : base(pointer) { }

        public static Event current { get => throw null; set => throw null; }
        public EventType type { get => throw null; set => throw null; }
        public EventType rawType { get => throw null; }
        public int button { get => throw null; set => throw null; }
        public Vector2 mousePosition { get => throw null; set => throw null; }
        public Vector2 delta { get => throw null; set => throw null; }
        public bool isKey { get => throw null; }
        public KeyCode keyCode { get => throw null; set => throw null; }

        public void Use() => throw null;
        public EventType GetTypeForControl(int controlID) => throw null;
    }

    public class GUIUtility : Il2CppSystem.Object
    {
        public GUIUtility(IntPtr pointer) : base(pointer) { }

        public static int hotControl { get => throw null; set => throw null; }
        public static bool mouseUsed { get => throw null; set => throw null; }
        public static Rect AlignRectToDevice(Rect rect) => throw null;
        public static int GetControlID(int hint, FocusType focus) => throw null;
        public static int GetControlID(int hint, FocusType focusType, Rect rect) => throw null;
        public static Vector2 GUIToScreenPoint(Vector2 guiPoint) => throw null;
        public static void ExitGUI() => throw null;
    }

    public class GUI : Il2CppSystem.Object
    {
        public GUI(IntPtr pointer) : base(pointer) { }

        public sealed class WindowFunction : Il2CppSystem.MulticastDelegate
        {
            public WindowFunction(IntPtr pointer) : base(pointer) { }
            public WindowFunction(Il2CppSystem.Object @object, IntPtr method) : base(IntPtr.Zero) { }
            public void Invoke(int id) => throw null;
        }

        public enum ToolbarButtonSize
        {
            Fixed,
            FitToContents
        }

        public static GUISkin skin { get => throw null; set => throw null; }
        public static Color color { get => throw null; set => throw null; }
        public static Color backgroundColor { get => throw null; set => throw null; }
        public static bool enabled { get => throw null; set => throw null; }
        public static bool changed { get => throw null; set => throw null; }
        public static int s_ScrollviewHash { get => throw null; set => throw null; }
        public static int s_SliderHash { get => throw null; set => throw null; }
        public static int s_RepeatButtonHash { get => throw null; set => throw null; }
        public static int s_ButtonGridHash { get => throw null; set => throw null; }
        public static int CalcTotalHorizSpacing(int xCount, GUIStyle style, GUIStyle firstStyle, GUIStyle midStyle, GUIStyle lastStyle) => throw null;

        public static int Toolbar(Rect position, int selected, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GUIContent> contents, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStringArray controlNames,
            GUIStyle style, GUIStyle firstStyle, GUIStyle midStyle, GUIStyle lastStyle, ToolbarButtonSize buttonSize, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<bool> contentsEnabled) => throw null;

        public static float HorizontalScrollbar(Rect position, float value, float size, float leftValue, float rightValue, GUIStyle style) => throw null;
        public static float VerticalScrollbar(Rect position, float value, float size, float topValue, float bottomValue, GUIStyle style) => throw null;

        public static void DragWindow(Rect position) => throw null;
        public static void BeginGroup(Rect position, GUIContent content, GUIStyle style) => throw null;
        public static Rect Window(int id, Rect clientRect, WindowFunction func, GUIContent title, GUIStyle style) => throw null;
        public static void BringWindowToFront(int windowID) => throw null;
        public static void SetNextControlName(string name) => throw null;
        public static string GetNameOfFocusedControl() => throw null;
        public static void Box(Rect position, string text) => throw null;
        public static void Box(Rect position, string text, GUIStyle style) => throw null;
        public static void Label(Rect position, string text, GUIStyle style) => throw null;
        public static void Label(Rect position, GUIContent content, GUIStyle style) => throw null;
        public static bool Button(Rect position, GUIContent content, GUIStyle style) => throw null;
        public static bool Toggle(Rect position, bool value, GUIContent content, GUIStyle style) => throw null;
        public static float HorizontalSlider(Rect position, float value, float leftValue, float rightValue) => throw null;
    }

    public class GUILayoutUtility : Il2CppSystem.Object
    {
        public GUILayoutUtility(IntPtr pointer) : base(pointer) { }

        public static Rect GetLastRect() => throw null;
        public static Rect GetRect(GUIContent content, GUIStyle style) => throw null;
        public static Rect GetRect(GUIContent content, GUIStyle style, params GUILayoutOption[] options) => throw null;
        public static Rect GetRect(float width, float height, GUIStyle style, params GUILayoutOption[] options) => throw null;
        public static Rect GetRect(float width, float height, GUIStyle style, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GUILayoutOption> options) => throw null;
        public static GUILayoutGroup CreateGUILayoutGroupInstanceOfType(Il2CppSystem.Type LayoutType) => throw null;

        public static LayoutCache current { get => throw null; set => throw null; }
        public static Rect kDummyRect { get => throw null; set => throw null; }

        public sealed class LayoutCache : Il2CppSystem.Object
        {
            public LayoutCache(IntPtr pointer) : base(pointer) { }

            public GUILayoutGroup topLevel { get => throw null; set => throw null; }
            public UnityEngineInternal.GenericStack layoutGroups { get => throw null; set => throw null; }
            public GUILayoutGroup windows { get => throw null; set => throw null; }
        }
    }

    public sealed class GUIClip : Il2CppSystem.Object
    {
        public GUIClip(IntPtr pointer) : base(pointer) { }

        public static void Push(Rect screenRect, Vector2 scrollOffset, Vector2 renderOffset, bool resetOffset) => throw null;
        public static void Pop() => throw null;
    }

    // Stripped from the game; Il2CppInterop rebuilds it as a plain managed class.
    public class GUIStateObjects
    {
    }

    public class TextEditor : Il2CppSystem.Object
    {
        public TextEditor(IntPtr pointer) : base(pointer) { }

        public string text { get => throw null; set => throw null; }
        public int cursorIndex { get => throw null; set => throw null; }
        public int selectIndex { get => throw null; set => throw null; }
    }

    public class GUILayout : Il2CppSystem.Object
    {
        public GUILayout(IntPtr pointer) : base(pointer) { }

        public static GUILayoutOption Width(float width) => throw null;
        public static GUILayoutOption Height(float height) => throw null;
        public static GUILayoutOption MinWidth(float minWidth) => throw null;
        public static GUILayoutOption ExpandWidth(bool expand) => throw null;
        public static GUILayoutOption ExpandHeight(bool expand) => throw null;

        public static void Space(float pixels) => throw null;
        public static void FlexibleSpace() => throw null;

        public static void BeginHorizontal(params GUILayoutOption[] options) => throw null;
        public static void BeginHorizontal(GUIStyle style, params GUILayoutOption[] options) => throw null;
        public static void EndHorizontal() => throw null;

        public static void BeginVertical(params GUILayoutOption[] options) => throw null;
        public static void BeginVertical(GUIStyle style, params GUILayoutOption[] options) => throw null;
        public static void EndVertical() => throw null;

        public static Vector2 BeginScrollView(Vector2 scrollPosition, params GUILayoutOption[] options) => throw null;
        public static void EndScrollView() => throw null;

        public static void Label(string text, params GUILayoutOption[] options) => throw null;
        public static void Label(string text, GUIStyle style, params GUILayoutOption[] options) => throw null;

        public static void Box(string text, params GUILayoutOption[] options) => throw null;
        public static void Box(string text, GUIStyle style, params GUILayoutOption[] options) => throw null;
        public static void Box(GUIContent content, GUIStyle style, params GUILayoutOption[] options) => throw null;

        public static bool Button(string text, params GUILayoutOption[] options) => throw null;
        public static bool Button(string text, GUIStyle style, params GUILayoutOption[] options) => throw null;

        public static bool Toggle(bool value, string text, params GUILayoutOption[] options) => throw null;
        public static bool Toggle(bool value, string text, GUIStyle style, params GUILayoutOption[] options) => throw null;

        public static string TextField(string text, params GUILayoutOption[] options) => throw null;
        public static string TextField(string text, int maxLength, params GUILayoutOption[] options) => throw null;
        public static string TextField(string text, GUIStyle style, params GUILayoutOption[] options) => throw null;

        public static string TextArea(string text, int maxLength, params GUILayoutOption[] options) => throw null;

        public static float HorizontalSlider(float value, float leftValue, float rightValue, params GUILayoutOption[] options) => throw null;

        public static Rect Window(int id, Rect screenRect, GUI.WindowFunction func, string text, GUIStyle style, params GUILayoutOption[] options) => throw null;
    }
}
