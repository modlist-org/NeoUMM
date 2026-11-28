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

    public sealed class GUILayoutOption : Il2CppSystem.Object
    {
        public GUILayoutOption(IntPtr pointer) : base(pointer) { }
    }

    public class GUIContent : Il2CppSystem.Object
    {
        public GUIContent(IntPtr pointer) : base(pointer) { }
        public GUIContent() : base(IntPtr.Zero) { }
        public GUIContent(string text) : base(IntPtr.Zero) { }

        public static GUIContent none { get => throw null; set => throw null; }
        public string text { get => throw null; set => throw null; }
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

        public static implicit operator GUIStyle(string str) => throw null;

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
        public Vector2 mousePosition { get => throw null; set => throw null; }
        public Vector2 delta { get => throw null; set => throw null; }
        public bool isKey { get => throw null; }
        public KeyCode keyCode { get => throw null; set => throw null; }

        public void Use() => throw null;
    }

    public class GUIUtility : Il2CppSystem.Object
    {
        public GUIUtility(IntPtr pointer) : base(pointer) { }

        public static int hotControl { get => throw null; set => throw null; }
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

        public static GUISkin skin { get => throw null; set => throw null; }
        public static Color color { get => throw null; set => throw null; }
        public static Color backgroundColor { get => throw null; set => throw null; }
        public static bool enabled { get => throw null; set => throw null; }

        public static void DragWindow(Rect position) => throw null;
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
    }

    public class GUILayout : Il2CppSystem.Object
    {
        public GUILayout(IntPtr pointer) : base(pointer) { }

        public static GUILayoutOption Width(float width) => throw null;
        public static GUILayoutOption Height(float height) => throw null;
        public static GUILayoutOption MinWidth(float minWidth) => throw null;
        public static GUILayoutOption ExpandWidth(bool expand) => throw null;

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
