using System;
using System.Collections.Generic;
using System.IO;
using TinyJson;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public partial class UI
        {
            // The window's text, by key. The messages are the JSON files in lang/ next to UnityModManager.dll (the
            // repository's lang/game, which the installer reads too): one flat file of key to message per language, named
            // in locales.json. English is the source, so a message a language lacks shows in English. Messages take
            // {{name}} placeholders. Logs stay English. Pretendard has Latin and Hangul; a Chinese window draws with
            // Noto Sans SC instead (LoadFonts). Anything neither has comes from an OS font that has it.
            static readonly Dictionary<string, Dictionary<string, string>> catalogs = new Dictionary<string, Dictionary<string, string>>();

            // Settings > Language: null follows the system language. Each language is named in itself.
            static string[] languageCodes = { null, "en" };
            static string[] languageNames = { "language.auto", "English" };

            static string systemLanguage;
            static bool languagesRead;

            static string LangPath(string file) => Path.Combine(Path.Combine(Path.GetDirectoryName(typeof(UI).Assembly.Location), "lang"), file);

            static void ReadLanguages()
            {
                languagesRead = true;
                try
                {
                    var codes = new List<string> { null };
                    var names = new List<string> { "language.auto" };
                    var index = File.ReadAllText(LangPath("locales.json")).FromJson<Dictionary<string, object>>();
                    foreach (Dictionary<string, object> locale in (List<object>)index["locales"])
                    {
                        codes.Add((string)locale["id"]);
                        names.Add((string)locale["label"]);
                    }
                    languageCodes = codes.ToArray();
                    languageNames = names.ToArray();
                }
                catch (Exception e)
                {
                    Logger.Error("Can't read lang/locales.json next to UnityModManager.dll, showing message keys: " + e.Message);
                }
            }

            static Dictionary<string, string> Catalog(string code)
            {
                if (catalogs.TryGetValue(code, out var catalog))
                    return catalog;
                catalog = new Dictionary<string, string>();
                try
                {
                    // "schema" is a number: only the strings are messages.
                    foreach (var item in File.ReadAllText(LangPath(code + ".json")).FromJson<Dictionary<string, object>>())
                        if (item.Value is string text)
                            catalog[item.Key] = text;
                }
                catch (Exception e)
                {
                    Logger.Error($"Can't read lang/{code}.json next to UnityModManager.dll: " + e.Message);
                }
                return catalogs[code] = catalog;
            }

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
                    if (!languagesRead)
                        ReadLanguages();
                    return Params.Language != null && Array.IndexOf(languageCodes, Params.Language) > 0 ? Params.Language : systemLanguage;
                }
            }

            // The message of a key, with each name, value pair of args in place of {{name}}. A key no catalog has shows as
            // itself, so text that isn't a key (a plugin's GUID) passes through.
            internal static string T(string key, params object[] args)
            {
                if (!Catalog(CurrentLanguage).TryGetValue(key, out var text) && !Catalog("en").TryGetValue(key, out text))
                    text = key;
                for (var i = 0; i + 1 < args.Length; i += 2)
                    text = text.Replace("{{" + args[i] + "}}", Convert.ToString(args[i + 1]));
                return text;
            }

            // key.one for one, where the language has a singular, and key.other otherwise; {{count}} is the count.
            internal static string Tn(string key, int count)
            {
                var one = count == 1 && (Catalog(CurrentLanguage).ContainsKey(key + ".one") || !Catalog(CurrentLanguage).ContainsKey(key + ".other"));
                return T(key + (one ? ".one" : ".other"), "count", count);
            }
        }
    }
}
