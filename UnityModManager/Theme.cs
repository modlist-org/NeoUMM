using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class UI
        {
            // NeoUMM's look: one dark surface, one accent for "on", Pretendard. Every colour of the window is here.
            static readonly Color32 cWindow = Rgb(0x161618);
            static readonly Color32 cPanel = Rgb(0x1D1D20);
            static readonly Color32 cControl = Rgb(0x27272B);
            static readonly Color32 cControlHover = Rgb(0x313136);
            static readonly Color32 cControlPressed = Rgb(0x1F1F23);
            static readonly Color32 cField = Rgb(0x101012);
            static readonly Color32 cLine = Rgb(0x2B2B30);
            static readonly Color32 cLineStrong = Rgb(0x3D3D44);
            static readonly Color32 cText = Rgb(0xE4E4E7);
            static readonly Color32 cTextStrong = Rgb(0xF6F6F7);
            static readonly Color32 cText2 = Rgb(0xB0BBC4);
            static readonly Color32 cText3 = Rgb(0x91A0AA);
            static readonly Color32 cAccent = Rgb(0x79E4B8);
            static readonly Color32 cAccentHover = Rgb(0x98E3B6);
            static readonly Color32 cOnAccent = Rgb(0x0D1511);
            static readonly Color32 cWarn = Rgb(0xE8B65A);
            static readonly Color32 cDanger = Rgb(0xEE6B62);

            const string BuiltInFont = "settings.font_builtin";

            static Font regularFont, strongFont, fieldFont;
            static FontStyle strongStyle;

            // The manager draws with its own copy of the skin, so the game's and other mods' IMGUI keep Unity's.
            GUISkin mSkin;

            static GUIStyle title, versionLabel, tab, divider, hint, detail, muted, inlineMuted, inlineWarn, inlineDanger, inlineAccent,
                modName, modNameOff, link, chip, primary, option, search, placeholder, toggleSwitch, row, panel, logLine, logError,
                section, settingLabel, settingHint, valueLabel, sliderRow, dropdownList, chipPrimary, segments, segment, page, fit, badge, tagDanger, resizeOutline;

            static Color32 Rgb(int rgb) => new Color32 { r = (byte)(rgb >> 16), g = (byte)(rgb >> 8), b = (byte)rgb, a = 255 };
            static string Html(Color32 c) => $"#{c.r:X2}{c.g:X2}{c.b:X2}";

            private void PrepareGUI()
            {
#if IL2CPP
                mSkin = Instantiate(GUI.skin).Cast<GUISkin>();
#else
                mSkin = Instantiate(GUI.skin);
#endif
                mSkin.hideFlags = HideFlags.HideAndDontSave;
                // Mods keep references to these, so they are created once and restyled in place.
                window = new GUIStyle { name = "umm window" };
                h1 = new GUIStyle { name = "umm h1" };
                h2 = new GUIStyle { name = "umm h2" };
                bold = new GUIStyle { name = "umm bold" };
                button = new GUIStyle { name = "umm button" };
                question = new GUIStyle();
                tooltipBox = new GUIStyle();
            }

            private static readonly System.Collections.Generic.List<Texture2D> paintedTextures = new System.Collections.Generic.List<Texture2D>();

            private void ScaleGUI()
            {
                for (var i = 0; i < paintedTextures.Count; i++)
                {
                    if (paintedTextures[i] != null)
                        Destroy(paintedTextures[i]);
                }
                paintedTextures.Clear();
                LoadFonts();
                LoadIconFont();
                var body = globalFontSize;
                var small = body - 1;
                int r6 = Scale(6), r8 = Scale(8), r10 = Scale(10);
                var s = mSkin;

                // Built-in styles: the manager uses them, and so does every mod's OnGUI.
                Text(s.label, body, cText);

                Text(s.box, small, cText2);
                Background(s.box, Rounded(cPanel, cLine, r8));
                s.box.border = Slice(r8);
                s.box.padding = Pad(10, 10, 8, 8);

                var control = Rounded(cControl, cControl, r6);
                var controlHover = Rounded(cControlHover, cControlHover, r6);
                var controlPressed = Rounded(cControlPressed, cControlPressed, r6);
                var accent = Rounded(cAccent, cAccent, r6);
                var accentHover = Rounded(cAccentHover, cAccentHover, r6);
                Button(s.button, body, control, controlHover, controlPressed, cText, accent, accentHover, cOnAccent);
                s.button.border = Slice(r6);
                s.button.padding = Pad(12, 12, 6, 6);
                s.button.margin = Pad(3, 3, 3, 3);

                foreach (var field in new[] { s.textField, s.textArea })
                {
                    Text(field, body, cText);
                    field.richText = false;
                    var idle = Rounded(cField, cLineStrong, r6);
                    var focused = Rounded(cField, cAccent, r6);
                    Look(field.normal, idle, cText);
                    Look(field.hover, Rounded(cField, cText3, r6), cText);
                    Look(field.active, focused, cText);
                    Look(field.focused, focused, cText);
                    Look(field.onNormal, idle, cText);
                    Look(field.onHover, idle, cText);
                    Look(field.onActive, focused, cText);
                    Look(field.onFocused, focused, cText);
                    field.border = Slice(r6);
                    field.padding = Pad(8, 8, 6, 6);
                }
                // Unity measures a file font's text field a few pixels short. The single-line field takes a label's
                // height and margins instead, so a mod's Label + TextField row shares one centre line.
                s.textField.fixedHeight = Mathf.Round(s.label.CalcHeight(new GUIContent("Ag"), 1000));
                s.textField.margin = RectOffset(s.textField.margin.left, s.textField.margin.right, s.label.margin.top, s.label.margin.bottom);
                s.textField.padding = Pad(8, 8, 0, 0);
                s.textField.alignment = TextAnchor.MiddleLeft;
                s.textField.wordWrap = false;
                // A text field types only the characters its font reports having (Font.HasCharacter), and a font loaded
                // from a file reports none: fields take a dynamic OS font (or Unity's default), labels keep the loaded one.
                if (regularFont != null && !regularFont.dynamic)
                {
                    var fallback = fieldFont != null ? fieldFont : mSkin.font;
                    if (fallback != null)
                        s.textField.font = s.textArea.font = fallback;
                }
                s.settings.cursorColor = cTextStrong;
                s.settings.selectionColor = new Color(cAccent.r / 255f, cAccent.g / 255f, cAccent.b / 255f, 0.35f);

                // Checkbox: the box sits in the left border slice, the stretched rest is transparent.
                int box = Scale(16), boxRow = Scale(22);
                Text(s.toggle, body, cText);
                Look(s.toggle.normal, Check(false, false, box, boxRow), cText);
                Look(s.toggle.hover, Check(false, true, box, boxRow), cTextStrong);
                Look(s.toggle.active, Check(false, true, box, boxRow), cTextStrong);
                Look(s.toggle.focused, Check(false, false, box, boxRow), cText);
                Look(s.toggle.onNormal, Check(true, false, box, boxRow), cText);
                Look(s.toggle.onHover, Check(true, true, box, boxRow), cTextStrong);
                Look(s.toggle.onActive, Check(true, true, box, boxRow), cTextStrong);
                Look(s.toggle.onFocused, Check(true, false, box, boxRow), cText);
                s.toggle.border = RectOffset(box, 0, 0, 0);
                s.toggle.padding = RectOffset(box + Scale(8), 0, 0, 0);
                s.toggle.margin = Pad(4, 10, 2, 2);
                s.toggle.overflow = new RectOffset();
                s.toggle.contentOffset = Vector2.zero;
                s.toggle.fixedHeight = boxRow;
                s.toggle.alignment = TextAnchor.MiddleLeft;
                s.toggle.wordWrap = false;

                int bar = Mathf.Max(2, Scale(4)), thumb = Scale(16);
                Background(s.horizontalSlider, Paint(bar + 1, thumb, (x, y) => Fill(cLineStrong, Cover(Rounded(x, y, 0, (thumb - bar) / 2f, bar + 1, bar, bar / 2f)))));
                s.horizontalSlider.border = RectOffset(bar / 2, bar / 2, 0, 0);
                s.horizontalSlider.fixedHeight = thumb;
                s.horizontalSlider.padding = new RectOffset();
                s.horizontalSlider.overflow = new RectOffset();
                s.horizontalSlider.margin = Pad(4, 4, 5, 5);
                Background(s.horizontalSliderThumb, Disc(thumb, cTextStrong));
                s.horizontalSliderThumb.hover.background = Disc(thumb, cAccentHover);
                s.horizontalSliderThumb.active.background = Disc(thumb, cAccent);
                s.horizontalSliderThumb.fixedWidth = thumb;
                s.horizontalSliderThumb.fixedHeight = thumb;
                s.horizontalSliderThumb.border = new RectOffset();
                s.horizontalSliderThumb.padding = new RectOffset();
                s.horizontalSliderThumb.margin = new RectOffset();
                s.horizontalSliderThumb.overflow = new RectOffset();

                int track = Scale(10), pill = Mathf.Max(4, Scale(6));
                Scrollbar(s.verticalScrollbar, s.verticalScrollbarThumb, true, track, pill);
                Scrollbar(s.horizontalScrollbar, s.horizontalScrollbarThumb, false, track, pill);

                Background(s.window, Rounded(cWindow, cLine, r10));
                s.window.border = Slice(r10);
                Text(s.window, body, cTextStrong, true);

                // Public styles.
                Background(window, Rounded(cWindow, cLine, r10));
                window.border = Slice(r10);
                window.padding = Pad(18, 18, 12, 14);

                Text(h1, 17, cTextStrong, true);
                h1.alignment = TextAnchor.MiddleLeft;
                h1.clipping = TextClipping.Overflow;
                h1.margin = Pad(0, 0, 0, 10);

                Text(h2, 15, cTextStrong, true);
                h2.clipping = TextClipping.Overflow;
                h2.margin = Pad(0, 0, 6, 4);

                Text(bold, body, cTextStrong, true);
                bold.margin = Pad(4, 4, 2, 2);
                bold.padding = Pad(2, 2, 2, 2);
                bold.wordWrap = true;
                bold.clipping = TextClipping.Overflow;

                Button(button, body, control, controlHover, controlPressed, cText, accent, accentHover, cOnAccent);
                button.border = Slice(r6);
                button.padding = Pad(14, 14, 6, 6);
                button.margin = Pad(3, 3, 3, 3);
                button.alignment = TextAnchor.MiddleCenter;
                button.clipping = TextClipping.Overflow;

                Text(tooltipBox, small, cText);
                Background(tooltipBox, Rounded(Rgb(0x2A2A2F), cLineStrong, r6));
                tooltipBox.border = Slice(r6);
                tooltipBox.padding = Pad(10, 10, 6, 6);
                tooltipBox.alignment = TextAnchor.MiddleLeft;
                dropdownList = CopyStyle(tooltipBox);
                dropdownList.padding = Pad(4, 4, 4, 4);

                var mark = Scale(16);
                Text(question, 11, cText2, true);
                Background(question, Disc(mark, cControlHover));
                question.alignment = TextAnchor.MiddleCenter;
                question.fixedWidth = mark;
                question.fixedHeight = mark;
                question.margin = Pad(6, 0, 4, 0);

                // The manager's own styles.
                const int header = 44, line = 32;
                title = Label(20, cTextStrong, true);
                title.richText = true;
                title.fixedHeight = Scale(header);
                title.alignment = TextAnchor.MiddleLeft;
                title.margin = new RectOffset();
                title.padding = new RectOffset();
                versionLabel = Label(small, cText3);
                versionLabel.fixedHeight = Scale(header);
                versionLabel.alignment = TextAnchor.MiddleLeft;
                versionLabel.margin = Pad(8, 0, 0, 0);
                versionLabel.padding = Pad(0, 0, 3, 0);

                tab = Label(body, cText2, true);
                tab.hover.textColor = cText;
                Background(tab, null);
                tab.hover.background = control;
                var activeTab = Rounded(Rgb(0x1D2E2C), Rgb(0x1D2E2C), r8);
                foreach (var on in new[] { tab.onNormal, tab.onHover, tab.onActive, tab.onFocused })
                    Look(on, activeTab, cAccent);
                tab.border = Slice(r8);
                tab.fixedHeight = Scale(34);
                tab.alignment = TextAnchor.MiddleCenter;
                tab.padding = Pad(8, 8, 0, 0);
                tab.margin = Pad(2, 2, 0, 0);

                divider = new GUIStyle();
                Background(divider, Paint(1, 1, (x, y) => cLine));
                divider.fixedHeight = 1;
                divider.stretchWidth = true;

                hint = Inline(Label(small, cText3), line);
                detail = Label(small, cText2);
                detail.wordWrap = true;
                exploreShade = new GUIStyle();
                var shade = new Color32 { a = 155 };
                Background(exploreShade, Rounded(shade, shade, r10));
                exploreShade.border = Slice(r10);
                resizeOutline = new GUIStyle { border = Slice(r10) };
                Background(resizeOutline, Rounded(new Color32(), cAccent, r10));
                exploreDescription = Label(body, cText);
                exploreDescription.padding = Pad(2, 14, 10, 12);
                exploreDescription.wordWrap = true;
                exploreDescription.richText = true;
                // Same left margin as modName, so a mod's detail line starts under its name.
                detail.margin = Pad(4, 0, 0, 2);
                muted = Label(small, cText3);
                inlineMuted = Inline(Label(small, cText3), line);
                inlineWarn = Inline(Label(small, cWarn), line);
                inlineDanger = Inline(Label(small, cDanger), line);
                inlineAccent = Inline(Label(small, cAccent), line);
                modName = Inline(Label(body, cTextStrong, true), line);
                modName.hover.textColor = modName.active.textColor = cAccent;
                modNameOff = Inline(Label(body, cText2, true), line);
                modNameOff.hover.textColor = modNameOff.active.textColor = cAccent;
                link = Inline(Label(small, cText2), line);
                link.hover.textColor = link.active.textColor = cTextStrong;
                link.alignment = TextAnchor.MiddleCenter;
                link.padding = Pad(8, 8, 0, 0);

                chip = CopyStyle(s.button);
                Text(chip, small, cText);
                foreach (var on in new[] { chip.onNormal, chip.onHover, chip.onActive, chip.onFocused })
                    Look(on, controlHover, cAccent);
                chip.fixedHeight = Scale(line);
                chip.padding = Pad(10, 10, 0, 0);
                chip.margin = Pad(4, 0, 3, 3);

                primary = CopyStyle(button);
                Button(primary, body, accent, accentHover, accent, cOnAccent, accent, accentHover, cOnAccent);
                chipPrimary = CopyStyle(chip);
                Button(chipPrimary, small, accent, accentHover, accent, cOnAccent, accent, accentHover, cOnAccent);

                // The installer's segmented control: one track, the picked segment dark on it.
                var inset = Scale(2);
                // A group stretches when its style or any child does, whatever ExpandWidth says: these don't.
                segments = new GUIStyle { border = Slice(r6), padding = RectOffset(inset), margin = Pad(4, 8, 3, 3), stretchWidth = false };
                fit = new GUIStyle { stretchWidth = false };
                Background(segments, control);
                segment = CopyStyle(chip);
                Text(segment, small, cText2);
                Background(segment, null);
                segment.hover.textColor = cText;
                var picked = Rounded(cField, cLine, r6);
                foreach (var on in new[] { segment.onNormal, segment.onHover, segment.onActive, segment.onFocused })
                    Look(on, picked, cTextStrong);
                segment.fixedHeight = Scale(line) - inset * 2;
                segment.padding = Pad(12, 12, 0, 0);
                segment.margin = new RectOffset();
                // A page number: a segment without a track, as tall as a chip.
                page = CopyStyle(segment);
                page.fixedHeight = Scale(line);
                page.padding = Pad(9, 9, 0, 0);
                page.margin = Pad(1, 1, 3, 3);

                // Tags after a mod's name: where it comes from, and what is wrong with it.
                int tagHeight = Scale(22), r4 = Scale(4);
                Func<Color32, Color32, Color32, GUIStyle> tag = (text, fill, border) =>
                {
                    var t = Label(small, text, true);
                    Background(t, Rounded(fill, border, r4));
                    t.border = Slice(r4);
                    t.fixedHeight = tagHeight;
                    t.alignment = TextAnchor.MiddleLeft;
                    t.wordWrap = false;
                    t.padding = Pad(6, 6, 0, 0);
                    t.margin = RectOffset(Scale(4), Scale(4), Scale(3) + (Scale(line) - tagHeight) / 2, 0);
                    return t;
                };
                badge = tag(cText2, cControl, cControl);
                tagDanger = tag(cDanger, Color32.Lerp(cWindow, cDanger, 0.15f), Color32.Lerp(cWindow, cDanger, 0.5f));

                option = CopyStyle(s.button);
                Background(option, null);
                option.hover.background = controlHover;
                option.active.background = controlPressed;
                // Unity draws the off state when an on state has no background.
                foreach (var on in new[] { option.onNormal, option.onFocused, option.onActive })
                    Look(on, control, cAccent);
                Look(option.onHover, controlHover, cAccent);
                option.alignment = TextAnchor.MiddleLeft;
                option.margin = Pad(0, 0, 1, 1);

                search = CopyStyle(s.textField);
                search.fixedHeight = Scale(line);
                search.margin = Pad(0, 6, 3, 3);
                search.padding = Pad(10, 10, 0, 0);
                search.alignment = TextAnchor.MiddleLeft;
                placeholder = CopyStyle(search);
                Background(placeholder, null);
                Text(placeholder, body, cText3);

                // The mod's on/off switch, drawn at its pixel size.
                int switchW = Scale(34), switchH = Scale(20);
                toggleSwitch = new GUIStyle();
                toggleSwitch.normal.background = toggleSwitch.focused.background = Switch(false, false, switchW, switchH);
                toggleSwitch.hover.background = toggleSwitch.active.background = Switch(false, true, switchW, switchH);
                toggleSwitch.onNormal.background = toggleSwitch.onFocused.background = Switch(true, false, switchW, switchH);
                toggleSwitch.onHover.background = toggleSwitch.onActive.background = Switch(true, true, switchW, switchH);
                toggleSwitch.fixedWidth = switchW;
                toggleSwitch.fixedHeight = switchH;
                toggleSwitch.margin = RectOffset(0, Scale(12), Scale(3) + (Scale(line) - switchH) / 2, 0);

                // Margin, not padding: a styled group takes max(padding, child margin), which would undo the switch's centring margin.
                row = new GUIStyle { margin = Pad(0, 0, 9, 9) };
                panel = CopyStyle(s.box);
                panel.alignment = TextAnchor.UpperLeft;
                panel.padding = Pad(14, 14, 12, 12);
                panel.margin = Pad(0, 0, 0, 10);

                logLine = Label(small, cText2);
                logLine.margin = new RectOffset();
                logLine.padding = Pad(0, 0, 1, 1);
                logError = CopyStyle(logLine);
                Text(logError, small, cDanger);

                section = Label(16, cTextStrong, true);
                section.margin = Pad(0, 0, 14, 8);
                settingLabel = Label(body, cText);
                settingLabel.fixedWidth = Scale(200);
                settingLabel.fixedHeight = Scale(line);
                settingLabel.alignment = TextAnchor.MiddleLeft;
                settingLabel.wordWrap = false;
                settingLabel.margin = Pad(0, 12, 3, 3);
                settingHint = CopyStyle(detail);
                settingHint.alignment = TextAnchor.MiddleLeft;
                settingHint.margin = Pad(0, 0, 3, 3);
                settingHint.padding = Pad(0, 0, 8, 8);
                valueLabel = CopyStyle(settingLabel);
                valueLabel.fixedWidth = 0;
                sliderRow = new GUIStyle { stretchWidth = true, fixedHeight = Scale(line), margin = Pad(0, 12, 3, 3) };
                valueLabel.stretchWidth = false;
                Text(valueLabel, small, cText3);
            }

#if IL2CPP
            // IL2CPP games may strip these constructors.
            static GUIStyle CopyStyle(GUIStyle other) => Il2CppCompat.CopyStyle(other);
            static Font LoadFont(string path) => Il2CppCompat.LoadFont(path);
            static Font CreateDynamicFont(string[] names, int size) => Il2CppCompat.CreateDynamicFont(names, size);
            static bool HasCharacter(Font font, char c) => Il2CppCompat.HasCharacter(font, c);
#else
            static GUIStyle CopyStyle(GUIStyle other) => new GUIStyle(other);
            static Font LoadFont(string path) => new Font(path);
            static Font CreateDynamicFont(string[] names, int size) => Font.CreateDynamicFontFromOSFont(names, size);
            static bool HasCharacter(Font font, char c) => font.HasCharacter(c);
#endif

            // Unity versions without this read new Font(path) as an OS font name and render nothing.
            static bool? canLoadFontFilesCache;
            static bool CanLoadFontFiles()
            {
                if (canLoadFontFilesCache.HasValue)
                    return canLoadFontFilesCache.Value;
                try
                {
                    canLoadFontFilesCache = typeof(Font).GetMethod("Internal_CreateFontFromPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) != null;
                }
                catch
                {
                    canLoadFontFilesCache = false;
                }
                return canLoadFontFilesCache.Value;
            }
            static string loadedFont = "";

            private void LoadFonts()
            {
                var name = Params.UIFont ?? "";
                // Pretendard has no Chinese, so a Chinese window draws with Noto Sans SC.
                var files = name.Length == 0 && CurrentLanguage == "zh-CN"
                    ? new[] { "NotoSansSC-Regular.otf", "NotoSansSC-Medium.otf" }
                    : new[] { "Pretendard-Regular.otf", "Pretendard-SemiBold.otf" };
                var key = name.Length > 0 ? name : files[0];
                if (regularFont != null && key == loadedFont)
                    return;
                loadedFont = key;
                fieldFont = null;
                if (name.Length > 0)
                {
                    try
                    {
                        regularFont = strongFont = CreateDynamicFont(new[] { name }, Scale(globalFontSize));
                        if (regularFont != null && BindTextCoreFontName(regularFont, new[] { name }))
                        {
                            regularFont.hideFlags = HideFlags.HideAndDontSave;
                        }
                        else
                        {
                            if (regularFont != null)
                                Destroy(regularFont);
                            Logger.Log($"OS font '{name}' cannot be resolved by Unity, using Unity's default font.", "[Manager] [Warning] ");
                            regularFont = strongFont = mSkin.font;
                        }
                        strongStyle = FontStyle.Bold;
                        return;
                    }
                    catch (Exception e)
                    {
                        Logger.Log($"Can't create OS font '{name}' ({e.Message}), using Unity's default font.", "[Manager] [Warning] ");
                        regularFont = strongFont = mSkin.font;
                        strongStyle = FontStyle.Bold;
                        return;
                    }
                }
                var dir = ManagerDir;
                var regular = Path.Combine(dir, files[0]);
                var strong = Path.Combine(dir, files[1]);
                if (CanLoadFontFiles() && File.Exists(regular) && File.Exists(strong))
                {
                    try
                    {
                        // A font loaded from a file has no default size, so every style sets one.
                        regularFont = LoadFont(regular);
                        strongFont = LoadFont(strong);
                        if (regularFont != null)
                            regularFont.hideFlags = HideFlags.HideAndDontSave;
                        if (strongFont != null)
                            strongFont.hideFlags = HideFlags.HideAndDontSave;
                        strongStyle = FontStyle.Normal;
                        if (regularFont != null && !regularFont.dynamic)
                            fieldFont = LoadFieldFont(CurrentLanguage == "zh-CN");
                        return;
                    }
                    catch (Exception e)
                    {
                        Logger.Log($"Can't load font files ({e.Message}), using Unity's default font.", "[Manager] [Warning] ");
                    }
                }
                Logger.Error($"Can't load {files[0]} and {files[1]} next to UnityModManager.dll, using Unity's default font.");
                regularFont = strongFont = mSkin.font;
                strongStyle = FontStyle.Bold;
            }

            // Unity's built-in font (LegacyRuntime.ttf on Unity 2022.2+/6) lacks CJK glyphs, so text fields
            // use a dynamic OS font with Hangul/Hanzi coverage when labels use a bundled file font.
            internal static string[] FieldFontCandidates(bool zhCn, bool isMac, bool isLinux)
            {
                if (isMac)
                {
                    return zhCn
                        ? new[] { "PingFang SC", "Apple SD Gothic Neo", "Helvetica Neue", "Arial" }
                        : new[] { "Apple SD Gothic Neo", "PingFang SC", "Helvetica Neue", "Arial" };
                }
                if (isLinux)
                {
                    return zhCn
                        ? new[] { "Noto Sans CJK SC", "Noto Sans CJK KR", "Noto Sans", "Liberation Sans", "DejaVu Sans" }
                        : new[] { "Noto Sans CJK KR", "NanumGothic", "Noto Sans CJK SC", "Noto Sans", "Liberation Sans", "DejaVu Sans" };
                }
                return zhCn
                    ? new[] { "Microsoft YaHei", "微软雅黑", "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }
                    : new[] { "Malgun Gothic", "맑은 고딕", "Microsoft YaHei", "微软雅黑", "Segoe UI", "Arial" };
            }

            static bool textCoreChecked;
            static PropertyInfo textCoreDefaultSettings;
            static MethodInfo textCoreGetCachedFontAsset;

            static bool TryGetTextCoreCache(out object settings, out MethodInfo getCached)
            {
                if (!textCoreChecked)
                {
                    textCoreChecked = true;
                    try
                    {
                        var rt = typeof(GUIStyle).Assembly.GetType("UnityEngine.RuntimeTextSettings");
                        if (rt != null)
                        {
                            textCoreDefaultSettings = rt.GetProperty("defaultTextSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                            for (var t = rt; t != null && textCoreGetCachedFontAsset == null; t = t.BaseType)
                                textCoreGetCachedFontAsset = t.GetMethod("GetCachedFontAsset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Font) }, null);
                        }
                    }
                    catch
                    {
                        textCoreDefaultSettings = null;
                        textCoreGetCachedFontAsset = null;
                    }
                }
                getCached = textCoreGetCachedFontAsset;
                if (textCoreDefaultSettings == null || getCached == null)
                {
                    settings = null;
                    return false;
                }
                try
                {
                    settings = textCoreDefaultSettings.GetValue(null, null);
                    return settings != null;
                }
                catch
                {
                    settings = null;
                    return false;
                }
            }

            // Unity 6 IMGUI converts Font via TextCore (FontAsset.CreateFontAsset(font.name, "Regular", 90)).
            // CreateDynamicFontFromOSFont leaves font.name empty, so bind the first candidate TextCore resolves.
            static bool BindTextCoreFontName(Font font, string[] candidates)
            {
                if (font == null || candidates == null || candidates.Length == 0)
                    return false;
                if (!TryGetTextCoreCache(out var settings, out var getCached))
                {
                    font.name = candidates[0];
                    return true;
                }
                var probed = false;
                foreach (var candidate in candidates)
                {
                    if (string.IsNullOrEmpty(candidate))
                        continue;
                    font.name = candidate;
                    try
                    {
                        var asset = getCached.Invoke(settings, new object[] { font });
                        probed = true;
                        if (asset is UnityEngine.Object uo && uo != null)
                            return true;
                    }
                    catch
                    {
                        if (!probed)
                            return true;
                    }
                }
                return false;
            }

            private Font LoadFieldFont(bool zhCn)
            {
                var names = FieldFontCandidates(zhCn, IsMacPlatform(), IsLinuxPlatform());
                try
                {
                    var font = CreateDynamicFont(names, Scale(globalFontSize));
                    if (font != null)
                    {
                        if (font.dynamic && HasCharacter(font, 'a') && BindTextCoreFontName(font, names))
                        {
                            font.hideFlags = HideFlags.HideAndDontSave;
                            return font;
                        }
                        Destroy(font);
                    }
                }
                catch (Exception e)
                {
                    Logger.Log($"Can't create dynamic OS font for text fields ({e.Message}), using Unity's default font.", "[Manager] [Warning] ");
                }
                return null;
            }

            static GUIStyleState[] States(GUIStyle s) => new[] { s.normal, s.hover, s.active, s.focused, s.onNormal, s.onHover, s.onActive, s.onFocused };

            static void Text(GUIStyle s, int size, Color32 color, bool strong = false)
            {
                s.font = strong ? strongFont : regularFont;
                s.fontStyle = strong ? strongStyle : FontStyle.Normal;
                s.fontSize = Scale(size);
                s.richText = true;
                foreach (var state in States(s))
                    state.textColor = color;
            }

            static void Background(GUIStyle s, Texture2D background)
            {
                foreach (var state in States(s))
                    state.background = background;
            }

            static void Look(GUIStyleState state, Texture2D background, Color32 text)
            {
                state.background = background;
                state.textColor = text;
            }

            static void Button(GUIStyle s, int size, Texture2D normal, Texture2D hover, Texture2D pressed, Color32 text, Texture2D on, Texture2D onHover, Color32 onText)
            {
                Text(s, size, text);
                Look(s.normal, normal, text);
                Look(s.hover, hover, text);
                Look(s.active, pressed, text);
                Look(s.focused, normal, text);
                Look(s.onNormal, on, onText);
                Look(s.onHover, onHover, onText);
                Look(s.onActive, on, onText);
                Look(s.onFocused, on, onText);
                s.alignment = TextAnchor.MiddleCenter;
            }

            GUIStyle Label(int size, Color32 color, bool strong = false)
            {
                var s = CopyStyle(mSkin.label);
                Text(s, size, color, strong);
                return s;
            }

            static GUIStyle Inline(GUIStyle s, int height)
            {
                s.fixedHeight = Scale(height);
                s.alignment = TextAnchor.MiddleLeft;
                s.wordWrap = false;
                s.margin = Pad(4, 4, 3, 3);
                return s;
            }

            static void Scrollbar(GUIStyle bar, GUIStyle thumb, bool vertical, int track, int pill)
            {
                Background(bar, null);
                bar.border = new RectOffset();
                bar.padding = new RectOffset();
                bar.margin = vertical ? RectOffset(Scale(4), 0, 0, 0) : RectOffset(0, 0, Scale(4), 0);
                int w = vertical ? track : pill + 1, h = vertical ? pill + 1 : track;
                Func<Color32, Texture2D> paint = c => Paint(w, h, (x, y) => Fill(c, Cover(vertical
                    ? Rounded(x, y, (track - pill) / 2f, 0, pill, h, pill / 2f)
                    : Rounded(x, y, 0, (track - pill) / 2f, w, pill, pill / 2f))));
                Background(thumb, paint(cLineStrong));
                thumb.hover.background = thumb.active.background = paint(cText3);
                thumb.border = vertical ? RectOffset(0, 0, pill / 2, pill / 2) : RectOffset(pill / 2, pill / 2, 0, 0);
                thumb.padding = new RectOffset();
                thumb.margin = new RectOffset();
                if (vertical) { bar.fixedWidth = track; thumb.fixedWidth = track; }
                else { bar.fixedHeight = track; thumb.fixedHeight = track; }
            }

            static RectOffset Pad(int left, int right, int top, int bottom) => RectOffset(Scale(left), Scale(right), Scale(top), Scale(bottom));

            static RectOffset Slice(int radius) => RectOffset(radius + 1);

            // Textures are drawn from signed distances, so edges are anti-aliased at any UI scale.

            static Texture2D Paint(int w, int h, Func<float, float, Color> shade)
            {
                // Point filtering: textures are drawn at their pixel size, and a stretched one-texel 9-slice centre must not blend with its neighbours.
#if IL2CPP
                var tex = Utils.CreateTexture2D(w, h, TextureFormat.ARGB32, false);
                tex.hideFlags = HideFlags.HideAndDontSave;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Point;
#else
                var tex = new Texture2D(w, h, TextureFormat.ARGB32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Point };
#endif
                var pixels = new Color[w * h];
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                        pixels[(h - 1 - y) * w + x] = shade(x + 0.5f, y + 0.5f); // y grows downwards, rows are stored bottom-up
                tex.SetPixels(pixels);
                tex.Apply();
                paintedTextures.Add(tex);
                return tex;
            }

            // A 9-slice rounded rectangle with a 1px border.
            static Texture2D Rounded(Color32 fill, Color32 border, int radius)
            {
                var size = radius * 2 + 3;
                return Paint(size, size, (x, y) =>
                {
                    var d = Rounded(x, y, 0, 0, size, size, radius);
                    return Fill(Color.Lerp(border, fill, Cover(d + 1)), Cover(d));
                });
            }

            static Texture2D Disc(int size, Color32 color) => Paint(size, size, (x, y) => Fill(color, Cover(Distance(x, y, size / 2f, size / 2f) - size / 2f + 0.5f)));

            static Texture2D Switch(bool on, bool hover, int w, int h)
            {
                var track = on ? (hover ? Rgb(0x52B581) : Rgb(0x449F70)) : hover ? Rgb(0x4A4A52) : cLineStrong;
                var knob = h / 2f - Scale(3);
                var knobX = on ? w - h / 2f : h / 2f;
                // The knob stays light, so the track is a darker green than the accent when on: white on the accent barely shows.
                return Paint(w, h, (x, y) => Over(Fill(cTextStrong, Cover(Distance(x, y, knobX, h / 2f) - knob)), Fill(track, Cover(Rounded(x, y, 0, 0, w, h, h / 2f)))));
            }

            static Texture2D Check(bool on, bool hover, int box, int height)
            {
                var top = (height - box) / 2f;
                var u = box / 16f;
                return Paint(box + 1, height, (x, y) =>
                {
                    var d = Rounded(x, y, 0, top, box, box, Scale(4));
                    if (!on)
                        return Fill(Color.Lerp(hover ? cText3 : cLineStrong, cField, Cover(d + 1)), Cover(d));
                    var ty = y - top;
                    var tick = Mathf.Min(Segment(x, ty, 4 * u, 8.5f * u, 7 * u, 11.5f * u), Segment(x, ty, 7 * u, 11.5f * u, 12 * u, 5 * u)) - 1.1f * u;
                    return Over(Fill(cOnAccent, Cover(tick)), Fill(hover ? cAccentHover : cAccent, Cover(d)));
                });
            }

            static float Rounded(float x, float y, float left, float top, float w, float h, float r)
            {
                var qx = Mathf.Abs(x - left - w / 2) - (w / 2 - r);
                var qy = Mathf.Abs(y - top - h / 2) - (h / 2 - r);
                var ox = Mathf.Max(qx, 0);
                var oy = Mathf.Max(qy, 0);
                return Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0) - r;
            }

            static float Distance(float x, float y, float cx, float cy) => Mathf.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));

            static float Segment(float x, float y, float ax, float ay, float bx, float by)
            {
                float dx = bx - ax, dy = by - ay;
                var t = Mathf.Clamp01(((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy));
                return Distance(x, y, ax + t * dx, ay + t * dy);
            }

            static float Cover(float distance) => Mathf.Clamp01(0.5f - distance);

            static Color Fill(Color color, float coverage)
            {
                color.a *= coverage;
                return color;
            }

            static Color Over(Color top, Color bottom)
            {
                var a = top.a + bottom.a * (1 - top.a);
                if (a <= 0) return Color.clear;
                var c = (top * top.a + bottom * (bottom.a * (1 - top.a))) / a;
                c.a = a;
                return c;
            }
        }
    }
}
