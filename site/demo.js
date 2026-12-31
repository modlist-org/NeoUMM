(() => {
  const demo = document.querySelector('.demo');
  const workspace = demo.querySelector('.workspace');
  const locale = document.querySelector('nav select');
  const notice = demo.querySelector('output');
  const labels = {
    ko: {
      confirm: '$ 프로필을 적용할까요?', cancel: '취소',
      check: '업데이트 확인', latest: '모든 모드가 최신이에요.', all: '전체', refreshed: '검색 결과를 새로고침했어요.',
      advanced: '고급 설정', reloadMods: '모드 목록 다시 읽기', reload: '다시 읽기', restart: '미리보기 초기화',
      hint: '모드 파일을 직접 추가하거나 수정한 경우 사용하세요.', loaded: '미리보기 모드 목록을 다시 읽었어요.',
      refresh: '새로고침', search: '모드 검색', count: '모드 $개', file: '파일로 설치', manual: '직접 설치',
      update: '업데이트', remove: '삭제', play: '실행', vanilla: '바닐라로 실행', install: '설치',
      installed: '설치됨', none: '표시할 모드가 없어요.', empty: '변경 기록이 없어요.', use: '적용', active: '사용 중', off: '꺼짐', on: '켜짐',
      save: '지금 상태로 저장', name: '프로필 이름', game: '게임', language: '언어', undo: '되돌리기',
      about: '전환하면 현재 프로필에 모드와 설정을 저장한 뒤 선택한 구성을 불러와요.',
      revert: '되돌리면 해당 변경과 그 뒤의 모든 변경이 취소돼요.', reset: '미리보기를 초기화했어요.',
      folder: '모드 폴더 열기', local: '폴더 열기, 파일 설치, 게임 실행은 NeoUMM 앱에서 할 수 있어요.',
    },
    en: {
      confirm: 'Apply $?', cancel: 'Cancel',
      check: 'Check for updates', latest: 'Everything is up to date.', all: 'All', refreshed: 'Search results refreshed.',
      advanced: 'Advanced settings', reloadMods: 'Reload mod list', reload: 'Reload', restart: 'Reset preview',
      hint: 'Reload the list after adding or editing mod files manually.', loaded: 'Preview mod list reloaded.',
      refresh: 'Refresh', search: 'Search mods', count: '$ mods', file: 'Install from file', manual: 'manual',
      update: 'Update', remove: 'Remove', play: 'Play', vanilla: 'Play vanilla', install: 'Install',
      installed: 'Installed', none: 'No mods to show.', empty: 'No changes yet.', use: 'Use', active: 'Active', off: 'Off', on: 'On',
      save: 'Save current mods', name: 'Profile name', game: 'Game', language: 'Language', undo: 'Revert',
      about: 'Switching saves your mods and settings to the active profile before loading the selected setup.',
      revert: 'Reverting undoes that change and every later one.', reset: 'Preview reset.',
      folder: 'Open Mods folder', local: 'Open folders, install files and launch games in the NeoUMM app.',
    },
    'zh-CN': {
      confirm: '应用配置 $？', cancel: '取消',
      check: '检查更新', latest: '所有模组均为最新。', all: '全部', refreshed: '搜索结果已刷新。',
      advanced: '高级设置', reloadMods: '重新加载模组列表', reload: '重新加载', restart: '重置预览',
      hint: '手动添加或修改模组文件后，请重新加载列表。', loaded: '已重新加载预览模组列表。',
      refresh: '刷新', search: '搜索模组', count: '$ 个模组', file: '从文件安装', manual: '手动安装',
      update: '更新', remove: '删除', play: '启动', vanilla: '以原版启动', install: '安装',
      installed: '已安装', none: '没有可显示的模组。', empty: '暂无更改记录。', use: '使用', active: '使用中', off: '关闭', on: '开启',
      save: '保存当前状态', name: '配置名称', game: '游戏', language: '语言', undo: '还原',
      about: '切换前会先将模组和设置保存到当前配置，再加载所选配置。',
      revert: '还原会撤销该更改及之后的所有更改。', reset: '已重置预览。',
      folder: '打开模组文件夹', local: '请在 NeoUMM 应用中打开文件夹、安装文件和启动游戏。',
    },
  };
  const catalog = [
    ['Quartz', '2.1.1', 'UMM', 'modlist.org'],
    ['Stutter Fix', '2.8.1', 'UMM'],
    ['TUFReplay', '1.2.2', 'UMM', 'tuf'],
    ['Overlayer', '5.9.1', 'MelonLoader', 'modlist.org'],
    ['Potassium', '', 'MelonLoader'],
    ['ADOFAI Renderer', '1.0.3', 'UMM', 'modlist.org'],
  ];
  const icon = id => `<svg aria-hidden="true"><use href="#${id}"/></svg>`;
  const count = n => locale.value === 'en' && n === 1 ? '1 mod' : t.count.replace('$', n);
  const tab = id => demo.querySelector(`[data-view="${id}"]`);
  let t, profiles, current, changes, timer;
  let view = 'mods';
  const active = () => profiles.get(current);

  function reset() {
    // A missing key means uninstalled. Disabled mods stay in the profile.
    profiles = new Map([
      ['casual', { mods: {0:true, 1:true, 3:true, 4:true}, vanilla:false }],
      ['tournament', { mods: {2:true, 3:false}, vanilla:true }],
    ]);
    current = 'casual';
    changes = [];
    record('install', 'TUFReplay 1.2.2');
    active().mods[2] = true;
    record('off', 'Potassium');
    active().mods[4] = false;
  }

  function record(action, name) {
    changes.unshift({ action, name, current, profiles: structuredClone(profiles), time: new Date().toLocaleTimeString(locale.value) });
    if (changes.length > 50) changes.pop();
  }

  function message(text) {
    clearTimeout(timer);
    notice.textContent = text;
    notice.hidden = false;
    timer = setTimeout(() => notice.hidden = true, 3000);
  }

  function library() {
    const state = active();
    const explore = view === 'explore';
    workspace.innerHTML = `<div class="tools">
      <label class="search">${icon('search')}<input type="search" placeholder="${t.search}" aria-label="${t.search}"></label>
      ${explore ? `<button data-refresh class="solid" aria-label="${t.refresh}" title="${t.refresh}">${icon('reload')}</button>
      <div class="providers"><button data-provider="" aria-pressed="true">${t.all}</button><button data-provider="modlist.org" aria-pressed="false">modlist.org</button><button data-provider="tuf" aria-pressed="false">TUF</button></div>` : `<small>${count(Object.keys(state.mods).length)}</small>
      <label class="vanilla"><input type="checkbox" role="switch" ${state.vanilla ? 'checked' : ''}>Vanilla UMM</label>
      <button class="solid" data-file>${t.folder}</button>
      <button class="solid" data-file>${icon('manual')}${t.file}</button>`}
    </div><div class="results"></div>`;
    const search = workspace.querySelector('input[type=search]');
    const results = workspace.querySelector('.results');
    let provider = '';
    function filter() {
      const query = search.value.trim().toLowerCase();
      results.replaceChildren();
      for (const group of explore ? [null] : ['UMM', 'MelonLoader']) {
        const rows = catalog.map(([name, version, loader, source], i) => {
          const installed = i in state.mods;
          const folder = `Mods/${name.replaceAll(' ', '')}`;
          if (explore ? !source || (provider && provider !== source) : group !== loader || !installed) return '';
          if (!`${name} ${folder}`.toLowerCase().includes(query)) return '';
          const enabled = state.mods[i];
          const update = i === 0 && !state.updated && installed;
          return `<div class="mod-row">
            ${explore ? '' : `<input type="checkbox" role="switch" aria-label="${name}" data-mod="${i}" ${enabled ? 'checked' : ''}>`}
            <div class="mod-info"><b>${name}</b> <small>${!i && state.updated ? '2.2.0' : version}</small></div>
            ${update ? `<button class="update" data-update="${i}">${icon('update')}${t.update} 2.2.0</button>` : ''}
            <small class="source">${source || t.manual}</small>
            ${!explore ? `<button data-remove="${i}" aria-label="${t.remove} ${name}">${icon('delete')}</button>`
              : installed ? `<small>${t.installed}</small>` : `<button class="mint" data-install="${i}">${t.install}</button>`}
          </div>`;
        }).filter(Boolean);
        if (rows.length) results.insertAdjacentHTML('beforeend', `${explore ? '' : `<h3>${group} <small>${rows.length}</small></h3>`}<div class="mod-list">${rows.join('')}</div>`);
      }
      if (!results.children.length) results.textContent = t.none;
    }
    search.oninput = filter;
    if (explore) {
      const providers = workspace.querySelectorAll('[data-provider]');
      for (const button of providers) button.onclick = () => {
        provider = button.dataset.provider;
        for (const item of providers) item.setAttribute('aria-pressed', item === button);
        filter();
      };
      workspace.querySelector('[data-refresh]').onclick = () => {
        filter();
        message(t.refreshed);
      };
    }
    results.onclick = event => {
      const button = event.target.closest('button');
      if (!button) return;
      const {remove, update, install} = button.dataset;
      const id = remove ?? update ?? install;
      record(remove ? 'remove' : update ? 'update' : 'install', catalog[id][0]);
      if (remove) delete state.mods[id];
      else if (update) state.updated = true;
      else state.mods[id] = true;
      filter();
      if (!explore) workspace.querySelector('.tools small').textContent = count(Object.keys(state.mods).length);
    };
    workspace.onchange = event => {
      const input = event.target;
      if (input.type !== 'checkbox') return;
      const id = input.dataset.mod;
      record(input.checked ? 'on' : 'off', id ? catalog[id][0] : 'Vanilla UMM');
      if (id) state.mods[id] = input.checked;
      else state.vanilla = input.checked;
    };
    filter();
  }

  function profileList() {
    workspace.innerHTML = `<form class="tools"><input required maxlength="40" aria-label="${t.name}" placeholder="${t.name}"><button class="solid" disabled>${t.save}</button></form><p>${t.about}</p>`;
    const form = workspace.querySelector('form');
    const input = form.querySelector('input');
    input.oninput = () => form.querySelector('button').disabled = !input.value.trim() || profiles.has(input.value.trim());
    form.onsubmit = e => {
      e.preventDefault();
      const name = input.value.trim();
      if (!name || profiles.has(name)) return;
      record('save', name);
      profiles.set(name, structuredClone(active()));
      render();
    };
    for (const [name, state] of profiles) {
      const panel = document.createElement('div');
      panel.className = 'demo-card profile';
      const entries = Object.entries(state.mods);
      const contents = entries.map(([id, on]) => `<div>${catalog[id][0]}<small>${on ? t.on : t.off}</small></div>`).join('') || t.none;
      panel.innerHTML = `<details><summary><b></b><small>${count(entries.length)}</small>${state.vanilla ? 'Vanilla UMM' : ''}</summary>
        ${contents}
        </details>${current === name ? `<span>${t.active}</span>` : `<button class="mint">${t.use}</button>`}`;
      panel.querySelector('b').textContent = name;
      const use = panel.querySelector('button');
      if (use) use.onclick = () => {
        const dialog = document.createElement('dialog');
        dialog.setAttribute('aria-labelledby', 'confirm-profile');
        dialog.innerHTML = `<h1 id="confirm-profile"></h1><p>${t.about}</p>
          <h3>${state.vanilla ? 'Vanilla UMM' : 'NeoUMM'}</h3>${contents}
          <form method="dialog"><button autofocus>${t.cancel}</button><button class="mint" value="apply">${t.use}</button></form>`;
        dialog.querySelector('h1').textContent = t.confirm.replace('$', () => name);
        dialog.onclose = () => {
          dialog.remove();
          if (dialog.returnValue !== 'apply') return;
          record('use', name);
          current = name;
          tab('mods').click();
          tab('mods').focus({preventScroll: true});
        };
        demo.append(dialog);
        dialog.showModal();
      };
      workspace.append(panel);
    }
  }

  function historyList() {
    workspace.innerHTML = `<div class="demo-card"><h3>${tab(view).textContent}</h3><p>${t.revert}</p></div>`;
    const card = workspace.firstChild;
    if (!changes.length) card.append(t.empty);
    changes.forEach((change, index) => {
      const row = document.createElement('div');
      row.innerHTML = `<small>${change.time}</small><span></span><button class="solid" aria-label="${t.undo}">${icon('undo')}</button>`;
      row.querySelector('span').textContent = `${change.name} · ${t[change.action]}`;
      row.querySelector('button').onclick = () => {
        current = change.current;
        profiles = change.profiles;
        changes.splice(0, index + 1);
        render();
      };
      card.append(row);
    });
  }

  function render() {
    t = labels[locale.value];
    notice.hidden = true;
    const check = demo.querySelector('[data-check]');
    check.querySelector('span').textContent = t.check;
    check.setAttribute('aria-label', t.check);
    check.title = t.check;
    demo.querySelector('[data-profile] span').textContent = current;
    demo.querySelector('[data-launch=vanilla]').textContent = t.vanilla;
    demo.querySelector('[data-launch=mods] span').textContent = t.play;
    workspace.onchange = null;
    workspace.scrollTop = 0;
    if (view === 'mods' || view === 'explore') library();
    if (view === 'profiles') profileList();
    if (view === 'history') historyList();
    if (view === 'settings') {
      workspace.innerHTML = `<div class="demo-card"><h3>${t.game}</h3>A Dance of Fire and Ice 3.4.0 · Linux · Mono · Steam<div>NeoUMM 26.1.22 · ${t.installed}</div></div>
        <div class="demo-card"><h3>${t.language}</h3><div class="languages"></div></div>
        <details class="advanced"><summary>${t.advanced}</summary>
          <div class="demo-card"><div><b>${t.reloadMods}</b><small>F5</small>
            <button class="solid" data-reload>${icon('reload')}${t.reload}</button></div><p>${t.hint}</p></div>
          <button data-reset>${icon('undo')}${t.restart}</button>
        </details>`;
      for (const option of locale.options) {
        const button = document.createElement('button');
        button.textContent = option.textContent;
        button.setAttribute('aria-pressed', option.selected);
        button.onclick = () => {
          locale.value = option.value;
          locale.dispatchEvent(new Event('change'));
        };
        workspace.querySelector('.languages').append(button);
      }
    }
  }
  demo.addEventListener('click', event => {
    const button = event.target.closest('button');
    if (!button) return;
    if (button.dataset.view) {
      view = button.dataset.view;
      render();
    } else if (button.hasAttribute('data-check')) {
      message(0 in active().mods && !active().updated ? `Quartz · ${t.update} 2.2.0` : t.latest);
    } else if (button.hasAttribute('data-reload')) {
      message(t.loaded);
    } else if (button.hasAttribute('data-reset')) {
      reset();
      render();
      message(t.reset);
    } else if (button.hasAttribute('data-profile')) tab('profiles').click();
    else if (button.matches('[data-file], [data-launch]')) message(t.local);
  });
  locale.addEventListener('change', render);
  reset();
  render();
  document.querySelector('#screens').hidden = false;
})();
