'use strict';
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('assert/strict');const {chromium}=require('playwright');
const source=path.resolve(process.argv[2]||path.join(__dirname,'../desktop/draw/public')),js=fs.readFileSync(source+'/app.js','utf8');
const extract=name=>{const match=js.match(new RegExp('function '+name+'\\([^\\n]*\\) \\{[\\s\\S]*?\\n\\}'));assert(match,name);return match[0];};
const ctx=vm.createContext({shuffled(){throw Error('Review must never re-draw');}});vm.runInContext(extract('allocateGroupSlots')+'\n'+extract('refreshGroupReview')+'\nthis.refresh=refreshGroupReview;',ctx);
const checks=[];
function invariant(draw){
 const pass=draw.rows.filter(r=>r.status==='pass'),pending=draw.rows.filter(r=>r.status==='pending');
 assert.equal(new Set(pass.map(r=>r.account)).size,pass.length);
 assert.equal(new Set([...pass,...pending].map(r=>r.account)).size,pass.length+pending.length);
 const rejected=new Set(draw.history.filter(a=>a.status==='fail').map(a=>a.row.account));assert(pending.every(r=>!rejected.has(r.account)));
 for(const group of draw.groups){assert(group.rows.filter(r=>['pending','pass'].includes(r.status)).length<=group.quantity);assert(group.rows.every(r=>r.groupId===group.id));}
}
function maxPending(draw){
 const locked=new Set(draw.history.map(a=>a.row.account));const available=[...new Set(draw.groups.flatMap(g=>g.rows.map(r=>r.account)))].filter(a=>!locked.has(a));
 const capacity=draw.groups.map(g=>g.quantity-g.rows.filter(r=>r.status==='pass').length);let best=0;
 function visit(i,count){if(i===available.length){best=Math.max(best,count);return;}visit(i+1,count);for(let g=0;g<draw.groups.length;g++)if(capacity[g]&&draw.groups[g].rows.some(r=>r.account===available[i])){capacity[g]--;visit(i+1,count+1);capacity[g]++;}}
 visit(0,0);return best;
}
for(let mask=0;mask<512;mask++){
 const draw={groups:Array.from({length:3},(_,g)=>({id:'g'+g,name:'Group'+g,quantity:1,rows:Array.from({length:3},(_,a)=>({account:'a'+a,groupId:'g'+g})).filter((r,a)=>mask&(1<<(g*3+a)))})),history:[],rows:[]};ctx.refresh(draw);
 for(let step=0;step<3;step++){
  invariant(draw);assert.equal(draw.rows.filter(r=>r.status==='pending').length,maxPending(draw));
  const row=draw.rows.find(r=>r.status==='pending');if(!row)break;
  const before=draw.rows.filter(r=>r.status==='pending');const action={row,status:(mask+step)%2?'pass':'fail',pending:before};draw.history.push(action);ctx.refresh(draw);invariant(draw);
  draw.history.pop();ctx.refresh(draw,before);assert.deepEqual(draw.rows.filter(r=>r.status==='pending'),before);draw.history.push(action);ctx.refresh(draw);
 }
 invariant(draw);assert.equal(draw.rows.filter(r=>r.status==='pending').length,maxPending(draw));
}
checks.push('512 overlapping graphs: maximal feasible candidates, global uniqueness, pass/fail and exact undo');
const origin='https://draw.camp168-qr.local',post='https://www.facebook.com/ReviewQa/posts/200002';
function payload(cities,perCity=12){const comments=[];let id=1000000;for(const [g,city] of cities.entries())for(let i=0;i<perCity;i++){const rowId=String(id++);comments.push({id:rowId,name:city+'測試'+i,text:city+' 合成留言',byPage:false,profileUrl:'https://www.facebook.com/review.qa.'+g+'.'+i,commentUrl:post+'?comment_id='+rowId});}if(cities.length>1){for(const city of cities.slice(0,2)){const rowId=String(id++);comments.push({id:rowId,name:'跨組測試',text:city+' 合成留言',byPage:false,profileUrl:'https://www.facebook.com/review.qa.shared',commentUrl:post+'?comment_id='+rowId});}}return {schema:'camp168-facebook-v1',pageName:'ReviewQa',postUrl:post,expected:comments.length,comments};}
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});
 try{
  const context=await browser.newContext({offline:true,serviceWorkers:'block'});const errors=[];
  await context.route('**/*',route=>{const req=route.request(),u=new URL(req.url());if(u.origin!==origin)return route.abort();if(req.method()==='GET'){const file={'/':'index.html','/app.js':'app.js','/draw.css':'draw.css'}[u.pathname];return file?route.fulfill({path:path.join(source,file)}):route.fulfill({status:204});}if(u.pathname==='/meta-login/state')return route.fulfill({json:{configured:false,status:'idle',assets:[]}});if(['/chrome/start','/chrome/poll','/chrome/close'].includes(u.pathname))return route.fulfill({json:{state:'waiting',extensionReady:true,extensionVersion:'2026.12.21.4'}});return route.abort();});
  const page=await context.newPage();page.on('pageerror',e=>errors.push(e.message));page.on('dialog',d=>d.accept());await page.goto(origin+'/');await page.waitForFunction(()=>document.querySelector('main').dataset.chromeState==='connected');
  await page.evaluate(()=>{const native=crypto.getRandomValues.bind(crypto);globalThis.randomCalls=0;crypto.getRandomValues=array=>{randomCalls++;return native(array);};});
  const setup=async(cities,quantity,perCity=12,flags={like:true,share:true},mode='groups')=>{
   await page.evaluate(({cities,quantity,data,flags,mode})=>{stopReceiver();$('award-page').hidden=true;main.hidden=false;platform='fb';state.fb=newActivity('account');methods.fb='free';chromeCheck='received';useChromePost(data);Object.assign(active(),{drawMode:mode,quantity:String(quantity),...flags,groups:cities.map((name,i)=>({id:'group-'+(i+1),name,keyword:name,quantity:String(quantity),prizeName:name+'獎品'}))});render();},{cities,quantity,data:payload(cities,perCity),flags,mode});
  };
  const snapshot=()=>page.evaluate(()=>({pending:active().draw.rows.filter(r=>r.status==='pending').map(r=>[r.groupId,r.account]),current:active().draw.rows.find(r=>r.status==='pending')?.account,group:active().draw.rows.find(r=>r.status==='pending')?.groupId,winners:active().draw.rows.filter(r=>r.status==='pass').map(r=>[r.groupId,r.account]),random:randomCalls}));
  const select=async(like,share)=>{if(like)await page.locator('#review-like').selectOption(like);if(share)await page.locator('#review-share').selectOption(share);};
  await setup(['中壢','台中','高雄'],10);assert.equal(await page.locator('#draw').isDisabled(),false);await page.locator('#draw').click();const first=await snapshot();assert(first.pending.length===30);assert.equal(Number(await page.locator('#eligible').textContent()),await page.evaluate(()=>new Set(active().comments.map(row=>row.account)).size));assert.equal(await page.locator('#undo').isDisabled(),true);assert.equal(await page.locator('#winner-section').isVisible(),false);
  await select('yes',null);assert.equal(await page.locator('#pass').isDisabled(),true);await select(null,'no');assert.equal(await page.locator('#fail').isEnabled(),true);assert.match(await page.locator('#review-help').textContent(),/同組備取/);await page.locator('#fail').click();const replacement=await snapshot();assert.equal(replacement.group,first.group);assert.notEqual(replacement.current,first.current);assert.equal(replacement.random,first.random);
  await page.locator('#undo').click();const undone=await snapshot();assert.deepEqual(undone.pending,first.pending);assert.equal(await page.locator('#review-like').inputValue(),'');assert.equal(await page.locator('#review-share').inputValue(),'');
  await select('yes','no');await page.locator('#fail').click();assert.equal((await snapshot()).current,replacement.current);
  await select('yes','yes');await page.locator('#pass').click();assert.equal((await snapshot()).winners.length,1);await page.locator('#undo').click();assert.equal((await snapshot()).current,replacement.current);await select('yes','yes');await page.locator('#pass').click();
  for(let n=1;n<30;n++){const before=await snapshot();assert.equal(new Set([...before.winners,...before.pending].map(r=>r[1])).size,before.winners.length+before.pending.length);await select('yes','yes');await page.locator('#pass').click();}
  const completed=await snapshot();assert.equal(completed.winners.length,30);assert.equal(new Set(completed.winners.map(r=>r[1])).size,30);assert.equal(completed.random,first.random);assert.equal(await page.locator('#candidate').isVisible(),false);
  const totals=await page.evaluate(()=>active().draw.groups.map(g=>g.rows.filter(r=>r.status==='pass').length));assert.deepEqual(totals,[10,10,10]);assert.match(await page.evaluate(()=>resultsCsv()),/已按讚/);assert.match(await page.evaluate(()=>resultsCsv()),/已分享/);
  await page.locator('#show-winners').click();assert.equal(await page.locator('#award-list li').count(),10);assert.equal(await page.locator('#award-group option').count(),3);await page.locator('#award-group').selectOption('group-2');assert.equal(await page.locator('#award-list li').count(),10);assert.match(await page.locator('#award-title').textContent(),/台中/);await page.locator('#award-close').click();
  await page.locator('#undo').click();assert.equal((await snapshot()).winners.length,29);await select('yes','yes');await page.locator('#pass').click();assert.deepEqual((await snapshot()).winners,completed.winners);
  checks.push('three groups x ten winners: combined review, same-group replacement, fixed RNG, undo, global dedup, grouped CSV and award sheets');
  await setup(['中壢','台中'],1,1);await page.locator('#draw').click(); // shared candidate fixture also has shared account; exhaust group A explicitly
  for(let n=0;n<3;n++){const s=await snapshot();if(s.group!=='group-1')break;await select('no',null);await page.locator('#fail').click();}
  assert.match(await page.locator('#review-summary').textContent(),/中壢 缺 1/);
  while(await page.locator('#candidate').isVisible()){await select('yes','yes');await page.locator('#pass').click();}
  assert.equal((await snapshot()).winners.length,1);await page.locator('#show-winners').click();assert.match(await page.locator('#award-title').textContent(),/台中/);assert.equal(await page.locator('#award-list li').count(),1);await page.locator('#award-close').click();checks.push('exhausted same-group reserves show shortage; other group proceeds and opens its confirmed-only award');
  for(const field of ['like','share']){await setup(['中壢'],1,2,{like:field==='like',share:field==='share'});await page.locator('#draw').click();await page.locator('#review-'+field).selectOption('no');await page.locator('#fail').click();await page.locator('#review-'+field).selectOption('yes');await page.locator('#pass').click();assert.equal((await snapshot()).winners.length,1);}checks.push('like-only and share-only group review');
  await setup(['中壢'],1,2,{like:true,share:false},'single');await page.locator('#draw').click();await select('yes',null);await page.locator('#pass').click();assert.equal((await snapshot()).winners.length,1);await page.locator('#undo').click();assert.equal((await snapshot()).winners.length,0);checks.push('ordinary manual draw and undo remain functional');
  assert.deepEqual(errors,[]);console.log(JSON.stringify({passed:true,checks,liveDataUsed:false},null,2));
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});