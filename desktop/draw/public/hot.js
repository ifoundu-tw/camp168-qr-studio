(() => {
  'use strict';
  const loaded = document.currentScript.dataset;
  let css = loaded.css;
  let running = false;
  let previous = '';
  let restarting = false;
  const isIdle = () => !restarting && !busy && !loginBusy && !tokens.size && loginStatus === 'idle' &&
    !Object.entries(state).some(([key,a]) => a.comments.length || a.draw || a.posts.length ||
      a.source || a.assetId || a.phrase || a.commentMode !== 'any' || a.quantity !== '1' ||
      a.like || a.share || a.mentionMinimum !== '' || a.entryMode !== (key === 'fb' ? 'comment' : 'account')) &&
    !document.querySelector('input:focus, select:focus, textarea:focus') &&
    !Array.from(document.querySelectorAll('input')).some(el =>
      el.type === 'checkbox' ? el.checked !== el.defaultChecked : el.value !== el.defaultValue) &&
    !Array.from(document.querySelectorAll('select')).some(el => el.options.length &&
      el.selectedIndex !== Math.max(0, Array.from(el.options).findIndex(option => option.defaultSelected)));
  const studio = 'https://camp168-qr.local';
  window.addEventListener('message',event=>{
    if (event.origin !== studio || event.source !== parent || event.data?.type !== 'camp168:idle?' ||
        typeof event.data.nonce !== 'string' || event.data.nonce.length > 128) return;
    parent.postMessage({type:'camp168:idle',nonce:event.data.nonce,idle:isIdle()},studio);
  });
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
      if (!res.ok) return;
      const next = await res.json();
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
      // Never reset credentials, a roster or an in-progress draw for an edit.
      if (!isIdle()) return;
      if (loaded.backend && next.backend && next.backend !== loaded.backend) {
        restarting = true;
        document.body.inert = true;
        try {
          const refreshed = await fetch('/_draw-restart',{method:'POST',headers:{'X-Draw-Backend':next.backend},
            signal:AbortSignal.timeout(10000)});
          if (!refreshed.ok) return;
        } finally {
          restarting = false;
          document.body.inert = false;
        }
        if (isIdle()) location.reload();
      } else if (next.script !== loaded.script) location.reload();
    } catch { /* A save in progress will be picked up on the next poll. */ }
    finally { running = false; }
  };
  setInterval(check, 1000);
})();
