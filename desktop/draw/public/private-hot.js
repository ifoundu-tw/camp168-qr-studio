(() => {
  'use strict';
  const loaded = document.currentScript.dataset;
  let previous = '', running = false;
  setInterval(async () => {
    if (running) return;
    running = true;
    try {
      const response = await fetch('/_draw-revision.json', {cache:'no-store',signal:AbortSignal.timeout(5000)});
      if (!response.ok) { previous = ''; return; }
      const next = await response.json();
      if (!next.script || !next.css || !next.backend) { previous = ''; return; }
      const revision = [next.script,next.css,next.backend].join('/');
      if (revision !== previous) { previous = revision; return; }
      const changed = next.backend !== loaded.backend;
      if (changed) {
        const restarted = await fetch('/_draw-restart',{method:'POST',headers:{'X-Draw-Backend':next.backend},signal:AbortSignal.timeout(10000)});
        if (!restarted.ok) return;
      }
      if (changed || next.script !== loaded.script || next.css !== loaded.css) location.reload();
    } catch { previous = ''; }
    finally { running = false; }
  },1000);
})();
