'use strict';

const $ = id => document.getElementById(id);
const service = 'camp168-facebook-v1';
const activate = '請切回小工具「留言抽獎」→「免金鑰」，會自動接收。若已手動停止，請按「重新接收」。';
const changed = '貼文已變更或網址不符，沒有送出。請確認貼文後按「重試」。';

function say(text, style = '') {
  $('status').className = style;
  $('status').textContent = text;
}

async function currentPost() {
  const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
  if (!tab?.url || !Number.isInteger(tab.id)) return null;
  let u;
  try { u = new URL(tab.url); } catch { return null; }
  if (u.origin !== 'https://www.facebook.com' || u.username || u.password ||
      !/^\/[a-z\d][a-z\d._-]{0,99}\/posts\/(?:\d{1,30}|pfbid[a-z\d_-]{1,170})\/?$/i.test(u.pathname) ||
      /^\/(?:groups|me|login|logout|home|settings|messages|help|checkpoint|posts|photos?|watch|stories|reel|videos?|share|events|marketplace|notifications|friends|search|dialog|permalink|hashtag|[^/]+\.php)\//i.test(u.pathname)) return null;
  return {tabId:tab.id, url:u.origin + u.pathname};
}

// Only the top document in the user-selected tab. Never follow navigation
// between injecting the isolated-world reader and reading the post.
async function read(post) {
  const [script] = await chrome.scripting.executeScript({
    target:{tabId:post.tabId}, files:['reader.js']
  });
  if (!script?.documentId) throw new Error();
  post.documentId = script.documentId;
  const target = {tabId:post.tabId, documentIds:[script.documentId]};
  const update = (message,sender) => {
    if (message?.type !== 'camp168:loading' || sender.tab?.id !== post.tabId ||
        sender.documentId !== script.documentId) return;
    const {loaded,expected,phase} = message;
    if (expected) {
      $('progress').max = expected;
      $('progress').value = loaded;
    }
    say(phase + ' · ' + loaded + ' / ' + (expected || '？') + ' 則。請保留貼文分頁，不用自己捲動。');
  };
  chrome.runtime.onMessage.addListener(update);
  $('stop').hidden = false;
  $('stop').disabled = false;
  $('stop').onclick = async () => {
    $('stop').disabled = true;
    try {
      await chrome.scripting.executeScript({target,args:[post.url],func:url=>{
        const job = globalThis.camp168ReadJob;
        if (job?.url === url) job.controller.abort();
      }});
    } catch { say(changed,'error'); }
  };
  try {
    const [snapshot] = await chrome.scripting.executeScript({
      target,args:[post.url],
      func: async url => {
        if (location.origin + location.pathname !== url) return null;
        // Keep one task in this tab's isolated extension world. Reopening
        // the popup joins a running read rather than starting a second one.
        let job = globalThis.camp168ReadJob;
        if (job?.url !== url || job.controller.signal.aborted) {
          job?.controller.abort();
          job = {url,controller:new AbortController()};
          globalThis.camp168ReadJob = job;
          const onProgress = ({loaded,expected,phase}) => {
            job.progress={type:'camp168:loading',loaded,expected,phase};
            chrome.runtime.sendMessage(job.progress).catch(()=>{});
          };
          job.task = globalThis.expandDrawPost(document,url,{signal:job.controller.signal,onProgress})
            .then(data=>({data}),e=>({error:e.message}))
            .finally(()=>{ if(globalThis.camp168ReadJob===job) delete globalThis.camp168ReadJob; });
        } else if (job.progress) chrome.runtime.sendMessage(job.progress).catch(()=>{});
        return await job.task;
      }
    });
    return snapshot?.result;
  } finally {
    chrome.runtime.onMessage.removeListener(update);
    $('stop').onclick=null;
    $('stop').hidden=true;
    $('progress').hidden=true;
  }
}

async function local(path, body, headers = {}) {
  const response = await fetch('http://127.0.0.1:18789' + path,{
    method:'POST', credentials:'omit', cache:'no-store', redirect:'error', referrerPolicy:'no-referrer',
    headers:{'Content-Type':'application/json', ...headers}, body, signal:AbortSignal.timeout(8000)
  });
  if (!response.ok) throw new Error();
  return response.json();
}

function urlError(message = changed) {
  $('progress').hidden = true;
  $('retry').hidden = false;
  say(message,'error');
}

// Match every timestamp to one canonical post. Re-check the selected
// document after the local status request, immediately before delivery.
function checkLinks(data) {
  const source = data.postUrl;
  if (typeof source !== 'string' || !/^https:\/\/www\.facebook\.com\/[a-z0-9][a-z0-9._-]{0,99}\/posts\/(?:\d{1,30}|pfbid[a-z0-9_-]{1,170})$/i.test(source)) return false;
  const ids = new Set();
  for (const row of data.comments) {
    if (!row || typeof row.id !== 'string' || !/^\d{1,30}$/.test(row.id) || ids.has(row.id) ||
        row.commentUrl !== source + '?comment_id=' + row.id) return false;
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

async function send(post, data, body) {
  say('正在確認小工具是否開啟接收…');
  try {
    const receiver = await local('/status','{}',{'X-Camp168':'check'});
    if (receiver?.service !== service || receiver.state !== 'waiting') throw new Error();
  } catch { return say(activate,'error'); }
  const confirmed = await stillCurrent(post,data);
  if (confirmed === 'count') return say('送出前留言筆數已變動，沒有送出。','error');
  if (!confirmed) return urlError();
  say('正在傳送留言…');
  try {
    const result = await local('/roster',body);
    if (result?.ok !== true) throw new Error();
    say('已送達。請回到小工具核對名單。','success');
  } catch {
    // No blind retry: the desktop may have accepted the first request.
    say('無法確認是否送達，已停止傳送。請先查看小工具的名單。','error');
  }
}

async function receivePost() {
  $('retry').hidden = true;
  $('page-name').textContent = '';
  $('counts').hidden = true;
  $('progress').removeAttribute('value');
  $('progress').hidden = false;
  say('正在核對貼文網址…');
  const post = await currentPost();
  if (!post) return urlError('請在 www.facebook.com 開啟粉專的單篇貼文，再按「重試」。');
  say('正在讀取留言…');
  const snapshot = await read(post);
  if (!snapshot) return urlError();
  if (snapshot.error) {
    if (/貼文已變更|不同的貼文|多篇貼文|單篇貼文/.test(snapshot.error)) return urlError();
    return say(snapshot.error,'error');
  }
  const {data} = snapshot;
  if (data?.schema !== service || !Array.isArray(data.comments)) throw new Error();
  const count = data.comments.length;
  const known = Number.isSafeInteger(data.expected) && data.expected >= 0;
  if (!checkLinks(data)) return urlError('留言連結與貼文網址不符，沒有送出。請確認貼文後按「重試」。');
  const excluded = data.comments.filter(row => row.byPage).length;
  $('page-name').textContent = data.pageName || new URL(post.url).pathname.split('/')[1];
  $('counts').hidden = false;
  $('total').textContent = count + ' / ' + (known ? data.expected : '？');
  $('excluded').textContent = excluded;
  $('eligible').textContent = count - excluded;
  if (!known || count !== data.expected) return say('無法核對完整留言筆數，沒有送出。','error');
  if (excluded === count) return say('排除粉專後，這篇貼文沒有可抽的留言。','error');
  const body = JSON.stringify(data);
  if (count > 20000 || new Blob([body]).size > 8 * 1024 * 1024)
    return say('這篇貼文的留言超過本機接收上限。','error');
  await send(post,data,body);
}

let running = false;
async function start() {
  if (running) return;
  running = true;
  try { await receivePost(); }
  catch {
    say('無法讀取這篇貼文，沒有送出。請確認已登入 Facebook。','error');
  } finally {
    $('progress').hidden = true;
    running = false;
  }
}
$('retry').onclick = start;
chrome.runtime.sendMessage({type:'camp168:popup'}).catch(()=>{});
void start();
