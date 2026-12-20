'use strict';

// Usage: node checks/qa-draw-keywords.cjs [draw-public-directory]
// Requires Node.js and Playwright with its Chromium browser installed.
// DRAW_QA_BROWSER_CHANNEL optionally selects an installed browser, e.g. chrome.
// Prints JSON to stdout; redirect it to an explicitly chosen report file if needed.
// Uses an isolated temporary browser profile, synthetic entries, and intercepted
// offline requests only. Never loads live data or invokes the draw handler.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const {chromium} = require('playwright');
const source=path.resolve(process.argv[2] || path.join(__dirname,'../desktop/draw/public'));
const origin='https://draw.camp168-qr.local';
const read=p=>fs.readFileSync(p,'utf8');
const js=read(path.join(source,'app.js'));
const checks=[];
const check=(name,callback)=>{callback();checks.push(name);};
const extract=(source,name)=>{
  const found=source.match(new RegExp('function '+name+'\\([^)]*\\) \\{[\\s\\S]*?\\n\\}'));
  assert(found,name);return found[0];
};
check('application JavaScript parses',()=>{new vm.Script(js,{filename:'app.js'});});
check('release contains no live-test bridge',()=>assert.doesNotMatch(js,/\b__liveTest\b/));
const context=vm.createContext({Set});
vm.runInContext('let platform="fb";\n'+['newActivity','mentions','tagTotal','minimumMentions','activeKeywords','qualified'].map(name=>extract(js,name)).join('\n')+'\nthis.test={newActivity,qualified,activeKeywords};',context);
const rows=[
  {account:'a',name:'A',text:'Alpha Beta',tagCount:0},
  {account:'a',name:'A',text:'Alpha only again',tagCount:0},
  {account:'b',name:'B',text:'Alpha',tagCount:0},
  {account:'c',name:'C',text:'Beta',tagCount:0},
  {account:'d',name:'D',text:'Alphabeta',tagCount:0},
  {account:'e',name:'E',text:'alpha beta',tagCount:0},
  {account:'f',name:'F',text:'A.B',tagCount:0},
  {account:'g',name:'G',text:'AxB',tagCount:0},
  {account:'owner',name:'Owner',text:'Alpha Beta Gamma',tagCount:0,byPage:true},
  {account:'h',name:'H',text:'something',tagCount:0},
  {account:'i',name:'I',text:'Beta Alpha Gamma',tagCount:0}
];
const draft={...context.test.newActivity('account'),commentMode:'exact',comments:rows,phrase:' Alpha ',phrase2:'Beta',phrase3:' '};
const ids=activity=>Array.from(context.test.qualified(activity),row=>row.account);
check('legacy phrase without new fields remains valid',()=>assert.deepEqual(ids({...context.test.newActivity('account'),commentMode:'exact',comments:rows,phrase:'Alpha'}),['a','b','d','i']));
check('OR is default and account dedup remains after qualification',()=>assert.deepEqual(ids(draft),['a','b','c','d','i']));
check('AND applies to one comment and blank slots are skipped',()=>assert.deepEqual(ids({...draft,keywordMatch:'all'}),['a','i']));
check('all three keywords required under AND',()=>assert.deepEqual(ids({...draft,phrase3:'Gamma',keywordMatch:'all'}),['i']));
check('literal includes and case remain unchanged',()=>assert.deepEqual(ids({...draft,phrase:'A.B',phrase2:'',keywordMatch:'all'}),['f']));
check('duplicate trimmed keywords do not add a condition',()=>assert.deepEqual(ids({...draft,phrase2:'Alpha',keywordMatch:'all'}),['a','b','d','i']));
for(const keywordMatch of ['any','all','bad']) check('empty keyword rule blocks '+keywordMatch,()=>assert.deepEqual(ids({...draft,phrase:' ',phrase2:'\t',phrase3:'　',keywordMatch}),[]));
check('invalid combination blocks populated rule',()=>assert.deepEqual(ids({...draft,keywordMatch:'bad'}),[]));
check('each-comment mode preserves qualified duplicates',()=>assert.equal(ids({...draft,entryMode:'comment'}).length,6));
check('unrestricted comments ignore keyword draft',()=>assert.equal(ids({...draft,commentMode:'any',phrase:'',phrase2:'',keywordMatch:'bad'}).length,9));
check('optional keyword slots work without the legacy phrase',()=>assert.deepEqual(ids({...draft,phrase:'',phrase2:'Beta',phrase3:'Gamma'}),['a','c','i']));
check('only the three defined keyword slots affect eligibility',()=>assert.deepEqual(ids({...draft,phrase4:'never present',keywordMatch:'all'}),['a','i']));
check('AND never combines separate comments from the same account',()=>assert.deepEqual(ids({...draft,keywordMatch:'all',comments:[
  {account:'same',text:'Alpha',tagCount:0},{account:'same',text:'Beta',tagCount:0}
]}),[]));
check('keyword matching preserves the minimum mention condition',()=>assert.deepEqual(ids({...draft,mentionMinimum:'2',comments:[
  {account:'short',text:'Alpha Beta',tagCount:1},{account:'enough',text:'Alpha Beta',tagCount:2}
]}),['enough']));

(async()=>{
  const channel=process.env.DRAW_QA_BROWSER_CHANNEL;
  const browser=await chromium.launch({headless:true,...(channel?{channel}:{}),args:['--disable-background-networking','--disable-sync','--no-first-run']});
  const unexpected=[], errors=[];
  let drawClicks=0;
  try {
    const browserContext=await browser.newContext({offline:true,serviceWorkers:'block',acceptDownloads:false,viewport:{width:1280,height:900}});
    await browserContext.routeWebSocket('**/*',socket=>{unexpected.push('WebSocket');socket.close();});
    await browserContext.route('**/*',async route=>{
      const request=route.request(), url=new URL(request.url());
      if(url.origin!==origin) {unexpected.push(url.origin);return route.abort();}
      const asset={'/':'index.html','/app.js':'app.js','/draw.css':'draw.css'}[url.pathname];
      if(request.method()==='GET' && asset) return route.fulfill({path:path.join(source,asset)});
      if(url.pathname==='/favicon.ico') return route.fulfill({status:204});
      if(request.method()==='POST' && url.pathname==='/meta-login/state') return route.fulfill({json:{configured:false,status:'idle',assets:[]}});
      if(request.method()==='POST' && ['/chrome/start','/chrome/poll','/chrome/close'].includes(url.pathname)) return route.fulfill({json:{state:'idle'}});
      unexpected.push(request.method()+' '+url.pathname);return route.abort();
    });
    await browserContext.exposeBinding('unexpectedDrawClick',()=>{drawClicks++;});
    await browserContext.addInitScript(()=>{
      crypto.getRandomValues=()=>{throw new Error('Random selection is forbidden during keyword UI checks');};
      document.addEventListener('click',event=>{if(event.target.id==='draw') window.unexpectedDrawClick();},true);
    });
    const page=await browserContext.newPage();
    page.on('pageerror',error=>errors.push(error.message));
    page.on('dialog',dialog=>{errors.push('Unexpected dialog');void dialog.dismiss();});
    await page.goto(origin+'/');
    await page.waitForFunction(()=>document.querySelector('#phrase-3') && typeof render==='function');
    await page.evaluate(()=>{stopReceiver();drawTabActive=false;});
    const controls=['phrase','phrase-2','phrase-3','keyword-match'];
    async function disabled(label) {
      for(const id of controls) assert.equal(await page.locator('#'+id).isDisabled(),true,label+': '+id);
      checks.push(label);
    }
    async function values(expected) {
      for(const [id,value] of Object.entries(expected)) assert.equal(await page.locator('#'+id).inputValue(),value,id+' round trip');
    }
    async function count(want,label) {
      assert.equal(await page.locator('#eligible').textContent(),String(want),label);
      checks.push(label);
    }
    async function queuedEventsBlocked(label) {
      const result=await page.evaluate(()=>{
        const before=JSON.stringify([active().phrase,active().phrase2,active().phrase3,active().keywordMatch]);
        for(const [id,type,value] of [['phrase','input','blocked'],['phrase-2','input','blocked'],['phrase-3','input','blocked'],['keyword-match','change','all']]) {
          $(id).value=value;$(id).dispatchEvent(new Event(type,{bubbles:true}));
        }
        return {before,after:JSON.stringify([active().phrase,active().phrase2,active().phrase3,active().keywordMatch])};
      });
      assert.equal(result.before,result.after,label);checks.push(label);
    }
    await disabled('Chrome lock disables every keyword control');
    await queuedEventsBlocked('Chrome lock blocks queued keyword events');
    await page.locator('#method-key').click();
    await page.locator('#comment-mode').selectOption('exact');
    assert.equal(await page.locator('#keyword-match').inputValue(),'any');
    assert.equal(await page.locator('#phrase-rule input').count(),3);
    checks.push('three fields with default OR');
    assert.deepEqual(await page.locator('#keyword-match option').allTextContents(),['包含任一關鍵字','同時包含所有關鍵字']);
    assert.equal(await page.locator('#phrase-rule .sub').textContent(),'最多 3 組，空白欄位略過。選擇同時包含時，關鍵字須出現在同一則留言。');
    checks.push('keyword choices and help use clear Chinese labels');
    await page.evaluate(rows=>{active().comments=rows;render();},rows);
    await page.locator('#phrase').fill(' Alpha ');
    await page.locator('#phrase-2').fill('Beta');
    await page.locator('#phrase-3').fill(' ');
    await count(6,'UI default OR preserves each-comment entries');
    await page.locator('#entry-mode').selectOption('account');
    await count(5,'UI account mode deduplicates qualified accounts');
    await page.locator('#keyword-match').selectOption('all');
    await count(2,'UI AND requires both in the same comment');
    await page.locator('#phrase-3').fill('Gamma');
    await count(1,'UI AND checks all three nonblank fields');
    await page.locator('#comment-mode').selectOption('any');
    assert.equal(await page.locator('#phrase-rule').isHidden(),true);
    await count(9,'unrestricted UI mode ignores the keyword draft');
    await page.locator('#comment-mode').selectOption('exact');
    assert.equal(await page.locator('#phrase-rule').isVisible(),true);
    await values({'phrase':' Alpha ','phrase-2':'Beta','phrase-3':'Gamma','keyword-match':'all'});
    assert.equal(await page.locator('#eligible').textContent(),'1');
    checks.push('switching comment mode restores the keyword draft');
    for(const keywordMatch of ['any','all']) {
      await page.locator('#keyword-match').selectOption(keywordMatch);
      for(const id of ['phrase','phrase-2','phrase-3']) await page.locator('#'+id).fill(' ');
      await count(0,'UI all-empty rule has no candidates under '+keywordMatch);
      assert.equal(await page.locator('#draw').isDisabled(),true);
      assert.match(await page.locator('#draw-help').textContent(),/至少輸入 1 組/);
    }
    await page.locator('#phrase').fill('Alpha');
    await page.locator('#phrase-2').fill('Beta');
    await page.locator('#phrase-3').fill('Gamma');
    await page.locator('#keyword-match').selectOption('all');
    await page.locator('#ig').click();
    await page.locator('#method-key').click();
    await values({'phrase':'','phrase-2':'','phrase-3':'','keyword-match':'any','comment-mode':'any'});
    await page.locator('#comment-mode').selectOption('exact');
    await page.locator('#phrase').fill('Delta');
    await page.locator('#phrase-2').fill('Epsilon');
    await page.locator('#phrase-3').fill('Zeta');
    await page.locator('#fb').click();
    await values({'phrase':'Alpha','phrase-2':'Beta','phrase-3':'Gamma','keyword-match':'all','comment-mode':'exact'});
    await page.locator('#ig').click();
    await values({'phrase':'Delta','phrase-2':'Epsilon','phrase-3':'Zeta','keyword-match':'any','comment-mode':'exact'});
    checks.push('FB and IG independently restore all keyword fields and mode');
    await page.evaluate(()=>{busy=true;render();});
    await disabled('busy disables every keyword control');
    await queuedEventsBlocked('busy blocks queued keyword events');
    await page.evaluate(()=>{busy=false;active().draw={rows:[],want:1,fromChromeView:false};render();});
    await disabled('existing draw disables every keyword control');
    await queuedEventsBlocked('existing draw blocks queued keyword events');
    await page.evaluate(()=>{active().draw=null;render();});
    assert.equal(await page.evaluate(()=>typeof window.__liveTest),'undefined');
    assert.equal(drawClicks,0);assert.deepEqual(unexpected,[]);assert.deepEqual(errors,[]);
    checks.push('no draw, bridge, external request, or browser page error');
  } finally {await browser.close();}
  const report={passed:checks.length,checks,drawClicks,externalRequests:unexpected.length,pageErrors:errors};
  console.log(JSON.stringify(report,null,2));
})().catch(error=>{console.error(error);process.exitCode=1;});
