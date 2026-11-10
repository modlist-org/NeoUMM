//! Mod sources, defined as data: a format and an address. Two formats exist, the modlist.org API and the TUF API;
//! another site that speaks one of them is added by its address alone. Providers only describe mods and where to
//! download them, they never run code.
//!
//! Every request goes over HTTPS (redirects included). Index responses are cached for ten minutes and the stale
//! copy is used when the site can't be reached.

use crate::version;
use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::io::Read;
use std::time::Duration;

/// The built-in format: the modlist.org API. Every other format is a [`JsonApi`] mapping a module ships.
pub const MODLIST: &str = "modlist";

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ProviderConfig {
    pub id: String,
    pub name: String,
    /// `modlist`, or a format a module defines (`tuf`).
    pub format: String,
    pub url: String,
    /// Mods from an unverified provider are marked "검증되지 않은 출처" / "Unverified source".
    #[serde(default)]
    pub verified: bool,
    #[serde(default = "yes")]
    pub enabled: bool,
    /// The mapping for a module format, filled in from the module when the provider is loaded.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub api: Option<JsonApi>,
    /// The module this provider comes from (empty for one the user added).
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub module: String,
}

/// A mod index described as data: where the list is, how it pages, and which field holds what. Paths are dotted
/// (`mod.downloadUrl`). URLs take `{base}`, `{offset}`, `{limit}` and `{page}`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct JsonApi {
    pub list: String,
    /// The array of mods in a list response.
    pub items: String,
    /// `offset`, `page` or `none`.
    #[serde(default = "offset")]
    pub paging: String,
    #[serde(default = "hundred")]
    pub page_size: u64,
    /// A boolean saying there is another page; without it, paging stops at a short page.
    #[serde(default)]
    pub has_more: Option<String>,
    /// The number of mods the whole list holds, so the pages can be numbered.
    #[serde(default)]
    pub total: Option<String>,
    pub fields: Fields,
}

#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
pub struct Fields {
    pub slug: String,
    pub name: String,
    pub version: String,
    pub download_url: String,
    #[serde(default)]
    pub summary: Option<String>,
    #[serde(default)]
    pub author: Option<String>,
    #[serde(default)]
    pub downloads: Option<String>,
    #[serde(default)]
    pub page_url: Option<String>,
    /// The last game version the mod works on.
    #[serde(default)]
    pub deprecated_after: Option<String>,
    #[serde(default)]
    pub sha256: Option<String>,
    #[serde(default)]
    pub deps: Option<String>,
}

fn offset() -> String {
    "offset".into()
}

fn hundred() -> u64 {
    100
}

fn yes() -> bool {
    true
}

#[derive(Debug, Clone, Serialize)]
pub struct RemoteMod {
    pub provider: String,
    pub slug: String,
    pub name: String,
    pub version: String,
    pub summary: String,
    pub author: String,
    pub downloads: u64,
    pub deps: Vec<String>,
    pub loaders: Vec<String>,
    pub game_versions: Vec<String>,
    pub page_url: String,
    pub verified: bool,
    pub beta_version: Option<String>,
    /// TUF: the last game version the mod works on.
    pub deprecated_after: Option<String>,
    /// Set by a mapped format: the file to download.
    #[serde(skip)]
    pub download_url: String,
    #[serde(skip)]
    pub sha256: Option<String>,
}

impl RemoteMod {
    pub fn compatible(&self, game: &str) -> bool {
        let ranges_ok = self.game_versions.is_empty() || self.game_versions.iter().any(|r| version::in_range(r, game));
        let not_deprecated = self.deprecated_after.as_deref().is_none_or(|d| !version::is_newer(game, d));
        ranges_ok && not_deprecated
    }
}

pub struct Want<'a> {
    /// `windows`, `linux` or `macos`.
    pub os: &'a str,
    pub game_version: &'a str,
    pub beta: bool,
}

#[derive(Debug, Clone)]
pub struct Download {
    pub url: String,
    pub version: String,
    pub sha256: Option<String>,
    pub deps: Vec<String>,
    pub beta: bool,
}

const UA: &str = concat!("neoumm-installer/", env!("CARGO_PKG_VERSION"), " (+https://github.com/modlist-org/NeoUMM)");
const CACHE_TTL: Duration = Duration::from_secs(600);
const MAX_DOWNLOAD: u64 = 1 << 30;

fn agent() -> ureq::Agent {
    ureq::AgentBuilder::new().redirects(0).timeout_connect(Duration::from_secs(15)).timeout_read(Duration::from_secs(60)).user_agent(UA).build()
}

/// GETs a URL, following redirects only to HTTPS. Returns the body and the final URL.
pub fn fetch(url: &str) -> Result<(Vec<u8>, String)> {
    let mut url = url.to_string();
    for _ in 0..10 {
        if !url.starts_with("https://") {
            bail!("refusing a non-HTTPS address: {url}");
        }
        let resp = match agent().get(&url).call() {
            Ok(r) => r,
            Err(ureq::Error::Status(code, _)) => bail!("{url}: HTTP {code}"),
            Err(e) => return Err(anyhow!("{url}: {e}")),
        };
        if (300..400).contains(&resp.status()) {
            let loc = resp.header("location").ok_or_else(|| anyhow!("{url}: redirect without a location"))?;
            url = if loc.starts_with('/') {
                let origin: String = url.splitn(4, '/').take(3).collect::<Vec<_>>().join("/");
                format!("{origin}{loc}")
            } else {
                loc.to_string()
            };
            continue;
        }
        let mut body = Vec::new();
        resp.into_reader().take(MAX_DOWNLOAD).read_to_end(&mut body)?;
        return Ok((body, url));
    }
    bail!("too many redirects")
}

fn cache_path(url: &str) -> Option<std::path::PathBuf> {
    Some(dirs::cache_dir()?.join("neoumm-installer/http").join(format!("{}.json", &crate::hash::sha256_bytes(url.as_bytes())[..24])))
}

/// A JSON index response, from the cache when it is fresh, and from a stale cache when the site is down.
pub fn get_json(url: &str) -> Result<Value> {
    let cache = cache_path(url);
    if let Some(c) = &cache
        && let Ok(meta) = std::fs::metadata(c)
        && meta.modified().ok().and_then(|m| m.elapsed().ok()).is_some_and(|age| age < CACHE_TTL)
        && let Ok(v) = crate::fsx::read_json(c)
    {
        return Ok(v);
    }
    match fetch(url).and_then(|(b, _)| serde_json::from_slice::<Value>(&b).context("parse index")) {
        Ok(v) => {
            if let Some(c) = &cache {
                let _ = crate::fsx::write_json(c, &v);
            }
            Ok(v)
        }
        Err(e) => cache.and_then(|c| crate::fsx::read_json(&c).ok()).ok_or(e),
    }
}

fn s(v: &Value, k: &str) -> String {
    v.get(k).and_then(Value::as_str).unwrap_or_default().to_string()
}

fn base(cfg: &ProviderConfig) -> &str {
    cfg.url.trim_end_matches('/')
}

/// One page of a provider's list.
#[derive(Debug, Clone, Default)]
pub struct Page {
    pub mods: Vec<RemoteMod>,
    /// Whether there is a next page.
    pub more: bool,
    /// How many pages there are, when the provider says.
    pub pages: Option<u64>,
}

/// Mods a page of modlist.org's list holds.
pub const PAGE_SIZE: u64 = 30;

/// Page `page` (from 1) of the mods a provider lists for a game, matching `query` (name, slug or summary): one
/// request. modlist.org searches on its side; a mapped API does when its list URL has `{query}`, else the page is
/// filtered here.
pub fn list_page(cfg: &ProviderConfig, game: &str, query: &str, page: u64) -> Result<Page> {
    let q = query.trim();
    let mut p = match &cfg.api {
        _ if cfg.format == MODLIST => {
            let mut url = format!("{}/api/mods?game={game}&limit={PAGE_SIZE}&page={page}&sortBy=downloads_desc", base(cfg));
            if !q.is_empty() {
                url.push_str(&format!("&search={}", urlenc(q)));
            }
            let v = get_json(&url)?;
            let mods = v["mods"].as_array().into_iter().flatten().map(|m| modlist_mod(cfg, m, &m["latestVersion"], None)).collect();
            let pages = v["pagination"]["totalPages"].as_u64();
            return Ok(Page { mods, more: page < pages.unwrap_or(1), pages });
        }
        Some(api) => mapped_page(cfg, api, q, page)?,
        None => bail!("{}: format {} needs a module that isn't installed", cfg.name, cfg.format),
    };
    if !q.is_empty() && !cfg.api.as_ref().is_some_and(|a| a.list.contains("{query}")) {
        let q = q.to_lowercase();
        p.mods.retain(|m| m.name.to_lowercase().contains(&q) || m.slug.contains(&q) || m.summary.to_lowercase().contains(&q));
    }
    Ok(p)
}

/// Every mod a provider lists for a game that matches `query`: every page.
pub fn list(cfg: &ProviderConfig, game: &str, query: &str) -> Result<Vec<RemoteMod>> {
    let mut out = Vec::new();
    for page in 1..=200 {
        let p = list_page(cfg, game, query, page)?;
        out.extend(p.mods);
        if !p.more {
            break;
        }
    }
    Ok(out)
}

fn modlist_mod(cfg: &ProviderConfig, m: &Value, latest: &Value, beta: Option<&Value>) -> RemoteMod {
    let files = latest["files"].as_array().cloned().unwrap_or_default();
    let mut loaders: Vec<String> = files.iter().filter_map(|f| f["loader"].as_str().map(str::to_string)).collect();
    loaders.dedup();
    let mut game_versions: Vec<String> = files.iter().filter_map(|f| f["gameVersion"].as_str().map(str::to_string)).collect();
    if let Some(g) = latest["gameVersion"].as_str()
        && files.iter().all(|f| f["gameVersion"].is_null())
    {
        game_versions.push(g.to_string());
    }
    let author = &m["authorId"];
    RemoteMod {
        provider: cfg.id.clone(),
        slug: s(m, "slug"),
        name: s(m, "name"),
        version: s(latest, "version"),
        summary: s(m, "summary"),
        author: author["globalName"].as_str().or(author["username"].as_str()).unwrap_or_default().to_string(),
        downloads: m["downloads"].as_u64().unwrap_or(0),
        deps: m["dependencies"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|d| d.as_str().or(d["slug"].as_str()).map(str::to_string))
            .collect(),
        loaders,
        game_versions,
        page_url: format!("{}/mods/{}", base(cfg), s(m, "slug")),
        verified: cfg.verified,
        beta_version: beta.map(|b| s(b, "version")).filter(|v| !v.is_empty()),
        deprecated_after: None,
        download_url: String::new(),
        sha256: None,
    }
}

fn at<'a>(v: &'a Value, path: &str) -> &'a Value {
    path.split('.').filter(|p| !p.is_empty()).fold(v, |v, k| match v {
        Value::Array(a) => k.parse::<usize>().ok().and_then(|i| a.get(i)).unwrap_or(&Value::Null),
        _ => v.get(k).unwrap_or(&Value::Null),
    })
}

fn text(v: &Value, path: &Option<String>) -> Option<String> {
    let x = at(v, path.as_deref()?);
    match x {
        Value::String(s) => Some(s.clone()),
        Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

fn mapped_list(cfg: &ProviderConfig, api: &JsonApi) -> Result<Vec<RemoteMod>> {
    let mut out = Vec::new();
    for page in 1..=200 {
        let p = mapped_page(cfg, api, "", page)?;
        out.extend(p.mods);
        if !p.more {
            break;
        }
    }
    Ok(out)
}

fn mapped_page(cfg: &ProviderConfig, api: &JsonApi, query: &str, page: u64) -> Result<Page> {
    let f = &api.fields;
    let mut out = Vec::new();
    let n = page - 1;
    let url = api
        .list
        .replace("{base}", base(cfg))
        .replace("{offset}", &(n * api.page_size).to_string())
        .replace("{page}", &page.to_string())
        .replace("{limit}", &api.page_size.to_string())
        .replace("{query}", &urlenc(query));
    let v = get_json(&url)?;
    let items = at(&v, &api.items).as_array().cloned().unwrap_or_default();
    for m in &items {
        let summary = text(m, &f.summary).unwrap_or_default();
        // A markdown description: its first line of prose.
        let summary = summary
            .lines()
            .map(str::trim)
            .find(|l| !l.is_empty() && !l.starts_with(['#', '!', '<', '[']))
            .unwrap_or_default()
            .chars()
            .take(160)
            .collect();
        out.push(RemoteMod {
            provider: cfg.id.clone(),
            slug: text(m, &Some(f.slug.clone())).unwrap_or_default(),
            name: text(m, &Some(f.name.clone())).unwrap_or_default(),
            version: text(m, &Some(f.version.clone())).unwrap_or_default(),
            summary,
            author: text(m, &f.author).unwrap_or_default(),
            downloads: text(m, &f.downloads).and_then(|d| d.parse().ok()).unwrap_or(0),
            deps: f.deps.as_deref().map(|p| at(m, p)).and_then(Value::as_array).into_iter().flatten().filter_map(|d| d.as_str().map(str::to_string)).collect(),
            loaders: Vec::new(),
            game_versions: Vec::new(),
            page_url: text(m, &f.page_url).unwrap_or_default(),
            verified: cfg.verified,
            beta_version: None,
            deprecated_after: text(m, &f.deprecated_after),
            download_url: text(m, &Some(f.download_url.clone())).unwrap_or_default(),
            sha256: text(m, &f.sha256),
        });
    }
    let more = match &api.has_more {
        Some(p) => at(&v, p).as_bool().unwrap_or(false),
        None => items.len() as u64 >= api.page_size,
    };
    let pages = if api.paging == "none" { Some(1) } else { api.total.as_ref().and_then(|p| at(&v, p).as_u64()).map(|n| n.div_ceil(api.page_size.max(1)).max(1)) };
    Ok(Page { mods: out, more: api.paging != "none" && more && !items.is_empty(), pages })
}

/// The mod and the file to download for this game.
pub fn resolve(cfg: &ProviderConfig, slug: &str, want: &Want) -> Result<(RemoteMod, Download)> {
    match &cfg.api {
        _ if cfg.format == MODLIST => {
            let v = get_json(&format!("{}/api/mods/{slug}", base(cfg)))?;
            // The beta channel only when it is ahead: a beta older than the release is not an update.
            let version_of = |k: &str| v[k]["version"].as_str().unwrap_or_default().to_string();
            let beta = want.beta && v["latestBetaVersion"].is_object() && (!v["latestVersion"].is_object() || version::is_newer(&version_of("latestBetaVersion"), &version_of("latestVersion")));
            let ver = if beta { &v["latestBetaVersion"] } else { &v["latestVersion"] };
            if !ver.is_object() {
                bail!("{slug}: no approved version on {}", cfg.name);
            }
            let m = modlist_mod(cfg, &v["mod"], ver, v["latestBetaVersion"].as_object().map(|_| &v["latestBetaVersion"]));
            let files = ver["files"].as_array().cloned().unwrap_or_default();
            let mut url = format!("{}/api/mods/{slug}/download?version={}", base(cfg), urlenc(&m.version));
            if beta {
                url.push_str("&beta=true");
            }
            if !files.is_empty() {
                let i = pick_file(&files, want).ok_or_else(|| {
                    anyhow!("{slug} {} has no file for {} / game {}", m.version, want.os, want.game_version)
                })?;
                url.push_str(&format!("&file={i}"));
            }
            let d = Download { url, version: m.version.clone(), sha256: ver["sha256"].as_str().map(str::to_string), deps: m.deps.clone(), beta };
            Ok((m, d))
        }
        Some(api) => {
            let m = mapped_list(cfg, api)?.into_iter().find(|m| m.slug.eq_ignore_ascii_case(slug)).ok_or_else(|| anyhow!("{slug} is not on {}", cfg.name))?;
            if m.download_url.is_empty() {
                bail!("{slug} has no download on {}", cfg.name);
            }
            let d = Download { url: m.download_url.clone(), version: m.version.clone(), sha256: m.sha256.clone(), deps: m.deps.clone(), beta: false };
            Ok((m, d))
        }
        None => bail!("{}: format {} needs a module that isn't installed", cfg.name, cfg.format),
    }
}

/// Which file of a modlist.org version suits this game: right OS, right game version, then the loader NeoUMM runs
/// most directly (UMM, then MelonLoader, then generic, then BepInEx).
pub fn pick_file(files: &[Value], want: &Want) -> Option<u64> {
    let rank = |f: &Value| -> Option<(u8, u8)> {
        let os_ok = f["platform"].as_str().is_none_or(|p| p == want.os);
        let gv_ok = f["gameVersion"].as_str().is_none_or(|g| version::in_range(g, want.game_version));
        if !os_ok || !gv_ok {
            return None;
        }
        let loader = match f["loader"].as_str() {
            Some("umm") => 0,
            Some("melonloader") => 1,
            None => 2,
            _ => 3,
        };
        Some((loader, u8::from(f["platform"].is_null())))
    };
    files.iter().filter_map(|f| Some((rank(f)?, f["index"].as_u64()?))).min().map(|(_, i)| i)
}

fn urlenc(s: &str) -> String {
    s.bytes()
        .map(|b| if b.is_ascii_alphanumeric() || b"-_.~".contains(&b) { (b as char).to_string() } else { format!("%{b:02X}") })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn picks_the_file_for_this_game() {
        let want = Want { os: "linux", game_version: "3.4.0", beta: false };
        let files = [
            json!({"index": 0, "loader": "melonloader"}),
            json!({"index": 1, "loader": "umm"}),
        ];
        assert_eq!(pick_file(&files, &want), Some(1));
        let files = [
            json!({"index": 0, "platform": "windows"}),
            json!({"index": 1, "platform": "macos"}),
            json!({"index": 2, "platform": "linux"}),
        ];
        assert_eq!(pick_file(&files, &want), Some(2));
        let files = [json!({"index": 0, "gameVersion": "2.9.5-2.9.8"}), json!({"index": 1, "gameVersion": "3.1.0-3.4.0"})];
        assert_eq!(pick_file(&files, &want), Some(1));
        assert_eq!(pick_file(&[json!({"index": 0, "gameVersion": "2.8.1"})], &want), None);
    }

    #[test]
    fn refuses_plain_http() {
        assert!(fetch("http://example.com/x.zip").unwrap_err().to_string().contains("non-HTTPS"));
    }
}
