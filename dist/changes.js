(function () {
  'use strict';
  const publishedAt = Date.parse('2026-12-21T11:30:01+08:00');
  const highlightEndsAt = publishedAt + 7*24*60*60*1000;
  const notes = [
    '修正 Barcode 文字與條碼距離、預覽更新及本機字型邊界，預覽與 PNG／SVG 匯出一致。'
  ];

  const version = globalThis.camp168AppVersion;
  if (!version) return;
  const trigger = document.getElementById('openChanges');
  const dialog = document.getElementById('changeDialog');
  const heading = document.getElementById('changeTitle');
  const list = document.createElement('ul');
  heading.textContent = 'v'+version+' 更新日誌';
  for (const note of notes) {
    const item = document.createElement('li');
    item.textContent = note;
    list.append(item);
  }
  document.getElementById('changeHistory').append(list);

  let expiryTimer;
  function updateLabel() {
    clearTimeout(expiryTimer);
    const now = Date.now();
    const fresh = now >= publishedAt && now < highlightEndsAt;
    trigger.textContent = fresh ? '新功能!!' : '更新日誌';
    trigger.classList.toggle('fresh',fresh);
    if (fresh) expiryTimer = setTimeout(updateLabel,highlightEndsAt-now);
  }
  updateLabel();
  globalThis.addEventListener('focus',updateLabel);
  trigger.hidden = false;
  trigger.addEventListener('click',()=>dialog.showModal());
})();
