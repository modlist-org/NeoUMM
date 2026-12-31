(() => {
  const select = document.querySelector('select');
  const theme = document.querySelector('.theme');
  const scheme = document.querySelector('meta[name=color-scheme]');
  const system = matchMedia('(prefers-color-scheme: dark)');
  const primary = document.querySelector('.primary');
  const other = document.querySelector('.other');
  const buttons = document.querySelectorAll('[data-view]');
  const nodes = [...document.querySelectorAll('[data-t]')];
  const copy = {
    ko: {
      light: '라이트 모드로 전환', dark: '다크 모드로 전환',
      ...Object.fromEntries(nodes.map(node => [node.dataset.t, node.textContent])),
      page: document.title, language: '언어', choose: '설치 파일 선택', direct: '$ 다운로드', other: '다른 운영체제',
      wizard: '게임 선택', preview: '마이그레이션 미리보기', ingame: '게임 내 탐색',
      mods: ['모드', '미리보기에서 모드를 켜고 꺼 보세요. 실제 게임에는 영향을 주지 않습니다.'],
      explore: ['탐색', '모드를 검색하고 설치해 보세요.'],
      settings: ['설정', '게임 정보와 언어 설정을 확인하세요.'],
      profiles: ['프로필', '연습용과 대회용 설정을 따로 저장하고, 전환 전에 적용할 모드를 확인하세요.'],
      history: ['변경 기록', '설치나 업데이트 후 문제가 생기면 변경 기록에서 이전 상태로 돌아가세요.'],
    },
    en: {
      light: 'Switch to light mode', dark: 'Switch to dark mode',
      page: 'NeoUMM · Unity mod manager', language: 'Language', title: 'Unity mods,', accent: 'in one place',
      screenshots: 'Installer and in-game screenshots', wizard: 'Game selection', preview: 'Migration preview', ingame: 'In-game Explore',
      intro: 'Run UMM, MelonLoader and BepInEx mods together in the same game.',
      choose: 'Choose an installer', direct: 'Download for $', other: 'Other platforms',
      mods: ['Mods', 'Try toggling mods in this preview. Your game stays unchanged.'],
      explore: ['Explore', 'Search the sample catalog and try installing a mod.'],
      settings: ['Settings', 'Check game details and language settings.'],
      profiles: ['Profiles', 'Save separate setups for practice and tournaments. Review the mod list before switching.'],
      history: ['History', 'If an install or update breaks your setup, go back to a working version.'],
      download: 'Downloads', releases: 'All releases and CLI ↗', help: 'Setup guide', docs: 'Docs',
      start: 'How do I get started?',
      setup: 'Close the game and select it in NeoUMM. If it’s missing, enter the game folder path. Review the file changes before installing.',
      support: 'Which games and mods work?',
      compat: 'NeoUMM supports Unity games built with Mono or IL2CPP. Check that each mod supports your game version and operating system.',
      compatLink: 'Check compatibility ↗', steam: 'Do I need Steam launch options?',
      launch: 'Windows needs no extra setup. On Linux or macOS, copy the command shown in the installer into the game’s Properties → Launch Options in Steam.',
      overlay: 'How do I find mods in the game?',
      browse: 'Press Ctrl + F10 and open Explore. Restart the game to load newly installed mods.',
      undo: 'Can I go back to my old setup?',
      restore: 'Close the game and select a change in History. Reverting undoes that change and everything after it. You can revert up to 50 changes.',
    },
    'zh-CN': {
      light: '切换到浅色模式', dark: '切换到深色模式',
      page: 'NeoUMM · Unity 模组管理器', language: '语言', title: 'Unity 模组，', accent: '集中管理',
      screenshots: '查看安装器和游戏截图', wizard: '选择游戏', preview: '迁移预览', ingame: '游戏内浏览',
      intro: '在同一款游戏中同时使用 UMM、MelonLoader 和 BepInEx 模组。',
      choose: '选择安装包', direct: '下载 $ 版', other: '其他平台',
      mods: ['模组', '在预览中试着开关模组，不会影响实际游戏。'],
      explore: ['浏览', '搜索并试装示例模组。'],
      settings: ['设置', '查看游戏信息和语言设置。'],
      profiles: ['配置', '分别保存练习和比赛配置，切换前先查看将要使用的模组。'],
      history: ['更改记录', '如果安装或更新后出现问题，可从更改记录中还原之前的配置。'],
      download: '下载', releases: '所有版本和命令行工具 ↗', help: '安装指南', docs: '文档',
      start: '如何开始？', setup: '关闭游戏，在 NeoUMM 中选择游戏。如果列表中没有，请输入游戏文件夹路径。安装前请确认文件更改。',
      support: '支持哪些游戏和模组？', compat: '支持基于 Mono 和 IL2CPP 的 Unity 游戏。请先确认模组支持你的游戏版本和操作系统。',
      compatLink: '查看兼容性 ↗', steam: '需要设置 Steam 启动选项吗？',
      launch: 'Windows 无需额外设置。在 Linux 和 macOS 上，请将安装程序显示的命令粘贴到 Steam 游戏属性 → 启动选项。',
      overlay: '如何在游戏中查找模组？', browse: '按 Ctrl + F10 打开探索选项卡。重启游戏即可加载新安装的模组。',
      undo: '能恢复原来的配置吗？', restore: '关闭游戏，在更改记录中选择要还原的操作。该操作及其后的所有更改都会撤销。最多可还原最近 50 项更改。',
    },
  };

  const url = new URL(location.href);
  let saved;
  try { saved = localStorage.getItem('neoumm-lang'); } catch {}
  const locales = [url.searchParams.get('lang'), saved, ...navigator.languages];
  const language = locales.map(tag => tag?.toLowerCase().split('-')[0])
    .find(id => ['ko', 'en', 'zh'].includes(id)) || 'ko';
  const platform = navigator.userAgentData?.platform || navigator.platform;
  const mobile = /Android|iPhone|iPad|Mobile/i.test(navigator.userAgent);
  const os = !mobile && (/^Win/.test(platform) ? 'windows' : /^Linux/.test(platform) && /x86_64|amd64/i.test(navigator.userAgent) ? 'linux' : null);
  const file = os && document.getElementById(os);
  let view = 'mods';

  function updateTheme() {
    const dark = scheme.content === 'dark' || (scheme.content === 'light dark' && system.matches);
    theme.classList.toggle('is-dark', dark);
    theme.title = copy[select.value][dark ? 'light' : 'dark'];
    theme.setAttribute('aria-label', theme.title);
  }
  theme.onclick = () => {
    const dark = !theme.classList.contains('is-dark');
    scheme.content = dark === system.matches ? 'light dark' : dark ? 'dark' : 'light';
    updateTheme();
    try {
      if (scheme.content === 'light dark') localStorage.removeItem('neoumm-theme');
      else localStorage.setItem('neoumm-theme', scheme.content);
    } catch {}
  };
  system.addEventListener('change', updateTheme);
  window.addEventListener('storage', event => {
    if (event.key !== 'neoumm-theme' && event.key !== null) return;
    scheme.content = ['light', 'dark'].includes(event.newValue) ? event.newValue : 'light dark';
    updateTheme();
  });

  function render() {
    const lang = select.value;
    const t = copy[lang];
    document.documentElement.lang = lang;
    document.title = t.page;
    document.querySelector('meta[name=description]').content = t.intro;
    select.setAttribute('aria-label', t.language);
    updateTheme();
    for (const node of nodes) node.textContent = t[node.dataset.t];
    primary.querySelector('span').textContent = file ? t.direct.replace('$', file.firstChild.textContent.trim()) : t.choose;
    other.textContent = t.other;
    for (const button of buttons) {
      const key = button.dataset.view;
      button.querySelector('span').textContent = t[key][0];
      button.setAttribute('aria-pressed', key === view);
    }
    document.querySelector('figcaption p').textContent = t[view][1];
    const gallery = document.querySelector('.gallery');
    if (gallery.lang !== lang) {
      gallery.lang = lang;
      gallery.replaceChildren(...['mods', 'explore', 'profiles', 'history', 'settings', 'wizard', 'preview', 'ingame'].map(key => {
        const game = key === 'ingame';
        const suffix = lang === (game ? 'en' : 'ko') ? '' : `-${lang}`;
        const link = document.createElement('a');
        link.href = `./assets/screen-${game ? 'ingame-explore' : key}${suffix}.webp`;
        const image = new Image(game ? 1920 : 1960, game ? 1080 : 1360);
        image.loading = 'lazy';
        image.alt = '';
        image.src = link.href;
        link.append(image, Array.isArray(t[key]) ? t[key][0] : t[key]);
        return link;
      }));
    }
  }

  if (file) {
    primary.href = file.href;
    other.hidden = false;
  }
  select.value = language === 'zh' ? 'zh-CN' : language;
  select.onchange = () => {
    render();
    try { localStorage.setItem('neoumm-lang', select.value); } catch {}
    if (url.searchParams.has('lang')) {
      const current = new URL(location.href);
      current.searchParams.set('lang', select.value);
      history.replaceState(null, '', current);
    }
  };
  for (const button of buttons) button.onclick = () => {
    view = button.dataset.view;
    render();
  };
  render();
  theme.hidden = select.hidden = false;
})();
