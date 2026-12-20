'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const {pathToFileURL}=require('node:url'),{execFile}=require('node:child_process'),{promisify}=require('node:util');
const run=promisify(execFile),root=path.resolve(__dirname,'..');
(async()=>{
 const directory=fs.mkdtempSync(path.join(__dirname,'.studio-mount-'));
 try{
  const hot=fs.readFileSync(path.join(root,'dist/studio-hot.js'),'utf8').replace("if (location.origin !== 'https://camp168-qr.local') return;",'')
   .replace('mounted.add(name);','mounted.add(name); (globalThis.fixtureMounts ||= []).push(name);');
  const setup=`globalThis.fixtureErrors=[];addEventListener('error',e=>fixtureErrors.push(e.message));addEventListener('unhandledrejection',e=>fixtureErrors.push(String(e.reason)));globalThis.camp168SystemFonts=[];globalThis.camp168AppVersion='2026.12.17.4';const native=new EventTarget();native.postMessage=raw=>{const m=JSON.parse(raw);queueMicrotask(()=>native.dispatchEvent(new MessageEvent('message',{data:{id:m.id,value:m.action==='desktopState'?{enabled:false,groups:[],notice:''}:m.action==='studioUpdate'?{state:'idle',current:'2026.12.17.4'}:{}}})))};globalThis.chrome={webview:native};`;
  let html=fs.readFileSync(path.join(root,'dist/index.html'),'utf8').replace('<head>','<head><base href="'+pathToFileURL(path.join(root,'dist')+path.sep).href+'"><script>'+setup+'</script><script>'+hot+'</script>');
  html=html.replace('</body>','<pre id="fixtureReport"></pre><script>addEventListener("load",()=>{document.getElementById("fixtureReport").textContent=JSON.stringify({ready:CampStudioHot.ready,mounts:globalThis.fixtureMounts,errors:fixtureErrors})})</script></body>');
  fs.writeFileSync(path.join(directory,'index.html'),html);
  const {stdout}=await run('C:/Program Files/Google/Chrome/Application/chrome.exe',['--headless=new','--disable-gpu','--disable-background-networking','--disable-component-update','--disable-extensions','--disable-sync','--no-first-run','--no-default-browser-check','--virtual-time-budget=1000','--user-data-dir='+path.join(directory,'profile'),'--dump-dom',pathToFileURL(path.join(directory,'index.html')).href],{windowsHide:true,timeout:20000,maxBuffer:2*1024*1024});
  const match=stdout.match(/<pre id="fixtureReport">([^<]+)<\/pre>/);
  if(!match){fs.writeFileSync(path.join(__dirname,'mount-debug.html'),stdout);throw new Error('Full frontend did not report ready state');}
  const result=JSON.parse(match[1].replaceAll('&amp;','&').replaceAll('&lt;','<').replaceAll('&gt;','>'));
  console.log(JSON.stringify(result));assert.equal(result.ready,true);assert.deepEqual(result.errors,[]);
 }finally{assert.equal(path.dirname(fs.realpathSync(directory)),fs.realpathSync(__dirname));fs.rmSync(directory,{recursive:true,force:true,maxRetries:3});}
})().catch(error=>{console.error(error);process.exitCode=1});
