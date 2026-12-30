//! `neoumm`: the NeoUMM installer and mod manager on the command line. Every command goes through neoumm-core,
//! the same as the app.

use anyhow::{Context, Result, anyhow, bail};
use clap::{Parser, Subcommand};
use neoumm_core::game::{GameInstall, GameModule, Step};
use neoumm_core::ops::Outcome;
use neoumm_core::provider::{Pick, ProviderConfig};
use neoumm_core::{journal, layout, modules, ops, pending, provider, release, settings, state};
use std::path::PathBuf;

#[derive(Parser)]
#[command(name = "neoumm", version, about = "NeoUMM installer and mod manager")]
struct Cli {
    /// The game folder (default: the saved one, else the first game found in Steam).
    #[arg(long, global = true)]
    game: Option<PathBuf>,
    /// Print JSON instead of text, where a command has data.
    #[arg(long, global = true)]
    json: bool,
    /// The app run as this command line (the in-game NeoUMM runs its copy in the game folder this way).
    #[arg(long, global = true, hide = true)]
    cli: bool,
    #[command(subcommand)]
    cmd: Cmd,
}

#[derive(Subcommand)]
enum Cmd {
    /// Find installed games, and download the modules they need.
    Detect,
    /// Show the loaders and mods in the game folder.
    Scan,
    /// Preview moving the current setup to NeoUMM; `--yes` does it.
    Migrate {
        #[arg(long)]
        yes: bool,
    },
    /// Install or update the runtime (NeoUMM, or official UMM when Vanilla UMM mode is on).
    Runtime,
    /// Switch between NeoUMM and official latest Unity Mod Manager (per profile, for tournaments).
    VanillaUmm {
        /// `on` or `off`; omit to show the current mode.
        state: Option<String>,
    },
    /// The newest NeoUMM release.
    Release,
    /// Replace this program (and the installer beside it) with the newest NeoUMM release.
    SelfUpdate,
    /// Every change made to the game folder.
    History,
    /// Undo a change, and every change after it.
    Revert { id: String },
    /// Mods in the game folder.
    List,
    #[command(hide = true)]
    Logos { urls: Vec<String> },
    /// Mods on the providers.
    Search {
        query: Option<String>,
        #[arg(long)]
        language: Option<String>,
        #[arg(long)]
        provider: Option<String>,
        /// One page of every provider instead of everything; with `--json`, also what is installed or queued.
        #[arg(long)]
        page: Option<u64>,
    },
    /// Install a mod: a slug from a provider, or a zip or DLL file on this computer (a manual install).
    Install {
        slug: String,
        #[arg(long)]
        provider: Option<String>,
        /// The branch to install and follow (default: the provider's default branch).
        #[arg(long)]
        branch: Option<String>,
        /// The branch the provider marks as beta.
        #[arg(long)]
        beta: bool,
    },
    /// Show an installed mod's branches; with a name, reinstall it from that branch and follow it.
    Branch { slug: Option<String>, name: Option<String> },
    /// Remove a mod (installed slug, or a mod's key or name).
    Uninstall { target: String },
    Enable { target: String },
    Disable { target: String },
    /// Show available updates; with a slug or `--all`, install them.
    Update {
        slug: Option<String>,
        #[arg(long)]
        all: bool,
    },
    #[command(subcommand)]
    Profile(ProfileCmd),
    /// Apply changes queued while the game was running.
    ApplyPending {
        /// The game is starting and has loaded no mod yet (the in-game NeoUMM runs this). A queued runtime update
        /// stays queued: the runtime is in use.
        #[arg(long)]
        boot: bool,
        /// Wait for the game to close, then apply all queued changes including runtime updates.
        #[arg(long)]
        wait_close: bool,
    },
    /// Did the mods load in the last run, is the launch option right, is anything pending.
    Check,
    Launch {
        /// Without mods.
        #[arg(long)]
        vanilla: bool,
    },
    Logs,
    /// Bring over the modlist.org app's settings.
    ImportFlutter,
    #[command(subcommand)]
    Modules(ModulesCmd),
    #[command(subcommand)]
    Providers(ProvidersCmd),
}

#[derive(Subcommand)]
enum ProfileCmd {
    List,
    Save { name: String },
    Use { name: String },
    Delete { name: String },
}

#[derive(Subcommand)]
enum ModulesCmd {
    List,
    /// Modules in the index for the detected games.
    Available,
    /// Install the modules the detected games need.
    Sync,
    Install { id: String },
    /// Install a module from a JSON file or an https:// address, not from the index.
    Load { src: String },
    Remove { id: String },
}

#[derive(Subcommand)]
enum ProvidersCmd {
    List,
    Add {
        id: String,
        #[arg(long)]
        format: String,
        #[arg(long)]
        url: String,
        #[arg(long)]
        name: Option<String>,
    },
    Enable { id: String },
    Disable { id: String },
    Remove { id: String },
}

pub use neoumm_games::RUNTIME_VERSION;

/// The game module; the command line and the app reach every game through it.
pub fn module() -> &'static dyn GameModule {
    &neoumm_games::UNITY
}

/// The officially supported games' ids (`adofai`): the games modlist.org lists.
pub fn official() -> Vec<&'static str> {
    neoumm_games::OFFICIAL.iter().map(|o| o.id).collect()
}

/// Every Unity game in the Steam libraries, the officially supported ones first.
pub fn detect() -> Vec<GameInstall> {
    module().detect()
}

/// A game folder picked by hand: any Unity game.
pub fn open(root: PathBuf) -> Result<GameInstall> {
    module().open(root)
}

/// The game folder saved in the settings, opened: the game last picked, else the first that has one (an officially
/// supported one first).
pub fn saved(s: &settings::Settings) -> Option<Result<GameInstall>> {
    let of = |id: &str| s.games.get(id).map(|p| open(PathBuf::from(p)));
    std::iter::once(s.current.as_str()).chain(official()).chain(s.games.keys().map(String::as_str)).find_map(of)
}

/// The game a command without a game folder is about: `--game`'s, else the saved one's, else the first officially
/// supported one.
fn pick(cli: &Cli, s: &settings::Settings) -> String {
    let of_folder = cli.game.as_ref().and_then(|p| open(p.clone()).ok()).map(|g| g.module);
    of_folder.or_else(|| saved(s).and_then(Result::ok).map(|g| g.module)).unwrap_or_else(|| official()[0].into())
}

fn game(cli: &Cli, s: &settings::Settings) -> Result<GameInstall> {
    let g = match (&cli.game, saved(s)) {
        (Some(p), _) => open(p.clone())?,
        (None, Some(g)) => g?,
        (None, None) => detect().into_iter().next().ok_or_else(|| anyhow!("no game found; pass --game <folder>"))?,
    };
    // A transaction a crash left open is rolled back before anything else.
    for id in journal::recover(&g.root)? {
        eprintln!("rolled back an unfinished change: {id}");
    }
    Ok(g)
}

fn show(o: &Outcome) -> String {
    match o {
        Outcome::Done(id) => format!("done ({id})"),
        Outcome::Pending => "queued until the game closes".into(),
        Outcome::Nothing => "nothing to change".into(),
    }
}

fn print_json<T: serde::Serialize>(v: &T) -> Result<()> {
    println!("{}", serde_json::to_string_pretty(v)?);
    Ok(())
}

/// A mod by key, or by id or name.
fn find_key(g: &GameInstall, target: &str) -> Result<String> {
    let mods = layout::scan(&g.root);
    let t = target.to_lowercase();
    if let Some(m) = mods.iter().find(|m| m.key == target) {
        return Ok(m.key.clone());
    }
    let st = state::load(&g.root)?;
    if let Some(m) = st.find(target)
        && let Some(k) = m.keys().into_iter().next()
    {
        return Ok(k);
    }
    let hits: Vec<_> = mods.iter().filter(|m| m.id.to_lowercase() == t || m.name.to_lowercase() == t).collect();
    match hits.as_slice() {
        [m] => Ok(m.key.clone()),
        [] => bail!("no mod {target}"),
        _ => bail!("{target} matches {}; use the key", hits.iter().map(|m| m.key.as_str()).collect::<Vec<_>>().join(", ")),
    }
}

fn provider_for(s: &settings::Settings, game_id: &str, id: Option<&str>, slug: &str) -> Result<ProviderConfig> {
    let ps: Vec<ProviderConfig> = modules::providers(s, game_id).into_iter().filter(|p| p.enabled).collect();
    if let Some(id) = id {
        return ps.into_iter().find(|p| p.id == id).ok_or_else(|| anyhow!("no enabled provider {id}"));
    }
    // The first provider that lists the mod.
    for p in &ps {
        if provider::list(p, game_id, "").is_ok_and(|l| l.iter().any(|m| m.slug.eq_ignore_ascii_case(slug))) {
            return Ok(p.clone());
        }
    }
    bail!("no provider lists {slug}")
}

/// What the in-game Explore tab shows of a mod.
#[derive(serde::Serialize)]
struct Found {
    rich_description: String,
    #[serde(flatten)]
    r: provider::RemoteMod,
    compatible: bool,
    /// The installed version, or empty. (No nulls here: the game's JSON reader can't read one.)
    installed: String,
    /// The branch the installed one follows, or the one an install takes when none is named; empty without branches.
    branch: String,
    /// An install of it waits for the game to close.
    queued: bool,
}

// Unity IMGUI accepts a small set of rich-text tags. Only emit tags we generate.
fn unity_description(markdown: &str) -> String {
    use pulldown_cmark::{BlockQuoteKind, Event, Options, Parser, Tag, TagEnd};
    let mut out = String::new();
    let mut link = None;
    for event in Parser::new_ext(markdown, Options::ENABLE_GFM) {
        match event {
            Event::Start(Tag::Strong | Tag::Heading { .. }) => out.push_str("<b>"),
            Event::End(TagEnd::Strong) => out.push_str("</b>"),
            Event::End(TagEnd::Heading(_)) => out.push_str("</b>\n\n"),
            Event::Start(Tag::Emphasis) => out.push_str("<i>"),
            Event::End(TagEnd::Emphasis) => out.push_str("</i>"),
            Event::Start(Tag::Item) => out.push_str("• "),
            Event::Start(Tag::BlockQuote(Some(kind))) => {
                let color = match kind {
                    BlockQuoteKind::Warning | BlockQuoteKind::Caution => "#E8B65A",
                    _ => "#7CD6A0",
                };
                out.push_str(&format!("<color={color}><b>{kind:?}</b></color>\n"));
            }
            Event::Start(Tag::BlockQuote(None)) => out.push_str("│ "),
            Event::Text(t) | Event::Code(t) => out.push_str(&t.replace('<', "＜")),
            Event::Start(Tag::Link { dest_url, .. }) => link = Some(dest_url),
            Event::End(TagEnd::Link) => {
                if let Some(url) = link.take()
                    && url.starts_with("https://") && !out.ends_with(url.as_ref())
                {
                    out.push_str(&format!(" ({})", url.replace('<', "＜")));
                }
            }
            Event::SoftBreak => out.push(' '),
            Event::HardBreak => out.push('\n'),
            Event::End(TagEnd::Item | TagEnd::CodeBlock) if !out.ends_with('\n') => out.push('\n'),
            Event::End(TagEnd::List(_)) if out.ends_with("\n\n") => {}
            Event::End(TagEnd::List(_)) => out.push('\n'),
            Event::End(TagEnd::Paragraph) => out.push_str("\n\n"),
            Event::Rule => out.push_str("────────\n"),
            _ => {}
        }
    }
    out.trim().to_owned()
}

pub fn run() -> Result<()> {
    let cli = Cli::parse();
    // Keep the game's JSON stdout intact. Older callers don't request progress.
    let report = std::env::var_os("NEOUMM_PROGRESS").is_some();
    let progress = |percent: i32| {
        if report { eprintln!("NEOUMM_PROGRESS {percent}"); }
    };
    let mod_progress = |phase| progress(match phase {
        ops::InstallProgress::Downloading(Some(p)) => p as i32,
        _ => -1,
    });
    let mut s = settings::load();
    let (m, gid) = (module(), pick(&cli, &s));
    match &cli.cmd {
        Cmd::Logos { urls } => {
            provider::load_logos(urls, |index, path| {
                use std::io::Write;
                let mut out = std::io::stdout().lock();
                let _ = writeln!(out, "{}", serde_json::json!({ "index": index, "path": path }));
                let _ = out.flush();
            });
            return Ok(());
        }
        Cmd::Detect => {
            let found = detect();
            if cli.json {
                return print_json(&found);
            }
            if found.is_empty() {
                println!("no Unity game found in Steam; pass --game <folder>");
            }
            for g in &found {
                println!("{}{} {} ({:?}, {:?}, {}{})", g.name, if g.official { " [officially supported]" } else { "" }, g.version, g.platform, g.runtime, g.store, g.branch.as_deref().map(|b| format!(", branch {b}")).unwrap_or_default());
                println!("  {}", g.root.display());
            }
            if !found.is_empty() {
                match modules::sync(&s, &found.iter().map(|g| g.module.clone()).collect::<Vec<_>>()) {
                    Ok(v) => v.iter().for_each(|x| println!("module installed: {} {} (for {})", x.name, x.version, x.games.join(", "))),
                    Err(e) => eprintln!("modules: {e:#}"),
                }
            }
            // The first install of each game, where none is saved.
            let mut new = false;
            for g in &found {
                if !s.games.contains_key(&g.module) {
                    s.games.insert(g.module.clone(), g.root.display().to_string());
                    new = true;
                }
            }
            if new {
                settings::save(&s)?;
            }
        }
        Cmd::Scan => {
            let g = game(&cli, &s)?;
            let e = m.scan_existing(&g);
            if cli.json {
                return print_json(&e);
            }
            println!("{} {} at {}", g.name, g.version, g.root.display());
            for l in &e.loaders {
                println!("loader: {} ({})", l.kind, l.detail);
            }
            if e.loaders.is_empty() {
                println!("loader: none");
            }
            println!("launch option: {}", e.launch_option.as_deref().unwrap_or("(none or unknown)"));
            println!("{} mods", e.mods.len());
            for d in &e.duplicates {
                println!("duplicate: {}", d.join(" = "));
            }
        }
        Cmd::Migrate { yes } => {
            let g = game(&cli, &s)?;
            let e = m.scan_existing(&g);
            let plan = m.migrate(&g, &e);
            if cli.json && !yes {
                return print_json(&plan);
            }
            println!("Moving {} to NeoUMM {}:", g.root.display(), plan.runtime_version);
            for st in &plan.steps {
                match st {
                    Step::Remove { path, why } => println!("  remove   {path}  — {why}"),
                    Step::Move { from, to, why } => println!("  move     {from} → {to}  — {why}"),
                    Step::Copy { from, to, why } => println!("  copy     {from} → {to}  — {why}"),
                    Step::Restore { from, to, why } => println!("  restore  {to} from {from}  — {why}"),
                    Step::Disable { key, why } => println!("  turn off {key}  — {why}"),
                }
            }
            let boot = m.bootstrap(&g);
            println!("  install  NeoUMM {} ({} files)", plan.runtime_version, boot.files.len());
            if let Some(rid) = boot.dotnet {
                println!("  install  .NET {} runtime ({}) → {}/", neoumm_core::dotnet::VERSION, rid.as_str(), neoumm_core::dotnet::GAME_DIR);
            }
            println!("Kept as they are: {}", plan.kept.join(", "));
            println!("Everything removed is kept in the journal; `neoumm revert <id>` puts it back.");
            for w in &plan.warnings {
                println!("! {w}");
            }
            if let Some(b) = &plan.blocked {
                bail!("can't migrate: {b}");
            }
            if !yes {
                println!("\nRun again with --yes to do it.");
                return Ok(());
            }
            let tx = neoumm_core::game::apply_migration(&g, &plan, &m.bootstrap(&g))?;
            neoumm_core::game::install_helper(&g.root)?;
            println!("migrated ({}); revert with: neoumm revert {}", tx.id, tx.id);
            s.games.insert(g.module.clone(), g.root.display().to_string());
            settings::save(&s)?;
        }
        Cmd::Runtime => {
            release::clean_old();
            let g = game(&cli, &s)?;
            if state::load(&g.root)?.vanilla_umm {
                println!("{}", show(&ops::update_vanilla_umm(&g)?));
            } else {
                println!("{}", show(&neoumm_core::game::update_runtime(&g, &m.bootstrap(&g))?));
                neoumm_core::game::install_helper(&g.root)?;
            }
        }
        Cmd::VanillaUmm { state: want } => {
            let g = game(&cli, &s)?;
            match want.as_deref() {
                None => {
                    let st = state::load(&g.root)?;
                    let ver = neoumm_core::vanilla_umm::installed_version(&g.root, g.platform);
                    if cli.json {
                        return print_json(&serde_json::json!({ "enabled": st.vanilla_umm, "version": ver.unwrap_or_default() }));
                    }
                    if st.vanilla_umm {
                        match ver.filter(|v| !v.is_empty()) {
                            Some(v) => println!("vanilla UMM: on (official UMM {v})"),
                            None => println!("vanilla UMM: on (not installed; run `neoumm runtime`)"),
                        }
                    } else {
                        println!("vanilla UMM: off (using NeoUMM)");
                    }
                }
                Some(v) => {
                    let on = match v.to_ascii_lowercase().as_str() {
                        "on" | "true" | "1" | "enable" => true,
                        "off" | "false" | "0" | "disable" => false,
                        _ => bail!("expected `on` or `off`, got `{v}`"),
                    };
                    let o = ops::set_vanilla_umm(&g, on, &|| m.bootstrap(&g))?;
                    if !on && matches!(o, Outcome::Done(_)) {
                        let _ = neoumm_core::game::install_helper(&g.root);
                    }
                    println!("{}", show(&o));
                }
            }
        }
        Cmd::Release => {
            let r = release::latest()?;
            if cli.json {
                return print_json(&r);
            }
            let newer = if r.newer_than(neoumm_games::RUNTIME_VERSION) { "newer than" } else { "not newer than" };
            println!("NeoUMM {} ({newer} this {}): {}", r.version, neoumm_games::RUNTIME_VERSION, r.url);
        }
        Cmd::SelfUpdate => {
            release::clean_old();
            let r = release::latest()?;
            if !r.newer_than(neoumm_games::RUNTIME_VERSION) {
                println!("NeoUMM {} is the newest", neoumm_games::RUNTIME_VERSION);
                return Ok(());
            }
            for p in r.install_with_progress(|p| progress(p as i32))? {
                println!("updated {} to NeoUMM {}", p.display(), r.version);
            }
        }
        Cmd::History => {
            let g = game(&cli, &s)?;
            let h = journal::history(&g.root);
            if cli.json {
                return print_json(&h);
            }
            for t in h {
                println!("{}  {:<9}  {:<10} {} ({} changes)", t.id, format!("{:?}", t.status).to_lowercase(), t.kind, t.description, t.entries.len());
            }
        }
        Cmd::Revert { id } => {
            let g = game(&cli, &s)?;
            if g.running() {
                bail!("close the game first");
            }
            for t in journal::revert(&g.root, id)? {
                println!("reverted {} {}", t.id, t.description);
                for c in &t.conflicts {
                    println!("  changed since, set aside in {}/{}/conflicts/: {c}", journal::journal_dir(&g.root).display(), t.id);
                }
            }
        }
        Cmd::List => {
            let g = game(&cli, &s)?;
            let st = state::load(&g.root)?;
            let mods = layout::scan(&g.root);
            if cli.json {
                return print_json(&mods);
            }
            for x in mods {
                let managed = st.slug_of_key(&x.key);
                let version = managed.map(|i| i.version.clone()).unwrap_or(x.version.clone());
                let src = managed.map(|i| format!(" [{}]", i.provider)).unwrap_or_default();
                println!("{} {:<11} {} {}{}  ({})", if x.enabled { "on " } else { "off" }, x.kind.label(), x.name, version, src, x.key);
            }
        }
        Cmd::Search { query, provider: pid, page, language } => {
            neoumm_core::i18n::set_language(language.as_deref().unwrap_or(&s.locale));
            let gid = gid.as_str();
            let gv = cli
                .game
                .as_ref()
                .and_then(|p| m.open(p.clone()).ok())
                .or_else(|| s.games.get(gid).and_then(|p| m.open(PathBuf::from(p)).ok()))
                .map(|g| g.version)
                .unwrap_or_default();
            let mut all = Vec::new();
            if let Some(page) = page {
                let g = game(&cli, &s)?;
                let st = state::load(&g.root)?;
                let queued: Vec<String> = pending::load(&g.root).ops.into_iter().filter_map(|o| if let pending::Op::Install { record, .. } = o { Some(record.slug) } else { None }).collect();
                let (mut more, mut pages, mut errors) = (false, None, Vec::new());
                let ps: Vec<ProviderConfig> = modules::providers(&s, &g.module).into_iter().filter(|p| p.enabled).collect();
                for p in ps.iter().filter(|p| pid.as_deref().is_none_or(|id| id == p.id)) {
                    match provider::list_page(p, &g.module, query.as_deref().unwrap_or(""), *page) {
                        Ok(v) => {
                            more |= v.more;
                            pages = pages.max(v.pages);
                            all.extend(v.mods);
                        }
                        Err(e) => errors.push(format!("{}: {e:#}", p.name)),
                    }
                }
                let mods: Vec<Found> = all
                    .into_iter()
                    .map(|r| Found {
                        rich_description: unity_description(if r.description.is_empty() { &r.summary } else { &r.description }),
                        compatible: r.compatible(&g.version),
                        installed: st.find(&r.slug).map(|i| i.version.clone()).unwrap_or_default(),
                        branch: match st.find(&r.slug) {
                            Some(i) => i.branch_of(&r.branches),
                            None => r.branches.iter().find(|b| if s.beta { b.beta } else { b.default }).or(r.branches.iter().find(|b| b.default)),
                        }
                        .map(|b| b.name.clone())
                        .unwrap_or_default(),
                        queued: queued.iter().any(|q| q.eq_ignore_ascii_case(&r.slug)),
                        r,
                    })
                    .collect();
                // The enabled providers, picked or not: the game's Explore offers them.
                let providers: Vec<_> = ps.iter().map(|p| serde_json::json!({ "id": p.id, "name": p.name })).collect();
                return print_json(&serde_json::json!({ "mods": mods, "more": more, "pages": pages.unwrap_or(0), "errors": errors, "providers": providers }));
            }
            for p in modules::providers(&s, gid).into_iter().filter(|p| p.enabled && pid.as_deref().is_none_or(|id| id == p.id)) {
                match provider::list(&p, gid, query.as_deref().unwrap_or("")) {
                    Ok(v) => all.extend(v),
                    Err(e) => eprintln!("{}: {e:#}", p.name),
                }
            }
            if cli.json {
                return print_json(&all);
            }
            for r in all {
                println!("{:<28} {:<14} {:<10} {}{}", r.slug, r.version, r.provider, r.name, if r.compatible(&gv) { "" } else { "  (not for this game version)" });
            }
        }
        Cmd::Install { slug, provider: pid, branch, beta } => {
            let g = game(&cli, &s)?;
            // A file on this computer: a manual install.
            let file = std::path::Path::new(slug);
            if file.is_file() {
                let (name, o) = ops::install_file(&g, file)?;
                println!("{name}: {}", show(&o));
                return Ok(());
            }
            let p = provider_for(&s, &g.module, pid.as_deref(), slug)?;
            let pick = match branch {
                Some(b) => Pick::Named(b.clone()),
                None if *beta || s.beta => Pick::Beta,
                None => Pick::Default,
            };
            for (name, o) in ops::install_with_progress(&g, &p, slug, &pick, mod_progress)? {
                println!("{name}: {}", show(&o));
            }
        }
        Cmd::Branch { slug, name } => {
            let g = game(&cli, &s)?;
            let ps = modules::providers(&s, &g.module);
            let all = ops::check_mods(&g, &ps, &state::load(&g.root)?.mods).branches;
            let Some(slug) = slug else {
                if cli.json {
                    let mods: Vec<_> = all.iter().map(|(i, on, b)| serde_json::json!({ "slug": i.slug, "name": i.name, "version": i.version, "branch": on, "branches": b })).collect();
                    return print_json(&serde_json::json!({ "mods": mods }));
                }
                for (i, on, b) in &all {
                    println!("{:<28} {:<14} {}", i.slug, i.version, b.iter().map(|b| if &b.name == on { format!("[{}]", b.name) } else { b.name.clone() }).collect::<Vec<_>>().join(" "));
                }
                return Ok(());
            };
            let (i, on, b) = all.iter().find(|(i, ..)| i.slug.eq_ignore_ascii_case(slug)).ok_or_else(|| anyhow!("{slug} is not an installed mod with branches"))?;
            let Some(name) = name else {
                for b in b {
                    println!("{} {}{}", if &b.name == on { "*" } else { " " }, b.name, if b.default { "  (default)" } else { "" });
                }
                return Ok(());
            };
            let p = ps.into_iter().find(|p| p.id == i.provider).context("provider gone")?;
            for (name, o) in ops::install(&g, &p, &i.slug, &Pick::Named(name.clone()))? {
                println!("{name}: {}", show(&o));
            }
        }
        Cmd::Uninstall { target } => {
            let g = game(&cli, &s)?;
            let t = if state::load(&g.root)?.find(target).is_some() { target.clone() } else { find_key(&g, target)? };
            println!("{}", show(&ops::uninstall(&g, &t)?));
        }
        Cmd::Enable { target } | Cmd::Disable { target } => {
            let g = game(&cli, &s)?;
            let on = matches!(cli.cmd, Cmd::Enable { .. });
            println!("{}", show(&ops::set_enabled(&g, &find_key(&g, target)?, on)?));
        }
        Cmd::Update { slug, all } => {
            let g = game(&cli, &s)?;
            let check = ops::check_mods(&g, &modules::providers(&s, &g.module), &state::load(&g.root)?.mods);
            let ups = check.updates;
            if cli.json {
                // What is newer, and (with a slug or --all) what came of installing it.
                let mut out = Vec::new();
                for (i, to) in &ups {
                    let go = *all || slug.as_deref().is_some_and(|x| x.eq_ignore_ascii_case(&i.slug));
                    let result = go.then(|| {
                        let p = modules::providers(&s, &g.module).into_iter().find(|p| p.id == i.provider).context("provider gone")?;
                        ops::install_with_progress(&g, &p, &i.slug, &i.pick(), mod_progress).map(|_| ())
                    });
                    out.push(serde_json::json!({
                        "slug": i.slug, "name": i.name, "from": i.version,
                        "to": to,
                        "queued": matches!(result, Some(Ok(()))),
                        "error": result.and_then(|r| r.err()).map(|e| format!("{e:#}")).unwrap_or_default(),
                    }));
                }
                return print_json(&serde_json::json!({ "updates": out, "errors": check.errors }));
            }
            for error in &check.errors {
                eprintln!("{error}");
            }
            if ups.is_empty() && check.errors.is_empty() {
                println!("everything is up to date");
            }
            for (i, to) in &ups {
                let go = *all || slug.as_deref().is_some_and(|x| x.eq_ignore_ascii_case(&i.slug));
                println!("{} {} → {to}{}", i.slug, i.version, if go { "" } else { "  (neoumm update <slug>)" });
                if go {
                    let p = modules::providers(&s, &g.module).into_iter().find(|p| p.id == i.provider).context("provider gone")?;
                    for (name, o) in ops::install(&g, &p, &i.slug, &i.pick())? {
                        println!("  {name}: {}", show(&o));
                    }
                }
            }
        }
        Cmd::Profile(c) => {
            let g = game(&cli, &s)?;
            match c {
                ProfileCmd::List => {
                    let st = state::load(&g.root)?;
                    for (name, p) in &st.profiles {
                        let mods = p.mods.as_ref().map(|m| format!("{} mods, ", m.len())).unwrap_or_default();
                        let mode = if p.vanilla_umm { " [vanilla-umm]" } else { "" };
                        println!("{}{name}: {mods}{} off{mode}", if st.active_profile.as_deref() == Some(name) { "* " } else { "  " }, p.off.len());
                    }
                }
                ProfileCmd::Save { name } => println!("{}", show(&ops::profile_save(&g, name)?)),
                ProfileCmd::Use { name } => {
                    let o = ops::profile_apply(&g, name, &|| m.bootstrap(&g))?;
                    if !state::load(&g.root)?.vanilla_umm && matches!(o, Outcome::Done(_)) {
                        let _ = neoumm_core::game::install_helper(&g.root);
                    }
                    println!("{}", show(&o));
                }
                ProfileCmd::Delete { name } => println!("{}", show(&ops::profile_delete(&g, name)?)),
            }
        }
        Cmd::ApplyPending { boot, wait_close } => {
            release::clean_old();
            let g = game(&cli, &s)?;
            if *wait_close {
                while g.running() {
                    if pending::load(&g.root).ops.is_empty() {
                        return Ok(());
                    }
                    std::thread::sleep(std::time::Duration::from_millis(500));
                }
                if pending::load(&g.root).ops.is_empty() {
                    return Ok(());
                }
                // Windows can briefly hold DLL handles after the game disappears from ToolHelp.
                let mut last = None;
                for _ in 0..10 {
                    match ops::apply_pending(&g, &|| m.bootstrap(&g), false) {
                        Ok(n) => {
                            if neoumm_core::game::runtime_version(&g.root, g.runtime).is_some() {
                                let _ = neoumm_core::game::install_helper(&g.root);
                            }
                            println!("applied {n} pending change(s)");
                            return Ok(());
                        }
                        Err(e) => {
                            last = Some(e);
                            std::thread::sleep(std::time::Duration::from_millis(300));
                        }
                    }
                }
                return Err(last.unwrap());
            }
            let n = ops::apply_pending(&g, &|| m.bootstrap(&g), *boot)?;
            if !*boot && neoumm_core::game::runtime_version(&g.root, g.runtime).is_some() {
                let _ = neoumm_core::game::install_helper(&g.root);
            }
            println!("applied {n} pending change(s)");
        }
        Cmd::Check => {
            let g = game(&cli, &s)?;
            let e = m.scan_existing(&g);
            let boot = m.bootstrap(&g);
            let st = state::load(&g.root)?;
            if st.vanilla_umm {
                match neoumm_core::vanilla_umm::installed_version(&g.root, g.platform) {
                    Some(v) if !v.is_empty() => println!("Vanilla UMM {v}: installed"),
                    Some(_) => println!("Vanilla UMM: installed"),
                    None => println!("Vanilla UMM: not installed; run `neoumm runtime`"),
                }
            } else {
                match (e.neoumm_current, e.loaders.iter().any(|l| l.kind == "neoumm")) {
                    (true, _) => println!("NeoUMM {}: installed", boot.version),
                    (false, true) => println!("NeoUMM: another version is installed; `neoumm runtime` installs {}", boot.version),
                    _ => println!("NeoUMM: not installed; run `neoumm migrate`"),
                }
                let loose = m.migrate(&g, &e).steps.iter().filter(|s| matches!(s, Step::Move { .. })).count();
                if loose > 0 {
                    println!("{loose} file(s) in Mods/, UserLibs/, Plugins/ or BepInEx/plugins/ that NeoUMM won't load; `neoumm migrate` moves them into mod folders");
                }
            }
            if let Some(opt) = &boot.launch_option {
                let set = boot.launch_option_ok(e.launch_option.as_deref());
                println!("launch option: {}", if set { "ok".into() } else { format!("set it in Steam to `{opt}` (now: {})", e.launch_option.as_deref().unwrap_or("none")) });
            }
            match m.load_report(&g) {
                Some(r) => {
                    println!("last run: {}/{} mods loaded", r.loaded, r.total);
                    for f in &r.failed {
                        println!("  failed: {f}");
                    }
                    if !r.failed.is_empty()
                        && let Some(t) = journal::history(&g.root).into_iter().rev().find(|t| t.kind == "migrate" && t.status == journal::TxStatus::Committed)
                    {
                        println!("  to go back to the setup before NeoUMM: neoumm revert {}", t.id);
                    }
                }
                None => println!("last run: no NeoUMM log yet"),
            }
            let p = pending::load(&g.root);
            if !p.ops.is_empty() {
                println!("{} change(s) wait for the game to close{}", p.ops.len(), if g.running() { "" } else { "; run `neoumm apply-pending`" });
            }
        }
        Cmd::Launch { vanilla } => {
            let g = game(&cli, &s)?;
            if !pending::load(&g.root).ops.is_empty() {
                ops::apply_pending(&g, &|| m.bootstrap(&g), false)?;
            }
            m.launch(&g, *vanilla)?;
            println!("started{}", if *vanilla { " without mods" } else { "" });
        }
        Cmd::Logs => {
            let g = game(&cli, &s)?;
            for p in m.log_paths(&g) {
                println!("{}{}", p.display(), if p.exists() { "" } else { "  (not there yet)" });
            }
        }
        Cmd::ImportFlutter => match settings::import_flutter() {
            Some(x) => {
                if cli.json {
                    return print_json(&x);
                }
                println!("from {}", x.source);
                if let Some(p) = &x.game_path {
                    println!("game folder: {p}");
                    if let Ok(g) = open(PathBuf::from(p)) {
                        s.games.entry(g.module).or_insert(p.clone());
                    }
                }
                if let Some(u) = x.api_base_url.as_deref().filter(|u| *u != "https://modlist.org") {
                    // A self-hosted modlist.org: added as a provider of the same format.
                    if !s.providers.iter().any(|p| p.url == u) {
                        s.providers.push(ProviderConfig { id: "modlist-custom".into(), name: u.into(), format: provider::MODLIST.into(), url: u.into(), enabled: true, api: None, module: String::new() });
                    }
                }
                settings::save(&s)?;
                println!("saved to {}", settings::dir().join("migration.json").display());
            }
            None => println!("the modlist.org app's settings were not found"),
        },
        Cmd::Modules(c) => match c {
            ModulesCmd::List => {
                for x in modules::installed() {
                    let games = if x.games.is_empty() { "every game".into() } else { x.games.join(", ") };
                    println!("{:<8} {:<6} {} — {} [{}{}]", x.id, x.version, x.name, x.description, games, if x.builtin { ", built in" } else { "" });
                }
            }
            ModulesCmd::Available => {
                let url = modules::index_url(&s);
                let idx = modules::fetch_index(&url)?;
                let games: Vec<String> = detect().iter().map(|g| g.module.clone()).collect();
                let wanted = modules::wanted(&idx, &games);
                for e in &idx.modules {
                    let w = wanted.iter().any(|x| x.id == e.id);
                    println!("{:<8} {:<6} {} [{}]{}", e.id, e.version, e.description, e.games.join(", "), if w { "  ← for your games" } else { "" });
                }
            }
            ModulesCmd::Sync => {
                let games: Vec<String> = detect().iter().map(|g| g.module.clone()).chain(s.games.keys().cloned()).collect();
                let got = modules::sync(&s, &games)?;
                if got.is_empty() {
                    println!("modules are up to date");
                }
                for x in got {
                    println!("installed {} {}", x.name, x.version);
                }
            }
            ModulesCmd::Install { id } => {
                let url = modules::index_url(&s);
                let idx = modules::fetch_index(&url)?;
                let e = idx.modules.iter().find(|e| &e.id == id).ok_or_else(|| anyhow!("no module {id} in {url}"))?;
                let x = modules::install(&url, e)?;
                println!("installed {} {}", x.name, x.version);
            }
            ModulesCmd::Load { src } => {
                let x = modules::load(src)?;
                println!("installed {} {} (for {})", x.name, x.version, if x.games.is_empty() { "every game".into() } else { x.games.join(", ") });
            }
            ModulesCmd::Remove { id } => {
                modules::remove(id)?;
                println!("removed {id}");
            }
        },
        Cmd::Providers(c) => {
            let gid = gid.as_str();
            match c {
                ProvidersCmd::List => {
                    for p in modules::providers(&s, gid) {
                        let from = if p.module.is_empty() { "added by you".to_string() } else { format!("module {}", p.module) };
                        println!("{} {:<14} {:<8} {} ({from})", if p.enabled { "on " } else { "off" }, p.id, p.format, p.url);
                    }
                    println!("formats: {}", modules::formats(gid).join(", "));
                }
                ProvidersCmd::Add { id, format, url, name } => {
                    if !modules::formats(gid).contains(format) {
                        bail!("unknown format {format}; known: {}", modules::formats(gid).join(", "));
                    }
                    if !url.starts_with("https://") {
                        bail!("providers must use https://");
                    }
                    if modules::providers(&s, gid).iter().any(|p| &p.id == id) {
                        bail!("a provider {id} exists");
                    }
                    s.providers.push(ProviderConfig { id: id.clone(), name: name.clone().unwrap_or(id.clone()), format: format.clone(), url: url.clone(), enabled: true, api: None, module: String::new() });
                    settings::save(&s)?;
                    println!("added {id}");
                }
                ProvidersCmd::Enable { id } => {
                    s.disabled_providers.retain(|x| x != id);
                    settings::save(&s)?;
                }
                ProvidersCmd::Disable { id } => {
                    if !s.disabled_providers.contains(id) {
                        s.disabled_providers.push(id.clone());
                    }
                    settings::save(&s)?;
                }
                ProvidersCmd::Remove { id } => {
                    let n = s.providers.len();
                    s.providers.retain(|p| &p.id != id);
                    if n == s.providers.len() {
                        bail!("{id} is not a provider you added (turn module ones off with `providers disable`)");
                    }
                    settings::save(&s)?;
                }
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unity_renders_markdown_without_accepting_raw_tags() {
        let text = unity_description("# Hello\n\n- **bold** and *italic*\n- `<size=500>`");
        assert!(text.starts_with("<b>Hello</b>\n\n• <b>bold</b> and <i>italic</i>"));
        assert!(!text.contains("<size="));
        let note = unity_description("- Done\n\n> [!WARNING]\n> Read this");
        assert!(note.contains("<b>Warning</b>"));
        assert!(!note.contains("\n\n\n"));
    }

    #[test]
    fn pick_and_game_use_explicit_non_adofai_folder() {
        let t = tempfile::tempdir().unwrap();
        #[cfg(target_os = "macos")]
        {
            std::fs::create_dir_all(t.path().join("Rhythm Doctor.app/Contents/Resources/Data/Managed")).unwrap();
            std::fs::write(t.path().join("Rhythm Doctor.app/Contents/Resources/Data/globalgamemanagers"), b"").unwrap();
            std::fs::write(t.path().join("Rhythm Doctor.app/Contents/Resources/Data/Managed/Assembly-CSharp.dll"), b"").unwrap();
        }
        #[cfg(not(target_os = "macos"))]
        {
            std::fs::create_dir_all(t.path().join("Rhythm Doctor_Data/Managed")).unwrap();
            std::fs::write(t.path().join("Rhythm Doctor_Data/globalgamemanagers"), b"").unwrap();
            std::fs::write(t.path().join("Rhythm Doctor_Data/Managed/Assembly-CSharp.dll"), b"").unwrap();
            #[cfg(windows)]
            std::fs::write(t.path().join("Rhythm Doctor.exe"), b"").unwrap();
            #[cfg(not(windows))]
            std::fs::write(t.path().join("Rhythm Doctor.x86_64"), b"").unwrap();
        }
        let cli = Cli { game: Some(t.path().to_path_buf()), json: false, cli: false, cmd: Cmd::Detect };
        let s: settings::Settings = serde_json::from_str(r#"{"schema":1}"#).unwrap();
        assert_eq!(pick(&cli, &s), "rhythm-doctor");
        let g = game(&cli, &s).unwrap();
        assert_eq!(g.module, "rhythm-doctor");
    }

    #[test]
    fn found_json_uses_empty_strings_not_nulls() {
        let f = Found {
            rich_description: String::new(),
            r: provider::RemoteMod {
                provider: "modlist".into(), slug: "x".into(), name: "X".into(), version: "1.0".into(),
                summary: String::new(), description: String::new(), logo: String::new(), author: String::new(), downloads: 0, deps: vec![], loaders: vec![],
                game_versions: vec![], page_url: String::new(), branches: vec![], deprecated_after: None,
                download_url: String::new(), sha256: None,
            },
            compatible: true,
            installed: String::new(),
            branch: String::new(),
            queued: false,
        };
        let v = serde_json::to_value(&f).unwrap();
        assert_eq!(v["installed"], "");
        assert_eq!(v["branch"], "");
        assert_eq!(v["compatible"], true);
        assert_eq!(v["queued"], false);
    }

    #[test]
    fn apply_pending_parses_wait_close() {
        let cli = Cli::try_parse_from(["neoumm", "--cli", "--game", "/tmp/game", "apply-pending", "--wait-close"]).unwrap();
        assert!(matches!(cli.cmd, Cmd::ApplyPending { boot: false, wait_close: true }));
    }

    #[test]
    fn vanilla_umm_command_parses() {
        let show = Cli::try_parse_from(["neoumm", "vanilla-umm"]).unwrap();
        assert!(matches!(show.cmd, Cmd::VanillaUmm { state: None }));
        let on = Cli::try_parse_from(["neoumm", "vanilla-umm", "on"]).unwrap();
        assert!(matches!(on.cmd, Cmd::VanillaUmm { state: Some(ref s) } if s == "on"));
    }
}
