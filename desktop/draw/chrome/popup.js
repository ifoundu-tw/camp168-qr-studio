'use strict';

const $ = id => document.getElementById(id);
const service = 'camp168-facebook-v1';
const activate = '請切回小工具「留言抽獎」→「免金鑰」，會自動接收。若已手動停止，請按「重新接收」後再傳送。';
const changed = '貼文已變更。請重新開啟擴充功能。';

function say(text, style = '') {
  $('status').className = style;
  $('status').textContent = text;
}

async function currentPost() {
  const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
  if (!tab?.url || !Number.isInteger(tab.id)) return null;
  const u = new URL(tab.url);
  if (u.origin !== 'https://www.facebook.com' || u.username || u.password ||
      !/^\/[a-z\d][a-z\d._-]{0,99}\/posts\/(?:\d{1,30}|pfbid[a-z\d_-]{1,170})\/?$/i.test(u.pathname) ||
      /^\/(?:groups|me|login|logout|home|settings|messages|[^/]+\.php)\//i.test(u.pathname)) return null;
  return {tabId:tab.id, url:u.origin + u.pathname};
}

// Only the top document in the user-selected tab. Never follow navigation
// between injecting the isolated-world reader and reading the post.
async function read(post) {
  const [script] = await chrome.scripting.executeScript({
    target:{tabId:post.tabId}, files:['reader.js']
  });
  if (!script?.documentId) throw new Error();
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

async function send(post, body) {
  const button = $('send');
  if (button.disabled) return;
  button.disabled = true;
  say('正在確認小工具是否開啟接收…');
  try {
    const active = await currentPost();
    if (active?.tabId !== post.tabId || active.url !== post.url) return say(changed,'error');
    const receiver = await local('/status','{}',{'X-Camp168':'check'});
    if (receiver?.service !== service || receiver.state !== 'waiting') throw new Error();
  } catch {
    say(activate,'error');
    button.disabled = false;
    return;
  }
  say('正在傳送留言…');
  try {
    const result = await local('/roster',body);
    if (result?.ok !== true) throw new Error();
    button.textContent = '已傳送';
    button.onclick = null;
    say('已送達。請回到小工具核對名單。','success');
  } catch {
    say('無法確認是否送達。請先查看小工具的名單。若未收到，' + activate,'error');
    button.disabled = false;
  }
}

async function preview() {
  $('retry').hidden = true;
  $('counts').hidden = true;
  $('send').hidden = true;
  $('send').disabled = true;
  $('send').onclick = null;
  $('progress').removeAttribute('value');
  $('progress').hidden = false;
  say('正在讀取留言…');
  const post = await currentPost();
  if (!post) {
    $('progress').hidden = true;
    return say('請在 www.facebook.com 開啟粉專的單篇貼文，再使用這個功能。','error');
  }
  const snapshot = await read(post);
  if (!snapshot) return say(changed,'error');
  if (snapshot.error) {
    $('retry').hidden=false;
    return say(snapshot.error,'error');
  }
  const data = snapshot.data;
  if (data?.schema !== service || !Array.isArray(data.comments)) throw new Error();
  const count = data.comments.length;
  const excluded = data.comments.filter(row => row.byPage).length;
  const known = Number.isSafeInteger(data.expected) && data.expected >= 0;
  $('page-name').textContent = data.pageName || new URL(post.url).pathname.split('/')[1];
  $('counts').hidden = false;
  $('total').textContent = count + ' / ' + (known ? data.expected : '？');
  $('excluded').textContent = excluded;
  $('eligible').textContent = count - excluded;
  if (!known || count !== data.expected) {
    $('retry').hidden=false;
    return say(known ? '留言筆數不符，請重試。' : '無法核對留言總數，請重試。','error');
  }
  if (excluded === count) return say('排除粉專後，這篇貼文沒有可抽的留言。','error');
  const body = JSON.stringify(data);
  if (count > 20000 || new Blob([body]).size > 8 * 1024 * 1024)
    return say('這篇貼文的留言超過本機接收上限。','error');
  say('已核對所有留言。請確認小工具正在接收，再按傳送。');
  $('send').hidden = false;
  $('send').onclick = () => send(post,body);
  $('send').disabled = false;
}

function start() {
  preview().catch(() => {
    $('retry').hidden=false;
    $('progress').hidden=true;
    say('無法讀取這篇貼文。請確認已登入 Facebook，再按「重試」。','error');
  });
}
$('retry').onclick=start;
chrome.runtime.sendMessage({type:'camp168:popup'}).catch(()=>{});
start();
