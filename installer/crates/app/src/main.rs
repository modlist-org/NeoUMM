//! The NeoUMM installer app. A thin layer over neoumm-core: every change goes through the same functions as the
//! CLI. Work that touches the network or the disk runs on a thread and wakes the window when it is done.
//!
//! Headless: `neoumm-installer --snap out.png --scene mods` (scenes: wizard, preview, mods, explore, profiles,
//! settings) renders a screen with sample data.

mod icons;
#[cfg(windows)]
mod win;

use neoumm_core::game::{ExistingSetup, GameInstall, GameModule, LoadReport, MigrationPlan, Step};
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
use neoumm_core::i18n::{self, t};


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
    Detected(Vec<GameInstall>),
    Scanned(Box<Scan>),
    /// A page of mods, errors, whether a next page exists, and how many pages there are (when known).
    Remote(Vec<RemoteMod>, Vec<String>, bool, Option<u64>),
    Updates(Vec<(String, String, String)>),
    /// Installed mods with branches: slug, the branch it is on, all of them.
    Branches(Vec<(String, String, Vec<Branch>)>),
    Modules(Vec<Module>, Vec<IndexEntry>),
    Running(bool),
    Done(Result<String, String>),
    Migrated(Result<String, String>),
}

struct Scan {
    game: GameInstall,
    setup: ExistingSetup,
    plan: MigrationPlan,
    mods: Vec<FoundMod>,
    st: state::State,
    report: Option<LoadReport>,
    history: Vec<Transaction>,
    pending: usize,
    /// Whether the game was running when the folder was read.
    running: bool,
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
    /// The failed mods of the last run whose notice was dismissed.
    failed_dismissed: Vec<String>,
    busy: Vec<String>,
    notice: Option<(String, bool)>,
    search: TextEdit,
    explore: TextEdit,
    path: TextEdit,
    profile: TextEdit,
    prov_id: TextEdit,
    prov_url: TextEdit,
    prov_format: usize,
}

fn init() -> App {
    let (tx, rx) = channel();
    let settings = settings::load();
    let system = std::env::var("LANG").unwrap_or_default();
    #[cfg(windows)]
    let system = if system.is_empty() { win::locale() } else { system };
    let lang = if settings.locale.is_empty() { system } else { settings.locale.clone() };
    i18n::set_korean(lang.starts_with("ko") || lang.is_empty());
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
        failed_dismissed: Vec::new(),
        busy: Vec::new(),
        notice: None,
        search: TextEdit::new(""),
        explore: TextEdit::new(""),
        path: TextEdit::new(""),
        profile: TextEdit::new(""),
        prov_id: TextEdit::new(""),
        prov_url: TextEdit::new("https://"),
        prov_format: 0,
    }
}

impl App {
    /// Runs `f` on a thread; its message lands in `poll`.
    fn job(&mut self, label: &str, f: impl FnOnce() -> Msg + Send + 'static) {
        if self.demo {
            return;
        }
        self.busy.push(label.to_string());
        let (tx, waker) = (self.tx.clone(), self.waker.clone());
        std::thread::spawn(move || {
            let _ = tx.send(f());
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
        self.job(t("게임 폴더 읽는 중", "Reading the game folder"), move || {
            let _ = journal::recover(&g.root);
            let setup = module_of(&g).scan_existing(&g);
            let plan = module_of(&g).migrate(&g, &setup);
            if setup.loaders.iter().any(|l| l.kind == "neoumm") {
                let _ = neoumm_core::game::install_helper(&g.root);
            }
            Msg::Scanned(Box::new(Scan {
                mods: layout::scan(&g.root),
                st: state::load(&g.root).unwrap_or_default(),
                report: module_of(&g).load_report(&g),
                history: journal::history(&g.root),
                pending: pending::load(&g.root).ops.len(),
                running: g.running(),
                game: g,
                setup,
                plan,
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
        self.change(t("직접 설치 중", "Installing"), move |g| {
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
        self.scan.as_ref().map_or_else(|| neoumm_cli::games()[0].id().to_string(), |x| x.game.module.clone())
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
        let pick = self.provider_tab;
        let ps: Vec<ProviderConfig> = self.providers().into_iter().filter(|p| p.enabled).enumerate().filter(|(i, _)| pick == 0 || pick == i + 1).map(|(_, p)| p).collect();
        let (q, gid) = (self.explore.text.clone(), self.game_id());
        self.remote_page = page;
        self.job(t("모드 목록 받는 중", "Fetching mods"), move || {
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
            Msg::Remote(all, errs, more, pages.filter(|n| *n > 0))
        });
    }

    fn load_modules(&mut self, sync: bool) {
        let s = self.settings.clone();
        let games: Vec<String> = self.game().map(|g| vec![g.module]).unwrap_or_default();
        self.job(t("모듈 확인 중", "Checking modules"), move || {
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

/// The game module of an install: everything specific to one game goes through it.
fn module_of(g: &GameInstall) -> &'static dyn GameModule {
    neoumm_cli::module(&g.module)
}

fn outcome(o: Outcome) -> String {
    match o {
        Outcome::Done(_) => t("완료", "Done").into(),
        Outcome::Pending => t("게임이 꺼지면 반영됩니다", "Applied when the game closes").into(),
        Outcome::Nothing => t("바뀐 것이 없습니다", "Nothing changed").into(),
    }
}

fn setup(s: &mut App, waker: Waker) {
    s.waker = Some(waker.clone());
    if s.demo {
        return;
    }
    // The watcher: is the game running? Pending changes are applied when it closes.
    let (tx, watch) = (s.tx.clone(), s.watch.clone());
    std::thread::spawn(move || {
        let mut last = None;
        loop {
            let g = watch.lock().unwrap().clone();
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
    // The modlist.org app's settings, once: the game folder and the language.
    if let Some(m) = settings::import_flutter() {
        if let Some(g) = m.game_path.and_then(|p| neoumm_cli::open(p.into()).ok()) {
            s.settings.games.entry(g.module).or_insert(g.root.display().to_string());
        }
        if s.settings.locale.is_empty()
            && let Some(l) = m.locale
        {
            i18n::set_korean(l.starts_with("ko"));
        }
    }
    match neoumm_cli::saved(&s.settings).and_then(Result::ok) {
        Some(g) => s.rescan(g),
        None => s.wizard = Some(Wizard::Detect),
    }
    s.job(t("게임 찾는 중", "Looking for the game"), || Msg::Detected(neoumm_cli::detect()));
}

fn poll(s: &mut App, _: f64, _: &mut Tx) -> bool {
    let mut changed = false;
    while let Ok(msg) = s.rx.try_recv() {
        changed = true;
        match msg {
            Msg::Running(r) => {
                let closed = s.running && !r;
                s.running = r;
                if r {
                    s.pending_tried = false;
                }
                if closed && s.scan.as_ref().is_some_and(|x| x.pending > 0) {
                    s.change(t("대기 중인 변경 반영", "Applying queued changes"), |g| {
                        ops::apply_pending(g, &|| module_of(g).bootstrap(g), false).map(|n| format!("{n} {}", t("개 변경을 반영했습니다", "queued change(s) applied")))
                    });
                }
                continue;
            }
            Msg::Detected(v) => {
                s.busy.pop();
                if !v.is_empty() {
                    let games: Vec<String> = v.iter().map(|g| g.module.clone()).collect();
                    let st = s.settings.clone();
                    // TUF and other modules for this game come down once it is found.
                    s.job(t("모듈 확인 중", "Checking modules"), move || {
                        let _ = modules::sync(&st, &games);
                        Msg::Modules(modules::installed(), Vec::new())
                    });
                }
                s.games = v;
            }
            Msg::Scanned(x) => {
                s.busy.pop();
                // Another loader, no NeoUMM, or files to move (loose MelonLoader mods NeoUMM won't load).
                let foreign = x.setup.loaders.iter().any(|l| l.kind != "neoumm")
                    || !x.setup.loaders.iter().any(|l| l.kind == "neoumm")
                    || x.plan.steps.iter().any(|s| matches!(s, Step::Move { .. }));
                // At the start the games come first, and moving one over is offered once it is picked; later (a loose
                // file turned up in the game in use), the preview itself.
                if foreign && s.wizard.is_none() && s.migrated.is_none() {
                    s.wizard = Some(if s.scan.is_none() { Wizard::Detect } else { Wizard::Preview });
                }
                let queued = x.pending > 0 && !x.running;
                let unprofiled = !foreign && !queued && !x.running && x.st.profiles.is_empty();
                // Which installed mods have branches to choose from (the providers' lists, cached).
                if !x.st.mods.is_empty() {
                    let (g, ps) = (x.game.clone(), s.providers());
                    s.job(t("브랜치 확인 중", "Checking branches"), move || Msg::Branches(ops::branches(&g, &ps, &g.module).into_iter().map(|(i, on, b)| (i.slug, on, b)).collect()));
                }
                s.scan = Some(*x);
                if unprofiled && !s.running {
                    s.change(t("기본 프로필 만드는 중", "Making the main profile"), |g| {
                        ops::ensure_profile(g).map(|_| format!("{} {}", t("기본 프로필을 만들었습니다:", "Made the main profile:"), ops::MAIN_PROFILE))
                    });
                }
                // Changes queued while the game ran, and it isn't running now (it closed while the app was shut).
                if queued && !s.running && !s.pending_tried {
                    s.pending_tried = true;
                    s.change(t("대기 중인 변경 반영", "Applying queued changes"), |g| {
                        ops::apply_pending(g, &|| module_of(g).bootstrap(g), false).map(|n| format!("{n} {}", t("개 변경을 반영했습니다", "queued change(s) applied")))
                    });
                }
            }
            Msg::Remote(v, e, more, pages) => {
                s.busy.pop();
                (s.remote, s.remote_errors, s.remote_more, s.remote_pages) = (v, e, more, pages);
            }
            Msg::Updates(v) => {
                s.busy.pop();
                if v.is_empty() {
                    s.notice = Some((t("모든 모드가 최신입니다", "Everything is up to date").into(), false));
                }
                s.updates = v;
            }
            Msg::Branches(v) => {
                s.busy.pop();
                s.branches = v;
            }
            Msg::Modules(m, a) => {
                s.busy.pop();
                s.installed_modules = m;
                s.available_modules = a;
            }
            Msg::Done(r) => {
                s.busy.pop();
                s.notice = Some(match r {
                    Ok(m) => (m, false),
                    Err(e) => (e, true),
                });
                if let Some(g) = s.game() {
                    s.rescan(g);
                }
            }
            Msg::Migrated(r) => {
                s.busy.pop();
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
/// the pointer), with a 14 point knob 3 in from its end: the strong text colour off, the dark on-accent colour on. `shown` puts the label beside it.
fn switch(k: &Kit, on: bool, label: impl Into<String>, shown: bool, f: impl Fn(&mut App) + 'static) -> El {
    let label = label.into();
    let (track, hover) = if on { (theme::accent(), theme::accent_hover()) } else { (theme::line_strong(), theme::switch_hover()) };
    let knob = el().size(14.0, 14.0).radius(7.0).absolute(if on { 17.0 } else { 3.0 }, 3.0).fill(if on { theme::on_accent() } else { theme::text_strong() });
    let mut r = row()
        .role("switch")
        .checked(on)
        .label(label.clone())
        .focusable(true)
        .gap(10.0)
        .center_y()
        .cursor(rune::Cursor::Pointer)
        .on_press(f)
        .child(el().size(34.0, 20.0).radius(10.0).fill(track).hover(hover).child(knob));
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

fn check_updates(s: &mut App) {
    let (Some(g), ps) = (s.game(), s.providers()) else { return };
    s.job(t("업데이트 확인 중", "Checking updates"), move || {
        Msg::Updates(
            ops::updates(&g, &ps, &g.module)
                .into_iter()
                .map(|(i, to)| (i.slug, i.version, to))
                .collect(),
        )
    });
}

/// The branches of a mod that has more than one, `on` picked.
fn branch_picker(k: &Kit, branches: &[Branch], on: &str, f: impl Fn(&mut App, String) + Clone + 'static) -> El {
    let names: Vec<String> = branches.iter().map(|b| b.name.clone()).collect();
    SegmentedControl::new(&names, names.iter().position(|n| n == on)).fit().label(t("브랜치", "Branch")).on_pick(move |s: &mut App, i: usize, _: &mut Tx| f(s, names[i].clone())).build(k)
}

/// NeoUMM's footer: a line, the hint (what is going on) on the left, the actions on the right.
fn footer(s: &App, k: &Kit) -> El {
    let mut r = row().key("footer").w_full().gap(8.0).center_y().child(status_bar(s, k).grow(1.0).min_w(0.0));
    if s.scan.is_some() {
        r = r
            .child(Button::new(t("업데이트 확인", "Check updates")).icon(&icons::UPDATE).on_press(check_updates).build(k))
            .child(
                Button::new(t("바닐라로 실행", "Play vanilla")).icon(&icons::PLAY)
                    .on_press(|s: &mut App| s.change(t("실행", "Launch"), |g| module_of(g).launch(g, true).map(|()| t("모드 없이 실행했습니다", "Started without mods").into())))
                    .build(k),
            )
            .child(
                Button::new(t("실행", "Play")).icon(&icons::PLAY)
                    .variant(ButtonVariant::Contrast)
                    .disabled(s.running)
                    .on_press(|s: &mut App| {
                        s.change(t("실행", "Launch"), |g| {
                            if !pending::load(&g.root).ops.is_empty() {
                                ops::apply_pending(g, &|| module_of(g).bootstrap(g), false)?;
                            }
                            module_of(g).launch(g, false).map(|()| t("게임을 실행했습니다", "Game started").into())
                        })
                    })
                    .build(k),
            );
    }
    col().w_full().gap(12.0).child(el().w_full().h(1.0).fill(theme::line())).child(r)
}

fn view(s: &App, cx: &mut Cx<App>) -> El {
    page(s, kit(cx.system_dark()))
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
    rune_kit::root(root, Vec::new())
}

fn status_bar(s: &App, k: &Kit) -> El {
    let mut r = row().key("status").w_full().gap(8.0).center_y().min_h(30.0);
    if s.busy.is_empty() && s.notice.is_none() {
        return r.child(muted(k, t("바뀐 내용은 바로 게임 폴더에 적용되고, 모두 되돌릴 수 있습니다.", "Changes apply to the game folder at once, and all of them can be reverted.")));
    }
    if let Some(b) = s.busy.last() {
        r = r.child(tag(k, format!("{b}…"), "info"));
    }
    if let Some((m, err)) = &s.notice {
        r = r.child(text(m.clone()).font(k.ty.small).color(if *err { k.c.danger.fg } else { k.c.text_muted }).wrap().grow(1.0).min_w(0.0));
        r = r.child(Button::new(t("닫기", "Dismiss")).variant(ButtonVariant::GhostFaint).control_size(ControlSize::Mini).on_press(|s: &mut App| s.notice = None).build(k));
    }
    r
}

fn shell(s: &App, k: &Kit) -> El {
    let tabs = [t("모드", "Mods"), t("탐색", "Explore"), t("프로필", "Profiles"), t("설정", "Settings")];
    let glyphs = [&icons::MODS, &icons::EXPLORE, &icons::PROFILES, &icons::SETTINGS];
    let sel = [Screen::Mods, Screen::Explore, Screen::Profiles, Screen::Settings].iter().position(|x| *x == s.screen);
    // NeoUMM's header: the title with the version beside it, then tabs that are text with an accent underline.
    let mut head = row().key("head").w_full().h(40.0).gap(0.0).center_y().child(title(k)).child(muted(k, format!("installer {}", env!("CARGO_PKG_VERSION"))).pl(8.0));
    if let Some(x) = &s.scan {
        head = head.child(muted(k, format!("· {} {}", x.game.name, x.game.version)).pl(8.0));
        if s.running {
            head = head.child(el().pl(8.0).child(tag(k, t("게임 실행 중", "Game running"), "success")));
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
    col().key("shell").w_full().h_full().px(18.0).pt(4.0).pb(14.0).gap(10.0).child(head).child(el().w_full().h(1.0).fill(theme::line()).mt(-10.0)).child(
        col().key(format!("screen-{}", sel.unwrap_or(0))).w_full().pr(10.0).gap(10.0).child(content).scroll(ScrollSpec { stick_bottom: false }).grow(1.0).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)),
    )
    .child(footer(s, k))
}

fn mods_screen(s: &App, k: &Kit) -> El {
    let Some(x) = &s.scan else { return muted(k, t("게임 폴더를 읽는 중입니다", "Reading the game folder")) };
    let mut out = col().key("mods").w_full().gap(10.0);
    // NeoUMM's top bar: search 280 wide and Clear, then the counts.
    let failed_n = x.report.as_ref().map_or(0, |r| r.failed.len());
    let mut toolbar = row()
        .key("toolbar")
        .w_full()
        .gap(8.0)
        .center_y()
        .child(TextInput::new(&s.search).placeholder(t("모드 검색", "Search mods")).leading_icon(&icons::SEARCH).on_edit(|s: &mut App| &mut s.search).width(Some(280.0)).build(k));
    if !s.search.text.is_empty() {
        toolbar = toolbar.child(Button::new(t("지우기", "Clear")).icon(&icons::CLOSE).variant(ButtonVariant::GhostMuted).on_press(|s: &mut App| s.search = Default::default()).build(k));
    }
    toolbar = toolbar
        .child(spacer())
        .child(
            Button::new(t("직접 설치", "Install from file"))
                .icon(&icons::MANUAL)
                .on_press_tx(|_: &mut App, tx: &mut Tx| {
                    let options = rune::FileDialogOptions { title: t("설치할 모드 파일 (zip, dll)", "Mod file to install (zip, dll)").into(), ..Default::default() }.filter(t("모드", "Mod"), &["zip", "dll"]);
                    tx.open_file(options, |s: &mut App, r, _| {
                        if let Ok(Some(p)) = r {
                            s.install_files(vec![p]);
                        }
                    });
                })
                .build(k),
        )
        .child(muted(k, format!("{} {}", x.mods.len(), t("개 모드", "mods"))));
    if failed_n > 0 {
        toolbar = toolbar.child(row().gap(6.0).center_y().child(rune::icon(&icons::ERROR, 14.0).color(theme::danger())).child(text(format!("{failed_n} {}", t("개 실패", "failed"))).font(k.ty.small).color(theme::danger())));
    }
    out = out.child(toolbar);

    if x.pending > 0 {
        out = out.child(
            card(k, "pending").child(label(k, format!("{} {}", x.pending, t("개 변경이 게임이 꺼지기를 기다립니다", "change(s) wait for the game to close")))),
        );
    }
    let boot = module_of(&x.game).bootstrap(&x.game);
    if x.game.store == "steam" && !boot.launch_option_ok(x.setup.launch_option.as_deref()) {
        let opt = boot.launch_option.clone().unwrap_or_default();
        out = out.child(
            card(k, "launch-option")
                .child(row().gap(8.0).center_y().child(tag(k, t("실행 옵션 필요", "Launch option needed"), "warning")).child(label(k, t("Steam에서 게임 속성 → 실행 옵션에 넣으세요:", "In Steam, put this in the game's Properties → Launch Options:"))))
                .child(text(opt).font(k.ty.mono).color(k.c.text_strong).selectable(true)),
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
                .child(tag(k, format!("{}/{} {}", r.loaded, r.total, t("로드됨", "loaded")), "danger"))
                .child(label(k, format!("{}: {}", t("지난 실행에서 로드되지 않은 모드", "Didn't load last time"), r.failed.join(", ")))),
        );
        let mut buttons = row().gap(8.0).center_y().child(muted(k, t("다음 실행에서 빼려면 끄세요.", "Turn it off to leave it out next time.")));
        for m in failed {
            let key = m.key.clone();
            buttons = buttons.child(
                Button::new(format!("{} {}", m.name, t("끄기", "off")))
                    .variant(ButtonVariant::Warning)
                    .control_size(ControlSize::Small)
                    .on_press(move |s: &mut App| {
                        let key = key.clone();
                        s.change(t("켜기/끄기", "Toggle"), move |g| ops::set_enabled(g, &key, false).map(outcome));
                    })
                    .build(k),
            );
        }
        let dismissed = r.failed.clone();
        buttons = buttons.child(
            Button::new(t("무시", "Dismiss"))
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
        out = out.child(section(k, kind.label(), list.len()));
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
                    s.change(t("켜기/끄기", "Toggle"), move |g| ops::set_enabled(g, &key, !on).map(outcome));
                }).mr(2.0))
                // NeoUMM: a mod's name is bright when it is on, muted when off.
                .child(text(m.name.clone()).font(k.ty.ui_medium).color(if on { theme::text_strong() } else { theme::text2() }))
                .child(muted(k, version));
            if let Some(i) = managed {
                r = r.child(Badge::new(if i.provider == ops::LOCAL { t("직접 설치", "manual").to_string() } else { i.provider.clone() }).build(k));
                if i.unverified {
                    r = r.child(tag(k, t("검증되지 않은 출처", "Unverified source"), "warning"));
                }
                if let Some((_, _, to)) = s.updates.iter().find(|u| u.0 == i.slug) {
                    let (slug, pid, pick) = (i.slug.clone(), i.provider.clone(), i.pick());
                    r = r.child(link(k, &icons::UPDATE, format!("{} {to}", t("업데이트", "Update")), move |s: &mut App| {
                        s.updates.retain(|u| u.0 != slug);
                        s.install(t("업데이트 중", "Updating"), &pid, slug.clone(), pick.clone());
                    }));
                }
                // Picking another branch reinstalls from it; updates follow it from then on.
                if let Some((_, on, bs)) = s.branches.iter().find(|b| b.0 == i.slug) {
                    let (slug, pid, now) = (i.slug.clone(), i.provider.clone(), on.clone());
                    r = r.child(branch_picker(k, bs, on, move |s: &mut App, name| {
                        if name != now {
                            s.updates.retain(|u| u.0 != slug);
                            s.install(t("브랜치 변경 중", "Switching branch"), &pid, slug.clone(), Pick::Named(name));
                        }
                    }));
                }
            }
            if failed.contains(&m.id.to_lowercase()) || failed.contains(&m.name.to_lowercase()) {
                r = r.child(tag(k, t("로드 실패", "Failed to load"), "danger"));
            }
            let target = managed.map(|i| i.slug.clone()).unwrap_or(m.key.clone());
            r = r.child(spacer()).child(muted(k, m.key.clone())).child(
                Button::new(t("삭제", "Remove")).icon(&icons::DELETE)
                    .on_press(move |s: &mut App| {
                        let target = target.clone();
                        s.change(t("삭제 중", "Removing"), move |g| ops::uninstall(g, &target).map(outcome));
                    })
                    .build(k),
            );
            group.push(r);
        }
        out = out.child(rows(format!("group-{}", kind.label()), group));
    }
    if x.mods.is_empty() {
        out = out.child(muted(k, t("설치된 모드가 없습니다. 탐색에서 설치하세요.", "No mods yet. Install some from Explore.")));
    }
    out
}

fn explore_screen(s: &App, k: &Kit) -> El {
    let ps = s.providers();
    let mut names = vec![t("전체", "All").to_string()];
    names.extend(ps.iter().map(|p| p.name.clone()));
    let gv = s.scan.as_ref().map(|x| x.game.version.clone()).unwrap_or_default();
    let mut out = col().key("explore").w_full().gap(10.0).child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.explore).placeholder(t("모드 검색 (Enter)", "Search mods (Enter)")).leading_icon(&icons::SEARCH).on_edit(|s: &mut App| &mut s.explore).on_submit(|s: &mut App, _: &mut Tx| s.load_remote()).width(Some(280.0)).build(k))
            .child(SegmentedControl::new(&names, Some(s.provider_tab)).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| {
                s.provider_tab = i;
                s.load_remote();
            }).build(k))
            .child(spacer())
            .child(Button::new(t("새로고침", "Refresh")).icon(&icons::RELOAD).on_press(|s: &mut App| s.load_remote()).build(k)),
    );
    for e in &s.remote_errors {
        out = out.child(text(e.clone()).font(k.ty.small).color(k.c.danger.fg).wrap());
    }
    let st = s.scan.as_ref().map(|x| &x.st);
    let mut found = Vec::new();
    for m in &s.remote {
        let installed = st.and_then(|st| st.find(&m.slug)).filter(|i| i.provider == m.provider);
        let mut badges = row().gap(6.0).center_y().child(Badge::new(format!("from {}", ps.iter().find(|p| p.id == m.provider).map_or(m.provider.as_str(), |p| p.name.as_str()))).build(k));
        if !m.verified {
            badges = badges.child(tag(k, t("검증되지 않은 출처", "Unverified source"), "warning"));
        }
        if !m.compatible(&gv) {
            badges = badges.child(tag(k, t("이 게임 버전용 아님", "Not for this game version"), "danger"));
        }
        let (slug, pid) = (m.slug.clone(), m.provider.clone());
        // The branch picked here; else the one the installed mod follows; else the default (or the marked beta, with
        // the beta setting on). A mod without branches has none.
        let id = format!("{}/{}", m.provider, m.slug);
        let theirs = installed.and_then(|i| i.branch_of(&m.branches));
        let picked = s.explore_branch.get(&id).and_then(|n| m.branches.iter().find(|b| &b.name == n)).or(theirs).or_else(|| m.branches.iter().find(|b| if s.settings.beta { b.beta } else { b.default }));
        let pick = match picked {
            Some(b) => Pick::Named(b.name.clone()),
            None if s.settings.beta => Pick::Beta,
            None => Pick::Default,
        };
        let action = match installed {
            Some(_) if picked != theirs => Button::new(t("브랜치 변경", "Switch branch")).icon(&icons::UPDATE).variant(ButtonVariant::Submit),
            // Versions of another branch aren't ordered against the default's: its updates come from "Check updates".
            Some(i) if i.pick() != Pick::Default || !neoumm_core::version::is_newer(&m.version, &i.version) => Button::new(t("설치됨", "Installed")).variant(ButtonVariant::Ghost).disabled(true),
            Some(_) => Button::new(t("업데이트", "Update")).icon(&icons::UPDATE).variant(ButtonVariant::Submit),
            None => Button::new(t("설치", "Install")).icon(&icons::INSTALL).variant(ButtonVariant::Contrast),
        }
        .on_press(move |s: &mut App| s.install(t("설치 중", "Installing"), &pid, slug.clone(), pick.clone()))
        .build(k);
        let action = match picked.filter(|_| m.branches.len() > 1) {
            Some(b) => row().gap(8.0).center_y().child(branch_picker(k, &m.branches, &b.name, move |s: &mut App, name| drop(s.explore_branch.insert(id.clone(), name)))).child(action),
            None => action,
        };
        let about = col()
            .grow(1.0)
            .min_w(0.0)
            .gap(4.0)
            .child(row().gap(8.0).center_y().child(text(m.name.clone()).font(k.ty.ui_medium).color(theme::text_strong())).child(muted(k, m.version.clone())).child(muted(k, if m.author.is_empty() { String::new() } else { format!("· {}", m.author) })).child(badges))
            .child(text(m.summary.clone()).font(k.ty.small).color(k.c.text_muted).wrap().max_lines(2));
        found.push(row().key(format!("remote-{}-{}", m.provider, m.slug)).w_full().py(9.0).gap(12.0).center_y().child(about).child(action));
    }
    out = out.child(rows("remote", found));
    if s.remote.is_empty() && s.busy.is_empty() {
        out = out.child(muted(k, t("모드가 없습니다", "No mods")));
    }
    if s.remote_page > 1 || s.remote_more {
        out = out.child(pager(s, k));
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
        t("프로필은 설치된 모드, 켜고 끈 상태, 모드 설정(UserData)을 통째로 저장합니다. 다른 프로필로 바꾸면 지금 상태가 사용 중인 프로필에 저장된 뒤 그 프로필의 상태로 바뀝니다.", "A profile keeps the installed mods, which are on, and their settings (UserData). Switching saves the current state to the active profile, then brings in the other one."),
    ));
    for (name, p) in &x.st.profiles {
        let active = x.st.active_profile.as_deref() == Some(name.as_str());
        let (n1, n2) = (name.clone(), name.clone());
        let mut r = row().key(format!("profile-{name}")).w_full().gap(10.0).center_y().child(heading(k, name.clone())).child(muted(k, match &p.mods {
            Some(m) => format!("{} {} · {} {}", m.len(), t("개 모드", "mods"), p.off.len(), t("개 꺼짐", "off")),
            None => format!("{} {}", p.off.len(), t("개 꺼짐", "off")),
        }));
        r = r.child(spacer());
        if active {
            r = r.child(tag(k, t("사용 중", "Active"), "success"));
        } else {
            r = r
                .child(Button::new(t("적용", "Use")).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                    let n = n1.clone();
                    s.change(t("프로필 적용", "Switching profile"), move |g| ops::profile_apply(g, &n).map(outcome));
                }).build(k))
                .child(Button::new(t("삭제", "Delete")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Small).on_press(move |s: &mut App| {
                    let n = n2.clone();
                    s.change(t("프로필 삭제", "Deleting profile"), move |g| ops::profile_delete(g, &n).map(outcome));
                }).build(k));
        }
        out = out.child(card(k, format!("pc-{name}")).child(r));
    }
    out.child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.profile).placeholder(t("프로필 이름", "Profile name")).on_edit(|s: &mut App| &mut s.profile).width(Some(200.0)).build(k))
            .child(Button::new(t("지금 상태로 저장", "Save current mods")).on_press(|s: &mut App| {
                let name = s.profile.text.trim().to_string();
                if name.is_empty() {
                    return;
                }
                s.profile = TextEdit::new("");
                s.change(t("프로필 저장", "Saving profile"), move |g| ops::profile_save(g, &name).map(outcome));
            }).build(k)),
    )
}

fn settings_screen(s: &App, k: &Kit) -> El {
    let mut out = col().key("settings").w_full().gap(12.0);
    // Game
    if let Some(x) = &s.scan {
        let boot = module_of(&x.game).bootstrap(&x.game);
        let mut c = card(k, "game")
            .child(heading(k, t("게임", "Game")))
            .child(label(k, x.game.root.display().to_string()))
            .child(muted(k, format!("{} {} · {:?} · {:?} · {}{}", x.game.name, x.game.version, x.game.platform, x.game.runtime, x.game.store, x.game.branch.as_deref().map(|b| format!(" ({b})")).unwrap_or_default())))
            .child(muted(k, format!("NeoUMM {}: {}", boot.version, if x.setup.neoumm_current { t("설치됨", "installed") } else { t("설치 필요", "needs installing") })));
        if let Some(opt) = &boot.launch_option {
            c = c.child(row().gap(8.0).center_y().child(muted(k, t("Steam 실행 옵션:", "Steam launch option:"))).child(text(opt.clone()).font(k.ty.mono).color(k.c.text_strong).selectable(true)).child(if boot.launch_option_ok(x.setup.launch_option.as_deref()) { tag(k, t("설정됨", "Set"), "success") } else { tag(k, t("설정 필요", "Not set"), "warning") }));
        }
        c = c.child(
            row()
                .gap(8.0)
                .child(Button::new(t("NeoUMM 다시 설치", "Reinstall NeoUMM")).control_size(ControlSize::Small).on_press(|s: &mut App| {
                    s.change(t("NeoUMM 설치", "Installing NeoUMM"), |g| neoumm_core::game::update_runtime(g, &module_of(g).bootstrap(g)).map(outcome));
                }).build(k))
                .child(Button::new(t("다른 게임 선택", "Choose another game")).variant(ButtonVariant::Ghost).control_size(ControlSize::Small).on_press(|s: &mut App| s.wizard = Some(Wizard::Detect)).build(k)),
        );
        out = out.child(c);
    }
    // Providers
    let mut pc = card(k, "providers").child(heading(k, t("모드 출처 (provider)", "Mod sources (providers)")));
    for p in s.providers() {
        let id = p.id.clone();
        let on = p.enabled;
        let from = if p.module.is_empty() { t("직접 추가", "added by you").to_string() } else { format!("{} {}", t("모듈", "module"), p.module) };
        let mut r = row().key(format!("prov-{}", p.id)).w_full().gap(10.0).center_y().child(switch(k, on, p.name.clone(), false, move |s: &mut App| {
            if on {
                s.settings.disabled_providers.push(id.clone());
            } else {
                s.settings.disabled_providers.retain(|x| *x != id);
            }
            s.save_settings();
            s.remote.clear();
        })).child(label(k, p.name.clone())).child(muted(k, format!("{} · {} · {from}", p.format, p.url)));
        if !p.verified {
            r = r.child(tag(k, t("검증되지 않은 출처", "Unverified source"), "warning"));
        }
        if p.module.is_empty() {
            let id = p.id.clone();
            r = r.child(spacer()).child(Button::new(t("삭제", "Remove")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Mini).on_press(move |s: &mut App| {
                s.settings.providers.retain(|x| x.id != id);
                s.save_settings();
            }).build(k));
        }
        pc = pc.child(r);
    }
    let formats = modules::formats(&s.game_id());
    pc = pc.child(muted(k, t("같은 형식을 쓰는 사이트는 형식과 주소만으로 추가됩니다.", "A site using a known format is added with its format and address."))).child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.prov_id).placeholder(t("이름", "Name")).on_edit(|s: &mut App| &mut s.prov_id).width(Some(120.0)).build(k))
            .child(SegmentedControl::new(&formats, Some(s.prov_format.min(formats.len().saturating_sub(1)))).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| s.prov_format = i).build(k))
            .child(TextInput::new(&s.prov_url).placeholder("https://").on_edit(|s: &mut App| &mut s.prov_url).width(Some(220.0)).build(k))
            .child(Button::new(t("추가", "Add")).control_size(ControlSize::Small).on_press(|s: &mut App| {
                let formats = modules::formats(&s.game_id());
                let (name, url) = (s.prov_id.text.trim().to_string(), s.prov_url.text.trim().to_string());
                let id: String = name.to_lowercase().chars().filter(|c| c.is_ascii_alphanumeric() || *c == '-').collect();
                if id.is_empty() || !url.starts_with("https://") || s.providers().iter().any(|p| p.id == id) {
                    s.notice = Some((t("이름과 https:// 주소가 필요합니다 (이름은 겹치면 안 됩니다)", "Needs a unique name and an https:// address").into(), true));
                    return;
                }
                let format = formats.get(s.prov_format).cloned().unwrap_or_else(|| provider::MODLIST.into());
                s.settings.providers.push(ProviderConfig { id, name, format, url, verified: false, enabled: true, api: None, module: String::new() });
                s.save_settings();
                s.prov_id = TextEdit::new("");
                s.prov_url = TextEdit::new("https://");
            }).build(k)),
    );
    out = out.child(pc);
    // Modules
    let mut mc = card(k, "modules").child(row().w_full().center_y().child(heading(k, t("모듈", "Modules"))).child(spacer()).child(Button::new(t("모듈 확인", "Check modules")).variant(ButtonVariant::Ghost).control_size(ControlSize::Small).on_press(|s: &mut App| s.load_modules(true)).build(k)));
    for m in &s.installed_modules {
        let games = if m.games.is_empty() { t("모든 게임", "every game").to_string() } else { m.games.join(", ") };
        let mut r = row().key(format!("module-{}", m.id)).w_full().gap(10.0).center_y().child(label(k, m.name.clone())).child(muted(k, m.version.clone())).child(muted(k, format!("{games} · {}", m.description))).child(spacer());
        if m.builtin {
            r = r.child(Badge::new(t("기본", "Built in")).build(k));
        } else {
            let id = m.id.clone();
            r = r.child(Button::new(t("삭제", "Remove")).variant(ButtonVariant::GhostMuted).control_size(ControlSize::Mini).on_press(move |s: &mut App| {
                match modules::remove(&id) {
                    Ok(()) => s.installed_modules.retain(|m| m.id != id),
                    Err(e) => s.notice = Some((format!("{e:#}"), true)),
                }
            }).build(k));
        }
        mc = mc.child(r);
    }
    for e in &s.available_modules {
        mc = mc.child(row().w_full().gap(10.0).center_y().child(label(k, e.name.clone())).child(muted(k, format!("{} · {}", e.version, e.description))).child(tag(k, t("받을 수 있음", "Available"), "info")));
    }
    out = out.child(mc);
    // History
    if let Some(x) = &s.scan {
        let mut hc = card(k, "history").child(heading(k, t("변경 기록과 되돌리기", "History and revert"))).child(muted(
            k,
            t("되돌리면 그 변경과 그 뒤의 모든 변경이 취소됩니다. 그 뒤 모드가 바꾼 파일은 지우지 않고 저널의 conflicts에 둡니다.", "Reverting undoes that change and every later one. Files mods changed since are kept in the journal's conflicts folder."),
        ));
        for tx in x.history.iter().rev().take(20) {
            let id = tx.id.clone();
            let mut r = row().key(format!("tx-{}", tx.id)).w_full().gap(10.0).center_y().child(muted(k, tx.created.replace('T', " ").trim_end_matches('Z').to_string())).child(label(k, tx.description.clone()));
            r = r.child(spacer());
            if tx.status == TxStatus::Committed {
                r = r.child(Button::new(t("되돌리기", "Revert")).variant(ButtonVariant::Ghost).control_size(ControlSize::Mini).on_press(move |s: &mut App| {
                    let id = id.clone();
                    s.change(t("되돌리는 중", "Reverting"), move |g| {
                        let v = journal::revert(&g.root, &id)?;
                        let c: usize = v.iter().map(|t| t.conflicts.len()).sum();
                        Ok(format!("{} {}{}", v.len(), t("개 변경을 되돌렸습니다", "change(s) reverted"), if c > 0 { format!(" ({c} {})", t("개는 conflicts에 보관", "kept in conflicts")) } else { String::new() }))
                    });
                }).build(k));
            } else {
                r = r.child(muted(k, t("되돌림", "reverted")));
            }
            hc = hc.child(r);
        }
        out = out.child(hc);
        // Logs
        let mut lc = card(k, "logs").child(heading(k, t("로그", "Logs")));
        for p in module_of(&x.game).log_paths(&x.game) {
            let path = p.clone();
            lc = lc.child(row().w_full().gap(10.0).center_y().child(muted(k, p.display().to_string())).child(spacer()).child(Button::new(t("열기", "Open")).variant(ButtonVariant::Ghost).control_size(ControlSize::Mini).disabled(!p.exists()).on_press(move |_: &mut App| open_path(&path)).build(k)));
        }
        out = out.child(lc);
    }
    // Language
    let ko = i18n::korean();
    out.child(card(k, "lang").child(heading(k, t("언어", "Language"))).child(SegmentedControl::new(&["한국어", "English"], Some(usize::from(!ko))).fit().on_pick(|s: &mut App, i: usize, _: &mut Tx| {
        i18n::set_korean(i == 0);
        s.settings.locale = if i == 0 { "ko".into() } else { "en".into() };
        s.save_settings();
    }).build(k)))
}

fn open_path(p: &std::path::Path) {
    let opener = if cfg!(windows) { "explorer" } else if cfg!(target_os = "macos") { "open" } else { "xdg-open" };
    let _ = std::process::Command::new(opener).arg(p).spawn();
}

fn wizard(s: &App, k: &Kit, w: Wizard) -> El {
    let steps = [t("게임 찾기", "Find the game"), t("미리보기와 동의", "Preview and consent"), t("완료", "Done")];
    let at = [Wizard::Detect, Wizard::Preview, Wizard::Done].iter().position(|x| *x == w).unwrap();
    let mut progress = row().gap(8.0).center_y();
    for (i, st) in steps.iter().enumerate() {
        progress = progress.child(text(format!("{}. {st}", i + 1)).font(if i == at { k.ty.ui_medium } else { k.ty.ui }).color(if i == at { k.c.text_strong } else { k.c.text_faint }));
    }
    let body = match w {
        Wizard::Detect => wizard_detect(s, k),
        Wizard::Preview => wizard_preview(s, k),
        Wizard::Done => wizard_done(s, k),
    };
    col().key("wizard").w_full().h_full().px(18.0).pt(4.0).pb(14.0).gap(12.0)
        .child(row().h(40.0).center_y().child(title(k)).child(muted(k, t("설치", "setup")).pl(8.0)))
        .child(el().w_full().h(1.0).fill(theme::line()).mt(-12.0))
        .child(progress)
        .child(status_bar(s, k))
        .child(col().key(format!("wizard-{at}")).w_full().gap(12.0).child(body).scroll(ScrollSpec { stick_bottom: false }).grow(1.0).shrink().min_h(0.0).scroll_bar_styled(scroll_bar(k)))
}

fn wizard_detect(s: &App, k: &Kit) -> El {
    let mut out = col().w_full().gap(10.0).child(label(k, t("NeoUMM으로 관리할 게임을 고르세요.", "Pick the game to manage with NeoUMM.")));
    for g in &s.games {
        let g2 = g.clone();
        out = out.child(
            card(k, format!("game-{}", g.root.display()))
                .child(row().w_full().gap(10.0).center_y().child(heading(k, format!("{} {}", g.name, g.version))).child(muted(k, format!("{:?} · {}{}", g.platform, g.store, g.branch.as_deref().map(|b| format!(" · {b}")).unwrap_or_default()))).child(spacer()).child(Button::new(t("이 폴더", "Use this")).variant(ButtonVariant::Contrast).control_size(ControlSize::Small).on_press(move |s: &mut App| pick_game(s, g2.clone())).build(k)))
                .child(muted(k, g.root.display().to_string())),
        );
    }
    if s.games.is_empty() && s.busy.is_empty() {
        out = out.child(muted(k, t("Steam에서 지원하는 게임을 찾지 못했습니다. 폴더 경로를 직접 넣으세요.", "No supported game was found in Steam. Type a game's folder below.")));
    }
    // Typing the path also works where no file dialog (XDG portal) is available.
    out.child(
        row()
            .w_full()
            .gap(8.0)
            .center_y()
            .child(TextInput::new(&s.path).placeholder(t("게임 폴더 경로", "Game folder path")).on_edit(|s: &mut App| &mut s.path).width(Some(420.0)).build(k))
            .child(Button::new(t("열기", "Open")).on_press(|s: &mut App| match neoumm_cli::open(s.path.text.trim().into()) {
                Ok(g) => pick_game(s, g),
                Err(e) => s.notice = Some((format!("{e:#}"), true)),
            }).build(k)),
    )
    .child(if s.scan.is_some() { Button::new(t("건너뛰기", "Skip")).variant(ButtonVariant::Ghost).on_press(|s: &mut App| s.wizard = None).build(k) } else { el() })
}

fn pick_game(s: &mut App, g: GameInstall) {
    s.settings.games.insert(g.module.clone(), g.root.display().to_string());
    s.settings.current = g.module.clone();
    // Another game's mods, updates and branches aren't this one's.
    (s.remote, s.updates, s.branches) = Default::default();
    s.save_settings();
    s.wizard = Some(Wizard::Preview);
    s.consent = false;
    s.rescan(g);
}

fn wizard_preview(s: &App, k: &Kit) -> El {
    let Some(x) = &s.scan else { return muted(k, t("게임 폴더를 읽는 중입니다", "Reading the game folder")) };
    let p = &x.plan;
    let mut out = col().w_full().gap(10.0);
    let mut found = row().gap(6.0).center_y().child(label(k, t("지금 있는 로더:", "Loaders found:")));
    for l in &x.setup.loaders {
        found = found.child(Badge::new(l.kind.clone()).build(k));
    }
    if x.setup.loaders.is_empty() {
        found = found.child(muted(k, t("없음", "none")));
    }
    out = out.child(card(k, "where").child(heading(k, x.game.root.display().to_string())).child(found).child(muted(k, format!("{} {}", x.mods.len(), t("개 모드", "mods")))));
    let mut changes = card(k, "steps").child(heading(k, t("바뀌는 것", "What changes")));
    for st in &p.steps {
        let (what, why) = match st {
            Step::Remove { path, why } => (format!("{} {path}", t("삭제", "Remove")), why),
            Step::Move { from, to, why } => (format!("{} {from} → {to}", t("이동", "Move")), why),
            Step::Restore { from, to, why } => (format!("{} {to} ← {from}", t("복원", "Restore")), why),
            Step::Disable { key, why } => (format!("{} {key}", t("끄기", "Turn off")), why),
        };
        changes = changes.child(col().gap(2.0).child(label(k, what)).child(muted(k, why.clone())));
    }
    changes = changes.child(label(k, format!("{} NeoUMM {} ({} {})", t("설치", "Install"), p.runtime_version, module_of(&x.game).bootstrap(&x.game).files.len(), t("개 파일", "files"))));
    out = out.child(changes);
    if !p.kept.is_empty() {
        out = out.child(card(k, "kept").child(heading(k, t("그대로 두는 것 (설정 포함)", "Left as they are (settings included)"))).child(text(p.kept.join(", ")).font(k.ty.small).color(k.c.text_muted).wrap()));
    }
    for w in &p.warnings {
        out = out.child(row().gap(8.0).center_y().child(tag(k, t("확인", "Note"), "warning")).child(text(w.clone()).font(k.ty.small).color(k.c.text_base).wrap().grow(1.0).min_w(0.0)));
    }
    out = out.child(muted(k, t("지우는 파일은 모두 저널에 보관되어 설정에서 언제든 원래대로 되돌릴 수 있습니다.", "Everything removed is kept in the journal; Settings can put it back at any time.")));
    if let Some(b) = &p.blocked {
        out = out.child(card(k, "blocked").child(tag(k, t("이전할 수 없음", "Can't migrate"), "danger")).child(text(b.clone()).font(k.ty.small).color(k.c.text_base).wrap()));
    }
    out.child(switch(k, s.consent, t("위 변경 내용을 확인했고 동의합니다", "I've read the changes above and agree"), true, |s: &mut App| s.consent = !s.consent)).child(
        row()
            .gap(8.0)
            .child(Button::new(t("이전", "Back")).variant(ButtonVariant::Ghost).on_press(|s: &mut App| s.wizard = Some(Wizard::Detect)).build(k))
            .child(Button::new(t("NeoUMM으로 이전", "Move to NeoUMM")).variant(ButtonVariant::Contrast).disabled(!s.consent || p.blocked.is_some() || s.running).on_press(|s: &mut App| {
                let Some(x) = &s.scan else { return };
                let (g, plan) = (x.game.clone(), x.plan.clone());
                s.job(t("이전 중", "Migrating"), move || Msg::Migrated(neoumm_core::game::apply_migration(&g, &plan, &module_of(&g).bootstrap(&g)).map(|t| t.id).map_err(|e| format!("{e:#}"))));
            }).build(k))
            .child(if s.running { muted(k, t("게임을 먼저 종료하세요", "Close the game first")) } else { el() }),
    )
}

fn wizard_done(s: &App, k: &Kit) -> El {
    let mut out = col().w_full().gap(10.0).child(row().gap(8.0).center_y().child(tag(k, t("완료", "Done"), "success")).child(label(k, t("NeoUMM으로 이전했습니다.", "Moved to NeoUMM."))));
    if let Some(x) = &s.scan {
        let boot = module_of(&x.game).bootstrap(&x.game);
        if let Some(opt) = &boot.launch_option {
            out = out.child(
                card(k, "launch")
                    .child(label(k, t("Steam에서 게임 속성 → 실행 옵션에 다음을 넣으세요:", "In Steam, open the game's Properties → Launch Options and enter:")))
                    .child(text(opt.clone()).font(k.ty.mono).color(k.c.text_strong).selectable(true))
                    .child(if boot.launch_option_ok(x.setup.launch_option.as_deref()) { tag(k, t("이미 설정되어 있습니다", "Already set"), "success") } else { el() }),
            );
        }
    }
    out = out.child(muted(k, t("처음 실행한 뒤 로드에 실패한 모드가 있으면 모드 화면에 표시되고, 거기서 되돌릴 수 있습니다.", "After the first launch, mods that failed to load show on the Mods screen, with a way back.")));
    out.child(row().child(Button::new(t("모드 관리로", "Go to my mods")).variant(ButtonVariant::Contrast).on_press(|s: &mut App| s.wizard = None).build(k)))
}

// ---- headless scenes ----

fn demo_scan() -> Scan {
    use neoumm_core::game::{Loader, Platform, Runtime};
    let game = GameInstall {
        module: "adofai".into(),
        name: "A Dance of Fire and Ice".into(),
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
        unverified: provider == "tuf",
        branch: String::new(),
        beta: false,
    };
    let mut st = state::State::default();
    st.mods = vec![inst("quartz", "Quartz", "2.1.1", "modlist", &["Mods/Quartz/Info.json"]), inst("tufreplay", "TUFReplay", "1.2.2", "tuf", &["Mods/TUFReplay/Info.json"]), inst("overlayer", "Overlayer", "5.9.1", "modlist", &["Mods/Overlayer/Overlayer.dll"])];
    st.profiles.insert("casual".into(), state::Profile { mods: Some(vec!["Mods/Overlayer".into(), "Mods/TUFReplay".into(), "Mods/JALib".into()]), ..Default::default() });
    st.profiles.insert("tournament".into(), state::Profile { mods: Some(vec!["Mods/Overlayer".into(), "Mods/TUFReplay".into()]), off: vec!["Mods/Overlayer".into()], ..Default::default() });
    st.active_profile = Some("casual".into());
    let plan = MigrationPlan {
        steps: vec![
            Step::Remove { path: "MelonLoader".into(), why: t("MelonLoader; NeoUMM이 MelonLoader 모드를 직접 실행합니다", "MelonLoader; NeoUMM runs MelonLoader mods itself").into() },
            Step::Remove { path: "Plugins/UMMBridge.dll".into(), why: t("UMMBridge; NeoUMM이 UMM 모드를 직접 실행합니다", "UMMBridge; NeoUMM runs UMM mods itself").into() },
            Step::Move { from: "UMMMods/Quartz".into(), to: "Mods/Quartz".into(), why: t("NeoUMM에서 UMM 모드는 Mods/에 있습니다", "UMM mods live in Mods/ under NeoUMM").into() },
            Step::Move { from: "Mods/Overlayer.dll".into(), to: "Mods/Overlayer/Overlayer.dll".into(), why: t("NeoUMM은 MelonLoader 모드를 Mods/ 안의 자기 폴더에서 로드합니다", "NeoUMM loads MelonLoader mods from their own folder in Mods/").into() },
            Step::Disable { key: "Mods/Quartz.Bootstrap".into(), why: t("Mods/Quartz와 같은 모드라 하나만 남깁니다", "the same mod as Mods/Quartz, which is kept").into() },
        ],
        kept: vec!["Mods".into(), "UserLibs".into(), "UserData".into(), "Mods/StutterFix/Settings.xml".into()],
        warnings: vec![format!("{} ./run.sh %command%", t("Steam 실행 옵션을 이렇게 설정하세요:", "Set the Steam launch option to:"))],
        blocked: None,
        runtime_version: neoumm_payload::VERSION.into(),
        launch_option: Some("./run.sh %command%".into()),
    };
    let tx = |id: &str, kind: &str, d: &str, status| Transaction { schema: 1, id: id.into(), kind: kind.into(), description: d.into(), created: "2026-11-09T13:00:00Z".into(), status, entries: vec![], conflicts: vec![] };
    Scan {
        setup: ExistingSetup {
            loaders: vec![Loader { kind: "melonloader".into(), detail: "0.7.3".into() }, Loader { kind: "ummbridge".into(), detail: String::new() }],
            mods: mods.clone(),
            duplicates: vec![],
            neoumm_current: true,
            launch_option: Some("./run.sh %command%".into()),
        },
        plan,
        mods,
        st,
        report: Some(LoadReport { loaded: 3, total: 4, failed: vec!["TUFReplay".into()] }),
        history: vec![tx("1-migrate", "migrate", "Move the existing mod setup to NeoUMM", TxStatus::Committed), tx("2-install", "install", "Install TUFReplay 1.2.2", TxStatus::Committed)],
        pending: 0,
        running: false,
        game,
    }
}

fn demo_remote() -> Vec<RemoteMod> {
    let r = |p: &str, slug: &str, name: &str, v: &str, author: &str, summary: &str, verified, gv: &[&str]| RemoteMod {
        provider: p.into(),
        slug: slug.into(),
        name: name.into(),
        version: v.into(),
        summary: summary.into(),
        author: author.into(),
        downloads: 0,
        deps: vec![],
        loaders: vec![],
        game_versions: gv.iter().map(|s| s.to_string()).collect(),
        page_url: String::new(),
        verified,
        branches: if slug == "quartz" { ["main", "alpha"].iter().map(|n| Branch { name: n.to_string(), version: String::new(), default: *n == "main", beta: *n == "alpha" }).collect() } else { Vec::new() },
        deprecated_after: None,
        download_url: String::new(),
        sha256: None,
    };
    vec![
        r("modlist", "overlayer", "Overlayer", "5.9.1", "modlist.org", "Custom UI overlay for ADOFAI.", true, &[]),
        r("modlist", "quartz", "Quartz", "2.1.1", "koren", "All-in-one quality-of-life mod.", true, &["3.4.0"]),
        r("modlist", "adofai-fmod", "ADOFAI Fmod", "1.0.3", "", "FMOD audio for older builds.", true, &["2.8.1"]),
        r("tuf", "tufreplay", "TUFReplay", "1.2.2", "Impl", "Records your runs and replays them.", false, &[]),
    ]
}

fn scene(s: &mut App, screen: Screen) {
    i18n::set_korean(true);
    s.scan = Some(demo_scan());
    s.screen = screen;
    // Long enough to scroll.
    s.remote = (0..4).flat_map(|i| demo_remote().into_iter().map(move |mut m| { m.slug = format!("{}-{i}", m.slug); m })).collect();
    (s.remote_page, s.remote_more, s.remote_pages) = (6, true, Some(12));
    s.updates = vec![("quartz".into(), "2.1.1".into(), "2.2.0".into())];
    s.branches = demo_remote().into_iter().filter(|m| !m.branches.is_empty()).map(|m| (m.slug, "main".into(), m.branches)).collect();
    s.installed_modules = modules::installed();
}

const SCENES: &[(&str, fn(&mut App))] = &[
    ("wizard", |s| {
        i18n::set_korean(true);
        s.games = vec![demo_scan().game];
        s.wizard = Some(Wizard::Detect);
    }),
    ("preview", |s| {
        i18n::set_korean(true);
        s.scan = Some(demo_scan());
        s.consent = true;
        s.wizard = Some(Wizard::Preview);
    }),
    ("done", |s| {
        i18n::set_korean(true);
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
        i18n::set_korean(false);
    }),
];

fn fonts() -> &'static [&'static [u8]] {
    static F: OnceLock<Vec<&'static [u8]>> = OnceLock::new();
    F.get_or_init(|| ["UnityModManager/Pretendard-Regular.otf", "UnityModManager/Pretendard-SemiBold.otf"].iter().filter_map(|f| neoumm_payload::file(f)).collect())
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
            families: ("Pretendard", "ui-monospace"),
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
        let msg = format!("{}\n\n{why}\n\n{}", t("설치기 창을 열지 못했습니다 (그래픽 문제).", "The installer window couldn't open (a graphics problem)."), t("명령줄 설치기 neoumm으로도 같은 작업을 할 수 있습니다.", "The command-line installer, neoumm, does the same things."));
        eprintln!("{msg}");
        #[cfg(windows)]
        win::error_box(&msg);
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Every scene builds in both themes and both languages (no GPU needed).
    #[test]
    fn every_scene_builds() {
        for (name, setup) in SCENES {
            for dark in [false, true] {
                let mut s = init();
                s.demo = true;
                setup(&mut s);
                for ko in [true, false] {
                    i18n::set_korean(ko);
                    let _ = page(&s, kit(dark));
                }
                assert!(s.scan.is_some() || !s.games.is_empty(), "{name}");
            }
        }
    }
}
