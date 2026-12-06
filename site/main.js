(() => {
  const reducedMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  const finePointer = () => window.matchMedia('(hover: hover) and (pointer: fine)').matches;

  document.documentElement.classList.add('js');

  // 0. Trilingual i18n engine (ko / en / zh-CN)
  const I18N = window.NEOUMM_I18N || {};
  const LANG_STORAGE_KEY = 'neoumm-lang';
  const SUPPORTED_LANGS = ['ko', 'en', 'zh-CN'];
  const langListeners = [];

  const normalizeLang = (raw) => {
    if (!raw) return null;
    const s = String(raw).trim().toLowerCase();
    if (s.startsWith('ko')) return 'ko';
    if (s.startsWith('zh')) return 'zh-CN';
    if (s.startsWith('en')) return 'en';
    return null;
  };

  const detectInitialLang = () => {
    const queryLang = normalizeLang(new URLSearchParams(window.location.search).get('lang'));
    if (queryLang && I18N[queryLang]) return queryLang;
    try {
      const saved = normalizeLang(window.localStorage.getItem(LANG_STORAGE_KEY));
      if (saved && I18N[saved]) return saved;
    } catch {
      // Ignore storage errors
    }
    const navList = Array.isArray(navigator.languages) && navigator.languages.length
      ? navigator.languages
      : [navigator.language || 'ko'];
    for (const candidate of navList) {
      const matched = normalizeLang(candidate);
      if (matched && I18N[matched]) return matched;
    }
    return 'ko';
  };

  let currentLang = detectInitialLang();
  const getPack = () => I18N[currentLang] || I18N.ko || { strings: {}, arch: {}, migrate: {} };
  const t = (key) => {
    const pack = getPack();
    if (pack.strings && Object.prototype.hasOwnProperty.call(pack.strings, key)) return pack.strings[key];
    if (I18N.ko && I18N.ko.strings && Object.prototype.hasOwnProperty.call(I18N.ko.strings, key)) return I18N.ko.strings[key];
    return '';
  };

  const langSelects = [...document.querySelectorAll('[data-lang-select]')];

  const applyLanguage = (lang, { persist = false } = {}) => {
    const resolved = SUPPORTED_LANGS.includes(lang) && I18N[lang] ? lang : 'ko';
    if (!I18N[resolved] && !I18N.ko) return;
    currentLang = resolved;
    const pack = getPack();

    document.documentElement.lang = pack.htmlLang || resolved;
    if (pack.title) document.title = pack.title;
    const metaDesc = document.querySelector('meta[name="description"]');
    if (metaDesc && pack.description) metaDesc.setAttribute('content', pack.description);

    document.querySelectorAll('[data-i18n]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n'));
      if (val !== undefined) el.textContent = val;
    });
    document.querySelectorAll('[data-i18n-aria]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n-aria'));
      if (val) el.setAttribute('aria-label', val);
    });
    document.querySelectorAll('[data-i18n-alt]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n-alt'));
      if (val) el.setAttribute('alt', val);
    });
    document.querySelectorAll('[data-i18n-title]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n-title'));
      if (val) el.setAttribute('title', val);
    });
    document.querySelectorAll('[data-i18n-zoom-caption]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n-zoom-caption'));
      if (val) el.setAttribute('data-zoom-caption', val);
    });
    document.querySelectorAll('[data-i18n-zoom-alt]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n-zoom-alt'));
      if (val) el.setAttribute('data-zoom-alt', val);
    });
    document.querySelectorAll('[data-i18n-label]').forEach((el) => {
      const val = t(el.getAttribute('data-i18n-label'));
      if (val) el.setAttribute('data-label', val);
    });
    const shots = pack.shots || (I18N.ko && I18N.ko.shots) || {};
    document.querySelectorAll('[data-i18n-shot]').forEach((img) => {
      const src = shots[img.getAttribute('data-i18n-shot')];
      if (src && img.getAttribute('src') !== src) img.setAttribute('src', src);
    });
    document.querySelectorAll('[data-i18n-zoom-shot]').forEach((btn) => {
      const src = shots[btn.getAttribute('data-i18n-zoom-shot')];
      if (src) btn.setAttribute('data-zoom-src', src);
    });

    langSelects.forEach((sel) => {
      if (sel.value !== resolved) sel.value = resolved;
    });

    if (persist) {
      try { window.localStorage.setItem(LANG_STORAGE_KEY, resolved); } catch { /* ignore */ }
    }

    langListeners.forEach((fn) => fn(resolved));
  };

  langSelects.forEach((sel) => {
    sel.addEventListener('change', () => {
      applyLanguage(sel.value, { persist: true });
      const mobileDetails = sel.closest('.masthead__mobile');
      if (mobileDetails) mobileDetails.open = false;
    });
  });

  // Apply detected/saved language immediately before intro morph measures rects
  applyLanguage(currentLang, { persist: false });

  // 1. Opening entrance curtain, dual FLIP morph (NeoUMM -> header brand, loaders -> hero lead)
  (() => {
    const root = document.documentElement;
    const curtain = document.querySelector('[data-intro]');
    const logoWrap = document.querySelector('[data-intro-logo]');
    const logoWord = document.querySelector('[data-intro-word]');
    const metaWrap = document.querySelector('[data-intro-meta]');
    const metaText = document.querySelector('[data-intro-meta-text]');
    const navBrand = document.querySelector('.masthead .brand');
    const leadLoaders = document.querySelector('[data-lead-loaders]');
    if (!root.classList.contains('is-entering')) {
      if (curtain) curtain.hidden = true;
      return;
    }

    if (reducedMotion()) {
      root.classList.remove('is-entering');
      if (curtain) curtain.hidden = true;
      return;
    }

    let morphed = false;
    let holdTimer = 0;

    const startMorph = () => {
      if (morphed) return;
      morphed = true;
      clearTimeout(holdTimer);
      window.removeEventListener('pointerdown', startMorph);
      window.removeEventListener('keydown', startMorph);

      let dx = 0;
      let dy = -window.innerHeight * 0.42;
      let scale = 0.45;
      if (logoWord && navBrand) {
        const from = logoWord.getBoundingClientRect();
        const to = navBrand.getBoundingClientRect();
        if (from.width > 0 && to.width > 0) {
          dx = (to.left + to.width * 0.5) - (from.left + from.width * 0.5);
          dy = (to.top + to.height * 0.5) - (from.top + from.height * 0.5);
          scale = to.width / from.width;
        }
      }

      let mdx = 0;
      let mdy = 0;
      let mscale = 1;
      let canMorphMeta = false;
      if (metaText && leadLoaders) {
        const fromM = metaText.getBoundingClientRect();
        const toM = leadLoaders.getBoundingClientRect();
        if (fromM.width > 0 && toM.width > 0 && toM.top >= 0 && toM.top < window.innerHeight) {
          mdx = (toM.left + toM.width * 0.5) - (fromM.left + fromM.width * 0.5);
          mdy = (toM.top + toM.height * 0.5) - (fromM.top + fromM.height * 0.5);
          mscale = toM.width / fromM.width;
          canMorphMeta = true;
        }
      }

      root.classList.remove('is-entering');
      root.classList.add('is-morphing', 'is-entered');
      window.dispatchEvent(new CustomEvent('neoumm:entered'));

      requestAnimationFrame(() => {
        if (logoWrap) {
          logoWrap.style.transform = `translate3d(${dx.toFixed(1)}px, ${dy.toFixed(1)}px, 0) scale(${scale.toFixed(4)})`;
        }
        if (metaWrap) {
          if (canMorphMeta) {
            metaWrap.style.transform = `translate3d(${mdx.toFixed(1)}px, ${mdy.toFixed(1)}px, 0) scale(${mscale.toFixed(4)})`;
          } else {
            metaWrap.style.opacity = '0';
          }
        }
      });

      const finish = () => {
        root.classList.remove('is-morphing');
        if (curtain) curtain.hidden = true;
      };
      setTimeout(finish, 800);
      setTimeout(() => root.classList.remove('is-entered'), 1450);
    };

    window.addEventListener('pointerdown', startMorph, { passive: true });
    window.addEventListener('keydown', startMorph, { passive: true });
    holdTimer = setTimeout(startMorph, 1320);
  })();

  // 2. Masthead scroll progress bar & scroll-linked stage depth
  (() => {
    const bar = document.querySelector('[data-scroll-progress]');
    const stages = [...document.querySelectorAll('[data-scroll-stage]')];
    if (!bar && !stages.length) return;

    let scheduled = false;
    const update = () => {
      scheduled = false;
      if (reducedMotion()) {
        if (bar) bar.style.transform = 'scaleX(0)';
        stages.forEach((el) => { el.style.transform = ''; });
        return;
      }

      if (bar) {
        const maxScroll = document.documentElement.scrollHeight - window.innerHeight;
        const progress = maxScroll > 0 ? Math.min(1, Math.max(0, window.scrollY / maxScroll)) : 0;
        bar.style.transform = `scaleX(${progress.toFixed(4)})`;
      }

      const vh = window.innerHeight || 1;
      stages.forEach((el) => {
        if (el.closest('[hidden]')) return;
        const rect = el.getBoundingClientRect();
        if (rect.bottom < -120 || rect.top > vh + 120) return;
        const progress = Math.min(1, Math.max(0, (vh - rect.top) / (vh * 0.72)));
        const eased = 1 - (1 - progress) ** 3;
        const scale = 0.978 + 0.022 * eased;
        const y = (1 - eased) * 14;
        el.style.transform = `translate3d(0, ${y.toFixed(1)}px, 0) scale(${scale.toFixed(4)})`;
      });
    };

    const schedule = () => {
      if (scheduled) return;
      scheduled = true;
      requestAnimationFrame(update);
    };

    update();
    window.addEventListener('scroll', schedule, { passive: true });
    window.addEventListener('resize', schedule, { passive: true });
  })();

  // 3. Pointer-reactive Antigravity dot-grid canvas (hero)
  (() => {
    const canvas = document.querySelector('[data-dot-canvas]');
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;

    const host = canvas.closest('section') || canvas.parentElement || document.body;
    const SPACING = 28;
    const PROXIMITY = 230;
    const BASE_RADIUS = 1.5;
    const MAX_RADIUS = 3.5;
    const STIFFNESS = 0.09;
    const DAMPING = 0.82;
    const BASE_RGB = [46, 46, 53];
    const ACCENT_RGB = [124, 214, 160];

    let width = 0;
    let height = 0;
    let dpr = 1;
    let dots = [];
    const ripples = [];
    const pointer = { x: -9999, y: -9999, active: false, glow: 0 };
    let scrollShift = 0;
    let targetShift = 0;

    let inView = true;
    let rafId = 0;

    const rebuildGrid = (force = false) => {
      const rect = canvas.getBoundingClientRect();
      const nextW = Math.max(1, Math.round(rect.width || host.clientWidth || window.innerWidth));
      const nextH = Math.max(1, Math.round(rect.height || host.clientHeight || 480));
      const nextDpr = Math.min(window.devicePixelRatio || 1, 2);

      if (!force && dots.length > 0 && nextW === width && nextH === height && nextDpr === dpr) {
        return false;
      }

      width = nextW;
      height = nextH;
      dpr = nextDpr;

      canvas.width = Math.round(width * dpr);
      canvas.height = Math.round(height * dpr);
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

      const cols = Math.floor(width / SPACING);
      const rows = Math.floor(height / SPACING);
      const offsetX = (width - cols * SPACING) * 0.5;
      const offsetY = (height - rows * SPACING) * 0.5;

      const nextDots = [];
      for (let r = 0; r <= rows; r++) {
        const by = offsetY + r * SPACING;
        for (let c = 0; c <= cols; c++) {
          const bx = offsetX + c * SPACING;
          nextDots.push({ bx, by, x: bx, y: by, vx: 0, vy: 0, energy: 0 });
        }
      }
      dots = nextDots;
      return true;
    };

    const drawStatic = () => {
      if (!dots.length) rebuildGrid(true);
      ctx.clearRect(0, 0, width, height);
      ctx.fillStyle = `rgb(${BASE_RGB[0]}, ${BASE_RGB[1]}, ${BASE_RGB[2]})`;
      ctx.beginPath();
      for (let i = 0; i < dots.length; i++) {
        const d = dots[i];
        ctx.moveTo(d.bx + BASE_RADIUS, d.by);
        ctx.arc(d.bx, d.by, BASE_RADIUS, 0, Math.PI * 2);
      }
      ctx.fill();
    };

    const stopLoop = () => {
      if (rafId) { cancelAnimationFrame(rafId); rafId = 0; }
    };

    const step = () => {
      rafId = 0;
      if (!inView || document.hidden || reducedMotion()) return;
      if (!dots.length) rebuildGrid(true);

      scrollShift += (targetShift - scrollShift) * 0.14;
      pointer.glow += ((pointer.active ? 1 : 0) - pointer.glow) * 0.18;

      for (let i = ripples.length - 1; i >= 0; i--) {
        const rp = ripples[i];
        rp.r += rp.speed;
        rp.alpha *= 0.945;
        if (rp.r >= rp.maxR || rp.alpha < 0.02) ripples.splice(i, 1);
      }

      ctx.clearRect(0, 0, width, height);

      const [br, bg, bb] = BASE_RGB;
      const [ar, ag, ab] = ACCENT_RGB;

      if (pointer.glow > 0.01) {
        const auraR = PROXIMITY * 1.25;
        const grad = ctx.createRadialGradient(pointer.x, pointer.y, 0, pointer.x, pointer.y, auraR);
        grad.addColorStop(0, `rgba(${ar}, ${ag}, ${ab}, ${(0.14 * pointer.glow).toFixed(4)})`);
        grad.addColorStop(0.55, `rgba(${ar}, ${ag}, ${ab}, ${(0.045 * pointer.glow).toFixed(4)})`);
        grad.addColorStop(1, `rgba(${ar}, ${ag}, ${ab}, 0)`);
        ctx.fillStyle = grad;
        ctx.fillRect(0, 0, width, height);
      }

      let needsNext = pointer.active || pointer.glow > 0.015 || ripples.length > 0 || Math.abs(targetShift - scrollShift) > 0.1;
      ctx.fillStyle = `rgb(${br}, ${bg}, ${bb})`;
      ctx.beginPath();

      for (let i = 0; i < dots.length; i++) {
        const d = dots[i];
        let tx = d.bx;
        let ty = d.by + scrollShift;
        let targetEnergy = 0;

        if (pointer.active) {
          const dx = pointer.x - d.bx;
          const dy = pointer.y - ty;
          const distSq = dx * dx + dy * dy;
          if (distSq < PROXIMITY * PROXIMITY && distSq > 0.001) {
            const dist = Math.sqrt(distSq);
            const falloff = 1 - dist / PROXIMITY;
            const eased = Math.pow(falloff, 1.4);
            const pull = eased * 9.5;
            tx += (dx / dist) * pull;
            ty += (dy / dist) * pull;
            targetEnergy = eased;
          }
        }

        for (let j = 0; j < ripples.length; j++) {
          const rp = ripples[j];
          const rdx = d.bx - rp.x;
          const rdy = ty - rp.y;
          const rDist = Math.sqrt(rdx * rdx + rdy * rdy);
          const band = Math.abs(rDist - rp.r);
          if (band < 46 && rDist > 0.001) {
            const wave = (1 - band / 46) * rp.alpha;
            tx += (rdx / rDist) * wave * 9;
            ty += (rdy / rDist) * wave * 9;
            if (wave > targetEnergy) targetEnergy = wave;
          }
        }

        d.vx = (d.vx + (tx - d.x) * STIFFNESS) * DAMPING;
        d.vy = (d.vy + (ty - d.y) * STIFFNESS) * DAMPING;
        d.x += d.vx;
        d.y += d.vy;
        d.energy += (targetEnergy - d.energy) * 0.22;

        const moving = Math.abs(d.vx) > 0.015 || Math.abs(d.vy) > 0.015 || Math.abs(d.x - tx) > 0.02 || Math.abs(d.y - ty) > 0.02 || d.energy > 0.015;
        if (moving) needsNext = true;

        if (d.energy < 0.02) {
          ctx.moveTo(d.x + BASE_RADIUS, d.y);
          ctx.arc(d.x, d.y, BASE_RADIUS, 0, Math.PI * 2);
        }
      }
      ctx.fill();

      for (let i = 0; i < dots.length; i++) {
        const d = dots[i];
        if (d.energy < 0.02) continue;
        const pct = Math.min(1, d.energy);
        const r = Math.round(br + (ar - br) * pct);
        const g = Math.round(bg + (ag - bg) * pct);
        const b = Math.round(bb + (ab - bb) * pct);
        const radius = BASE_RADIUS + (MAX_RADIUS - BASE_RADIUS) * pct;
        ctx.fillStyle = `rgb(${r}, ${g}, ${b})`;
        ctx.beginPath();
        ctx.arc(d.x, d.y, radius, 0, Math.PI * 2);
        ctx.fill();
      }

      if (needsNext) rafId = requestAnimationFrame(step);
    };

    const startLoop = () => {
      if (rafId || !inView || document.hidden || reducedMotion()) return;
      rafId = requestAnimationFrame(step);
    };

    const updatePointer = (e) => {
      if (reducedMotion()) return;
      const rect = canvas.getBoundingClientRect();
      const visibleNow = rect.bottom > 0 && rect.top < window.innerHeight;
      if (visibleNow) inView = true;
      if (!inView || rect.width <= 1 || rect.height <= 1) return;
      if (!dots.length || Math.abs(Math.round(rect.width) - width) > 2 || Math.abs(Math.round(rect.height) - height) > 2) {
        rebuildGrid(true);
      }
      const x = e.clientX - rect.left;
      const y = e.clientY - rect.top;
      if (x >= -PROXIMITY && x <= rect.width + PROXIMITY && y >= -PROXIMITY && y <= rect.height + PROXIMITY) {
        pointer.x = x;
        pointer.y = y;
        pointer.active = true;
        startLoop();
      } else if (pointer.active) {
        pointer.active = false;
        startLoop();
      }
    };

    const clearPointer = () => {
      if (!pointer.active && pointer.glow <= 0.01) return;
      pointer.active = false;
      startLoop();
    };

    host.addEventListener('pointerdown', (e) => {
      if (reducedMotion() || !inView) return;
      const rect = canvas.getBoundingClientRect();
      ripples.push({ x: e.clientX - rect.left, y: e.clientY - rect.top, r: 8, maxR: 300, speed: 7.5, alpha: 0.95 });
      if (ripples.length > 3) ripples.shift();
      startLoop();
    }, { passive: true });

    window.addEventListener('pointermove', updatePointer, { passive: true });
    document.addEventListener('pointerleave', clearPointer, { passive: true });
    window.addEventListener('blur', clearPointer);
    window.addEventListener('scroll', () => {
      if (!inView || reducedMotion()) return;
      targetShift = Math.min(24, window.scrollY * 0.04);
      startLoop();
    }, { passive: true });

    document.addEventListener('visibilitychange', () => {
      if (document.hidden) stopLoop();
      else if (inView && !reducedMotion()) {
        if (pointer.active || ripples.length > 0) startLoop();
        else drawStatic();
      }
    });

    if ('IntersectionObserver' in window) {
      const io = new IntersectionObserver((entries) => {
        const entry = entries[entries.length - 1];
        inView = Boolean(entry && entry.isIntersecting);
        if (!inView) stopLoop();
        else if (pointer.active || ripples.length > 0) startLoop();
      }, { threshold: 0 });
      io.observe(host);
    }

    let resizeTimer = 0;
    const syncCanvasSize = () => {
      clearTimeout(resizeTimer);
      resizeTimer = setTimeout(() => {
        if (!rebuildGrid(false)) return;
        if (pointer.active || ripples.length > 0) startLoop();
        else drawStatic();
      }, 60);
    };

    if ('ResizeObserver' in window) {
      new ResizeObserver(syncCanvasSize).observe(host);
    } else {
      window.addEventListener('resize', syncCanvasSize, { passive: true });
    }
    window.addEventListener('load', syncCanvasSize, { once: true });
    if (document.fonts && document.fonts.ready) {
      document.fonts.ready.then(syncCanvasSize);
    }

    rebuildGrid(true);
    drawStatic();

    window.addEventListener('neoumm:entered', () => {
      rebuildGrid(false);
      if (reducedMotion() || !inView) return;
      ripples.push({
        x: width * 0.5,
        y: Math.min(220, height * 0.28),
        r: 12,
        maxR: Math.max(width, height) * 0.85,
        speed: 13.5,
        alpha: 0.96,
      });
      startLoop();
    }, { once: true });
  })();

  // 4. Magnetic tactile controls & subtle 3D tilt on real product captures
  (() => {
    if (!finePointer() || reducedMotion()) return;

    document.querySelectorAll('[data-magnetic]').forEach((el) => {
      const STRENGTH = 4.5;
      el.addEventListener('pointermove', (e) => {
        const rect = el.getBoundingClientRect();
        if (!rect.width || !rect.height) return;
        const rx = ((e.clientX - rect.left) / rect.width - 0.5) * 2;
        const ry = ((e.clientY - rect.top) / rect.height - 0.5) * 2;
        el.style.transform = `translate3d(${(rx * STRENGTH).toFixed(1)}px, ${(ry * STRENGTH).toFixed(1)}px, 0)`;
      }, { passive: true });
      const reset = () => { el.style.transform = ''; };
      el.addEventListener('pointerleave', reset, { passive: true });
      el.addEventListener('blur', reset);
    });

    document.querySelectorAll('[data-tilt]').forEach((el) => {
      const MAX_DEG = 2.0;
      el.addEventListener('pointerenter', () => el.classList.add('is-tilting'), { passive: true });
      el.addEventListener('pointermove', (e) => {
        const rect = el.getBoundingClientRect();
        if (!rect.width || !rect.height) return;
        const nx = (e.clientX - rect.left) / rect.width - 0.5;
        const ny = (e.clientY - rect.top) / rect.height - 0.5;
        el.style.transform = `perspective(1100px) rotateX(${(-ny * MAX_DEG * 2).toFixed(2)}deg) rotateY(${(nx * MAX_DEG * 2).toFixed(2)}deg)`;
      }, { passive: true });
      el.addEventListener('pointerleave', () => {
        el.classList.remove('is-tilting');
        el.style.transform = '';
      }, { passive: true });
    });
  })();

  // 5. Fluid sliding tab indicator helper
  const syncGlider = (tablist) => {
    const glider = tablist ? tablist.querySelector('[data-tab-glider]') : null;
    if (!glider) return;
    const active = tablist.querySelector('[role="tab"][aria-selected="true"]');
    if (!active || active.offsetWidth === 0) return;
    tablist.classList.add('has-glider');
    glider.style.transform = `translateX(${active.offsetLeft}px) scaleX(${active.offsetWidth})`;
  };

  const slideTablists = [...document.querySelectorAll('[data-slide-tabs]')];
  const syncAllGliders = () => slideTablists.forEach(syncGlider);
  window.addEventListener('resize', syncAllGliders, { passive: true });
  langListeners.push(() => requestAnimationFrame(syncAllGliders));
  if (document.fonts && document.fonts.ready) {
    document.fonts.ready.then(syncAllGliders);
  }
  requestAnimationFrame(syncAllGliders);

  // 6. Promo-matched quartic ease-out benchmark race
  document.querySelectorAll('[data-bench]').forEach((root) => {
    const rows = [...root.querySelectorAll('[data-bench-row]')].map((el) => ({
      secs: Number(el.dataset.secs),
      bar: el.querySelector('[data-bench-bar]'),
      clock: el.querySelector('[data-bench-clock]'),
    })).filter((row) => row.bar && row.clock && Number.isFinite(row.secs));
    const replay = root.querySelector('[data-bench-replay]');
    const list = root.querySelector('.bench__rows');
    if (!rows.length) return;

    const SPEED = 9.2;
    let raf = 0;
    let timer = 0;

    const renderFrame = (row, f) => {
      const clamped = Math.max(0, Math.min(1, f));
      const fullW = row.bar.offsetWidth;
      row.bar.style.transform = `scaleX(${Math.max(0.015, clamped)})`;
      row.clock.style.transform = `translateX(${-(1 - clamped) * fullW}px)`;
      row.clock.textContent = `${(row.secs * clamped).toFixed(1)}\u00a0s`;
    };

    const resetFinal = () => {
      cancelAnimationFrame(raf);
      clearTimeout(timer);
      rows.forEach((row) => {
        row.bar.style.transform = '';
        row.clock.style.transform = '';
        row.clock.textContent = `${row.secs.toFixed(1)}\u00a0s`;
      });
    };

    const run = () => {
      if (reducedMotion() || document.hidden) { resetFinal(); return; }
      cancelAnimationFrame(raf);
      clearTimeout(timer);
      const maxMs = Math.ceil((Math.max(...rows.map((r) => r.secs)) / SPEED) * 1000) + 120;
      timer = setTimeout(resetFinal, maxMs);
      let start = null;
      const tick = (now) => {
        if (start === null) start = now;
        const elapsed = Math.max(0, (now - start) / 1000);
        let done = true;
        rows.forEach((row) => {
          const dur = row.secs / SPEED;
          const ratio = Math.min(1, elapsed / dur);
          const f = 1 - (1 - ratio) ** 4;
          renderFrame(row, f);
          if (ratio < 1) done = false;
        });
        if (!done) raf = requestAnimationFrame(tick);
        else resetFinal();
      };
      raf = requestAnimationFrame(tick);
    };

    if (replay) replay.addEventListener('click', run);
    if (list) list.addEventListener('click', run);
    if (!reducedMotion()) {
      if (document.documentElement.classList.contains('is-entering')) {
        window.addEventListener('neoumm:entered', () => setTimeout(run, 360), { once: true });
      } else {
        run();
      }
    }
  });

  // 7. Real NeoUMM screens tab switcher with sliding indicator & panel entrance
  document.querySelectorAll('[data-tabs]').forEach((root) => {
    const tablist = root.querySelector('[role="tablist"]');
    if (!tablist) return;
    const tabs = [...tablist.querySelectorAll('[role="tab"]')];
    const panels = [...root.querySelectorAll('[role="tabpanel"]')];
    if (!tabs.length || tabs.length !== panels.length) return;

    const select = (index, { focus = false } = {}) => {
      tabs.forEach((tab, i) => {
        const active = i === index;
        tab.setAttribute('aria-selected', String(active));
        tab.tabIndex = active ? 0 : -1;
        tab.toggleAttribute('focusgroupstart', active);
        const panel = panels[i];
        if (active) {
          panel.removeAttribute('hidden');
          panel.tabIndex = 0;
          if (!reducedMotion()) {
            panel.classList.remove('is-switching');
            void panel.offsetWidth;
            panel.classList.add('is-switching');
          }
        } else {
          panel.setAttribute('hidden', 'until-found');
          panel.removeAttribute('tabindex');
          panel.classList.remove('is-switching');
        }
      });
      syncGlider(tablist);
      const chosen = tabs[index];
      chosen.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      if (focus) chosen.focus({ preventScroll: true });
    };

    tabs.forEach((tab, i) => {
      tab.addEventListener('click', () => select(i));
      tab.addEventListener('keydown', (e) => {
        let next = null;
        if (e.key === 'ArrowRight') next = (i + 1) % tabs.length;
        else if (e.key === 'ArrowLeft') next = (i - 1 + tabs.length) % tabs.length;
        else if (e.key === 'Home') next = 0;
        else if (e.key === 'End') next = tabs.length - 1;
        if (next === null) return;
        e.preventDefault();
        select(next, { focus: true });
      });
    });

    panels.forEach((panel, i) => {
      panel.addEventListener('beforematch', () => select(i));
    });

    if (!CSS.supports('animation-timeline', 'scroll()') && 'IntersectionObserver' in window) {
      const first = tabs[0];
      const last = tabs[tabs.length - 1];
      const io = new IntersectionObserver((entries) => {
        entries.forEach((entry) => {
          if (entry.target === first) tablist.classList.toggle('more-start', !entry.isIntersecting);
          if (entry.target === last) tablist.classList.toggle('more-end', !entry.isIntersecting);
        });
      }, { root: tablist, threshold: 0.99 });
      io.observe(first);
      io.observe(last);
    }
  });

  // Close mobile menu when a section link is clicked
  document.querySelectorAll('.masthead__mobile').forEach((details) => {
    details.querySelectorAll('a').forEach((a) => {
      a.addEventListener('click', () => { details.open = false; });
    });
  });

  // 8. Kinetic Signal-Flow Architecture Map + Linked Legend Hover/Click
  const ARCH_INPUTS = ['umm', 'melonloader', 'bepinex', 'sources'];
  const ARCH_OUTPUTS = ['mods', 'journal', 'ingame'];
  const ARCH_ALL_NODES = [...ARCH_INPUTS, 'core', ...ARCH_OUTPUTS];
  const ARCH_ALL_EDGES = [
    ...ARCH_INPUTS.map((id) => `${id}-core`),
    'left-trunk',
    'right-trunk',
    ...ARCH_OUTPUTS.map((id) => `core-${id}`),
  ];
  const ARCH_AMBIENT_EDGES = new Set(['umm-core', 'left-trunk', 'right-trunk', 'core-mods']);

  const ARCH_GRAPH = {
    umm: { nodes: ['umm', 'core', ...ARCH_OUTPUTS], edges: ['umm-core', 'left-trunk', 'right-trunk', ...ARCH_OUTPUTS.map((id) => `core-${id}`)] },
    melonloader: { nodes: ['melonloader', 'core', ...ARCH_OUTPUTS], edges: ['melonloader-core', 'left-trunk', 'right-trunk', ...ARCH_OUTPUTS.map((id) => `core-${id}`)] },
    bepinex: { nodes: ['bepinex', 'core', ...ARCH_OUTPUTS], edges: ['bepinex-core', 'left-trunk', 'right-trunk', ...ARCH_OUTPUTS.map((id) => `core-${id}`)] },
    sources: { nodes: ['sources', 'core', ...ARCH_OUTPUTS], edges: ['sources-core', 'left-trunk', 'right-trunk', ...ARCH_OUTPUTS.map((id) => `core-${id}`)] },
    core: { nodes: ARCH_ALL_NODES, edges: ARCH_ALL_EDGES },
    mods: { nodes: [...ARCH_INPUTS, 'core', 'mods'], edges: [...ARCH_INPUTS.map((id) => `${id}-core`), 'left-trunk', 'right-trunk', 'core-mods'] },
    journal: { nodes: [...ARCH_INPUTS, 'core', 'journal'], edges: [...ARCH_INPUTS.map((id) => `${id}-core`), 'left-trunk', 'right-trunk', 'core-journal'] },
    ingame: { nodes: [...ARCH_INPUTS, 'core', 'ingame'], edges: [...ARCH_INPUTS.map((id) => `${id}-core`), 'left-trunk', 'right-trunk', 'core-ingame'] },
  };

  document.querySelectorAll('[data-arch-root]').forEach((root) => {
    const nodes = [...root.querySelectorAll('[data-arch-node]')];
    const edges = [...root.querySelectorAll('[data-arch-edge]')];
    const pulses = [...root.querySelectorAll('[data-arch-pulse]')];
    const legendLinks = [...root.querySelectorAll('[data-arch-link]')];
    const detailTitle = root.querySelector('[data-arch-detail-title]');
    const detailBody = root.querySelector('[data-arch-detail-body]');
    const detailCode = root.querySelector('[data-arch-detail-code]');
    const resetBtn = root.querySelector('[data-arch-reset]');
    if (!nodes.length) return;

    let selectedId = null;
    let hoveredId = null;
    let hoverInTimer = 0;
    let hoverOutTimer = 0;

    const getArchEntry = (id) => {
      if (!id || !ARCH_GRAPH[id]) return null;
      const pack = getPack();
      const copy = (pack.arch && pack.arch[id]) || (I18N.ko && I18N.ko.arch && I18N.ko.arch[id]);
      if (!copy) return null;
      return { ...copy, ...ARCH_GRAPH[id] };
    };

    const renderArch = () => {
      const displayId = hoveredId || selectedId;
      const info = getArchEntry(displayId);
      const activeNodes = info ? new Set(info.nodes) : null;
      const activeEdges = info ? new Set(info.edges) : null;

      nodes.forEach((el) => {
        const nodeId = el.dataset.archNode;
        const isLocked = selectedId !== null && nodeId === selectedId;
        const isActive = activeNodes ? activeNodes.has(nodeId) : false;
        el.classList.toggle('is-active', isActive);
        el.classList.toggle('is-dimmed', Boolean(activeNodes) && !isActive);
        el.setAttribute('aria-pressed', String(isLocked));
      });

      edges.forEach((el) => {
        const edgeId = el.dataset.archEdge;
        const isActive = activeEdges ? activeEdges.has(edgeId) : false;
        el.classList.toggle('is-active', isActive);
        el.classList.toggle('is-dimmed', Boolean(activeEdges) && !isActive);
      });

      pulses.forEach((el) => {
        const pulseId = el.dataset.archPulse;
        if (activeEdges) {
          el.classList.toggle('is-active', activeEdges.has(pulseId));
          el.classList.remove('is-ambient');
        } else {
          el.classList.remove('is-active');
          el.classList.toggle('is-ambient', ARCH_AMBIENT_EDGES.has(pulseId));
        }
      });

      legendLinks.forEach((item) => {
        item.classList.toggle('is-linked', Boolean(displayId) && item.dataset.archLink === displayId);
      });

      if (detailTitle) detailTitle.textContent = info ? info.title : t('arch.defaultTitle');
      if (detailBody) detailBody.textContent = info ? info.body : t('arch.defaultBody');
      if (detailCode) {
        const nextCode = info ? info.code : '';
        detailCode.textContent = nextCode;
        detailCode.hidden = !nextCode.trim();
      }
      if (resetBtn) resetBtn.hidden = !selectedId;
    };

    const scheduleHover = (id) => {
      clearTimeout(hoverOutTimer);
      clearTimeout(hoverInTimer);
      if (!ARCH_GRAPH[id] || hoveredId === id) return;
      hoverInTimer = setTimeout(() => { hoveredId = id; renderArch(); }, 95);
    };

    const scheduleLeave = (id) => {
      clearTimeout(hoverInTimer);
      clearTimeout(hoverOutTimer);
      hoverOutTimer = setTimeout(() => {
        if (hoveredId === id) { hoveredId = null; renderArch(); }
      }, 190);
    };

    const toggleNode = (id) => {
      if (!ARCH_GRAPH[id]) return;
      clearTimeout(hoverInTimer);
      clearTimeout(hoverOutTimer);
      selectedId = selectedId === id ? null : id;
      renderArch();
    };

    nodes.forEach((el) => {
      const id = el.dataset.archNode;
      el.addEventListener('click', () => toggleNode(id));
      el.addEventListener('mouseenter', () => scheduleHover(id));
      el.addEventListener('mouseleave', () => scheduleLeave(id));
      if (el.tagName.toLowerCase() !== 'button') {
        el.addEventListener('keydown', (e) => {
          if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); toggleNode(id); }
        });
      }
    });

    legendLinks.forEach((item) => {
      const id = item.dataset.archLink;
      item.addEventListener('mouseenter', () => scheduleHover(id));
      item.addEventListener('mouseleave', () => scheduleLeave(id));
      item.addEventListener('click', (e) => {
        if (e.target.closest('a')) return;
        toggleNode(id);
      });
    });

    if (resetBtn) {
      resetBtn.addEventListener('click', () => {
        clearTimeout(hoverInTimer);
        clearTimeout(hoverOutTimer);
        selectedId = null;
        hoveredId = null;
        renderArch();
      });
    }

    langListeners.push(renderArch);
    renderArch();
  });

  // 9. Interactive 4-Preset Loader Comparison Switcher (i18n-aware)
  const MARK_CLASS = {
    '-': 'diff-mark diff-mark--bad',
    '+': 'diff-mark diff-mark--ok',
    '=': 'diff-mark diff-mark--same',
  };

  const buildDiffCell = (cellSpec, label) => {
    const td = document.createElement('td');
    td.className = `diff-table__${cellSpec.kind}`;
    td.setAttribute('data-label', label);

    const mark = document.createElement('span');
    mark.className = MARK_CLASS[cellSpec.mark] || 'diff-mark';
    mark.setAttribute('aria-hidden', 'true');
    mark.textContent = cellSpec.mark;
    td.appendChild(mark);

    cellSpec.parts.forEach((part) => {
      if (typeof part === 'string') {
        td.appendChild(document.createTextNode(part));
      } else if (part && typeof part.code === 'string') {
        const codeEl = document.createElement('span');
        codeEl.className = 'diff-code';
        codeEl.textContent = part.code;
        td.appendChild(codeEl);
      }
    });
    return td;
  };

  document.querySelectorAll('[data-migrate-tabs]').forEach((tablist) => {
    const tabs = [...tablist.querySelectorAll('[role="tab"][data-preset]')];
    const panel = tablist.closest('.diff-panel') || document;
    const tabpanel = panel.querySelector('[role="tabpanel"]');
    const pathEl = panel.querySelector('[data-migrate-path]');
    const tbody = panel.querySelector('[data-migrate-body]');
    if (!tabs.length || !tbody) return;

    let activeIndex = Math.max(0, tabs.findIndex((tab) => tab.getAttribute('aria-selected') === 'true'));

    const renderPreset = (index, { animate = true, focus = false } = {}) => {
      activeIndex = index;
      const chosen = tabs[index];
      const key = chosen.dataset.preset;
      const pack = getPack();
      const preset = (pack.migrate && pack.migrate[key]) || (I18N.ko && I18N.ko.migrate && I18N.ko.migrate[key]);
      if (!preset) return;

      tabs.forEach((tab, i) => {
        const active = i === index;
        tab.setAttribute('aria-selected', String(active));
        tab.tabIndex = active ? 0 : -1;
      });
      if (tabpanel && chosen.id) tabpanel.setAttribute('aria-labelledby', chosen.id);

      if (pathEl) pathEl.textContent = preset.path;

      const beforeLabel = t('migrate.colBefore') || '기존 환경';
      const afterLabel = t('migrate.colAfter') || 'NeoUMM 전환 후';

      const frag = document.createDocumentFragment();
      preset.rows.forEach((row, rowIdx) => {
        const tr = document.createElement('tr');
        if (animate && !reducedMotion()) {
          tr.className = 'is-row-enter';
          tr.style.animationDelay = `${rowIdx * 45}ms`;
        }
        const topicTd = document.createElement('td');
        topicTd.className = 'diff-table__topic';
        topicTd.textContent = row.topic;
        tr.appendChild(topicTd);
        tr.appendChild(buildDiffCell(row.before, beforeLabel));
        tr.appendChild(buildDiffCell(row.after, afterLabel));
        frag.appendChild(tr);
      });
      tbody.replaceChildren(frag);

      if (focus) chosen.focus({ preventScroll: true });
    };

    tabs.forEach((tab, i) => {
      tab.addEventListener('click', () => renderPreset(i, { animate: true }));
      tab.addEventListener('keydown', (e) => {
        let next = null;
        if (e.key === 'ArrowRight') next = (i + 1) % tabs.length;
        else if (e.key === 'ArrowLeft') next = (i - 1 + tabs.length) % tabs.length;
        else if (e.key === 'Home') next = 0;
        else if (e.key === 'End') next = tabs.length - 1;
        if (next === null) return;
        e.preventDefault();
        renderPreset(next, { animate: true, focus: true });
      });
    });

    langListeners.push(() => renderPreset(activeIndex, { animate: false }));
    renderPreset(activeIndex, { animate: false });
  });

  // 10. Polite OS detection for CTA label, direct download href, and platform row highlight (i18n-aware)
  (() => {
    const osCtas = [...document.querySelectorAll('[data-os-cta]')];
    const osDlLinks = [...document.querySelectorAll('[data-os-dl]')];
    const osRows = [...document.querySelectorAll('[data-os-row]')];
    if (!osCtas.length && !osDlLinks.length && !osRows.length) return;

    const uad = navigator.userAgentData;
    const rawPlatform = `${(uad && uad.platform) || ''} ${navigator.platform || ''}`.toLowerCase();
    const ua = (navigator.userAgent || '').toLowerCase();
    if (/android|iphone|ipad|ipod/.test(ua)) return;

    let detectedOsKey = 'osCta.default';
    let matchedRows = [];

    const applyOsHighlight = () => {
      const label = t(detectedOsKey) || t('osCta.default');
      if (label) osCtas.forEach((el) => { el.textContent = label; });
      const matchSet = new Set(matchedRows);
      osRows.forEach((row) => {
        row.classList.toggle('is-os-match', matchSet.has(row.dataset.osRow));
      });
      if (matchedRows.length === 1) {
        const direct = document.querySelector(`[data-os-row="${matchedRows[0]}"] .platform-table__dl`);
        if (direct && direct.href) {
          osDlLinks.forEach((a) => { a.href = direct.href; });
        }
      }
    };

    if (/win/.test(rawPlatform) || /windows/.test(ua)) {
      detectedOsKey = 'osCta.windows';
      matchedRows = ['windows-x64'];
    } else if (/mac/.test(rawPlatform) || /mac os x|macintosh/.test(ua)) {
      detectedOsKey = 'osCta.macos';
      const armHint = /arm64|aarch64/.test(rawPlatform) || /arm64|aarch64/.test(ua);
      matchedRows = armHint ? ['macos-arm64'] : ['macos-arm64', 'macos-x64'];
      if (!armHint && uad && typeof uad.getHighEntropyValues === 'function') {
        uad.getHighEntropyValues(['architecture']).then((hints) => {
          const arch = (hints && hints.architecture || '').toLowerCase();
          if (arch === 'arm') { matchedRows = ['macos-arm64']; applyOsHighlight(); }
          else if (arch === 'x86') { matchedRows = ['macos-x64']; applyOsHighlight(); }
        }).catch(() => {});
      }
    } else if (/linux|x11/.test(rawPlatform) || /linux/.test(ua)) {
      detectedOsKey = 'osCta.linux';
      matchedRows = ['linux-x64'];
    }

    langListeners.push(applyOsHighlight);
    applyOsHighlight();
  })();

  // 11. Inline clipboard copy buttons (i18n-aware)
  const copyText = async (text) => {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
      try { await navigator.clipboard.writeText(text); return true; } catch { /* fallback */ }
    }
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.setAttribute('readonly', '');
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    ta.style.pointerEvents = 'none';
    document.body.appendChild(ta);
    ta.select();
    let ok = false;
    try { ok = document.execCommand('copy'); } catch { ok = false; }
    ta.remove();
    return ok;
  };

  document.querySelectorAll('[data-copy]').forEach((btn) => {
    const stateEl = btn.querySelector('.copy-chip__state');
    let resetTimer = 0;

    btn.addEventListener('click', async () => {
      const value = btn.getAttribute('data-copy');
      if (!value) return;
      const ok = await copyText(value);
      if (!ok || !stateEl) return;
      clearTimeout(resetTimer);
      stateEl.textContent = t('copy.done') || '복사됨';
      btn.classList.add('is-copied');
      resetTimer = setTimeout(() => {
        stateEl.textContent = t('copy.idle') || '복사';
        btn.classList.remove('is-copied');
      }, 1800);
    });
  });

  // 12. Native <dialog> screenshot lightbox
  (() => {
    const dialog = document.querySelector('[data-lightbox]');
    if (!dialog || typeof dialog.showModal !== 'function') return;

    const imgEl = dialog.querySelector('[data-lightbox-img]');
    const captionEl = dialog.querySelector('[data-lightbox-caption]');
    const closeBtn = dialog.querySelector('[data-lightbox-close]');
    const triggers = [...document.querySelectorAll('[data-zoom]')];
    if (!triggers.length || !imgEl) return;

    let lastTrigger = null;

    const openLightbox = (trigger) => {
      const figure = trigger.closest('figure');
      const fallbackImg = figure ? figure.querySelector('img') : null;
      const fallbackCaption = figure ? figure.querySelector('figcaption') : null;

      const src = trigger.getAttribute('data-zoom-src') || (fallbackImg ? fallbackImg.currentSrc || fallbackImg.src : '');
      if (!src) return;
      const alt = trigger.getAttribute('data-zoom-alt') || (fallbackImg ? fallbackImg.alt : '');
      const caption = trigger.getAttribute('data-zoom-caption') || (fallbackCaption ? fallbackCaption.textContent.trim() : '');

      imgEl.src = src;
      imgEl.alt = alt;
      if (captionEl) {
        captionEl.textContent = caption;
        captionEl.hidden = !caption;
      }

      lastTrigger = trigger;
      if (!dialog.open) dialog.showModal();
    };

    triggers.forEach((btn) => btn.addEventListener('click', () => openLightbox(btn)));
    if (closeBtn) closeBtn.addEventListener('click', () => { if (dialog.open) dialog.close(); });
    dialog.addEventListener('click', (e) => { if (e.target === dialog && dialog.open) dialog.close(); });
    dialog.addEventListener('close', () => {
      const target = lastTrigger;
      lastTrigger = null;
      if (target && target.isConnected) target.focus({ preventScroll: true });
    });
  })();

  // 13. Scroll-spy navigation (immediate on click + accurate against sticky masthead)
  (() => {
    const sectionIds = ['screens', 'architecture', 'migration', 'platforms', 'download'];
    const sections = sectionIds.map((id) => document.getElementById(id)).filter(Boolean);
    const links = [...document.querySelectorAll('.masthead__link[href^="#"], .masthead__drawer a[href^="#"]')];
    if (!sections.length || !links.length) return;

    let lockedId = null;
    let lockTimer = 0;

    const applyActive = (activeId) => {
      links.forEach((link) => {
        const id = link.getAttribute('href').slice(1);
        if (activeId && id === activeId) link.setAttribute('aria-current', 'location');
        else link.removeAttribute('aria-current');
      });
    };

    const computeActive = () => {
      if (lockedId) return;
      const doc = document.documentElement;
      const atBottom = window.scrollY + window.innerHeight >= doc.scrollHeight - 40;
      if (atBottom) {
        const lastNav = sections.findLast((s) => links.some((l) => l.getAttribute('href') === `#${s.id}`));
        applyActive(lastNav ? lastNav.id : null);
        return;
      }

      const threshold = 140;
      let current = null;
      for (const section of sections) {
        if (section.getBoundingClientRect().top <= threshold) current = section.id;
      }
      applyActive(current);
    };

    let scheduled = false;
    const onScroll = () => {
      if (scheduled) return;
      scheduled = true;
      requestAnimationFrame(() => { scheduled = false; computeActive(); });
    };

    links.forEach((link) => {
      link.addEventListener('click', () => {
        const id = link.getAttribute('href').slice(1);
        if (!id) return;
        lockedId = id;
        applyActive(id);
        clearTimeout(lockTimer);
        lockTimer = setTimeout(() => { lockedId = null; computeActive(); }, 700);
      });
    });

    computeActive();
    window.addEventListener('scroll', onScroll, { passive: true });
    window.addEventListener('resize', onScroll, { passive: true });
    window.addEventListener('hashchange', computeActive);
  })();

  // 14. One-shot section reveal & staggered children
  (() => {
    const targets = [...document.querySelectorAll('[data-reveal]')];
    if (!targets.length) return;

    if (reducedMotion() || !('IntersectionObserver' in window)) {
      targets.forEach((el) => el.classList.add('is-in'));
      return;
    }

    const io = new IntersectionObserver((entries) => {
      entries.forEach((entry) => {
        if (!entry.isIntersecting) return;
        entry.target.classList.add('is-in');
        io.unobserve(entry.target);
      });
    }, { rootMargin: '0px 0px -8% 0px', threshold: 0.05 });

    targets.forEach((el) => io.observe(el));
  })();
})();
