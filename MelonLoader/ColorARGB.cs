using System;
using System.Text.RegularExpressions;

namespace MelonLoader.Logging
{
    public readonly struct ColorARGB : IEquatable<ColorARGB>
    {
        readonly uint value;

        ColorARGB(uint value) => this.value = value;

        public byte R => (byte)(value >> 16);
        public byte G => (byte)(value >> 8);
        public byte B => (byte)value;
        public byte A => (byte)(value >> 24);

        public static ColorARGB FromArgb(uint argb) => new ColorARGB(argb);
        public static ColorARGB FromArgb(byte alpha, byte red, byte green, byte blue) => new ColorARGB((uint)(alpha << 24 | red << 16 | green << 8 | blue));
        public static ColorARGB FromArgb(byte alpha, ColorARGB baseColor) => FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
        public static ColorARGB FromArgb(byte red, byte green, byte blue) => FromArgb(255, red, green, blue);

        public static bool operator ==(ColorARGB left, ColorARGB right) => left.value == right.value;
        public static bool operator !=(ColorARGB left, ColorARGB right) => left.value != right.value;
        public override bool Equals(object obj) => obj is ColorARGB other && Equals(other);
        public bool Equals(ColorARGB other) => value == other.value;
        public override int GetHashCode() => value.GetHashCode();

        public static ColorARGB Transparent => FromArgb(0, 255, 255, 255);
        public static ColorARGB AliceBlue => FromArgb(255, 240, 248, 255);
        public static ColorARGB AntiqueWhite => FromArgb(255, 250, 235, 215);
        public static ColorARGB Aqua => FromArgb(255, 0, 255, 255);
        public static ColorARGB Aquamarine => FromArgb(255, 127, 255, 212);
        public static ColorARGB Azure => FromArgb(255, 240, 255, 255);
        public static ColorARGB Beige => FromArgb(255, 245, 245, 220);
        public static ColorARGB Bisque => FromArgb(255, 255, 228, 196);
        public static ColorARGB Black => FromArgb(255, 0, 0, 0);
        public static ColorARGB BlanchedAlmond => FromArgb(255, 255, 235, 205);
        public static ColorARGB Blue => FromArgb(255, 0, 0, 255);
        public static ColorARGB BlueViolet => FromArgb(255, 138, 43, 226);
        public static ColorARGB Brown => FromArgb(255, 165, 42, 42);
        public static ColorARGB BurlyWood => FromArgb(255, 222, 184, 135);
        public static ColorARGB CadetBlue => FromArgb(255, 95, 158, 160);
        public static ColorARGB Chartreuse => FromArgb(255, 127, 255, 0);
        public static ColorARGB Chocolate => FromArgb(255, 210, 105, 30);
        public static ColorARGB Coral => FromArgb(255, 255, 127, 80);
        public static ColorARGB CornflowerBlue => FromArgb(255, 100, 149, 237);
        public static ColorARGB Cornsilk => FromArgb(255, 255, 248, 220);
        public static ColorARGB Crimson => FromArgb(255, 220, 20, 60);
        public static ColorARGB Cyan => FromArgb(255, 0, 255, 255);
        public static ColorARGB DarkBlue => FromArgb(255, 0, 0, 139);
        public static ColorARGB DarkCyan => FromArgb(255, 0, 139, 139);
        public static ColorARGB DarkGoldenrod => FromArgb(255, 184, 134, 11);
        public static ColorARGB DarkGray => FromArgb(255, 169, 169, 169);
        public static ColorARGB DarkGreen => FromArgb(255, 0, 100, 0);
        public static ColorARGB DarkKhaki => FromArgb(255, 189, 183, 107);
        public static ColorARGB DarkMagenta => FromArgb(255, 139, 0, 139);
        public static ColorARGB DarkOliveGreen => FromArgb(255, 85, 107, 47);
        public static ColorARGB DarkOrange => FromArgb(255, 255, 140, 0);
        public static ColorARGB DarkOrchid => FromArgb(255, 153, 50, 204);
        public static ColorARGB DarkRed => FromArgb(255, 139, 0, 0);
        public static ColorARGB DarkSalmon => FromArgb(255, 233, 150, 122);
        public static ColorARGB DarkSeaGreen => FromArgb(255, 143, 188, 139);
        public static ColorARGB DarkSlateBlue => FromArgb(255, 72, 61, 139);
        public static ColorARGB DarkSlateGray => FromArgb(255, 47, 79, 79);
        public static ColorARGB DarkTurquoise => FromArgb(255, 0, 206, 209);
        public static ColorARGB DarkViolet => FromArgb(255, 148, 0, 211);
        public static ColorARGB DeepPink => FromArgb(255, 255, 20, 147);
        public static ColorARGB DeepSkyBlue => FromArgb(255, 0, 191, 255);
        public static ColorARGB DimGray => FromArgb(255, 105, 105, 105);
        public static ColorARGB DodgerBlue => FromArgb(255, 30, 144, 255);
        public static ColorARGB Firebrick => FromArgb(255, 178, 34, 34);
        public static ColorARGB FloralWhite => FromArgb(255, 255, 250, 240);
        public static ColorARGB ForestGreen => FromArgb(255, 34, 139, 34);
        public static ColorARGB Fuchsia => FromArgb(255, 255, 0, 255);
        public static ColorARGB Gainsboro => FromArgb(255, 220, 220, 220);
        public static ColorARGB GhostWhite => FromArgb(255, 248, 248, 255);
        public static ColorARGB Gold => FromArgb(255, 255, 215, 0);
        public static ColorARGB Goldenrod => FromArgb(255, 218, 165, 32);
        public static ColorARGB Gray => FromArgb(255, 128, 128, 128);
        public static ColorARGB Green => FromArgb(255, 0, 128, 0);
        public static ColorARGB GreenYellow => FromArgb(255, 173, 255, 47);
        public static ColorARGB Honeydew => FromArgb(255, 240, 255, 240);
        public static ColorARGB HotPink => FromArgb(255, 255, 105, 180);
        public static ColorARGB IndianRed => FromArgb(255, 205, 92, 92);
        public static ColorARGB Indigo => FromArgb(255, 75, 0, 130);
        public static ColorARGB Ivory => FromArgb(255, 255, 255, 240);
        public static ColorARGB Khaki => FromArgb(255, 240, 230, 140);
        public static ColorARGB Lavender => FromArgb(255, 230, 230, 250);
        public static ColorARGB LavenderBlush => FromArgb(255, 255, 240, 245);
        public static ColorARGB LawnGreen => FromArgb(255, 124, 252, 0);
        public static ColorARGB LemonChiffon => FromArgb(255, 255, 250, 205);
        public static ColorARGB LightBlue => FromArgb(255, 173, 216, 230);
        public static ColorARGB LightCoral => FromArgb(255, 240, 128, 128);
        public static ColorARGB LightCyan => FromArgb(255, 224, 255, 255);
        public static ColorARGB LightGoldenrodYellow => FromArgb(255, 250, 250, 210);
        public static ColorARGB LightGreen => FromArgb(255, 144, 238, 144);
        public static ColorARGB LightGray => FromArgb(255, 211, 211, 211);
        public static ColorARGB LightPink => FromArgb(255, 255, 182, 193);
        public static ColorARGB LightSalmon => FromArgb(255, 255, 160, 122);
        public static ColorARGB LightSeaGreen => FromArgb(255, 32, 178, 170);
        public static ColorARGB LightSkyBlue => FromArgb(255, 135, 206, 250);
        public static ColorARGB LightSlateGray => FromArgb(255, 119, 136, 153);
        public static ColorARGB LightSteelBlue => FromArgb(255, 176, 196, 222);
        public static ColorARGB LightYellow => FromArgb(255, 255, 255, 224);
        public static ColorARGB Lime => FromArgb(255, 0, 255, 0);
        public static ColorARGB LimeGreen => FromArgb(255, 50, 205, 50);
        public static ColorARGB Linen => FromArgb(255, 250, 240, 230);
        public static ColorARGB Magenta => FromArgb(255, 255, 0, 255);
        public static ColorARGB Maroon => FromArgb(255, 128, 0, 0);
        public static ColorARGB MediumAquamarine => FromArgb(255, 102, 205, 170);
        public static ColorARGB MediumBlue => FromArgb(255, 0, 0, 205);
        public static ColorARGB MediumOrchid => FromArgb(255, 186, 85, 211);
        public static ColorARGB MediumPurple => FromArgb(255, 147, 112, 219);
        public static ColorARGB MediumSeaGreen => FromArgb(255, 60, 179, 113);
        public static ColorARGB MediumSlateBlue => FromArgb(255, 123, 104, 238);
        public static ColorARGB MediumSpringGreen => FromArgb(255, 0, 250, 154);
        public static ColorARGB MediumTurquoise => FromArgb(255, 72, 209, 204);
        public static ColorARGB MediumVioletRed => FromArgb(255, 199, 21, 133);
        public static ColorARGB MidnightBlue => FromArgb(255, 25, 25, 112);
        public static ColorARGB MintCream => FromArgb(255, 245, 255, 250);
        public static ColorARGB MistyRose => FromArgb(255, 255, 228, 225);
        public static ColorARGB Moccasin => FromArgb(255, 255, 228, 181);
        public static ColorARGB NavajoWhite => FromArgb(255, 255, 222, 173);
        public static ColorARGB Navy => FromArgb(255, 0, 0, 128);
        public static ColorARGB OldLace => FromArgb(255, 253, 245, 230);
        public static ColorARGB Olive => FromArgb(255, 128, 128, 0);
        public static ColorARGB OliveDrab => FromArgb(255, 107, 142, 35);
        public static ColorARGB Orange => FromArgb(255, 255, 165, 0);
        public static ColorARGB OrangeRed => FromArgb(255, 255, 69, 0);
        public static ColorARGB Orchid => FromArgb(255, 218, 112, 214);
        public static ColorARGB PaleGoldenrod => FromArgb(255, 238, 232, 170);
        public static ColorARGB PaleGreen => FromArgb(255, 152, 251, 152);
        public static ColorARGB PaleTurquoise => FromArgb(255, 175, 238, 238);
        public static ColorARGB PaleVioletRed => FromArgb(255, 219, 112, 147);
        public static ColorARGB PapayaWhip => FromArgb(255, 255, 239, 213);
        public static ColorARGB PeachPuff => FromArgb(255, 255, 218, 185);
        public static ColorARGB Peru => FromArgb(255, 205, 133, 63);
        public static ColorARGB Pink => FromArgb(255, 255, 192, 203);
        public static ColorARGB Plum => FromArgb(255, 221, 160, 221);
        public static ColorARGB PowderBlue => FromArgb(255, 176, 224, 230);
        public static ColorARGB Purple => FromArgb(255, 128, 0, 128);
        public static ColorARGB Red => FromArgb(255, 255, 0, 0);
        public static ColorARGB RosyBrown => FromArgb(255, 188, 143, 143);
        public static ColorARGB RoyalBlue => FromArgb(255, 65, 105, 225);
        public static ColorARGB SaddleBrown => FromArgb(255, 139, 69, 19);
        public static ColorARGB Salmon => FromArgb(255, 250, 128, 114);
        public static ColorARGB SandyBrown => FromArgb(255, 244, 164, 96);
        public static ColorARGB SeaGreen => FromArgb(255, 46, 139, 87);
        public static ColorARGB SeaShell => FromArgb(255, 255, 245, 238);
        public static ColorARGB Sienna => FromArgb(255, 160, 82, 45);
        public static ColorARGB Silver => FromArgb(255, 192, 192, 192);
        public static ColorARGB SkyBlue => FromArgb(255, 135, 206, 235);
        public static ColorARGB SlateBlue => FromArgb(255, 106, 90, 205);
        public static ColorARGB SlateGray => FromArgb(255, 112, 128, 144);
        public static ColorARGB Snow => FromArgb(255, 255, 250, 250);
        public static ColorARGB SpringGreen => FromArgb(255, 0, 255, 127);
        public static ColorARGB SteelBlue => FromArgb(255, 70, 130, 180);
        public static ColorARGB Tan => FromArgb(255, 210, 180, 140);
        public static ColorARGB Teal => FromArgb(255, 0, 128, 128);
        public static ColorARGB Thistle => FromArgb(255, 216, 191, 216);
        public static ColorARGB Tomato => FromArgb(255, 255, 99, 71);
        public static ColorARGB Turquoise => FromArgb(255, 64, 224, 208);
        public static ColorARGB Violet => FromArgb(255, 238, 130, 238);
        public static ColorARGB Wheat => FromArgb(255, 245, 222, 179);
        public static ColorARGB White => FromArgb(255, 255, 255, 255);
        public static ColorARGB WhiteSmoke => FromArgb(255, 245, 245, 245);
        public static ColorARGB Yellow => FromArgb(255, 255, 255, 0);
        public static ColorARGB YellowGreen => FromArgb(255, 154, 205, 50);

        // The 16 console colours, indexed by ConsoleColor.
        static readonly ColorARGB[] consoleColors =
        {
            Black, DarkBlue, DarkGreen, DarkCyan, DarkRed, DarkMagenta, FromArgb(128, 128, 0), LightGray,
            DarkGray, Blue, Lime, Cyan, Red, Magenta, Yellow, White
        };

        internal static ColorARGB FromConsoleColor(ConsoleColor color) => consoleColors[(int)color & 15];

        internal ConsoleColor ToConsoleColor()
        {
            var best = 0;
            var bestDistance = int.MaxValue;
            for (var i = 0; i < consoleColors.Length; i++)
            {
                var c = consoleColors[i];
                var distance = (c.R - R) * (c.R - R) + (c.G - G) * (c.G - G) + (c.B - B) * (c.B - B);
                if (distance < bestDistance)
                {
                    best = i;
                    bestDistance = distance;
                }
            }
            return (ConsoleColor)best;
        }
    }
}
