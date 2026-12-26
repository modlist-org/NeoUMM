//! The NeoUMM installer app. A thin layer over neoumm-core: every change goes through the same functions as the
//! CLI. Work that touches the network or the disk runs on a thread and wakes the window when it is done.
//!
//! Headless: `neoumm-installer --snap out.png --scene mods` (scenes: wizard, preview, mods, explore, profiles,
//! settings) renders a screen with sample data.

mod icons;
#[cfg(windows)]
mod win;

use neoumm_core::game::{BootstrapPlan, ExistingSetup, GameInstall, GameModule, LoadReport, MigrationPlan, Step};
use neoumm_core::journal::{Transaction, TxStatus};
use neoumm_core::layout::{FoundMod, ModKind};
use neoumm_core::modules::{IndexEntry, Module};
use neoumm_core::ops::Outcome;
use neoumm_core::provider::{Branch, Pick, ProviderConfig, RemoteMod};
use neoumm_core::settings::Settings;
use neoumm_core::{journal, layout, modules, ops, pending, provider, settings, state};
use rune::{AppSpec, Cx, El, ScrollSpec, TextEdit, Tx, Waker, col, el, row, text};
use rune_kit::ScrollBar as _;
use rune_kit::{Badge, Button, ButtonVariant, ControlSize, Kit, SegmentedControl, TextInput};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Duration;

/// Korean or English, by the language setting; the same switch the game module's migration text follows.
use neoumm_core::{i18n, t, tn};


#[derive(Clone, Copy, PartialEq)]
enum Screen {
    Mods,
    Explore,
    Profiles,
    Settings,
}

#[derive(Clone, Copy, PartialEq)]
enum Wizard {
    Detect,
    Preview,
    Done,
}

/// What a background job hands back.
enum Msg {
    Job(u64, Box<Msg>),
    Detected(Vec<GameInstall>),
    Scanned(u64, Box<Scan>),
    /// A page of mods, errors, whether a next page exists, and how many pages there are (when known).
    Remote(u64, Vec<RemoteMod>, Vec<String>, bool, Option<u64>),
    Logo(u64, String, rune::Pixels),
    Updates(u64, bool, ops::ModCheck),
    Modules(Vec<Module>, Vec<IndexEntry>),
    Running(bool),
    /// The game's queue changed outside the app (the in-game Explore, or the game applying it as it starts).
    Queue,
    Done(Result<String, String>),
    Migrated(u64, Result<String, String>),
    /// The release check at the start: the version this installer was replaced with, if any.
    SelfUpdated(Result<Option<String>, String>),
}

struct Scan {
    game: GameInstall,
    setup: ExistingSetup,
    plan: MigrationPlan,
    boot: BootstrapPlan,
    mods: Vec<FoundMod>,
    st: state::State,
    report: Option<LoadReport>,
    history: Vec<Transaction>,
    pending: usize,
    /// Whether the game was running when the folder was read.
    running: bool,
    /// The NeoUMM version in the folder, when it has one.
    runtime: Option<String>,
    /// The official Vanilla UMM version in `<Data>/Managed/UnityModManager/`, when installed.
    vanilla_umm: Option<String>,
}

struct App {
    tx: Sender<Msg>,
    rx: Receiver<Msg>,
    waker: Option<Waker>,
    /// The game the watcher thread looks for.
    watch: Arc<Mutex<Option<GameInstall>>>,
    /// Headless snapshot: no jobs, sample data.
    demo: bool,
    settings: Settings,
    screen: Screen,
    wizard: Option<Wizard>,
    games: Vec<GameInstall>,
    scan: Option<Scan>,
    consent: bool,
    migrated: Option<String>,
    remote: Vec<RemoteMod>,
    mod_details: Option<usize>,
    logos: std::collections::HashMap<String, rune::Pixels>,
    remote_errors: Vec<String>,
    /// Explore's page (from 1), whether there is a next one, and how many there are when the providers say.
    remote_page: u64,
    remote_more: bool,
    remote_pages: Option<u64>,
    provider_tab: usize,
    updates: Vec<(String, String, String)>,
    branches: Vec<(String, String, Vec<Branch>)>,
    /// Explore: the branch picked for a mod (provider/slug) before installing it.
    explore_branch: std::collections::HashMap<String, String>,
    installed_modules: Vec<Module>,
    available_modules: Vec<IndexEntry>,
    running: bool,
    /// Queued changes were applied once with the game closed (a failure isn't retried until it runs again).
    pending_tried: bool,
    /// Game folders whose older NeoUMM was updated this session (once each: one queued while the game runs stays old).
    runtime_tried: Vec<std::path::PathBuf>,
    /// The failed mods of the last run whose notice was dismissed.
    failed_dismissed: Vec<String>,
    next_job: u64,
    scan_seq: u64,
    remote_seq: u64,
    game_seq: u64,
    busy: Vec<(u64, String)>,
    notice: Option<(String, bool)>,
    search: TextEdit,
    explore: TextEdit,
    path: TextEdit,
    profile: TextEdit,
    prov_id: TextEdit,
    prov_url: TextEdit,
    /// A module file or address to load.
    module_src: TextEdit,
    prov_format: usize,
}

fn init() -> App {
    let (tx, rx) = channel();
    let settings = settings::load();
    i18n::set_language(&settings.locale);
    let demo = std::env::args().any(|a| a == "--snap" || a == "--script");
    App {
        tx,
        rx,
        waker: None,
        watch: Arc::new(Mutex::new(None)),
        demo,
        settings,
        screen: Screen::Mods,
        wizard: None,
        games: Vec::new(),
        scan: None,
        consent: false,
        migrated: None,
        remote: Vec::new(),
        mod_details: None,
        logos: Default::default(),
        remote_errors: Vec::new(),
        remote_page: 1,
        remote_more: false,
        remote_pages: None,
        provider_tab: 0,
        updates: Vec::new(),
        branches: Vec::new(),
        explore_branch: Default::default(),
        installed_modules: Vec::new(),
        available_modules: Vec::new(),
        running: false,
        pending_tried: false,
        runtime_tried: Vec::new(),
        failed_dismissed: Vec::new(),
        next_job: 0,
        scan_seq: 0,
        remote_seq: 0,
        game_seq: 0,
        busy: Vec::new(),
        notice: None,
        search: TextEdit::new(""),
        explore: TextEdit::new(""),
        path: TextEdit::new(""),
        profile: TextEdit::new(""),
        prov_id: TextEdit::new(""),
        prov_url: TextEdit::new("https://"),
        module_src: TextEdit::new(""),
        prov_format: 0,
    }
}

impl App {
    /// Runs `f` on a thread; its message lands in `poll`.
    fn job(&mut self, label: &str, f: impl FnOnce() -> Msg + Send + 'static) {
        if self.demo {
            return;
        }
        let id = self.next_job;
        self.next_job += 1;
        self.busy.push((id, label.to_string()));
        let (tx, waker) = (self.tx.clone(), self.waker.clone());
        std::thread::spawn(move || {
            let _ = tx.send(Msg::Job(id, Box::new(f())));
            if let Some(w) = waker {
                w();
            }
        });
    }

    fn game(&self) -> Option<GameInstall> {
        self.scan.as_ref().map(|s| s.game.clone())
    }

    fn rescan(&mut self, g: GameInstall) {
        *self.watch.lock().unwrap() = Some(g.clone());
        self.scan_seq += 1;
        let seq = self.scan_seq;
        self.job(t!("job.reading_folder"), move || {
            let _ = journal::recover(&g.root);
            if !g.running() {
                let _ = neoumm_core::sync_data_location(&g.root);
            }
            let setup = module_of(&g).scan_existing(&g);
            let plan = module_of(&g).migrate(&g, &setup);
            let boot = module_of(&g).bootstrap(&g);
            if setup.loaders.iter().any(|l| l.kind == "neoumm") {
                let _ = neoumm_core::game::install_helper(&g.root);
            }
            Msg::Scanned(seq, Box::new(Scan {
                mods: layout::scan(&g.root),
                st: state::load(&g.root).unwrap_or_default(),
                report: module_of(&g).load_report(&g),
                history: journal::history(&g.root),
                pending: pending::load(&g.root).ops.len(),
                running: g.running(),
                runtime: neoumm_core::game::runtime_version(&g.root, g.runtime),
                vanilla_umm: neoumm_core::vanilla_umm::installed_version(&g.root, g.platform),
                game: g,
                setup,
                plan,
                boot,
            }))
        });
    }

    /// A change to the game folder; the folder is read again afterwards.
    fn change(&mut self, label: &str, f: impl FnOnce(&GameInstall) -> anyhow::Result<String> + Send + 'static) {
        let Some(g) = self.game() else { return };
        self.job(label, move || Msg::Done(f(&g).map_err(|e| format!("{e:#}"))));
    }

    /// Installs mods from files on this computer (zip or DLL), one after another.
    fn install_files(&mut self, paths: Vec<std::path::PathBuf>) {
        if paths.is_empty() {
            return;
        }
        self.change(t!("job.installing"), move |g| {
            let mut done = Vec::new();
            for p in &paths {
                let (name, o) = ops::install_file(g, p)?;
                done.push(format!("{name}: {}", outcome(o)));
            }
            Ok(done.join(", "))
        });
    }

    /// Installs or updates a mod from a branch, which it then follows.
    fn install(&mut self, label: &str, provider: &str, slug: String, branch: Pick) {
        let Some(p) = self.providers().into_iter().find(|p| p.id == provider) else { return };
        self.change(label, move |g| ops::install(g, &p, &slug, &branch).map(|v| v.into_iter().map(|(n, o)| format!("{n}: {}", outcome(o))).collect::<Vec<_>>().join(", ")));
    }

    /// The id of the game in use (before one is picked, the first known game's).
    fn game_id(&self) -> String {
        self.scan.as_ref().map_or_else(|| neoumm_cli::official()[0].to_string(), |x| x.game.module.clone())
    }

    fn providers(&self) -> Vec<ProviderConfig> {
        modules::providers(&self.settings, &self.game_id())
    }

    /// The first page of the picked providers' mods.
    fn load_remote(&mut self) {
        self.go_page(1);
    }

    /// Page `page` of the picked providers' mods: each provider's page `page`, together.
    fn go_page(&mut self, page: u64) {
        let enabled: Vec<ProviderConfig> = self.providers().into_iter().filter(|p| p.enabled).collect();
        let pick = self.provider_tab.min(enabled.len());
        self.provider_tab = pick;
        let ps: Vec<ProviderConfig> = enabled.into_iter().enumerate().filter(|(i, _)| pick == 0 || pick == i + 1).map(|(_, p)| p).collect();
        let (q, gid) = (self.explore.text.clone(), self.game_id());
        self.remote_page = page;
        self.remote_seq += 1;
        let seq = self.remote_seq;
        self.job(t!("job.fetching_mods"), move || {
            let (mut all, mut errs, mut more, mut pages) = (Vec::new(), Vec::new(), false, Some(0));
            for p in &ps {
                match provider::list_page(p, &gid, &q, page) {
                    Ok(v) => {
                        all.extend(v.mods);
                        more |= v.more;
                        pages = pages.zip(v.pages).map(|(a, b)| a.max(b));
                    }
                    Err(e) => errs.push(format!("{}: {e:#}", p.name)),
                }
            }
            Msg::Remote(seq, all, errs, more, pages.filter(|n| *n > 0))
        });
    }

    fn load_modules(&mut self, sync: bool) {
        let s = self.settings.clone();
        let games: Vec<String> = self.game().map(|g| vec![g.module]).unwrap_or_default();
        self.job(t!("job.checking_modules"), move || {
            if sync {
                let _ = modules::sync(&s, &games);
            }
            let avail = modules::fetch_index(&modules::index_url(&s)).map(|i| modules::wanted(&i, &games)).unwrap_or_default();
            Msg::Modules(modules::installed(), avail)
        });
    }

    fn save_settings(&mut self) {
        if let Err(e) = settings::save(&self.settings) {
            self.notice = Some((format!("{e:#}"), true));
        }
    }
}

/// Adds a module from a JSON file or an address, then lists the modules again.
fn load_module(s: &mut App, src: String) {
    s.remote.clear();
    s.job(t!("job.checking_modules"), move || match modules::load(&src) {
        Ok(_) => Msg::Modules(modules::installed(), Vec::new()),
        Err(e) => Msg::Done(Err(format!("{e:#}"))),
    });
}

/// The game module of an install: everything specific to one game goes through it.
fn module_of(_: &GameInstall) -> &'static dyn GameModule {
    neoumm_cli::module()
}

fn outcome(o: Outcome) -> String {
    match o {
        Outcome::Done(_) => t!("outcome.done").into(),
        Outcome::Pending => t!("outcome.pending").into(),
        Outcome::Nothing => t!("outcome.nothing").into(),
    }
}

fn setup(s: &mut App, waker: Waker) {
    s.waker = Some(waker.clone());
    if s.demo {
        return;
    }
    // The watcher: is the game running? Pending changes are applied when it closes. And did the queue change?
    let (tx, watch) = (s.tx.clone(), s.watch.clone());
    std::thread::spawn(move || {
        let (mut last, mut queue) = (None, None);
        loop {
            let g = watch.lock().unwrap().clone();
            let stamp = g.as_ref().map(|g| (g.root.clone(), std::fs::metadata(pending::path(&g.root)).and_then(|m| m.modified()).ok()));
            // Only a change within one game: the first look, or another game picked, is no news.
            let changed = matches!((&queue, &stamp), (Some((a, x)), Some((b, y))) if a == b && x != y);
            queue = stamp;
            if changed {
                if tx.send(Msg::Queue).is_err() {
                    return;
                }
                waker();
            }
            let now = g.is_some_and(|g| g.running());
            if last != Some(now) {
                last = Some(now);
                if tx.send(Msg::Running(now)).is_err() {
                    return;
                }
                waker();
            }
            std::thread::sleep(Duration::from_secs(2));
        }
    });
    // The modlist.org app's settings, once: the game folder.
    if let Some(m) = settings::import_flutter()
        && let Some(g) = m.game_path.and_then(|p| neoumm_cli::open(p.into()).ok())
    {
        s.settings.games.entry(g.module).or_insert(g.root.display().to_string());
    }
    match neoumm_cli::saved(&s.settings).and_then(Result::ok) {
        Some(g) => s.rescan(g),
        None => s.wizard = Some(Wizard::Detect),
    }
    s.job(t!("job.finding_games"), || Msg::Detected(neoumm_cli::detect()));
    // A newer NeoUMM release replaces this installer; it runs from the next start, and then updates the games.
    s.job(t!("job.checking_release"), || {
        neoumm_core::release::clean_old();
        let r = neoumm_core::release::latest().and_then(|r| if r.newer_than(neoumm_cli::RUNTIME_VERSION) { r.install().map(|_| Some(r.version)) } else { Ok(None) });
        Msg::SelfUpdated(r.map_err(|e| format!("{e:#}")))
    });
}

fn poll(s: &mut App, _: f64, _: &mut Tx) -> bool {
    let mut changed = false;
    while let Ok(msg) = s.rx.try_recv() {
        changed = true;
        let msg = match msg {
            Msg::Job(id, inner) => {
                s.busy.retain(|(j, _)| *j != id);
                *inner
            }
            other => other,
        };
        match msg {
            Msg::Job(..) => unreachable!(),
            Msg::Running(r) => {
                let closed = s.running && !r;
                s.running = r;
                if r {
                    s.pending_tried = false;
                }
                // From the folder, not the last read of it: the game may have queued more since.
                if closed && !s.pending_tried && s.game().is_some_and(|g| !pending::load(&g.root).ops.is_empty()) {
                    s.pending_tried = true;
                    s.change(t!("job.applying_pending"), |g| {
                        ops::apply_pending(g, &|| module_of(g).bootstrap(g), false).map(|n| t!("pending.applied", count = n))
                    });
                }
                continue;
            }
            Msg::Queue => {
                if let Some(g) = s.game() {
                    s.rescan(g);
                }
            }
            Msg::Detected(v) => {
                if !v.is_empty() {
                    let games: Vec<String> = v.iter().map(|g| g.module.clone()).collect();
                    let st = s.settings.clone();
                    // TUF and other modules for this game come down once it is found.
                    s.job(t!("job.checking_modules"), move || {
                        let _ = modules::sync(&st, &games);
                        Msg::Modules(modules::installed(), Vec::new())
                    });
                }
                s.games = v;
            }
            Msg::Scanned(seq, x) => {
                if seq != s.scan_seq {
                    continue;
                }
                // Another loader, no NeoUMM, or files to move (loose MelonLoader mods NeoUMM won't load).
                // When Vanilla UMM mode is intentionally active, official UMM (`umm-doorstop`) is expected instead.
                let foreign = if x.st.vanilla_umm {
                    x.setup.loaders.iter().any(|l| l.kind != "umm-doorstop")
                } else {
                    x.setup.loaders.iter().any(|l| l.kind != "neoumm")
                        || !x.setup.loaders.iter().any(|l| l.kind == "neoumm")
                        || x.plan.steps.iter().any(|s| matches!(s, Step::Move { .. }))
                };
                // At the start the games come first, and moving one over is offered once it is picked; later (a loose
                // file turned up in the game in use), the preview itself.
                if foreign && s.wizard.is_none() && s.migrated.is_none() {
                    s.wizard = Some(if s.scan.is_none() { Wizard::Detect } else { Wizard::Preview });
                }
                // A game picked that already runs NeoUMM (or Vanilla UMM) has nothing to preview: straight to its mods.
                if !foreign && s.wizard == Some(Wizard::Preview) {
                    s.wizard = None;
                }
                let queued = x.pending > 0 && !x.running;
                // A NeoUMM older than this installer's, or the same version with different files (hash/config/runtime),
                // is updated on its own; a newer, unknown, or Vanilla UMM one is left alone.
                let outdated = (!foreign
                    && !x.st.vanilla_umm
                    && s.wizard.is_none()
                    && neoumm_core::game::runtime_outdated(x.runtime.as_deref(), &x.boot, x.setup.neoumm_current)
                    && !s.runtime_tried.contains(&x.game.root))
                    .then(|| (x.runtime.clone().unwrap_or_default(), x.boot.version.clone()));
                s.scan = Some(*x);
                check_updates(s, false);
                // Changes queued while the game ran, and it isn't running now (it closed while the app was shut).
                if queued && !s.running && !s.pending_tried {
                    s.pending_tried = true;
                    s.change(t!("job.applying_pending"), |g| {
                        ops::apply_pending(g, &|| module_of(g).bootstrap(g), false).map(|n| t!("pending.applied", count = n))
                    });
                }
                if let (Some((from, to)), Some(g)) = (outdated, s.game()) {
                    s.runtime_tried.push(g.root);
                    s.change(t!("job.updating_runtime"), move |g| {
                        neoumm_core::game::update_runtime(g, &module_of(g).bootstrap(g)).map(|o| match o {
                            Outcome::Pending => t!("runtime.update_queued", to = to).to_string(),
                            _ => t!("runtime.updated", from = from, to = to).to_string(),
                        })
                    });
                }
            }
            Msg::SelfUpdated(r) => {
                match r {
                    Ok(Some(v)) => s.notice = Some((t!("release.updated", version = v), false)),
                    Ok(None) => {}
                    // Offline, or no release yet: nothing to tell.
                    Err(e) => eprintln!("release check: {e}"),
                }
            }
            Msg::Remote(seq, v, e, more, pages) => {
                if seq == s.remote_seq {
                    s.mod_details = None;
                    s.logos.retain(|url, _| v.iter().any(|m| m.logo == *url));
                    let urls: Vec<_> = v.iter().filter(|m| !m.logo.is_empty() && !s.logos.contains_key(&m.logo)).map(|m| m.logo.clone()).collect();
                    let tx = s.tx.clone();
                    if !urls.is_empty() {
                        std::thread::spawn(move || provider::load_logos(&urls, |i, path| {
                            if let Ok((w, h, bytes)) = provider::logo_pixels(path) {
                                let pixels = rune::Pixels::new();
                                pixels.set(w, h, bytes);
                                let _ = tx.send(Msg::Logo(seq, urls[i].clone(), pixels));
                            }
                        }));
                    }
                    (s.remote, s.remote_errors, s.remote_more, s.remote_pages) = (v, e, more, pages);
                }
            }
            Msg::Logo(seq, url, pixels) => {
                if seq == s.remote_seq {
                    s.logos.insert(url, pixels);
                }
            }
            Msg::Updates(seq, manual, check) => {
                if seq != s.scan_seq {
                    continue;
                }
                if !check.errors.is_empty() {
                    s.notice = Some((check.errors.join("\n"), true));
                } else if manual && check.updates.is_empty() {
                    s.notice = Some((t!("updates.none").into(), false));
                }
                s.updates = check.updates.into_iter().map(|(i, to)| (i.slug, i.version, to)).collect();
                s.branches = check.branches.into_iter().map(|(i, on, b)| (i.slug, on, b)).collect();
            }
            Msg::Modules(m, a) => {
                s.installed_modules = m;
                s.available_modules = a;
            }
            Msg::Done(r) => {
                s.notice = Some(match r {
                    Ok(m) => (m, false),
                    Err(e) => (e, true),
                });
                if let Some(g) = s.game() {
                    s.rescan(g);
                }
            }
            Msg::Migrated(seq, r) => {
                if seq != s.game_seq {
                    continue;
                }
                match r {
                    Ok(id) => {
                        s.migrated = Some(id);
                        s.wizard = Some(Wizard::Done);
                    }
                    Err(e) => s.notice = Some((e, true)),
                }
                if let Some(g) = s.game() {
                    s.rescan(g);
                }
            }
        }
    }
    changed
}

// ---- view ----

/// NeoUMM's in-game look (`UnityModManager/Theme.cs`): one dark surface, one green accent for "on", Pretendard.
mod theme {
    use rune::Color;
    fn rgb(v: u32) -> Color {
        rune::color::hex(&format!("#{v:06X}")).unwrap()
    }
    pub fn window() -> Color { rgb(0x161618) }
    pub fn panel() -> Color { rgb(0x1D1D20) }
    pub fn control() -> Color { rgb(0x27272B) }
    pub fn control_hover() -> Color { rgb(0x313136) }
    pub fn control_pressed() -> Color { rgb(0x1F1F23) }
    pub fn field() -> Color { rgb(0x101012) }
    pub fn line() -> Color { rgb(0x2B2B30) }
    pub fn line_strong() -> Color { rgb(0x3D3D44) }
    pub fn text() -> Color { rgb(0xE4E4E7) }
    pub fn text_strong() -> Color { rgb(0xF6F6F7) }
    pub fn text2() -> Color { rgb(0xA0A0A8) }
    pub fn text3() -> Color { rgb(0x6F6F78) }
    pub fn accent() -> Color { rgb(0x7CD6A0) }
    pub fn accent_hover() -> Color { rgb(0x98E3B6) }
    pub fn switch_hover() -> Color { rgb(0x4A4A52) }
    pub fn switch_on() -> Color { rgb(0x449F70) }
    pub fn switch_on_hover() -> Color { rgb(0x52B581) }
    pub fn on_accent() -> Color { rgb(0x0D1511) }
    pub fn warn() -> Color { rgb(0xE8B65A) }
    pub fn danger() -> Color { rgb(0xEE6B62) }
}

fn kit(_dark: bool) -> &'static Kit {
    // NeoUMM is dark only, so the installer is too.
    static K: OnceLock<Kit> = OnceLock::new();
    K.get_or_init(|| {
        use rune_kit::{PaletteSeed, StateColors};
        use theme::*;
        let mut k = Kit::from_palette(PaletteSeed { bg: window(), fg: text(), accent: accent() });
        let c = &mut k.c;
        c.page = window();
        (c.bg_base, c.bg_deep) = (field(), field());
        (c.surface_base, c.surface_raised, c.surface_raised_base, c.surface_float) = (panel(), panel(), panel(), rgb_float());
        (c.surface_hover, c.surface_raised_hover, c.layer_01, c.layer_02, c.layer_03) = (control_hover(), control_hover(), control(), control(), control_hover());
        c.layer_04 = line_strong();
        (c.border_weak, c.border_muted, c.border_base, c.border_strong, c.border_hover) = (line(), line(), line(), line_strong(), text3());
        (c.border_focus, c.border_active) = (accent(), accent());
        (c.text_base, c.text_strong, c.text_muted, c.text_weak, c.text_faint) = (text(), text_strong(), text2(), text3(), text3());
        (c.text_accent, c.icon_accent) = (accent(), accent());
        (c.icon_base, c.icon_muted, c.icon_faint) = (text(), text2(), text3());
        (c.hover, c.pressed) = (control_hover(), control_pressed());
        // "Contrast" and "Submit" buttons are NeoUMM's primary button: accent fill, dark text.
        (c.bg_contrast, c.text_contrast, c.contrast_hover, c.contrast_pressed) = (accent(), on_accent(), accent_hover(), accent());
        (c.bg_icon_button_contrast, c.submit_fg, c.submit_hover, c.submit_highlight) = (accent(), on_accent(), accent_hover(), accent());
        (c.bg_button_neutral, c.bg_accent, c.knob, c.knob_on) = (control(), accent(), text_strong(), text_strong());
        let state = |fg: rune::Color| StateColors { bg: fg.alpha(0.12), fg, border: fg.alpha(0.35), icon: fg };
        (c.success, c.warning, c.danger, c.info) = (state(accent()), state(warn()), state(danger()), state(text2()));
        // Flat, like the in-game window.
        let e = &mut k.elevation;
        for v in [&mut e.raised, &mut e.button_neutral, &mut e.button_contrast, &mut e.elements, &mut e.switch_off, &mut e.switch_on] {
            v.clear();
        }
        k.radius = rune_kit::Radius { xs: 4.0, sm: 6.0, md: 6.0, lg: 8.0, xl: 10.0 };
        // Pretendard: 14 body, 13 small, 15 section, 17 title; strong is the SemiBold face.
        let t = &mut k.ty;
        let size = |s: &mut rune::tok::TextStyle, px: f32, w: f32| {
            s.size = px;
            s.weight = w;
            s.line_height = 0.0;
        };
        size(&mut t.ui, 14.0, 400.0);
        size(&mut t.ui_medium, 14.0, 600.0);
        size(&mut t.small, 13.0, 400.0);
        size(&mut t.small_medium, 13.0, 600.0);
        size(&mut t.body, 14.0, 400.0);
        size(&mut t.body_medium, 15.0, 600.0);
        size(&mut t.text_xsmall_medium, 12.0, 600.0);
        k
    })
}

fn rgb_float() -> rune::Color {
    rune::color::hex("#2A2A2F").unwrap()
}

fn label(k: &Kit, s: impl Into<String>) -> El {
    text(s.into()).font(k.ty.ui).color(k.c.text_base)
}

fn muted(k: &Kit, s: impl Into<String>) -> El {
    text(s.into()).font(k.ty.small).color(k.c.text_muted)
}

/// NeoUMM's scroll bar: a 6 point pill in the strong line colour, the faint text colour under the pointer.
fn scroll_bar(k: &Kit) -> rune_kit::ScrollBarStyle {
    rune_kit::ScrollBarStyle::from_kit(k).thumb(theme::line_strong()).thumb_hover(theme::text3()).width(6.0).hover_width(6.0)
}

fn title(k: &Kit) -> El {
    text("NeoUMM").font(rune::tok::TextStyle { size: 17.0, ..k.ty.body_medium }).color(theme::text_strong())
}

fn heading(k: &Kit, s: impl Into<String>) -> El {
    text(s.into()).font(k.ty.body_medium).color(k.c.text_strong)
}

/// A small coloured tag: `danger`, `warning`, `success`, `info`.
fn tag(k: &Kit, s: impl Into<String>, role: &str) -> El {
    let c = match role {
        "danger" => k.c.danger,
        "warning" => k.c.warning,
        "success" => k.c.success,
        _ => k.c.info,
    };
    let glyph = match role {
        "danger" => Some(&icons::ERROR),
        "warning" => Some(&icons::WARNING),
        _ => None,
    };
    let mut r = row().gap(4.0).center_y().px(6.0).py(1.0).radius(4.0).fill(c.bg).border(1.0, c.border);
    if let Some(g) = glyph {
        r = r.child(rune::icon(g, 12.0).color(c.fg));
    }
    r.child(text(s.into()).font(k.ty.text_xsmall_medium).color(c.fg))
}

/// NeoUMM's panel: padding 14/12, radius 8, a 1px line.
fn card(k: &Kit, key: impl Into<String>) -> El {
    col().key(key).w_full().px(14.0).py(12.0).gap(8.0).radius(8.0).fill(k.c.surface_raised).border(1.0, k.c.border_weak)
}

/// NeoUMM's switch (`Theme.cs` `Switch`): a 34×20 pill, the strong line colour off and the accent on (lighter under
/// the pointer), with a 14 point knob 3 in from its end: the strong text colour either way, so the track is a darker green than the accent. `shown` puts the label beside it.
fn switch(k: &Kit, on: bool, label: impl Into<String>, shown: bool, f: impl Fn(&mut App) + 'static) -> El {
    let label = label.into();
    let (track, hover) = if on { (theme::switch_on(), theme::switch_on_hover()) } else { (theme::line_strong(), theme::switch_hover()) };
    let knob = el().size(14.0, 14.0).radius(7.0).absolute(if on { 17.0 } else { 3.0 }, 3.0).fill(theme::text_strong());
    let track_el = el().size(34.0, 20.0).radius(10.0).fill(track).hover(hover).focus_ring(2.0, 2.0, k.c.border_focus).child(knob);
    let mut r = row()
        .role("switch")
        .checked(on)
        .label(label.clone())
        .focusable(true)
        .gap(10.0)
        .center_y()
        .cursor(rune::Cursor::Pointer)
        .on_press(f)
        .child(track_el);
    if shown {
        r = r.child(text(label).font(k.ty.ui).color(theme::text()).a11y_hidden());
    }
    r
}

fn spacer() -> El {
    el().grow(1.0)
}

/// NeoUMM's section header: 15 semibold, 20 above, 6 below, with a muted count.
fn section(k: &Kit, name: impl Into<String>, count: usize) -> El {
    row().w_full().gap(8.0).center_y().pt(10.0).child(heading(k, name)).child(muted(k, count.to_string()))
}

/// NeoUMM's list: rows with no box, a 1px line between them.
fn rows(key: impl Into<String>, items: Vec<El>) -> El {
    let mut c = col().key(key).w_full();
    for (i, r) in items.into_iter().enumerate() {
        if i > 0 {
            c = c.child(el().w_full().h(1.0).fill(theme::line()));
        }
        c = c.child(r);
    }
    c
}

/// A text link in the accent colour with its icon ("Update 2.2.0").
fn link(k: &Kit, glyph: &'static rune::Icon, s: impl Into<String>, f: impl Fn(&mut App) + 'static) -> El {
    row().gap(6.0).center_y().cursor(rune::Cursor::Pointer).on_press(f).child(rune::icon(glyph, 16.0).color(theme::accent())).child(text(s.into()).font(k.ty.ui_medium).color(theme::accent()))
}

/// Text to paste elsewhere (the launch option), with an icon that copies it.
fn copyable(k: &Kit, s: String) -> El {
    let copy = s.clone();
    let icon = el()
        .role("button")
        .label(t!("copy"))
        .focusable(true)
        .px(4.0).py(4.0)
        .radius(6.0)
        .hover(k.c.surface_raised)
        .cursor(rune::Cursor::Pointer)
        .on_press_tx(move |a: &mut App, tx: &mut Tx| {
            tx.copy(copy.clone());
            a.notice = Some((t!("copied").into(), false));
        })
        .child(rune::icon(&icons::COPY, 14.0).color(k.c.text_muted));
    row().w_full().gap(6.0).center_y().min_w(0.0).child(text(s).font(k.ty.mono).color(k.c.text_strong).selectable(true).wrap().shrink().min_w(0.0)).child(icon)
}

fn check_updates(s: &mut App, manual: bool) {
    let Some(scan) = &s.scan else { return };
    if !manual && scan.st.mods.is_empty() {
        s.updates.clear();
        s.branches.clear();
        return;
    }
    let (g, mods, ps, seq) = (scan.game.clone(), scan.st.mods.clone(), s.providers(), s.scan_seq);
    s.job(t!("job.checking_updates"), move || Msg::Updates(seq, manual, ops::check_mods(&g, &ps, &mods)));
}

/// The branches of a mod that has more than one, `on` picked.
fn branch_picker(k: &Kit, branches: &[Branch], on: &str, f: impl Fn(&mut App, String) + Clone + 'static) -> El {
    let names: Vec<String> = branches.iter().map(|b| b.name.clone()).collect();
    SegmentedControl::new(&names, names.iter().position(|n| n == on)).fit().label(t!("branch")).on_pick(move |s: &mut App, i: usize, _: &mut Tx| f(s, names[i].clone())).build(k)
}

/// NeoUMM's footer: a line, the hint (what is going on) on the left, the actions on the right.
fn footer(s: &App, k: &Kit) -> El {
    let mut r = row().key("footer").w_full().gap(8.0).center_y().child(status_bar(s, k).grow(1.0).min_w(0.0));
    if s.scan.is_some() {
        r = r
            .child(Button::new(t!("updates.check")).icon(&icons::UPDATE).on_press(|s: &mut App| check_updates(s, true)).build(k))
            .child(
                Button::new(t!("play.vanilla")).icon(&icons::PLAY)
                    .disabled(s.running)
                    .on_press(|s: &mut App| s.change(t!("job.launching"), |g| module_of(g).launch(g, true).map(|()| t!("play.vanilla_started").into())))
                    .build(k),
            )
            .child(
                Button::new(t!("play")).icon(&icons::PLAY)
                    .variant(ButtonVariant::Contrast)
                    .disabled(s.running)
                    .on_press(|s: &mut App| {
                        s.change(t!("job.launching"), |g| {
                            if !pending::load(&g.root).ops.is_empty() {
                                ops::apply_pending(g, &|| module_of(g).bootstrap(g), false)?;
                            }
                            module_of(g).launch(g, false).map(|()| t!("play.started").into())
                        })
                    })
                    .build(k),
            );
    }
    col().w_full().gap(12.0).child(el().w_full().h(1.0).fill(theme::line())).child(r)
}

fn view(s: &App, cx: &mut Cx<App>) -> El {
    let k = kit(cx.system_dark());
    cx.focus_ring(2.0, 2.0, k.c.border_focus);
    page(s, k)
}

fn page(s: &App, k: &Kit) -> El {
    let body = match s.wizard {
        Some(w) => wizard(s, k, w),
        None => shell(s, k),
    };
    let mut root = col().key("page").w_full().h_full().fill(k.c.page).child(body);
    // A zip or DLL dropped on the window installs, as "Install from file" does.
    if s.wizard.is_none() && s.scan.is_some() {
        root = root.on_drop_files(|s: &mut App, files: &[std::path::PathBuf], _: &mut Tx| s.install_files(files.to_vec())).accepts_extensions(&["zip", "dll"]);
    }
    let mut layers = Vec::new();
    if let Some(m) = s.mod_details.and_then(|i| s.remote.get(i)) {
        let body = if m.description.is_empty() { &m.summary } else { &m.description };
        let description = rune_kit::Markdown::new(body.clone()).html_as_text(false)
            .on_link_tx(|_: &mut App, url, tx| {
                if url.starts_with("https://") || url.starts_with("http://") {
                    let _ = tx.open_url(url);
                }
            });
        let content = col().key("mod-description").w_full().px(20.0).pb(16.0)
            .child(description.build(k).w_full()).scroll(ScrollSpec { stick_bottom: false })
            .shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k));
        let mut dialog = rune_kit::Dialog::new("mod-details", m.name.clone()).open(true).width(680.0).fit();
        if !m.author.is_empty() {
            dialog = dialog.description(m.author.clone());
        }
        dialog
            .close_label(t!("dismiss")).on_close(|s: &mut App| s.mod_details = None)
            .child(content).build(k, &mut layers);
    }
    rune_kit::root(root, layers)
}

fn status_bar(s: &App, k: &Kit) -> El {
    let mut r = row().key("status").w_full().gap(8.0).center_y().min_h(30.0);
    if s.busy.is_empty() && s.notice.is_none() {
        return r.child(muted(k, t!("status.hint")));
    }
    if let Some((_, b)) = s.busy.last() {
        r = r.child(tag(k, format!("{b}…"), "info"));
    }
    if let Some((m, err)) = &s.notice {
        r = r.child(text(m.clone()).font(k.ty.small).color(if *err { k.c.danger.fg } else { k.c.text_muted }).wrap().grow(1.0).min_w(0.0));
        r = r.child(Button::new(t!("dismiss")).variant(ButtonVariant::GhostFaint).control_size(ControlSize::Mini).on_press(|s: &mut App| s.notice = None).build(k));
    }
    r
}

fn shell(s: &App, k: &Kit) -> El {
    let tabs = [t!("tab.mods"), t!("tab.explore"), t!("tab.profiles"), t!("tab.settings")];
    let glyphs = [&icons::MODS, &icons::EXPLORE, &icons::PROFILES, &icons::SETTINGS];
    let sel = [Screen::Mods, Screen::Explore, Screen::Profiles, Screen::Settings].iter().position(|x| *x == s.screen);
    // NeoUMM's header: the title with the version beside it, then tabs that are text with an accent underline.
    let mut head = row().key("head").w_full().h(40.0).gap(0.0).center_y().child(title(k)).child(muted(k, format!("installer {}", env!("CARGO_PKG_VERSION"))).pl(8.0));
    if let Some(x) = &s.scan {
        // The game in use, and the way to another one.
        head = head.child(
            row()
                .role("button")
                .label(t!("settings.another_game"))
                .focusable(true)
                .ml(8.0)
                .px(6.0)
                .py(3.0)
                .gap(6.0)
                .radius(6.0)
                .center_y()
                .cursor(rune::Cursor::Pointer)
                .hover(k.c.surface_raised)
                .on_press(|s: &mut App| s.wizard = Some(Wizard::Detect))
                .child(muted(k, format!("{} {}", x.game.name, x.game.version)))
                .child(rune::icon(&icons::SWITCH, 14.0).color(k.c.text_muted)),
        );
        if s.running {
            head = head.child(el().pl(8.0).child(tag(k, t!("game.running"), "success")));
        }
    }
    head = head.child(spacer());
    for (i, name) in tabs.iter().enumerate() {
        let on = sel == Some(i);
        head = head.child(
            col()
                .key(format!("tab-{i}"))
                .h(40.0)
                .px(10.0)
                .mx(2.0)
                .cursor(rune::Cursor::Pointer)
                .child(el().grow(1.0))
                .child({
                    let c = if on { theme::text_strong() } else { theme::text2() };
                    row().gap(6.0).center_y().child(rune::icon(glyphs[i], 16.0).color(c)).child(text(*name).font(if on { k.ty.ui_medium } else { k.ty.ui }).color(c))
                })
                .child(el().grow(1.0))
                .child(el().w_full().h(2.0).fill(if on { theme::accent() } else { rune::Color::TRANSPARENT }))
                .on_press(move |s: &mut App| {
                    s.screen = [Screen::Mods, Screen::Explore, Screen::Profiles, Screen::Settings][i];
                    if s.screen == Screen::Explore && s.remote.is_empty() {
                        s.load_remote();
                    }
                    if s.screen == Screen::Settings && s.installed_modules.is_empty() {
                        s.load_modules(false);
                    }
                }),
        );
    }
    let content = match s.screen {
        Screen::Mods => mods_screen(s, k),
        Screen::Explore => explore_screen(s, k),
        Screen::Profiles => profiles_screen(s, k),
        Screen::Settings => settings_screen(s, k),
    };
    // Scroll containers inset by 6 pt so 2+2 pt outer focus rings aren't clipped at the viewport edge even at fractional DPI scales.
    let mut out = col().key("shell").w_full().h_full().px(12.0).pt(4.0).pb(14.0).gap(10.0).child(head.px(6.0)).child(el().w_full().px(6.0).mt(-10.0).child(el().w_full().h(1.0).fill(theme::line()))).child(
        col().key(format!("screen-{}", sel.unwrap_or(0))).w_full().mt(-6.0).pl(6.0).pr(16.0).py(6.0).gap(10.0).child(content).scroll(ScrollSpec { stick_bottom: false }).grow(1.0).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)),
    );
    // Explore's pages stay under the list, outside its scroll.
    if s.screen == Screen::Explore && (s.remote_page > 1 || s.remote_more) {
        out = out.child(pager(s, k).px(6.0));
    }
    out.child(footer(s, k).px(6.0))
}

fn mods_screen(s: &App, k: &Kit) -> El {
    let Some(x) = &s.scan else { return muted(k, t!("job.reading_folder")) };
    let mut out = col().key("mods").w_full().gap(10.0);
    // NeoUMM's top bar: search 280 wide and Clear, then the counts.
    let failed_n = x.report.as_ref().map_or(0, |r| r.failed.len());
    let mut toolbar = row()
        .key("toolbar")
        .w_full()
        .gap(8.0)
        .center_y()
        .child(TextInput::new(&s.search).placeholder(t!("mods.search")).leading_icon(&icons::SEARCH).on_edit(|s: &mut App| &mut s.search).width(Some(240.0)).build(k));
    if !s.search.text.is_empty() {
        toolbar = toolbar.child(Button::new(t!("clear")).icon(&icons::CLOSE).variant(ButtonVariant::GhostMuted).on_press(|s: &mut App| s.search = Default::default()).build(k));
    }
    toolbar = toolbar.child(spacer());
    // Compact Vanilla UMM toggle (per-profile, Mono games only) tucked right in the toolbar.
    if x.game.runtime == neoumm_core::game::Runtime::Mono {
        let on = x.st.vanilla_umm;
        let label_text = match (on, x.vanilla_umm.as_deref()) {
            (true, Some(v)) if !v.is_empty() => format!("{} {v}", t!("vanilla_umm.badge")),
            _ => t!("vanilla_umm.badge").into(),
        };
        let pill = row()
            .key("vanilla-umm")
            .gap(6.0)
            .px(8.0)
            .py(4.0)
            .center_y()
            .radius(6.0)
            .fill(if on { k.c.warning.bg } else { rune::Color::TRANSPARENT })
            .border(1.0, if on { k.c.warning.border } else { k.c.border_weak })
            .child(switch(k, on, t!("vanilla_umm.title"), false, move |s: &mut App| {
                s.change(t!("job.switching_vanilla_umm"), move |g| {
                    ops::set_vanilla_umm(g, !on, &|| module_of(g).bootstrap(g)).map(outcome)
                });
            }))
            .child(text(label_text).font(k.ty.small_medium).color(if on { k.c.warning.fg } else { k.c.text_muted }));
        toolbar = toolbar.child(pill);
    }
    toolbar = toolbar
        .child(
            Button::new(t!("mods.install_file"))
                .icon(&icons::MANUAL)
                .on_press_tx(|_: &mut App, tx: &mut Tx| {
                    let options = rune::FileDialogOptions { title: t!("mods.install_file_title").into(), ..Default::default() }.filter(t!("kind.mod"), &["zip", "dll"]);
                    tx.open_file(options, |s: &mut App, r, _| {
                        if let Ok(Some(p)) = r {
                            s.install_files(vec![p]);
                        }
                    });
                })
                .build(k),
        )
        .child(
            Button::new(t!("refresh"))
                .icon(&icons::RELOAD)
                .on_press(|s: &mut App| {
                    if let Some(g) = s.game() {
                        s.rescan(g);
                    }
                })
                .build(k),
        )
        .child(muted(k, tn!("mods.count", x.mods.len())));
    if failed_n > 0 {
        toolbar = toolbar.child(row().gap(6.0).center_y().child(rune::icon(&icons::ERROR, 14.0).color(theme::danger())).child(text(t!("mods.failed_n", count = failed_n)).font(k.ty.small).color(theme::danger())));
    }
    out = out.child(toolbar);

    if x.game.runtime == neoumm_core::game::Runtime::Mono && x.st.vanilla_umm && x.vanilla_umm.is_none() {
        out = out.child(
            card(k, "vanilla-umm-missing").child(
                row()
                    .w_full()
                    .gap(10.0)
                    .center_y()
                    .child(tag(k, t!("vanilla_umm.badge"), "warning"))
                    .child(label(k, t!("vanilla_umm.missing")))
                    .child(spacer())
                    .child(
                        Button::new(t!("vanilla_umm.install_now"))
                            .control_size(ControlSize::Small)
                            .on_press(|s: &mut App| {
                                s.change(t!("job.installing_vanilla_umm"), |g| ops::update_vanilla_umm(g).map(outcome));
                            })
                            .build(k),
                    ),
            ),
        );
    }

    if x.pending > 0 {
        out = out.child(
            card(k, "pending").child(label(k, t!("pending.waiting", count = x.pending))),
        );
    }
    let boot = &x.boot;
    if x.game.store == "steam" && !boot.launch_option_ok(x.setup.launch_option.as_deref()) {
        let opt = boot.launch_option.clone().unwrap_or_default();
        out = out.child(
            card(k, "launch-option")
                .child(row().gap(8.0).center_y().child(tag(k, t!("launch_option.needed"), "warning")).child(label(k, t!("launch_option.where"))))
                .child(copyable(k, opt)),
        );
    }
    // Mods that didn't load last run and are still on: each can be turned off here.
    let failed: Vec<&FoundMod> = x
        .report
        .iter()
        .flat_map(|r| &r.failed)
        .filter_map(|f| x.mods.iter().find(|m| m.enabled && (m.id.eq_ignore_ascii_case(f) || m.name.eq_ignore_ascii_case(f))))
        .collect();
    if let Some(r) = x.report.as_ref().filter(|r| !failed.is_empty() && r.failed != s.failed_dismissed) {
        let c = card(k, "failed").child(
            row()
                .gap(8.0)
                .center_y()
                .child(tag(k, t!("report.loaded", loaded = r.loaded, total = r.total), "danger"))
                .child(label(k, t!("report.failed", mods = r.failed.join(", ")))),
        );
        let mut buttons = row().gap(8.0).center_y().child(muted(k, t!("report.turn_off_hint")));
        for m in failed {
            let key = m.key.clone();
            buttons = buttons.child(
                Button::new(t!("report.turn_off", name = m.name))
                    .variant(ButtonVariant::Warning)
                    .control_size(ControlSize::Small)
                    .on_press(move |s: &mut App| {
                        let key = key.clone();
                        s.change(t!("job.toggling"), move |g| ops::set_enabled(g, &key, false).map(outcome));
                    })
                    .build(k),
            );
        }
        let dismissed = r.failed.clone();
        buttons = buttons.child(
            Button::new(t!("dismiss"))
                .icon(&icons::CLOSE)
                .variant(ButtonVariant::GhostMuted)
                .control_size(ControlSize::Small)
                .on_press(move |s: &mut App| s.failed_dismissed = dismissed.clone())
                .build(k),
        );
        out = out.child(c.child(buttons));
    }

    let q = s.search.text.to_lowercase();
    let failed: Vec<String> = x.report.as_ref().map(|r| r.failed.iter().map(|f| f.to_lowercase()).collect()).unwrap_or_default();
    for kind in [ModKind::Umm, ModKind::Melon, ModKind::Plugin, ModKind::Bepinex] {
        let list: Vec<&FoundMod> = x.mods.iter().filter(|m| m.kind == kind && (q.is_empty() || m.name.to_lowercase().contains(&q) || m.id.to_lowercase().contains(&q))).collect();
        if list.is_empty() {
            continue;
        }
        let mut hdr = section(k, kind.label(), list.len());
        if x.st.vanilla_umm && kind != ModKind::Umm {
            hdr = hdr.child(tag(k, t!("vanilla_umm.not_loaded"), "warning"));
        }
        out = out.child(hdr);
        let mut group = Vec::new();
        for m in list {
            let managed = x.st.slug_of_key(&m.key);
            let version = managed.map(|i| i.version.clone()).unwrap_or(m.version.clone());
            let key = m.key.clone();
            let on = m.enabled;
            let mut r = row()
                .key(format!("mod-{}", m.key))
                .w_full()
                .py(9.0)
                .gap(10.0)
                .center_y()
                .child(switch(k, on, m.name.clone(), false, move |s: &mut App| {
                    let key = key.clone();
                    s.change(t!("job.toggling"), move |g| ops::set_enabled(g, &key, !on).map(outcome));
                }).mr(2.0))
                // NeoUMM: a mod's name is bright when it is on, muted when off.
                .child(text(m.name.clone()).font(k.ty.ui_medium).color(if on { theme::text_strong() } else { theme::text2() }))
                .child(muted(k, version));
            if let Some(i) = managed {
                r = r.child(Badge::new(if i.provider == ops::LOCAL { t!("source.manual").to_string() } else { i.provider.clone() }).build(k));
                if let Some((_, _, to)) = s.updates.iter().find(|u| u.0 == i.slug) {
                    let (slug, pid, pick) = (i.slug.clone(), i.provider.clone(), i.pick());
                    r = r.child(link(k, &icons::UPDATE, t!("mods.update_to", version = to), move |s: &mut App| {
                        s.updates.retain(|u| u.0 != slug);
                        s.install(t!("job.updating"), &pid, slug.clone(), pick.clone());
                    }));
                }
                // Picking another branch reinstalls from it; updates follow it from then on.
                if let Some((_, on, bs)) = s.branches.iter().find(|b| b.0 == i.slug) {
                    let (slug, pid, now) = (i.slug.clone(), i.provider.clone(), on.clone());
                    r = r.child(branch_picker(k, bs, on, move |s: &mut App, name| {
                        if name != now {
                            s.updates.retain(|u| u.0 != slug);
                            s.install(t!("job.switching_branch"), &pid, slug.clone(), Pick::Named(name));
                        }
                    }));
                }
            }
            if failed.contains(&m.id.to_lowercase()) || failed.contains(&m.name.to_lowercase()) {
                r = r.child(tag(k, t!("mods.failed"), "danger"));
            }
            let target = managed.map(|i| i.slug.clone()).unwrap_or(m.key.clone());
            r = r.child(spacer()).child(muted(k, m.key.clone())).child(
                Button::new(t!("remove")).icon(&icons::DELETE)
                    .on_press(move |s: &mut App| {
                        let target = target.clone();
                        s.change(t!("job.removing"), move |g| ops::uninstall(g, &target).map(outcome));
                    })
                    .build(k),
            );
            group.push(r);
        }
        out = out.child(rows(format!("group-{}", kind.label()), group));
    }
    if x.mods.is_empty() {
        out = out.child(muted(k, t!("mods.empty")));
    }
    out
}

fn explore_screen(s: &App, k: &Kit) -> El {
    let ps = s.providers();
    let enabled: Vec<_> = ps.iter().filter(|p| p.enabled).collect();
    let mut names = vec![t!("explore.all").to_string()];
    names.extend(enabled.iter().map(|p| p.name.clone()));
    let tab = s.provider_tab.min(enabled.len());
    let gv = s.scan.as_ref().map(|x| x.game.version.clone()).unwrap_or_default();
    let mut out = col().key("explore").w_full().gap(10.0).child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.explore).placeholder(t!("explore.search_enter")).leading_icon(&icons::SEARCH).on_edit(|s: &mut App| &mut s.explore).on_submit(|s: &mut App, _: &mut Tx| s.load_remote()).width(Some(280.0)).build(k))
            .child(SegmentedControl::new(&names, Some(tab)).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| {
                s.provider_tab = i;
                s.load_remote();
            }).build(k))
            .child(spacer())
            .child(Button::new(t!("refresh")).icon(&icons::RELOAD).on_press(|s: &mut App| s.load_remote()).build(k)),
    );
    for e in &s.remote_errors {
        out = out.child(text(e.clone()).font(k.ty.small).color(k.c.danger.fg).wrap());
    }
    let st = s.scan.as_ref().map(|x| &x.st);
    let mut found = Vec::new();
    for (index, m) in s.remote.iter().enumerate() {
        let installed = st.and_then(|st| st.find(&m.slug)).filter(|i| i.provider == m.provider);
        let mut badges = row().gap(6.0).center_y().child(Badge::new(format!("from {}", ps.iter().find(|p| p.id == m.provider).map_or(m.provider.as_str(), |p| p.name.as_str()))).build(k));
        if !m.compatible(&gv) {
            badges = badges.child(tag(k, t!("explore.wrong_version"), "danger"));
        }
        let (slug, pid) = (m.slug.clone(), m.provider.clone());
        // The branch picked here; else the one the installed mod follows; else the default (or the marked beta, with
        // the beta setting on). A mod without branches has none.
        let id = format!("{}/{}", m.provider, m.slug);
        let theirs = installed.and_then(|i| i.branch_of(&m.branches));
        let picked = s
            .explore_branch
            .get(&id)
            .and_then(|n| m.branches.iter().find(|b| &b.name == n))
            .or(theirs)
            .or_else(|| m.branches.iter().find(|b| if s.settings.beta { b.beta } else { b.default }))
            .or_else(|| m.branches.iter().find(|b| b.default));
        let pick = match picked {
            Some(b) => Pick::Named(b.name.clone()),
            None if s.settings.beta => Pick::Beta,
            None => Pick::Default,
        };
        let version = picked.map_or(&m.version, |b| &b.version);
        let action = match installed {
            Some(_) if picked != theirs => Button::new(t!("branch.switch")).icon(&icons::UPDATE).variant(ButtonVariant::Submit),
            Some(i) if !m.has_update(picked, &i.version) => Button::new(t!("installed")).variant(ButtonVariant::Ghost).disabled(true),
            Some(_) => Button::new(t!("update")).icon(&icons::UPDATE).variant(ButtonVariant::Submit),
            None => Button::new(t!("install")).icon(&icons::INSTALL).variant(ButtonVariant::Contrast),
        }
        .on_press(move |s: &mut App| s.install(t!("job.installing"), &pid, slug.clone(), pick.clone()))
        .build(k);
        let mut metadata = row().w_full().gap(8.0).center_y()
            .child(text(m.name.clone()).font(k.ty.ui_medium).color(theme::text_strong()).truncate())
            .child(muted(k, version.clone()).truncate());
        if !m.author.is_empty() {
            metadata = metadata.child(muted(k, format!("· {}", m.author)).truncate().grow(1.0));
        }
        let badges = badges.key(format!("badges-{id}"));
        let mut about = col().grow(1.0).min_w(0.0).gap(4.0).child(metadata);
        if !m.summary.is_empty() {
            about = about.child(muted(k, m.summary.clone()).w_full().truncate());
        }
        let mut info = row().grow(1.0).min_w(0.0).gap(10.0).center_y();
        if !m.logo.is_empty() {
            let slot = el().size(40.0, 40.0);
            info = info.child(match s.logos.get(&m.logo) {
                Some(pixels) => slot.pixels_fit(pixels, rune::SurfaceFit::Fit),
                None => slot,
            });
        }
        info = info.child(about).child(badges);
        if !m.description.is_empty() || !m.summary.is_empty() || !m.author.is_empty() {
            info = info.key(format!("details-{id}")).cursor(rune::Cursor::Pointer)
                .on_press(move |s: &mut App| s.mod_details = Some(index));
        }
        let mut header = row().w_full().gap(8.0).center_y().child(info);
        if let Some(b) = picked.filter(|_| m.branches.len() > 1) {
            header = header.child(branch_picker(k, &m.branches, &b.name, move |s: &mut App, name| drop(s.explore_branch.insert(id.clone(), name))));
        }
        found.push(header.key(format!("remote-{}-{}", m.provider, m.slug)).py(9.0)
            .child(row().w(120.0).justify_end().child(action)));
    }
    out = out.child(rows("remote", found));
    if s.remote.is_empty() && s.busy.is_empty() {
        // A game modlist.org doesn't list only gets its mods for every game, until a module or provider is added.
        let own = s.scan.as_ref().is_none_or(|x| x.game.official) || ps.iter().any(|p| p.module != "base");
        out = out.child(muted(k, if own { t!("explore.empty") } else { t!("explore.only_every_game") }));
    }
    out
}

/// Explore's page numbers: ‹ 1 … 4 5 [6] 7 8 … 12 ›. Without a page count, only the current page between the arrows.
fn pager(s: &App, k: &Kit) -> El {
    let (cur, idle) = (s.remote_page, s.busy.is_empty());
    let last = s.remote_pages.unwrap_or(cur + s.remote_more as u64).max(cur);
    // A new page starts at its top.
    let go = |n: u64| {
        move |s: &mut App, tx: &mut Tx| {
            s.go_page(n);
            tx.scroll_to_instant("screen-1", 0.0, 0.0);
        }
    };
    let num = |n: u64| {
        let b = Button::new(n.to_string()).control_size(ControlSize::Small);
        if n == cur { b.variant(ButtonVariant::Contrast) } else { b.variant(ButtonVariant::GhostMuted).disabled(!idle).on_press_tx(go(n)) }.build(k)
    };
    let mut r = row().key("pager").w_full().py(6.0).gap(4.0).center_y().child(spacer());
    r = r.child(Button::new("‹").control_size(ControlSize::Small).variant(ButtonVariant::GhostMuted).disabled(!idle || cur <= 1).on_press_tx(go(cur.saturating_sub(1).max(1))).build(k));
    if s.remote_pages.is_some() {
        let mut shown: Vec<u64> = [1, last].into_iter().chain(cur.saturating_sub(2).max(1)..=(cur + 2).min(last)).collect();
        shown.sort();
        shown.dedup();
        let mut prev = 0;
        for n in shown {
            if n > prev + 1 {
                r = r.child(muted(k, "…"));
            }
            r = r.child(num(n));
            prev = n;
        }
    } else {
        r = r.child(num(cur));
    }
    let next = cur < last || s.remote_more;
    r.child(Button::new("›").control_size(ControlSize::Small).variant(ButtonVariant::GhostMuted).disabled(!idle || !next).on_press_tx(go(cur + 1)).build(k)).child(spacer())
}

fn profiles_screen(s: &App, k: &Kit) -> El {
    let Some(x) = &s.scan else { return el() };
    let mut out = col().key("profiles").w_full().gap(10.0).child(muted(
        k,
        t!("profile.about"),
    ));
    for (name, p) in &x.st.profiles {
        let active = x.st.active_profile.as_deref() == Some(name.as_str());
        let (n1, n2) = (name.clone(), name.clone());
        let mut r = row().key(format!("profile-{name}")).w_full().gap(10.0).center_y().child(heading(k, name.clone())).child(muted(k, match &p.mods {
            Some(m) => format!("{} · {}", tn!("mods.count", m.len()), t!("profile.off", count = p.off.len())),
            None => t!("profile.off", count = p.off.len()),
        }));
        if p.vanilla_umm {
            r = r.child(tag(k, t!("vanilla_umm.badge"), "warning"));
        }
        r = r.child(spacer());
        if active {
            r = r.child(tag(k, t!("profile.active"), "success")).child(Button::new(t!("profile.update")).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                let n = n1.clone();
                s.change(t!("job.saving_profile"), move |g| ops::profile_save(g, &n).map(outcome));
            }).build(k));
        } else {
            r = r
                .child(Button::new(t!("profile.use")).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                    let n = n1.clone();
                    s.change(t!("job.switching_profile"), move |g| ops::profile_apply(g, &n, &|| module_of(g).bootstrap(g)).map(outcome));
                }).build(k))
                .child(Button::new(t!("remove")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                    let n = n2.clone();
                    s.change(t!("job.deleting_profile"), move |g| ops::profile_delete(g, &n).map(outcome));
                }).build(k));
        }
        out = out.child(card(k, format!("pc-{name}")).child(r));
    }
    out.child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.profile).placeholder(t!("profile.name")).on_edit(|s: &mut App| &mut s.profile).width(Some(200.0)).build(k))
            .child(Button::new(t!("profile.save")).on_press(|s: &mut App| {
                let name = s.profile.text.trim().to_string();
                if name.is_empty() {
                    return;
                }
                s.profile = TextEdit::new("");
                s.change(t!("job.saving_profile"), move |g| ops::profile_save(g, &name).map(outcome));
            }).build(k)),
    )
}

fn settings_screen(s: &App, k: &Kit) -> El {
    let mut out = col().key("settings").w_full().gap(12.0);
    // Game
    if let Some(x) = &s.scan {
        let boot = &x.boot;
        let runtime_status = if x.st.vanilla_umm {
            match x.vanilla_umm.as_deref() {
                Some(v) => t!("settings.vanilla_umm_installed", version = if v.is_empty() { "latest" } else { v }),
                None => t!("settings.vanilla_umm_missing").into(),
            }
        } else if x.setup.neoumm_current {
            t!("settings.neoumm_installed", version = boot.version)
        } else {
            t!("settings.neoumm_missing", version = boot.version)
        };
        let mut c = card(k, "game")
            .child(heading(k, t!("settings.game")))
            .child(label(k, x.game.root.display().to_string()))
            .child(muted(k, format!("{} {} · {:?} · {} · {}{}", x.game.name, x.game.version, x.game.platform, runtime_label(x.game.runtime), x.game.store, x.game.branch.as_deref().map(|b| format!(" ({b})")).unwrap_or_default())))
            .child(muted(k, runtime_status));
        if let Some(opt) = &boot.launch_option {
            c = c
                .child(row().gap(8.0).center_y().child(muted(k, t!("launch_option.label"))).child(if boot.launch_option_ok(x.setup.launch_option.as_deref()) { tag(k, t!("launch_option.set"), "success") } else { tag(k, t!("launch_option.not_set"), "warning") }))
                .child(copyable(k, opt.clone()));
        }
        let vanilla_mode = x.st.vanilla_umm;
        c = c.child(
            row()
                .gap(8.0)
                .child(Button::new(if vanilla_mode { t!("settings.reinstall_vanilla_umm") } else { t!("settings.reinstall") }).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                    if vanilla_mode {
                        s.change(t!("job.installing_vanilla_umm"), |g| ops::update_vanilla_umm(g).map(outcome));
                    } else {
                        s.change(t!("job.installing_runtime"), |g| neoumm_core::game::update_runtime(g, &module_of(g).bootstrap(g)).map(outcome));
                    }
                }).build(k))
                .child(Button::new(t!("settings.another_game")).variant(ButtonVariant::Ghost).control_size(ControlSize::Small).on_press(|s: &mut App| s.wizard = Some(Wizard::Detect)).build(k)),
        );
        out = out.child(c);
    }
    // Providers
    let mut pc = card(k, "providers").child(heading(k, t!("providers.title")));
    for p in s.providers() {
        let id = p.id.clone();
        let on = p.enabled;
        let from = if p.module.is_empty() { t!("providers.yours").to_string() } else { t!("providers.from_module", name = p.module) };
        let mut r = row().key(format!("prov-{}", p.id)).w_full().gap(10.0).center_y().child(switch(k, on, p.name.clone(), false, move |s: &mut App| {
            if on {
                s.settings.disabled_providers.push(id.clone());
            } else {
                s.settings.disabled_providers.retain(|x| *x != id);
            }
            s.save_settings();
            s.provider_tab = 0;
            s.remote.clear();
        })).child(label(k, p.name.clone())).child(muted(k, format!("{} · {} · {from}", p.format, p.url)));
        if p.module.is_empty() {
            let id = p.id.clone();
            r = r.child(spacer()).child(Button::new(t!("remove")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Mini).on_press(move |s: &mut App| {
                s.settings.providers.retain(|x| x.id != id);
                s.provider_tab = 0;
                s.save_settings();
            }).build(k));
        }
        pc = pc.child(r);
    }
    let formats = modules::formats(&s.game_id());
    pc = pc.child(muted(k, t!("providers.hint"))).child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.prov_id).placeholder(t!("name")).on_edit(|s: &mut App| &mut s.prov_id).width(Some(120.0)).build(k))
            .child(SegmentedControl::new(&formats, Some(s.prov_format.min(formats.len().saturating_sub(1)))).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| s.prov_format = i).build(k))
            .child(TextInput::new(&s.prov_url).placeholder("https://").on_edit(|s: &mut App| &mut s.prov_url).width(Some(220.0)).build(k))
            .child(Button::new(t!("add")).control_size(ControlSize::Small).on_press(|s: &mut App| {
                let formats = modules::formats(&s.game_id());
                let (name, url) = (s.prov_id.text.trim().to_string(), s.prov_url.text.trim().to_string());
                let id: String = name.to_lowercase().chars().filter(|c| c.is_ascii_alphanumeric() || *c == '-').collect();
                if id.is_empty() || !url.starts_with("https://") || s.providers().iter().any(|p| p.id == id) {
                    s.notice = Some((t!("providers.invalid").into(), true));
                    return;
                }
                let format = formats.get(s.prov_format).cloned().unwrap_or_else(|| provider::MODLIST.into());
                s.settings.providers.push(ProviderConfig { id, name, format, url, enabled: true, api: None, module: String::new() });
                s.save_settings();
                s.prov_id = TextEdit::new("");
                s.prov_url = TextEdit::new("https://");
            }).build(k)),
    );
    out = out.child(pc);
    // Modules
    let mut mc = card(k, "modules").child(row().w_full().center_y().child(heading(k, t!("modules.title"))).child(spacer()).child(Button::new(t!("modules.check")).variant(ButtonVariant::Ghost).control_size(ControlSize::Small).on_press(|s: &mut App| s.load_modules(true)).build(k)));
    for m in &s.installed_modules {
        let games = if m.games.is_empty() { t!("modules.every_game").to_string() } else { m.games.join(", ") };
        let mut r = row().key(format!("module-{}", m.id)).w_full().gap(10.0).center_y().child(label(k, m.name.clone())).child(muted(k, m.version.clone())).child(muted(k, format!("{games} · {}", m.description))).child(spacer());
        if m.builtin {
            r = r.child(Badge::new(t!("modules.builtin")).build(k));
        } else {
            let id = m.id.clone();
            r = r.child(Button::new(t!("remove")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Mini).on_press(move |s: &mut App| {
                match modules::remove(&id) {
                    Ok(()) => s.installed_modules.retain(|m| m.id != id),
                    Err(e) => s.notice = Some((format!("{e:#}"), true)),
                }
            }).build(k));
        }
        mc = mc.child(r);
    }
    for e in &s.available_modules {
        mc = mc.child(row().w_full().gap(10.0).center_y().child(label(k, e.name.clone())).child(muted(k, format!("{} · {}", e.version, e.description))).child(tag(k, t!("modules.available"), "info")));
    }
    mc = mc.child(label(k, t!("modules.add_title")).mt(6.0)).child(muted(k, t!("modules.add_hint"))).child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(Button::new(t!("modules.add_file")).icon(&icons::MANUAL).control_size(ControlSize::Small).on_press_tx(|_: &mut App, tx: &mut Tx| {
                let options = rune::FileDialogOptions { title: t!("modules.add_file_title").into(), ..Default::default() }.filter(t!("kind.module"), &["json"]);
                tx.open_file(options, |s: &mut App, r, _| {
                    if let Ok(Some(p)) = r {
                        load_module(s, p.display().to_string());
                    }
                });
            }).build(k))
            .child(muted(k, t!("modules.or")))
            .child(TextInput::new(&s.module_src).placeholder(t!("modules.url_placeholder")).on_edit(|s: &mut App| &mut s.module_src).width(Some(320.0)).build(k))
            .child(Button::new(t!("modules.add_url")).control_size(ControlSize::Small).on_press(|s: &mut App| {
                let src = std::mem::replace(&mut s.module_src, TextEdit::new("")).text.trim().to_string();
                load_module(s, src);
            }).build(k)),
    );
    out = out.child(mc);
    // History
    if let Some(x) = &s.scan {
        let mut hc = card(k, "history").child(heading(k, t!("history.title"))).child(muted(
            k,
            t!("history.about"),
        ));
        for tx in x.history.iter().rev().take(20) {
            let id = tx.id.clone();
            let mut r = row().key(format!("tx-{}", tx.id)).w_full().gap(10.0).center_y().child(muted(k, tx.created.replace('T', " ").trim_end_matches('Z').to_string())).child(label(k, tx.description.clone()));
            r = r.child(spacer());
            if tx.status == TxStatus::Committed {
                r = r.child(Button::new(t!("history.revert")).variant(ButtonVariant::Ghost).control_size(ControlSize::Mini).disabled(s.running).on_press(move |s: &mut App| {
                    let id = id.clone();
                    s.change(t!("job.reverting"), move |g| {
                        if g.running() {
                            anyhow::bail!("close the game first");
                        }
                        let v = journal::revert(&g.root, &id)?;
                        let c: usize = v.iter().map(|t| t.conflicts.len()).sum();
                        Ok(if c > 0 { t!("history.reverted_conflicts", count = v.len(), kept = c) } else { t!("history.reverted_n", count = v.len()) })
                    });
                }).build(k));
            } else {
                // The Mini button's 8 point padding: its text and this one end on one line.
                r = r.child(muted(k, t!("history.reverted")).pr(8.0));
            }
            hc = hc.child(r);
        }
        out = out.child(hc);
        // Logs
        let mut lc = card(k, "logs").child(heading(k, t!("tab.logs")));
        for p in module_of(&x.game).log_paths(&x.game) {
            let path = p.clone();
            lc = lc.child(row().w_full().gap(10.0).center_y().child(muted(k, p.display().to_string())).child(spacer()).child(Button::new(t!("open")).variant(ButtonVariant::Ghost).control_size(ControlSize::Mini).disabled(!p.exists()).on_press(move |_: &mut App| open_path(&path)).build(k)));
        }
        out = out.child(lc);
    }
    // Language: Auto (the system's, an empty locale), then each language.
    let languages = i18n::languages();
    let labels: Vec<&str> = std::iter::once(t!("language.auto")).chain(languages.iter().map(|l| l.1)).collect();
    let current = if s.settings.locale.is_empty() { Some(0) } else { languages.iter().position(|l| l.0 == i18n::language()).map(|i| i + 1) };
    out.child(card(k, "lang").child(heading(k, t!("language"))).child(SegmentedControl::new(&labels, current).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| {
        let id = if i == 0 { "" } else { i18n::languages()[i - 1].0 };
        i18n::set_language(id);
        s.settings.locale = id.into();
        s.save_settings();
    }).build(k)))
}

fn open_path(p: &std::path::Path) {
    let opener = if cfg!(windows) { "explorer" } else if cfg!(target_os = "macos") { "open" } else { "xdg-open" };
    let _ = std::process::Command::new(opener).arg(p).spawn();
}

fn wizard(s: &App, k: &Kit, w: Wizard) -> El {
    // Picking a game isn't setup: only moving one over to NeoUMM has steps.
    let steps = [t!("wizard.step_preview"), t!("outcome.done")];
    let at = [Wizard::Preview, Wizard::Done].iter().position(|x| *x == w);
    let mut progress = row().gap(8.0).center_y();
    for (i, st) in steps.iter().enumerate().filter(|_| at.is_some()) {
        let on = at == Some(i);
        progress = progress.child(text(format!("{}. {st}", i + 1)).font(if on { k.ty.ui_medium } else { k.ty.ui }).color(if on { k.c.text_strong } else { k.c.text_faint }));
    }
    let body = match w {
        Wizard::Detect => wizard_detect(s, k),
        Wizard::Preview => wizard_preview(s, k),
        Wizard::Done => wizard_done(s, k),
    };
    col().key("wizard").w_full().h_full().px(12.0).pt(4.0).pb(14.0).gap(12.0)
        .child(row().px(6.0).h(40.0).center_y().child(title(k)).child(muted(k, if at.is_some() { t!("wizard.setup") } else { t!("wizard.step_game") }).pl(8.0)))
        .child(el().w_full().px(6.0).mt(-12.0).child(el().w_full().h(1.0).fill(theme::line())))
        .child(progress.px(6.0))
        .child(status_bar(s, k).px(6.0))
        .child(col().key(format!("wizard-{at:?}")).w_full().mt(-6.0).pl(6.0).pr(16.0).py(6.0).gap(12.0).child(body).scroll(ScrollSpec { stick_bottom: false }).grow(1.0).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)))
}

fn runtime_label(r: neoumm_core::game::Runtime) -> &'static str {
    match r {
        neoumm_core::game::Runtime::Mono => t!("runtime.mono"),
        neoumm_core::game::Runtime::Il2cpp => t!("runtime.il2cpp"),
        neoumm_core::game::Runtime::Unknown => t!("runtime.unknown"),
    }
}

fn wizard_detect(s: &App, k: &Kit) -> El {
    let mut out = col().w_full().gap(10.0).child(label(k, t!("wizard.pick")));
    for g in &s.games {
        let g2 = g.clone();
        out = out.child(
            card(k, format!("game-{}", g.root.display()))
                .child(row().w_full().gap(10.0).center_y().child(heading(k, format!("{} {}", g.name, g.version))).child(if g.official { Badge::new(t!("wizard.official")).build(k) } else { el() }).child(muted(k, format!("{:?} · {} · {}{}", g.platform, runtime_label(g.runtime), g.store, g.branch.as_deref().map(|b| format!(" · {b}")).unwrap_or_default()))).child(spacer()).child(Button::new(t!("wizard.use_this")).variant(ButtonVariant::Contrast).control_size(ControlSize::Small).on_press(move |s: &mut App| pick_game(s, g2.clone())).build(k)))
                .child(muted(k, g.root.display().to_string())),
        );
    }
    if s.games.is_empty() && s.busy.is_empty() {
        out = out.child(muted(k, t!("wizard.none_found")));
    }
    // Typing the path also works where no file dialog (XDG portal) is available.
    out.child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.path).placeholder(t!("wizard.folder_path")).on_edit(|s: &mut App| &mut s.path).width(Some(420.0)).build(k))
            .child(Button::new(t!("open")).on_press(|s: &mut App| match neoumm_cli::open(s.path.text.trim().into()) {
                Ok(g) => pick_game(s, g),
                Err(e) => s.notice = Some((format!("{e:#}"), true)),
            }).build(k)),
    )
    .child(if s.scan.is_some() { Button::new(t!("back")).variant(ButtonVariant::Ghost).on_press(|s: &mut App| s.wizard = None).build(k) } else { el() })
}

fn pick_game(s: &mut App, g: GameInstall) {
    s.settings.games.insert(g.module.clone(), g.root.display().to_string());
    s.settings.current = g.module.clone();
    // Another game's mods, updates and branches aren't this one's.
    s.game_seq += 1;
    s.remote_seq += 1;
    s.provider_tab = 0;
    (s.remote, s.updates, s.branches) = Default::default();
    s.save_settings();
    s.wizard = Some(Wizard::Preview);
    s.scan = None;
    s.pending_tried = false;
    s.failed_dismissed.clear();
    (s.consent, s.migrated) = (false, None);
    s.rescan(g);
}

fn wizard_preview(s: &App, k: &Kit) -> El {
    let Some(x) = &s.scan else { return muted(k, t!("job.reading_folder")) };
    let p = &x.plan;
    let mut out = col().w_full().gap(10.0);
    let mut found = row().gap(6.0).center_y().child(label(k, t!("wizard.loaders")));
    for l in &x.setup.loaders {
        found = found.child(Badge::new(l.kind.clone()).build(k));
    }
    if x.setup.loaders.is_empty() {
        found = found.child(muted(k, t!("none")));
    }
    out = out.child(card(k, "where").child(heading(k, x.game.root.display().to_string())).child(found).child(muted(k, tn!("mods.count", x.mods.len()))));
    let mut changes = card(k, "steps").child(heading(k, t!("wizard.changes")));
    for st in &p.steps {
        let (what, why) = match st {
            Step::Remove { path, why } => (t!("step.remove", path = path), why),
            Step::Move { from, to, why } => (t!("step.move", from = from, to = to), why),
            Step::Restore { from, to, why } => (t!("step.restore", from = from, to = to), why),
            Step::Disable { key, why } => (t!("step.disable", key = key), why),
        };
        changes = changes.child(col().gap(2.0).child(label(k, what)).child(muted(k, why.clone())));
    }
    let boot = &x.boot;
    changes = changes.child(label(k, t!("wizard.install_runtime", version = p.runtime_version, count = boot.files.len())));
    if let Some(rid) = boot.dotnet {
        changes = changes.child(label(k, t!("wizard.install_dotnet", version = neoumm_core::dotnet::VERSION, rid = rid.as_str())));
    }
    out = out.child(changes);
    if !p.kept.is_empty() {
        out = out.child(card(k, "kept").child(heading(k, t!("wizard.kept"))).child(text(p.kept.join(", ")).font(k.ty.small).color(k.c.text_muted).wrap()));
    }
    // The plan's note about the Steam launch option is left to the last step, where it can be copied.
    out = out.child(muted(k, t!("wizard.journal")));
    if let Some(b) = &p.blocked {
        out = out.child(card(k, "blocked").child(tag(k, t!("wizard.blocked"), "danger")).child(text(b.clone()).font(k.ty.small).color(k.c.text_base).wrap()));
    }
    out.child(switch(k, s.consent, t!("wizard.consent"), true, |s: &mut App| s.consent = !s.consent)).child(
        row()
            .gap(8.0)
            .child(Button::new(t!("back")).variant(ButtonVariant::Ghost).on_press(|s: &mut App| s.wizard = Some(Wizard::Detect)).build(k))
            .child(Button::new(t!("wizard.migrate")).variant(ButtonVariant::Contrast).disabled(!s.consent || p.blocked.is_some() || s.running || !s.busy.is_empty()).on_press(|s: &mut App| {
                let Some(x) = &s.scan else { return };
                let (seq, g, plan) = (s.game_seq, x.game.clone(), x.plan.clone());
                s.job(t!("job.migrating"), move || Msg::Migrated(seq, neoumm_core::game::apply_migration(&g, &plan, &module_of(&g).bootstrap(&g)).map(|t| t.id).map_err(|e| format!("{e:#}"))));
            }).build(k))
            .child(if s.running { muted(k, t!("wizard.close_game")) } else { el() }),
    )
}

fn wizard_done(s: &App, k: &Kit) -> El {
    let mut out = col().w_full().gap(10.0).child(row().gap(8.0).center_y().child(tag(k, t!("outcome.done"), "success")).child(label(k, t!("wizard.migrated"))));
    if let Some(x) = &s.scan {
        let boot = &x.boot;
        if let Some(opt) = &boot.launch_option {
            out = out.child(
                card(k, "launch")
                    .child(label(k, t!("launch_option.where")))
                    .child(copyable(k, opt.clone()))
                    .child(if boot.launch_option_ok(x.setup.launch_option.as_deref()) { tag(k, t!("launch_option.already"), "success") } else { el() }),
            );
        }
    }
    out = out.child(muted(k, t!("wizard.after")));
    out.child(row().child(Button::new(t!("wizard.to_mods")).variant(ButtonVariant::Contrast).on_press(|s: &mut App| s.wizard = None).build(k)))
}

// ---- headless scenes ----

fn demo_scan() -> Scan {
    use neoumm_core::game::{Loader, Platform, Runtime};
    let game = GameInstall {
        module: "adofai".into(),
        name: "A Dance of Fire and Ice".into(),
        official: true,
        appid: "977950".into(),
        root: "/home/user/.local/share/Steam/steamapps/common/A Dance of Fire and Ice".into(),
        store: "steam".into(),
        branch: None,
        platform: Platform::Linux,
        version: "3.4.0".into(),
        runtime: Runtime::Mono,
        processes: vec![],
    };
    let m = |key: &str, kind, name: &str, version: &str, enabled| FoundMod { key: key.into(), kind, id: name.into(), name: name.into(), version: version.into(), enabled };
    let mods = vec![
        m("Mods/Quartz", ModKind::Umm, "Quartz", "2.1.1", true),
        m("Mods/StutterFix", ModKind::Umm, "Stutter Fix", "2.8.1", true),
        m("Mods/TUFReplay", ModKind::Umm, "TUFReplay", "1.2.2", true),
        // The mod that fails to load is made up, so a screenshot blames no real one.
        m("Mods/ExampleMod", ModKind::Umm, "Example Mod", "0.1.0", true),
        m("Mods/Overlayer", ModKind::Melon, "Overlayer", "", true),
        m("Mods/Potassium", ModKind::Melon, "Potassium", "", false),
    ];
    let inst = |slug: &str, name: &str, version: &str, provider: &str, files: &[&str]| state::Installed {
        slug: slug.into(),
        name: name.into(),
        version: version.into(),
        provider: provider.into(),
        source_url: String::new(),
        sha256: String::new(),
        loader: "umm".into(),
        files: files.iter().map(|f| f.to_string()).collect(),
        installed: String::new(),
        branch: String::new(),
        beta: false,
    };
    let mut st = state::State {
        mods: vec![inst("quartz", "Quartz", "2.1.1", "modlist", &["Mods/Quartz/Info.json"]), inst("tufreplay", "TUFReplay", "1.2.2", "tuf", &["Mods/TUFReplay/Info.json"]), inst("overlayer", "Overlayer", "5.9.1", "modlist", &["Mods/Overlayer/Overlayer.dll"])],
        ..Default::default()
    };
    st.profiles.insert("casual".into(), state::Profile { mods: Some(vec!["Mods/Overlayer".into(), "Mods/TUFReplay".into(), "Mods/JALib".into()]), ..Default::default() });
    st.profiles.insert("tournament".into(), state::Profile { mods: Some(vec!["Mods/Overlayer".into(), "Mods/TUFReplay".into()]), off: vec!["Mods/Overlayer".into()], vanilla_umm: true, ..Default::default() });
    st.active_profile = Some("casual".into());
    let plan = MigrationPlan {
        steps: vec![
            Step::Remove { path: "MelonLoader".into(), why: t!("migrate.melonloader").into() },
            Step::Remove { path: "Plugins/UMMBridge.dll".into(), why: t!("migrate.ummbridge").into() },
            Step::Move { from: "UMMMods/Quartz".into(), to: "Mods/Quartz".into(), why: t!("migrate.umm_mods").into() },
            Step::Move { from: "Mods/Overlayer.dll".into(), to: "Mods/Overlayer/Overlayer.dll".into(), why: t!("migrate.melon_folder").into() },
            Step::Disable { key: "Mods/Quartz.Bootstrap".into(), why: t!("migrate.duplicate", kept = "Mods/Quartz") },
        ],
        kept: vec!["Mods".into(), "UserLibs".into(), "UserData".into(), "Mods/StutterFix/Settings.xml".into()],
        warnings: vec![t!("migrate.launch_option", option = "./run.sh %command%")],
        blocked: None,
        runtime_version: neoumm_payload::VERSION.into(),
        launch_option: Some("./run.sh %command%".into()),
    };
    let tx = |id: &str, kind: &str, d: &str, status| Transaction { schema: 1, id: id.into(), kind: kind.into(), description: d.into(), created: "2026-11-09T13:00:00Z".into(), status, entries: vec![], conflicts: vec![] };
    let boot = module_of(&game).bootstrap(&game);
    Scan {
        setup: ExistingSetup {
            loaders: vec![Loader { kind: "melonloader".into(), detail: "0.7.3".into() }, Loader { kind: "ummbridge".into(), detail: String::new() }],
            mods: mods.clone(),
            duplicates: vec![],
            neoumm_current: true,
            launch_option: Some("./run.sh %command%".into()),
        },
        plan,
        boot,
        mods,
        st,
        report: Some(LoadReport { loaded: 4, total: 5, failed: vec!["Example Mod".into()] }),
        history: vec![tx("1-migrate", "migrate", "Move the existing mod setup to NeoUMM", TxStatus::Committed), tx("2-install", "install", "Install TUFReplay 1.2.2", TxStatus::Committed)],
        pending: 0,
        running: false,
        runtime: Some("26.0.0".into()),
        vanilla_umm: None,
        game,
    }
}

fn demo_remote() -> Vec<RemoteMod> {
    let r = |p: &str, slug: &str, name: &str, v: &str, author: &str, summary: &str, gv: &[&str]| RemoteMod {
        provider: p.into(),
        slug: slug.into(),
        name: name.into(),
        version: v.into(),
        summary: summary.into(),
        description: summary.into(),
        logo: String::new(),
        author: author.into(),
        downloads: 0,
        deps: vec![],
        loaders: vec![],
        game_versions: gv.iter().map(|s| s.to_string()).collect(),
        page_url: String::new(),
        branches: if slug == "quartz" { ["main", "alpha"].iter().map(|n| Branch { name: n.to_string(), version: v.into(), default: *n == "main", synced: *n == "alpha", beta: *n == "alpha" }).collect() } else { Vec::new() },
        deprecated_after: None,
        download_url: String::new(),
        sha256: None,
    };
    vec![
        r("modlist", "overlayer", "Overlayer", "5.9.1", "modlist.org", "Display everything as you wish.", &[]),
        r("modlist", "quartz", "Quartz", "2.1.1", "koren", "All-in-one quality-of-life mod.", &["3.4.0"]),
        r("modlist", "adofai-fmod", "ADOFAI Fmod", "1.0.3", "", "FMOD audio for older builds.", &["2.8.1"]),
        r("tuf", "tufreplay", "TUFReplay", "1.2.2", "Impl", "Records your runs and replays them.", &[]),
    ]
}

/// The demo scenes are Korean unless NEOUMM_SCENE_LANG names another language.
fn scene_language() {
    i18n::set_language(&std::env::var("NEOUMM_SCENE_LANG").unwrap_or_else(|_| "ko".into()));
}

fn scene(s: &mut App, screen: Screen) {
    scene_language();
    s.scan = Some(demo_scan());
    s.screen = screen;
    // Long enough to scroll.
    s.remote = (0..4).flat_map(|i| demo_remote().into_iter().map(move |mut m| { m.slug = format!("{}-{i}", m.slug); m })).collect();
    (s.remote_page, s.remote_more, s.remote_pages) = (6, true, Some(12));
    s.updates = vec![("quartz".into(), "2.1.1".into(), "2.2.0".into())];
    s.branches = demo_remote().into_iter().filter(|m| !m.branches.is_empty()).map(|m| (m.slug, "main".into(), m.branches)).collect();
    s.installed_modules = modules::installed();
}

type SceneEntry = (&'static str, fn(&mut App));
const SCENES: &[SceneEntry] = &[
    ("wizard", |s| {
        scene_language();
        let other = GameInstall { module: "hollowknight".into(), name: "Hollow Knight".into(), official: false, appid: "367520".into(), root: "/home/user/.local/share/Steam/steamapps/common/Hollow Knight".into(), version: "1.5.78".into(), ..demo_scan().game };
        s.games = vec![demo_scan().game, other];
        s.wizard = Some(Wizard::Detect);
    }),
    ("preview", |s| {
        scene_language();
        s.scan = Some(demo_scan());
        s.consent = true;
        s.wizard = Some(Wizard::Preview);
    }),
    ("done", |s| {
        scene_language();
        let mut x = demo_scan();
        x.setup.launch_option = None;
        s.scan = Some(x);
        s.wizard = Some(Wizard::Done);
    }),
    ("mods", |s| scene(s, Screen::Mods)),
    ("explore", |s| scene(s, Screen::Explore)),
    ("profiles", |s| scene(s, Screen::Profiles)),
    ("settings", |s| scene(s, Screen::Settings)),
    ("english", |s| {
        scene(s, Screen::Mods);
        i18n::set_language("en");
    }),
    ("chinese", |s| {
        scene(s, Screen::Settings);
        i18n::set_language("zh-CN");
    }),
];

fn fonts() -> &'static [&'static [u8]] {
    static F: OnceLock<Vec<&'static [u8]>> = OnceLock::new();
    F.get_or_init(|| ["UnityModManager/Pretendard-Regular.otf", "UnityModManager/Pretendard-SemiBold.otf", "UnityModManager/NotoSansSC-Regular.otf", "UnityModManager/NotoSansSC-Medium.otf"].iter().filter_map(|f| neoumm_payload::file(f)).collect())
}

fn main() {
    // The copy in a game folder, run by the in-game NeoUMM: the command line, no window.
    if std::env::args().any(|a| a == "--cli") {
        if let Err(e) = neoumm_cli::run() {
            eprintln!("Error: {e:#}");
            std::process::exit(1);
        }
        return;
    }
    #[cfg(windows)]
    if let Some(code) = win::restart_under_wine_without_d3d12() {
        std::process::exit(code);
    }
    let run = std::panic::catch_unwind(|| {
        // NeoUMM's scroll bars are always shown, whatever the system's overlay preference.
        let mut argv: Vec<String> = std::env::args().skip(1).collect();
        if !argv.iter().any(|a| a == "--scroll-bars") {
            argv.extend(["--scroll-bars".into(), "always".into()]);
        }
        rune::App::new(AppSpec {
            scenes: SCENES,
            fonts: fonts(),
            // Pretendard has no Chinese: Noto Sans SC, as in the in-game window, instead of whatever the system has.
            families: ("Pretendard, Noto Sans SC", "ui-monospace"),
            setup: Some(setup),
            poll: Some(poll),
            min_size: Some((760.0, 520.0)),
            ..AppSpec::new("NeoUMM Installer", (980.0, 680.0), init, view)
        })
        .args(argv)
        .run()
    });
    if let Err(e) = run {
        // The window couldn't start (a GPU or driver problem): say so instead of vanishing.
        let why = e.downcast_ref::<String>().cloned().or_else(|| e.downcast_ref::<&str>().map(|s| s.to_string())).unwrap_or_default();
        let msg = format!("{}\n\n{why}\n\n{}", t!("window.failed"), t!("window.use_cli"));
        eprintln!("{msg}");
        #[cfg(windows)]
        win::error_box(&msg);
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn explore_badges_stay_clear_of_branch_picker() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Explore);
        let m = &mut s.remote[1];
        m.name = "ADOFAI Renderer".into();
        m.author = "ADOFAI Editor Forum, kyulio, square3ang +2".into();
        m.summary = "Lossless, stutter-free, and high-quality video rendering for ADOFAI. ".repeat(5);
        m.logo = "test".into();
        let mut rt = rune::Runtime::new(s, view, (960.0, 720.0), rune::Env::new(false, 1.0));
        rt.frame(0.0);
        let [x, y, width, height] = rt.presented("details-modlist/quartz-0").unwrap().0;
        assert!(height <= 44.0, "expected two lines, got {height} pt");
        let [bx, by, bw, bh] = rt.presented("badges-modlist/quartz-0").unwrap().0;
        assert!((by + bh / 2.0 - y - height / 2.0).abs() <= 0.5);
        assert!(bw > 0.0 && bx + bw <= x + width + 0.5);
    }

    #[test]
    fn explore_opens_description_dialog_without_moving_rows() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Explore);
        let m = &mut s.remote[0];
        m.description = "# Title\n\n**First** line\n\n- Second line".into();
        m.logo = "test".into();
        let key = format!("{}/{}", m.provider, m.slug);
        let pixels = rune::Pixels::new();
        pixels.set(1, 1, vec![255; 4]);
        s.logos.insert(m.logo.clone(), pixels);
        let mut rt = rune::Runtime::new(s, view, (1200.0, 800.0), rune::Env::new(false, 1.0));
        rt.frame(0.0);
        let before = rt.presented("remote-modlist-quartz-0").unwrap().0;
        rt.click(&format!("details-{key}"));
        assert_eq!(rt.state.mod_details, Some(0));
        rt.frame(0.0);
        assert!(rt.presented("mod-description").unwrap().0[3] > 0.0);
        assert_eq!(rt.presented("remote-modlist-quartz-0").unwrap().0, before);
        rt.click("close");
        assert!(rt.state.mod_details.is_none());
        rt.state.remote[0].description = "Long description\n\n".repeat(100);
        rt.frame(0.0);
        rt.click(&format!("details-{key}"));
        assert_eq!(rt.state.mod_details, Some(0));
        rt.frame(0.0);
        let [_, y, _, height] = rt.presented("mod-description").unwrap().0;
        assert!(height > 0.0 && y >= 0.0 && y + height <= 800.0);
    }

    #[test]
    fn first_scan_checks_installed_mods_and_reports_provider_failure() {
        let mut s = init();
        let mut scan = demo_scan();
        scan.st.mods.truncate(1);
        scan.st.mods[0].provider = "offline".into();
        s.settings.providers = vec![ProviderConfig {
            id: "offline".into(), name: "Offline".into(), format: provider::MODLIST.into(),
            url: "http://invalid.test".into(), enabled: true, api: None, module: String::new(),
        }];
        s.tx.send(Msg::Scanned(s.scan_seq, Box::new(scan))).unwrap();
        poll(&mut s, 0.0, &mut Tx::default());
        // The first poll can also consume the worker's reply.
        if !s.busy.is_empty() {
            let reply = s.rx.recv_timeout(Duration::from_secs(5)).unwrap();
            s.tx.send(reply).unwrap();
            poll(&mut s, 0.0, &mut Tx::default());
        }
        assert!(matches!(s.notice, Some((msg, true)) if msg.contains("Offline") && msg.contains("non-HTTPS")));
    }

    /// Every scene builds in both themes and both languages (no GPU needed).
    #[test]
    fn every_scene_builds() {
        for (name, setup) in SCENES {
            for dark in [false, true] {
                let mut s = init();
                s.demo = true;
                setup(&mut s);
                for (id, _) in i18n::languages() {
                    i18n::set_language(id);
                    let _ = page(&s, kit(dark));
                }
                assert!(s.scan.is_some() || !s.games.is_empty(), "{name}");
            }
        }
        // Also verify Mods & Settings screens with Vanilla UMM mode active (installed and missing).
        for installed in [Some("0.34.0".to_string()), None] {
            for screen in [Screen::Mods, Screen::Settings] {
                let mut s = init();
                s.demo = true;
                scene(&mut s, screen);
                if let Some(x) = s.scan.as_mut() {
                    x.st.vanilla_umm = true;
                    x.vanilla_umm = installed.clone();
                }
                for (id, _) in i18n::languages() {
                    i18n::set_language(id);
                    let _ = page(&s, kit(true));
                }
            }
        }
    }
}
