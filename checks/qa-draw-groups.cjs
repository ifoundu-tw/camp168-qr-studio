'use strict';
// Synthetic offline checks only. Never reads a user profile or live roster.
const fs=require('node:fs'),path=require('node:path'),vm=require('node:vm');
const assert=require('node:assert/strict');
const {chromium}=require('playwright');
const source=path.resolve(process.argv[2]||path.join(__dirname,'../desktop/draw/public'));
const script=fs.readFileSync(path.join(source,'app.js'),'utf8');
const checks=[],check=(name,callback)=>{callback();checks.push(name);};
const extract=name=>{const found=script.match(new RegExp('function '+name+'\\([^\\n]*\\) \\{[\\s\\S]*?\\n\\}'));assert(found,name);return found[0];};
let randomCalls=0;
const context=vm.createContext({Set,Map,Uint32Array,crypto:{getRandomValues(array){randomCalls++;array[0]=7;}}});
vm.runInContext('let platform="fb";\n'+['newActivity','mentions','tagTotal','minimumMentions','activeKeywords','qualified','allocateGroupSlots','groupPlan','randomBelow','shuffled'].map(extract).join('\n')+'\nthis.test={newActivity,qualified,allocateGroupSlots,groupPlan};',context);
const api=context.test;
const plain=value=>JSON.parse(JSON.stringify(value));
const group=(id,name,keyword,quantity=1)=>({id:'group-'+id,name,keyword,quantity:String(quantity),prizeName:'獎品'+id});
const entry=(account,text,other={})=>({account,name:account,text,tagCount:0,commentId:account,...other});
const activity=(groups,comments,other={})=>({...api.newActivity('comment'),drawMode:'groups',groups,comments,...other});
const ids=rows=>Array.from(rows,row=>row.account);
check('JavaScript parses',()=>new vm.Script(script));
check('FB and IG group drafts have independent identities',()=>{const a=api.newActivity('comment'),b=api.newActivity('account');a.groups[0].name='change';assert.equal(b.groups[0].name,'中壢');});
const groups=[group(1,'甲','Alpha'),group(2,'乙','Beta')];
const comments=[entry('shared','Alpha Beta'),entry('alpha','Alpha'),entry('beta','Beta'),entry('unknown','Alpha',{account:''}),entry('page','Alpha',{byPage:true})];
check('groups force account mode and exclude unknown/page authors',()=>{const p=api.groupPlan(activity(groups,comments));assert.equal(p.error,'');assert.deepEqual(ids(p.entries),['shared','alpha','beta']);});
check('group filtering precedes account dedup',()=>{const p=api.groupPlan(activity([group(1,'甲','Alpha')],[entry('same','Beta'),entry('same','Alpha'),entry('same','Alpha again')]));assert.equal(p.pools[0].length,1);assert.equal(p.pools[0][0].text,'Alpha');});
check('common three-keyword AND and group match share one comment',()=>{
  const p=api.groupPlan(activity([group(1,'甲','Alpha')],[entry('split','Alpha One Two'),entry('split','Three'),entry('valid','Alpha One Two Three')],{commentMode:'exact',phrase:'One',phrase2:'Two',phrase3:'Three',keywordMatch:'all'}));
  assert.deepEqual(ids(p.entries),['valid']);
});
check('group keywords use literal case-sensitive includes',()=>{const p=api.groupPlan(activity([group(1,'甲','A.B')],[entry('yes','beforeA.Bafter'),entry('regex','AxB'),entry('case','a.b')]));assert.deepEqual(ids(p.entries),['yes']);});
check('common TAG requirement remains active',()=>{const p=api.groupPlan(activity([group(1,'甲','Alpha')],[entry('low','Alpha',{tagCount:1}),entry('yes','Alpha',{tagCount:2})],{mentionMinimum:'2'}));assert.deepEqual(ids(p.entries),['yes']);});
check('matching reassigns overlapping account instead of leaving later group short',()=>{
  const p=api.groupPlan(activity(groups,[entry('shared','Alpha Beta'),entry('onlyA','Alpha')]));
  assert.equal(p.error,'');assert.deepEqual(plain(api.allocateGroupSlots(p.groups,p.pools)).map(ids),[['onlyA'],['shared']]);
});
check('Hall shortage blocks even when total union and individual counts look sufficient',()=>{
  const g=[group(1,'甲','A'),group(2,'乙','B'),group(3,'丙','C')];
  const p=api.groupPlan(activity(g,[entry('ab','AB'),entry('c1','C'),entry('c2','C')]));
  assert.equal(p.entries.length,3);assert.match(p.error,/跨組帳號重複/);
});
check('capacity matching fills each group and deduplicates globally',()=>{
  const p=api.groupPlan(activity([group(1,'甲','A',2),group(2,'乙','B',2)],[entry('ab','AB'),entry('a1','A'),entry('a2','A'),entry('b','B')]));
  const rows=plain(api.allocateGroupSlots(p.groups,p.pools,true));assert.deepEqual(rows.map(g=>g.length),[2,2]);assert.equal(new Set(rows.flat().map(r=>r.account)).size,4);
});
const invalids=[
 ['no groups',[],/1 到 10/],['too many',Array.from({length:11},(_,i)=>group(i+1,String(i),'A')),/1 到 10/],
 ['blank name',[group(1,' ','A')],/組別名稱/],['long name',[group(1,'X'.repeat(33),'A')],/組別名稱/],
 ['duplicate names',[group(1,'same','A'),group(2,'same','B')],/不可重複/],
 ['blank keyword',[group(1,'A',' ')],/包含關鍵字/],['long keyword',[group(1,'A','A'.repeat(161))],/包含關鍵字/],
 ['zero quantity',[group(1,'A','A',0)],/整數/],['decimal quantity',[group(1,'A','A',1.1)],/整數/],
 ['large quantity',[group(1,'A','A',1001)],/整數/],['large total',[group(1,'A','A',600),group(2,'B','B',600)],/總得獎名額/],
 ['duplicate IDs',[group(1,'A','A'),group(1,'B','B')],/識別/],
 ['invalid ID',[{...group(1,'A','A'),id:'../../bad'}],/識別/],['long prize',[{...group(1,'A','A'),prizeName:'X'.repeat(81)}],/最多 80/]
];
for(const [name,g,error]of invalids)check('invalid draft: '+name,()=>assert.match(api.groupPlan(activity(g,comments)).error,error));
check('validation and feasibility preflight consume no randomness',()=>{const before=randomCalls;api.groupPlan(activity(groups,comments));api.groupPlan(activity(groups,[]));assert.equal(randomCalls,before);});
// Exhaust all 512 three-by-three eligibility graphs and compare with a
// straightforward exhaustive slot assignment, independently of our matcher.
check('matching feasibility agrees with exhaustive assignment over 512 graphs',()=>{
  const configs=[0,1,2].map(i=>({quantity:1}));
  for(let mask=0;mask<512;mask++){
    const pools=configs.map((_,g)=>[0,1,2].filter(a=>mask&(1<<(g*3+a))).map(a=>({account:'a'+a})));
    const brute=(g,used)=>g===3||pools[g].some(row=>!used.has(row.account)&&brute(g+1,new Set([...used,row.account])));
    const result=api.allocateGroupSlots(configs,pools);
    assert.equal(Boolean(result),brute(0,new Set()),'mask '+mask);
    if(result){assert.deepEqual(Array.from(result,rows=>rows.length),[1,1,1]);assert.equal(new Set(result.flat().map(row=>row.account)).size,3);}
  }
});
check('capacity case of 1000 slots terminates with unique accounts',()=>{
  const configs=[{quantity:1000}],pools=[Array.from({length:1000},(_,i)=>({account:String(i)}))];
  const result=api.allocateGroupSlots(configs,pools);assert.equal(result[0].length,1000);
});

(async()=>{
  const browser=await chromium.launch({headless:true,channel:process.env.DRAW_QA_BROWSER_CHANNEL||'chrome'});
  const errors=[],unexpected=[];
  const origin='https://draw.camp168-qr.local';
  try{
    const ctx=await browser.newContext({offline:true,serviceWorkers:'block',acceptDownloads:false,viewport:{width:1280,height:900}});
    await ctx.route('**/*',route=>{
      const request=route.request(),url=new URL(request.url());
      if(url.origin!==origin){unexpected.push(url.origin);return route.abort();}
      const asset={'/':'index.html','/app.js':'app.js','/draw.css':'draw.css'}[url.pathname];
      if(request.method()==='GET'&&asset)return route.fulfill({path:path.join(source,asset)});
      if(url.pathname==='/favicon.ico')return route.fulfill({status:204});
      if(url.pathname==='/meta-login/state')return route.fulfill({json:{status:'idle',configured:false,assets:[]}});
      if(['/chrome/start','/chrome/poll','/chrome/close'].includes(url.pathname))return route.fulfill({json:{state:'idle'}});
      unexpected.push(request.method()+' '+url.pathname);return route.abort();
    });
    const page=await ctx.newPage();page.on('pageerror',error=>errors.push(error.message));
    page.on('dialog',dialog=>dialog.accept());
    await page.goto(origin+'/');
    await page.waitForFunction(()=>typeof render==='function');
    await page.evaluate(()=>{stopReceiver();drawTabActive=false;});
    assert.equal(await page.locator('#draw-mode').isDisabled(),true);checks.push('Chrome self-check locks group mode');
    await page.locator('#method-key').click();
    await page.locator('#draw-mode').selectOption('groups');
    assert.equal(await page.locator('#group-rows fieldset').count(),3);
    assert.equal(await page.locator('#fb-entry-rule').isHidden(),true);assert.equal(await page.locator('#quantity').isHidden(),true);checks.push('group controls replace single quantity and chance controls');
    await page.getByRole('textbox',{name:'第 1 組組別名稱',exact:true}).fill('Alpha');
    assert.equal(await page.getByRole('textbox',{name:'第 1 組組別名稱',exact:true}).inputValue(),'Alpha');checks.push('typing retains group focus/value across renders');
    await page.locator('#draw-mode').selectOption('single');
    assert.equal(await page.locator('#entry-mode').inputValue(),'comment');checks.push('switching back preserves ordinary per-comment mode');
    await page.locator('#ig').click();await page.locator('#method-key').click();await page.locator('#draw-mode').selectOption('groups');
    assert.equal(await page.getByRole('textbox',{name:'第 1 組組別名稱',exact:true}).inputValue(),'中壢');
    await page.locator('#fb').click();await page.locator('#draw-mode').selectOption('groups');
    assert.equal(await page.getByRole('textbox',{name:'第 1 組組別名稱',exact:true}).inputValue(),'Alpha');checks.push('FB and IG retain separate group drafts and draw mode');
    const queued=async(flag)=>page.evaluate(flag=>{
      const a=active();a.draw=null;busy=flag==='busy';awardExportBusy=flag==='export';
      if(flag==='draw')a.draw={rows:[],want:1,fromChromeView:false};render();
      const before=JSON.stringify([a.groups,a.drawMode]);
      const input=$('group-rows').querySelector('input');input.value='blocked';input.dispatchEvent(new Event('input',{bubbles:true}));
      $('draw-mode').value='single';$('draw-mode').dispatchEvent(new Event('change',{bubbles:true}));
      $('group-add').onclick();return {before,after:JSON.stringify([a.groups,a.drawMode]),disabled:$('group-rows').querySelector('input').disabled};
    },flag);
    for(const flag of ['busy','export','draw']){const r=await queued(flag);assert.equal(r.after,r.before);assert.equal(r.disabled,true);checks.push(flag+' blocks queued group edits');}
    await page.evaluate(()=>{busy=false;awardExportBusy=false;active().draw=null;render();});
    for(let i=3;i<10;i++)await page.locator('#group-add').click();
    assert.equal(await page.locator('#group-rows fieldset').count(),10);assert.equal(await page.locator('#group-add').isDisabled(),true);checks.push('group count is capped at ten');
    await page.locator('#group-rows fieldset').last().getByRole('button',{name:'刪除此組'}).click();
    assert.equal(await page.locator('#group-rows fieldset').count(),9);checks.push('remove group updates the editable plan');
    const setup=async(g,rows,other={})=>page.evaluate(({g,rows,other})=>{
      const a=active();a.groups=g;a.comments=rows;a.source={title:'Synthetic QA',link:'https://www.facebook.com/Test/posts/123456789'};
      Object.assign(a,{drawMode:'groups',commentMode:'any',mentionMinimum:'',like:false,share:false,draw:null},other);render();
    },{g,rows,other});
    await setup(groups,comments,{like:true});
    assert.equal(await page.locator('#draw').isDisabled(),true);assert.match(await page.locator('#draw-help').textContent(),/按讚、分享/);assert.equal(await page.locator('#require-like').isChecked(),true);checks.push('group draw blocks manual conditions without silently clearing them');
    await setup(groups,[entry('shared','Alpha Beta')]);
    assert.equal(await page.locator('#draw').isDisabled(),true);assert.match(await page.locator('#draw-help').textContent(),/跨組帳號重複/);checks.push('UI prevents an impossible cross-group draw');
    await setup(groups,[entry('shared','Alpha Beta'),entry('onlyA','Alpha')]);
    await page.locator('#draw').click();
    const result=await page.evaluate(()=>({draw:active().draw,csv:resultsCsv()}));
    assert.equal(result.draw.mode,'groups');assert.equal(result.draw.rows.length,2);assert.equal(new Set(result.draw.rows.map(row=>row.account)).size,2);
    assert.deepEqual(result.draw.groups.map(g=>g.rows.length),[1,1]);assert(result.draw.rows.every(row=>row.status==='pass'));
    assert.match(result.csv,/組別.*獎項名稱/);assert.match(result.csv,/獎品1/);checks.push('one native draw creates complete group results and grouped CSV');
    assert.equal(await page.locator('#winner-list .group-label').count(),2);checks.push('main result list identifies each winner group');
    const frozen=await page.evaluate(()=>{const before=JSON.stringify(active().draw);$('draw').disabled=false;$('draw').onclick();return before===JSON.stringify(active().draw);});
    assert(frozen);checks.push('queued repeated draw cannot replace committed group results');
    await page.locator('#reset').click();assert.equal(await page.evaluate(()=>active().draw),null);assert.equal(await page.evaluate(()=>active().comments.length),2);checks.push('reset clears draw but preserves the original roster');
    await setup([{...group(1,'<img src=x onerror=alert(1)>','Alpha'),prizeName:'=FORMULA'}],[entry('test','Alpha')]);
    await page.locator('#draw').click();
    assert.equal(await page.locator('#winner-list .group-label img').count(),0);
    assert.match(await page.evaluate(()=>resultsCsv()),/'=FORMULA/);checks.push('group labels are text and CSV formula cells are escaped');
    await page.locator('#reset').click();await page.locator('#draw-mode').selectOption('single');
    await page.evaluate(()=>{active().quantity='1';$('quantity').value='1';render();});
    await page.locator('#draw').click();
    const normal=await page.evaluate(()=>active().draw);assert.equal(normal.mode,undefined);assert.equal(normal.rows.length,1);assert.equal(normal.rows[0].status,'pass');checks.push('ordinary draw remains available after group mode');
    assert.deepEqual(errors,[]);assert.deepEqual(unexpected,[]);checks.push('no page errors or unexpected network requests');
  }finally{await browser.close();}
  console.log(JSON.stringify({passed:checks.length,checks},null,2));
})().catch(error=>{console.error(error);process.exitCode=1;});
