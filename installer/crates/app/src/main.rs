//! The NeoUMM installer app. A thin layer over neoumm-core: every change goes through the same functions as the
//! CLI. Work that touches the network or the disk runs on a thread and wakes the window when it is done.
//!
//! Headless: `neoumm-installer --snap out.png --scene mods` (scenes: wizard, preview, mods, explore, profiles,
//! history, settings) renders a screen with sample data.

#![cfg_attr(windows, windows_subsystem = "windows")]

mod icons;
#[cfg(windows)]
mod win;

use neoumm_core::fsx::display_path;
use neoumm_core::game::{BootstrapPlan, ExistingSetup, GameInstall, GameModule, LoadReport, MigrationPlan, Step};
use neoumm_core::journal::{Transaction, TxStatus};
use neoumm_core::layout::{FoundMod, ModKind};
use neoumm_core::modules::{IndexEntry, Module};
use neoumm_core::ops::{InstallProgress, Outcome};
use neoumm_core::provider::{Branch, Pick, ProviderConfig, RemoteMod};
use neoumm_core::settings::Settings;
use neoumm_core::{journal, layout, modules, ops, pending, provider, settings, state};
use rune::{AppSpec, Cx, El, ScrollSpec, TextEdit, Tx, Waker, col, el, row, text};
use rune_kit::ScrollBar as _;
use rune_kit::{Badge, Button, ButtonVariant, ControlSize, Kit, SegmentedControl, TextInput};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};

/// Korean or English, by the language setting; the same switch the game module's migration text follows.
use neoumm_core::{i18n, t, tn};


#[derive(Clone, Copy, PartialEq)]
enum Screen {
    Mods,
    Explore,
    Profiles,
    History,
    Settings,
}

enum Confirm {
    Remove(String, String),
    Apply(String),
    DeleteProfile(String),
    Revert(String, String),
}

#[derive(Clone, Copy, PartialEq)]
enum Wizard {
    Detect,
    Preview,
    Done,
}

enum Transfer {
    Active(InstallProgress),
    Complete(Instant, bool),
    Failed(Pick),
}

#[derive(Clone, Copy, Default)]
enum UpdateStatus {
    #[default]
    Idle,
    Checking,
    Downloading(Option<u8>),
    Current(Instant),
    Failed,
}

/// What a background job hands back.
enum Msg {
    Job(u64, Box<Msg>),
    Detected(Vec<GameInstall>),
    Scanned(u64, bool, Box<Scan>),
    /// A page of mods, errors, whether a next page exists, and how many pages there are (when known).
    Remote(u64, Vec<RemoteMod>, Vec<String>, bool, Option<u64>),
    Logo(u64, String, rune::Pixels),
    Updates(u64, bool, ops::ModCheck),
    Modules(Vec<Module>, Vec<IndexEntry>),
    Running(bool),
    /// The game's queue changed outside the app (the in-game Explore, or the game applying it as it starts).
    Queue,
    Progress(u64, String, InstallProgress),
    Installed(u64, String, Pick, Result<(String, bool), String>),
    Done(Result<String, String>),
    Migrated(u64, Result<String, String>),
    /// The release check at the start: the version this installer was replaced with, if any.
    SelfUpdated(Result<Option<String>, String>),
    ReleaseDownload(Option<u8>),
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
    game_search: TextEdit,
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
    mod_check: UpdateStatus,
    release_check: UpdateStatus,
    transfers: std::collections::HashMap<String, Transfer>,
    confirm: Option<Confirm>,
    expanded: Option<String>,
    advanced: bool,
    branches: std::collections::HashMap<String, Vec<Branch>>,
    picked_branch: std::collections::HashMap<String, String>,
    open_branch: Option<String>,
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
    notice_until: Option<std::time::Instant>,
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
        game_search: TextEdit::new(""),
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
        mod_check: UpdateStatus::Idle,
        release_check: UpdateStatus::Idle,
        transfers: Default::default(),
        confirm: None,
        expanded: None,
        advanced: false,
        branches: Default::default(),
        picked_branch: Default::default(),
        open_branch: None,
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
        notice_until: None,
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
        self.scan_game(g, false);
    }

    fn reload_local(&mut self) {
        if self.busy.is_empty() && self.wizard.is_none() && self.confirm.is_none() && self.mod_details.is_none()
            && let Some(g) = self.game() {
            self.scan_game(g, true);
        }
    }

    fn scan_game(&mut self, g: GameInstall, local_only: bool) {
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
            Msg::Scanned(seq, local_only, Box::new(Scan {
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
        let id = format!("{provider}/{slug}");
        if matches!(self.transfers.get(&id), Some(Transfer::Active(_))) {
            return;
        }
        let Some(g) = self.game() else { return };
        let Some(p) = self.providers().into_iter().find(|p| p.id == provider) else { return };
        self.picked_branch.remove(&id);
        self.transfers.insert(id.clone(), Transfer::Active(InstallProgress::Downloading(None)));
        let (seq, tx, wake) = (self.game_seq, self.tx.clone(), self.waker.clone());
        self.job(label, move || {
            let result = ops::install_with_progress(&g, &p, &slug, &branch, |progress| {
                let _ = tx.send(Msg::Progress(seq, id.clone(), progress));
                if let Some(w) = &wake { w(); }
            }).map(|items| {
                let queued = items.iter().any(|(_, o)| *o == Outcome::Pending);
                let message = items.into_iter().map(|(n, o)| format!("{n}: {}", outcome(o))).collect::<Vec<_>>().join(", ");
                (message, queued)
            }).map_err(|e| format!("{e:#}"));
            Msg::Installed(seq, id, branch, result)
        });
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
    check_release(s);
}

fn check_release(s: &mut App) {
    s.release_check = UpdateStatus::Checking;
    let (tx, wake) = (s.tx.clone(), s.waker.clone());
    s.job(t!("job.checking_release"), move || {
        neoumm_core::release::clean_old();
        let report = |percent| {
            let _ = tx.send(Msg::ReleaseDownload(percent));
            if let Some(w) = &wake { w(); }
        };
        let r = neoumm_core::release::latest().and_then(|r| {
            if !r.newer_than(neoumm_cli::RUNTIME_VERSION) { return Ok(None); }
            report(None);
            r.install_with_progress(|p| report(Some(p)))?;
            Ok(Some(r.version))
        });
        Msg::SelfUpdated(r.map_err(|e| format!("{e:#}")))
    });
}

fn notify(s: &mut App, tx: &mut Tx, message: String) {
    let duration = Duration::from_secs(4);
    s.notice = Some((message, false));
    s.notice_until = Some(std::time::Instant::now() + duration);
    tx.wake_after(duration);
}

fn poll(s: &mut App, _: f64, tx: &mut Tx) -> bool {
    let before = s.transfers.len();
    s.transfers.retain(|_, state| !matches!(state, Transfer::Complete(until, _) if *until <= Instant::now()));
    let mut changed = before != s.transfers.len();
    if matches!(s.mod_check, UpdateStatus::Current(until) if Instant::now() >= until) {
        s.mod_check = UpdateStatus::Idle;
        changed = true;
    }
    if s.notice_until.is_some_and(|until| std::time::Instant::now() >= until) {
        s.notice_until = None;
        if matches!(s.notice, Some((_, false))) {
            s.notice = None;
            changed = true;
        }
    }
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
            Msg::Scanned(seq, local_only, x) => {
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
                if local_only {
                    s.updates.retain(|(slug, version, _)| x.st.mods.iter().any(|i| i.slug == *slug && i.version == *version));
                    s.scan = Some(*x);
                    continue;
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
            Msg::ReleaseDownload(percent) => s.release_check = UpdateStatus::Downloading(percent),
            Msg::SelfUpdated(r) => {
                s.release_check = UpdateStatus::Idle;
                match r {
                    Ok(Some(v)) => {
                        s.notice_until = None;
                        s.notice = Some((t!("release.updated", version = v), false));
                    }
                    Ok(None) => {}
                    Err(e) => {
                        s.release_check = UpdateStatus::Failed;
                        eprintln!("release check: {e}");
                    }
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
                s.mod_check = if !check.errors.is_empty() {
                    s.notice = Some((check.errors.join("\n"), true));
                    UpdateStatus::Failed
                } else if check.updates.is_empty() {
                    if manual { notify(s, tx, t!("updates.none").into()); }
                    let duration = Duration::from_secs(2);
                    tx.wake_after(duration);
                    UpdateStatus::Current(Instant::now() + duration)
                } else {
                    UpdateStatus::Idle
                };
                s.updates = check.updates.into_iter().map(|(i, to)| (i.slug, i.version, to)).collect();
                s.branches = check.branches.into_iter().map(|(i, _, branches)| (format!("{}/{}", i.provider, i.slug), branches)).collect();
            }
            Msg::Modules(m, a) => {
                s.installed_modules = m;
                s.available_modules = a;
            }
            Msg::Progress(seq, id, progress) => {
                if seq == s.game_seq {
                    s.transfers.insert(id, Transfer::Active(progress));
                }
            }
            Msg::Installed(seq, id, branch, result) => {
                if seq != s.game_seq { continue; }
                let state = match result {
                    Ok((message, queued)) => {
                        notify(s, tx, message);
                        let duration = Duration::from_millis(1500);
                        tx.wake_after(duration);
                        Transfer::Complete(Instant::now() + duration, queued)
                    }
                    Err(e) => {
                        s.notice = Some((e, true));
                        Transfer::Failed(branch)
                    }
                };
                s.transfers.insert(id, state);
                if let Some(g) = s.game() { s.rescan(g); }
            }
            Msg::Done(r) => {
                match r {
                    Ok(m) => notify(s, tx, m),
                    Err(e) => s.notice = Some((e, true)),
                }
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
    pub fn text2() -> Color { rgb(0xB0BBC4) }
    pub fn text3() -> Color { rgb(0x91A0AA) }
    pub fn accent() -> Color { rgb(0x79E4B8) }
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
        // Pretendard: 14 body, 13 small, 16 section; strong is the SemiBold face.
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
        size(&mut t.body_medium, 16.0, 600.0);
        size(&mut t.text_xsmall_medium, 13.0, 600.0);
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
    let font = rune::tok::TextStyle { size: 21.0, ..k.ty.body_medium };
    row().center_y().child(text("Neo").font(font).color(theme::accent())).child(text("UMM").font(font).color(theme::text_strong()))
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
fn card(k: &Kit, key: impl rune::IntoMemoKey) -> El {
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
fn rows(key: impl rune::IntoMemoKey, items: Vec<El>) -> El {
    let mut c = col().key(key).w_full();
    for (i, r) in items.into_iter().enumerate() {
        if i > 0 {
            c = c.child(el().w_full().h(1.0).fill(theme::line()));
        }
        c = c.child(r);
    }
    c
}

fn update_ring(k: &Kit, percent: Option<u8>) -> El {
    let color = theme::accent();
    let ring = match percent {
        Some(p) => rune_kit::ProgressCircle::new(p as f32 / 100.0).size(16.0).thickness(1.5)
            .color(color).label(t!("job.downloading")).build(k),
        None => rune_kit::Loader::new().size(16.0).color(color).build(k),
    };
    ring.child(rune::icon(&icons::UPDATE_ARROW, 16.0).color(color).absolute(0.0, 0.0))
}

fn transfer_status(s: &App, k: &Kit, provider: &str, slug: &str) -> Option<El> {
    let id = format!("{provider}/{slug}");
    let color = theme::accent();
    let (icon, label) = match s.transfers.get(&id)? {
        Transfer::Active(InstallProgress::Downloading(p)) =>
            (update_ring(k, *p), p.map_or_else(|| t!("job.downloading").to_string(), |v| format!("{v}%"))),
        Transfer::Active(InstallProgress::Installing) => (update_ring(k, None), t!("job.installing").to_string()),
        Transfer::Complete(_, queued) => (
            rune::icon(&icons::CHECK, 16.0).color(color),
            if *queued { t!("install.queued") } else { t!("outcome.done") }.to_string(),
        ),
        Transfer::Failed(pick) => {
            let (pid, slug, pick) = (provider.to_owned(), slug.to_owned(), pick.clone());
            return Some(Button::new(t!("install.retry")).icon(&icons::ERROR).variant(ButtonVariant::Danger)
                .on_press(move |s: &mut App| s.install(t!("job.installing"), &pid, slug.clone(), pick.clone()))
                .build(k).key(format!("retry-{id}")));
        }
    };
    Some(row().key(format!("progress-{id}")).center_y().gap(6.0).child(icon)
        .child(text(label).font(k.ty.ui_medium).color(color)))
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
        .hover(theme::control_hover())
        .cursor(rune::Cursor::Pointer)
        .on_press(move |a: &mut App, tx: &mut Tx| {
            tx.copy(copy.clone());
            notify(a, tx, t!("copied").into());
        })
        .child(rune::icon(&icons::COPY, 16.0).color(k.c.text_muted));
    row().w_full().gap(6.0).center_y().min_w(0.0).child(text(s).font(k.ty.mono).color(k.c.text_strong).selectable(true).wrap().shrink().min_w(0.0)).child(icon)
}

fn check_updates(s: &mut App, manual: bool) {
    let Some(scan) = &s.scan else { return };
    if !manual && scan.st.mods.is_empty() {
        s.mod_check = UpdateStatus::Idle;
        s.updates.clear();
        s.branches.clear();
        return;
    }
    let (g, mods, ps, seq) = (scan.game.clone(), scan.st.mods.clone(), s.providers(), s.scan_seq);
    s.mod_check = UpdateStatus::Checking;
    s.job(t!("job.checking_updates"), move || Msg::Updates(seq, manual, ops::check_mods(&g, &ps, &mods)));
}

/// The trigger shows the installed version; the menu shows each branch's latest release.
fn branch_picker(s: &App, k: &Kit, layers: &mut Vec<El>, key: String, id: String, branches: &[Branch], current: (&Branch, &str)) -> El {
    let (on, version) = current;
    let options = branches.iter().map(|b| {
        let label = if b.version.is_empty() { b.name.clone() } else { format!("{}   {}", b.name, b.version) };
        rune_kit::SelectOption::new(&b.name, label)
    });
    let open = s.open_branch.as_ref() == Some(&key);
    rune_kit::Select::options(key.clone(), options).menu_width(224.0)
        .label(t!("branch")).current(Some(&on.name)).current_label(Some(if version.is_empty() { &on.name } else { version }))
        .control_size(ControlSize::Small).disabled(matches!(s.transfers.get(&id), Some(Transfer::Active(_))))
        .open(open).on_toggle(move |s: &mut App| s.open_branch = (!open).then(|| key.clone()))
        .on_close(|s: &mut App| s.open_branch = None)
        .on_choose(move |s: &mut App, name, _| {
            s.open_branch = None;
            if matches!(s.transfers.get(&id), Some(Transfer::Failed(_))) {
                s.transfers.remove(&id);
            }
            s.picked_branch.insert(id.clone(), name.to_owned());
        }).build(k, layers)
}

fn footer(s: &App, k: &Kit) -> El {
    let mut r = row().key("footer").w_full().gap(12.0).center_y();
    if !s.busy.is_empty() || s.notice.is_some() {
        r = r.child(status_bar(s, k).grow(1.0).min_w(0.0));
    } else {
        if let Some(name) = s.scan.as_ref().and_then(|x| x.st.active_profile.as_ref()) {
            r = r.child(Button::new(name.clone()).icon(&icons::PROFILES).variant(ButtonVariant::Ghost)
                .on_press(|s: &mut App| s.screen = Screen::Profiles).build(k).key("active-profile"));
        }
        r = r.child(spacer());
    }
    if s.scan.is_some() {
        r = r.child(if s.running { tag(k, t!("game.running"), "success") } else { launch_actions(s, k) });
    }
    col().w_full().gap(9.0).child(el().w_full().h(1.0).fill(theme::line())).child(r)
}

fn launch_actions(s: &App, k: &Kit) -> El {
    row().gap(8.0).center_y()
            .child(
                Button::new(t!("play.vanilla")).variant(ButtonVariant::GhostMuted)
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
                    .build(k).key("launch"),
            )
}

fn on_key(s: &mut App, ev: &rune::KeyEvent, tx: &mut Tx) -> bool {
    if ev.key != rune::Key::Function(5) || ev.mods != Default::default() {
        return false;
    }
    if !tx.key_repeat() {
        s.reload_local();
    }
    true
}

fn view(s: &App, cx: &mut Cx<App>) -> El {
    let k = kit(cx.system_dark());
    cx.focus_ring(2.0, 2.0, k.c.border_focus);
    page(s, k)
}

fn page(s: &App, k: &Kit) -> El {
    let mut layers = Vec::new();
    let body = match s.wizard {
        Some(w) => wizard(s, k, w),
        None => shell(s, k, &mut layers),
    };
    let mut root = col().key("page").w_full().h_full().fill(k.c.page).child(body);
    // A zip or DLL dropped on the window installs, as "Install from file" does.
    if s.wizard.is_none() && s.scan.is_some() && s.confirm.is_none() {
        root = root.on_drop_files(|s: &mut App, files: &[std::path::PathBuf], _: &mut Tx| s.install_files(files.to_vec())).accepts_extensions(&["zip", "dll"]);
    }
    if let Some(action) = &s.confirm {
        confirmation(s, k, action).build(k, &mut layers);
    }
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
        r = r.child(text(m.clone()).font(k.ty.small).color(if *err { k.c.danger.fg } else { k.c.text_base }).wrap().shrink().min_w(0.0));
        r = r.child(rune_kit::IconButton::new(&icons::CLOSE).label(t!("dismiss")).variant(rune_kit::IconButtonVariant::Ghost)
            .on_press(|s: &mut App| s.notice = None).build(k).key("dismiss-notice"));
    }
    r
}

fn update_button(s: &App, k: &Kit) -> El {
    use UpdateStatus::*;
    let button = match (s.release_check, s.mod_check) {
        (Downloading(p), _) => {
            let label = p.map_or_else(|| t!("job.downloading").to_string(), |v| format!("NeoUMM {v}%"));
            Button::new(label).leading(update_ring(k, p))
        }
        (Checking, _) | (_, Checking) => Button::new(t!("job.checking_updates")).leading(update_ring(k, None)),
        (Failed, _) | (_, Failed) => Button::new(t!("install.retry")).leading(rune::icon(&icons::ERROR, 16.0).color(k.c.danger.fg)),
        (_, Current(_)) => Button::new(t!("updates.check")).leading(rune::icon(&icons::CHECK, 16.0).color(theme::accent())),
        _ if !s.updates.is_empty() => Button::new(tn!("updates.count", s.updates.len())).icon(&icons::UPDATE),
        _ => Button::new(t!("updates.check")).icon(&icons::UPDATE),
    };
    button.variant(ButtonVariant::GhostMuted)
        .disabled(s.scan.is_none() || !s.busy.is_empty())
        .on_press(|s: &mut App| {
            if matches!(s.release_check, Failed) {
                check_release(s);
                if !matches!(s.mod_check, Failed) { return; }
            }
            check_updates(s, true);
        }).build(k).key("check-updates")
}

fn shell(s: &App, k: &Kit, layers: &mut Vec<El>) -> El {
    let tabs = [t!("tab.mods"), t!("tab.explore"), t!("tab.profiles"), t!("history.title"), t!("tab.settings")];
    let glyphs = [&icons::MODS, &icons::EXPLORE, &icons::PROFILES, &icons::HISTORY, &icons::SETTINGS];
    let screens = [Screen::Mods, Screen::Explore, Screen::Profiles, Screen::History, Screen::Settings];
    let sel = screens.iter().position(|x| *x == s.screen);
    let mut head = row().key("head").w_full().h(54.0).gap(12.0).center_y().child(title(k));
    if let Some(x) = &s.scan {
        // The game in use, and the way to another one.
        head = head.child(el().w(1.0).h(22.0).fill(theme::line_strong())).child(
            row()
                .key("switch-game")
                .role("button")
                .label(t!("settings.another_game"))
                .focusable(true)
                .px(8.0)
                .py(6.0)
                .gap(10.0)
                .shrink().min_w(0.0)
                .radius(6.0)
                .center_y()
                .cursor(rune::Cursor::Pointer)
                .hover(theme::control())
                .on_press(choose_game)
                .child(heading(k, x.game.name.clone()).truncate().shrink().min_w(0.0))
                .child(muted(k, x.game.version.clone()))
                .child(rune::icon(&icons::SWITCH, 18.0).color(theme::accent())),
        );
    }
    let mut nav = row().key("tabs").w_full().center_y().gap(4.0);
    for (i, name) in tabs.iter().enumerate() {
        let on = sel == Some(i);
        let c = if on { theme::accent() } else { theme::text2() };
        nav = nav.child(
            row().center_y().gap(6.0)
                .key(format!("tab-{i}"))
                .role("button").label(*name).focusable(true)
                .h(34.0).px(12.0)
                .radius(6.0)
                .fill(if on { k.c.success.bg } else { rune::Color::TRANSPARENT })
                .hover(if on { k.c.success.bg } else { theme::control() })
                .cursor(rune::Cursor::Pointer)
                .child(rune::icon(glyphs[i], 16.0).color(c))
                .child(text(*name).font(k.ty.ui_medium).color(c))
                .on_press(move |s: &mut App| {
                    s.screen = screens[i];
                    s.open_branch = None;
                    if s.screen == Screen::Explore && s.remote.is_empty() {
                        s.load_remote();
                    }
                    if s.screen == Screen::Settings && s.advanced && s.installed_modules.is_empty() {
                        s.load_modules(false);
                    }
                }),
        );
    }
    nav = nav.child(spacer()).child(update_button(s, k));
    let mut head = col().w_full().child(head).child(nav);
    if let Some(x) = &s.scan {
        let tools = match s.screen {
            Screen::Mods => Some(mods_toolbar(s, x, k)),
            Screen::Explore => Some(explore_toolbar(s, k)),
            Screen::Profiles => Some(profile_toolbar(s, x, k)),
            _ => None,
        };
        if let Some(tools) = tools {
            head = head.child(tools.mt(14.0));
        }
    }
    let content = match s.screen {
        Screen::Mods => mods_screen(s, k, layers),
        Screen::Explore => explore_screen(s, k, layers),
        Screen::Profiles => profiles_screen(s, k),
        Screen::History => history_screen(s, k),
        Screen::Settings => settings_screen(s, k),
    };
    // Scroll containers inset by 6 pt so 2+2 pt outer focus rings aren't clipped at the viewport edge even at fractional DPI scales.
    let mut out = col().key("shell").w_full().h_full().px(14.0).pb(10.0).gap(10.0).child(head.px(6.0)).child(
        col().key(format!("screen-{}", sel.unwrap_or(0))).w_full().pl(6.0).pr(10.0).py(6.0).gap(10.0).child(content).scroll(ScrollSpec { stick_bottom: false }).grow(1.0).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)),
    );
    // Explore's pages stay under the list, outside its scroll.
    if s.screen == Screen::Explore && (s.remote_page > 1 || s.remote_more) {
        out = out.child(pager(s, k).px(6.0));
    }
    out.child(footer(s, k).px(6.0))
}

fn open_path(path: &std::path::Path) -> std::io::Result<()> {
    let opener = if cfg!(windows) { "explorer" } else if cfg!(target_os = "macos") { "open" } else { "xdg-open" };
    std::process::Command::new(opener).arg(path).spawn().map(|_| ())
}

fn mods_toolbar(s: &App, x: &Scan, k: &Kit) -> El {
    let mut toolbar = row()
        .key("toolbar")
        .w_full()
        .gap(8.0)
        .center_y()
        .child(TextInput::new(&s.search).placeholder(t!("mods.search")).leading_icon(&icons::SEARCH).on_edit(|s: &mut App| &mut s.search).build(k).grow(1.0).min_w(0.0));
    if !s.search.text.is_empty() {
        toolbar = toolbar.child(rune_kit::IconButton::new(&icons::CLOSE).label(t!("clear")).on_press(|s: &mut App| s.search = Default::default()).build(k));
    }
    toolbar = toolbar.child(muted(k, tn!("mods.count", x.mods.len())).px(6.0));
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
    let mods = x.game.root.join("Mods");
    toolbar
        .child(Button::new(t!("mods.open_folder")).on_press(move |s: &mut App| {
            if let Err(e) = std::fs::create_dir_all(&mods).and_then(|_| open_path(&mods)) {
                s.notice = Some((e.to_string(), true));
            }
        }).build(k))
        .child(
            Button::new(t!("mods.install_file"))
                .icon(&icons::MANUAL)
                .on_press(|_: &mut App, tx: &mut Tx| {
                    let options = rune::FileDialogOptions { title: t!("mods.install_file_title").into(), ..Default::default() }.filter(t!("kind.mod"), &["zip", "dll"]);
                    tx.open_file(options, |s: &mut App, r, _| {
                        if let Ok(Some(p)) = r {
                            s.install_files(vec![p]);
                        }
                    });
                })
                .build(k),
        )
}

fn mods_screen(s: &App, k: &Kit, layers: &mut Vec<El>) -> El {
    let Some(x) = &s.scan else { return muted(k, t!("job.reading_folder")) };
    let mut out = col().key("mods").w_full().gap(10.0);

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
            rune_kit::IconButton::new(&icons::CLOSE).label(t!("dismiss"))
                .variant(rune_kit::IconButtonVariant::Ghost)
                .on_press(move |s: &mut App| s.failed_dismissed = dismissed.clone())
                .build(k),
        );
        out = out.child(c.child(buttons));
    }

    let q = s.search.text.trim().to_lowercase();
    let mut matched = false;
    let failed: Vec<String> = x.report.as_ref().map(|r| r.failed.iter().map(|f| f.to_lowercase()).collect()).unwrap_or_default();
    for kind in [ModKind::Umm, ModKind::Melon, ModKind::Plugin, ModKind::Bepinex] {
        let list: Vec<&FoundMod> = x.mods.iter().filter(|m| m.kind == kind && (q.is_empty() || m.name.to_lowercase().contains(&q) || m.id.to_lowercase().contains(&q) || m.key.to_lowercase().contains(&q))).collect();
        if list.is_empty() {
            continue;
        }
        matched = true;
        let mut hdr = section(k, kind.label(), list.len());
        if x.st.vanilla_umm && kind != ModKind::Umm {
            hdr = hdr.child(tag(k, t!("vanilla_umm.not_loaded"), "warning"));
        }
        out = out.child(hdr);
        let mut group = Vec::new();
        for m in list {
            let managed = x.st.slug_of_key(&m.key);
            let version = managed.map_or(&m.version, |i| &i.version);
            let (version, branch_action) = managed.and_then(|i| {
                let id = format!("{}/{}", i.provider, i.slug);
                let branches = s.branches.get(&id)?;
                let current = i.branch_of(branches)?;
                let action = s.picked_branch.get(&id)
                    .filter(|name| **name != current.name && branches.iter().any(|b| b.name == **name))
                    .map(|name| (format!("{} · {name}", t!("branch.switch")), Pick::Named(name.clone())));
                let picker = branch_picker(s, k, layers, format!("branch-{}", m.key), id, branches, (current, version));
                Some((picker, action))
            }).unwrap_or_else(|| (muted(k, version.clone()).truncate(), None));
            let key = m.key.clone();
            let on = m.enabled;
            let mut r = row()
                .key(format!("mod-{}", m.key))
                .w_full()
                .py(10.0).px(12.0).hover(theme::control())
                .gap(10.0)
                .center_y()
                .child(switch(k, on, m.name.clone(), false, move |s: &mut App| {
                    let key = key.clone();
                    s.change(t!("job.toggling"), move |g| ops::set_enabled(g, &key, !on).map(outcome));
                }).mr(2.0))
                // NeoUMM: a mod's name is bright when it is on, muted when off.
                .child(row().grow(1.0).min_w(0.0).center_y().gap(8.0)
                    .child(text(m.name.clone()).font(k.ty.ui_medium).color(if on { theme::text_strong() } else { theme::text2() }).truncate().shrink().min_w(0.0))
                    .child(version));
            if let Some(i) = managed {
                let action = branch_action.or_else(|| s.updates.iter().find(|u| u.0 == i.slug)
                    .map(|(_, _, to)| (t!("mods.update_to", version = to), i.pick())));
                if let Some(status) = transfer_status(s, k, &i.provider, &i.slug) {
                    r = r.child(status);
                } else if let Some((label, pick)) = action {
                    let (slug, pid) = (i.slug.clone(), i.provider.clone());
                    r = r.child(link(k, &icons::UPDATE, label, move |s: &mut App| {
                        s.updates.retain(|u| u.0 != slug);
                        s.install(t!("job.updating"), &pid, slug.clone(), pick.clone());
                    }).key(format!("action-{}", m.key)));
                }
            }
            if failed.contains(&m.id.to_lowercase()) || failed.contains(&m.name.to_lowercase()) {
                r = r.child(tag(k, t!("mods.failed"), "danger"));
            }
            let target = managed.map(|i| i.slug.clone()).unwrap_or(m.key.clone());
            let name = m.name.clone();
            let source = match managed.map(|i| i.provider.as_str()) {
                None | Some(ops::LOCAL) => t!("source.manual"),
                Some("modlist") => "modlist.org",
                Some(id) => id,
            };
            r = r.child(muted(k, source).w(90.0).truncate()).child(
                rune_kit::IconButton::new(&icons::DELETE).label(format!("{} {}", t!("remove"), name))
                    .variant(rune_kit::IconButtonVariant::GhostDanger)
                    .on_press(move |s: &mut App| s.confirm = Some(Confirm::Remove(target.clone(), name.clone())))
                    .build(k).key(format!("remove-{}", m.key)),
            );
            group.push(r);
        }
        out = out.child(rows(format!("group-{}", kind.label()), group).fill(theme::panel()).clip_rounded(9.0));
    }
    if x.mods.is_empty() {
        out = out.child(row().gap(12.0).center_y().child(muted(k, t!("mods.empty")))
            .child(Button::new(t!("tab.explore")).icon(&icons::EXPLORE).on_press(|s: &mut App| {
                s.screen = Screen::Explore;
                if s.remote.is_empty() { s.load_remote(); }
            }).build(k)));
    } else if !matched {
        out = out.child(muted(k, t!("mods.no_match", query = s.search.text)).wrap().w_full());
    }
    out
}

fn explore_toolbar(s: &App, k: &Kit) -> El {
    let ps = s.providers();
    let enabled: Vec<_> = ps.iter().filter(|p| p.enabled).collect();
    let mut names = vec![t!("explore.all").to_string()];
    names.extend(enabled.iter().map(|p| p.name.clone()));
    let tab = s.provider_tab.min(enabled.len());
    row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.explore).placeholder(t!("explore.search_enter")).leading_icon(&icons::SEARCH).on_edit(|s: &mut App| &mut s.explore).on_submit(|s: &mut App, _: &mut Tx| s.load_remote()).build(k).grow(1.0).min_w(0.0))
            .child(rune_kit::IconButton::new(&icons::RELOAD).label(t!("refresh")).disabled(!s.busy.is_empty())
                .on_press(|s: &mut App| s.go_page(s.remote_page.max(1))).build(k).key("refresh-results"))
            .child(SegmentedControl::new(&names, Some(tab)).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| {
                s.provider_tab = i;
                s.load_remote();
            }).build(k))
}

fn explore_screen(s: &App, k: &Kit, layers: &mut Vec<El>) -> El {
    let ps = s.providers();
    let gv = s.scan.as_ref().map(|x| x.game.version.clone()).unwrap_or_default();
    let mut out = col().key("explore").w_full().gap(10.0);
    for e in &s.remote_errors {
        out = out.child(text(e.clone()).font(k.ty.small).color(k.c.danger.fg).wrap());
    }
    let st = s.scan.as_ref().map(|x| &x.st);
    let mut found = Vec::new();
    for (index, m) in s.remote.iter().enumerate() {
        let installed = st.and_then(|st| st.find(&m.slug)).filter(|i| i.provider == m.provider);
        let mut badges = row().gap(6.0).center_y().child(Badge::new(ps.iter().find(|p| p.id == m.provider).map_or(m.provider.as_str(), |p| p.name.as_str())).build(k));
        if !m.compatible(&gv) {
            badges = badges.child(tag(k, t!("explore.wrong_version"), "danger"));
        }
        let (slug, pid) = (m.slug.clone(), m.provider.clone());
        // The branch picked here; else the one the installed mod follows; else the default (or the marked beta, with
        // the beta setting on). A mod without branches has none.
        let id = format!("{}/{}", m.provider, m.slug);
        let theirs = installed.and_then(|i| i.branch_of(&m.branches));
        let picked = s
            .picked_branch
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
        let action = transfer_status(s, k, &pid, &slug).unwrap_or_else(|| match installed {
            Some(_) if picked != theirs => Button::new(t!("branch.switch")).icon(&icons::UPDATE).variant(ButtonVariant::Submit),
            Some(i) if !m.has_update(picked, &i.version) => Button::new(t!("installed")).variant(ButtonVariant::Ghost).disabled(true),
            Some(_) => Button::new(t!("update")).icon(&icons::UPDATE).variant(ButtonVariant::Submit),
            None => Button::new(t!("install")).icon(&icons::INSTALL).variant(ButtonVariant::Contrast),
        }
        .on_press(move |s: &mut App| s.install(t!("job.installing"), &pid, slug.clone(), pick.clone()))
        .build(k));
        let version = if let Some(b) = picked.filter(|_| m.branches.len() > 1) {
            let label = match installed {
                Some(i) if picked == theirs => i.version.clone(),
                Some(_) => format!("{} · {}", b.name, version),
                None => version.clone(),
            };
            branch_picker(s, k, layers, format!("branch-{id}"), id.clone(), &m.branches, (theirs.unwrap_or(b), &label))
        } else {
            muted(k, version.clone()).truncate()
        };
        let mut metadata = row().w_full().gap(8.0).center_y()
            .child(text(m.name.clone()).font(k.ty.ui_medium).color(theme::text_strong()).truncate().shrink().min_w(0.0))
            .child(version);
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
            info = info.key(format!("details-{id}")).role("button").label(m.name.clone()).focusable(true).cursor(rune::Cursor::Pointer)
                .on_press(move |s: &mut App| s.mod_details = Some(index));
        }
        let header = row().w_full().gap(8.0).center_y().child(info);
        found.push(header.key(format!("remote-{}-{}", m.provider, m.slug)).py(12.0).px(12.0).hover(theme::control())
            .child(row().w(120.0).justify_end().child(action)));
    }
    out = out.child(rows("remote", found).fill(theme::panel()).clip_rounded(9.0));
    if s.remote.is_empty() && s.busy.is_empty() {
        // A game modlist.org doesn't list only gets its mods for every game, until a module or provider is added.
        let own = s.scan.as_ref().is_none_or(|x| x.game.official) || ps.iter().any(|p| p.module != "base");
        out = out.child(muted(k, if own { t!("explore.empty") } else { t!("explore.only_every_game") }).w_full().wrap());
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
        if n == cur { b.variant(ButtonVariant::Contrast) } else { b.variant(ButtonVariant::GhostMuted).disabled(!idle).on_press(go(n)) }.build(k)
    };
    let mut r = row().key("pager").w_full().py(6.0).gap(4.0).center_y().child(spacer());
    r = r.child(Button::new("‹").control_size(ControlSize::Small).variant(ButtonVariant::GhostMuted).disabled(!idle || cur <= 1).on_press(go(cur.saturating_sub(1).max(1))).build(k));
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
    r.child(Button::new("›").control_size(ControlSize::Small).variant(ButtonVariant::GhostMuted).disabled(!idle || !next).on_press(go(cur + 1)).build(k)).child(spacer())
}

fn confirmation(s: &App, k: &Kit, action: &Confirm) -> rune_kit::Dialog {
    let (title, button) = match action {
        Confirm::Remove(_, name) => (t!("mods.confirm", name = name), t!("remove")),
        Confirm::DeleteProfile(name) => (t!("profile.delete", name = name), t!("remove")),
        Confirm::Apply(name) => (t!("profile.confirm", name = name), t!("profile.use")),
        Confirm::Revert(_, description) => (t!("history.confirm", name = description), t!("history.revert")),
    };
    let mut dialog = rune_kit::Dialog::new("confirmation", title).open(true).width(520.0).fit()
        .close_label(t!("cancel")).on_close(|s: &mut App| s.confirm = None);
    if let Confirm::Apply(name) = action {
        if let Some(x) = &s.scan && let Some(p) = x.st.profiles.get(name) {
            dialog = dialog.description(t!("profile.about")).child(profile_list(x, p, false, k)
                .px(20.0).pb(12.0).scroll(ScrollSpec { stick_bottom: false }).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)));
        }
    } else if matches!(action, Confirm::Revert(..)) {
        dialog = dialog.description(t!("history.about"));
    }
    dialog.footer(row().gap(8.0)
        .child(Button::new(t!("cancel")).variant(ButtonVariant::Ghost).on_press(|s: &mut App| s.confirm = None).build(k).key("cancel"))
        .child(Button::new(button).variant(ButtonVariant::Contrast)
            .disabled(s.running && matches!(action, Confirm::Revert(..)))
            .on_press(|s: &mut App| match s.confirm.take() {
                Some(Confirm::Remove(target, _)) => s.change(t!("job.removing"), move |g| ops::uninstall(g, &target).map(outcome)),
                Some(Confirm::DeleteProfile(name)) => s.change(t!("job.deleting_profile"), move |g| ops::profile_delete(g, &name).map(outcome)),
                Some(Confirm::Apply(name)) => s.change(t!("job.switching_profile"), move |g| ops::profile_apply(g, &name, &|| module_of(g).bootstrap(g)).map(outcome)),
                Some(Confirm::Revert(id, _)) => s.change(t!("job.reverting"), move |g| {
                    if g.running() {
                        anyhow::bail!("{}", t!("wizard.close_game"));
                    }
                    let v = journal::revert(&g.root, &id)?;
                    let c: usize = v.iter().map(|t| t.conflicts.len()).sum();
                    Ok(if c > 0 { t!("history.reverted_conflicts", count = v.len(), kept = c) } else { t!("history.reverted_n", count = v.len()) })
                }),
                None => {}
            }).build(k).key("confirm")))
}

// Active profiles follow live edits. Legacy profiles only change which installed mods are off.
fn profile_mods<'a>(x: &'a Scan, p: &'a state::Profile, active: bool) -> Vec<(&'a str, bool)> {
    if !active && p.snapshot.is_some() {
        return p.mods.iter().flatten().map(|key| (key.as_str(), !p.off.contains(key))).collect();
    }
    x.mods.iter().map(|m| (m.key.as_str(), if active { m.enabled } else { !p.off.contains(&m.key) })).collect()
}

fn profile_list(x: &Scan, p: &state::Profile, active: bool, k: &Kit) -> El {
    let mods = profile_mods(x, p, active);
    let vanilla = if active { x.st.vanilla_umm } else { p.vanilla_umm };
    let mut list = col().key("profile-list").w_full().gap(6.0)
        .child(heading(k, if vanilla { t!("vanilla_umm.badge") } else { "NeoUMM" }));
    if mods.is_empty() {
        list = list.child(muted(k, t!("explore.empty")));
    }
    let records = if active || p.snapshot.is_none() { &x.st.mods } else { &p.records };
    let by_key: std::collections::HashMap<_, _> = records.iter()
        .flat_map(|m| m.keys().into_iter().map(move |key| (key, m))).collect();
    for &(key, enabled) in &mods {
        let live = x.mods.iter().find(|m| m.key == key);
        let installed = by_key.get(key);
        let name = installed.map(|m| format!("{} {}", m.name, m.version))
            .unwrap_or_else(|| live.map_or(key, |m| m.name.as_str()).to_string());
        let unsupported = installed.map_or_else(|| live.is_some_and(|m| m.kind != ModKind::Umm), |m| m.loader != "umm");
        let status = if !enabled { t!("profile.disabled") } else if vanilla && unsupported {
            t!("vanilla_umm.not_loaded")
        } else { t!("profile.enabled") };
        list = list.child(row().w_full().gap(8.0).center_y().child(label(k, name).wrap().grow(1.0).min_w(0.0)).child(muted(k, status)));
    }
    list
}

fn profiles_screen(s: &App, k: &Kit) -> El {
    let Some(x) = &s.scan else { return el() };
    let mut out = col().key("profiles").w_full().gap(10.0).child(muted(k, t!("profile.about")).w_full().wrap());
    let mut profiles: Vec<_> = x.st.profiles.iter().collect();
    profiles.sort_by_key(|(name, _)| x.st.active_profile.as_ref() != Some(name));
    for (name, p) in profiles {
        let active = x.st.active_profile.as_deref() == Some(name.as_str());
        let (n1, n2) = (name.clone(), name.clone());
        let open = s.expanded.as_ref() == Some(name);
        let n = name.clone();
        let mods = profile_mods(x, p, active);
        let off = mods.iter().filter(|(_, on)| !on).count();
        let mut expand = row().key(format!("expand-{name}")).grow(1.0).min_w(0.0).h(36.0).px(10.0).gap(10.0).center_y()
            .role("button").label(name.clone()).focusable(true).cursor(rune::Cursor::Pointer)
            .radius(6.0).hover(theme::control())
            .on_press(move |s: &mut App| s.expanded = (!open).then(|| n.clone()))
            .child(text(format!("{}  {name}", if open { "▾" } else { "▸" })).font(k.ty.ui_medium).color(theme::text_strong()).truncate().shrink().min_w(0.0))
            .child(muted(k, format!("{} · {}", tn!("mods.count", mods.len()), t!("profile.off", count = off))));
        let vanilla = if active { x.st.vanilla_umm } else { p.vanilla_umm };
        if vanilla {
            expand = expand.child(tag(k, t!("vanilla_umm.badge"), "warning"));
        }
        if active {
            expand = expand.child(spacer()).child(tag(k, t!("profile.active"), "success"));
        }
        let mut r = row().key(format!("profile-{name}")).w_full().gap(10.0).center_y().child(expand);
        if active {
            r = r.child(Button::new(t!("profile.update")).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                let n = n1.clone();
                s.change(t!("job.saving_profile"), move |g| ops::profile_save(g, &n).map(outcome));
            }).build(k));
        } else {
            r = r
                .child(Button::new(t!("profile.use")).variant(ButtonVariant::Contrast).control_size(ControlSize::Small)
                    .on_press(move |s: &mut App| s.confirm = Some(Confirm::Apply(n1.clone()))).build(k).key(format!("apply-{name}")))
                .child(Button::new(t!("remove")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Small)
                    .on_press(move |s: &mut App| s.confirm = Some(Confirm::DeleteProfile(n2.clone()))).build(k));
        }
        let mut panel = card(k, format!("pc-{name}")).child(r);
        if active {
            panel = panel.border(1.0, k.c.success.border);
        }
        if open {
            panel = panel.child(profile_list(x, p, active, k));
        }
        out = out.child(panel);
    }
    out
}

fn profile_toolbar(s: &App, x: &Scan, k: &Kit) -> El {
    row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.profile).placeholder(t!("profile.name")).on_edit(|s: &mut App| &mut s.profile).build(k).grow(1.0).min_w(0.0))
            .child(Button::new(t!("profile.save")).disabled(s.profile.text.trim().is_empty() || x.st.profiles.contains_key(s.profile.text.trim())).on_press(|s: &mut App| {
                let name = s.profile.text.trim().to_string();
                if name.is_empty() {
                    return;
                }
                s.profile = TextEdit::new("");
                s.change(t!("job.saving_profile"), move |g| ops::profile_save(g, &name).map(outcome));
            }).build(k))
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
            .child(label(k, display_path(&x.game.root)).w_full().truncate_middle())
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
                .child(Button::new(t!("settings.another_game")).variant(ButtonVariant::Ghost).control_size(ControlSize::Small).on_press(choose_game).build(k)),
        );
        out = out.child(c);
    }
    settings_options(s, k, out.child(muted(k, format!("NeoUMM Installer {}", env!("CARGO_PKG_VERSION")))))
}

fn advanced_settings(s: &App, k: &Kit) -> El {
    let mut out = col().key("advanced").w_full().gap(12.0);
    out = out.child(card(k, "local-mods")
        .child(row().w_full().center_y().gap(10.0)
            .child(heading(k, t!("settings.reload_mods"))).child(spacer()).child(muted(k, "F5"))
            .child(Button::new(t!("settings.reload")).icon(&icons::RELOAD).control_size(ControlSize::Small)
                .disabled(s.scan.is_none() || !s.busy.is_empty()).on_press(App::reload_local).build(k).key("reload-local")))
        .child(muted(k, t!("settings.reload_hint")).w_full().wrap()));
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
            .child(Button::new(t!("modules.add_file")).icon(&icons::MANUAL).control_size(ControlSize::Small).on_press(|_: &mut App, tx: &mut Tx| {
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
    out.child(mc)
}

// Journals persist English descriptions. Translate on display so old entries follow language changes too.
fn history_description(tx: &Transaction) -> String {
    let d = tx.description.as_str();
    match tx.kind.as_str() {
        "migrate" => t!("history.migrate").into(),
        "install" | "runtime" => t!("history.install", name = d.strip_prefix("Install ").unwrap_or(d)),
        "uninstall" => t!("history.remove", name = d.strip_prefix("Remove ").unwrap_or(d)),
        "toggle" if let Some(key) = d.strip_prefix("Enable ") => t!("history.enable", name = key),
        "toggle" if let Some(key) = d.strip_prefix("Disable ") => t!("history.disable", name = key),
        "toggle" => t!("history.toggle", name = d),
        "profile" if let Some(name) = d.strip_prefix("Switch to profile ") => t!("history.switch", name = name),
        "profile" if let Some(name) = d.strip_prefix("Save profile ") => t!("history.save", name = name),
        "profile" if let Some(name) = d.strip_prefix("Delete profile ") => t!("history.delete", name = name),
        "vanilla-umm" if let Some(v) = d.strip_prefix("Update Vanilla UMM to ") => t!("history.update", version = v),
        "vanilla-umm" if let Some(v) = d.strip_prefix("Enable Vanilla UMM mode") => t!("history.enable", name = format!("Vanilla UMM{v}")),
        "vanilla-umm" if d.starts_with("Disable Vanilla UMM") => t!("history.restore").into(),
        _ => d.into(),
    }
}

fn history_screen(s: &App, k: &Kit) -> El {
    let mut out = col().w_full();
    if let Some(x) = &s.scan {
        let mut hc = card(k, "history").child(heading(k, t!("history.title"))).child(muted(k, t!("history.about")).w_full().wrap());
        if x.history.is_empty() {
            hc = hc.child(muted(k, t!("history.empty")));
        }
        for tx in x.history.iter().rev() {
            let id = tx.id.clone();
            let description = history_description(tx);
            let mut r = row().key(format!("tx-{}", tx.id)).w_full().gap(10.0).center_y().child(muted(k, tx.created.replace('T', " ").trim_end_matches('Z').to_string())).child(label(k, description.clone()).wrap().grow(1.0).min_w(0.0));
            if tx.status == TxStatus::Committed {
                r = r.child(rune_kit::IconButton::new(&icons::UNDO).label(t!("history.revert")).disabled(s.running)
                    .on_press(move |s: &mut App| s.confirm = Some(Confirm::Revert(id.clone(), description.clone())))
                    .build(k).key(format!("undo-{}", tx.id)));
            } else {
                r = r.child(muted(k, match tx.status {
                    TxStatus::Pruned => t!("history.pruned"),
                    TxStatus::Open => t!("history.open"),
                    _ => t!("history.reverted"),
                }));
            }
            hc = hc.child(r);
        }
        out = out.child(hc);
    }
    out
}

fn settings_options(s: &App, k: &Kit, mut out: El) -> El {
    if let Some(x) = &s.scan {
        let logs = module_of(&x.game).log_paths(&x.game).into_iter().map(|path| {
            let name = path.file_name().unwrap_or_default().to_string_lossy().into_owned();
            let folder = display_path(path.parent().unwrap_or(&path));
            row().w_full().center_y().gap(10.0).py(6.0)
                .child(text(name).font(k.ty.ui_medium).color(theme::text_strong()).w(110.0))
                .child(muted(k, folder).grow(1.0).min_w(0.0).truncate_middle())
                .child(Button::new(t!("open")).control_size(ControlSize::Small).disabled(!path.is_file())
                    .on_press(move |s: &mut App| {
                        if let Err(e) = open_path(&path) {
                            s.notice = Some((e.to_string(), true));
                        }
                    }).build(k))
        }).collect();
        out = out.child(card(k, "logs").child(heading(k, t!("tab.logs"))).child(rows("log-files", logs)));
    }
    // Language: Auto (the system's, an empty locale), then each language.
    let languages = i18n::languages();
    let labels: Vec<&str> = std::iter::once(t!("language.auto")).chain(languages.iter().map(|l| l.1)).collect();
    let current = if s.settings.locale.is_empty() { Some(0) } else { languages.iter().position(|l| l.0 == i18n::language()).map(|i| i + 1) };
    out = out.child(card(k, "lang").child(heading(k, t!("language"))).child(SegmentedControl::new(&labels, current).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| {
        let id = if i == 0 { "" } else { i18n::languages()[i - 1].0 };
        i18n::set_language(id);
        s.settings.locale = id.into();
        s.remote_seq += 1;
        s.remote.clear();
        s.save_settings();
    }).build(k)));
    out = out.child(Button::new(format!("{}  {}", if s.advanced { "▾" } else { "▸" }, t!("settings.advanced")))
        .on_press(|s: &mut App| {
            s.advanced = !s.advanced;
            if s.advanced && s.installed_modules.is_empty() {
                s.load_modules(false);
            }
        }).build(k).key("advanced-toggle"));
    if s.advanced { out.child(advanced_settings(s, k)) } else { out }
}

fn wizard(s: &App, k: &Kit, w: Wizard) -> El {
    // Picking a game isn't setup: only moving one over to NeoUMM has steps.
    let steps = [t!("wizard.step_preview"), t!("outcome.done")];
    let at = match w {
        Wizard::Detect => return wizard_detect(s, k),
        Wizard::Preview => 0,
        Wizard::Done => 1,
    };
    let mut progress = row().gap(8.0).center_y();
    for (i, st) in steps.iter().enumerate() {
        let on = at == i;
        progress = progress.child(text(format!("{}. {st}", i + 1)).font(if on { k.ty.ui_medium } else { k.ty.ui }).color(if on { k.c.text_strong } else { k.c.text_faint }));
    }
    let body = if w == Wizard::Preview { wizard_preview(s, k) } else { wizard_done(s, k) };
    col().key("wizard").w_full().h_full().px(12.0).pt(4.0).pb(14.0).gap(12.0)
        .child(row().px(6.0).h(40.0).center_y().child(title(k)).child(muted(k, t!("wizard.setup")).pl(8.0)))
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

fn choose_game(s: &mut App) {
    s.game_search = TextEdit::new("");
    if s.notice.as_ref().is_some_and(|(_, error)| !error) {
        s.notice = None;
    }
    s.wizard = Some(Wizard::Detect);
}

fn wizard_detect(s: &App, k: &Kit) -> El {
    let mut header = row().w_full().center_y().gap(12.0).child(title(k)).child(heading(k, t!("wizard.step_game"))).child(spacer());
    if s.scan.is_some() {
        header = header.child(Button::new(t!("back")).on_press(|s: &mut App| s.wizard = None).build(k).key("back-game"));
    }
    let mut out = col().key("game-picker").w_full().h_full().px(18.0).py(14.0).gap(12.0)
        .child(header)
        .child(TextInput::new(&s.game_search).placeholder(t!("wizard.search")).on_edit(|s: &mut App| &mut s.game_search).build(k).w_full());
    if !s.busy.is_empty() || s.notice.is_some() {
        out = out.child(status_bar(s, k));
    }
    let q = s.game_search.text.trim().to_lowercase();
    let mut games = Vec::new();
    for g in s.games.iter().filter(|g| g.name.to_lowercase().contains(&q)) {
        let g2 = g.clone();
        let current = s.scan.as_ref().is_some_and(|x| x.game.root == g.root);
        let mut name = row().w_full().gap(8.0).center_y()
            .child(heading(k, g.name.clone()).truncate().shrink().min_w(0.0)).child(muted(k, g.version.clone()));
        if g.official {
            name = name.child(tag(k, t!("wizard.official"), "success"));
        }
        let info = format!("{:?} · {} · {}{}", g.platform, runtime_label(g.runtime), g.store, g.branch.as_deref().map(|b| format!(" · {b}")).unwrap_or_default());
        games.push(row().key(format!("game-{}", g.root.display())).w_full().py(12.0).gap(16.0).center_y()
            .child(col().grow(1.0).min_w(0.0).gap(5.0).child(name).child(muted(k, display_path(&g.root)).w_full().truncate_middle()))
            .child(muted(k, info))
            .child(Button::new(if current { t!("wizard.current") } else { t!("wizard.use_this") })
                .variant(if current { ButtonVariant::Ghost } else { ButtonVariant::Contrast })
                .on_press(move |s: &mut App| pick_game(s, g2.clone())).build(k)));
    }
    if games.is_empty() && s.busy.is_empty() {
        games.push(muted(k, if q.is_empty() { t!("wizard.none_found") } else { t!("wizard.no_match") }));
    }
    out = out.child(rows("game-list", games).pr(12.0).scroll(ScrollSpec { stick_bottom: false })
        .grow(1.0).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)));
    // Typing the path also works where no file dialog (XDG portal) is available.
    out.child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.path).placeholder(t!("wizard.folder_path")).on_edit(|s: &mut App| &mut s.path).build(k).grow(1.0).min_w(0.0))
            .child(Button::new(t!("open")).on_press(|s: &mut App| match neoumm_cli::open(s.path.text.trim().into()) {
                Ok(g) => pick_game(s, g),
                Err(e) => s.notice = Some((format!("{e:#}"), true)),
            }).build(k)),
    )
}

fn pick_game(s: &mut App, g: GameInstall) {
    s.settings.games.insert(g.module.clone(), g.root.display().to_string());
    s.settings.current = g.module.clone();
    // Another game's mods, updates and branches aren't this one's.
    s.game_seq += 1;
    s.mod_check = UpdateStatus::Idle;
    s.remote_seq += 1;
    s.provider_tab = 0;
    (s.remote, s.updates, s.confirm, s.expanded) = Default::default();
    s.branches.clear();
    s.transfers.clear();
    s.picked_branch.clear();
    s.open_branch = None;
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
    out = out.child(card(k, "where").child(heading(k, display_path(&x.game.root)).w_full().truncate_middle()).child(found).child(muted(k, tn!("mods.count", x.mods.len()))));
    let mut changes = card(k, "steps").child(heading(k, t!("wizard.changes")));
    for st in &p.steps {
        let (what, why) = match st {
            Step::Remove { path, why } => (t!("step.remove", path = path), why),
            Step::Move { from, to, why } => (t!("step.move", from = from, to = to), why),
            Step::Copy { from, to, why } => (t!("step.copy", from = from, to = to), why),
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
            .child(Button::new(t!("back")).variant(ButtonVariant::Ghost).on_press(choose_game).build(k))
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
    st.profiles.insert("tournament".into(), state::Profile { snapshot: Some("demo".into()), mods: Some(vec!["Mods/Overlayer".into(), "Mods/TUFReplay".into()]), off: vec!["Mods/Overlayer".into()], vanilla_umm: true, ..Default::default() });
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
    let mut branches = s.remote[1].branches.clone();
    branches[0].version = "2.2.0".into();
    branches[1].version = "2.3.0-alpha".into();
    s.branches.insert("modlist/quartz".into(), branches);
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
    ("progress", |s| {
        scene(s, Screen::Mods);
        s.release_check = UpdateStatus::Downloading(Some(42));
        s.scan.as_mut().unwrap().report = None;
        s.transfers.insert("modlist/quartz".into(), Transfer::Active(InstallProgress::Downloading(Some(65))));
        s.transfers.insert("tuf/tufreplay".into(), Transfer::Active(InstallProgress::Installing));
        s.transfers.insert("modlist/overlayer".into(), Transfer::Failed(Pick::Default));
    }),
    ("library", |s| {
        scene(s, Screen::Mods);
        let x = s.scan.as_mut().unwrap();
        x.mods.retain(|m| m.name != "Example Mod");
        x.report = None;
    }),
    ("explore", |s| scene(s, Screen::Explore)),
    ("profiles", |s| scene(s, Screen::Profiles)),
    ("apply", |s| {
        scene(s, Screen::Profiles);
        s.confirm = Some(Confirm::Apply("tournament".into()));
    }),
    ("history", |s| scene(s, Screen::History)),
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
            on_key: Some(on_key),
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
    fn profile_preview_matches_snapshot_and_legacy_switches() {
        let x = demo_scan();
        let p = &x.st.profiles["tournament"];
        assert_eq!(profile_mods(&x, p, false), [("Mods/Overlayer", false), ("Mods/TUFReplay", true)]);
        let old = state::Profile { off: vec![x.mods[0].key.clone()], ..Default::default() };
        let preview = profile_mods(&x, &old, false);
        assert_eq!(preview.len(), x.mods.len());
        assert!(!preview[0].1 && preview[1].1);
        assert_eq!(profile_mods(&x, p, true).len(), x.mods.len());
    }

    #[test]
    fn actions_wait_for_confirmation() {
        for (screen, key) in [(Screen::Profiles, "apply-tournament"), (Screen::History, "undo-2-install"), (Screen::Mods, "remove-Mods/Quartz")] {
            let mut s = init();
            s.demo = true;
            scene(&mut s, screen);
            let mut rt = rune::Runtime::new(s, view, (980.0, 680.0), rune::Env::new(false, 1.0));
            rt.frame(0.0);
            if screen == Screen::Profiles {
                let [x, _, width, height] = rt.presented("expand-tournament").unwrap().0;
                let [apply_x, ..] = rt.presented("apply-tournament").unwrap().0;
                assert!(width > 600.0 && height >= 36.0 && x + width <= apply_x);
                rt.click("expand-tournament");
                rt.frame(0.0);
                assert!(rt.presented("profile-list").is_some());
            }
            rt.click(key);
            rt.frame(0.0);
            assert!(rt.state.confirm.is_some(), "{key}");
            rt.click("cancel");
            assert!(rt.state.confirm.is_none());
            assert!(rt.state.busy.is_empty());
        }
    }

    #[test]
    fn compact_tabs_and_launch_actions_stay_in_place() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Mods);
        let mut rt = rune::Runtime::new(s, view, (960.0, 720.0), rune::Env::new(false, 1.0));
        rt.frame(0.0);
        let [x, y, w, h] = rt.presented("tab-4").unwrap().0;
        let [rx, ry, _, _] = rt.presented("check-updates").unwrap().0;
        assert!(h <= 36.0 && x + w <= rx && (ry - y).abs() < 10.0);
        let [lx, ly, w, _] = rt.presented("launch").unwrap().0;
        assert!(lx + w > 920.0 && ly > 640.0);
    }

    #[test]
    fn notices_expire_without_dismissing_errors() {
        let mut s = init();
        let mut tx = Tx::default();
        for error in [false, true] {
            s.notice = Some(("message".into(), error));
            s.notice_until = Some(std::time::Instant::now());
            poll(&mut s, 0.0, &mut tx);
            assert_eq!(s.notice.is_some(), error);
        }
    }

    #[test]
    fn transfer_status_is_scoped_to_the_game_and_retry_keeps_the_branch() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Mods);
        let id = "modlist/quartz";
        let mut tx = Tx::default();
        s.tx.send(Msg::Progress(s.game_seq, id.into(), InstallProgress::Downloading(Some(65)))).unwrap();
        s.tx.send(Msg::Progress(s.game_seq + 1, id.into(), InstallProgress::Installing)).unwrap();
        poll(&mut s, 0.0, &mut tx);
        assert!(matches!(s.transfers[id], Transfer::Active(InstallProgress::Downloading(Some(65)))));
        s.tx.send(Msg::Installed(s.game_seq, id.into(), Pick::Named("alpha".into()), Err("offline".into()))).unwrap();
        poll(&mut s, 0.0, &mut tx);
        assert!(matches!(&s.transfers[id], Transfer::Failed(Pick::Named(n)) if n == "alpha"));
        let mut rt = rune::Runtime::new(s, view, (960.0, 720.0), rune::Env::new(false, 1.0));
        rt.frame(0.0);
        rt.click("retry-modlist/quartz");
        rt.frame(0.1);
        assert!(rt.presented("progress-modlist/quartz").is_some());
        rt.state.tx.send(Msg::Installed(rt.state.game_seq, id.into(), Pick::Default, Ok(("done".into(), true)))).unwrap();
        poll(&mut rt.state, 0.0, &mut tx);
        assert!(matches!(rt.state.transfers[id], Transfer::Complete(_, true)));
        rt.state.transfers.insert(id.into(), Transfer::Complete(Instant::now(), true));
        assert!(poll(&mut rt.state, 0.0, &mut tx));
        assert!(rt.state.transfers.is_empty());
    }

    #[test]
    fn branch_dropdown_waits_for_explicit_switch() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Mods);
        s.remote[1].slug = "quartz".into();
        let mut rt = rune::Runtime::new(s, view, (760.0, 520.0), rune::Env::new(false, 1.0));
        rt.frame(0.0);
        assert!(rt.presented("branch-Mods/StutterFix-trigger").is_none());
        rt.click("branch-Mods/Quartz-trigger");
        rt.frame(0.1);
        assert!(rt.state.open_branch.is_some());
        for key in [rune::Key::End, rune::Key::Enter] {
            rt.key(rune::KeyEvent { key, mods: Default::default() });
            rt.frame(0.1);
        }
        assert!(rt.state.open_branch.is_none());
        assert_eq!(rt.state.picked_branch["modlist/quartz"], "alpha");
        assert!(rt.state.scan.as_ref().unwrap().st.mods[0].branch.is_empty());
        rt.click("tab-1");
        rt.frame(0.1);
        assert!(rt.presented("branch-modlist/quartz-trigger").is_some());
        rt.click("branch-modlist/quartz-trigger");
        rt.frame(0.1);
        assert!(rt.state.open_branch.is_some());
        assert!(rt.state.mod_details.is_none());
        rt.key(rune::KeyEvent { key: rune::Key::Escape, mods: Default::default() });
        rt.frame(0.1);
        rt.click("tab-0");
        rt.frame(0.1);
        rt.click("action-Mods/Quartz");
        assert!(rt.state.picked_branch.is_empty());
    }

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
    fn release_progress_survives_a_mod_check_and_retry_targets_the_failed_job() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Mods);
        let mut tx = Tx::default();
        s.tx.send(Msg::ReleaseDownload(Some(42))).unwrap();
        s.tx.send(Msg::Updates(s.scan_seq, false, ops::ModCheck::default())).unwrap();
        poll(&mut s, 0.0, &mut tx);
        assert!(matches!(s.release_check, UpdateStatus::Downloading(Some(42))));
        assert!(matches!(s.mod_check, UpdateStatus::Current(_)));
        s.tx.send(Msg::SelfUpdated(Err("offline".into()))).unwrap();
        poll(&mut s, 0.0, &mut tx);
        let mut rt = rune::Runtime::new(s, view, (960.0, 720.0), rune::Env::new(false, 1.0));
        rt.frame(0.0);
        rt.click("check-updates");
        assert!(matches!(rt.state.release_check, UpdateStatus::Checking));
        assert!(matches!(rt.state.mod_check, UpdateStatus::Current(_)));
    }

    #[test]
    fn f5_reloads_local_mods_without_checking_updates() {
        let mut s = init();
        s.demo = true;
        scene(&mut s, Screen::Mods);
        let mut tx = Tx::default();
        let seq = s.scan_seq;
        let key = rune::KeyEvent { key: rune::Key::Function(5), mods: Default::default() };
        assert!(on_key(&mut s, &key, &mut tx));
        assert_eq!(s.scan_seq, seq + 1);
        s.demo = false;
        let jobs = s.next_job;
        s.tx.send(Msg::Scanned(s.scan_seq, true, Box::new(demo_scan()))).unwrap();
        poll(&mut s, 0.0, &mut tx);
        assert_eq!(s.next_job, jobs);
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
        s.tx.send(Msg::Scanned(s.scan_seq, false, Box::new(scan))).unwrap();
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
