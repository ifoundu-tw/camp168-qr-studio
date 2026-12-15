'use strict';

// The popup is only a readout. Closing it never aborts or restarts an import.
const $=id=>document.getElementById(id);
let currentId;
let timer;
let revision=0;
function render(view) {
  $('platform').textContent=view.platform==='ig'?'Instagram':view.platform==='fb'?'Facebook':'FB／IG';
  $('excluded-label').textContent=view.platform==='fb'?'排除粉專':'排除發文者';
  $('status').className=view.style || '';
  $('status').textContent=view.text;
  $('retry').hidden=!view.retry;
  $('stop').hidden=!view.reading || Boolean(view.style);
  $('stop').disabled=false;
  $('progress').hidden=Boolean(view.style) || Boolean(view.counts);
  if (view.progress?.expected) {
    $('progress').max=view.progress.expected;
    $('progress').value=view.progress.loaded;
  } else $('progress').removeAttribute('value');
  const counts=view.counts;
  $('counts').hidden=!counts;
  $('page-name').textContent=counts?.name || '';
  if (counts) {
    $('total-label').textContent=view.platform==='ig'?'已展開留言':'已讀取 / 總數';
    $('total').textContent=view.platform==='ig'?String(counts.count):counts.count+' / '+(counts.expected ?? '？');
    $('excluded').textContent=counts.excluded;
    $('eligible').textContent=counts.count-counts.excluded;
  }
}

async function request(type) {
  const turn=++revision;
  clearTimeout(timer);
  const missingWorker=()=>{
    if (turn!==revision) return;
    revision++;
    render({style:'error',text:'無法連上新版擴充功能。請先查看小工具的名單，再到 chrome://extensions/ 找到「美工必備小工具 · 留言抽獎」，按「重新載入」。'});
  };
  timer=setTimeout(missingWorker,6000);
  try {
    const message=type==='camp168:popup'?{type}:{type,id:currentId};
    const view=await chrome.runtime.sendMessage(message);
    if (turn!==revision) return;
    clearTimeout(timer);
    if (view?.ok!==true || !Number.isSafeInteger(view.id) || !view.text || typeof view.text!=='string')
      return missingWorker();
    currentId=view.id;
    render(view);
    if (!view.style) timer=setTimeout(()=>request('camp168:state'),200);
  } catch {
    if (turn===revision) { clearTimeout(timer); missingWorker(); }
  }
}
function start() {
  render({text:'正在核對貼文網址…'});
  void request('camp168:popup');
}
$('retry').onclick=start;
$('stop').onclick=()=>{
  $('stop').disabled=true;
  void request('camp168:stop');
};
start();
