//! The text people read, in their language. The catalogs are the JSON files in `lang/`: `locales.json` names the
//! languages, and each layer (`game`, the in-game window's, which reads the same files; `installer`) has one flat
//! file of key to message per language. English is the source, so a message a language lacks shows in English.
//! Messages take `{{name}}` placeholders.
//!
//! `t!("key")` is the message, `t!("key", name = value)` fills its placeholders, and `tn!("key", count)` picks
//! `key.one` or `key.other` (or the language's other plural forms) for a count. A key that isn't in the English
//! catalog fails the build.

pub use rune_i18n::{Key, PluralKey};

include!(concat!(env!("OUT_DIR"), "/i18n.rs"));

pub static I18N: rune_i18n::I18n = rune_i18n::I18n::new(&CATALOG);

/// Switches to a language by id (`ko`, `zh-CN`) or tag (`ko-KR`); empty follows the system's. English when none fits.
pub fn set_language(id: &str) {
    let system = if id.is_empty() { rune_i18n::system_languages() } else { vec![id.to_string()] };
    I18N.set_locale(I18N.negotiate(system.iter().map(String::as_str)));
}

/// The current language's id.
pub fn language() -> &'static str {
    I18N.info().id()
}

/// Every language: id and its name in itself.
pub fn languages() -> Vec<(&'static str, &'static str)> {
    I18N.locales().iter().map(|l| (l.id(), l.label())).collect()
}

#[macro_export]
macro_rules! t {
    ($key:literal) => {{
        const KEY: $crate::i18n::Key = $crate::i18n::Key::named($crate::i18n::KEYS, $key);
        $crate::i18n::I18N.text(KEY)
    }};
    ($key:literal, $($name:ident = $value:expr),+ $(,)?) => {{
        const KEY: $crate::i18n::Key = $crate::i18n::Key::named($crate::i18n::KEYS, $key);
        $crate::i18n::I18N.format(KEY, &[$((stringify!($name), &$value as &dyn ::core::fmt::Display)),+])
    }};
}

#[macro_export]
macro_rules! tn {
    ($key:literal, $count:expr) => {{
        const KEY: $crate::i18n::PluralKey = $crate::i18n::PluralKey::named($crate::i18n::PLURALS, $key);
        $crate::i18n::I18N.plural_format(KEY, $count as u64, &[])
    }};
}

#[cfg(test)]
mod tests {
    use super::*;

    // One test: the language is process-wide.
    #[test]
    fn messages_follow_the_language_and_fall_back_to_english() {
        set_language("ko-KR");
        assert_eq!((language(), t!("install")), ("ko", "설치"));
        assert_eq!(tn!("mods.count", 1), "모드 1개");
        assert_eq!(t!("report.loaded", loaded = 3, total = 4), "3/4 로드됨");
        set_language("zh-CN");
        assert_eq!(tn!("mods.count", 2), "2 个模组");
        set_language("fr");
        assert_eq!((language(), tn!("mods.count", 1), tn!("mods.count", 2)), ("en", "1 mod".to_string(), "2 mods".to_string()));
    }

    /// Every language's catalog has the source's keys, with the same placeholders: nothing shows half in English.
    #[test]
    fn every_language_is_complete() {
        let lang = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../lang");
        let read = |layer: &str, id: &str| -> std::collections::BTreeMap<String, serde_json::Value> {
            serde_json::from_str(&std::fs::read_to_string(lang.join(layer).join(format!("{id}.json"))).unwrap()).unwrap()
        };
        let names = |m: &serde_json::Value| -> Vec<String> {
            let mut v: Vec<String> = rune_i18n::parts(m.as_str().unwrap_or("")).filter_map(|p| if let rune_i18n::Part::Arg(a) = p { Some(a.to_string()) } else { None }).collect();
            v.sort();
            v
        };
        for layer in ["game", "installer"] {
            let source = read(layer, "en");
            for (id, _) in languages().into_iter().skip(1) {
                let other = read(layer, id);
                for (key, text) in &source {
                    // A language without a singular has no `.one`.
                    match other.get(key) {
                        Some(o) => assert_eq!(names(o), names(text), "{id} {key}"),
                        None => assert!(key.ends_with(".one"), "{id} has no {key}"),
                    }
                }
                assert!(other.keys().all(|k| source.contains_key(k)), "{id} has keys English lacks");
            }
        }
    }

    /// The in-game window names its messages in C#, where nothing checks them at build time.
    #[test]
    fn the_game_window_only_uses_keys_it_has() {
        let repo = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../..");
        let has = |key: &str| KEYS.contains(&key);
        let mut seen = 0;
        for entry in std::fs::read_dir(repo.join("UnityModManager")).unwrap().flatten().filter(|e| e.path().extension().is_some_and(|x| x == "cs")) {
            let src = std::fs::read_to_string(entry.path()).unwrap();
            for (at, _) in src.match_indices("T(").chain(src.match_indices("Tn(")) {
                if src[..at].ends_with(|c: char| c.is_alphanumeric() || c == '_' || c == '<') {
                    continue;
                }
                let plural = src[at..].starts_with("Tn(");
                // The first argument, which has no comma: one literal, or a choice between literals.
                let first = src[at..].split([',', ';', '\n']).next().unwrap();
                for key in first.split('"').skip(1).step_by(2).filter(|k| !k.ends_with('.') && !k.starts_with('.') && !k.is_empty() && k.chars().all(|c| c.is_ascii_lowercase() || c == '_' || c == '.')) {
                    seen += 1;
                    let ok = if plural { has(&format!("{key}.other")) } else { has(key) };
                    assert!(ok, "{}: no message {key}", entry.path().display());
                }
            }
        }
        assert!(seen > 60, "found only {seen} keys: has T() changed?");
    }
}
