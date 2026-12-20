'use strict';
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const vm=require('node:vm');
const {execFile}=require('node:child_process');
const {promisify}=require('node:util');
const {pathToFileURL}=require('node:url');
const test=require('node:test');
const run=promisify(execFile),root=path.resolve(__dirname,'..');

test('hot readiness includes LST and safely restores its navigation',()=>{
  let ready;
  const buttons=['codes','lst'].map(category=>({dataset:{category},value:category==='codes',
    getAttribute(){return String(this.value)},closest(){return null},click(){for(const button of buttons)button.value=button===this;}}));
  const context={location:{origin:'https://camp168-qr.local'},document:{currentScript:{dataset:{}},
    addEventListener(name,callback){if(name==='DOMContentLoaded')ready=callback;},querySelectorAll(){return buttons;}},
    chrome:{webview:{}},URL,Set,Map,JSON};
  context.window=context;vm.createContext(context);
  vm.runInContext(fs.readFileSync(path.join(root,'dist/studio-hot.js'),'utf8'),context);
  const hot=context.CampStudioHot;
  for(const name of ['codes','momo','split','convert','desktop'])hot.mounted(name);
  ready();assert.equal(hot.ready,false);hot.mounted('lst');assert.equal(hot.ready,true);
  hot.restoreTabs(['/lst/////']);assert.equal(buttons[1].value,true);
  assert.deepEqual(Array.from(hot.navigation()),['/lst/////']);
  hot.restoreTabs(['javascript:forbidden']);assert.equal(buttons[1].value,true);
});

const fixture=String.raw`
(async()=>{
 const check=(value,message)=>{if(!value)throw new Error(message)};
 const tick=()=>new Promise(resolve=>setTimeout(resolve,0));
 const wait=async(test,message)=>{const end=Date.now()+2500;while(!test()){if(Date.now()>end)throw new Error(message);await tick()}};
 try{
  const $=id=>document.getElementById(id),calls=[];
  const category=document.querySelector('[data-category=lst]');category.addEventListener('click',()=>{$('lstTool').hidden=false});
  let held,release,settingsHeld,releaseSettings,rejectSettings,scheduleHeld,releaseSchedule,stateHeld,releaseState;
  const state={code:'state',managed:true,available:true,health:{nativeState:'running',apiBuild:'v2.4.3',lastResult:'renewed',scheduleEnabled:true,scheduleLastCode:'outside-window'},diagnostics:{screen:'loggedin',renewal:'ready'}};
  let settings={code:'settings',name:'fixture-account',device:'A'.repeat(32),effectiveDevice:'A'.repeat(32),hasPassword:true,hasTotp:true,password:'forbidden-secret',totp:'forbidden-secret',schedule:{mode:'daily',start:'09:00',end:'19:00',advance:60,weekdays:[1,2,3,4,5]},api:{enabled:false,configured:false,address:'http://127.0.0.1:17844'}};
  const events=Array.from({length:12},(_,i)=>({utc:'2026-12-17T03:00:00Z',phase:i===0?'host.previous-session':'native.state',state:i===0?'unexpected-previous-end':'running',nativePid:100+i,apiKey:'forbidden-secret',password:'forbidden-secret',message:'<img src=x onerror=alert(1)>',exceptionType:'System.'+'Fixture.'.repeat(8)}));
  const count=action=>calls.filter(x=>x.action===action).length;
  async function request(action,args){calls.push({action,args});
   if(action==='lstState')return stateHeld||structuredClone(state);
   if(action==='lstGetSettings')return settingsHeld||structuredClone(settings);
   if(action==='lstGetSchedule')return scheduleHeld||{code:'settings',schedule:structuredClone(settings.schedule)};
   if(action==='lstSaveLogin'){settings={...settings,name:args.account,device:args.device,hasPassword:settings.hasPassword||Boolean(args.password),hasTotp:settings.hasTotp||Boolean(args.totp)};return structuredClone(settings)}
   if(action==='lstSaveSchedule'){settings.schedule={mode:args.mode,start:args.start,end:args.end,advance:args.advance,weekdays:args.weekdays,enabled:args.enabled};return structuredClone(settings)}
   if(action==='lstApiStatus')return {code:'ready',...settings.api};
   if(action==='lstApiGenerate'){settings.api={...settings.api,enabled:true,configured:true};return {code:'generated',...settings.api}}
   if(action==='lstApiCopy')return {code:'copied',...settings.api,key:'forbidden-secret'};
   if(action==='lstApiRevoke'){settings.api={...settings.api,enabled:false,configured:false};return {code:'revoked',...settings.api}}
   if(action==='lstEvents')return {code:'events',available:true,events};
   if(action==='lstEnsure'&&held)return held;
   return {code:action==='lstRefresh'?'frontend-updated':action==='lstReload'?'accepted':'renewed'};
  }
  const api=CampLst.init(true,request);check(api===CampLst.init(true,request),'Duplicate initialization');
  check(calls.length===0,'Hidden page queried or authenticated automatically');
  category.click();await wait(()=>count('lstState')===1&&$('lstSession').textContent==='已登入','Initial state missing');
  check(count('lstGetSettings')===0&&count('lstEnsure')===0,'Opening control revealed settings or authenticated');
  check(!$('lstOpen')&&!$('lstChoose')&&!$('lstEntry')&&!$('lstKey'),'External entry or external API connection setting remains');
  check($('lstSchedule').textContent.includes('時段外'),'Schedule state omitted');
  await api.select('login');check(count('lstGetSettings')===1,'Settings should load only on explicit page');
  check($('lstAccount').value==='fixture-account'&&$('lstPassword').value===''&&$('lstTotp').value==='','Saved login not safely restored');
  check($('lstPassword').placeholder.includes('已儲存')&&$('lstTotp').placeholder.includes('已儲存'),'Stored secret state omitted');
  settingsHeld=new Promise(resolve=>releaseSettings=resolve);
  $('lstAccount').value='temporary-display';
  const cachedOpening=api.select('login'),duplicateOpening=api.select('login');
  check($('lstAccount').value==='fixture-account'&&!$('lstLoginMessage').textContent.includes('正在讀取'),'Cached login was not shown synchronously');
  await tick();check(count('lstGetSettings')===2,'Concurrent login loads were not merged');
  releaseSettings(structuredClone(settings));await Promise.all([cachedOpening,duplicateOpening]);settingsHeld=null;
  $('lstAccount').value='fixture-edited';$('lstAccount').dispatchEvent(new Event('input',{bubbles:true}));
  $('lstPassword').value='fixture-password';$('lstTotp').value='fixture-totp';
  await api.refresh();check($('lstAccount').value==='fixture-edited'&&$('lstPassword').value==='fixture-password','Polling overwrote login draft');
  await api.select('control');await api.select('login');check(count('lstGetSettings')===2&&$('lstTotp').value==='fixture-totp','Reopening overwrote draft');
  $('lstLoginForm').dispatchEvent(new Event('submit',{cancelable:true}));await wait(()=>!$('lstSaveLogin').disabled&&count('lstSaveLogin')===1,'Save login incomplete');
  const login=calls.find(x=>x.action==='lstSaveLogin').args;check(login.account==='fixture-edited'&&login.password==='fixture-password'&&login.totp==='fixture-totp','Save login route/payload');
  check($('lstPassword').value===''&&$('lstTotp').value===''&&$('lstAccount').value==='fixture-edited','Save must confirm fields and clear secret drafts');
  settingsHeld=new Promise(resolve=>releaseSettings=resolve);const opening=api.select('login');
  $('lstDevice').value='B'.repeat(32);$('lstDevice').dispatchEvent(new Event('input',{bubbles:true}));
  releaseSettings(structuredClone(settings));await opening;settingsHeld=null;
  check($('lstDevice').value==='B'.repeat(32),'Late settings load overwrote edited device');
  $('lstLoginForm').dispatchEvent(new Event('submit',{cancelable:true}));await wait(()=>!$('lstSaveLogin').disabled&&count('lstSaveLogin')===2,'Reusing secrets save incomplete');
  check(calls.filter(x=>x.action==='lstSaveLogin')[1].args.password===''&&calls.filter(x=>x.action==='lstSaveLogin')[1].args.totp==='','Blank secrets must preserve backend values');
  settingsHeld=new Promise((resolve,reject)=>{releaseSettings=resolve;rejectSettings=reject});
  const failingOpening=api.select('login');await tick();
  $('lstTotp').value='fixture-draft-totp';$('lstTotp').dispatchEvent(new Event('input',{bubbles:true}));
  rejectSettings(new Error('fixture failure'));await failingOpening;settingsHeld=null;
  check($('lstTotp').value==='fixture-draft-totp'&&$('lstLoginMessage').textContent.includes('尚未儲存'),'Late failure overwrote login draft status');
  $('lstTotp').value='';$('lstLoginForm').dispatchEvent(new Event('submit',{cancelable:true}));await wait(()=>!$('lstSaveLogin').disabled&&count('lstSaveLogin')===3,'Saving after failed sync incomplete');
  settingsHeld=new Promise(resolve=>releaseSettings=resolve);
  const staleOpening=api.select('login');await tick();const staleSettings=structuredClone(settings);
  $('lstAccount').value='fixture-new-save';$('lstAccount').dispatchEvent(new Event('input',{bubbles:true}));
  $('lstLoginForm').dispatchEvent(new Event('submit',{cancelable:true}));await wait(()=>!$('lstSaveLogin').disabled&&count('lstSaveLogin')===4,'Save during background sync incomplete');
  releaseSettings(staleSettings);await staleOpening;settingsHeld=null;
  check($('lstAccount').value==='fixture-new-save','Read started before save overwrote its result');
  const beforeScheduleLoginReads=count('lstGetSettings');
  scheduleHeld=new Promise(resolve=>releaseSchedule=resolve);
  const scheduleOpening=api.select('schedule');await tick();
  check(count('lstGetSchedule')===1&&count('lstGetSettings')===beforeScheduleLoginReads,'Schedule still waits for native login settings');
  releaseSchedule({code:'settings',schedule:structuredClone(settings.schedule)});await scheduleOpening;scheduleHeld=null;
  scheduleHeld=new Promise(resolve=>releaseSchedule=resolve);$('lstStart').value='temporary-display';
  const cachedSchedule=api.select('schedule'),duplicateSchedule=api.select('schedule');
  check($('lstStart').value==='09:00'&&!$('lstScheduleMessage').textContent.includes('正在讀取'),'Cached schedule was not shown synchronously');
  await tick();check(count('lstGetSchedule')===2,'Concurrent schedule loads were not merged');
  releaseSchedule({code:'settings',schedule:structuredClone(settings.schedule)});await Promise.all([cachedSchedule,duplicateSchedule]);scheduleHeld=null;
  await api.select('schedule');$('lstAdvance').value='42';$('lstStart').value='22:00';$('lstEnd').value='06:00';
  for(const day of document.querySelectorAll('[data-lst-weekday]'))day.checked=[1,4].includes(Number(day.dataset.lstWeekday));
  $('lstScheduleEnabled').checked=true;$('lstAdvance').dispatchEvent(new Event('input',{bubbles:true}));
  await api.refresh();check($('lstAdvance').value==='42'&&$('lstStart').value==='22:00','Polling overwrote schedule draft');
  stateHeld=new Promise(resolve=>releaseState=resolve);const beforeSaveStateReads=count('lstState');
  $('lstScheduleForm').dispatchEvent(new Event('submit',{cancelable:true}));await wait(()=>!$('lstSaveSchedule').disabled&&count('lstSaveSchedule')===1,'Save schedule incomplete');
  check(count('lstState')===beforeSaveStateReads+1&&$('lstScheduleMessage').textContent==='續約設定已儲存。','Save must release controls before background diagnostics returns');
  releaseState(structuredClone(state));stateHeld=null;await tick();
  const schedule=calls.find(x=>x.action==='lstSaveSchedule').args;
  check(schedule.enabled&&schedule.advance===42&&schedule.start==='22:00'&&schedule.end==='06:00'&&JSON.stringify(schedule.weekdays)==='[1,4]','Schedule payload not preserved');
  $('lstAdvance').value='61';$('lstScheduleForm').dispatchEvent(new Event('submit',{cancelable:true}));await tick();check(count('lstSaveSchedule')===1,'Invalid lead submitted');$('lstAdvance').value='42';
  await api.select('api');check(count('lstApiStatus')===1&&$('lstApiCopy').disabled,'API page should read native managed API status');
  $('lstApiGenerate').click();await wait(()=>!$('lstApiCopy').disabled&&count('lstApiGenerate')===1,'API generation incomplete');
  $('lstApiCopy').click();await wait(()=>!$('lstApiCopy').disabled&&count('lstApiCopy')===1,'API copy incomplete');
  check(!$('lstApiAddress').textContent.includes('forbidden-secret'),'API secret rendered');
  $('lstApiRevoke').click();check(count('lstApiRevoke')===0&&!$('lstApiConfirm').hidden,'Revocation needs explicit confirmation');
  $('lstApiCancelRevoke').click();check($('lstApiConfirm').hidden&&count('lstApiRevoke')===0,'Revocation cancellation mutated state');
  $('lstApiRevoke').click();$('lstApiConfirmRevoke').click();await wait(()=>count('lstApiRevoke')===1&&!$('lstApiGenerate').disabled,'API revocation incomplete');
  await api.select('control');held=new Promise(resolve=>release=resolve);$('lstEnsure').click();$('lstEnsure').click();await tick();
  check(count('lstEnsure')===1,'Duplicate authorization sent');release({code:'renewed'});await wait(()=>!$('lstEnsure').disabled,'Priority operation incomplete');held=null;
  for(const id of ['lstRenew','lstRefresh','lstReload']){$(id).click();await wait(()=>count(id)===1&&!$(id).disabled,'Control route '+id)}
  state.diagnostics.screen='pending';await api.refresh();check($('lstSession').textContent==='等待裝置審核','Pending state not visible');
  state.diagnostics.screen='enroll';await api.refresh();check($('lstSession').textContent==='需要設定驗證器','Enrollment state not visible');
  state.diagnostics.screen='loggedin';await api.refresh();
  check(!document.querySelector('input[inputmode=numeric]'),'OTP input or preview should not be added');
  await api.select('events');const size=innerHeight<600?1:2;
  check($('lstEvents').children.length===size&&$('lstEventsPage').textContent==='1 / '+Math.ceil(12/size),'Log pagination');
  check($('lstEvents').textContent.includes('前次未寫入正常結束')&&!$('lstEvents').textContent.includes('forbidden-secret')&&!$('lstEvents').querySelector('img'),'Unsafe journal rendering');
  $('lstEventsNext').click();check($('lstEventsPage').textContent==='2 / '+Math.ceil(12/size),'Log next page');
  const measures=[];
  for(const name of ['control','login','schedule','api','events']){
   await api.select(name);await tick();const panel=document.querySelector('[data-lst-panel='+name+']');
   check(document.documentElement.scrollWidth<=innerWidth&&document.documentElement.scrollHeight<=innerHeight,'Document overflows');
   const controls=[...panel.querySelectorAll('button,input,select')].filter(el=>el.getBoundingClientRect().width>0);
   for(const control of controls){control.scrollIntoView({block:'nearest'});const rect=control.getBoundingClientRect();check(rect.left>=0&&rect.right<=innerWidth+1&&rect.top>=0&&rect.bottom<=innerHeight+1,'Unreachable control '+control.id)}
   measures.push({name,scroll:panel.scrollHeight>panel.clientHeight,width:panel.clientWidth,height:panel.clientHeight});
  }
  check(count('lstConfigure')===0&&count('lstChoose')===0&&count('lstOpen')===0,'Old external integration action remains');
  check(!document.body.textContent.includes('forbidden-secret')&&!document.body.textContent.includes('fixture-password')&&!document.body.textContent.includes('fixture-totp'),'Secret rendered outside inputs');
  api.dispose();const before=calls.length;category.click();await tick();check(calls.length===before,'Old handlers remain after disposal');
  parent.postMessage({ok:true,width:innerWidth,height:innerHeight,measures},'*');
 }catch(error){parent.postMessage({ok:false,error:error.message,width:innerWidth,height:innerHeight},'*')}
})();`;

test('isolated LST UI uses explicit actions, paginates logs and fits desktop windows',{timeout:30000},async t=>{
  const browser=[process.env.LST_LAYOUT_BROWSER,'C:/Program Files/Google/Chrome/Application/chrome.exe',
   'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'].filter(Boolean).find(fs.existsSync);
  assert.ok(browser,'Installed headless browser required');
  const directory=fs.mkdtempSync(path.join(__dirname,'.lst-ui-'));
  t.after(()=>{assert.equal(path.dirname(fs.realpathSync(directory)),fs.realpathSync(__dirname));fs.rmSync(directory,{recursive:true,force:true,maxRetries:3});});
  const source=fs.readFileSync(path.join(root,'dist/index.html'),'utf8');
  const section=source.match(/<section id="lstTool"[\s\S]*?<\/section>/)[0];
  const nav=source.match(/<nav class="category-switcher"[\s\S]*?<\/nav>/)[0];
  fs.writeFileSync(path.join(directory,'fixture.html'),'<!doctype html><meta charset="utf-8"><link rel="stylesheet" href="style.css"><link rel="stylesheet" href="lst.css">'+
    '<header class="top"><div class="top-inner wrap">隔離測試</div></header><main class="wrap app-shell">'+nav+section+'</main><script src="lst.js"></script><script src="fixture.js"></script>');
  for(const file of ['style.css','lst.css','lst.js'])fs.copyFileSync(path.join(root,'dist',file),path.join(directory,file));
  fs.writeFileSync(path.join(directory,'fixture.js'),fixture);
  const sizes=[[1000,760],[600,650],[370,490]];
  const reports=[];
  for(const [width,height] of sizes){
    fs.writeFileSync(path.join(directory,'index.html'),'<!doctype html><meta charset="utf-8"><pre id="reports"></pre><script>addEventListener("message",e=>{document.getElementById("reports").textContent=JSON.stringify([e.data])})</script><iframe src="fixture.html" width="'+width+'" height="'+height+'"></iframe>');
    const {stdout}=await run(browser,['--headless=new','--disable-gpu','--disable-background-networking','--disable-component-update','--disable-extensions','--disable-sync','--no-first-run','--no-default-browser-check',
      '--window-size=1300,1000','--timeout=15000','--virtual-time-budget=10000','--user-data-dir='+path.join(directory,'profile-'+width),'--dump-dom',pathToFileURL(path.join(directory,'index.html')).href],{windowsHide:true,timeout:24000,maxBuffer:1024*1024});
    const match=stdout.match(/<pre id="reports">([^<]+)<\/pre>/);assert.ok(match,'No isolated UI result for '+width);
    const result=JSON.parse(match[1].replaceAll('&amp;','&').replaceAll('&lt;','<').replaceAll('&gt;','>'));
    assert.equal(result.length,1,JSON.stringify(result));reports.push(result[0]);
  }
  for(const report of reports){assert.equal(report.ok,true,JSON.stringify(report));if(report.width>=600)assert.ok(report.measures.every(x=>!x.scroll),JSON.stringify(report));}
  t.diagnostic(JSON.stringify(reports));
});
