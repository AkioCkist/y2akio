// Injected into the Studocu document page by StudocuService (WebView2).
// Studocu renders each page (pdf2htmlEX output) into .pf > .page-content only while it is near the
// viewport, toggles off-screen pages to display:none, lazy-loads the page background images and
// scales the whole viewer with a CSS transform. This script walks every page so Studocu renders it,
// forces the images to load, then lays the document out for printing: only the pages stay visible,
// unscaled, one per printed sheet at the page's real size. Same idea as Studocu-Scribd-Helper.
// Long work runs in the background; C# polls window.__y2aStudocu.state.
(() => {
  if (window.__y2aStudocu) return;

  const ZOOM = 4 / 3; // pdf2htmlEX lays pages out in pt-as-px; 4/3 gives the real paper size at 96 dpi
  const sleep = ms => new Promise(r => setTimeout(r, ms));

  const pageFrames = () =>
    [...document.querySelectorAll('.pf')].filter(pf => pf.querySelector('.page-content') || pf.closest('[data-page-index]'));

  const contentOf = pf => pf.querySelector('.page-content');
  const isFilled = pf => {
    const c = contentOf(pf);
    return !!c && (!!c.querySelector('img,svg,canvas') || c.textContent.trim().length > 0);
  };

  // Pages Studocu only shows as a blurred preview (Premium-locked). They are left out of the PDF, not unblurred.
  const blurred = e => !!e && (getComputedStyle(e).filter.includes('blur') || /blurred/i.test(e.className));
  const isLocked = pf => blurred(pf) || blurred(contentOf(pf));
  const isUsable = pf => isFilled(pf) && !isLocked(pf);

  const state = { phase: 'idle', total: 0, done: 0, error: null, usable: 0, locked: 0, missing: 0 };

  function info() {
    const frames = pageFrames();
    const h1 = document.querySelector('h1');
    return {
      pages: frames.length,
      filled: frames.filter(isFilled).length,
      locked: frames.filter(isLocked).length,
      title: (h1 ? h1.textContent : document.title).trim(),
      challenge: !!document.querySelector('#challenge-form, #cf-challenge-running, .cf-turnstile, iframe[src*="challenges.cloudflare.com"]'),
    };
  }

  function forceEager(img) {
    img.loading = 'eager';
    const ds = img.dataset || {};
    const srcset = ds.srcset || img.getAttribute('data-lazy-srcset');
    if (srcset && !img.srcset) img.srcset = srcset;
    const src = ds.src || img.getAttribute('data-lazy-src') || ds.original;
    if (src && (!img.getAttribute('src') || img.getAttribute('src').startsWith('data:'))) img.src = src;
  }

  const imageDone = img => img.complete && (img.naturalWidth > 0 || !img.getAttribute('src'));

  async function hydrate(pageTimeoutMs) {
    const frames = pageFrames();
    state.total = frames.length;
    state.done = 0;
    state.phase = 'render';
    const se = document.scrollingElement || document.documentElement;
    const startY = window.scrollY;

    for (const pf of frames) {
      if (!isFilled(pf) && !isLocked(pf)) {
        pf.scrollIntoView({ block: 'center', behavior: 'instant' });
        const until = Date.now() + pageTimeoutMs;
        while (!isFilled(pf) && Date.now() < until) await sleep(50);
      }
      pf.querySelectorAll('img').forEach(forceEager);
      state.done++;
    }

    state.phase = 'images';
    const imgs = frames.flatMap(pf => [...pf.querySelectorAll('img')]);
    imgs.forEach(forceEager);
    state.total = imgs.length;
    const until = Date.now() + 120000;
    for (;;) {
      state.done = imgs.filter(imageDone).length;
      if (state.done >= imgs.length || Date.now() > until) break;
      await sleep(200);
    }
    try { await document.fonts.ready; } catch { }
    se.scrollTo(0, startY);

    state.usable = frames.filter(isUsable).length;
    state.locked = frames.filter(isLocked).length;
    state.missing = frames.filter(pf => !isFilled(pf)).length;
    state.phase = 'ready';
  }

  // Print layout. Studocu is a React app: it re-renders its own elements (and their class lists) at any
  // time, e.g. it brings back the sticky top bar when the page scrolls up. So nothing is changed on its
  // elements: the readable pages are copied into a container of our own under <body>, every other child
  // of <body> is hidden by one stylesheet rule, and the copies are printed.
  const ROOT_ID = 'y2a-print-root';
  const STYLE_ID = 'y2a-print-style';

  function layoutForPrint() {
    restore();
    const frames = pageFrames().filter(isUsable);
    if (!frames.length) throw new Error('No readable pages found.');

    const root = document.createElement('div');
    root.id = ROOT_ID;
    // pdf2htmlEX's rules are scoped under the viewer's classes (".p2hv .pf ..."): rebuild that class chain
    // with plain wrappers; their own layout (Studocu's scaling, grids, widths, fade-in opacity) is reset by the stylesheet.
    let host = root;
    const chain = [];
    for (let e = frames[0].parentElement; e && e !== document.body && e !== document.documentElement; e = e.parentElement)
      if (e.classList.length) chain.unshift(e.className);
    for (const cls of chain) {
      const w = document.createElement('div');
      w.className = cls;
      w.classList.add('y2a-wrap');
      host.appendChild(w);
      host = w;
    }

    const sizes = new Map();
    let last = null;
    for (const pf of frames) {
      // Measure the original: the copy isn't laid out yet. offsetWidth rounds to whole px and a sheet even
      // a fraction smaller than the page spills a blank sheet, so round the computed size up.
      const cs = getComputedStyle(pf);
      const w = Math.ceil((parseFloat(cs.width) || pf.offsetWidth) * ZOOM * 100) / 100;
      const h = Math.ceil((parseFloat(cs.height) || pf.offsetHeight) * ZOOM * 100) / 100;
      const key = `y2a-${Math.round(w)}x${Math.round(h)}`;
      sizes.set(key, [w, h]);

      const copy = pf.cloneNode(true);
      // Inside a page keep only the rendered content (no overlays, banners or ads).
      for (const c of [...copy.children]) if (!c.classList.contains('page-content')) c.remove();
      copy.querySelectorAll('img').forEach(img => { img.loading = 'eager'; img.removeAttribute('loading'); });
      copy.classList.add('y2a-page');
      copy.style.setProperty('page', key);
      host.appendChild(copy);
      last = copy;
    }
    last.classList.add('y2a-last');

    const firstSize = sizes.values().next().value;
    const css = `
      html, body { margin: 0 !important; padding: 0 !important; border: 0 !important; background: #fff !important;
        overflow: visible !important; height: auto !important; min-height: 0 !important; max-height: none !important;
        width: auto !important; transform: none !important; zoom: 1 !important; }
      body > :not(#${ROOT_ID}) { display: none !important; }
      #${ROOT_ID}, #${ROOT_ID} .y2a-wrap { display: block !important; position: static !important; float: none !important;
        width: auto !important; height: auto !important; min-height: 0 !important; max-height: none !important;
        margin: 0 !important; padding: 0 !important; border: 0 !important; overflow: visible !important;
        transform: none !important; zoom: 1 !important; contain: none !important; box-shadow: none !important;
        background: transparent !important; gap: 0 !important; opacity: 1 !important; visibility: visible !important;
        content-visibility: visible !important; }
      #${ROOT_ID} .pf.y2a-page { display: block !important; position: relative !important; zoom: ${ZOOM} !important;
        margin: 0 !important; border: 0 !important; box-shadow: none !important; overflow: hidden !important;
        transform: none !important; opacity: 1 !important; visibility: visible !important;
        content-visibility: visible !important; contain: none !important;
        break-after: page !important; break-inside: avoid !important; }
      #${ROOT_ID} .pf.y2a-page.y2a-last { break-after: auto !important; }
      #${ROOT_ID} .pf.y2a-page > .page-content { display: block !important; visibility: visible !important;
        content-visibility: visible !important; }
      @page { size: ${firstSize[0]}px ${firstSize[1]}px; margin: 0; }
      ${[...sizes].map(([k, [w, h]]) => `@page ${k} { size: ${w}px ${h}px; margin: 0; }`).join('\n')}
    `;
    const style = document.createElement('style');
    style.id = STYLE_ID;
    style.textContent = css;
    document.head.appendChild(style);
    document.body.appendChild(root);
    return { pages: frames.length, sizes: sizes.size };
  }

  // True once the copied pages' images and the fonts have loaded.
  function printReady() {
    const root = document.getElementById(ROOT_ID);
    if (!root) return false;
    const imgs = [...root.querySelectorAll('img')];
    return document.fonts.status === 'loaded' && imgs.every(imageDone);
  }

  function restore() {
    document.getElementById(STYLE_ID)?.remove();
    document.getElementById(ROOT_ID)?.remove();
  }

  window.__y2aStudocu = {
    state,
    info,
    start(pageTimeoutMs) {
      if (state.phase === 'render' || state.phase === 'images') return;
      state.error = null;
      hydrate(Math.max(1000, pageTimeoutMs || 6000)).catch(e => { state.error = String(e && e.message || e); state.phase = 'error'; });
    },
    layoutForPrint,
    printReady,
    restore,
  };
})();
