// Injected synchronously by both hosts before the tool scripts.
(() => {
  'use strict';
  if (location.origin !== 'https://camp168-qr.local') return;
  const loaded = document.currentScript.dataset;
  const development = Boolean(loaded.script && loaded.css);
  const drawOrigin = 'https://draw.camp168-qr.local';
  // A draw child may only lock navigation for its own PNG export. This does
  // not relay native actions, file paths or arbitrary scripts to the host.
  let awardUnlock = null;
  addEventListener('message', event => {
    const frame = document.querySelector('#drawTool iframe[src]');
    if (!frame || event.origin !== drawOrigin || event.source !== frame.contentWindow ||
        event.data?.type !== 'camp168:award-export-lock' || typeof event.data.locked !== 'boolean' ||
        !/^[a-f0-9-]{36}$/.test(event.data.nonce || '')) return;
    if (event.data.locked) {
      if (!awardUnlock) {
        const nodes = [...document.querySelectorAll('.top,.category-switcher')];
        const saved = nodes.map(node => [node,node.inert]);
        saved.forEach(([node]) => { node.inert=true; });
        const timer=setTimeout(unlock,11*60*1000);
        function unlock() {
          clearTimeout(timer);frame.removeEventListener('load',unlock);
          saved.forEach(([node,inert]) => { node.inert=inert; });
          delete frame.dataset.awardExportLock;awardUnlock=null;
        }
        awardUnlock=unlock;frame.addEventListener('load',unlock,{once:true});
      }
      frame.dataset.awardExportLock=event.data.nonce;
    } else if (awardUnlock) awardUnlock();
    event.source.postMessage({type:'camp168:award-export-locked',nonce:event.data.nonce},drawOrigin);
  });
  const mounted = new Set();
  let initialized = false;
  globalThis.CampStudioHot = Object.freeze({
    mounted(name) { mounted.add(name); },
    navigation,
    restoreTabs,
    prepareDrawReload,
    get ready() {
      return initialized && mounted.has('codes') &&
        (!window.chrome?.webview || ['momo','split','convert','desktop','lst'].every(name => mounted.has(name)));
    }
  });
  let badge;
  function pending(waiting, native = '') {
    const updating = waiting || Boolean(native);
    badge.title = native ? '正在背景套用主程式更新' : waiting ? '正在更新工具畫面' : '整套工具熱更新已啟用';
    badge.textContent = updating && innerWidth >= 700 ? 'HR 更新中' : 'HR';
    badge.style.color = updating ? '#ffdf70' : '#bdddff';
  }

  // Only navigation choices (never form values, file paths or credentials)
  // are carried over to a fresh document in the same window.
  const navKey = 'camp168-studio-dev-tabs';
  // Keep the seven-field key format used by existing development sessions.
  // Only these static view names and switcher options may cross WebViews.
  const views = new Set(['','codesTool','imageTool','momoTool','splitTool','convertTool','desktopTool','lstTool']);
  const options = {
    category:['codes','images','draw','private','desktop','lst'],
    imageTool:['momoTool','splitTool','convertTool'],
    tab:['style','center','advanced'],
    mode:['batch','single','barcode'],
    paneTarget:['content','design','preview'],
    toolPaneTarget:['input','output','preview']
  };
  const switches = new Map();
  const selected = button => button.getAttribute('aria-pressed') === 'true';
  function navigation() {
    return [...switches].filter(([button]) => selected(button)).map(([,key]) => key);
  }
  function restoreTabs(keys) {
    if (!Array.isArray(keys)) return;
    for (const [button,key] of switches) {
      if (!selected(button) && keys.includes(key)) button.click();
    }
  }
  function restoreNavigation() {
    for (const button of document.querySelectorAll('button[aria-pressed]')) {
      const view = button.closest('.tool-view')?.id || '';
      if (!views.has(view)) continue;
      const values = Object.keys(options).map(field =>
        options[field].includes(button.dataset[field]) ? button.dataset[field] : '');
      if (values.filter(Boolean).length === 1) switches.set(button,[view,...values].join('/'));
    }
    if (!development) return;
    try {
      const saved = sessionStorage.getItem(navKey);
      sessionStorage.removeItem(navKey);
      restoreTabs(JSON.parse(saved));
    } catch { /* An explicit restoreTabs call still works if storage is disabled. */ }
  }

  async function prepareDrawReload() {
    const frame = document.querySelector('#drawTool iframe[src]');
    if (!frame) return;
    const child = frame.contentWindow;
    if (!child || new URL(frame.src).origin !== drawOrigin) return;
    const nonce = crypto.randomUUID();
    return new Promise(resolve => {
      const done = () => {
        clearTimeout(timer);
        removeEventListener('message', receive);
        resolve();
      };
      const receive = event => {
        if (event.origin !== drawOrigin || event.source !== child || event.data?.type !== 'camp168:update-ready' ||
            event.data.nonce !== nonce) return;
        done();
      };
      const timer = setTimeout(done, 350);
      addEventListener('message', receive);
      child.postMessage({type:'camp168:prepare-update', nonce}, drawOrigin);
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
  async function check() {
    if (checking) return;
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
      if (previous !== revision) { previous = revision; pending(false, native); return; }
      if (style !== css) { pending(true, native); await swapStyles(style); css = style; }
      const changed = script !== loaded.script;
      pending(changed, native);
      if (!changed) return;
      try {
        sessionStorage.setItem(navKey, JSON.stringify(navigation()));
      } catch { /* A disabled session store only affects tab restoration. */ }
      await prepareDrawReload();
      location.reload();
    } catch { previous = ''; }
    finally { checking = false; }
  }

  document.addEventListener('DOMContentLoaded', () => {
    initialized = true;
    restoreNavigation();
    if (!development) return;
    badge = document.createElement('span');
    badge.id = 'studioHR';
    badge.style.cssText = 'font:700 .7rem system-ui;letter-spacing:0;white-space:nowrap';
    document.getElementById('appVersion')?.after(badge);
    pending(false);
    setInterval(check, 1000);
  }, {once:true});
})();
