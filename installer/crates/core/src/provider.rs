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
    pub logo: Option<String>,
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
    pub description: String,
    pub logo: String,
    pub author: String,
    pub downloads: u64,
    pub deps: Vec<String>,
    pub loaders: Vec<String>,
    pub game_versions: Vec<String>,
    pub page_url: String,
    /// The branches it has, in the provider's order; empty on a provider without branches.
    pub branches: Vec<Branch>,
    /// TUF: the last game version the mod works on.
    pub deprecated_after: Option<String>,
    /// Set by a mapped format: the file to download.
    #[serde(skip)]
    pub download_url: String,
    #[serde(skip)]
    pub sha256: Option<String>,
}

impl RemoteMod {
    pub fn has_update(&self, branch: Option<&Branch>, installed: &str) -> bool {
        // Synced releases can switch numbering schemes even on the default branch.
        match branch {
            Some(b) if b.synced || !b.default => !b.version.is_empty() && !b.version.eq_ignore_ascii_case(installed),
            _ => version::is_newer(&self.version, installed),
        }
    }

    pub fn compatible(&self, game: &str) -> bool {
        let ranges_ok = self.game_versions.is_empty() || self.game_versions.iter().any(|r| version::in_range(r, game));
        let not_deprecated = self.deprecated_after.as_deref().is_none_or(|d| !version::is_newer(game, d));
        ranges_ok && not_deprecated
    }
}

/// A named line of versions of one mod (`main`, `beta`, `indev`). Branches number their versions their own way, so
/// versions of two branches are never ordered against each other.
#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct Branch {
    pub name: String,
    /// Its newest approved version, including releases from synced branches.
    pub version: String,
    pub default: bool,
    pub synced: bool,
    /// The one the provider marks as its beta.
    pub beta: bool,
}

/// Which branch to install.
#[derive(Debug, Clone, PartialEq, Default)]
pub enum Pick {
    /// The provider's default branch, whichever that is now.
    #[default]
    Default,
    /// The branch the provider marks as beta, else the default: the old beta switch.
    Beta,
    /// By name (or the provider's id for it).
    Named(String),
}

pub struct Want<'a> {
    /// `windows`, `linux` or `macos`.
    pub os: &'a str,
    pub game_version: &'a str,
    pub branch: &'a Pick,
}

#[derive(Debug, Clone)]
pub struct Download {
    pub url: String,
    pub version: String,
    pub sha256: Option<String>,
    pub deps: Vec<String>,
    /// The branch it is from, by name; empty for the default one.
    pub branch: String,
    /// From the beta the provider marks, on a provider that doesn't name its branches.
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
    fetch_limited(&agent(), url, MAX_DOWNLOAD)
}

fn fetch_limited(client: &ureq::Agent, url: &str, limit: u64) -> Result<(Vec<u8>, String)> {
    let mut url = url.to_string();
    for _ in 0..10 {
        if !url.starts_with("https://") {
            bail!("refusing a non-HTTPS address: {url}");
        }
        let resp = match client.get(&url).call() {
            Ok(r) => r,
            Err(ureq::Error::Status(code, _)) => bail!("{url}: HTTP {code}"),
            Err(e) => return Err(anyhow!("{url}: {e}")),
        };
        if (300..400).contains(&resp.status()) {
            let loc = resp.header("location").ok_or_else(|| anyhow!("{url}: redirect without a location"))?;
            url = resolve_redirect(&url, loc);
            continue;
        }
        let mut body = Vec::new();
        resp.into_reader().take(limit + 1).read_to_end(&mut body)?;
        if body.len() as u64 > limit {
            bail!("{url}: download exceeds {limit} bytes");
        }
        return Ok((body, url));
    }
    bail!("too many redirects")
}

fn logo_url(cfg: &ProviderConfig, logo: &str) -> String {
    let url = resolve_redirect(base(cfg), logo);
    if url.starts_with("https://") { url } else { String::new() }
}

fn rounded_logo(image: image::DynamicImage) -> image::RgbaImage {
    let side = image.width().min(image.height());
    let square = image.crop_imm((image.width() - side) / 2, (image.height() - side) / 2, side, side);
    let mut logo = square.thumbnail(96, 96).into_rgba8();
    // Antialias the 8 pt corners of the 40 pt logo, preserving transparent artwork.
    let radius = 19.2;
    for (x, y, pixel) in logo.enumerate_pixels_mut() {
        let dx = (radius - x.min(95 - x) as f32 - 0.5).max(0.0);
        let dy = (radius - y.min(95 - y) as f32 - 0.5).max(0.0);
        let coverage = (radius + 0.5 - dx.hypot(dy)).clamp(0.0, 1.0);
        pixel[3] = (pixel[3] as f32 * coverage).round() as u8;
    }
    logo
}

/// Share HTTPS connections and return each thumbnail as soon as it is ready.
pub fn load_logos(urls: &[String], ready: impl Fn(usize, &std::path::Path) + Sync) {
    use std::sync::atomic::{AtomicUsize, Ordering};
    let client = ureq::AgentBuilder::new().redirects(0).timeout(Duration::from_secs(10)).user_agent(UA).build();
    let next = AtomicUsize::new(0);
    std::thread::scope(|scope| {
        for _ in 0..urls.len().min(6) {
            scope.spawn(|| loop {
                let i = next.fetch_add(1, Ordering::Relaxed);
                let Some(url) = urls.get(i) else { break };
                if let Ok(path) = logo_path(&client, url) {
                    ready(i, &path);
                }
            });
        }
    });
}

fn logo_path(client: &ureq::Agent, url: &str) -> Result<std::path::PathBuf> {
    let path = cache_path(url).ok_or_else(|| anyhow!("no cache directory"))?.with_extension("rounded.png");
    if !path.is_file() {
        let (bytes, _) = fetch_limited(client, url, 4 << 20)?;
        let mut reader = image::ImageReader::new(std::io::Cursor::new(bytes)).with_guessed_format()?;
        let mut limits = image::Limits::default();
        limits.max_image_width = Some(4096);
        limits.max_image_height = Some(4096);
        limits.max_alloc = Some(96 << 20);
        reader.limits(limits);
        let mut png = std::io::Cursor::new(Vec::new());
        rounded_logo(reader.decode()?).write_to(&mut png, image::ImageFormat::Png)?;
        crate::fsx::atomic_write_nosync(&path, png.get_ref())?;
    }
    Ok(path)
}

pub fn logo_pixels(path: &std::path::Path) -> Result<(u32, u32, Vec<u8>)> {
    let img = image::open(path)?.into_rgba8();
    Ok((img.width(), img.height(), img.into_raw()))
}

fn resolve_redirect(current: &str, loc: &str) -> String {
    if loc.starts_with("//") {
        format!("https:{loc}")
    } else if loc.starts_with('/') {
        let origin: String = current.splitn(4, '/').take(3).collect::<Vec<_>>().join("/");
        format!("{origin}{loc}")
    } else {
        loc.to_string()
    }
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
/// filtered here. modlist.org's list includes its mods for every game, and has only those for a game it doesn't list.
pub fn list_page(cfg: &ProviderConfig, game: &str, query: &str, page: u64) -> Result<Page> {
    let page = page.max(1);
    let q = query.trim();
    let mut p = match &cfg.api {
        _ if cfg.format == MODLIST => {
            let mut url = format!("{}/api/mods?game={}&limit={PAGE_SIZE}&page={page}&sortBy=downloads_desc", base(cfg), urlenc(game));
            if !q.is_empty() {
                url.push_str(&format!("&search={}", urlenc(q)));
            }
            let v = get_json(&url)?;
            let mods = v["mods"].as_array().into_iter().flatten().map(|m| modlist_mod(cfg, m, &m["latestVersion"])).collect();
            let pages = v["pagination"]["totalPages"].as_u64();
            return Ok(Page { mods, more: page < pages.unwrap_or(1), pages });
        }
        Some(api) => mapped_page(cfg, api, q, page)?,
        None => bail!("{}: format {} needs a module that isn't installed", cfg.name, cfg.format),
    };
    if !q.is_empty() && !cfg.api.as_ref().is_some_and(|a| a.list.contains("{query}")) {
        let q = q.to_lowercase();
        p.mods.retain(|m| m.name.to_lowercase().contains(&q) || m.slug.to_lowercase().contains(&q) || m.summary.to_lowercase().contains(&q));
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

// Details already resolve syncs. Lists instead give all releases, newest first by publication date.
fn branch_version<'a>(m: &'a Value, branch: &'a Value) -> &'a Value {
    let mut ids = Vec::new();
    let mut b = branch;
    loop {
        if b["latestVersion"].is_object() {
            return &b["latestVersion"];
        }
        let Some(id) = b["_id"].as_str() else { break };
        if ids.contains(&id) {
            break;
        }
        ids.push(id);
        let Some(next) = b["syncedBranchId"].as_str() else { break };
        let Some(upstream) = m["branches"].as_array().and_then(|bs| bs.iter().find(|b| b["_id"] == next)) else { break };
        b = upstream;
    }
    m["versions"].as_array().into_iter().flatten()
        .find(|v| v["isApproved"] == true && v["branchId"].as_str().is_some_and(|id| ids.contains(&id)))
        .unwrap_or(&Value::Null)
}

fn modlist_text(m: &Value, lang: &str, field: &str) -> String {
    let locale = match lang { "ko" => "ko-KR", "en" => "en-US", other => other };
    let translations = &m["translations"];
    [locale, lang].iter().find_map(|&id| translations[id][field].as_str().filter(|v| !v.trim().is_empty()))
        .map(str::to_owned).unwrap_or_else(|| s(m, field))
}

fn modlist_mod(cfg: &ProviderConfig, m: &Value, latest: &Value) -> RemoteMod {
    let lang = crate::i18n::language();
    let mut branches: Vec<&Value> = m["branches"].as_array().into_iter().flatten().collect();
    branches.sort_by_key(|b| b["position"].as_u64().unwrap_or(u64::MAX));
    let files = latest["files"].as_array().cloned().unwrap_or_default();
    let mut loaders: Vec<String> = files.iter().filter_map(|f| f["loader"].as_str().map(str::to_string)).collect();
    loaders.dedup();
    let mut game_versions: Vec<String> = files.iter().filter_map(|f| f["gameVersion"].as_str().map(str::to_string)).collect();
    if let Some(g) = latest["gameVersion"].as_str()
        && files.iter().all(|f| f["gameVersion"].is_null())
    {
        game_versions.push(g.to_string());
    }
    // Who is behind the mod, as modlist.org's own cards put it: the organization, then the collaborators who aren't
    // its members, or without an organization the author and the collaborators; past three, the rest are a count.
    let person = |u: &Value| u["globalName"].as_str().or(u["username"].as_str()).map(str::to_string);
    let org = &m["organization"];
    let member = |u: &&Value| org["memberIds"].as_array().is_some_and(|ids| ids.contains(&u["_id"]));
    let mut authors: Vec<String> = org["name"].as_str().map(str::to_string).into_iter().collect();
    if authors.is_empty() {
        authors.extend(person(&m["authorId"]));
    }
    authors.extend(m["collaboratorIds"].as_array().into_iter().flatten().filter(|u| !member(u)).filter_map(person));
    let author = if authors.len() > 3 { format!("{} +{}", authors[..3].join(", "), authors.len() - 3) } else { authors.join(", ") };
    RemoteMod {
        provider: cfg.id.clone(),
        slug: s(m, "slug"),
        name: s(m, "name"),
        version: s(latest, "version"),
        summary: modlist_text(m, lang, "summary"),
        description: modlist_text(m, lang, "description"),
        logo: logo_url(cfg, &s(m, "logo")),
        author,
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
        branches: branches
            .into_iter()
            .map(|b| Branch {
                name: s(b, "name"),
                version: s(branch_version(m, b), "version"),
                default: b["isDefault"] == true,
                synced: b["syncedBranchId"].is_string(),
                beta: b["isBeta"] == true,
            })
            .filter(|b| !b.name.is_empty())
            .collect(),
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

fn mapped_page(cfg: &ProviderConfig, api: &JsonApi, query: &str, page: u64) -> Result<Page> {
    let page = page.max(1);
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
        let description = text(m, &f.summary).unwrap_or_default();
        // A markdown description: its first line of prose.
        let summary = description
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
            description,
            logo: logo_url(cfg, &text(m, &f.logo).unwrap_or_default()),
            author: text(m, &f.author).unwrap_or_default(),
            downloads: text(m, &f.downloads).and_then(|d| d.parse().ok()).unwrap_or(0),
            deps: f.deps.as_deref().map(|p| at(m, p)).and_then(Value::as_array).into_iter().flatten().filter_map(|d| d.as_str().map(str::to_string)).collect(),
            loaders: Vec::new(),
            game_versions: Vec::new(),
            page_url: text(m, &f.page_url).unwrap_or_default(),
            branches: Vec::new(),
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
            modlist_download(cfg, slug, &get_json(&format!("{}/api/mods/{}", base(cfg), urlenc(slug)))?, want)
        }
        Some(_) => {
            // A mapped list URL doesn't name the game.
            let m = list(cfg, "", "")?.into_iter().find(|m| m.slug.eq_ignore_ascii_case(slug)).ok_or_else(|| anyhow!("{slug} is not on {}", cfg.name))?;
            if m.download_url.is_empty() {
                bail!("{slug} has no download on {}", cfg.name);
            }
            let d = Download { url: m.download_url.clone(), version: m.version.clone(), sha256: m.sha256.clone(), deps: m.deps.clone(), branch: String::new(), beta: false };
            Ok((m, d))
        }
        None => bail!("{}: format {} needs a module that isn't installed", cfg.name, cfg.format),
    }
}

/// [`resolve`] for modlist.org, from the mod's own response (`/api/mods/<slug>`).
fn modlist_download(cfg: &ProviderConfig, slug: &str, v: &Value, want: &Want) -> Result<(RemoteMod, Download)> {
    let all = v["mod"]["branches"].as_array().map(Vec::as_slice).unwrap_or_default();
    // Keep following the chosen branch even when its latest release came from another branch.
    let (ver, branch, beta) = match want.branch {
        Pick::Named(n) => {
            let b = all.iter().find(|b| b["name"].as_str().is_some_and(|x| x.eq_ignore_ascii_case(n)) || b["_id"].as_str() == Some(n)).ok_or_else(|| {
                anyhow!("{slug} has no branch {n} on {} (it has: {})", cfg.name, all.iter().filter_map(|b| b["name"].as_str()).collect::<Vec<_>>().join(", "))
            })?;
            (branch_version(&v["mod"], b), Some(b), false)
        }
        // latestBetaVersion is null when the beta and default share a release.
        Pick::Beta => {
            let marked = all.iter().find(|b| b["isBeta"] == true);
            let latest = &v["latestBetaVersion"];
            if let Some(b) = marked && b["syncedBranchId"].is_string() {
                (branch_version(&v["mod"], b), Some(b), false)
            } else if latest.is_object() {
                let id = &latest["branchId"];
                let b = marked.or_else(|| all.iter().find(|b| id.is_string() && b["_id"] == *id));
                (latest, b, b.is_none())
            } else {
                (&v["latestVersion"], None, false)
            }
        }
        Pick::Default => (&v["latestVersion"], None, false),
    };
    if !ver.is_object() {
        bail!("{slug}: no approved version on {}{}", cfg.name, branch.map(|b| format!(" in branch {}", s(b, "name"))).unwrap_or_default());
    }
    let m = modlist_mod(cfg, &v["mod"], ver);
    let files = ver["files"].as_array().cloned().unwrap_or_default();
    // An exact branch match wins over synced releases with the same number on the download endpoint.
    let mut url = format!("{}/api/mods/{}/download?version={}", base(cfg), urlenc(slug), urlenc(&m.version));
    if beta {
        url.push_str("&beta=true");
    } else if let Some(id) = ver["branchId"].as_str().or_else(|| branch.and_then(|b| b["_id"].as_str())) {
        url.push_str(&format!("&branch={}", urlenc(id)));
    }
    if !files.is_empty() {
        let i = pick_file(&files, want).ok_or_else(|| {
            anyhow!("{slug} {} has no file for {}", m.version, want.os)
        })?;
        url.push_str(&format!("&file={i}"));
    }
    let name = branch.filter(|b| b["isDefault"] != true).map(|b| s(b, "name")).unwrap_or_default();
    let d = Download { url, version: m.version.clone(), sha256: ver["sha256"].as_str().map(str::to_string), deps: m.deps.clone(), beta, branch: name };
    Ok((m, d))
}

/// Require a matching or generic OS. Prefer game version compatibility, then loader and platform specificity.
pub fn pick_file(files: &[Value], want: &Want) -> Option<u64> {
    let rank = |f: &Value| -> Option<(bool, u8, u8)> {
        let os_ok = f["platform"].as_str().is_none_or(|p| p == want.os);
        if !os_ok {
            return None;
        }
        let mismatch = f["gameVersion"].as_str().is_some_and(|g| !version::in_range(g, want.game_version));
        let loader = match f["loader"].as_str() {
            Some("umm") => 0,
            Some("melonloader") => 1,
            None => 2,
            _ => 3,
        };
        Some((mismatch, loader, u8::from(f["platform"].is_null())))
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
        let want = Want { os: "linux", game_version: "3.4.0", branch: &Pick::Default };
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
        assert_eq!(pick_file(&files[..2], &want), None);
        let files = [json!({"index": 0, "loader": "umm", "gameVersion": "2.9.5-2.9.8"}), json!({"index": 1, "gameVersion": "3.1.0-3.4.0"})];
        assert_eq!(pick_file(&files, &want), Some(1));
        assert_eq!(pick_file(&files[..1], &want), Some(0));
    }

    #[test]
    fn a_branch_is_picked_by_name_and_recorded_unless_it_is_the_default() {
        let cfg = ProviderConfig { id: "modlist".into(), name: "modlist.org".into(), format: MODLIST.into(), url: "https://x".into(), enabled: true, api: None, module: String::new() };
        let ver = |v: &str, b: &str| json!({"version": v, "branchId": b, "files": [{"index": 0}]});
        // Three branches, none marked beta, the default not first: modlist.org's `sapphire`.
        let v = json!({
            "mod": {"slug": "s", "name": "S", "branches": [
                {"_id": "b", "name": "beta", "position": 1, "isDefault": false, "isBeta": false, "latestVersion": ver("2.0-b", "b")},
                {"_id": "m", "name": "main", "position": 0, "isDefault": false, "isBeta": false, "latestVersion": null},
                {"_id": "a", "name": "alpha", "position": 2, "isDefault": true, "isBeta": false, "latestVersion": ver("0.9-a", "a")},
            ]},
            "latestVersion": ver("0.9-a", "a"),
        });
        let get = |pick: Pick| modlist_download(&cfg, "s", &v, &Want { os: "linux", game_version: "1", branch: &pick });
        let (m, d) = get(Pick::Named("BETA".into())).unwrap();
        assert_eq!(m.branches.iter().map(|b| b.name.as_str()).collect::<Vec<_>>(), ["main", "beta", "alpha"]);
        assert_eq!((d.version.as_str(), d.branch.as_str(), d.beta), ("2.0-b", "beta", false));
        assert_eq!(d.url, "https://x/api/mods/s/download?version=2.0-b&branch=b&file=0");
        // The default by name, and the old beta switch where nothing is marked beta: both just follow the default.
        for pick in [Pick::Default, Pick::Named("alpha".into()), Pick::Beta] {
            let (_, d) = get(pick).unwrap();
            assert_eq!((d.version.as_str(), d.branch.as_str(), d.beta), ("0.9-a", "", false));
        }
        assert!(get(Pick::Named("main".into())).unwrap_err().to_string().contains("no approved version"));
        assert!(get(Pick::Named("nope".into())).unwrap_err().to_string().contains("it has: beta, main, alpha"));
    }

    #[test]
    fn synced_beta_downloads_the_source_file_but_keeps_following_beta() {
        let cfg = ProviderConfig { id: "modlist".into(), name: "modlist.org".into(), format: MODLIST.into(), url: "https://x".into(), enabled: true, api: None, module: String::new() };
        let release = json!({"version": "3.0.2", "branchId": "m", "files": [{"index": 0, "loader": "melonloader"}, {"index": 1, "loader": "umm"}]});
        let v = json!({
            "mod": {"slug": "quartz", "branches": [
                {"_id": "m", "name": "main", "isDefault": true, "latestVersion": release},
                {"_id": "a", "name": "alpha", "isBeta": true, "syncedBranchId": "m", "latestVersion": release}
            ]},
            "latestVersion": release, "latestBetaVersion": null
        });
        for pick in [Pick::Beta, Pick::Named("alpha".into()), Pick::Named("a".into())] {
            let (_, d) = modlist_download(&cfg, "quartz", &v, &Want { os: "linux", game_version: "3.4.0", branch: &pick }).unwrap();
            assert_eq!(d.url, "https://x/api/mods/quartz/download?version=3.0.2&branch=m&file=1");
            assert_eq!(d.branch, "alpha");
        }
    }

    #[test]
    fn list_uses_the_newest_approved_release_in_the_sync_chain() {
        let cfg = ProviderConfig { id: "modlist".into(), name: "modlist.org".into(), format: MODLIST.into(), url: "https://x".into(), enabled: true, api: None, module: String::new() };
        let m = json!({
            "branches": [
                {"_id": "a", "name": "alpha", "isDefault": true, "syncedBranchId": "b"},
                {"_id": "b", "name": "beta", "syncedBranchId": "m"},
                {"_id": "m", "name": "main"},
                {"_id": "i", "name": "indev", "syncedBranchId": "m"}
            ],
            "versions": [
                {"branchId": "a", "version": "4", "isApproved": false},
                {"branchId": "i", "version": "0.4.0-INDEV", "isApproved": true},
                {"branchId": "m", "version": "0.4.1-BETA", "isApproved": true},
                {"branchId": "a", "version": "3", "isApproved": true}
            ]
        });
        let r = modlist_mod(&cfg, &m, &m["versions"][2]);
        assert_eq!(r.branches[0].version, "0.4.1-BETA");
        assert!(r.has_update(Some(&r.branches[0]), "3"));
        assert!(!r.has_update(Some(&r.branches[1]), "0.4.1-BETA"));
        assert_eq!(r.branches[3].version, "0.4.0-INDEV");
    }

    #[test]
    fn logo_masks_corners_and_keeps_alpha() {
        let logo = rounded_logo(image::RgbaImage::from_pixel(96, 96, image::Rgba([0, 0, 0, 120])).into());
        assert_eq!(logo.get_pixel(0, 0)[3], 0);
        assert_eq!(logo.get_pixel(95, 95)[3], 0);
        assert_eq!(logo.get_pixel(48, 0)[3], 120);
        assert_eq!(logo.get_pixel(48, 48)[3], 120);
    }

    #[test]
    fn localized_modlist_text_falls_back_per_field() {
        let m = serde_json::json!({"summary":"short","description":"full","translations":{
            "ko-KR":{"description":"설명","summary":" "},"zh-CN":{"summary":"简介"},"en-US":{"description":"English"}
        }});
        assert_eq!(modlist_text(&m, "ko", "description"), "설명");
        assert_eq!(modlist_text(&m, "ko", "summary"), "short");
        assert_eq!(modlist_text(&m, "zh-CN", "summary"), "简介");
        assert_eq!(modlist_text(&m, "zh-CN", "description"), "full");
        assert_eq!(modlist_text(&m, "en", "description"), "English");
    }

    #[test]
    fn explore_keeps_full_descriptions_and_resolves_logos() {
        let cfg = ProviderConfig { id: "modlist".into(), name: "modlist.org".into(), format: MODLIST.into(), url: "https://x".into(), enabled: true, api: None, module: String::new() };
        let m = serde_json::json!({"summary":"short","description":"one\ntwo","logo":"/logos/a.png"});
        let remote = modlist_mod(&cfg, &m, &Value::Null);
        assert_eq!(remote.description, "one\ntwo");
        assert_eq!(remote.logo, "https://x/logos/a.png");
        assert!(logo_url(&cfg, "file:///a").is_empty());
        assert!(logo_url(&cfg, "").is_empty());
    }

    #[test]
    fn refuses_plain_http() {
        assert!(fetch("http://example.com/x.zip").unwrap_err().to_string().contains("non-HTTPS"));
    }

    #[test]
    fn resolves_protocol_relative_and_root_relative_redirects() {
        assert_eq!(resolve_redirect("https://example.com/a/b", "//cdn.example.com/mod.zip"), "https://cdn.example.com/mod.zip");
        assert_eq!(resolve_redirect("https://example.com/a/b", "/files/mod.zip"), "https://example.com/files/mod.zip");
        assert_eq!(resolve_redirect("https://example.com/a/b", "https://other.org/mod.zip"), "https://other.org/mod.zip");
    }

    #[test]
    fn page_zero_clamps_and_urls_are_encoded() {
        let cfg = ProviderConfig {
            id: "m".into(), name: "M".into(), format: MODLIST.into(),
            url: "https://x".into(), enabled: true, api: None, module: String::new(),
        };
        let v = json!({
            "mod": {"slug": "my mod/1", "name": "My Mod", "branches": []},
            "latestVersion": {"version": "1.0", "files": []},
        });
        let (_, d) = modlist_download(&cfg, "my mod/1", &v, &Want { os: "linux", game_version: "1", branch: &Pick::Default }).unwrap();
        assert_eq!(d.url, "https://x/api/mods/my%20mod%2F1/download?version=1.0");
        // Verify page 0 does not underflow in mapped_page (returns network error, not panic).
        let api = JsonApi {
            list: "http://127.0.0.1:1/?offset={offset}&page={page}".into(),
            items: "items".into(),
            paging: "offset".into(),
            page_size: 30,
            has_more: None,
            total: None,
            fields: Fields {
                slug: "s".into(), name: "n".into(), version: "v".into(), download_url: "u".into(),
                ..Default::default()
            },
        };
        assert!(mapped_page(&cfg, &api, "", 0).is_err());
    }
}
