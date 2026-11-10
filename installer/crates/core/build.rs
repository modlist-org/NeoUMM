// The message catalogs in `lang/` (shared with the in-game window) become the code `i18n.rs` includes.
fn main() {
    let lang = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../lang");
    let out = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap());
    rune_i18n::codegen::generate(&lang, &out).expect("lang/ catalogs");
}
