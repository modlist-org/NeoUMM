//! Korean or English for text that game modules write for people (migration steps, warnings). The app sets it from
//! the language setting; the CLI stays English.

use std::sync::atomic::{AtomicBool, Ordering};

static KO: AtomicBool = AtomicBool::new(false);

pub fn set_korean(on: bool) {
    KO.store(on, Ordering::Relaxed);
}

pub fn korean() -> bool {
    KO.load(Ordering::Relaxed)
}

pub fn t(ko: &'static str, en: &'static str) -> &'static str {
    if korean() { ko } else { en }
}
