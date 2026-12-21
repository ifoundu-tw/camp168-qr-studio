'use strict';

const alarmName = 'camp168:receiver';
const major = Number(/(?:Chrome|Chromium)\/(\d+)/.exec(navigator.userAgent)?.[1]);
const periodInMinutes = major >= 120 ? 0.5 : 1;

// Signal presence only. Never query tabs or send page or profile information.
async function announce() {
  try {
    await fetch('http://127.0.0.1:18789/status', {
      method:'POST', credentials:'omit', cache:'no-store', redirect:'error', referrerPolicy:'no-referrer',
      headers:{'Content-Type':'application/json','X-Camp168':'check/'+chrome.runtime.getManifest().version},
      body:'{}', signal:AbortSignal.timeout(4000)
    });
  } catch { /* The app may be closed or on a different tab. */ }
}

function activate() {
  chrome.alarms.create(alarmName,{periodInMinutes});
  void announce();
}

chrome.runtime.onInstalled.addListener(activate);
chrome.runtime.onStartup.addListener(activate);
chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === alarmName) void announce();
});

// A browser may discard alarms across restarts or when re-enabling the extension.
chrome.alarms.get(alarmName, alarm => {
  if (!alarm || alarm.periodInMinutes !== periodInMinutes) activate();
});

// Only accepted portraits for this job can be sent to the local tool.
function avatarSource(raw,platform) {
  if (typeof raw !== 'string' || raw.length>4096 || /[^\x21-\x7e]|[\\#]|\/\.{1,2}\//.test(raw)) return '';
  // Check the original spelling too. URL parsing alone would remove an
  // explicit default port or normalize an escaped host label.
  const match=/^https:\/\/((?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:fbcdn\.net|cdninstagram\.com))\/(?:[\w.~-]+\/)*[\w.~-]+\.(?:jpe?g|png|webp|avif)(?:\?[^#]*)?$/i.exec(raw);
  if (!match || match[1].length>253) return '';
  try {
    const url=new URL(raw);
    if (url.protocol!=='https:' || url.username || url.password || url.port || url.hash ||
        url.hostname!==match[1].toLowerCase() ||
        !(url.hostname.endsWith('.fbcdn.net') || (platform==='ig' && url.hostname.endsWith('.cdninstagram.com')))) return '';
    return url.href;
  } catch { return ''; }
}

async function thumbnail(url,signal) {
  // Prefer Chrome's HTTP cache. A partition miss may require a network read.
  const response=await fetch(url,{cache:'force-cache',credentials:'omit',redirect:'error',
    referrerPolicy:'no-referrer',signal});
  const mime=(response.headers.get('content-type')||'').split(';')[0].trim().toLowerCase();
  const limit=1024*1024;
  if (!response.ok || !response.body || !['image/jpeg','image/png','image/webp','image/avif'].includes(mime) ||
      Number(response.headers.get('content-length'))>limit) {
    await response.body?.cancel();
    return null;
  }
  const reader=response.body.getReader(), chunks=[];
  let bytes=0;
  while (true) {
    const {done,value}=await reader.read();
    if (done) break;
    bytes+=value.byteLength;
    if (bytes>limit) { await reader.cancel(); return null; }
    chunks.push(value);
  }
  const image=await createImageBitmap(new Blob(chunks,{type:mime}),{resizeWidth:128,resizeHeight:128,resizeQuality:'high'});
  try {
    const canvas=new OffscreenCanvas(128,128);
    const context=canvas.getContext('2d',{alpha:false});
    context.drawImage(image,0,0,128,128);
    const jpeg=await canvas.convertToBlob({type:'image/jpeg',quality:0.84});
    if (jpeg.type!=='image/jpeg' || jpeg.size>24556) return null;
    const encoded=btoa(String.fromCharCode(...new Uint8Array(await jpeg.arrayBuffer())));
    return 'data:image/jpeg;base64,'+encoded;
  } finally { image.close(); }
}

async function deliverPortraits(session, portraits, platform) {
  const deadline=Date.now()+21000;
  let remaining=8*1024*1024;
  const cache=new Map();
  const submitted=portraits.length;
  let loaded=0, sent=0;
  const push=(items,done,stats)=>fetch('http://127.0.0.1:18789/avatars',{
      method:'POST',credentials:'omit',cache:'no-store',redirect:'error',referrerPolicy:'no-referrer',
      headers:{'Content-Type':'application/json'},body:JSON.stringify({session,items,done,stats}),
      signal:AbortSignal.timeout(2800)
    });
  try {
    for (let start=0;start<portraits.length && remaining>0 && Date.now()<deadline;start+=6) {
      if (avatarJob!==session) return;
      const signal=AbortSignal.timeout(Math.max(1,Math.min(3200,deadline-Date.now())));
      const batch=await Promise.all(portraits.slice(start,start+6).map(async item=>{
        const url=avatarSource(item?.url,platform);
        if (!url || typeof item.id!=='string' || !/^\d{1,30}$/.test(item.id)) return null;
        if (!cache.has(url)) cache.set(url,thumbnail(url,signal).catch(()=>null));
        const data=await cache.get(url);
        if (!data || data.length>remaining) return null;
        remaining-=data.length;
        return {id:item.id,data};
      }));
      const items=batch.filter(Boolean);
      if (!items.length) continue;
      loaded+=items.length;
      if (avatarJob!==session || !(await push(items,false)).ok) return;
      sent+=items.length;
    }
  } finally {
    cache.clear();
    // Totals only. Never resend a photo or roster after a lost acknowledgement.
    if (avatarJob===session) {
      const result=await push([],true,{submitted,loaded,failed:submitted-loaded,sent});
      // Older receivers accept only the original three fields.
      if (result.status===400) await push([],true);
    }
  }
}

const service = 'camp168-facebook-v1';
const igSchema = 'camp168-instagram-v1';
const igOrigin = 'https://www.instagram.com';
const igPath = /^\/(?:([A-Za-z0-9._]{1,30})\/)?((?:p|reel)\/[A-Za-z0-9_-]{1,64})\/?$/;
const igAccount = /^[A-Za-z0-9._]{1,30}$/;
const receiverHint = '請切回小工具「留言抽獎」→「免金鑰」，會自動接收。若已手動停止，請按「重新接收」。';
const changed = '貼文已變更或網址不符，沒有送出。請確認貼文後按「重試」。';

async function currentPost() {
  const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
  if (!tab?.url || !Number.isInteger(tab.id)) return null;
  let u;
  try { u = new URL(tab.url); } catch { return null; }
  if (u.username || u.password) return null;
  if (u.origin === igOrigin) {
    const match=igPath.exec(u.pathname);
    if (!match) return null;
    return {platform:'ig', tabId:tab.id, windowId:tab.windowId, url:u.origin + u.pathname,
      canonical:igOrigin+'/'+match[2]+'/', owner:match[1]?.toLowerCase()};
  }
  if (u.origin !== 'https://www.facebook.com' ||
      !/^\/[a-z\d][a-z\d._-]{0,99}\/posts\/(?:\d{1,30}|pfbid[a-z\d_-]{1,170})\/?$/i.test(u.pathname) ||
      /^\/(?:groups|me|login|logout|home|settings|messages|help|checkpoint|posts|photos?|watch|stories|reel|videos?|share|events|marketplace|notifications|friends|search|dialog|permalink|hashtag|[^/]+\.php)\//i.test(u.pathname)) return null;
  return {platform:'fb', tabId:tab.id, windowId:tab.windowId, url:u.origin + u.pathname};
}

async function local(path, body, headers = {}) {
  const response = await fetch('http://127.0.0.1:18789' + path,{
    method:'POST', credentials:'omit', cache:'no-store', redirect:'error', referrerPolicy:'no-referrer',
    headers:{'Content-Type':'application/json', ...headers}, body, signal:AbortSignal.timeout(8000)
  });
  if (!response.ok) throw new Error();
  return response.json();
}

// Match every timestamp to one canonical post. Re-check the selected
// document after the local status request, immediately before delivery.
function checkLinks(data,post) {
  const source = data.postUrl;
  const ig=post.platform==='ig';
  if (ig) {
    if (source!==post.canonical || typeof data.pageName!=='string' || !igAccount.test(data.pageName) ||
        (post.owner && data.pageName.toLowerCase()!==post.owner)) return false;
  } else if (typeof source !== 'string' || !/^https:\/\/www\.facebook\.com\/[a-z0-9][a-z0-9._-]{0,99}\/posts\/(?:\d{1,30}|pfbid[a-z0-9_-]{1,170})$/i.test(source)) return false;
  const ids = new Set();
  for (const row of data.comments) {
    if (!row || typeof row.id !== 'string' || !/^\d{1,30}$/.test(row.id) || ids.has(row.id) ||
        row.commentUrl !== (ig ? source + 'c/' + row.id + '/' : source + '?comment_id=' + row.id)) return false;
    if (ig && (typeof row.name!=='string' || !igAccount.test(row.name) ||
        row.profileUrl !== igOrigin+'/'+row.name.toLowerCase()+'/' ||
        row.byPage !== (row.name.toLowerCase()===data.pageName.toLowerCase()))) return false;
    ids.add(row.id);
  }
  return true;
}

async function stillCurrent(post, data) {
  try {
    const [match] = await chrome.scripting.executeScript({
      target:{tabId:post.tabId, documentIds:[post.documentId]},
      args:[post.url,data.postUrl,data.expected],
      func:(url,source,total) => location.origin + location.pathname === url &&
        globalThis.confirmDrawPost(document,url,source,total)
    });
    const active = await currentPost();
    if (active?.tabId !== post.tabId || active.url !== post.url) return false;
    return match?.result === 'count' ? 'count' : match?.result === true;
  } catch { return false; }
}


// Only this extension's own popup can begin or cancel an import. The worker
// owns the task, including the final document check and the one roster POST.
// No tokens, comments or photos are saved in extension storage.
let current;
let serial = 0;
let avatarJob = '';
const viewOf = job => ({ok:true,id:job.id,...job.view});

function show(job,text,style='',retry=false) {
  if(style==='success' && job.collection) text='部分名單已送入（仍缺 '+job.collection.missing+' 則）。'+text;
  Object.assign(job.view,{text,style,retry});
}
function urlError(job,text=changed) { show(job,text,'error',true); }
function stop(job,message,retry=false) {
  if (!job?.running || job.attempted || job.stopped) return;
  job.stopped=true;
  show(job,message,'error',retry);
  const post=job.post;
  if (!post.documentId || !job.view.reading) return;
  job.view.reading=false;
  chrome.scripting.executeScript({
    target:{tabId:post.tabId,documentIds:[post.documentId]}, args:[job.id],
    func:id=>{
      const task=globalThis.camp168ReadJob;
      if (task?.id===id) task.controller.abort();
    }
  }).catch(()=>{});
}

async function read(job) {
  const {post}=job;
  const file=post.platform==='ig'?'ig-reader.js':'reader.js';
  const [script]=await chrome.scripting.executeScript({target:{tabId:post.tabId},files:[file]});
  if (job.stopped || !script?.documentId) return;
  post.documentId=script.documentId;
  job.view.reading=true;
  try {
    const [snapshot]=await chrome.scripting.executeScript({
      target:{tabId:post.tabId,documentIds:[post.documentId]},
      args:[post.url,job.id],
      func:async (url,id)=>{
        if (location.origin+location.pathname!==url) return null;
        globalThis.camp168ReadJob?.controller.abort();
        const task={id,controller:new AbortController()};
        globalThis.camp168ReadJob=task;
        const notify=progress=>chrome.runtime.sendMessage({type:'camp168:loading',id,...progress}).catch(()=>{});
        // A slow feed can run longer than an idle worker lifetime. Keep the
        // verified task in contact while the reader is awaiting more rows.
        const heartbeat=setInterval(()=>notify({}),12000);
        try {
          const data=await globalThis.expandDrawPost(document,url,{signal:task.controller.signal,
            onProgress:({loaded,expected,phase})=>notify({loaded,expected,phase})});
          return {data};
        } catch(error) { return {error:error.message}; }
        finally {
          clearInterval(heartbeat);
          if (globalThis.camp168ReadJob===task) delete globalThis.camp168ReadJob;
        }
      }
    });
    return snapshot?.result;
  } finally {
    job.view.reading=false;
    delete job.view.progress;
  }
}

async function send(job,data,body,portraits) {
  show(job,'正在確認小工具是否開啟接收…');
  try {
    const receiver=await local('/status','{}',{'X-Camp168':'check/'+chrome.runtime.getManifest().version});
    if (receiver?.service!==service || receiver.state!=='waiting') throw new Error();
    if ((receiver.platform ?? 'fb')!==job.post.platform) {
      if (!job.stopped) show(job,'請在小工具切到「'+(job.post.platform==='ig'?'Instagram':'Facebook')+'」的「免金鑰」，再點一次插件。','error');
      return;
    }
  } catch { if (!job.stopped) show(job,receiverHint,'error'); return; }
  if (job.stopped || job!==current) return;
  const confirmed=await stillCurrent(job.post,data);
  if (job.stopped || job!==current) return;
  if (confirmed==='count') return show(job,'送出前留言筆數已變動，沒有送出。','error');
  if (!confirmed) return urlError(job);
  show(job,'正在傳送留言…');
  // From here an uncertain result must never cause a second upload.
  job.attempted=true;
  let result;
  try {
    result=await local(portraits.length?'/roster?avatars=1':'/roster',body);
    if (result?.ok!==true) throw new Error();
  } catch {
    return show(job,'無法確認是否送達，已停止傳送。請先查看小工具的名單。','error');
  }
  if (!portraits.length || !/^[a-f0-9]{32}$/.test(result.avatarSession))
    return show(job,'已送達。請回到小工具核對名單。','success');
  show(job,'名單已送達，頭像會在背景分批傳送。','success');
  const session=avatarJob=result.avatarSession;
  try { await deliverPortraits(session,portraits,job.post.platform); }
  catch { /* A missing image cannot invalidate an accepted roster. */ }
  finally { if (avatarJob===session) avatarJob=''; }
}

async function receivePost(job) {
  const post=job.post;
  if (!post) return urlError(job,'請在 www.facebook.com 或 www.instagram.com 開啟單篇貼文，再按「重試」。');
  const ig=post.platform==='ig';
  show(job,'正在讀取留言…');
  let snapshot;
  try { snapshot=await read(job); }
  catch { if (!job.stopped) urlError(job); return; }
  if (job.stopped || job!==current) return;
  if (!snapshot) return urlError(job);
  if (snapshot.error) {
    if (/貼文已變更|不同的貼文|多篇貼文|單篇貼文/.test(snapshot.error)) return urlError(job,snapshot.error);
    return show(job,snapshot.error,'error');
  }
  const {data}=snapshot;
  job.collection=data?.collection;
  if (data?.schema!==(ig?igSchema:service) || !Array.isArray(data.comments)) throw new Error();
  const count=data.comments.length;
  if (!checkLinks(data,post)) return urlError(job,'留言連結與貼文網址不符，沒有送出。請確認貼文後按「重試」。');
  const excluded=data.comments.filter(row=>row.byPage).length;
  job.view.counts={name:data.pageName||new URL(post.url).pathname.split('/')[1],count,excluded,expected:data.expected};
  if (ig && data.completion!=='exhausted') return show(job,'Instagram 留言尚未展開完畢，沒有送出。','error');
  if (!Number.isSafeInteger(data.expected) || count!==data.expected)
    return show(job,'無法核對完整留言筆數，沒有送出。','error');
  if (excluded===count) return show(job,'排除'+(ig?'發文者':'粉專')+'後，這篇貼文沒有可抽的留言。','error');
  // Keep signed CDN links entirely inside the extension. One photo per
  // canonical profile, linked by an exact comment id, never a display name.
  const profiles = new Map();
  const owner = (ig ? data.pageName : new URL(data.postUrl).pathname.split('/')[1]).toLowerCase();
  let urlBytes = 0;
  const comments = data.comments.map(({avatarUrl,...row}) => {
    const match = /^https:\/\/www\.facebook\.com\/(?:profile\.php\?id=(\d{1,30})|([a-z0-9][a-z0-9._-]{0,99})\/?)$/i.exec(row.profileUrl);
    const profile = (ig ? row.name : match?.[1] || match?.[2] || '').toLowerCase();
    if (!row.byPage && profile !== owner && typeof avatarUrl === 'string' && avatarUrl.length <= 4096 &&
        profile && !profiles.has(profile) && urlBytes + avatarUrl.length <= 4*1024*1024) {
      profiles.set(profile,{id:row.id,url:avatarUrl});
      urlBytes += avatarUrl.length;
    }
    return row;
  });
  const body = JSON.stringify({...data,comments});
  if (count > 20000 || new Blob([body]).size > 8 * 1024 * 1024)
    return show(job,'這篇貼文的留言超過本機接收上限。','error');
  await send(job,data,body,[...profiles.values()]);
}

async function openPopup() {
  const post=await currentPost();
  const previous=current;
  const same=post && previous?.post?.tabId===post.tabId && previous.post.url===post.url;
  // Reopening a popup observes the existing task. Keep its final receipt in
  // memory for this document to cover a lost acknowledgement as well.
  if (same && !previous.stopped && (previous.running || previous.attempted))
    return viewOf(previous);
  if (previous?.running && !same) stop(previous,changed,true);
  const job=current={id:++serial,post,running:true,view:{platform:post?.platform,text:'正在核對貼文網址…'}};
  receivePost(job).catch(()=>{
    if (!job.stopped) show(job,'無法讀取這篇貼文，沒有送出。請確認已登入 '+(post?.platform==='ig'?'Instagram':'Facebook')+'。','error');
  }).finally(()=>{ job.running=false; });
  return viewOf(job);
}

function leaveTab(tabId) {
  const job=current;
  if (job?.post?.tabId!==tabId) return;
  if (job.attempted) current=undefined;
  else stop(job,changed,true);
}
chrome.tabs.onRemoved.addListener(leaveTab);
chrome.tabs.onUpdated.addListener((tabId,change)=>{
  if (change.status==='loading') leaveTab(tabId);
});
chrome.tabs.onActivated.addListener(({tabId,windowId})=>{
  const job=current;
  if (job?.post?.windowId===windowId && job.post.tabId!==tabId) stop(job,changed,true);
});

chrome.runtime.onMessage.addListener((message,sender,reply)=>{
  if (sender.id!==chrome.runtime.id) return;
  if (message?.type==='camp168:loading') {
    const job=current;
    if (!job?.view.reading || job.stopped || message.id!==job.id ||
        sender.tab?.id!==job.post.tabId || sender.documentId!==job.post.documentId) return;
    const {loaded,expected,phase}=message;
    if (typeof phase==='string' && Number.isInteger(loaded)) {
      job.view.progress={loaded,expected};
      const total=job.post.platform==='ig'?'':' / '+(expected||'？');
      show(job,phase+' · '+loaded+total+' 則。請保留貼文分頁，不用自己捲動。');
    }
    reply({ok:true});
    return;
  }
  if (sender.url!==chrome.runtime.getURL('popup.html')) return;
  if (message?.type==='camp168:popup') {
    void announce();
    openPopup().then(reply,()=>reply({ok:false}));
    return true;
  }
  if (message?.type!=='camp168:state' && message?.type!=='camp168:stop') return;
  if (!current || current.id!==message.id) { reply({ok:false}); return; }
  if (message.type==='camp168:stop') stop(current,'已停止讀取。');
  reply(viewOf(current));
});
