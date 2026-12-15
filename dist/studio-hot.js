// Injected synchronously by the development host before the tool scripts.
(() => {
  'use strict';
  if (location.origin !== 'https://camp168-qr.local') return;
  const loaded = document.currentScript.dataset;
  const drawOrigin = 'https://draw.camp168-qr.local';
  const guards = new Map();
  let initial;
  globalThis.CampStudioHot = Object.freeze({
    guard(name, idle) { guards.set(name, idle); },
    get ready() {
      return initial !== undefined && guards.has('codes') &&
        (!window.chrome?.webview || ['momo','split','convert','rename'].every(name => guards.has(name)));
    }
  });
  const badge = document.createElement('span');
  badge.id = 'studioHR';
  badge.style.cssText = 'font:700 .7rem system-ui;letter-spacing:0;white-space:nowrap';
  function pending(waiting) {
    badge.title = '整套工具熱更新已啟用' + (waiting ? '，待更新' : '');
    badge.textContent = waiting && innerWidth >= 700 ? 'HR 待更新' : 'HR';
    badge.style.color = waiting ? '#ffdf70' : '#bdddff';
  }

  // Only navigation choices (never form values, file paths or credentials)
  // are carried over to a fresh document in the same window.
  const navKey = 'camp168-studio-dev-tabs';
  const buttons = () => document.querySelectorAll('button[data-category],button[data-image-tool],' +
    'button[data-tab],button[data-mode],button[data-pane-target],button[data-tool-pane-target]');
  const buttonKey = button => [button.closest('.tool-view')?.id, button.dataset.category,
    button.dataset.imageTool, button.dataset.tab, button.dataset.mode, button.dataset.paneTarget,
    button.dataset.toolPaneTarget].join('/');
  const selected = button => button.getAttribute('aria-pressed') === 'true';
  function restoreNavigation() {
    try {
      const saved = JSON.parse(sessionStorage.getItem(navKey));
      sessionStorage.removeItem(navKey);
      if (!Array.isArray(saved)) return;
      for (const button of buttons()) {
        if (!selected(button) && saved.includes(buttonKey(button))) button.click();
      }
    } catch { /* Storage may be disabled. */ }
  }

  // The app seeds sample data and styles at startup. Compare against those
  // initialized controls rather than the uninitialized HTML defaults.
  const formState = () => JSON.stringify([...document.querySelectorAll('input,textarea,select')]
    .map(el => [el.id, el.type === 'checkbox' ? el.checked :
      el.id === 'previewItem' || el.id.endsWith('ResultFolder') ? Math.max(0, el.selectedIndex) : el.value]));
  function idle() {
    if (!globalThis.CampStudioHot.ready) return false;
    if (document.querySelector('dialog[open],input:focus,textarea:focus,select:focus,.dragging,.drag-target')) return false;
    return [...guards.values()].every(test => test()) && formState() === initial;
  }

  async function drawIdle() {
    const frame = document.querySelector('#drawTool iframe[src]');
    if (!frame) return true;
    const child = frame.contentWindow;
    if (!child || new URL(frame.src).origin !== drawOrigin) return false;
    const nonce = crypto.randomUUID();
    return new Promise(resolve => {
      const done = idle => {
        clearTimeout(timer);
        removeEventListener('message', receive);
        resolve(idle);
      };
      const receive = event => {
        if (event.origin !== drawOrigin || event.source !== child || event.data?.type !== 'camp168:idle' ||
            event.data.nonce !== nonce) return;
        done(event.data.idle === true && frame.isConnected && frame.contentWindow === child);
      };
      const timer = setTimeout(() => done(false), 1000);
      addEventListener('message', receive);
      child.postMessage({type:'camp168:idle?', nonce}, drawOrigin);
    });
  }

  // Stage the full local stylesheet set before removing anything. A failed
  // read during an editor save leaves the old styles in place for a retry.
  async function swapStyles(stamp) {
    const links = [...document.querySelectorAll('link[rel~="stylesheet"][href]')]
      .filter(link => new URL(link.href).origin === location.origin);
    const staged = links.map(link => {
      const copy = link.cloneNode();
      const url = new URL(link.href);
      url.searchParams.set('v', stamp);
      copy.href = url.href;
      copy.media = 'not all';
      return copy;
    });
    try {
      await Promise.all(staged.map((copy, i) => new Promise((resolve, reject) => {
        const timer = setTimeout(reject, 5000);
        copy.onload = () => { clearTimeout(timer); resolve(); };
        copy.onerror = () => { clearTimeout(timer); reject(); };
        links[i].after(copy);
      })));
      links.forEach((link, i) => { staged[i].media = link.media; link.remove(); });
    } catch (error) {
      staged.forEach(copy => copy.remove());
      throw error;
    }
  }

  let css = loaded.css;
  let previous = '';
  let checking = false;
  let activating = false;
  async function activate(hash) {
    const tab = document.querySelector('button[data-category][aria-pressed="true"]')?.dataset.category;
    if (!['codes','images','rename','draw'].includes(tab)) return;
    activating = true;
    document.body.inert = true;
    const unlock = () => { activating = false; document.body.inert = false; };
    const timer = setTimeout(unlock, 20000);
    let accepted = false;
    try {
      const response = await fetch('/_studio-activate', {method:'POST', signal:AbortSignal.timeout(19000),
        headers:{'X-Studio-Update':hash, 'X-Studio-Tab':tab}});
      accepted = response.status === 200 && (await response.json()).ok === true;
    } finally {
      if (!accepted) { clearTimeout(timer); unlock(); previous = ''; }
    }
  }

  async function check() {
    if (checking || activating) return;
    checking = true;
    try {
      const res = await fetch('/_studio-revision.json', {
        cache:'no-store', signal:AbortSignal.timeout(5000),
        headers:{'X-Studio-Ready':globalThis.CampStudioHot.ready ? '1' : '0',
          'X-Studio-Script':loaded.script, 'X-Studio-Css':css}
      });
      if (!res.ok) { previous = ''; return; }
      const {script, css:style, native = ''} = await res.json();
      if (typeof script !== 'string' || !script || typeof style !== 'string' || !style ||
          typeof native !== 'string' || (native && !/^[0-9A-F]{64}$/.test(native))) { previous = ''; return; }
      const revision = JSON.stringify([script, style, native]);
      if (previous !== revision) { previous = revision; return; }
      if (style !== css) { pending(true); await swapStyles(style); css = style; }
      const waiting = Boolean(native) || script !== loaded.script;
      pending(waiting);
      if (!waiting || !idle() || !await drawIdle() || !idle()) return;
      if (native) return await activate(native);
      sessionStorage.setItem(navKey, JSON.stringify([...buttons()].filter(selected).map(buttonKey)));
      location.reload();
    } catch { previous = ''; }
    finally { checking = false; }
  }

  document.addEventListener('DOMContentLoaded', () => {
    document.getElementById('appVersion')?.after(badge);
    pending(false);
    initial = formState();
    restoreNavigation();
    setInterval(check, 1000);
  }, {once:true});
})();
