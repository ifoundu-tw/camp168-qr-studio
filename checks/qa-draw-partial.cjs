'use strict';
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..');
const receiver=fs.readFileSync(root+'/desktop/draw/receiver.mjs','utf8');
const code=receiver.slice(receiver.indexOf('function validPartialCollection'),receiver.indexOf('function validAvatar'));
const ctx=vm.createContext({});vm.runInContext("const schema='camp168-facebook-v1',instagramSchema='camp168-instagram-v1';const instagramUser=/^[A-Za-z0-9._]{1,30}$/;"+code+';globalThis.validate=validRoster;',ctx);
const post='https://www.facebook.com/PartialQa/posts/200002';
const payload={schema:'camp168-facebook-v1',pageName:'PartialQa',postUrl:post,expected:423,
 comments:Array.from({length:423},(_,i)=>({id:String(1000000+i),name:'離線測試'+i,text:'合成留言',byPage:false,profileUrl:'https://www.facebook.com/partial.qa.'+i,commentUrl:post+'?comment_id='+String(1000000+i)})),
 collection:{partial:true,rawTotal:425,verifiedReplies:1,missing:1,reason:'stalled'}};
assert.equal(ctx.validate(payload,'fb'),true);
for(const change of [{missing:0},{rawTotal:426},{verifiedReplies:-1},{reason:'arbitrary'},{extra:true}])assert.equal(ctx.validate({...payload,collection:{...payload.collection,...change}},'fb'),false);
const full={...payload};delete full.collection;assert.equal(ctx.validate(full,'fb'),true);
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});
 try{
  const context=await browser.newContext({offline:true,serviceWorkers:'block'});const origin='https://draw.camp168-qr.local';
  await context.route('**/*',route=>{
   const u=new URL(route.request().url());if(u.origin!==origin)return route.abort();
   if(route.request().method()==='GET'){const file={'/':'index.html','/app.js':'app.js','/draw.css':'draw.css'}[u.pathname];return file?route.fulfill({path:root+'/desktop/draw/public/'+file}):route.fulfill({status:204});}
   if(u.pathname==='/meta-login/state')return route.fulfill({json:{configured:false,status:'idle',assets:[]}});
   if(u.pathname==='/chrome/close')return route.fulfill({json:{state:'idle'}});
   if(['/chrome/start','/chrome/poll'].includes(u.pathname))return route.fulfill({json:{state:'waiting',extensionReady:true,extensionVersion:'2026.12.21.4'}});
   return route.abort();
  });
  const page=await context.newPage();const errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.goto(origin+'/');await page.waitForFunction(()=>document.querySelector('main').dataset.chromeState==='connected');
  await page.evaluate(payload=>{stopReceiver();useChromePost(payload);render();},payload);
  assert.equal(await page.locator('#count').textContent(),'423');
  assert.equal(await page.locator('#partial-warning').isVisible(),true);
  assert.match(await page.locator('#partial-warning').textContent(),/已匯入 423.*已核對 1.*總數 425.*仍缺 1/);
  assert.equal(await page.evaluate(()=>active().source.collection.missing),1);
  const rejected=await page.evaluate(payload=>{try{useChromePost({...payload,collection:{...payload.collection,missing:0}});return false;}catch{return true;}},payload);assert(rejected);
  await page.evaluate(full=>{useChromePost(full);render();},full);
  assert.equal(await page.locator('#partial-warning').isVisible(),false);
  assert.deepEqual(errors,[]);
  console.log(JSON.stringify({passed:true,receivedTop:423,verifiedReply:1,raw:425,missing:1,invalidMetadataRejected:true,fullImportClearsWarning:true,liveDataUsed:false}));
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});