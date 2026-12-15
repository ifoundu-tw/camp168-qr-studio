import {randomUUID} from 'node:crypto';
import {createPrivateGraph, PrivateGraphError} from './private-graph.mjs';
import {createPrivateTaskStore} from './private-store.mjs';

const MAX_TASKS = 20, MAX_COMMENTS = 5000;
const graphId = /^\d+(?:_\d+){0,2}$/;
const numeric = /^\d+$/;
const fields = ['name','pageId','postInput','mode','message','image','serials','publicReply','includeExisting','keyword'];
const clone = value => structuredClone(value);
const hosts = new Set(['facebook.com','www.facebook.com','m.facebook.com','web.facebook.com']);
const defaults = {name:'臉書已私',pageId:'',postInput:'',mode:'text',message:'',image:null,serials:[],publicReply:'已私',includeExisting:false,keyword:''};

function fail(message) { throw new Error(message); }
function safeError(error, fallback = '操作未完成，請稍後重試。') {
  return error instanceof PrivateGraphError ? error.message : fallback;
}
function postUrlKey(value) {
  try {
    const url = new URL(value);
    if (url.protocol !== 'https:' || !hosts.has(url.hostname) || url.username || url.password || url.port ||
        [...url.searchParams.keys()].some(key => /^(?:access_token|appsecret_proof|code)$/i.test(key))) return '';
    const parts = url.pathname.split('/').filter(Boolean);
    if (['permalink.php','story.php','photo.php','photo','watch'].includes(parts[0])) {
      const key = url.searchParams.get('story_fbid') ?? url.searchParams.get('fbid') ?? url.searchParams.get('v');
      return /^[A-Za-z0-9_-]{1,160}$/.test(key ?? '') ? key : '';
    }
    if (parts[1] === 'posts' && parts.length === 4 && numeric.test(parts[3])) return parts[3];
    const [kind,key] = parts.slice(-2);
    return ['posts','reel','videos','photos'].includes(kind) && /^[A-Za-z0-9_-]{1,160}$/.test(key ?? '') ? key : '';
  } catch { return ''; }
}
function config(input, previous = defaults) {
  const result = Object.fromEntries(fields.map(key => [key, Object.hasOwn(input,key) ? clone(input[key]) : clone(previous[key])]));
  for (const [key,max] of [['name',100],['pageId',80],['postInput',2048],['message',2000],['publicReply',1000],['keyword',500]]) {
    if (typeof result[key] !== 'string' || result[key].length > max) fail('任務設定的文字長度或格式無效。');
    result[key] = result[key].trim();
  }
  if (!numeric.test(result.pageId)) fail('請選擇 Facebook 粉專。');
  if (!result.postInput || (!/^\d+(?:_\d+)?$/.test(result.postInput) && !postUrlKey(result.postInput) &&
      !/^https:\/\/(?:www\.|m\.|web\.)?facebook\.com\/share\/(?:[prv]\/)?[A-Za-z0-9_-]+\/?(?:\?[^#]*)?$/.test(result.postInput) &&
      !/^https:\/\/fb\.watch\/[A-Za-z0-9_-]+\/?(?:\?[^#]*)?$/.test(result.postInput))) fail('請輸入有效的 Facebook 貼文 ID 或網址。');
  if (!['text','image','serial'].includes(result.mode) || typeof result.includeExisting !== 'boolean') fail('私訊模式或啟動設定無效。');
  if (!Array.isArray(result.serials) || result.serials.length > MAX_COMMENTS || result.serials.some(value => typeof value !== 'string' || !value.trim() || value.length > 200)) fail('序號清單格式無效，每組序號限 200 字。');
  result.serials = result.serials.map(value => value.trim());
  if (new Set(result.serials).size !== result.serials.length) fail('序號清單不可包含重複序號。');
  if (result.image !== null) {
    if (!result.image || typeof result.image !== 'object' || typeof result.image.dataUrl !== 'string' ||
        !/^data:image\/(?:png|jpeg|gif|webp);base64,[A-Za-z0-9+/]+={0,2}$/.test(result.image.dataUrl)) fail('請選擇有效的圖片。');
    const size = Buffer.from(result.image.dataUrl.split(',')[1], 'base64').length;
    if (!size || size > 2 * 1024 * 1024) fail('圖片須小於 2 MiB。');
    result.image = {dataUrl:result.image.dataUrl, name:typeof result.image.name === 'string' ? result.image.name.slice(0,200) : '圖片',
      mime:result.image.dataUrl.slice(5,result.image.dataUrl.indexOf(';'))};
  }
  return result;
}
function validateContent(task) {
  if (!task.publicReply) fail('請填寫私訊成功後的公開回覆。');
  if (task.mode === 'image' && !task.image) fail('請先選擇私訊圖片。');
  if (task.mode !== 'image' && !task.message) fail('請先填寫私訊內容。');
  if (task.mode === 'serial' && (!task.message.includes('{序號}') || !task.serials.length)) fail('序號模式須有序號清單，且內容須包含 {序號}。');
  if (task.mode === 'serial' && task.serials.some(serial => task.message.replaceAll('{序號}',serial).length > 2000)) fail('代入序號後的私訊不得超過 2,000 字。');
}
function rowFrom(input, pageId) {
  if (!input || !graphId.test(input.id ?? '')) fail('留言名單含有無效 ID，未處理不完整名單。');
  return {id:input.id, name:typeof input.name === 'string' ? input.name.slice(0,200) : '',
    authorId:typeof input.authorId === 'string' ? input.authorId.slice(0,80) : '',
    text:typeof input.text === 'string' ? input.text.slice(0,4000) : '',
    createdTime:typeof input.createdTime === 'string' ? input.createdTime.slice(0,80) : '',
    permalink:typeof input.permalink === 'string' && postUrlKey(input.permalink) ? input.permalink.slice(0,2048) : '',
    byPage:input.byPage === true || input.authorId === pageId,
    ...(typeof input.canReplyPrivately === 'boolean' ? {canReplyPrivately:input.canReplyPrivately} : {}),
    ...(typeof input.canComment === 'boolean' ? {canComment:input.canComment} : {}),
    privateStatus:'pending',publicStatus:'none',serial:'',error:'',retryable:false};
}

export function createPrivateTasks({login, store = createPrivateTaskStore(), graph = createPrivateGraph(), now = () => Date.now(), intervalMs = 60000} = {}) {
  if (!login) throw new Error('缺少粉專登入服務。');
  intervalMs = Math.max(1000,Number(intervalMs) || 60000);
  let data = {version:1,tasks:[],ledger:{}}, initialized = false, owner = false, closed = false;
  let timer, chain = Promise.resolve(), engineError = '', fatal = false, pollPending = false;
  const scheduledScans = new Set();
  const instant = () => new Date(now()).toISOString();
  function queued(work) {
    const result = chain.then(() => { if (closed) fail('臉書已私服務已關閉。'); return work(); });
    chain = result.catch(() => {});
    return result;
  }
  function ledgerKey(task,row) { return [task.pageId,task.postId,row.id].join(':'); }
  function taskById(id) {
    const task = data.tasks.find(item => item.id === id);
    if (!task) fail('找不到這個任務。');
    return task;
  }
  async function persist() {
    if (!owner || fatal) fail('目前無法寫入安全儲存，請重新開啟程式。');
    try { await store.save(clone(data)); }
    catch {
      fatal = true; engineError = '安全儲存失敗，已停止傳送。請確認磁碟空間後重新開啟程式。';
      fail(engineError);
    }
  }
  async function acquire() {
    if (initialized) return owner && !fatal;
    try { await store.acquire?.(); owner = true; }
    catch (error) {
      engineError = error.code === 'PRIVATE_STORE_LOCKED' ? '另一個程式正在執行臉書已私，這個視窗暫時只能檢視。' : '無法開啟臉書已私的安全儲存。';
      return false;
    }
    try {
      const saved = await store.load();
      if (saved !== null && saved !== undefined) {
        if (saved.version !== 1 || !Array.isArray(saved.tasks) || saved.tasks.length > MAX_TASKS || !saved.ledger ||
            typeof saved.ledger !== 'object' || Array.isArray(saved.ledger)) fail('安全儲存格式無效。');
        for (const task of saved.tasks) {
          if (!task || typeof task.id !== 'string' || !['draft','active','paused','blocked'].includes(task.status) ||
              !Array.isArray(task.comments) || task.comments.length > MAX_COMMENTS) fail('安全儲存格式無效。');
          config(task);
          if (new Set(task.comments.map(row => row.id)).size !== task.comments.length || task.comments.some(row => !graphId.test(row.id ?? ''))) fail('安全儲存格式無效。');
        }
        if (new Set(saved.tasks.map(task => task.id)).size !== saved.tasks.length) fail('安全儲存格式無效。');
        data = saved;
      }
      initialized = true; engineError = '';
      let changed = false;
      for (const task of data.tasks) for (const row of task.comments) {
        for (const key of ['privateStatus','publicStatus']) if (row[key] === 'sending') {
          row[key] = 'uncertain'; row.error = '程式中斷時正在傳送，請到 Facebook 人工確認。'; row.retryable = false; changed = true;
        }
      }
      for (const record of Object.values(data.ledger)) {
        for (const key of ['privateStatus','publicStatus']) if (record[key] === 'sending') { record[key] = 'uncertain'; changed = true; }
      }
      if (changed) await persist();
      return true;
    } catch {
      fatal = true; initialized = true; engineError = '安全儲存無法讀取，已停止傳送。請保留原檔並重新開啟程式。';
      return false;
    }
  }
  async function credential(pageId, bind = false) {
    if (bind) {
      const current = await login.getAsset?.('fb',pageId);
      if (current?.token) await login.savePrivateCredential(pageId, current);
    }
    const saved = await login.getPrivateAsset(pageId);
    if (!saved?.token) throw new PrivateGraphError('找不到這個粉專的已儲存權杖，請重新授權後啟動。', {auth:true});
    return saved;
  }
  function counts(task) {
    const rows = task.comments;
    return {total:rows.length,pending:rows.filter(row => row.privateStatus === 'pending' || (row.privateStatus === 'sent' && row.publicStatus === 'pending')).length,
      sent:rows.filter(row => row.privateStatus === 'sent').length,publicSent:rows.filter(row => row.publicStatus === 'sent').length,
      failed:rows.filter(row => row.privateStatus === 'failed' || row.publicStatus === 'failed').length,
      uncertain:rows.filter(row => row.privateStatus === 'uncertain' || row.publicStatus === 'uncertain').length,
      ignored:rows.filter(row => row.privateStatus === 'ignored').length,
      serialUsed:rows.filter(row => row.serial).length,serialTotal:task.serials.length};
  }
  async function state() {
    let auth;
    try { auth = await login.state(); } catch { auth = {}; }
    const assets = new Map();
    for (const asset of [...(Array.isArray(auth.assets) ? auth.assets : []),...(Array.isArray(auth.savedAssets) ? auth.savedAssets : [])]) {
      if ((asset.platform === 'fb' || !asset.platform) && numeric.test(asset.id ?? '')) assets.set(asset.id,{platform:'fb',id:asset.id,name:typeof asset.name === 'string' ? asset.name.slice(0,200) : asset.id});
    }
    return {tasks:data.tasks.map(task => ({...clone(task), counts:counts(task), comments:clone(task.comments).reverse(),
      nextCheckAt:task.status === 'active' ? new Date((Date.parse(task.lastCheckedAt) || Date.parse(task.updatedAt)) + intervalMs).toISOString() : ''})),
      assets:[...assets.values()], auth:{configured:Boolean(auth.configured),status:typeof auth.status === 'string' ? auth.status : '',message:typeof auth.message === 'string' ? auth.message.slice(0,500) : ''},
      readOnly:!owner || fatal,lastError:engineError,intervalMs};
  }
  function eligible(task,row,baseline) {
    if (baseline && !task.includeExisting) return 'baseline';
    if (row.byPage) return 'page';
    if ((row.privateStatus !== 'sent' && row.canReplyPrivately === false) || row.canComment === false) return 'unavailable';
    if (row.text.trim() === task.publicReply.trim() || data.tasks.some(other => other.comments.some(known => known.publicCommentId === row.id))) return 'own_reply';
    if (task.keyword && !row.text.includes(task.keyword)) return 'keyword';
    if (!row.createdTime || !Number.isFinite(Date.parse(row.createdTime))) return 'unknown_time';
    if (Date.parse(row.createdTime) < Date.parse(instant()) - 7 * 86400000 || Date.parse(row.createdTime) > Date.parse(instant()) + 300000) return 'expired';
    return '';
  }
  function ingest(task, inputs, baseline = false) {
    if (!Array.isArray(inputs) || inputs.length > MAX_COMMENTS) fail('留言超過每個任務 5,000 筆上限，未處理不完整名單。');
    const observations = new Map();
    for (const input of inputs) {
      const row = rowFrom(input,task.pageId), previous = observations.get(row.id);
      if (previous && (previous.text !== row.text || (previous.authorId && row.authorId && previous.authorId !== row.authorId))) fail('留言名單有衝突，未處理不完整名單。');
      observations.set(row.id,row);
    }
    const known = new Map(task.comments.map(row => [row.id,row]));
    if (new Set([...known.keys(),...observations.keys()]).size > MAX_COMMENTS) fail('任務已達 5,000 筆留言上限，已停止新增留言。');
    for (const row of observations.values()) {
      const old = known.get(row.id);
      if (old) {
        if (!old.name && row.name && (!old.authorId || !row.authorId || old.authorId === row.authorId)) old.name = row.name;
        if (row.byPage) old.byPage = true;
        for (const key of ['canReplyPrivately','canComment']) if (typeof row[key] === 'boolean') old[key] = row[key];
        continue;
      }
      const reason = eligible(task,row,baseline), ledger = data.ledger[ledgerKey(task,row)];
      if (reason || ledger) {
        row.privateStatus = 'ignored'; row.skipReason = reason || 'duplicate';
      }
      task.comments.push(row);
    }
  }
  function synchronize(task,row) {
    data.ledger[ledgerKey(task,row)] = {taskId:task.id,privateStatus:row.privateStatus,publicStatus:row.publicStatus,
      ...(row.serial ? {serial:row.serial} : {}),updatedAt:instant()};
  }
  async function outcome(task,row,key,call) {
    row[key] = 'sending'; row.error = ''; row.retryable = false; synchronize(task,row);
    await persist(); // All side effects are preceded by a durable intent.
    let result;
    try { result = await call(); }
    catch (error) {
      row[key] = error.outcome === 'failed' ? 'failed' : 'uncertain';
      row.error = safeError(error,'傳送結果尚未確認，請到 Facebook 人工確認。');
      row.retryable = row[key] === 'failed';
      if (error.auth || error.limited || error.routing) { task.status = 'blocked'; task.lastError = row.error; }
      synchronize(task,row); await persist(); return false;
    }
    row[key] = 'sent'; row[key === 'privateStatus' ? 'privateMessageId' : 'publicCommentId'] = typeof result?.id === 'string' ? result.id : '';
    if (key === 'privateStatus') row.publicStatus = 'pending';
    row.retryable = false;
    synchronize(task,row);
    try { await persist(); }
    catch (error) {
      // The disk still contains "sending". Never attempt a second action after this save fails.
      row[key] = 'uncertain'; row.error = 'Meta 可能已送出，但無法儲存確認結果；請人工確認。'; throw error;
    }
    return true;
  }
  function allocate(task,row) {
    if (task.mode === 'serial' && !row.serial) {
      const used = new Set(Object.entries(data.ledger).filter(([key]) => key.startsWith(task.pageId + ':' + task.postId + ':')).map(([,entry]) => entry.serial).filter(Boolean));
      row.serial = task.serials.find(serial => !used.has(serial)) ?? '';
      if (!row.serial) { task.status = 'blocked'; task.lastError = '可用序號已用完，請補充序號後重新啟動。'; return false; }
    }
    row.sendText = task.mode === 'serial' ? task.message.replaceAll('{序號}',row.serial) : task.message;
    row.attachmentId = task.mode === 'image' ? task.attachmentId : '';
    row.publicText = task.publicReply;
    return true;
  }
  async function processRow(task,row,asset,{retry = false} = {}) {
    const needsPrivate = row.privateStatus === 'pending' || (retry && row.privateStatus === 'failed');
    const needsPublic = row.privateStatus === 'sent' && (row.publicStatus === 'pending' || (retry && row.publicStatus === 'failed'));
    if (!needsPrivate && !needsPublic) return;
    const reason = eligible(task,row,false);
    if (reason) {
      if (needsPrivate) row.privateStatus = 'ignored';
      else row.publicStatus = 'none';
      row.skipReason = reason; row.retryable = false;
      if (data.ledger[ledgerKey(task,row)]) synchronize(task,row);
      await persist(); return;
    }
    if (row.privateStatus === 'pending' || (retry && row.privateStatus === 'failed')) {
      const record = data.ledger[ledgerKey(task,row)];
      if (record && record.taskId !== task.id) { row.privateStatus = 'ignored'; row.skipReason = 'duplicate'; await persist(); return; }
      if (!allocate(task,row)) { await persist(); return; }
      synchronize(task,row); await persist(); // Serial reservations survive an expired/cleared credential too.
      if (!await outcome(task,row,'privateStatus',async () => graph.sendPrivate({pageId:task.pageId,postId:task.postId,commentId:row.id,
        text:row.sendText,attachmentId:row.attachmentId,credential:await credential(task.pageId)}))) return;
    }
    if (row.privateStatus === 'sent' && (row.publicStatus === 'pending' || (retry && row.publicStatus === 'failed'))) {
      const lateReason = eligible(task,row,false);
      if (lateReason) { row.publicStatus = 'none'; row.skipReason = lateReason; row.retryable = false; synchronize(task,row); await persist(); return; }
      await outcome(task,row,'publicStatus',async () => graph.sendPublic({pageId:task.pageId,postId:task.postId,commentId:row.id,
        text:row.publicText || task.publicReply,credential:await credential(task.pageId)}));
    }
  }
  async function scan(task) {
    if (task.status !== 'active') return;
    try {
      const asset = await credential(task.pageId);
      const comments = await graph.listComments({pageId:task.pageId,postId:task.postId,credential:asset,signal:AbortSignal.timeout(100000)});
      ingest(task,comments);
      task.lastCheckedAt = instant(); task.lastError = ''; task.updatedAt = instant();
      await persist();
      let handled = 0;
      for (const row of task.comments) {
        if (task.status !== 'active' || fatal) break;
        if (!(row.privateStatus === 'pending' || (row.privateStatus === 'sent' && row.publicStatus === 'pending'))) continue;
        if (handled++ >= 10) break;
        await processRow(task,row,asset);
      }
    } catch (error) {
      task.lastError = fatal ? engineError : safeError(error,error.message?.startsWith('任務已達') || error.message?.includes('不完整名單') ? error.message : '留言檢查未完成，請稍後重試。');
      if (error.auth || error.limited || error.routing || task.lastError.includes('5,000')) task.status = 'blocked';
      if (!fatal) await persist();
    }
  }
  async function poll() {
    if (!await acquire()) return;
    for (const task of data.tasks) if (task.status === 'active' && (!task.lastCheckedAt || Date.parse(instant()) - Date.parse(task.lastCheckedAt) >= intervalMs)) await scan(task);
  }
  function scheduleScan(task) {
    if (closed || scheduledScans.has(task.id)) return;
    scheduledScans.add(task.id);
    setTimeout(() => {
      if (closed) { scheduledScans.delete(task.id); return; }
      queued(async () => { if (task.status === 'active') await scan(task); })
        .catch(() => { engineError ||= '背景檢查未完成，請重新開啟程式。'; })
        .finally(() => { scheduledScans.delete(task.id); });
    },0);
  }
  async function dispatch(action, body = {}) {
    // Status reads and pause requests remain responsive while a Graph call is in flight.
    if (initialized && ['list','state'].includes(action)) return state();
    if (initialized && owner && !fatal && action === 'pause') {
      const task = taskById(body?.id);
      task.status = 'paused'; task.updatedAt = instant();
      // Store writes serialize internally. Pausing must not wait for an in-flight Graph request.
      await persist(); return state();
    }
    if (initialized && owner && !fatal && action === 'check') {
      const task = taskById(body?.id);
      if (task.status !== 'active') fail('請先啟動任務。');
      scheduleScan(task); return state();
    }
    return queued(async () => {
      const writable = await acquire();
      if (['list','state'].includes(action)) return state();
      if (!writable) fail(engineError || '臉書已私目前無法寫入。');
      if (!body || typeof body !== 'object' || Array.isArray(body)) fail('操作內容無效。');
      if (action === 'create') {
        if (data.tasks.length >= MAX_TASKS) fail('最多可建立 20 個任務。');
        const item = config(body);
        const task = {...item,id:randomUUID(),status:'draft',postId:'',postTitle:'',postUrl:'',comments:[],
          createdAt:instant(),updatedAt:instant(),lastCheckedAt:'',lastError:'',baselineDone:false,attachmentId:''};
        data.tasks.push(task); await persist();
      } else {
        const task = taskById(body.id);
        if (action === 'update') {
          if (task.status === 'active') fail('請先暫停任務再修改。');
          const item = config(body,task);
          if (task.baselineDone && (item.pageId !== task.pageId || item.postInput !== task.postInput)) fail('已啟動的任務不能更換粉專或貼文，請建立新任務。');
          if (item.image?.dataUrl !== task.image?.dataUrl) task.attachmentId = '';
          Object.assign(task,item,{updatedAt:instant()}); await persist();
        } else if (action === 'pause') {
          task.status = 'paused'; task.updatedAt = instant(); await persist();
        } else if (action === 'start') {
          validateContent(task);
          if (task.status === 'active') return state();
          if (body.includeExisting !== undefined && typeof body.includeExisting !== 'boolean') fail('啟動設定無效。');
          const asset = await credential(task.pageId,true);
          const signal = AbortSignal.timeout(100000);
          const post = await graph.resolvePost({pageId:task.pageId,input:task.postInput,credential:asset,signal});
          if (!post || !graphId.test(post.id ?? '')) fail('Meta 未確認貼文，未啟動任務。');
          if (task.postId && task.postId !== post.id) fail('貼文解析結果已變更，請建立新任務。');
          if (data.tasks.some(other => other.id !== task.id && other.pageId === task.pageId && other.postId === post.id && other.status === 'active')) fail('同一粉專貼文已有執行中的任務，請先暫停該任務。');
          const comments = await graph.listComments({pageId:task.pageId,postId:post.id,credential:asset,signal});
          // Attachment upload cannot send a customer message and may safely be repeated before activation.
          const attachmentId = task.mode === 'image' && !task.attachmentId ?
            (await graph.uploadImage({pageId:task.pageId,image:task.image,credential:asset,signal})).attachmentId : task.attachmentId;
          task.postId = post.id; task.postTitle = post.title || ''; task.postUrl = post.url || ''; task.attachmentId = attachmentId;
          if (!task.baselineDone && body.includeExisting !== undefined) task.includeExisting = body.includeExisting;
          ingest(task,comments,!task.baselineDone);
          task.baselineDone = true; task.status = 'active'; task.lastError = ''; task.lastCheckedAt = instant(); task.updatedAt = instant();
          await persist();
          // Activation returns after its durable baseline. Sending is a serialized background job.
          scheduleScan(task);
        } else if (action === 'check') {
          if (task.status !== 'active') fail('請先啟動任務。');
          scheduleScan(task);
        } else if (action === 'retry') {
          const row = task.comments.find(item => item.id === body.commentId);
          if (!row) fail('找不到這筆留言。');
          if ([row.privateStatus,row.publicStatus].includes('uncertain') || [row.privateStatus,row.publicStatus].includes('sending')) fail('傳送結果尚未確認，不能自動重送；請到 Facebook 人工確認。');
          if (!row.retryable || !(row.privateStatus === 'failed' || (row.privateStatus === 'sent' && row.publicStatus === 'failed'))) fail('只有 Meta 已明確拒絕的失敗項目可以重試。');
          if (row.privateStatus === 'failed') validateContent(task);
          const asset = await credential(task.pageId);
          if (task.mode === 'image' && row.privateStatus === 'failed' && !task.attachmentId) task.attachmentId = (await graph.uploadImage({pageId:task.pageId,image:task.image,credential:asset})).attachmentId;
          await processRow(task,row,asset,{retry:true});
        } else if (action === 'enrich') {
          if (!task.postId || body.postId !== task.postId || !Array.isArray(body.rows) || body.rows.length > MAX_COMMENTS) fail('姓名資料與任務貼文不符。');
          const key = postUrlKey(body.postUrl);
          const verifiedUrl = key && [postUrlKey(task.postUrl),postUrlKey(task.postInput)].filter(Boolean).includes(key);
          if (body.postUrl && !verifiedUrl) fail('姓名資料的貼文網址與任務不符。');
          const incoming = new Map();
          for (const item of body.rows) {
            if (!item || typeof item.commentId !== 'string' || !graphId.test(item.commentId) || typeof item.name !== 'string' || !item.name.trim() || item.name.length > 200) continue;
            let matches = task.comments.filter(row => row.id === item.commentId);
            if (!matches.length && numeric.test(item.commentId)) {
              if (!verifiedUrl) fail('補充姓名的數字留言 ID 需要已驗證的同篇貼文網址。');
              matches = task.comments.filter(row => row.id.split('_').at(-1) === item.commentId);
            }
            if (matches.length > 1) fail('姓名資料的留言 ID 有多個對應，未套用姓名。');
            if (!matches.length) continue;
            const id = matches[0].id, name = item.name.trim();
            if (incoming.has(id) && incoming.get(id) !== name) fail('同一留言包含衝突的姓名，未套用姓名。');
            incoming.set(id,name);
          }
          for (const [id,name] of incoming) {
            const row = task.comments.find(item => item.id === id);
            if (!row.name) row.name = name;
          }
          task.updatedAt = instant(); await persist();
        } else fail('無法辨識臉書已私操作。');
      }
      return state();
    });
  }
  return {dispatch,
    async init() {
      const result = await queued(async () => { await acquire(); return state(); });
      if (!timer && !closed) {
        timer = setInterval(() => {
          if (pollPending || closed) return;
          pollPending = true;
          queued(poll).catch(() => { engineError ||= '背景檢查未完成，請重新開啟程式。'; }).finally(() => { pollPending = false; });
        },intervalMs);
        timer.unref?.();
      }
      return result;
    },
    async close() {
      if (timer) clearInterval(timer);
      await chain; closed = true;
      if (owner) { owner = false; await store.release?.(); }
    },
    diagnostics() {
      const total = data.tasks.reduce((sum,task) => { const c = counts(task); for (const key of Object.keys(c)) sum[key] = (sum[key] || 0) + c[key]; return sum; },{});
      return {ready:initialized && owner && !fatal,readOnly:!owner || fatal,tasks:data.tasks.length,
        active:data.tasks.filter(task => task.status === 'active').length,
        draft:data.tasks.filter(task => task.status === 'draft').length,paused:data.tasks.filter(task => task.status === 'paused').length,
        blocked:data.tasks.filter(task => task.status === 'blocked').length,done:total.publicSent || 0,failed:total.failed || 0,uncertain:total.uncertain || 0,
        lastScanAt:data.tasks.map(task => task.lastCheckedAt).filter(Boolean).sort().at(-1) || ''};
    }
  };
}
