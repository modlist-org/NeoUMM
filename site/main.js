(() => {
  const reducedMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

  // Promo-matched 6x real-time quartic ease-out benchmark race (transform-only, visible at rest without JS)
  document.querySelectorAll('[data-bench]').forEach((root) => {
    const rows = [...root.querySelectorAll('[data-bench-row]')].map((el) => ({
      secs: Number(el.dataset.secs),
      bar: el.querySelector('[data-bench-bar]'),
      clock: el.querySelector('[data-bench-clock]'),
    }));
    const replay = root.querySelector('[data-bench-replay]');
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
          const t = Math.min(1, elapsed / dur);
          const f = 1 - (1 - t) ** 4;
          renderFrame(row, f);
          if (t < 1) done = false;
        });
        if (!done) raf = requestAnimationFrame(tick);
        else resetFinal();
      };
      raf = requestAnimationFrame(tick);
    };

    if (replay) replay.addEventListener('click', run);
    if (!reducedMotion()) run();
  });

  // Accessible tab switcher with find-in-page beforematch sync and keyboard fallback
  document.querySelectorAll('[data-tabs]').forEach((root) => {
    const tablist = root.querySelector('[role="tablist"]');
    const tabs = [...root.querySelectorAll('[role="tab"]')];
    const panels = [...root.querySelectorAll('[role="tabpanel"]')];
    if (!tablist || tabs.length === 0 || tabs.length !== panels.length) return;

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
        } else {
          panel.setAttribute('hidden', 'until-found');
          panel.removeAttribute('tabindex');
        }
      });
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
        for (const { target, intersectionRatio } of entries) {
          tablist.classList.toggle(target === first ? 'more-start' : 'more-end', intersectionRatio < 1);
        }
      }, { root: tablist, threshold: 1, rootMargin: '1px' });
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
})();
