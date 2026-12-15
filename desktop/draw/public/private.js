(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const studioOrigin = 'https://camp168-qr.local';
  const pageSize = 20;
  const maxImageBytes = 2 * 1024 * 1024;
  const taskLabels = {draft:'草稿',active:'處理中',paused:'已暫停',blocked:'需要處理'};
  const stageLabels = {pending:'待處理',sending:'傳送中',sent:'成功',failed:'失敗',uncertain:'待確認',ignored:'不符合條件',none:'尚未回覆'};
  const skipLabels = {baseline:'首次啟動前已有的留言',page:'粉專本身的留言',keyword:'未包含指定關鍵字',
    expired:'已超過可私訊的時限',unknown_time:'無法確認留言時間',unavailable:'這則留言目前無法接收私訊或回覆',
    own_reply:'已送出的活動回覆',duplicate:'已由其他任務處理'};
  let state = {tasks:[],assets:[],auth:{}};
  let selectedId = '';
  let selectedView = 'settings';
  let busy = false;
  let busyAction = '';
  let initialLoading = true;
  let stateLoading = false;
  let activeView = window.parent === window;
  let formDirty = false;
  let formStamp = '';
  let image = null;
  let imageLoading = false;
  let imageGeneration = 0;
  let resultsPage = 0;
  let requestSequence = 0;
  let appliedSequence = 0;
  let connectionFailed = false;
  let namesSession = null;
  let namesGeneration = 0;
  let namesTimer;
  let receiverQueue = Promise.resolve();
  const drafts = new Map();

  function text(element, value) { element.textContent = String(value ?? ''); }
  function notice(value = '', error = false) {
    const element = $('global-notice');
    text(element,value);
    element.hidden = !value;
    element.classList.toggle('error',error);
  }
  function fieldError(id, value = '') { text($(id),value); $(id).hidden = !value; }
  function task() { return state.tasks.find(item => item.id === selectedId); }
  function pages() { return state.assets.filter(asset => asset?.platform === 'fb' && typeof asset.id === 'string'); }
  function pageName(id) { return pages().find(page => page.id === id)?.name || '原授權粉專（需重新授權）'; }
  function mutable() { return !busy && !imageLoading && !state.readOnly && !initialLoading && !connectionFailed; }
  function editable(item = task()) { return item && ['draft','paused'].includes(item.status); }
  function safeFacebook(value) {
    if (typeof value !== 'string' || value.length > 2048) return '';
    try {
      const url = new URL(value);
      return url.protocol === 'https:' && /^(?:(?:www|m|web)\.)?facebook\.com$/.test(url.hostname) &&
        !url.username && !url.password && !url.port ? url.href : '';
    } catch { return ''; }
  }
  function validPost(value) { return /^\d{1,40}(?:_\d{1,40})?$/.test(value) || !!safeFacebook(value) || /^https:\/\/fb\.watch\/[A-Za-z0-9_-]+\/?(?:\?[^#]*)?$/.test(value); }
  function setLink(element, value) {
    const url = safeFacebook(value);
    element.hidden = !url;
    if (url) element.href = url;
    else element.removeAttribute('href');
  }
  function timestamp(value) {
    if (!value) return '';
    const date = new Date(value);
    return Number.isFinite(date.getTime()) ? date.toLocaleString('zh-TW',{month:'numeric',day:'numeric',hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false}) : '';
  }
  function count(value) { const n = Number(value); return Number.isFinite(n) ? Math.max(0,Math.trunc(n)) : 0; }
  function rows(item = task()) { return Array.isArray(item?.comments) ? item.comments : []; }
  function completed(row) { return row.privateStatus === 'sent' && row.publicStatus === 'sent'; }
  function uncertain(row) { return row.privateStatus === 'uncertain' || row.publicStatus === 'uncertain'; }
  function failed(row) { return !uncertain(row) && (row.privateStatus === 'failed' || row.publicStatus === 'failed'); }
  function rowStatus(row) {
    if (uncertain(row)) return ['待確認','uncertain'];
    if (failed(row)) return ['失敗','failed'];
    if (completed(row)) return ['已完成','done'];
    if (row.privateStatus === 'ignored') return ['已略過',''];
    if (row.privateStatus === 'sending' || row.publicStatus === 'sending') return ['處理中','active'];
    if (row.privateStatus === 'sent') return ['私訊成功，待回覆',''];
    return ['待處理',''];
  }
  function badge(label, kind = '') {
    const element = document.createElement('span');
    element.className = 'badge' + (kind ? ' ' + kind : '');
    text(element,label);
    return element;
  }

  async function request(path, body = {}) {
    const response = await fetch(path, {method:'POST',headers:{'Content-Type':'application/json','X-Draw-Meta':'1'},
      body:JSON.stringify(body),signal:AbortSignal.timeout(path === '/private/start' ? 110000 : 25000),cache:'no-store'});
    let result;
    try { result = await response.json(); }
    catch { throw new Error('無法讀取服務回應，請稍後重新整理。'); }
    if (!response.ok || result?.error) throw new Error(result?.error || '操作未完成，請稍後再試。');
    return result;
  }
  function applyState(result, sequence, forceForm = false) {
    if (sequence < appliedSequence || !result || !Array.isArray(result.tasks)) return;
    appliedSequence = sequence;
    state = {...result,assets:Array.isArray(result.assets) ? result.assets : [],auth:result.auth || {}};
    connectionFailed = false;
    if (!state.tasks.some(item => item.id === selectedId)) {
      selectedId = state.tasks[0]?.id || '';
      formStamp = '';
      formDirty = false;
      selectedView = task()?.status === 'active' ? 'results' : 'settings';
    }
    if (forceForm) formStamp = '';
    render();
  }
  async function refreshState() {
    if (stateLoading || busy || imageLoading) return;
    stateLoading = true;
    const sequence = ++requestSequence;
    try {
      const result = await request('/private/state');
      if (connectionFailed) notice('已重新連線，任務狀態已更新。');
      applyState(result,sequence);
    } catch (error) {
      connectionFailed = true;
      notice(error.name === 'TimeoutError' ? '讀取狀態逾時，正在重新連線。' : error.message || '無法讀取任務，正在重新連線。',true);
    } finally {
      initialLoading = false;
      stateLoading = false;
      render();
    }
  }
  async function mutate(action, body, message, options = {}) {
    if (!mutable()) return false;
    busy = true;
    busyAction = action;
    notice(action === 'start' ? '正在確認貼文與啟動任務，請稍候…' : '');
    renderControls();
    const sequence = ++requestSequence;
    try {
      const result = await request('/private/' + action,body);
      if (options.saved) {
        drafts.delete(body.id);
        formDirty = false;
        formStamp = '';
      }
      applyState(result,sequence,!!options.saved);
      if (message) notice(message);
      return result;
    } catch (error) {
      const message = ['TimeoutError','AbortError'].includes(error.name)
        ? '操作結果尚未確認，請等候任務狀態更新；請勿重複送出。'
        : error.message || '操作未完成，請稍後再試。';
      notice(message,true);
      if (options.errorId) fieldError(options.errorId,message);
      return false;
    } finally {
      busy = false;
      busyAction = '';
      render();
      void refreshState();
    }
  }

  function populatePages(element, value = '') {
    const options = pages();
    const stamp = JSON.stringify(options.map(page => [page.id,page.name]));
    if (element.dataset.options !== stamp || (value && ![...element.options].some(option => option.value === value))) {
      const children = [new Option(options.length ? '請選擇粉專' : '請先授權粉專','')];
      for (const page of options) children.push(new Option(String(page.name || '未命名粉專'),page.id));
      if (value && !options.some(page => page.id === value)) children.push(new Option('原授權粉專（需重新授權）',value));
      element.replaceChildren(...children);
      element.dataset.options = stamp;
    }
    element.value = value;
  }
  function renderAuth() {
    const auth = state.auth;
    const total = pages().length;
    if (initialLoading) text($('auth-label'),'正在讀取粉專授權…');
    else if (!auth.configured) text($('auth-label'),'請先完成 Facebook 首次設定');
    else if (['waiting','connecting'].includes(auth.status)) text($('auth-label'),'等待 Facebook 授權完成');
    else if (total) text($('auth-label'),'已連線 ' + total + ' 個粉專');
    else text($('auth-label'),'尚無可用的粉專授權');
    text($('auth-message'),initialLoading ? '' : !auth.configured
      ? '請到「留言抽獎 → 金鑰 → 首次設定」完成設定，再回到這裡授權粉專。'
      : ['waiting','connecting'].includes(auth.status) ? '請在開啟的 Facebook 視窗完成授權，這裡會自動更新。'
      : total ? '粉專授權可持續處理任務；Chrome 擴充功能僅用來補上姓名。'
      : auth.message || '請重新授權，並勾選要使用的粉絲專頁。');
    text($('authorize'),['waiting','connecting'].includes(auth.status) ? '等待授權中…' : total ? '重新授權 Facebook' : '授權 Facebook');
  }
  function renderTaskList() {
    text($('task-count'),state.tasks.length + ' 個');
    const signature = JSON.stringify([pages(),state.tasks.map(item => [item.id,item.name,item.pageId,item.status,item.counts?.publicSent])]) + selectedId;
    if ($('task-list').dataset.signature === signature) return;
    $('task-list').dataset.signature = signature;
    const children = state.tasks.map(item => {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'task-item';
      button.setAttribute('aria-current',item.id === selectedId ? 'true' : 'false');
      const name = document.createElement('span');
      name.className = 'item-name';
      text(name,item.name);
      const bottom = document.createElement('span');
      bottom.className = 'item-bottom';
      const page = document.createElement('span');
      page.className = 'item-page';
      text(page,pageName(item.pageId));
      bottom.append(page,badge(taskLabels[item.status] || '需要處理',item.status));
      button.append(name,bottom);
      button.addEventListener('click',() => selectTask(item.id));
      return button;
    });
    if (!children.length) {
      const empty = document.createElement('p');
      empty.className = 'empty sub';
      text(empty,initialLoading ? '正在讀取任務…' : '還沒有任務，先建立一份草稿。');
      children.push(empty);
    }
    $('task-list').replaceChildren(...children);
  }
  function snapshotForm() {
    return {name:$('edit-name').value,pageId:$('edit-page').value,postInput:$('edit-post').value,
      keyword:$('edit-keyword').value,publicReply:$('edit-reply').value,mode:$('edit-mode').value,
      message:$('edit-message').value,template:$('edit-template').value,serials:$('edit-serials').value,
      includeExisting:$('edit-existing').checked,image};
  }
  function selectTask(id) {
    if (busy || imageLoading || id === selectedId) return;
    if (formDirty && selectedId) drafts.set(selectedId,snapshotForm());
    if (namesSession) stopNames('接收已取消。');
    selectedId = id;
    formStamp = '';
    formDirty = drafts.has(id);
    resultsPage = 0;
    selectedView = task()?.status === 'active' ? 'results' : 'settings';
    $('settings-panel').scrollTop = 0;
    document.querySelector('.table-wrap').scrollTop = 0;
    fieldError('settings-error');
    notice();
    render();
  }
  function populateForm(item) {
    const draft = drafts.get(item.id);
    const value = draft || item;
    $('edit-name').value = value.name || '';
    populatePages($('edit-page'),value.pageId || '');
    $('edit-post').value = value.postInput || '';
    $('edit-keyword').value = value.keyword ?? '有興趣';
    $('edit-reply').value = value.publicReply ?? '已私';
    $('edit-mode').value = ['text','image','serial'].includes(value.mode) ? value.mode : 'text';
    $('edit-message').value = draft ? draft.message : item.mode === 'text' ? item.message || '' : '';
    $('edit-template').value = draft ? draft.template : item.mode === 'serial' ? item.message || '' : '您的序號是：{序號}';
    $('edit-serials').value = draft ? draft.serials : (item.serials || []).join('\n');
    $('edit-existing').checked = !!value.includeExisting;
    image = value.image || null;
    $('edit-image').value = '';
    formDirty = !!draft;
    formStamp = item.id + ':' + item.updatedAt;
    renderMode();
  }
  function renderMode() {
    const mode = $('edit-mode').value;
    $('text-fields').hidden = mode !== 'text';
    $('image-fields').hidden = mode !== 'image';
    $('serial-fields').hidden = mode !== 'serial';
    $('image-preview-wrap').hidden = !image;
    if (image?.dataUrl && /^data:image\/(?:jpeg|png|webp);base64,[A-Za-z0-9+/]+={0,2}$/.test(image.dataUrl)) {
      $('image-preview').src = image.dataUrl;
      text($('image-name'),image.name || '已選擇圖片');
    } else {
      $('image-preview').removeAttribute('src');
      $('image-preview-wrap').hidden = true;
    }
  }
  function renderDetail(item) {
    $('task-detail').hidden = !item;
    $('welcome').hidden = !!item;
    if (!item) return;
    text($('task-title'),item.name);
    text($('task-status'),taskLabels[item.status] || '需要處理');
    $('task-status').className = 'badge ' + (Object.hasOwn(taskLabels,item.status) ? item.status : 'blocked');
    text($('task-page'),pageName(item.pageId));
    const post = safeFacebook(item.postUrl || item.postInput) || (/^\d{1,40}_\d{1,40}$/.test(item.postId || '') ? 'https://www.facebook.com/' + item.postId : '');
    setLink($('task-post-link'),post);
    text($('task-post-label'),item.postTitle || (!post ? item.postId || item.postInput : ''));
    text($('last-scan'),timestamp(item.lastCheckedAt) || '尚未檢查');
    text($('next-scan'),item.status === 'active' ? timestamp(item.nextCheckAt) || '即將檢查' : item.status === 'draft' ? '啟動後排程' : '已暫停');
    text($('task-error'),item.lastError || '');
    $('task-error').hidden = !item.lastError;
    const comments = rows(item);
    const counts = item.counts || {};
    text($('count-total'),count(counts.total));
    text($('count-matched'),Math.max(0,count(counts.total) - count(counts.ignored)));
    text($('count-done'),count(counts.publicSent));
    text($('count-failed'),count(counts.failed));
    text($('count-uncertain'),count(counts.uncertain));
    text($('count-names'),comments.filter(row => !String(row.name || '').trim()).length);
    if (!formStamp || (!formDirty && formStamp !== item.id + ':' + item.updatedAt)) populateForm(item);
    else populatePages($('edit-page'),$('edit-page').value);
    text($('serial-remaining'),item.mode === 'serial' ? '已配發 ' + count(counts.serialUsed) + '／' + count(counts.serialTotal) + ' 組序號。' : '');
    renderViews();
    renderResults(item);
  }
  function renderViews() {
    for (const name of ['settings','results']) {
      const active = name === selectedView;
      $(name + '-tab').setAttribute('aria-selected',String(active));
      $(name + '-tab').tabIndex = active ? 0 : -1;
      $(name + '-panel').hidden = !active;
    }
  }
  function renderControls() {
    const item = task();
    const enabled = mutable();
    $('private-app').setAttribute('aria-busy',String(busy || initialLoading || imageLoading));
    $('authorize').disabled = busy || initialLoading || !state.auth.configured || ['waiting','connecting'].includes(state.auth.status);
    for (const id of ['create-name','create-page','create-post','create-task']) $(id).disabled = !enabled;
    $('create-task').disabled = !enabled || !pages().length;
    $('settings-fields').disabled = !enabled || !editable(item);
    for (const id of ['edit-page','edit-post','edit-existing']) $(id).disabled = !!item?.baselineDone;
    $('save-task').disabled = !enabled || !editable(item) || !formDirty;
    $('unsaved').hidden = !formDirty;
    $('task-start').hidden = !item || item.status === 'active';
    text($('task-start'),busyAction === 'start' ? '正在確認貼文與啟動…' : item?.status === 'draft' ? '啟動任務' : '繼續任務');
    $('task-start').disabled = !enabled || !item || formDirty || !pages().some(page => page.id === item.pageId);
    $('task-pause').hidden = !item || !['active','blocked'].includes(item.status);
    $('task-pause').disabled = !enabled;
    $('task-check').hidden = !item || item.status !== 'active';
    $('task-check').disabled = !enabled;
    $('enrich-names').hidden = !!namesSession;
    $('enrich-names').disabled = !enabled || !item?.postId || !rows(item).length;
    $('cancel-enrich').hidden = !namesSession;
    $('cancel-enrich').disabled = busy;
    for (const button of $('comment-rows').querySelectorAll('button')) button.disabled = !enabled;
    text($('settings-help'),state.readOnly ? state.lastError || '目前只能查看任務，請稍後再試。'
      : imageLoading ? '正在讀取圖片，請稍候…'
      : connectionFailed ? '正在重新連線，連線恢復後即可操作。'
      : item?.status === 'active' || item?.status === 'blocked' ? '暫停任務後，可修改私訊與留言設定。'
      : formDirty ? '請先儲存設定，再啟動或繼續任務。' : item?.baselineDone ? '可修改私訊內容；更換粉專或貼文，請建立新任務。' : '儲存草稿不會傳送訊息。按「啟動任務」才會開始。');
    if (state.readOnly) {
      text($('auth-message'),state.lastError || '目前只能查看任務，請稍後再試。');
      $('authorize').disabled = true;
    }
  }
  function render() {
    renderAuth();
    populatePages($('create-page'),$('create-page').value);
    renderTaskList();
    renderDetail(task());
    renderControls();
  }

  function commentLink(item, row) {
    const direct = safeFacebook(row.permalink || row.commentUrl);
    if (direct) return direct;
    const post = safeFacebook(item.postUrl || item.postInput);
    if (!post || !/^\d{1,40}(?:_\d{1,40})?$/.test(row.id || '')) return '';
    const url = new URL(post);
    url.searchParams.set('comment_id',row.id.includes('_') ? row.id.split('_').at(-1) : row.id);
    return url.href;
  }
  function renderResults(item) {
    const filter = $('result-filter').value;
    const all = rows(item);
    const filtered = all.filter(row => filter === 'all' || (filter === 'done' && completed(row)) ||
      (filter === 'failed' && failed(row)) || (filter === 'uncertain' && uncertain(row)) ||
      (filter === 'names' && !String(row.name || '').trim()) ||
      (filter === 'pending' && !completed(row) && !failed(row) && !uncertain(row) && row.privateStatus !== 'ignored'));
    resultsPage = Math.min(resultsPage,Math.max(0,Math.ceil(filtered.length / pageSize) - 1));
    const signature = JSON.stringify([item.id,filter,resultsPage,filtered.slice(resultsPage * pageSize,(resultsPage + 1) * pageSize)]);
    if ($('comment-rows').dataset.signature !== signature) {
      $('comment-rows').dataset.signature = signature;
      const children = filtered.slice(resultsPage * pageSize,(resultsPage + 1) * pageSize).map(row => {
        const tr = document.createElement('tr');
        const comment = document.createElement('td');
        const name = document.createElement('div');
        name.className = 'comment-name';
        const author = document.createElement('span');
        text(author,row.name || '姓名待補');
        name.append(author);
        if (!String(row.name || '').trim()) name.append(badge('不影響處理'));
        const excerpt = document.createElement('p');
        excerpt.className = 'comment-text';
        text(excerpt,row.text || '（未提供留言文字）');
        excerpt.title = String(row.text || '');
        comment.append(name,excerpt);
        const link = commentLink(item,row);
        if (link) {
          const anchor = document.createElement('a');
          anchor.className = 'comment-link';
          anchor.target = '_blank';
          anchor.rel = 'noopener noreferrer';
          anchor.href = link;
          text(anchor,'開啟原留言');
          comment.append(anchor);
        }
        const status = document.createElement('td');
        status.append(badge(...rowStatus(row)));
        const stages = document.createElement('p');
        stages.className = 'comment-stages';
        text(stages,'私訊：' + (stageLabels[row.privateStatus] || '待確認') + '／留言：' + (stageLabels[row.publicStatus] || '待確認'));
        status.append(stages);
        const explanation = document.createElement('td');
        const reason = document.createElement('p');
        reason.className = row.error ? 'comment-error' : 'comment-note';
        text(reason,row.error || (uncertain(row) ? '結果不明，請在 Facebook 核對；不會自動重送。' : skipLabels[row.skipReason] || ''));
        explanation.append(reason);
        if (row.serial) {
          const serial = document.createElement('p');
          serial.className = 'sub';
          text(serial,'配發序號：' + row.serial);
          explanation.append(serial);
        }
        if (row.retryable && failed(row) && !uncertain(row)) {
          const retry = document.createElement('button');
          retry.type = 'button';
          retry.className = 'mini';
          text(retry,row.privateStatus === 'sent' ? '重試公開回覆' : '重試失敗項目');
          retry.addEventListener('click',() => void mutate('retry',{id:item.id,commentId:row.id},'已安排重試失敗項目，請查看最新紀錄。'));
          explanation.append(retry);
        }
        tr.append(comment,status,explanation);
        return tr;
      });
      $('comment-rows').replaceChildren(...children);
    }
    $('results-empty').hidden = filtered.length > 0;
    text($('results-empty'),all.length ? '沒有符合這個篩選條件的留言。' : '啟動任務後，偵測到的留言會顯示在這裡。');
    $('uncertain-help').hidden = !all.some(uncertain);
    $('results-pager').hidden = !filtered.length;
    text($('result-count'),'共 ' + filtered.length + ' 則');
    text($('result-page'),(resultsPage + 1) + '／' + Math.max(1,Math.ceil(filtered.length / pageSize)));
    $('result-prev').disabled = resultsPage === 0;
    $('result-next').disabled = (resultsPage + 1) * pageSize >= filtered.length;
  }

  function dirty() {
    formDirty = true;
    fieldError('settings-error');
    renderMode();
    renderControls();
  }
  function buildSettings() {
    const value = snapshotForm();
    return {id:selectedId,name:value.name.trim(),pageId:value.pageId,postInput:value.postInput.trim(),
      keyword:value.keyword.trim(),publicReply:value.publicReply.trim(),mode:value.mode,
      message:value.mode === 'serial' ? value.template.trim() : value.mode === 'text' ? value.message.trim() : '',
      image:value.mode === 'image' ? value.image : null,
      serials:value.mode === 'serial' ? value.serials.split(/\r?\n/).map(value => value.trim()).filter(Boolean) : [],
      includeExisting:value.includeExisting};
  }
  function validateSettings(value, complete = false) {
    if (!value.name || !value.pageId || !value.postInput || !value.keyword || !value.publicReply) return '請填寫任務名稱、粉專、貼文、關鍵字與公開回覆。';
    if (!validPost(value.postInput)) return '請輸入 Facebook 的 HTTPS 貼文網址，或正確的貼文 ID。';
    if (value.mode === 'serial' && value.message && !value.message.includes('{序號}')) return '序號訊息需包含 {序號}，以放入每位留言者的序號。';
    if (value.mode === 'serial' && new Set(value.serials).size !== value.serials.length) return '序號清單有重複，請每行填入不同的序號。';
    if (value.mode === 'serial' && (value.serials.length > 5000 || value.serials.some(serial => serial.length > 200))) return '序號最多 5,000 組，每組最多 200 字。';
    if (value.mode === 'serial' && value.serials.some(serial => value.message.replaceAll('{序號}',serial).length > 2000)) return '代入序號後的訊息超過 2,000 字，請縮短訊息或序號。';
    if (complete && value.mode === 'text' && !value.message?.trim()) return '請先填寫並儲存私訊文字，再啟動任務。';
    if (complete && value.mode === 'image' && !value.image?.dataUrl) return '請先選擇並儲存私訊圖片，再啟動任務。';
    if (complete && value.mode === 'serial' && (!value.message?.includes('{序號}') || !value.serials?.length)) return '請先填寫序號清單與包含 {序號} 的訊息，再啟動任務。';
    return '';
  }
  $('create-form').addEventListener('submit',async event => {
    event.preventDefault();
    fieldError('create-error');
    if (!mutable() || !$('create-form').reportValidity()) return;
    const postInput = $('create-post').value.trim();
    if (!$('create-name').value.trim()) return fieldError('create-error','請填寫任務名稱。');
    if (!validPost(postInput)) return fieldError('create-error','請輸入 Facebook 的 HTTPS 貼文網址，或正確的貼文 ID。');
    const known = new Set(state.tasks.map(item => item.id));
    if (formDirty && selectedId) drafts.set(selectedId,snapshotForm());
    const result = await mutate('create',{name:$('create-name').value.trim(),pageId:$('create-page').value,postInput,
      mode:'text',message:'',image:null,serials:[],keyword:'有興趣',publicReply:'已私',includeExisting:false},
      '草稿已建立，設定私訊內容後即可啟動。',{errorId:'create-error'});
    if (!result) return;
    const created = result.tasks.find(item => !known.has(item.id));
    if (created) {
      selectedId = created.id;
      formDirty = false;
      formStamp = '';
      selectedView = 'settings';
      resultsPage = 0;
    }
    $('create-name').value = '';
    $('create-post').value = '';
    render();
    $('edit-message').focus();
  });
  $('settings-form').addEventListener('submit',async event => {
    event.preventDefault();
    fieldError('settings-error');
    if (!mutable() || !editable() || !$('settings-form').reportValidity()) return;
    const value = buildSettings();
    const error = validateSettings(value);
    if (error) return fieldError('settings-error',error);
    await mutate('update',value,'設定已儲存。',{saved:true,errorId:'settings-error'});
  });
  $('settings-fields').addEventListener('input',event => { if (event.target !== $('edit-image')) dirty(); });
  $('settings-fields').addEventListener('change',event => { if (event.target !== $('edit-image')) dirty(); });
  $('edit-image').addEventListener('change',async () => {
    const file = $('edit-image').files?.[0];
    if (!file) return;
    fieldError('settings-error');
    if (!['image/jpeg','image/png','image/webp'].includes(file.type) || !file.size || file.size > maxImageBytes) {
      $('edit-image').value = '';
      return fieldError('settings-error','請選擇 2 MB 以內的 JPG、PNG 或 WebP 圖片。');
    }
    const generation = ++imageGeneration;
    const targetId = selectedId;
    imageLoading = true;
    renderControls();
    try {
      const bytes = new Uint8Array(await file.slice(0,12).arrayBuffer());
      const signature = file.type === 'image/jpeg' ? bytes[0] === 255 && bytes[1] === 216 && bytes[2] === 255
        : file.type === 'image/png' ? [137,80,78,71,13,10,26,10].every((v,i) => bytes[i] === v)
        : String.fromCharCode(...bytes.slice(0,4)) === 'RIFF' && String.fromCharCode(...bytes.slice(8,12)) === 'WEBP';
      if (!signature) throw new Error('圖片格式與檔案內容不符，請重新選擇圖片。');
      const dataUrl = await new Promise((resolve,reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result);
        reader.onerror = () => reject(new Error('無法讀取圖片，請重新選擇。'));
        reader.readAsDataURL(file);
      });
      const preview = new Image();
      preview.src = dataUrl;
      await preview.decode();
      if (generation !== imageGeneration || targetId !== selectedId) return;
      image = {dataUrl,name:file.name,mime:file.type};
      dirty();
    } catch (error) {
      fieldError('settings-error',error.message || '圖片無法開啟，請重新選擇。');
      $('edit-image').value = '';
    } finally {
      imageLoading = false;
      renderControls();
    }
  });
  $('clear-image').addEventListener('click',() => { imageGeneration++; image = null; $('edit-image').value = ''; dirty(); });
  $('task-start').addEventListener('click',async () => {
    const item = task();
    if (!item || !mutable() || formDirty) return;
    const error = validateSettings(item,true);
    if (error) {
      selectedView = 'settings';
      renderViews();
      return fieldError('settings-error',error);
    }
    const result = await mutate('start',{id:item.id,includeExisting:!!item.includeExisting},'任務已啟動，私訊成功後才會公開回覆。');
    if (result) { selectedView = 'results'; renderViews(); }
  });
  $('task-pause').addEventListener('click',() => { const item = task(); if (item) void mutate('pause',{id:item.id},'任務已暫停。已送出的項目仍會保留紀錄。'); });
  $('task-check').addEventListener('click',() => { const item = task(); if (item) void mutate('check',{id:item.id},'已安排立即檢查，處理紀錄會自動更新。'); });
  $('authorize').addEventListener('click',async () => {
    if (busy || !state.auth.configured) return;
    busy = true;
    notice();
    renderControls();
    try {
      await request('/meta-login/begin');
      notice('請在 Facebook 視窗完成授權，再回到這裡。');
    } catch (error) { notice(error.message || '無法開啟 Facebook 授權，請稍後再試。',true); }
    finally { busy = false; render(); void refreshState(); }
  });
  for (const view of ['settings','results']) {
    $(view + '-tab').addEventListener('click',() => { selectedView = view; renderViews(); });
    $(view + '-tab').addEventListener('keydown',event => {
      if (!['ArrowLeft','ArrowRight','Home','End'].includes(event.key)) return;
      event.preventDefault();
      selectedView = event.key === 'Home' ? 'settings' : event.key === 'End' ? 'results' : view === 'settings' ? 'results' : 'settings';
      renderViews();
      $(selectedView + '-tab').focus();
    });
  }
  $('result-filter').addEventListener('change',() => { resultsPage = 0; if (task()) { renderResults(task()); renderControls(); } });
  $('result-prev').addEventListener('click',() => { resultsPage--; renderResults(task()); renderControls(); });
  $('result-next').addEventListener('click',() => { resultsPage++; renderResults(task()); renderControls(); });

  function receiver(action) {
    const next = receiverQueue.then(() => request('/chrome/' + action,{}));
    receiverQueue = next.catch(() => {});
    return next;
  }
  function namesStatus(value, error = false) {
    text($('enrich-status'),value);
    $('enrich-status').hidden = !value;
    $('enrich-status').classList.toggle('error',error);
  }
  function stopNames(message = '') {
    if (!namesSession) return;
    namesSession = null;
    namesGeneration++;
    clearTimeout(namesTimer);
    namesStatus(message);
    void receiver('close').catch(() => {});
    renderControls();
  }
  async function beginNames() {
    const item = task();
    if (!mutable() || !item?.postId || namesSession || !activeView) return;
    const session = {id:item.id,postId:item.postId,deadline:Date.now() + 145000};
    namesSession = session;
    const generation = ++namesGeneration;
    namesStatus('請在 Chrome 開啟這篇 Facebook 貼文，點「留言抽獎」擴充功能。只補上可核對的姓名，不會另行發送訊息。');
    renderControls();
    const poll = async action => {
      if (namesSession !== session || generation !== namesGeneration) return;
      try {
        const result = await receiver(action);
        if (namesSession !== session || generation !== namesGeneration) return;
        if (Date.now() > session.deadline) throw new Error('接收已逾時。可再次按「用 Chrome 補上姓名」。');
        if (result.state === 'ready') {
          const payload = result.payload;
          if (payload?.schema !== 'camp168-facebook-v1' || !safeFacebook(payload.postUrl) || !Array.isArray(payload.comments) || payload.comments.length > 20000)
            throw new Error('收到的資料無法核對，請在 Chrome 開啟同一篇 Facebook 貼文後再試。');
          const incoming = payload.comments.filter(row => typeof row?.id === 'string' && /^\d{1,40}(?:_\d{1,40})?$/.test(row.id) &&
            typeof row.name === 'string' && row.name.trim() && row.name.length <= 200)
            .map(row => ({commentId:row.id,name:row.name.trim()}));
          if (!incoming.length) throw new Error('沒有收到可補上的姓名。');
          const before = rows(task()).filter(row => String(row.name || '').trim()).length;
          namesSession = null;
          clearTimeout(namesTimer);
          void receiver('close').catch(() => {});
          const updated = await mutate('enrich',{id:session.id,postId:session.postId,postUrl:payload.postUrl,rows:incoming},'');
          if (updated) {
            const after = (updated.tasks.find(item => item.id === session.id)?.comments || []).filter(row => String(row.name || '').trim()).length;
            namesStatus(after > before ? '已補上 ' + (after - before) + ' 則留言的姓名。' : '沒有新增可核對的姓名，已保留原紀錄。');
          }
          renderControls();
          return;
        }
        if (result.state !== 'waiting') throw new Error('接收已結束，可再次按「用 Chrome 補上姓名」。');
        namesTimer = setTimeout(() => void poll('poll'),1000);
      } catch (error) {
        if (namesSession === session) {
          stopNames();
          namesStatus(error.message || '無法補上姓名，任務仍會照常處理。',true);
        }
      }
    };
    void poll('start');
  }
  $('enrich-names').addEventListener('click',() => void beginNames());
  $('cancel-enrich').addEventListener('click',() => stopNames('已取消補上姓名，任務仍會照常處理。'));
  window.addEventListener('message',event => {
    if (event.source !== window.parent || event.origin !== studioOrigin) return;
    if (event.data?.type === 'camp168:private-tab' && typeof event.data.active === 'boolean') {
      activeView = event.data.active;
      if (activeView) void refreshState();
      else if (namesSession) stopNames();
    }
    if (event.data?.type === 'camp168:prepare-update' && typeof event.data.nonce === 'string' &&
        /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(event.data.nonce))
      window.parent.postMessage({type:'camp168:update-ready',nonce:event.data.nonce},studioOrigin);
  });
  document.addEventListener('visibilitychange',() => { if (!document.hidden && activeView) void refreshState(); });
  window.addEventListener('pagehide',() => {
    if (namesSession) void fetch('/chrome/close',{method:'POST',keepalive:true,headers:{'Content-Type':'application/json','X-Draw-Meta':'1'},body:'{}'}).catch(() => {});
  });
  setInterval(() => { if (activeView && !document.hidden) void refreshState(); },3000);
  render();
  void refreshState();
})();
