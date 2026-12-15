(function () {
  'use strict';
  const publishedAt = Date.parse('2026-12-15T17:18:00+08:00');
  const highlightEndsAt = publishedAt + 7*24*60*60*1000;
  const notes = [
    '點一次 Chrome 的「留言抽獎」就會自動讀取，核對貼文網址、原留言連結與總數後直接送回小工具。',
    '確認得獎後可按「查看中獎名單」，自訂活動標題及切換純截圖模式。點畫面或按 Esc 可還原。',
    '切到「留言抽獎」就會檢查 Chrome 擴充功能並自動接收。若仍是舊版，請用「首次設定」的新路徑重新載入未封裝項目。',
    '可設定最少 TAG 人數。按讚與分享可分別勾選，抽出候選人後只需核對所選項目，結果會一起匯出。',
    '留言抽獎只保留一套流程。按「載入示範留言」即可預演抽獎、確認得獎、遞補和匯出。',
    'Facebook 留言抽獎預設開啟「免金鑰」。授權、權杖和粉專選擇都放在「金鑰」分頁。',
    '點選 Chrome 的「留言抽獎」擴充功能，即可自動捲動和展開留言。',
    '本機開發版四個分頁均支援熱更新。版號旁會顯示 HR。有未完成的工作時，程式會等到閒置再重新載入。',
    '以金鑰匯入時，點選姓名可開啟原留言。再匯入同一篇 Chrome 貼文時，會依留言編號逐一比對。',
    '本機診斷只保留最新匯入統計，不會寫入姓名、留言或金鑰。',
    '新增「留言抽獎」，可使用粉專存取權杖或 Facebook 授權，輸入貼文網址匯入留言。',
    '版本改用台灣日期加上當日建置序號。'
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
