//! Loose version comparison: mods use `1.2.3`, `2.1.0_beta3`, `0.4.1-BETA`, `3.0.0-alpha-1`, `1.2.0+UMM0.33.3`.

use std::cmp::Ordering;

#[derive(Debug, PartialEq, Eq)]
enum Part {
    Num(u64),
    Text(String),
}

fn parts(v: &str) -> (Vec<Part>, bool) {
    // Build metadata (`+…`) never orders versions; a pre-release tag (`-beta`, `_alpha`) sorts before the release.
    let v = v.trim().trim_start_matches(['v', 'V']);
    let v = v.split('+').next().unwrap_or("");
    let mut out = Vec::new();
    let mut pre = false;
    let mut cur = String::new();
    let mut num = None::<bool>;
    let flush = |cur: &mut String, num: &mut Option<bool>, out: &mut Vec<Part>| {
        if !cur.is_empty() {
            out.push(if *num == Some(true) { Part::Num(cur.parse().unwrap_or(u64::MAX)) } else { Part::Text(cur.to_lowercase()) });
            cur.clear();
        }
        *num = None;
    };
    for c in v.chars() {
        if c == '.' || c == '-' || c == '_' {
            if (c == '-' || c == '_') && !pre {
                flush(&mut cur, &mut num, &mut out);
                pre = true;
                out.push(Part::Text(String::new()));
                continue;
            }
            flush(&mut cur, &mut num, &mut out);
            continue;
        }
        let d = c.is_ascii_digit();
        if num.is_some_and(|n| n != d) {
            flush(&mut cur, &mut num, &mut out);
        }
        num = Some(d);
        cur.push(c);
    }
    flush(&mut cur, &mut num, &mut out);
    // A letter glued to the release (`1.0b2`) is a pre-release too.
    if !pre && out.iter().any(|p| matches!(p, Part::Text(_))) {
        let i = out.iter().position(|p| matches!(p, Part::Text(_))).unwrap();
        out.insert(i, Part::Text(String::new()));
        pre = true;
    }
    (out, pre)
}

/// Orders two versions. Missing parts count as zero (`1.2` == `1.2.0`); a pre-release is older than its release.
pub fn compare(a: &str, b: &str) -> Ordering {
    let (pa, _) = parts(a);
    let (pb, _) = parts(b);
    let n = pa.len().max(pb.len());
    for i in 0..n {
        let x = pa.get(i);
        let y = pb.get(i);
        let o = match (x, y) {
            (Some(Part::Num(x)), Some(Part::Num(y))) => x.cmp(y),
            (Some(Part::Num(x)), None) => x.cmp(&0),
            (None, Some(Part::Num(y))) => 0.cmp(y),
            // The empty marker starts a pre-release: it sorts before anything, and a release (None) after it.
            (Some(Part::Text(x)), Some(Part::Text(y))) => x.cmp(y),
            (Some(Part::Text(_)), None) => Ordering::Less,
            (None, Some(Part::Text(_))) => Ordering::Greater,
            (Some(Part::Num(_)), Some(Part::Text(_))) => Ordering::Greater,
            (Some(Part::Text(_)), Some(Part::Num(_))) => Ordering::Less,
            (None, None) => Ordering::Equal,
        };
        if o != Ordering::Equal {
            return o;
        }
    }
    Ordering::Equal
}

pub fn is_newer(candidate: &str, installed: &str) -> bool {
    compare(candidate, installed) == Ordering::Greater
}

/// Whether a game version satisfies a mod's range: `3.4.0`, `2.9.8+`, `3.1.0-3.4.0`, `3.3.1-3.4.x`, or empty (any).
pub fn in_range(range: &str, game: &str) -> bool {
    let range = range.trim();
    if range.is_empty() || game.trim().is_empty() {
        return true;
    }
    if let Some(min) = range.strip_suffix('+') {
        return compare(game, min) != Ordering::Less;
    }
    // A range is two dotted versions around a dash; a single version may itself contain a dash (`3.0.0-alpha`).
    if let Some((lo, hi)) = range.split_once('-')
        && lo.contains('.')
        && hi.chars().next().is_some_and(|c| c.is_ascii_digit())
    {
        return compare(game, lo) != Ordering::Less && le_wild(game, hi);
    }
    le_wild(game, range) && le_wild(range.trim_end_matches(".x"), game)
}

// `game <= bound`, where `x` in the bound matches any number.
fn le_wild(game: &str, bound: &str) -> bool {
    if bound.ends_with(".x") || bound.ends_with(".*") {
        let prefix = &bound[..bound.len() - 2];
        let g: Vec<&str> = game.split('.').collect();
        let p: Vec<&str> = prefix.split('.').collect();
        let gp = g[..p.len().min(g.len())].join(".");
        return compare(&gp, prefix) != Ordering::Greater;
    }
    compare(game, bound) != Ordering::Greater
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn orders_mod_versions() {
        assert_eq!(compare("1.2", "1.2.0"), Ordering::Equal);
        assert!(is_newer("1.10.0", "1.9.9"));
        assert!(is_newer("1.0.0", "1.0.0-beta"));
        assert!(is_newer("2.1.0", "2.1.0_beta3"));
        assert!(is_newer("2.1.0_beta3", "2.1.0_beta2"));
        assert!(is_newer("0.4.1", "0.4.1-BETA"));
        assert!(is_newer("3.0.0-alpha-2", "3.0.0-alpha-1"));
        assert_eq!(compare("1.2.0+UMM0.33.3", "1.2.0"), Ordering::Equal);
        assert_eq!(compare("v1.3.0", "1.3.0"), Ordering::Equal);
        assert!(is_newer("1.0", "1.0b2"));
    }

    #[test]
    fn matches_game_version_ranges() {
        assert!(in_range("", "3.4.0"));
        assert!(in_range("3.4.0", "3.4.0"));
        assert!(!in_range("3.3.1", "3.4.0"));
        assert!(in_range("2.9.8+", "3.4.0"));
        assert!(!in_range("2.9.8+", "2.9.5"));
        assert!(in_range("3.1.0-3.4.0", "3.2.0"));
        assert!(!in_range("2.9.5-2.9.8", "3.4.0"));
        assert!(in_range("3.3.1-3.4.x", "3.4.7"));
        assert!(!in_range("3.3.1-3.4.x", "3.5.0"));
    }
}
