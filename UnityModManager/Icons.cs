using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class UI
        {
            // Lucide icons (lib/Lucide, ISC), one family for the whole window. Every tab, action button, status badge and the
            // search field has one left of its text, in the text's colour; a dropdown has a chevron right of it; headings and
            // value pickers have none. One meaning, one icon. lib/Lucide/subset.py keeps only the glyphs listed here in Lucide.ttf.
            static class Icon
            {
                public const string Mods = "\ue29c";      // puzzle
                public const string Logs = "\ue45f";      // scroll-text
                public const string Settings = "\ue154";  // settings
                public const string Search = "\ue151";    // search
                public const string Save = "\ue14d";      // save
                public const string Close = "\ue1b2";     // x: closes or clears
                public const string Delete = "\ue18e";    // trash-2
                public const string External = "\ue0b9";  // external-link: opens outside the game
                public const string Options = "\ue29a";   // sliders-horizontal
                public const string Reload = "\ue149";    // rotate-cw
                public const string Apply = "\ue06c";     // check
                public const string Key = "\ue284";       // keyboard
                public const string Update = "\ue07b";    // circle-arrow-up
                public const string Error = "\ue077";     // circle-alert
                public const string Warning = "\ue193";   // triangle-alert
                public const string Dropdown = "\ue06d";  // chevron-down: opens a list below
                public const string Explore = "\ue09b";   // compass: mods on the providers
                public const string Install = "\ue0b2";   // download
                public const string Previous = "\ue06e";  // chevron-left
                public const string Next = "\ue06f";      // chevron-right
            }

            static string TabIcon(string tab) => tab == "Mods" ? Icon.Mods : tab == "Explore" ? Icon.Explore : tab == "Logs" ? Icon.Logs : tab == "Settings" ? Icon.Settings : null;

            static Font iconFont;
            static bool iconFontTried;
            static GUIStyle iconStyle;
            static GUIContent iconContentScratch;
            // Each style with room for an icon before its text; styles are rebuilt on a scale change.
            static Dictionary<GUIStyle, GUIStyle> iconRoom;
            static Dictionary<GUIStyle, GUIStyle> chevronRoom;

            static GUIContent ScratchContent(string text)
            {
                iconContentScratch ??= new GUIContent();
                iconContentScratch.text = text ?? "";
                return iconContentScratch;
            }

            // Whatever the text font; Unity versions that can't load font files show no icons.
            static void LoadIconFont()
            {
                iconRoom?.Clear();
                chevronRoom?.Clear();
                if (iconFontTried || !CanLoadFontFiles())
                    return;
                iconFontTried = true;
                var path = Path.Combine(ManagerDir, "Lucide.ttf");
                if (!File.Exists(path))
                {
                    Logger.Error("Can't find Lucide.ttf next to UnityModManager.dll, showing no icons.");
                    return;
                }
                try
                {
                    iconFont = LoadFont(path);
                    if (iconFont != null)
                        iconFont.hideFlags = HideFlags.HideAndDontSave;
                    iconStyle = new GUIStyle { font = iconFont, alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Overflow, wordWrap = false };
                }
                catch (System.Exception e)
                {
                    Logger.Log($"Can't load Lucide.ttf ({e.Message}), showing no icons.", "[Manager] [Warning] ");
                    iconFont = null;
                    iconStyle = null;
                }
            }

            // Every style of the window sets its font size; 14 is the body size.
            static int IconSize(GUIStyle style) => Mathf.RoundToInt((style.fontSize > 0 ? style.fontSize : Scale(14)) * 1.15f);

            static int IconGap => Scale(6);

            static GUIStyle WithIcon(GUIStyle style)
            {
                if (iconFont == null)
                    return style;
                iconRoom ??= new Dictionary<GUIStyle, GUIStyle>();
                if (!iconRoom.TryGetValue(style, out var room))
                {
                    room = CopyStyle(style);
                    var p = style.padding;
                    room.padding = RectOffset(p.left + IconSize(style) + IconGap, p.right, p.top, p.bottom);
                    iconRoom[style] = room;
                }
                return room;
            }

            static bool IconButton(string icon, string text, GUIStyle style, params GUILayoutOption[] options)
            {
                if (iconFont == null)
                    return GUILayout.Button(text, style, options);
                var content = ScratchContent(text);
                var room = WithIcon(style);
                var rect = GUILayoutUtility.GetRect(content, room, options);
                var clicked = GUI.Button(rect, content, room);
                DrawIcon(icon, rect, content, style, room, false);
                return clicked;
            }

            static bool IconToggle(bool value, string icon, string text, GUIStyle style, params GUILayoutOption[] options)
            {
                if (iconFont == null || icon == null)
                    return GUILayout.Toggle(value, text, style, options);
                var content = ScratchContent(text);
                var room = WithIcon(style);
                var rect = GUILayoutUtility.GetRect(content, room, options);
                var result = GUI.Toggle(rect, value, content, room);
                DrawIcon(icon, rect, content, style, room, value);
                return result;
            }

            // The current choice with a chevron after it; the caller opens the list.
            static bool DropdownButton(string text, GUIStyle style, params GUILayoutOption[] options)
            {
                if (iconFont == null)
                    return GUILayout.Button(text, style, options);
                chevronRoom ??= new Dictionary<GUIStyle, GUIStyle>();
                if (!chevronRoom.TryGetValue(style, out var room))
                {
                    room = CopyStyle(style);
                    var p = style.padding;
                    room.padding = RectOffset(p.left, p.right + IconSize(style) + IconGap, p.top, p.bottom);
                    chevronRoom[style] = room;
                }
                var content = ScratchContent(text);
                var rect = GUILayoutUtility.GetRect(content, room, options);
                var clicked = GUI.Button(rect, content, room);
                var hover = GUI.enabled && rect.Contains(Event.current.mousePosition);
                DrawIcon(Icon.Dropdown, rect.xMax - style.padding.right + IconGap, rect.center.y, style, (hover ? style.hover : style.normal).textColor);
                return clicked;
            }

            static void IconLabel(string icon, string text, GUIStyle style, params GUILayoutOption[] options)
            {
                if (iconFont == null)
                {
                    GUILayout.Label(text, style, options);
                    return;
                }
                var content = ScratchContent(text);
                var room = WithIcon(style);
                var rect = GUILayoutUtility.GetRect(content, room, options);
                GUI.Label(rect, content, room);
                DrawIcon(icon, rect, content, style, room, false);
            }

            // Right before where the control put its text, in the colour of the style's current state.
            static void DrawIcon(string icon, Rect rect, GUIContent content, GUIStyle style, GUIStyle room, bool on)
            {
                if (Event.current.type != EventType.Repaint)
                    return;
                var hover = GUI.enabled && rect.Contains(Event.current.mousePosition);
                var state = on ? (hover ? style.onHover : style.onNormal) : hover ? style.hover : style.normal;
                var inner = room.padding.Remove(rect);
                var free = inner.width - (room.CalcSize(content).x - room.padding.horizontal);
                var x = inner.x;
                switch (room.alignment)
                {
                    case TextAnchor.UpperCenter:
                    case TextAnchor.MiddleCenter:
                    case TextAnchor.LowerCenter:
                        x += free / 2;
                        break;
                    case TextAnchor.UpperRight:
                    case TextAnchor.MiddleRight:
                    case TextAnchor.LowerRight:
                        x += free;
                        break;
                }
                DrawIcon(icon, x, inner.center.y, style, state.textColor);
            }

            static void DrawIcon(string icon, float textX, float centreY, GUIStyle style, Color colour)
            {
                if (iconFont == null || Event.current.type != EventType.Repaint)
                    return;
                var size = IconSize(style);
                iconStyle.fontSize = size;
                iconStyle.normal.textColor = colour;
                GUI.Label(new Rect(Mathf.Round(textX - size - IconGap), Mathf.Round(centreY - size / 2f), size, size), icon, iconStyle);
            }
        }
    }
}
