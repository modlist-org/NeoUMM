(() => {
  const demo = document.querySelector('.demo');
  const workspace = demo.querySelector('.workspace');
  const locale = document.querySelector('nav select');
  const notice = demo.querySelector('output');
  const labels = {
    ko: {
      confirm: '$ 프로필을 적용할까요?', cancel: '취소',
      refresh: '새로고침', search: '모드 검색', count: '모드 $개', file: '파일로 설치', manual: '직접 설치',
      update: '업데이트', remove: '삭제', play: '실행', vanilla: '바닐라로 실행', install: '설치',
      installed: '설치됨', none: '표시할 모드가 없어요.', empty: '변경 기록이 없어요.', use: '적용', active: '사용 중', off: '꺼짐', on: '켜짐',
      save: '지금 상태로 저장', name: '프로필 이름', game: '게임', language: '언어', undo: '되돌리기',
      about: '전환하면 현재 프로필에 모드와 설정을 저장한 뒤 선택한 구성을 불러와요.',
      revert: '되돌리면 해당 변경과 그 뒤의 모든 변경이 취소돼요.', reset: '미리보기를 초기화했어요.',
      local: '파일 설치와 게임 실행은 NeoUMM 앱에서 할 수 있어요.',
    },
    en: {
      confirm: 'Apply $?', cancel: 'Cancel',
      refresh: 'Refresh', search: 'Search mods', count: '$ mods', file: 'Install from file', manual: 'manual',
      update: 'Update', remove: 'Remove', play: 'Play', vanilla: 'Play vanilla', install: 'Install',
      installed: 'Installed', none: 'No mods to show.', empty: 'No changes yet.', use: 'Use', active: 'Active', off: 'Off', on: 'On',
      save: 'Save current mods', name: 'Profile name', game: 'Game', language: 'Language', undo: 'Revert',
      about: 'Switching saves your mods and settings to the active profile before loading the selected setup.',
      revert: 'Reverting undoes that change and every later one.', reset: 'Preview reset.',
      local: 'Install files and launch games in the NeoUMM app.',
    },
    'zh-CN': {
      confirm: '应用配置 $？', cancel: '取消',
      refresh: '刷新', search: '搜索模组', count: '$ 个模组', file: '从文件安装', manual: '手动安装',
      update: '更新', remove: '删除', play: '启动', vanilla: '以原版启动', install: '安装',
      installed: '已安装', none: '没有可显示的模组。', empty: '暂无更改记录。', use: '使用', active: '使用中', off: '关闭', on: '开启',
      save: '保存当前状态', name: '配置名称', game: '游戏', language: '语言', undo: '还原',
      about: '切换前会先将模组和设置保存到当前配置，再加载所选配置。',
      revert: '还原会撤销该更改及之后的所有更改。', reset: '已重置预览。',
      local: '请在 NeoUMM 应用中安装文件和启动游戏。',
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
      ${explore ? '' : `<small>${count(Object.keys(state.mods).length)}</small>
      <label class="vanilla"><input type="checkbox" role="switch" ${state.vanilla ? 'checked' : ''}>Vanilla UMM</label>
      <button class="solid" data-file>${icon('manual')}${t.file}</button>`}
    </div><div class="results"></div>`;
    const search = workspace.querySelector('input[type=search]');
    const results = workspace.querySelector('.results');
    function filter() {
      const query = search.value.trim().toLowerCase();
      results.replaceChildren();
      for (const group of ['UMM', 'MelonLoader']) {
        const rows = catalog.map(([name, version, loader, source], i) => {
          const installed = i in state.mods;
          const folder = `Mods/${name.replaceAll(' ', '')}`;
          if (group !== loader || !(explore || installed) || !`${name} ${folder}`.toLowerCase().includes(query)) return '';
          const enabled = state.mods[i];
          const update = i === 0 && !state.updated && installed;
          return `<div class="mod-row">
            ${explore ? '' : `<input type="checkbox" role="switch" aria-label="${name}" data-mod="${i}" ${enabled ? 'checked' : ''}>`}
            <div class="mod-info"><b>${name}</b> <small>${!i && state.updated ? '2.2.0' : version}</small><small>${folder}</small></div>
            ${update ? `<button class="update" data-update="${i}">${icon('update')}${t.update} 2.2.0</button>` : ''}
            <small class="source">${source || t.manual}</small>
            ${!explore ? `<button data-remove="${i}" aria-label="${t.remove} ${name}">${icon('delete')}</button>`
              : installed ? `<small>${t.installed}</small>` : `<button class="mint" data-install="${i}">${t.install}</button>`}
          </div>`;
        }).filter(Boolean);
        if (rows.length) results.insertAdjacentHTML('beforeend', `<h3>${group} <small>${rows.length}</small></h3><div class="mod-list">${rows.join('')}</div>`);
      }
      if (!results.children.length) results.textContent = t.none;
    }
    search.oninput = filter;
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
    const refresh = demo.querySelector('[data-reset]');
    refresh.querySelector('span').textContent = t.refresh;
    refresh.setAttribute('aria-label', t.refresh);
    demo.querySelector('[data-profile] span').textContent = current;
    demo.querySelector('[data-launch=vanilla]').textContent = t.vanilla;
    demo.querySelector('[data-launch=mods] span').textContent = t.play;
    workspace.onchange = null;
    workspace.scrollTop = 0;
    if (view === 'mods' || view === 'explore') library();
    if (view === 'profiles') profileList();
    if (view === 'history') historyList();
    if (view === 'settings') {
      workspace.innerHTML = `<div class="demo-card"><h3>${t.game}</h3>A Dance of Fire and Ice 3.4.0 · Linux · Mono · Steam<div>NeoUMM 26.1.14 · ${t.installed}</div></div>
        <div class="demo-card"><h3>${t.language}</h3><div class="languages"></div></div>`;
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
