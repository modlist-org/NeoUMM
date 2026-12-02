using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace UnityEngine
{
    public enum FontStyle
    {
        Normal = 0,
        Bold = 1,
        Italic = 2,
        BoldAndItalic = 3
    }

    public enum TextAnchor
    {
        UpperLeft = 0,
        UpperCenter = 1,
        UpperRight = 2,
        MiddleLeft = 3,
        MiddleCenter = 4,
        MiddleRight = 5,
        LowerLeft = 6,
        LowerCenter = 7,
        LowerRight = 8
    }

    public sealed class Font : Object
    {
        public Font(IntPtr pointer) : base(pointer) { }
        public Font() : base(IntPtr.Zero) { }
        public Font(string name) : base(IntPtr.Zero) { }

        public bool dynamic => throw null;

        public bool HasCharacter(char c) => throw null;
        public static Il2CppStringArray GetOSInstalledFontNames() => throw null;
        public static Font CreateDynamicFontFromOSFont(string fontname, int size) => throw null;
        public static Font CreateDynamicFontFromOSFont(Il2CppStringArray fontnames, int size) => throw null;
    }
}
