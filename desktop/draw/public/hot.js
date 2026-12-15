(() => {
  'use strict';
  const loaded = document.currentScript.dataset;
  let css = loaded.css;
  let running = false;
  let previous = '';
  // Suppress the normal leave prompt only for the host's in-place update.
  const prepareReload = () => { hotReloadUntil = Date.now() + 3000; };
  const check = async () => {
    if (running) return;
    running = true;
    try {
      // Counts only. The CLI never receives page text, links, IDs or credentials.
      const count = selector => document.querySelectorAll('#rows ' + selector).length;
      const view = platform === 'fb' && (active().source?.authorStats || active().source?.chrome)
        ? [count('tr'),count('.person > .missing'),count('.person > a'),count('a.comment-link')].join(',')
        : '0,0,0,0';
      const res = await fetch('/_draw-revision.json', {cache:'no-store',headers:{'X-Draw-View':view}});
      if (!res.ok) { previous = ''; return; }
      const next = await res.json();
      if (!next.script || !next.css || (loaded.backend && !next.backend)) { previous = ''; return; }
      // Only apply changes after two identical observations while editors save.
      const revision = [next.script,next.css,next.backend].join('/');
      if (previous !== revision) {
        previous = revision;
        return;
      }
      if (next.css !== css) {
        const link = document.querySelector('link[rel="stylesheet"]');
        const replacement = link.cloneNode();
        replacement.href = '/draw.css?v=' + encodeURIComponent(next.css);
        replacement.addEventListener('load', () => { link.remove(); css = next.css; }, {once:true});
        replacement.addEventListener('error', () => replacement.remove(), {once:true});
        link.after(replacement);
      }
      const backendChanged = loaded.backend && next.backend !== loaded.backend;
      if (backendChanged) {
        const refreshed = await fetch('/_draw-restart',{method:'POST',headers:{'X-Draw-Backend':next.backend},
          signal:AbortSignal.timeout(10000)});
        if (!refreshed.ok) return;
      }
      if (backendChanged || next.script !== loaded.script) {
        prepareReload();
        location.reload();
      }
    } catch { previous = ''; }
    finally { running = false; }
  };
  setInterval(check, 1000);
})();
