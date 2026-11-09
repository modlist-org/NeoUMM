//! The NeoUMM runtime this installer puts in game folders: `VERSION` and every file of `dist/`, by relative path.
include!(concat!(env!("OUT_DIR"), "/files.rs"));

pub fn file(rel: &str) -> Option<&'static [u8]> {
    FILES.iter().find(|(r, _)| *r == rel).map(|(_, b)| *b)
}
