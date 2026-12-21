'use strict';

const $ = id => document.getElementById(id);
const labels = {fb: 'Facebook', ig: 'Instagram'};
const state = {fb: newActivity('comment'), ig: newActivity('account')};
const methods = {fb:'free', ig:'free'};
const tokens = new Map();
let authorizedAssets = [];
let loginStatus = 'idle';
let loginConfigured = false;
let loginBusy = false;
let authPoll;
let platform = 'fb';
let busy = false;
let receiving = false;
let pollTimer;
let receiverGeneration = 0;
let avatarTransfer = null;
let legacySetup = false;
let chromeCheck = 'checking';
let extensionFolderBusy = false;
const main = document.querySelector('main');
// Thumbnails are bound to this imported roster only. Never put them in a
// comment, CSV, persisted state, DOM data attribute or the diagnostics.
const portraitBooks = new WeakMap();
const portraitLabels = new WeakMap();

function portraitViewCounts() {
  const activity = active();
  if (!activity.source?.chrome) return '0,0,0';
  const participants = new Set(activity.comments.filter(row=>!row.byPage && row.account).map(row=>row.account)).size;
  const received = portraitBooks.get(activity.source)?.size || 0;
  const rendered = document.querySelectorAll('#rows canvas.portrait,#candidate-name canvas.portrait,#winner-list canvas.portrait,#award-page:not([hidden]) canvas.portrait').length;
  return [participants,received,rendered].join(',');
}

function newActivity(entryMode) {
  return {posts: [], comments: [], source: null, assetId:'', entryMode, commentMode:'any', phrase: '', mentionMinimum: '', like:false, share:false, quantity: '1', prizeName: '', drawMode:'single', groups:[
    {id:'group-1',name:'中壢',keyword:'中壢',quantity:'10',prizeName:''},
    {id:'group-2',name:'台中',keyword:'台中',quantity:'10',prizeName:''},
    {id:'group-3',name:'高雄',keyword:'高雄',quantity:'10',prizeName:''}
  ], draw: null, page: 0};
}

const active = () => state[platform];
const chromeMode = () => methods[platform] === 'free';
const isDrawBusy = () => busy || awardExportBusy;
const grouped = activity => activity.drawMode === 'groups';
// A verified Chrome roster, or a draw started in this view after verification,
// stays usable when the one-shot receiver closes. Merely having entries (e.g.
// a demo or a roster imported with an access token) is not verification.
const chromeLocked = () => chromeMode() && !active().source?.chrome && !active().draw?.fromChromeView &&
  chromeCheck !== 'connected' && chromeCheck !== 'legacy';

// Hidden/inert prevents focus and native input. Guard submitted forms and
// queued actions too, including keyboard activation during a disconnect.
function guardLockedControls(event) {
  if (awardExportBusy && event.target.closest?.('#award-cancel')) return;
  if ((!chromeLocked() && !awardExportBusy) || !event.target.closest?.('#import-heading,#key-panel,#draw-conditions,#draw-review,#award-page')) return;
  event.preventDefault();
  event.stopImmediatePropagation();
}
for (const type of ['click','submit','input','change','keydown']) {
  document.addEventListener(type,guardLockedControls,true);
}

function mentions(text, author) {
  const found = new Set();
  const pattern = /(?:^|[^\p{L}\p{N}_.@])@([a-z0-9_](?:[a-z0-9_.]{0,28}[a-z0-9_])?)(?![a-z0-9_@]|\.[a-z0-9_.@])/giu;
  for (const match of text.matchAll(pattern)) {
    const name = match[1].toLowerCase();
    if (name !== author.toLowerCase() && !name.includes('..')) found.add(name);
  }
  return found;
}

function tagTotal(row) {
  // Chrome has already combined profile identities and literal handles.
  // Reparsing the displayed @names here would merge namesakes.
  if (Number.isInteger(row.tagCount)) return row.tagCount;
  if (platform === 'ig') return mentions(row.text, row.name || '').size;
  const normalize = text => text.normalize('NFKC').trim().toLowerCase();
  const own = new Set([normalize(row.name || ''),normalize((row.account || '').replace(/^fb:/,''))]);
  const tags = new Set();
  const prose = normalize(row.text).replace(/(?:https?:\/\/|www\.|(?:m\.)?facebook\.com\/)\S+/gu,' ');
  for (const hit of prose.matchAll(/(?:^|[^\p{L}\p{N}_.@\/])@([\p{L}\p{N}_]+(?:\.[\p{L}\p{N}_]+)*)/gu)) {
    if (!own.has(hit[1])) tags.add(hit[1]);
  }
  return tags.size;
}

function minimumMentions(activity) {
  const value = activity.mentionMinimum.trim().normalize('NFKC');
  if (value === '') return 0;
  const count = Number(value);
  return /^\d+$/.test(value) && Number.isSafeInteger(count) && count >= 0 ? count : null;
}

function activeKeywords(activity) {
  return [...new Set([activity.phrase,activity.phrase2,activity.phrase3]
    .map(value=>typeof value==='string'?value.trim():'').filter(Boolean))];
}

function qualified(activity) {
  const minimum = minimumMentions(activity);
  // Keep the existing option value for compatibility with the draw controls.
  const requiresPhrase = activity.commentMode === 'exact';
  const keywords = activeKeywords(activity);
  const keywordMatch = activity.keywordMatch || 'any';
  if (minimum === null || (requiresPhrase && (!keywords.length || !['any','all'].includes(keywordMatch)))) return [];

  const byComment = activity.entryMode === 'comment';
  const seenAccounts = new Set();
  const entries = [];
  for (const [index, comment] of activity.comments.entries()) {
    if (comment.byPage) continue;
    if (!byComment && (!comment.account || seenAccounts.has(comment.account))) continue;
    if (requiresPhrase && !(keywordMatch === 'all'
      ? keywords.every(keyword=>comment.text.includes(keyword))
      : keywords.some(keyword=>comment.text.includes(keyword)))) continue;
    // A group and the common criteria must match the same comment. Apply
    // this before account dedup, so a later qualifying comment still counts.
    if (activity.groupKeyword && !comment.text.includes(activity.groupKeyword)) continue;
    const tagCount = tagTotal(comment);
    if (tagCount < minimum) continue;
    if (!byComment) seenAccounts.add(comment.account);
    entries.push({...comment, tagCount, importNumber:index + 1});
  }
  return entries;
}

// Match one account to one slot across all groups. An augmenting path may
// move an earlier assignment, avoiding a short group when a full draw exists.
// The deterministic preflight and random draw use the same feasibility rule.
function allocateGroupSlots(groups, pools, randomize = false, allowShort = false) {
  let slots = groups.flatMap((group,index)=>Array.from({length:group.quantity},()=>({group:index})));
  const candidates = randomize ? pools.map(rows=>shuffled(rows)) : pools;
  if (randomize) slots=shuffled(slots);
  const owners=new Map(), assigned=groups.map(()=>new Map());
  function fill(group,seenGroups,seenAccounts) {
    seenGroups.add(group);
    for (const row of candidates[group]) {
      if (seenAccounts.has(row.account)) continue;
      seenAccounts.add(row.account);
      const previous=owners.get(row.account);
      if (previous!==undefined) {
        if (seenGroups.has(previous) || !fill(previous,seenGroups,seenAccounts)) continue;
        assigned[previous].delete(row.account);
      }
      owners.set(row.account,group);
      assigned[group].set(row.account,row);
      return true;
    }
    return false;
  }
  for (const slot of slots) if (!fill(slot.group,new Set(),new Set()) && !allowShort) return null;
  return assigned.map(rows=>[...rows.values()]);
}

function groupPlan(activity) {
  const draft=activity.groups;
  const fail=error=>({error,groups:[],pools:[],entries:[],want:0});
  if (!Array.isArray(draft) || draft.length<1 || draft.length>10) return fail('請設定 1 到 10 組抽獎。');
  const groups=[], ids=new Set(), names=new Set();
  for (const [index,item] of draft.entries()) {
    const name=typeof item.name==='string'?item.name.trim():'';
    const keyword=typeof item.keyword==='string'?item.keyword.trim():'';
    const prizeName=typeof item.prizeName==='string'?item.prizeName.trim():'';
    const quantity=Number(item.quantity);
    if (typeof item.id!=='string' || !/^group-[1-9]\d{0,5}$/.test(item.id) || ids.has(item.id)) return fail('組別識別資料有誤，請重新設定分組。');
    if (!name || name.length>32) return fail('第 '+(index+1)+' 組請填入 1 到 32 字的組別名稱。');
    if (names.has(name)) return fail('組別名稱不可重複。');
    if (!keyword || keyword.length>160) return fail('「'+name+'」請填入 1 到 160 字的包含關鍵字。');
    if (!Number.isInteger(quantity) || quantity<1 || quantity>1000) return fail('「'+name+'」名額須為 1 到 1000 的整數。');
    if (prizeName.length>80) return fail('「'+name+'」獎項名稱最多 80 字。');
    ids.add(item.id);names.add(name);
    groups.push({id:item.id,name,keyword,quantity,prizeName});
  }
  const want=groups.reduce((sum,group)=>sum+group.quantity,0);
  if (want>1000) return fail('全部組別的總得獎名額最多 1000 位。');
  const pools=groups.map(group=>qualified({...activity,entryMode:'account',groupKeyword:group.keyword}));
  const union=new Map();
  for (const pool of pools) for (const row of pool) if (!union.has(row.account)) union.set(row.account,row);
  const plan={groups,pools,entries:[...union.values()],want,error:''};
  const short=groups.findIndex((group,index)=>pools[index].length<group.quantity);
  if (short>=0) plan.error='「'+groups[short].name+'」只有 '+pools[short].length+' 個符合條件的帳號，少於 '+groups[short].quantity+' 個名額。';
  else if (!allocateGroupSlots(groups,pools)) plan.error='跨組帳號重複後，無法填滿全部名額。請減少各組名額或調整條件。';
  return plan;
}

// Review uses the pools shuffled at draw time. No new random draw is made
// for replacement or undo. Confirmed accounts are locked to their group.
function refreshGroupReview(draw, restorePending) {
  const history=draw.history;
  const decided=new Map(history.map(action=>[action.row,action.status]));
  const winners=new Set(history.filter(action=>action.status==='pass').map(action=>action.row.account));
  const rejected=new Set(history.filter(action=>action.status==='fail').map(action=>action.row.account));
  for(const group of draw.groups) for(const row of group.rows) {
    row.status=decided.get(row) || (winners.has(row.account)?'other-group':rejected.has(row.account)?'ineligible':'reserve');
  }
  const remaining=draw.groups.map(group=>({...group,quantity:group.quantity-group.rows.filter(row=>row.status==='pass').length}));
  const pools=draw.groups.map(group=>group.rows.filter(row=>row.status==='reserve'));
  const assigned=restorePending ? draw.groups.map(group=>restorePending.filter(row=>row.groupId===group.id))
    : allocateGroupSlots(remaining,pools,false,true);
  for(const rows of assigned) for(const row of rows) row.status='pending';
  draw.shortages=remaining.map((group,index)=>({id:group.id,name:group.name,count:group.quantity-assigned[index].length})).filter(group=>group.count>0);
  const reviewed=history.map(action=>action.row), pending=assigned.flat();
  const shown=new Set([...reviewed,...pending]);
  draw.rows=[...reviewed,...pending,...draw.groups.flatMap(group=>group.rows).filter(row=>!shown.has(row))];
}

function renderGroups(activity,disabled,plan) {
  const holder=$('group-rows'), key=platform+':'+activity.groups.map(group=>group.id).join(',');
  if (holder.dataset.key!==key) {
    holder.dataset.key=key;
    holder.replaceChildren();
    for (const [index,group] of activity.groups.entries()) {
      const fieldset=document.createElement('fieldset');fieldset.dataset.group=group.id;
      const legend=document.createElement('legend');legend.textContent='第 '+(index+1)+' 組';fieldset.append(legend);
      for (const [field,label,max] of [['name','組別名稱',32],['keyword','包含關鍵字',160],['quantity','名額',1000],['prizeName','獎項名稱（選填）',80]]) {
        const wrap=document.createElement('label'),input=document.createElement('input');
        wrap.append(label);input.dataset.field=field;input.setAttribute('aria-label','第 '+(index+1)+' 組'+label);
        input.value=group[field];input.autocomplete='off';
        if (field==='quantity') {input.type='number';input.min='1';input.max='1000';input.step='1';}
        else input.maxLength=max;
        wrap.append(input);fieldset.append(wrap);
      }
      const footer=document.createElement('div');footer.className='group-footer';
      const count=document.createElement('span');count.className='sub';count.dataset.count='';footer.append(count);
      const remove=document.createElement('button');remove.type='button';remove.dataset.remove=group.id;remove.textContent='刪除此組';remove.className='mini';footer.append(remove);
      fieldset.append(footer);holder.append(fieldset);
    }
  }
  for (const [index,fieldset] of [...holder.children].entries()) {
    const group=activity.groups[index];
    for (const input of fieldset.querySelectorAll('input')) {
      input.disabled=disabled;
      if (document.activeElement!==input) input.value=group[input.dataset.field];
    }
    fieldset.querySelector('button').disabled=disabled || activity.groups.length===1;
    fieldset.querySelector('[data-count]').textContent=plan?.pools[index] ? '符合 '+plan.pools[index].length+' 個帳號' : '';
  }
  $('group-add').disabled=disabled || activity.groups.length>=10;
}

function randomBelow(limit) {
  const sample = new Uint32Array(1);
  const ceiling = Math.floor(2 ** 32 / limit) * limit;
  do { crypto.getRandomValues(sample); } while (sample[0] >= ceiling);
  return sample[0] % limit;
}

function shuffled(rows) {
  const result = rows.map(comment => ({...comment, status: 'pending'}));
  for (let i = result.length - 1; i > 0; i--) {
    const j = randomBelow(i + 1);
    [result[i], result[j]] = [result[j], result[i]];
  }
  return result;
}

function safeLink(value) {
  try {
    const url = new URL(value);
    const hosts = ['facebook.com', 'www.facebook.com', 'm.facebook.com', 'web.facebook.com', 'fb.watch', 'instagram.com', 'www.instagram.com','m.instagram.com'];
    return url.protocol === 'https:' && !url.username && !url.password && !url.port && hosts.includes(url.hostname) ? url.href : '';
  } catch { return ''; }
}

const commentIdPattern = /^(?:\d+_)?(\d+)$/;
const instagramUser = /^(?!\.{1,2}$)[a-zA-Z0-9._]{1,30}$/;
const instagramPost = /^https:\/\/www\.instagram\.com\/(?:p|reel)\/[A-Za-z0-9_-]{1,64}\/$/;
function instagramProfile(value,name) {
  return typeof name==='string' && instagramUser.test(name) &&
    value==='https://www.instagram.com/'+name.toLowerCase()+'/' ? value : '';
}

function facebookCommentBase(postLink) {
  if (!postLink) return null;
  const link = safeLink(postLink);
  if (!link) return null;
  const url = new URL(link);
  if (!['facebook.com', 'www.facebook.com', 'm.facebook.com', 'web.facebook.com'].includes(url.hostname)) return null;
  if (!/\/(?:posts|videos|photos|reel)\/[^/]+\/?$|^\/(?:permalink\.php|story\.php|photo(?:\.php)?|watch)\/?$/i.test(url.pathname)) return null;
  return url;
}

function facebookCommentLink(postLink, id) {
  const commentId = commentIdPattern.exec(id ?? '')?.[1];
  const url = commentId && facebookCommentBase(postLink);
  if (!url) return '';
  for (const key of [...url.searchParams.keys()]) {
    if (!['story_fbid','fbid','id','v'].includes(key)) url.searchParams.delete(key);
  }
  url.hash = '';
  url.searchParams.set('comment_id', commentId);
  return url.href;
}

function providedCommentLink(row) {
  if (!row.commentLink) return '';
  if (platform==='ig') {
    const source=active().source;
    return source?.chrome && instagramPost.test(source.link) && /^\d{1,30}$/.test(row.commentId) &&
      row.commentLink===source.link+'c/'+row.commentId+'/' ? row.commentLink : '';
  }
  const link = safeLink(row.commentLink);
  return link && /^(?:(?:www|m|web)\.)?facebook\.com$/.test(new URL(link).hostname) ? link : '';
}

function authorProfileLink(row) {
  if (active().source?.chrome !== true || !row.name || typeof row.profileUrl !== 'string') return '';
  if (platform==='ig') return instagramProfile(row.profileUrl,row.name);
  return checkedProfile(row.profileUrl);
}

function checkedProfile(value) {
  const link = safeLink(value);
  if (!link) return '';
  const url = new URL(link);
  if (!/^(?:(?:www|m|web)\.)?facebook\.com$/.test(url.hostname) || url.hash) return '';
  if (url.pathname === '/profile.php') return /^\?id=\d+$/.test(url.search) ? link : '';
  if (url.search || !/^\/[a-z0-9][a-z0-9._-]*\/?$/i.test(url.pathname) ||
      /(?:\.php|^\/(?:login|logout|checkpoint|dialog|groups|posts|share|reel|watch|friends|messages|settings|help|search))\/?$/i.test(url.pathname)) return '';
  return link;
}

function originalLink(row) {
  if (platform === 'ig') return providedCommentLink(row);
  return providedCommentLink(row) || facebookCommentLink(active().source?.link, row.commentId);
}

function linkSource(row) {
  if (!originalLink(row)) return '未取得原留言連結';
  if (!providedCommentLink(row)) return '依留言 ID 組成，需核對';
  return labels[platform] + (active().source?.chrome ? '（Chrome）' : '');
}

function showCandidateLink(row) {
  const link = originalLink(row);
  $('candidate-no-link').hidden = platform !== 'fb' || !row.commentId || Boolean(link);
  const anchor = $('candidate-link');
  anchor.hidden = !link;
  if (link) {
    anchor.href = link;
    anchor.textContent = providedCommentLink(row) ? '在 ' + labels[platform] + ' 開啟這則留言' : '以留言 ID 嘗試定位原留言';
  } else anchor.removeAttribute('href');
}

function authorReport(stats) {
  if (!stats) return '';
  // Whitelist aggregate fields. Never export raw input, identifiers or tokens.
  const lines = [
    'Facebook Graph API ' + stats.version + ' · ' + (stats.pageLogin ? '瀏覽器授權取得粉專權杖' : '手動輸入權杖，類型未驗證'),
    stats.usedFallback ? 'Meta 拒絕部分欄位，已改用基本欄位。' : '已要求作者姓名、帳號 ID 與原留言連結。',
    '匯入 ' + stats.imported + ' 則，排除可辨識的粉專留言 ' + stats.excluded + ' 則。',
    '以下統計其餘 ' + stats.participants + ' 則，尚未套用抽獎條件。',
    '有作者欄位 ' + stats.withAuthor + ' 則，有帳號 ID ' + stats.withId + ' 則。',
    '直接提供姓名 ' + stats.withName + ' 則，同帳號補全 ' + stats.sameAccount + ' 則。',
    '可用的原留言網址 ' + stats.withLink + ' 則，不含依 ID 組成的連結。'
  ];
  if (stats.withName < stats.participants) lines.push('請管理員核對粉專授權與「商家資產用戶個人檔案存取權限」審查狀態。匯入結果無法單獨判斷缺漏原因。');
  return lines.join('\n');
}

function nameSource(row) {
  if (!row.name) return 'Facebook 未提供';
  if (active().source?.chrome) return 'Facebook（Chrome）';
  if (row.nameFromAccount) return '同一 Facebook 帳號';
  if (row.commentId) return 'Facebook';
  return active().source?.demo ? '示範資料' : labels[platform];
}

async function paintPortrait(label) {
  const target=portraitLabels.get(label);
  if (!target || target.source!==active().source || label.querySelector('canvas.portrait')) return;
  if (target.loading) return target.paint;
  const data=portraitBooks.get(target.source)?.get(target.account);
  if (!data) return;
  // Render the local JPEG bytes without URLs, including in hosts with img-src 'none'.
  target.loading=true;
  target.paint=(async()=>{
  let bitmap;
  try {
    const bytes=Uint8Array.from(atob(data.slice(data.indexOf(',')+1)),c=>c.charCodeAt(0));
    bitmap=await createImageBitmap(new Blob([bytes],{type:'image/jpeg'}));
    if (bitmap.width!==128 || bitmap.height!==128) throw new Error();
    if (target!==portraitLabels.get(label) || target.source!==active().source || !label.isConnected) return;
    const photo=document.createElement('canvas');
    photo.width=photo.height=128;
    photo.className='portrait';
    photo.setAttribute('aria-hidden','true');
    photo.getContext('2d').drawImage(bitmap,0,0);
    if (target.badge) label.replaceChildren(photo);
    else label.prepend(photo);
  } catch {
    if (portraitBooks.get(target.source)?.get(target.account)===data)
      portraitBooks.get(target.source).delete(target.account);
  } finally {
    bitmap?.close();
    target.loading=false;
  }
  })();
  return target.paint;
}

async function awaitAwardPortraits() {
  await Promise.all([...$('award-list').querySelectorAll('.portrait-target')].map(paintPortrait));
}

function showPortrait(label,row,badge=false) {
  const source=active().source;
  if (!source?.chrome || !row.account || !row.name || row.byPage) return;
  label.classList.add('portrait-target');
  portraitLabels.set(label,{source,account:row.account,badge});
  paintPortrait(label);
}

function nameLabel(row) {
  // Never turn a comment ID or a display name into a profile URL.
  const profile = authorProfileLink(row);
  const link = profile || (row.name && providedCommentLink(row));
  const label = document.createElement(link ? 'a' : 'span');
  label.textContent = displayName(row);
  if (link) {
    label.href = link;
    label.target = '_blank';
    label.rel = 'noopener noreferrer';
    label.title = '在 ' + labels[platform] + (profile ? ' 開啟留言者的個人檔案' : ' 開啟這則原留言');
    label.setAttribute('aria-label', displayName(row) + '，在 ' + labels[platform] + (profile ? ' 開啟個人檔案' : ' 開啟原留言'));
  } else if (platform === 'fb' && !row.name) label.className = 'missing';
  showPortrait(label,row);
  return label;
}

function addPerson(target, row) {
  const container = document.createElement('div');
  container.className = 'person';
  container.append(nameLabel(row));
  if (platform === 'fb' && row.nameFromAccount && row.name) {
    const source = document.createElement('span');
    source.className = 'tag';
    source.textContent = nameSource(row);
    container.append(source);
  }
  target.append(container);
}

function addCommentLink(target, row) {
  const link = originalLink(row);
  if (!link) {
    if (platform === 'fb' && row.commentId) {
      const note = document.createElement('small');
      note.style.display = 'block';
      note.textContent = '未取得原留言連結';
      target.append(note);
    }
    return;
  }
  const anchor = document.createElement('a');
  anchor.href = link;
  anchor.target = '_blank';
  anchor.rel = 'noopener noreferrer';
  anchor.className = 'comment-link';
  anchor.textContent = providedCommentLink(row) ? '開啟原留言' : '以留言 ID 嘗試定位';
  target.append(anchor);
}

function say(message, error = false) {
  $('notice').textContent = message;
  $('notice').classList.toggle('error', error);
}

function needsReview(activity) {
  return activity.like || activity.share;
}

function drawBlocker(activity, eligible, want, invalidMentions) {
  if (chromeLocked()) return '請先確認 Chrome 擴充功能已連線。';
  if (isDrawBusy()) return '請等目前的載入或匯出作業完成。';
  if (activity.draw) return needsReview(activity) ? '候選順序已固定。' : '抽獎已完成。';
  if (!activity.comments.length) return '請先匯入貼文留言。';
  if (invalidMentions) return '請修正最少標註人數。';
  if (activity.commentMode === 'exact') {
    if (!activeKeywords(activity).length) return '請至少輸入 1 組包含關鍵字。';
    if (!['any','all'].includes(activity.keywordMatch || 'any')) return '請選擇有效的關鍵字組合。';
    if (!eligible && !grouped(activity)) return '目前沒有符合條件的留言。請確認留言符合選擇的關鍵字組合，並核對其他抽獎條件。';
  }
  if (grouped(activity)) {
    return groupPlan(activity).error;
  }
  if (!eligible) return '目前沒有可抽選的留言，請核對抽獎條件。';
  if (!Number.isInteger(want) || want < 1 || want > 1000) return '請填入 1 到 1000 的整數作為得獎名額。';
  if (want > eligible) return '得獎名額不可超過抽獎名單中的 ' + eligible + ' 筆。';
  return '';
}

// Only switch the import controls. The roster, draft fields and draw stay
// with their platform, including when adding names to an existing API import.
function renderMethod() {
  const free = chromeMode();
  const locked = chromeLocked();
  main.dataset.chromeState = free ? chromeCheck : 'inactive';
  main.dataset.chromeLocked = String(locked);
  for (const id of ['draw-caption','import-heading','demo','source','notice']) $(id).hidden = locked;
  for (const id of ['draw-conditions','draw-review']) {
    const panel = $(id);
    panel.hidden = locked;
    panel.inert = locked;
  }
  $('chrome-folder-actions').hidden = !free || ['connected','received'].includes(chromeCheck);
  $('chrome-folder').disabled = extensionFolderBusy || isDrawBusy() || !free;
  $('chrome-setup').hidden = !free || chromeCheck === 'connected' || chromeCheck === 'received' ||
    (locked && Boolean(active().draw));
  if (locked && active().draw) showProbe('請回到「金鑰」繼續核對這次抽獎。');
  $('method-free').setAttribute('aria-pressed', String(free));
  $('method-key').setAttribute('aria-pressed', String(!free));
  $('free-panel').hidden = !free;
  $('key-panel').hidden = free;
  $('key-panel').inert = free;
  $('method-free').disabled = $('method-key').disabled = isDrawBusy() || loginBusy;
}

function selectMethod(method) {
  if (isDrawBusy() || loginBusy || method === methods[platform]) return;
  methods[platform] = method;
  say('');
  render();
  syncReceiver();
}

function render() {
  renderMethod();
  const locked = chromeLocked();
  const activity = active();
  const draw = activity.draw;
  const manual = needsReview(activity);
  const groupMode=grouped(activity);
  const plan=groupMode && !draw ? groupPlan(activity) : null;
  const entries = draw?.rows ?? (groupMode ? plan.entries : qualified(activity));
  const eligibleRows = groupMode ? [...new Map(entries.map(row=>[row.account,row])).values()] : entries;
  const eligible = eligibleRows.length;
  const byComment = !groupMode && activity.entryMode === 'comment';
  const want = groupMode ? (draw?.want ?? plan.want) : Number(activity.quantity);
  const invalidMentions = minimumMentions(activity) === null;
  const unknown = activity.comments.filter(row => !row.account).length;
  const excludedPage = activity.comments.filter(row => row.byPage).length;
  $('meta-cancel').hidden = !tokens.size && !['waiting','connecting','ready','no-accounts'].includes(loginStatus);
  $('fb').setAttribute('aria-pressed', String(platform === 'fb'));
  $('ig').setAttribute('aria-pressed', String(platform === 'ig'));
  $('phrase-rule').hidden = activity.commentMode !== 'exact';
  $('keyword-match').value = activity.keywordMatch || 'any';
  $('draw-mode').value=activity.drawMode || 'single';
  $('group-rules').hidden=!groupMode;
  $('quantity').hidden=$('single-quantity-label').hidden=groupMode;
  $('fb-entry-rule').hidden = platform !== 'fb' || groupMode;
  renderGroups(activity,locked || isDrawBusy() || Boolean(draw),plan);
  $('entry-mode').value = activity.entryMode;
  $('entry-help').textContent = byComment
    ? '符合條件的留言各算一次，沒有帳號 ID 也可參加。同一人留言多次會有多次機會。'
    : '只納入可辨識帳號的留言，同一帳號只算一次。';
  $('interaction-rules').hidden = platform !== 'fb';
  $('interaction-help').textContent = !manual ? '按讚、分享皆不限，抽獎後直接列出得獎名單。'
    : activity.like && activity.share ? '按讚與分享都需人工核對。'
    : activity.like ? '按讚需人工核對，分享不限。' : '分享需人工核對，按讚不限。';
  for (const field of checks) {
    const input = $('require-' + field);
    input.checked = activity[field];
    input.disabled = locked || isDrawBusy() || Boolean(draw);
  }
  $('mention-minimum').setAttribute('aria-invalid', String(invalidMentions));
  $('mention-help').textContent = invalidMentions
    ? '請輸入 0 或正整數，留空則不限制。'
    : platform === 'ig' ? '同一則留言中不重複的 @帳號，不含自己。'
    : chromeMode() ? '每則留言合計標註連結和文字 @帳號。重複標註與自己不計。'
    : '金鑰匯入僅能辨識文字中的 @帳號。重複標註與自己不計。';
  $('access-label').textContent = labels[platform] + (tokens.has(platform) ? ' 權杖已設定' : ' 存取權杖設定');
  $('token-help').textContent = platform === 'fb'
    ? '請用粉專的 Page Access Token，關閉小工具後即清除。若使用 App Secret，請改用上方的首次設定。'
    : '使用 Instagram Login 核發的商業帳號權杖，需有 instagram_business_basic 與 instagram_business_manage_comments 權限。';
  const partial=activity.source?.collection;
  $('partial-warning').hidden=!partial;
  $('partial-warning').textContent=partial ? '部分名單：已匯入 '+activity.comments.length+' 則主留言，已核對 '+partial.verifiedReplies+' 則回覆；貼文總數 '+partial.rawTotal+' 則，仍缺 '+partial.missing+' 則。將以目前名單抽獎。' : '';
  $('count').textContent = activity.comments.length;
  $('eligible').textContent = eligible;
  $('eligible-label').textContent = byComment ? '可抽選的留言' : '符合條件的帳號';
  $('unknown').textContent = unknown;
  $('excluded-page').hidden = excludedPage === 0;
  $('excluded-page').textContent = excludedPage ? '已排除' + (platform === 'ig' ? '發文帳號' : '粉專') + '自己留下的 ' + excludedPage + ' 則留言。' : '';
  const missing = eligibleRows.filter(row => !row.name).length;
  $('name-help').hidden = platform !== 'fb' || !eligible;
  $('name-help').classList.toggle('ok', !missing);
  if (platform === 'fb' && eligible && missing === eligible) {
    const direct = eligibleRows.filter(row => row.commentLink).length;
    const viaId = facebookCommentBase(activity.source?.link)
      ? eligibleRows.filter(row => !row.commentLink && commentIdPattern.test(row.commentId)).length : 0;
    $('name-help').textContent = '可抽選的 ' + eligible + ' 則留言都未取得姓名。可用的原留言連結有 ' + direct + ' 則。' +
      (viaId ? '另有 ' + viaId + ' 則可用留言 ID 嘗試定位。' : '') +
      '切回「免金鑰」即可自動接收 Chrome 傳送的同篇留言，核對姓名和個人檔案。';
  } else {
    $('name-help').textContent = '可抽選的 ' + eligible + ' 則留言中，' +
      (missing ? (eligible - missing) + ' 則已有姓名，' + missing + ' 則 Facebook 未提供姓名。'
        : '每則都已有姓名。');
  }
  $('author-diagnostics').hidden = !activity.source?.authorStats;
  $('author-report').textContent = authorReport(activity.source?.authorStats);
  $('source').textContent = activity.source ? '目前資料：' + activity.source.title : '';
  const link = safeLink(activity.source?.link);
  $('post-link').hidden = !link;
  $('post-link').href = link || '#';
  $('chrome-import').hidden = !chromeMode();
  $('chrome-start').hidden = receiving || Boolean(avatarTransfer) || (locked && chromeCheck !== 'error');
  for (const id of ['chrome-start','chrome-setup-start']) {
    $(id).disabled = isDrawBusy() || Boolean(draw) || !chromeMode();
  }
  for (const id of ['fb','ig','token','load','demo','post','import','post-id','import-id','comment-mode','entry-mode','draw-mode','phrase','phrase-2','phrase-3','keyword-match','mention-minimum','quantity','post-url','import-url','meta-asset','meta-load','meta-cancel','meta-app-id','meta-config-id','meta-app-secret']) {
    $(id).disabled = isDrawBusy() || (locked && id !== 'fb' && id !== 'ig') ||
      (Boolean(draw) && !['fb','ig','post-url','import-url'].includes(id));
  }
  const editingLogin = locked || isDrawBusy() || Boolean(draw) || loginBusy || ['waiting','connecting'].includes(loginStatus);
  if (loginBusy) $('fb').disabled = $('ig').disabled = $('meta-cancel').disabled = true;
  for (const id of ['meta-connect','meta-save','meta-clear','meta-app-id','meta-config-id','meta-app-secret']) {
    $(id).disabled = editingLogin;
  }
  $('meta-clear').hidden = !loginConfigured;
  $('meta-load').disabled ||= !activity.assetId;
  $('import').disabled ||= !$('post').value;
  $('meta-setup-label').textContent = loginConfigured ? '管理本機授權設定' : '首次設定（應用程式金鑰）';
  const blocked = drawBlocker(activity, eligible, want, invalidMentions);
  $('draw').textContent = groupMode ? (manual?'抽出各組候選人':'一次抽出全部組別') : manual ? '抽出候選人' : '正式抽獎';
  $('draw').disabled = Boolean(blocked);
  $('draw-help').textContent = blocked;
  $('selection').hidden = activity.posts.length === 0;
  $('review-actions').hidden = locked || !draw;
  $('reset').disabled=isDrawBusy();
  $('undo').hidden = !manual;
  $('undo').disabled = !manual || !draw || (draw.mode==='groups' ? !draw.history?.length : !entries.some(row => row.status !== 'pending'));
  $('export').textContent = manual ? '匯出候選與核對結果' : '匯出抽獎結果';
  const preview = !locked && !draw && (platform === 'fb' || activity.source?.chrome) && eligible > 0;
  $('export-preview').hidden = !preview;
  $('table').hidden = locked || (!draw && !preview);
  $('review-title').textContent = preview ? '抽獎名單預覽' : manual ? '候選人與資格核對' : '抽獎結果';
  $('name-column').textContent = platform === 'fb' ? '姓名' : '帳號';
  const rows = $('rows');
  rows.replaceChildren();
  $('candidate').hidden = true;
  $('pass').disabled = $('fail').disabled = true;
  $('candidate-name').replaceChildren();
  $('winner-list').replaceChildren();
  $('winner-section').hidden = true;
  if (locked || (!draw && !preview)) {
    $('review-summary').textContent = manual ? '抽獎後會顯示候選順序與核對狀態。' : '抽獎後會顯示得獎名單與備取順序。';
    return;
  }
  const confirmed = entries.filter(row => row.status === 'pass');
  const winners = confirmed.length;
  $('winner-section').hidden = !winners;
  for (const row of confirmed) {
    const item = document.createElement('li');
    if (row.groupName) {
      const label=document.createElement('strong');label.className='group-label';label.textContent=row.groupName;item.append(label);
    }
    addPerson(item, row);
    addCommentLink(item, row);
    $('winner-list').append(item);
  }
  const pending = entries.findIndex(row => row.status === 'pending');
  const complete = draw && winners === draw.want;
  const current = manual && draw && !complete && pending >= 0 ? draw.rows[pending] : null;
  $('review-summary').textContent = preview ? groupMode
    ? '列出各組符合條件的帳號；同一帳號跨組最多中獎一次，正式抽獎時一併分配名額。'
    : '依匯入順序列出符合條件的留言，抽獎時才會隨機排序。' : draw.mode==='groups'
    ? draw.groups.map(group=>group.name+' 已確認 '+group.rows.filter(row=>row.status==='pass').length+'／'+group.quantity+' 位').join(' · ')+'；跨組得獎帳號不重複。'+(draw.shortages?.length?' 備取不足：'+draw.shortages.map(group=>group.name+' 缺 '+group.count+' 位').join('、')+'。':'')+(manual && current?' 請核對下列候選人。':'') :
    '已確認 ' + winners + '／' + draw.want + ' 位得獎者 · ' +
    (complete ? '名額已滿' : current ? '請開啟活動貼文，核對下列候選人。' : '候選人已全部核對，剩餘名額從缺。');
  $('candidate').hidden = !current;
  if (current) {
    $('candidate-name').replaceChildren((current.groupName?current.groupName+' · ':'')+'候選 ' + (pending + 1) + ' · ', nameLabel(current));
    $('candidate-comment').textContent = current.text;
    showCandidateLink(current);
    reviewControls(activity,current);
  }
  const pageSize = 20;
  const pages = Math.ceil(entries.length / pageSize);
  activity.page = Math.min(activity.page, pages - 1);
  $('pager').hidden = pages <= 1;
  $('prev').disabled = activity.page === 0;
  $('next').disabled = activity.page + 1 === pages;
  $('page').textContent = (activity.page + 1) + '／' + pages + ' 頁';
  const first = pageSize * activity.page;
  for (const [offset, row] of entries.slice(first, first + pageSize).entries()) {
    const i = first + offset;
    const tr = rows.insertRow();
    tr.insertCell().textContent = i + 1;
    addPerson(tr.insertCell(), row);
    const message = tr.insertCell();
    message.textContent = row.text;
    addCommentLink(message, row);
    if (minimumMentions(activity) > 0) {
      const info = document.createElement('div');
      info.className = 'sub';
      info.textContent = 'TAG ' + row.tagCount + ' 人';
      message.append(info);
    }
    const cell = tr.insertCell();
    cell.textContent = preview ? '可抽選' : statusLabel(row, complete, i === pending);
    if (row.groupName) cell.append(' · '+row.groupName);
    cell.className = row.status === 'pass' ? 'win' : row.status === 'fail' ? 'fail' : '';
  }
}

function displayName(row) {
  const name = row.name;
  if (name) return (platform === 'ig' ? '@' : '') + name;
  if (platform === 'ig') return row.account || 'Instagram 未提供帳號';
  return 'Facebook 未提供姓名（匯入第 ' + row.importNumber + ' 則留言）';
}

function statusLabel(row, complete, next) {
  if (row.status === 'pass') return '確認得獎';
  if (row.status === 'fail') return '已遞補';
  if (row.status === 'other-group') return '其他組已中獎';
  if (row.status === 'ineligible') return '同帳號核對未通過';
  if (row.status === 'reserve') return '備取未核對';
  if (complete) return needsReview(active()) ? '備取未核對' : '備取';
  return next ? '待核對' : '候選待命';
}

function refreshPosts() {
  $('post').replaceChildren(new Option('請選擇貼文', ''), ...active().posts.map(post => new Option(post.title, post.id)));
}

function selectPlatform(next) {
  if (platform === next || isDrawBusy()) return;
  stopReceiver();
  platform = next;
  chromeCheck=active().source?.chrome ? 'received' : 'checking';
  chromeStatus();
  showProbe('');
  $('token').value = '';
  $('post-url').value = '';
  $('access').open = false;
  $('post-id').value = '';

  $('comment-mode').value = active().commentMode;
  $('phrase').value = active().phrase;
  $('phrase-2').value = active().phrase2 || '';
  $('phrase-3').value = active().phrase3 || '';
  $('keyword-match').value = active().keywordMatch || 'any';
  $('mention-minimum').value = active().mentionMinimum;
  $('quantity').value = active().quantity;
  refreshPosts();
  refreshAssets();
  say('');
  render();
  syncReceiver();
}

async function api(action, input = {}) {
  if (chromeMode() || awardExportBusy) return;
  const activity = active();
  const assetId = activity.assetId;
  const token = $('token').value.trim() || (!assetId && tokens.get(platform));
  if (platform === 'fb' && typeof token === 'string' && /^[a-f0-9]{32}$/i.test(token)) {
    $('token').value = '';
    $('meta-setup').open = true;
    return say('這看起來像 App Secret。請使用上方首次設定，或在權杖欄輸入粉專的 Page Access Token。', true);
  }
  if (!token && !assetId) {
    if (loginConfigured) return say('請先在瀏覽器授權，並回到抽獎台選擇粉專或帳號。', true);
    say('請先登入授權並選擇帳號，或貼上權杖後再匯入。', true);
    $('access').open = true;
    $('token').focus();
    return;
  }
  busy = true;
  say(action === 'posts' ? '正在載入貼文…' : '正在匯入留言…');
  render();
  try {
    const response = await fetch('/api/meta', {
      method: 'POST',
      headers: {'Content-Type': 'application/json', ...(token ? {Authorization:'Bearer ' + token} : {'X-Draw-Meta':'1'})},
      body: JSON.stringify({platform, action, assetId, ...input}),
      signal: AbortSignal.timeout(120000)
    });
    const result = await response.json();
    if (!response.ok) throw new Error(result.error || '無法讀取 Meta 資料。');
    if (token) tokens.set(platform, token);
    $('token').value = '';
    if (action === 'posts') {
      activity.posts = result.posts;
      refreshPosts();
      say(result.posts.length ? '已載入 ' + result.posts.length + ' 則貼文。' : '找不到已發布貼文。');
    } else {
      chromeStatus();
      activity.source = {...result.post, authorStats:result.authorStats};
      activity.comments = result.comments;
      activity.page = 0;
      $('access').open = false;
      say('已匯入 ' + result.comments.length + ' 則留言。');
    }
  } catch (error) {
    say(error.message || '連線失敗，請稍後重試。', true);
  } finally {
    busy = false;
    render();
  }
}

function refreshAssets() {
  const options = authorizedAssets.filter(asset => asset.platform === platform);
  const activity = active();
  if (activity.assetId && !options.some(asset => asset.id === activity.assetId)) {
    activity.assetId = '';
    activity.posts = [];
    refreshPosts();
  }
  const label = platform === 'fb' ? '請選擇粉專' : '請選擇 Instagram 帳號';
  $('meta-asset-label').textContent = label;
  $('meta-asset').replaceChildren(new Option(label, ''), ...options.map(asset => new Option(asset.name, asset.id)));
  $('meta-asset').value = activity.assetId;
  $('meta-account').hidden = options.length === 0;
}

async function localRequest(path, data = {}) {
  const response = await fetch(path, {
    method:'POST', headers:{'Content-Type':'application/json','X-Draw-Meta':'1'},
    body:JSON.stringify(data), signal:AbortSignal.timeout(20000)
  });
  const result = await response.json();
  if (!response.ok) throw new Error(result.error || '無法連線本機服務。');
  return result;
}

const loginRequest = (action, data) => localRequest('/meta-login/' + action, data);

async function refreshLogin() {
  try {
    const result = await loginRequest('state');
    loginStatus = result.status;
    loginConfigured = result.configured;
    authorizedAssets = result.assets;
    $('meta-login-status').textContent = result.status === 'ready' &&
      !authorizedAssets.some(asset => asset.platform === platform)
      ? '此平台沒有已授權的帳號。IG 商業或創作者帳號需連結已授權的粉專。'
      : result.message || (loginConfigured
        ? '確認授權後，回到這裡選擇粉專和貼文。'
        : '這台電腦完成一次設定後，即可直接開啟 Facebook 授權。');
    if (!['waiting','connecting'].includes(loginStatus)) clearInterval(authPoll);
    refreshAssets();
    render();
  } catch (error) {
    clearInterval(authPoll);
    $('meta-login-status').textContent = error.message || '授權服務未啟動，請重試。';
  }
}

function connectMeta() {
  if (!loginConfigured) {
    $('meta-setup').open = true;
    $('meta-app-id').focus();
    say('請先填入 App ID、Config ID 及應用程式金鑰，或直接使用粉專存取權杖。');
    return;
  }
  return openMetaAuthorization();
}

function saveMetaSettings() {
  const settings = {
    appId:$('meta-app-id').value.trim(), configId:$('meta-config-id').value.trim(),
    secret:$('meta-app-secret').value.trim()
  };
  if (Object.values(settings).some(value => !value)) {
    say('請填好三個欄位，再儲存。', true);
    return;
  }
  return openMetaAuthorization(settings);
}

async function openMetaAuthorization(settings) {
  if (loginBusy) return;
  loginBusy = true;
  render();
  try {
    if (settings) {
      await loginRequest('save', settings);
      $('meta-app-id').value = '';
      $('meta-config-id').value = '';
      $('meta-app-secret').value = '';
    }
    await loginRequest('begin');
    $('meta-setup').open = false;
    clearInterval(authPoll);
    authPoll = setInterval(refreshLogin, 1500);
    say('');
    await refreshLogin();
  } catch (error) {
    say(error.message, true);
    await refreshLogin();
  } finally {
    loginBusy = false;
    render();
  }
}

async function disconnectMeta(clear = false) {
  if (loginBusy) return;
  loginBusy = true;
  render();
  try {
    await loginRequest(clear ? 'clear' : 'cancel');
    tokens.clear();
    $('token').value = '';
    $('meta-app-secret').value = '';
    for (const activity of Object.values(state)) {
      activity.assetId = '';
      activity.posts = [];
    }
    refreshPosts();
    await refreshLogin();
  } catch (error) {
    say(error.message, true);
  } finally {
    loginBusy = false;
    render();
  }
}

function importUrl(event) {
  event.preventDefault();
  if (chromeMode() || awardExportBusy) return;
  const value = $('post-url').value.trim();
  let url;
  try { url = new URL(value); } catch { return say('請輸入完整的貼文網址。', true); }
  const host = url.hostname;
  const next = /^(?:(?:www|m|web)\.)?facebook\.com$|^fb\.watch$/.test(host) ? 'fb'
    : /^(?:(?:www|m)\.)?instagram\.com$/.test(host) ? 'ig' : null;
  if (!next || url.protocol !== 'https:' || url.port || url.username || url.password) {
    return say('請貼上 Facebook 或 Instagram 的 HTTPS 貼文網址。', true);
  }
  if (state[next].draw) return say('請先匯出並清除 ' + labels[next] + ' 的現有抽獎結果。', true);
  methods[next] = 'key';
  selectPlatform(next);
  $('post-url').value = value;
  return api('url', {url:value});
}

function chromeStatus(text = '', error = false) {
  $('chrome-status').textContent = text;
  $('chrome-status').classList.toggle('error', error);
}

function instagramRoster(data) {
  const invalid=()=>{ throw new Error('Instagram 帳號或留言連結無法配對。請重新開啟同一篇貼文。'); };
  if (data?.schema!=='camp168-instagram-v1' || Object.keys(data).length!==6 ||
      typeof data.postUrl!=='string' || !instagramPost.test(data.postUrl) ||
      typeof data.pageName!=='string' || !instagramUser.test(data.pageName) ||
      !Array.isArray(data.comments)) invalid();
  // Instagram can display a Facebook comment total on cross-posted media.
  // Only a completed Instagram expansion establishes the snapshot here.
  if (data.completion!=='exhausted' || data.expected!==data.comments.length ||
      data.expected<1 || data.expected>20000)
    throw new Error('Instagram 留言尚未完整展開，已保留原名單。請重新讀取。');
  const owner=data.pageName.toLowerCase();
  const ids=new Map();
  const comments=data.comments.map(row=>{
    if (typeof row?.id!=='string' || !/^\d{1,30}$/.test(row.id) || ids.has(row.id) ||
        Object.keys(row).length!==7 || typeof row.text!=='string' || row.text.length>65536 ||
        typeof row.byPage!=='boolean' || !Number.isInteger(row.tagCount) || row.tagCount<0 || row.tagCount>20000 ||
        !instagramProfile(row.profileUrl,row.name) || row.commentUrl!==data.postUrl+'c/'+row.id+'/') invalid();
    const key=row.name.toLowerCase();
    if (key===owner && !row.byPage) invalid();
    const comment={name:row.name,account:'ig:'+key,text:row.text,byPage:row.byPage,tagCount:row.tagCount,
      profileUrl:row.profileUrl,commentId:row.id,commentLink:row.commentUrl};
    ids.set(row.id,comment);
    return comment;
  });
  return {comments,ids,title:'@'+data.pageName,link:data.postUrl};
}

function validPartialCollection(value,total) {
  return value && Object.keys(value).length===5 && value.partial===true &&
    ['stalled','timeout'].includes(value.reason) &&
    Number.isInteger(value.rawTotal) && value.rawTotal>0 && value.rawTotal<=20000 &&
    Number.isInteger(value.verifiedReplies) && value.verifiedReplies>=0 &&
    Number.isInteger(value.missing) && value.missing>0 &&
    value.rawTotal===total+value.verifiedReplies+value.missing;
}

function chromeRoster(data) {
  if (platform==='ig') return instagramRoster(data);
  const invalid = () => { throw new Error('姓名、個人檔案或留言編號無法配對。請重新開啟同一篇 Facebook 貼文。'); };
  if (data?.schema !== 'camp168-facebook-v1' || !Array.isArray(data.comments) ||
      typeof data.pageName !== 'string' || data.pageName.length > 200 ||
      typeof data.postUrl !== 'string' ||
      !/^https:\/\/www\.facebook\.com\/[a-z0-9][a-z0-9._-]{0,99}\/posts\/(?:\d{1,30}|pfbid[a-z0-9_-]{1,170})$/i.test(data.postUrl)) invalid();
  const total = data.comments.length;
  if (Object.hasOwn(data,'collection') && !validPartialCollection(data.collection,total)) invalid();
  if (!total || total > 20000) throw new Error('一次可核對 1 至 20,000 則留言。');
  if (!Number.isInteger(data.expected) || data.expected < 1) {
    throw new Error('找不到確切的貼文留言總數。請在 Chrome 開啟單篇貼文，展開所有留言再試。');
  }
  if (data.expected !== total) {
    throw new Error('核對到 ' + total + '／' + data.expected + ' 則，未匯入。請展開所有留言（包含隱藏留言）再試。');
  }
  const ids = new Map();
  const owner = new URL(data.postUrl).pathname.split('/')[1].toLowerCase();
  const comments = data.comments.map(row => {
    if (!row || typeof row.id !== 'string' || !/^\d{1,30}$/.test(row.id) || ids.has(row.id) ||
        typeof row.name !== 'string' || !row.name.trim() || row.name.length > 200 ||
        typeof row.text !== 'string' || row.text.length > 65536 || typeof row.byPage !== 'boolean' ||
        (row.tagCount !== undefined && (!Number.isInteger(row.tagCount) || row.tagCount < 0 || row.tagCount > 20000)) ||
        typeof row.profileUrl !== 'string' || row.profileUrl.length > 240 ||
        checkedProfile(row.profileUrl) !== row.profileUrl || !row.profileUrl.startsWith('https://www.facebook.com/') ||
        row.commentUrl !== facebookCommentLink(data.postUrl, row.id)) invalid();
    const profile = new URL(row.profileUrl);
    const key = profile.searchParams.get('id') || profile.pathname.replaceAll('/','').toLowerCase();
    const comment = {
      name:row.name.trim(), text:row.text, account:'fb:' + key, byPage:row.byPage || key === owner,
      tagCount:row.tagCount, profileUrl:row.profileUrl, commentId:row.id, commentLink:row.commentUrl
    };
    ids.set(row.id,comment);
    return comment;
  });
  const excluded = comments.filter(c => c.byPage).length;
  if (excluded === total) throw new Error('目前只有粉專自己的留言，無法建立抽獎名單。');
  return {comments, ids, excluded, title:data.pageName.trim() || owner, link:data.postUrl};
}

// Meta's plain message may be longer, but often omits Facebook's inline
// mention markers. Keep its suffix when the visible text aligns.
function pairedText(original, match) {
  if (!original) return match.text;
  if (!match.tagCount || !match.text.includes('@') || original.includes(match.text)) return original;
  let cursor = 0;
  for (const ch of match.text) {
    if (original.startsWith(ch,cursor)) cursor += ch.length;
    else if (ch !== '@') return match.text;
  }
  return match.text + original.slice(cursor);
}

function useChromePost(data) {
  const activity = active();
  if (awardExportBusy || !chromeMode() || activity.draw) throw new Error('請先完成圖片匯出，並切回免金鑰清除抽獎結果。');
  const incoming = chromeRoster(data);
  let comments = incoming.comments;
  let paired = false;
  // The visible permalink may use a vanity post URL instead of the API's
  // numeric path. Require a bijection on comment IDs, never display names.
  if (activity.comments.length && activity.comments.every(c => c.commentId)) {
    const keys = activity.comments.map(c => commentIdPattern.exec(c.commentId)?.[1]);
    const sameChromePost = activity.source?.chrome === true && activity.source.link === incoming.link;
    if (keys.length === comments.length && new Set(keys).size === keys.length &&
        keys.every(id => incoming.ids.has(id))) {
      if (activity.source?.chrome && !sameChromePost)
        throw new Error('留言編號相同但貼文網址不同，已保留原名單。');
      paired = !activity.source?.chrome;
      comments = activity.comments.map((old,i) => {
        const match = incoming.ids.get(keys[i]);
        return {...match, byPage:match.byPage || old.byPage === true,
          text:paired ? pairedText(old.text,match) : match.text};
      });
    } else if (sameChromePost) {
      // The verified live count can change when someone adds or deletes a
      // comment. Replace the full snapshot without merging stale rows.
      comments = incoming.comments;
    } else if (keys.some(id => incoming.ids.has(id))) {
      throw new Error('新舊留言編號只有部分相符，已保留原名單。請重新載入同一篇貼文的完整留言。');
    } else if (!confirm('這是另一篇貼文。要用「' + incoming.title + '」的留言取代目前名單嗎？')) {
      return chromeStatus('已保留原名單。');
    }
  } else if (activity.comments.length && !confirm('要以這篇貼文的留言取代目前名單嗎？')) {
    return chromeStatus('已保留原名單。');
  }
  const excluded = comments.filter(c => c.byPage).length;
  if (excluded === comments.length) throw new Error('沒有可抽選的客戶留言，已保留原名單。');
  const eligible = comments.length - excluded;
  activity.comments = comments;
  activity.source = {chrome:true, collection:data.collection || null, title:labels[platform]+' · '+incoming.title+(paired ? '（金鑰與 Chrome 已核對）' : '（Chrome）'), link:incoming.link};
  activity.page = 0;
  $('chrome-setup').open = false;
  say('');
  chromeStatus(platform==='ig'
    ? 'Instagram 留言已展開到底，已讀取 '+comments.length+' 則，排除發文帳號 '+excluded+' 則。每個符合條件的帳號可抽一次。'
    : '已核對 ' + comments.length + ' 則，排除粉專 ' + excluded + ' 則。' + eligible + ' 則客戶留言都有姓名、個人檔案和原留言連結。');
  return activity.source;
}

// Serialise the native calls so a late close cannot cancel a newer listener.
let drawTabActive = window.parent === window;
let receiverQueue = Promise.resolve();
function receiverCall(action) {
  const body=action==='start' && platform==='ig' ? {platform:'ig'} : {};
  const next = receiverQueue.then(() => localRequest('/chrome/' + action,body));
  receiverQueue = next.catch(() => {});
  return next;
}
function showProbe(text, connected = false) {
  if ($('chrome-probe').textContent !== text) $('chrome-probe').textContent = text;
  $('chrome-probe').classList.toggle('connected', connected);
}
function canReceive() {
  return drawTabActive && chromeMode() && !active().draw && !isDrawBusy();
}
function syncReceiver() {
  if (!chromeMode() || !drawTabActive) chromeCheck = active().source?.chrome ? 'received' : 'checking';
  if (canReceive()) receiveChrome();
  else stopReceiver();
}
window.addEventListener('message', event => {
  if (event.source !== window.parent || event.origin !== 'https://camp168-qr.local' ||
      event.data?.type !== 'camp168:draw-tab' || typeof event.data.active !== 'boolean' ||
      drawTabActive === event.data.active) return;
  drawTabActive = event.data.active;
  syncReceiver();
});
function stopReceiver(text = '', error = false) {
  if (!receiving && !avatarTransfer) return;
  avatarTransfer=null;
  clearTimeout(pollTimer);
  const generation = ++receiverGeneration;
  receiving = false;
  if (error) chromeCheck = 'error';
  chromeStatus(text,error);
  showProbe('');
  render();
  receiverCall('close').catch(() => {
    if (generation === receiverGeneration) chromeStatus('接收服務無法連線，會在時限到達後自動關閉。',true);
  });
}
function collectPortraits(session,source,generation) {
  const photos=new Map();
  const accounts=new Map(active().comments.filter(row=>!row.byPage && row.account)
    .map(row=>[row.commentId,row.account]));
  const total=new Set(accounts.values()).size;
  const report=done=>showProbe('名單已接收，' + (done ? '已收到 ' : '正在接收 ') +
    photos.size + ' / ' + total + ' 位留言者的頭像。',true);
  report(false);
  portraitBooks.set(source,photos);
  const transfer=avatarTransfer={session,source};
  $('chrome-start').hidden=true;
  const valid=()=>generation===receiverGeneration && avatarTransfer===transfer && active().source===source;
  const deadline=Date.now()+45000;
  const poll=async()=>{
    if (!valid()) return;
    try {
      const batch=await receiverCall('poll');
      if (!valid()) return;
      if (batch.state!=='avatars' || batch.avatarSession!==session || !Array.isArray(batch.items) ||
          batch.items.length>12 || Date.now()>deadline) throw new Error();
      for (const item of batch.items) {
        const account=accounts.get(item?.id);
        if (!account || photos.has(account) || typeof item.data!=='string' || item.data.length>32768 ||
            !/^data:image\/jpeg;base64,\/9j\/[A-Za-z0-9+/]+={0,2}$/.test(item.data)) continue;
        photos.set(account,item.data);
      }
      // Update visible badges in place even during a draw. No form, scroll,
      // verification choice or random ordering is reset by a late photo.
      if (batch.items.length) await Promise.all([...document.querySelectorAll('.portrait-target')].map(paintPortrait));
      if (!valid()) return;
      report(batch.done);
      if (batch.done) {
        avatarTransfer=null;
        $('chrome-start').hidden=Boolean(active().draw);
      }
      else pollTimer=setTimeout(poll,batch.items.length ? 35 : 230);
    } catch {
      if (valid()) {
        showProbe('頭像傳送中斷，已保留名單與收到的頭像。',true);
        avatarTransfer=null;
        $('chrome-start').hidden=Boolean(active().draw);
        receiverCall('close').catch(()=>{});
      }
    }
  };
  void poll();
}

function receiveChrome() {
  if (receiving || avatarTransfer || !canReceive()) return;
  const generation = ++receiverGeneration;
  receiving = true;
  let connected, prompted, probing;
  const beginProbe = () => {
    connected = false;
    prompted = false;
    probing = Date.now();
    chromeCheck = 'checking';
    $('chrome-setup').open = false;
    showProbe('正在檢查 Chrome 擴充功能…');
    chromeStatus();
    render();
  };
  beginProbe();
  const check = async action => {
    if (generation !== receiverGeneration) return;
    try {
      const result = await receiverCall(action);
      if (generation !== receiverGeneration) return;
      if (action === 'start') legacySetup = result.legacySetup === true;
      if (!canReceive()) return stopReceiver();
      if (result.state === 'ready') {
        const source=useChromePost(result.payload);
        receiving = false;
        const legacy = chromeCheck === 'legacy';
        chromeCheck = legacy ? 'legacy' : source ? 'received' : 'connected';
        showProbe(legacy ? '舊版插件已連線。請更新插件，讓小視窗關閉後仍能傳送名單與頭像。' :
          source ? 'Chrome 擴充功能已連線，名單已接收。' : 'Chrome 擴充功能已連線。',!legacy);
        $('chrome-setup').open = legacy;
        render();
        if (source && typeof result.avatarSession==='string' && /^[a-f0-9]{32}$/.test(result.avatarSession))
          collectPortraits(result.avatarSession,source,generation);
        else if (result.avatarSession) receiverCall('close').catch(()=>{});
        else if (source) showProbe('名單已接收，這批未取得頭像。',true);
      } else if (result.state === 'waiting') {
        const version = result.extensionVersion || 'unknown';
        if (result.extensionReady === true && connected !== version) {
          connected = version;
          const legacy = version === 'legacy' || /^2026\.12\.15\.[1-8]$/.test(version);
          chromeCheck = legacy ? 'legacy' : 'connected';
          const label = version === 'unknown' ? '' : ' v' + version;
          showProbe(legacy ? '舊版插件已連線。請在 Chrome 的插件卡片按「重新載入」，套用本程式附帶的插件版本。'
            : 'Chrome 擴充功能' + label + ' 已連線，正在自動接收。',!legacy);
          chromeStatus(legacy ? '更新後，回到活動貼文點一次插件，就會自動讀取與傳送。'
            : '在已登入 ' + labels[platform] + ' 的 Chrome 開啟活動貼文，點一次「留言抽獎」擴充功能。');
          $('chrome-setup').open = legacy;
          render();
        } else if (connected && result.extensionReady !== true && action === 'poll') beginProbe();
        if (!connected && !prompted && Date.now() - probing >= 1800) {
          prompted = true;
          chromeCheck = 'missing';
          showProbe('尚未收到擴充功能回應。若未安裝，請依下方步驟設定。已安裝請開啟 Chrome，點「留言抽獎」即可連線。');
          $('chrome-setup').open = true;
          render();
        }
        pollTimer = setTimeout(() => check('poll'), 1000);
      } else if (result.state === 'expired' && action === 'poll') {
        if (connected) beginProbe();
        void check('start');
      } else stopReceiver('接收已停止，請按「重新接收」。',true);
    } catch (error) {
      if (generation === receiverGeneration) stopReceiver(error.message || '接收失敗，請按「重新接收」。', true);
    }
  };
  void check('start');
}
$('chrome-folder').onclick = async event => {
  if (!event.isTrusted || $('chrome-folder').disabled) return;
  extensionFolderBusy=true;
  const label=$('chrome-folder-status');
  label.textContent='正在準備程式附帶的插件…';
  render();
  try {
    await localRequest('/chrome/folder');
    label.textContent='已更新並開啟插件資料夾。已安裝過的 Chrome 請在插件卡片按「重新載入」。';
  } catch {
    label.textContent='無法更新或開啟插件資料夾，請確認主程式所在資料夾可以寫入，再重試。';
  } finally { extensionFolderBusy=false;render(); }
};
$('chrome-start').onclick = receiveChrome;
$('chrome-setup-start').onclick = async event => {
  if (!event.isTrusted || $('chrome-setup-start').disabled) return;
  const label=$('chrome-install-status');
  label.textContent='正在複製路徑並開啟 Chrome 的「管理擴充功能」…';
  $('chrome-setup-start').disabled=true;
  try {
    const result = await localRequest('/chrome/setup');
    if (legacySetup) {
      // A .15 shell opens Chrome correctly but copies its old embedded folder.
      const current = await localRequest('/chrome/start',{copyDevExtension:true});
      if (!current.copied) {
        label.textContent='請手動複製新版資料夾路徑 ' + current.folder;
        return;
      }
      result.copied=true;
    }
    label.textContent=(result.copied ? '已複製擴充功能路徑。' : '未能複製，請從開啟的資料夾複製路徑。') +
      (result.opened ? '已開啟「管理擴充功能」，請完成其餘步驟。' :
        '未能確認管理頁。請在 Chrome 右上角選「⋮ → 擴充功能 → 管理擴充功能」。');
  } catch {
    label.textContent='無法準備插件。請確認主程式所在資料夾可以寫入，再按「打開」。';
  } finally { render(); }
};
window.addEventListener('pagehide', () => {
  if (receiving || avatarTransfer) void fetch('/chrome/close',{method:'POST',keepalive:true,
    headers:{'Content-Type':'application/json','X-Draw-Meta':'1'},body:'{}'}).catch(()=>{});
});

function loadDemo() {
  if (chromeLocked() || active().draw || isDrawBusy()) return;
  stopReceiver();
  const activity = active();
  const simulated = platform === 'ig'
    ? [['mina_demo','@jin_demo @leo_demo 參加！'],['mina_demo','@coco_demo @leo_demo 再留言'],['kai_demo','@jin_demo @jin_demo'],['rei_demo','@jin_demo @coco_demo'],['yu_demo','@rei_demo @leo_demo'],['ning_demo','只有 @jin_demo']]
    : [['小安','我要參加'],['小晨','我要參加！ @小雅 @阿明'],['小安','我要參加'],['小凱','我要參加'],['小芸','我要參加 @小雅 @小晨 @阿明'],['小林','來看看 @小涵 @小涵']];
  activity.comments = simulated.map(([name, text]) => ({account: name, name, text}));
  chromeStatus();
  activity.source = {title: labels[platform] + ' 示範留言', link: '', demo:true};
  activity.page = 0;
  if (platform === 'fb' && !activeKeywords(activity).length) {
    activity.phrase = '我要參加';
    $('phrase').value = activity.phrase;
  }
  say('已載入 6 則示範留言。');
  render();
}

// Render only confirmed winners. Keep the roster, its links and controls off the award sheet.
const awardSize = 20;
let awardPage = 0, previousScroll = 0, awardLayoutFrame = 0;
let awardExportBusy = false, awardExportCancel = false, awardGroupId = '';
const awardSection = $('award-page');
const awardGroups = () => active().draw?.mode === 'groups' ? active().draw.groups.filter(group=>group.rows.some(row=>row.status==='pass')) : [];
const currentAwardGroup = () => awardGroups().find(group => group.id === awardGroupId) || awardGroups()[0];
const awardNames = () => (currentAwardGroup()?.rows || active().draw?.rows || []).filter(row => row.status === 'pass');
function awardFields() {
  const group = currentAwardGroup();
  $('award-event').value = group ? (group.awardTitle ?? group.name + ' 中獎名單') : (active().awardTitle ?? '中獎名單');
  $('award-prize-input').value = (group || active()).prizeName || '';
}
const initial = name => {
  const text = name.trim().replace(/^@/,'');
  if (typeof Intl.Segmenter === 'function') {
    return new Intl.Segmenter('zh-Hant',{granularity:'grapheme'}).segment(text)[Symbol.iterator]().next().value?.segment || '★';
  }
  return Array.from(text)[0] || '★';
};
function updateAwardTitle() {
  const title = $('award-title');
  const group = currentAwardGroup();
  title.textContent = group ? (group.awardTitle?.trim() || group.name + ' 中獎名單') : (active().awardTitle?.trim() || '中獎名單');
  title.classList.toggle('long', Array.from(title.textContent).length > 12);
}
function updateAwardPrize() {
  const prize=$('award-prize');
  prize.textContent=((currentAwardGroup() || active()).prizeName || '').trim();
  prize.hidden=!prize.textContent;
  scheduleAwardLayout();
}

function scheduleAwardLayout() {
  cancelAnimationFrame(awardLayoutFrame);
  awardLayoutFrame=requestAnimationFrame(fitAwardLayout);
}

function fitAwardLayout() {
  if (awardSection.hidden) return;
  const card=$('award-card'),list=$('award-list'),count=list.children.length;
  if (!count) return;
  const set=(name,value)=>awardSection.style.setProperty(name,value);
  const compact=innerWidth<=600,outerPadding=compact?12:24,sectionGap=compact?10:14;
  const tools=$('award-tools');
  const toolsHeight=(tools.hidden?0:tools.getBoundingClientRect().height+sectionGap)+
    ($('award-progress').hidden?0:$('award-progress').getBoundingClientRect().height+sectionGap);
  const cardHeight=Math.max(220,Math.min(720,innerHeight-outerPadding*2-toolsHeight));
  const scale=Math.min(1,Math.max(.55,cardHeight/720)),hero=count<=3;
  awardSection.dataset.hero=String(hero);
  set('--card-height',cardHeight+'px');
  set('--card-padding-y',Math.round(28*scale)+'px');
  set('--card-padding-x',(compact?18:innerWidth<=1000?28:40)+'px');
  set('--crown-size',Math.round((hero?46:36)*scale)+'px');
  set('--title-size',Math.round((hero?54:46)*( $('award-title').classList.contains('long')?.75:1)*scale)+'px');
  set('--meta-size',Math.max(12,Math.round(18*scale))+'px');
  set('--list-margin',Math.round((hero?30:22)*scale)+'px');
  set('--prize-size',Math.round((count>=13?24:28)*scale)+'px');
  const style=getComputedStyle(card),contentWidth=card.clientWidth-parseFloat(style.paddingLeft)-parseFloat(style.paddingRight);
  let columns=count<=3?count:count<=6?2:count<=12?3:4;
  if(contentWidth<700) columns=Math.min(columns,3);
  if(contentWidth<480) columns=Math.min(columns,2);
  if(contentWidth<350&&hero) columns=1;
  const rows=Math.ceil(count/columns),gap=Math.max(6,Math.round((hero?20:count<=6?16:count<=12?12:10)*scale)),columnGap=compact?8:14;
  awardSection.dataset.columns=columns;
  awardSection.dataset.rows=rows;
  awardSection.dataset.heroRow=String(hero&&columns===1&&count>1);
  set('--tracks',columns*2);set('--row-gap',gap+'px');set('--column-gap',columnGap+'px');
  for(const item of list.children) item.style.gridColumn='span 2';
  const remainder=count%columns;
  if(remainder) list.children[count-remainder].style.gridColumn=(columns-remainder+1)+' / span 2';
  const blockHeight=node=>{
    if(node.hidden) return 0;
    const css=getComputedStyle(node);
    return node.getBoundingClientRect().height+parseFloat(css.marginTop)+parseFloat(css.marginBottom);
  };
  const headerHeight=()=>['.award-crown','#award-title','#award-prize','#award-meta'].reduce((total,selector)=>total+blockHeight(card.querySelector(selector)),0);
  const footerHeight=blockHeight($('award-page-number'));
  const minimumTileHeight=hero?(columns===1&&count>1?92:180):38;
  const listMargin=parseFloat(getComputedStyle(list).marginTop);
  const headerRoom=card.clientHeight-parseFloat(style.paddingTop)-parseFloat(style.paddingBottom)-footerHeight-listMargin-minimumTileHeight*rows-gap*(rows-1);
  for(const [selector,variable] of [['#award-prize','--prize-size'],['#award-title','--title-size']]) {
    const label=card.querySelector(selector);
    for(let size=parseFloat(getComputedStyle(label).fontSize);!label.hidden&&size>12&&headerHeight()>headerRoom;size--)set(variable,(size-1)+'px');
  }
  const room=card.clientHeight-parseFloat(style.paddingTop)-parseFloat(style.paddingBottom)-headerHeight()-footerHeight-listMargin;
  const maximum=hero?(count===1?300:250):count<=6?116:count<=12?98:80;
  const tileHeight=Math.min(maximum,Math.floor((room-gap*(rows-1))/rows)),tileWidth=(contentWidth-columnGap*(columns-1))/columns;
  const tilePadding=hero?0:Math.max(4,Math.min(8,Math.floor(tileHeight*.12))),tilePaddingX=compact?8:12;
  const avatar=hero?Math.floor(Math.min(count===1?132:106,tileHeight*.48,tileWidth*.65)):Math.floor(Math.max(24,Math.min(count<=6?62:count<=12?50:40,tileHeight-tilePadding*2-4,tileWidth*.3)));
  const nameSize=hero?Math.round((count===1?44:36)*scale):Math.round((count<=6?30:count<=12?26:22)*scale);
  set('--tile-height',tileHeight+'px');set('--tile-padding',tilePadding+'px');set('--tile-padding-x',tilePaddingX+'px');set('--avatar-size',avatar+'px');
  set('--initial-size',Math.round(avatar*.47)+'px');set('--person-gap',(hero?Math.round(24*scale):compact?7:10)+'px');set('--name-size',Math.max(14,nameSize)+'px');
  for(const label of list.querySelectorAll('.award-name')) {
    label.style.fontSize='';
    const item=label.parentElement;
    const available=hero&&awardSection.dataset.heroRow!=='true'?tileHeight-avatar-parseFloat(getComputedStyle(item).gap):tileHeight-tilePadding*2-2;
    for(let size=parseFloat(getComputedStyle(label).fontSize);size>11&&(label.scrollHeight>available+1||label.scrollWidth>label.clientWidth+1);size--)label.style.fontSize=(size-1)+'px';
  }
}

function drawAwardPage() {
  const winners = awardNames();
  const pages = Math.max(1,Math.ceil(winners.length / awardSize));
  awardPage = Math.max(0,Math.min(awardPage,pages-1));
  const start = awardPage * awardSize;
  const visible = winners.slice(start,start+awardSize);
  const list = $('award-list');
  list.dataset.count = String(visible.length);
  list.replaceChildren();
  for (const row of visible) {
    const li = document.createElement('li');
    const badge = document.createElement('span');
    const label = document.createElement('strong');
    const identified = row.name || (platform === 'ig' && row.account);
    const name = identified ? displayName(row) : '第 ' + row.importNumber + ' 則留言';
    badge.className = 'award-initial';
    badge.setAttribute('aria-hidden','true');
    badge.textContent = row.name ? initial(name) : '★';
    showPortrait(badge,row,true);
    label.className = 'award-name';
    label.dir = 'auto';
    label.textContent = name;
    li.append(badge,label);
    list.append(li);
  }
  updateAwardTitle();
  $('award-meta').textContent = '恭喜 ' + winners.length + ' 位得獎者';
  $('award-page-number').hidden = pages === 1;
  $('award-page-number').textContent = (awardPage + 1) + ' / ' + pages;
  $('award-prev').hidden = $('award-next').hidden = pages === 1;
  $('award-prev').disabled = awardPage === 0;
  $('award-next').disabled = awardPage === pages-1;
  updateAwardPrize();
}
function cleanAward(clean) {
  awardSection.classList.toggle('clean',clean);
  $('award-tools').hidden = clean;
  scheduleAwardLayout();
  if (clean) awardSection.focus({preventScroll:true});
  else $('award-clean').focus({preventScroll:true});
}
$('show-winners').onclick = () => {
  if (awardExportBusy || chromeLocked() || !awardNames().length) return;
  previousScroll = window.scrollY;
  awardPage = 0;
  awardGroupId = awardGroups()[0]?.id || '';
  $('award-group-label').hidden = !awardGroups().length;
  $('award-group').replaceChildren(...awardGroups().map(group => new Option(group.name,group.id)));
  $('award-group').value = awardGroupId;
  $('award-export').textContent = awardGroups().length ? '匯出全部組別圖片' : '匯出中獎圖片';
  $('award-export-status').textContent = '';
  awardFields();
  drawAwardPage();
  document.querySelector('main').hidden = true;
  awardSection.hidden = false;
  awardSection.tabIndex = -1;
  window.scrollTo(0,0);
  $('award-clean').focus({preventScroll:true});
};
$('award-close').onclick = () => {
  if (awardExportBusy) return;
  awardSection.hidden = true;
  document.querySelector('main').hidden = false;
  $('show-winners').focus({preventScroll:true});
  window.scrollTo(0,previousScroll);
};
$('award-event').oninput = event => {
  if (awardExportBusy) return;
  (currentAwardGroup() || active()).awardTitle = event.target.value;
  updateAwardTitle();
  scheduleAwardLayout();
};
$('award-prize-input').oninput = event => {
  if (awardExportBusy) return;
  (currentAwardGroup() || active()).prizeName = event.target.value;
  updateAwardPrize();
};
$('award-group').onchange = event => { if (awardExportBusy) return; awardGroupId=event.target.value; awardPage=0; awardFields(); drawAwardPage(); };
$('award-prev').onclick = () => { if (!awardExportBusy) { awardPage--; drawAwardPage(); } };
$('award-next').onclick = () => { if (!awardExportBusy) { awardPage++; drawAwardPage(); } };
$('award-clean').onclick = () => { if (!awardExportBusy) cleanAward(true); };
awardSection.addEventListener('click',event => {
  if (awardExportBusy) return;
  if ($('award-tools').hidden && !$('award-tools').contains(event.target)) cleanAward(false);
});
window.addEventListener('keydown',event => {
  if (awardExportBusy || chromeLocked() || awardSection.hidden || event.isComposing) return;
  if (event.key === 'Escape') {
    event.preventDefault();
    if ($('award-tools').hidden) cleanAward(false);
    else $('award-close').click();
  } else if (!event.target.matches('input,select') && ['ArrowLeft','ArrowRight'].includes(event.key)) {
    event.preventDefault();
    awardPage += event.key === 'ArrowLeft' ? -1 : 1;
    drawAwardPage();
  }
});

window.addEventListener('resize',scheduleAwardLayout);
document.fonts.ready.then(scheduleAwardLayout);
new ResizeObserver(scheduleAwardLayout).observe($('award-tools'));

// Export existing winners only. It never invokes the draw or its randomizer.
const awardPaint = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
async function awardRequest(action, data) {
  const response = await fetch('/award/' + action,{method:'POST',headers:{'Content-Type':'application/json','X-Draw-Meta':'1'},body:JSON.stringify(data)});
  const result = await response.json();
  if (!response.ok) throw new Error(result.error || '無法匯出中獎圖片。');
  return result;
}
async function awardParentLock(locked) {
  if (parent === window) return '';
  const nonce = crypto.randomUUID();
  await new Promise((resolve,reject) => {
    const done = event => {
      if (event.origin !== 'https://camp168-qr.local' || event.source !== parent || event.data?.type !== 'camp168:award-export-locked' || event.data.nonce !== nonce) return;
      clearTimeout(timer);removeEventListener('message',done);resolve();
    };
    const timer = setTimeout(() => { removeEventListener('message',done);reject(new Error('無法鎖定匯出畫面，請稍候重試。')); },3000);
    addEventListener('message',done);
    parent.postMessage({type:'camp168:award-export-lock',locked,nonce},'https://camp168-qr.local');
  });
  return nonce;
}
$('award-cancel').onclick = () => { awardExportCancel=true; $('award-progress-label').textContent='正在取消，請稍候…'; $('award-cancel').disabled=true; };
$('award-export').onclick = async () => {
  if (busy || awardExportBusy || chromeLocked() || !awardNames().length) return;
  if (avatarTransfer?.source === active().source) {
    $('award-export-status').textContent='正在接收頭像，完成後即可匯出圖片。';
    return;
  }
  const saved={group:awardGroupId,page:awardPage,clean:awardSection.classList.contains('clean')};
  const activity=active(),draw=activity.draw;
  const checkCurrent=()=>{ if(active()!==activity || active().draw!==draw)throw new Error('名單已改變，請重新開啟中獎頁面後匯出。'); };
  const pages=[];
  for (const group of awardGroups().length ? awardGroups() : [null]) {
    const names=(group?.rows || active().draw.rows).filter(row => row.status==='pass');
    for (let page=0;page<Math.ceil(names.length/awardSize);page++) pages.push({group:group?.id || '',page,name:(group?.name || active().awardTitle || '中獎名單') + (names.length>awardSize?' 第'+(page+1)+'頁':'')});
  }
  if (!pages.length || pages.length>60) return;
  awardExportBusy=true;awardExportCancel=false;
  render();
  awardSection.setAttribute('aria-busy','true');
  $('award-progress').hidden=false;$('award-cancel').disabled=false;
  $('award-progress-label').textContent='請選擇圖片儲存位置…';
  $('award-progress-meter').max=pages.length;$('award-progress-meter').value=0;
  $('award-export-status').textContent='';
  let session='',committed=false;
  try {
    const lock=await awardParentLock(true);
    const begun=await awardRequest('begin',{pages:pages.map(item=>item.name),lock});
    if (begun.cancelled) return;
    session=begun.session;
    checkCurrent();
    cleanAward(true);
    for (let index=0;index<pages.length;index++) {
      if (awardExportCancel) throw new DOMException('已取消匯出。','AbortError');
      checkCurrent();
      awardGroupId=pages[index].group;awardPage=pages[index].page;
      drawAwardPage();
      $('award-progress-label').textContent='正在匯出 '+(index+1)+' / '+pages.length+' 張圖片';
      $('award-progress-meter').value=index;
      await awaitAwardPortraits();await document.fonts.ready;await awardPaint();
      const bounds=$('award-card').getBoundingClientRect();
      await awardRequest('capture',{session,index,rect:{left:bounds.left,top:bounds.top,right:bounds.right,bottom:bounds.bottom,width:bounds.width,height:bounds.height,viewportWidth:innerWidth,viewportHeight:innerHeight}});
      checkCurrent();
      $('award-progress-meter').value=index+1;
      await awardPaint();
    }
    if (awardExportCancel) throw new DOMException('已取消匯出。','AbortError');
    const result=await awardRequest('finish',{session,commit:true});
    committed=true;
    $('award-export-status').textContent='已儲存 '+result.count+' 張圖片至「'+result.folderName+'」。';
  } catch (error) {
    $('award-export-status').textContent=error.name==='AbortError'?'已取消匯出，抽獎結果已保留。':error.message;
  } finally {
    if (session && !committed) {
      try { await awardRequest('finish',{session,commit:false}); }
      catch { $('award-export-status').textContent+=' 暫存圖片將在畫面更新時清理。'; }
    }
    try { await awardParentLock(false); } catch { /* Parent also restores on frame unload. */ }
    awardGroupId=saved.group;awardPage=saved.page;
    $('award-group').value=awardGroupId;awardFields();
    $('award-progress').hidden=true;
    awardSection.removeAttribute('aria-busy');
    awardExportBusy=false;
    cleanAward(saved.clean);drawAwardPage();render();
  }
};

const checks = ['like','share'];
function reviewControls(activity, candidate) {
  let pending = false, rejected = false;
  for (const field of checks) {
    const required = activity[field];
    $(field + '-check').hidden = !required;
    const value = candidate[field] || '';
    $('review-' + field).value = value;
    if (!required) continue;
    pending ||= !value;
    rejected ||= value === 'no';
  }
  $('pass').disabled = pending || rejected;
  $('fail').disabled = !rejected;
  $('review-help').textContent = rejected ? (candidate.groupName?'未符合活動條件，將從「'+candidate.groupName+'」同組備取遞補。':'未符合活動條件，可依序遞補。') :
    pending ? '請開啟活動貼文核對勾選的條件。無法確認時請先保留待核對。' :
    '已完成核對，可確認得獎。';
}
for (const field of checks) {
  $('require-' + field).onchange = event => {
    if (!chromeLocked() && !isDrawBusy() && !active().draw) active()[field] = event.target.checked;
    render();
  };
  $('review-' + field).onchange = event => {
    const activity = active();
    const row = activity.draw?.rows.find(entry => entry.status === 'pending');
    if (isDrawBusy() || $('candidate').hidden || !activity[field] || !row) return;
    row[field] = event.target.value;
    reviewControls(activity, row);
  };
}

function verification(activity, row, field) {
  if (!activity[field]) return '不限';
  if (!row[field]) return '待核對';
  const label = field === 'like' ? '按讚' : '分享';
  return (row[field] === 'yes' ? '已' : '未') + label;
}

function verdict(status) {
  if (chromeLocked() || isDrawBusy() || !needsReview(active()) || $(status).disabled) return;
  const draw = active().draw;
  if (!draw || draw.rows.filter(row => row.status === 'pass').length >= draw.want) return;
  const candidate = draw.rows.find(row => row.status === 'pending');
  if (candidate && draw.mode==='groups') {
    if(draw.history.some(action=>action.status==='pass' && action.row.account===candidate.account))return;
    draw.history.push({row:candidate,status,pending:draw.rows.filter(row=>row.status==='pending')});
    refreshGroupReview(draw);
  } else if (candidate) candidate.status = status;
  render();
}

function resultsCsv() {
  const {draw, source} = active();
  const includeProfiles = source?.chrome === true;
  const entries = draw?.rows ?? (grouped(active()) ? groupPlan(active()).entries : qualified(active()));
  const complete = draw && entries.filter(row => row.status === 'pass').length === draw.want;
  const pending = entries.findIndex(row => row.status === 'pending');
  const rows = [['平台','活動貼文','順序',platform === 'fb' ? '姓名' : '帳號','符合條件的留言','核對結果']];
  if (draw?.mode==='groups') rows[0].push('組別','獎項名稱');
  if (platform === 'fb') rows[0].push('姓名來源','匯入序號','原留言連結','連結來源');
  else if (includeProfiles) rows[0].push('原留言連結');
  if (includeProfiles) rows[0].push('個人檔案網址');
  rows[0].push('TAG 人數','最少 TAG 人數','按讚','分享');
  for (const [i, row] of entries.entries()) {
    const name = platform === 'fb' ? row.name || '' : displayName(row);
    const fields = [labels[platform], source.link || source.title, i + 1, name, row.text, draw ? statusLabel(row, complete, i === pending) : '尚未抽獎'];
    if (draw?.mode==='groups') fields.push(row.groupName,draw.groups.find(group=>group.id===row.groupId)?.prizeName || '');
    if (platform === 'fb') fields.push(nameSource(row), row.importNumber, originalLink(row), linkSource(row));
    else if (includeProfiles) fields.push(originalLink(row));
    if (includeProfiles) fields.push(authorProfileLink(row));
    fields.push(row.tagCount,minimumMentions(active()),verification(active(),row,'like'),verification(active(),row,'share'));
    rows.push(fields);
  }
  return rows.map(row => row.map(value => {
    const literal = String(value);
    const safe = /^[\s\uFEFF]*[=+@-]|^[\t\r\n]/u.test(literal) ? "'" + literal : literal;
    return '"' + safe.replaceAll('"', '""') + '"';
  }).join(',')).join('\r\n');
}

function downloadText(filename, content, type) {
  if (chromeLocked()) return;
  const url = URL.createObjectURL(new Blob(['\uFEFF', content], {type:type + ';charset=utf-8'}));
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

$('fb').onclick = () => selectPlatform('fb');
$('ig').onclick = () => selectPlatform('ig');
$('method-free').onclick = () => selectMethod('free');
$('method-key').onclick = () => selectMethod('key');
$('load').onclick = () => api('posts');
$('meta-connect').onclick = connectMeta;
$('meta-cancel').onclick = () => disconnectMeta();
$('meta-save').onclick = saveMetaSettings;
$('meta-clear').onclick = () => disconnectMeta(true);
$('meta-load').onclick = () => api('posts');
$('meta-asset').onchange = event => {
  active().assetId = event.target.value;
  if (active().assetId) {
    $('token').value = '';
    $('access').open = false;
    tokens.delete(platform);
  }
  active().posts = [];
  refreshPosts();
  render();
  if (active().assetId) void api('posts');
};
$('demo').onclick = loadDemo;
$('url-form').onsubmit = importUrl;
$('import').onclick = () => api('comments', {id:$('post').value});
$('post').onchange = () => {
  if ($('post').value) void $('import').onclick();
  else render();
};
$('import-id').onclick = () => api('comments', {id:$('post-id').value.trim()});

$('comment-mode').onchange = event => { if(chromeLocked() || isDrawBusy() || active().draw)return; active().commentMode = event.target.value; render(); };
$('entry-mode').onchange = event => { if(chromeLocked() || isDrawBusy() || active().draw)return; active().entryMode = event.target.value; render(); };
$('draw-mode').onchange = event => {
  if (chromeLocked() || isDrawBusy() || active().draw) return;
  active().drawMode=event.target.value==='groups'?'groups':'single';active().page=0;render();
};
$('group-rows').oninput=event=>{
  if (chromeLocked() || isDrawBusy() || active().draw || !grouped(active())) return;
  const id=event.target.closest('[data-group]')?.dataset.group;
  const field=event.target.dataset.field;
  const group=active().groups.find(item=>item.id===id);
  if (!group || !['name','keyword','quantity','prizeName'].includes(field)) return;
  group[field]=event.target.value;active().page=0;render();
};
$('group-rows').onclick=event=>{
  if (chromeLocked() || isDrawBusy() || active().draw || !grouped(active()) || active().groups.length<=1) return;
  const id=event.target.closest('[data-remove]')?.dataset.remove;
  if (!id) return;
  active().groups=active().groups.filter(group=>group.id!==id);active().page=0;render();
};
$('group-add').onclick=()=>{
  if (chromeLocked() || isDrawBusy() || active().draw || !grouped(active()) || active().groups.length>=10) return;
  let number=1;while(active().groups.some(group=>group.id==='group-'+number))number++;
  active().groups.push({id:'group-'+number,name:'',keyword:'',quantity:'10',prizeName:''});active().page=0;render();
  $('group-rows').lastElementChild.querySelector('input').focus();
};
for (const [id,field] of [['phrase','phrase'],['phrase-2','phrase2'],['phrase-3','phrase3']]) {
  $(id).oninput = event => {
    if (chromeLocked() || isDrawBusy() || active().draw) return;
    active()[field] = event.target.value;
    render();
  };
}
$('keyword-match').onchange = event => {
  if (chromeLocked() || isDrawBusy() || active().draw) return;
  active().keywordMatch = event.target.value;
  render();
};
$('mention-minimum').oninput = event => { if(chromeLocked() || isDrawBusy() || active().draw)return; active().mentionMinimum = event.target.value; render(); };
$('quantity').oninput = event => { if(chromeLocked() || isDrawBusy() || active().draw)return; active().quantity = event.target.value; render(); };
$('draw').onclick = () => {
  if (chromeLocked() || isDrawBusy() || $('draw').disabled || active().draw) return;
  const activity = active();
  if (grouped(activity)) {
    // Complete preflight before consuming randomness or touching draw state.
    const plan=groupPlan(activity);
    const block=drawBlocker(activity,plan.entries.length,plan.want,minimumMentions(activity)===null);
    if (block) {say(block,true);render();return;}
    const manual=needsReview(activity);
    if(manual) {
      const groups=plan.groups.map((group,index)=>({...group,rows:shuffled(plan.pools[index]).map(row=>({...row,status:'reserve',groupId:group.id,groupName:group.name}))}));
      const draw={mode:'groups',groups,rows:[],history:[],want:plan.want,fromChromeView:chromeMode()};
      refreshGroupReview(draw);activity.draw=draw;
    } else {
      const allocated=allocateGroupSlots(plan.groups,plan.pools,true);
      if (!allocated) {say('無法填滿全部組別，已保留原名單且未建立抽獎結果。',true);render();return;}
      const groups=plan.groups.map((group,index)=>({...group,rows:allocated[index].map(row=>({...row,status:'pass',groupId:group.id,groupName:group.name}))}));
      activity.draw={mode:'groups',groups,rows:groups.flatMap(group=>group.rows),want:plan.want,fromChromeView:chromeMode()};
    }
    if (!avatarTransfer) stopReceiver();
    activity.page=0;render();$(manual?(activity.like?'review-like':'review-share'):'show-winners').focus();return;
  }
  if (!avatarTransfer) stopReceiver();
  const rows = shuffled(qualified(activity));
  const want = Number(activity.quantity);
  if (!needsReview(activity)) {
    for (const winner of rows.slice(0, want)) winner.status = 'pass';
  }
  activity.draw = {rows, want, fromChromeView:chromeMode()};
  activity.page = 0;
  render();
  $(activity.like ? 'review-like' : activity.share ? 'review-share' : 'show-winners').focus();
};
$('pass').onclick = () => verdict('pass');
$('fail').onclick = () => verdict('fail');
$('undo').onclick = () => {
  if (chromeLocked() || isDrawBusy() || !needsReview(active()) || $('undo').disabled) return;
  const draw=active().draw;
  if(draw?.mode==='groups') {
    const action=draw.history.pop();
    if(action) {delete action.row.like;delete action.row.share;refreshGroupReview(draw,action.pending);}
    render();return;
  }
  const row = active().draw.rows.findLast(candidate => candidate.status !== 'pending');
  if (row) { row.status = 'pending'; delete row.like; delete row.share; }
  render();
};
$('prev').onclick = () => { active().page--; render(); };
$('next').onclick = () => { active().page++; render(); };
$('export').onclick = () => downloadText(platform + '-抽獎核對結果.csv', resultsCsv(), 'text/csv');
$('export-preview').onclick = () => downloadText(platform.toUpperCase()+'-抽獎名單.csv', resultsCsv(), 'text/csv');
$('save-report').onclick = () => {
  const report = authorReport(active().source?.authorStats);
  if (report) downloadText('FB-姓名匯入檢查.txt', report, 'text/plain');
};
$('reset').onclick = () => {
  if(chromeLocked() || isDrawBusy() || !active().draw)return;
  if (!confirm('清除本次抽獎結果與順序？匯入的留言會保留。')) return;
  active().draw = null;
  active().page = 0;
  render();
};
let hotReloadUntil = 0;
// Both the portable host and the development host update in this window.
window.addEventListener('message', event => {
  const studio = 'https://camp168-qr.local';
  if (event.origin !== studio || event.source !== window.parent || event.data?.type !== 'camp168:prepare-update' ||
      typeof event.data.nonce !== 'string' || !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(event.data.nonce)) return;
  hotReloadUntil = Date.now() + 3000;
  window.parent.postMessage({type:'camp168:update-ready',nonce:event.data.nonce},studio);
});
window.addEventListener('beforeunload', event => {
  if (Date.now() >= hotReloadUntil && Object.values(state).some(activity => activity.draw)) event.preventDefault();
});
render();
refreshLogin();
syncReceiver();
