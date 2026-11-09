using System.Collections.Generic;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class UI
        {
            // The window's text in other languages, keyed by its English text; anything missing shows in English. Logs stay
            // English. Pretendard has Latin and Hangul; a Chinese window draws with Noto Sans SC instead (LoadFonts). Anything
            // neither has comes from an OS font that has it.
            static readonly Dictionary<string, Dictionary<string, string>> translations = new Dictionary<string, Dictionary<string, string>>
            {
                ["ko"] = new Dictionary<string, string>
                {
                    ["Mods"] = "모드",
                    ["Logs"] = "로그",
                    ["Settings"] = "설정",
                    ["Save"] = "저장",
                    ["Close"] = "닫기",
                    ["Hold Ctrl to drag from anywhere"] = "Ctrl을 누르고 있으면 아무 곳이나 끌어 옮길 수 있습니다",
                    ["Clear"] = "지우기",
                    ["Open detailed log"] = "자세한 로그 열기",
                    ["Search mods"] = "모드 검색",
                    ["1 mod"] = "모드 1개",
                    ["{0} mods"] = "모드 {0}개",
                    ["{0} failed to load"] = "{0}개 로드 실패",
                    ["No mods yet. Mods go in {0}"] = "아직 모드가 없습니다. 모드는 여기에 넣으세요: {0}",
                    ["No mods match “{0}”"] = "“{0}”에 맞는 모드가 없습니다",
                    ["Update {0}"] = "업데이트 {0}",
                    ["Failed to load"] = "로드 실패",
                    ["Incompatible with {0}"] = "호환되지 않는 플러그인: {0}",
                    ["Missing {0}"] = "필요한 플러그인 없음: {0}",
                    ["A dependency did not load"] = "필요한 플러그인이 로드되지 않음",
                    ["Off after restart"] = "다시 시작하면 꺼짐",
                    ["Not loaded"] = "로드 안 됨",
                    ["Home page"] = "홈페이지",
                    ["Options"] = "옵션",
                    ["Reload"] = "다시 로드",
                    ["Turn the mod on to see its options."] = "모드를 켜면 옵션이 보입니다.",
                    ["Needs mod manager {0}"] = "모드 매니저 {0} 이상 필요",
                    ["Needs game version {0}"] = "게임 버전 {0} 이상 필요",
                    ["Requires {0}"] = "필요한 모드: {0}",
                    ["missing"] = "없음",
                    ["inactive"] = "꺼짐",
                    ["outdated"] = "버전 낮음",
                    ["Plugin"] = "플러그인",
                    ["Mod"] = "모드",
                    ["{0} by {1}"] = "{1} 제작 {0}",
                    ["General"] = "일반",
                    ["Language"] = "언어",
                    ["Auto"] = "자동",
                    ["Hotkey"] = "단축키",
                    ["UMM Hotkey"] = "UMM 단축키",
                    ["None means Ctrl + F10"] = "없으면 Ctrl + F10",
                    ["Check for mod updates"] = "모드 업데이트 확인",
                    ["Never"] = "안 함",
                    ["Once a day"] = "하루 한 번",
                    ["Every launch"] = "실행할 때마다",
                    ["Open on startup"] = "시작할 때 열기",
                    ["No"] = "아니요",
                    ["Yes"] = "예",
                    ["Window"] = "창",
                    ["Width"] = "너비",
                    ["Height"] = "높이",
                    ["Apply size"] = "크기 적용",
                    ["Appearance"] = "모양",
                    ["Font"] = "글꼴",
                    ["Pretendard (built-in)"] = "Pretendard (내장)",
                    ["Scale"] = "배율",
                    ["Apply scale"] = "배율 적용",
                    ["Mod hotkeys"] = "모드 단축키",
                    ["Press key..."] = "키를 누르세요...",
                    ["Assign"] = "지정",
                    ["None"] = "없음",
                },
                ["zh-CN"] = new Dictionary<string, string>
                {
                    ["Mods"] = "模组",
                    ["Logs"] = "日志",
                    ["Settings"] = "设置",
                    ["Save"] = "保存",
                    ["Close"] = "关闭",
                    ["Hold Ctrl to drag from anywhere"] = "按住 Ctrl 可从任意位置拖动",
                    ["Clear"] = "清除",
                    ["Open detailed log"] = "打开详细日志",
                    ["Search mods"] = "搜索模组",
                    ["1 mod"] = "1 个模组",
                    ["{0} mods"] = "{0} 个模组",
                    ["{0} failed to load"] = "{0} 个加载失败",
                    ["No mods yet. Mods go in {0}"] = "还没有模组。请将模组放入：{0}",
                    ["No mods match “{0}”"] = "没有与“{0}”匹配的模组",
                    ["Update {0}"] = "更新 {0}",
                    ["Failed to load"] = "加载失败",
                    ["Incompatible with {0}"] = "与 {0} 不兼容",
                    ["Missing {0}"] = "缺少 {0}",
                    ["A dependency did not load"] = "有依赖项未能加载",
                    ["Off after restart"] = "重启后关闭",
                    ["Not loaded"] = "未加载",
                    ["Home page"] = "主页",
                    ["Options"] = "选项",
                    ["Reload"] = "重新加载",
                    ["Turn the mod on to see its options."] = "启用模组后即可查看其选项。",
                    ["Needs mod manager {0}"] = "需要模组管理器 {0} 或更高版本",
                    ["Needs game version {0}"] = "需要游戏版本 {0} 或更高版本",
                    ["Requires {0}"] = "需要模组：{0}",
                    ["missing"] = "缺失",
                    ["inactive"] = "未启用",
                    ["outdated"] = "版本过旧",
                    ["Plugin"] = "插件",
                    ["Mod"] = "模组",
                    ["{0} by {1}"] = "{1} 制作的{0}",
                    ["General"] = "常规",
                    ["Language"] = "语言",
                    ["Auto"] = "自动",
                    ["Hotkey"] = "快捷键",
                    ["UMM Hotkey"] = "UMM 快捷键",
                    ["None means Ctrl + F10"] = "未设置时为 Ctrl + F10",
                    ["Check for mod updates"] = "检查模组更新",
                    ["Never"] = "从不",
                    ["Once a day"] = "每天一次",
                    ["Every launch"] = "每次启动",
                    ["Open on startup"] = "启动时打开",
                    ["No"] = "否",
                    ["Yes"] = "是",
                    ["Window"] = "窗口",
                    ["Width"] = "宽度",
                    ["Height"] = "高度",
                    ["Apply size"] = "应用尺寸",
                    ["Appearance"] = "外观",
                    ["Font"] = "字体",
                    ["Pretendard (built-in)"] = "Noto Sans SC（内置）",
                    ["Scale"] = "缩放",
                    ["Apply scale"] = "应用缩放",
                    ["Mod hotkeys"] = "模组快捷键",
                    ["Press key..."] = "请按下按键...",
                    ["Assign"] = "指定",
                    ["None"] = "无",
                },
            };

            // Settings > Language: null follows the system language. Each language is named in itself.
            static readonly string[] languageCodes = { null, "en", "ko", "zh-CN" };
            static readonly string[] languageNames = { "Auto", "English", "한국어", "简体中文" };

            static string systemLanguage;
            static string languageCode = "";
            static Dictionary<string, string> language;

            // The language chosen in Settings, or the system's.
            static string CurrentLanguage
            {
                get
                {
                    // Read on first use: OnGUI runs on the main thread, where Unity answers.
                    if (systemLanguage == null)
                    {
                        var system = Application.systemLanguage;
                        systemLanguage = system == SystemLanguage.Korean ? "ko"
                            : system == SystemLanguage.ChineseSimplified || system == SystemLanguage.Chinese ? "zh-CN" : "en";
                    }
                    return Params.Language ?? systemLanguage;
                }
            }

            internal static string T(string text)
            {
                var code = CurrentLanguage;
                if (code != languageCode)
                {
                    languageCode = code;
                    translations.TryGetValue(code, out language);
                }
                return language != null && language.TryGetValue(text, out var translated) ? translated : text;
            }
        }
    }
}
