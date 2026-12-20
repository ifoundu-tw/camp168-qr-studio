'use strict';
// Offline, synthetic export UI/protocol checks. Native pixel/file capture is
// exercised by the separate isolated WebView2 host fixture.
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..'),source=path.join(root,'desktop/draw/public');
const origin='https://draw.camp168-qr.local',parentOrigin='https://camp168-qr.local';
async function main(){
  const browser=await chromium.launch({channel:'chrome',headless:true});
  const context=await browser.newContext({offline:true,serviceWorkers:'block',viewport:{width:1280,height:1000}});
  const errors=[],checks=[],calls=[],captures=[];
  let page,fixture='success',captureReached,releaseCapture;
  try{
    await context.route('**/*',async route=>{
      const req=route.request(),url=new URL(req.url());
      if(url.origin===parentOrigin){
        const hot=fs.readFileSync(path.join(root,'dist/studio-hot.js'),'utf8');
        const lock=hot.slice(hot.indexOf('  // A draw child'),hot.indexOf('  const mounted'));
        return route.fulfill({contentType:'text/html',body:`<!doctype html><style>body{margin:0}.top{height:30px}.category-switcher{height:30px}iframe{display:block;border:0;width:1200px;height:900px}</style><header class="top"><button id="other">other tool</button></header><nav class="category-switcher"></nav><section id="drawTool"><iframe src="${origin}/"></iframe></section><script>const drawOrigin=${JSON.stringify(origin)};${lock}</script>`});
      }
      if(url.origin!==origin){errors.push('external request');return route.abort();}
      if(req.method()==='GET'){
        const file={'/':'index.html','/app.js':'app.js','/draw.css':'draw.css'}[url.pathname];
        if(file)return route.fulfill({path:path.join(source,file)});
        if(url.pathname==='/favicon.ico')return route.fulfill({status:204});
        errors.push('unexpected asset');return route.abort();
      }
      if(url.pathname==='/meta-login/state')return route.fulfill({json:{configured:false,status:'idle',assets:[]}});
      if(url.pathname==='/chrome/close')return route.fulfill({json:{state:'idle'}});
      if(['/chrome/start','/chrome/poll'].includes(url.pathname))return route.fulfill({json:{state:'waiting',extensionReady:true}});
      if(url.pathname.startsWith('/award/')){
        const body=req.postDataJSON(),action=url.pathname.slice(7);
        assert.equal(req.headers()['x-draw-meta'],'1');assert(!req.headers().authorization);
        calls.push({action,body});
        if(action==='begin')return route.fulfill({json:fixture==='picker-cancel'?{cancelled:true}:{session:'synthetic-session',count:body.pages.length}});
        if(action==='capture'){
          const child=page.frames().find(frame=>frame.url().startsWith(origin));
          const view=await child.evaluate(()=>({names:[...$('award-list').querySelectorAll('.award-name')].map(n=>n.textContent),avatars:$('award-list').querySelectorAll('canvas.portrait').length,
            title:$('award-title').textContent,prize:$('award-prize').textContent,card:$('award-card').textContent,group:awardGroupId,page:awardPage,busy:awardExportBusy,
            cardBox:$('award-card').getBoundingClientRect().toJSON(),progressBox:$('award-progress').getBoundingClientRect().toJSON(),progressVisible:!$('award-progress').hidden,
            locks:[$('draw').disabled,$('draw-mode').disabled],pristine:globalThis.fixtureDrawCount===0}));
          assert(view.busy);assert(view.progressVisible);assert(view.locks.every(Boolean));assert(view.pristine);
          assert.equal(view.names.length,view.avatars,'await slow cached portraits before capture');
          assert(view.cardBox.bottom<=view.progressBox.top,'progress never covers exported card');
          assert(!/條件|關鍵字|private-filter/.test(view.card),'criteria stay off images');
          assert.equal(await page.locator('.top').evaluate(n=>n.inert),true,'parent toolbar locked');
          assert.equal(await page.locator('.category-switcher').evaluate(n=>n.inert),true,'parent navigation locked');
          captures.push(view);
          if(fixture==='capture-fail')return route.fulfill({status:409,json:{error:'離線模擬儲存失敗'}});
          if(fixture==='cancel'||fixture==='replace-draw'){
            captureReached?.();
            await new Promise(resolve=>{releaseCapture=resolve;});
          }
          return route.fulfill({json:{ok:true,count:body.index+1}});
        }
        if(action==='finish')return route.fulfill({json:{ok:true,count:captures.length,folderName:'中獎名單-offline'}});
      }
      errors.push('unexpected request '+url.pathname);return route.abort();
    });
    page=await context.newPage();
    page.setDefaultTimeout(10000);
    page.on('pageerror',e=>errors.push(e.message));
    await page.goto(parentOrigin+'/');
    const child=page.frames().find(frame=>frame.url().startsWith(origin));
    await child.waitForSelector('#draw',{state:'attached'});
    await child.evaluate(()=>{chromeCheck='connected';render();});
    await child.waitForFunction(()=>$('draw-conditions')&&!$('draw-conditions').hidden);
    async function setup(counts=[2,21,10]){
      await child.evaluate(counts=>{
        stopReceiver();awardExportBusy=false;awardExportCancel=false;
        $('award-page').hidden=true;main.hidden=false;
        platform='fb';methods.fb='free';state.fb=newActivity('account');
        const rows=Array.from({length:counts.reduce((n,c)=>n+c,0)},(_,i)=>({id:String(9000000000000+i),name:'離線得獎人'+i,text:'private-filter',tagCount:0,byPage:false,
          profileUrl:'https://www.facebook.com/offline.award.'+i,commentUrl:'https://www.facebook.com/Offline/posts/123456789?comment_id='+String(9000000000000+i)}));
        const source=useChromePost({schema:'camp168-facebook-v1',postUrl:'https://www.facebook.com/Offline/posts/123456789',pageName:'Offline',expected:rows.length,comments:rows});
        let offset=0;const groups=counts.map((count,i)=>{const group={id:'group-'+i,name:['中壢','台中','高雄'][i],keyword:'private-filter',quantity:count,prizeName:'離線獎品'+i,rows:active().comments.slice(offset,offset+count).map(row=>({...row,status:'pass',groupId:'group-'+i}))};offset+=count;return group;});
        active().drawMode='groups';active().draw={mode:'groups',groups,rows:groups.flatMap(g=>g.rows),want:rows.length,fromChromeView:true};
        const canvas=document.createElement('canvas');canvas.width=canvas.height=128;const ctx=canvas.getContext('2d');ctx.fillStyle='#206050';ctx.fillRect(0,0,128,128);
        portraitBooks.set(source,new Map(active().comments.map(row=>[row.account,canvas.toDataURL('image/jpeg',.8)])));
        if(!globalThis.originalCreateImageBitmap){globalThis.originalCreateImageBitmap=createImageBitmap;globalThis.createImageBitmap=async(...args)=>{await new Promise(resolve=>setTimeout(resolve,180));return originalCreateImageBitmap(...args);};}
        globalThis.fixtureDrawCount=0;const old=$('draw').onclick;$('draw').onclick=(...args)=>{globalThis.fixtureDrawCount++;return old(...args);};
        render();
      },counts);
      await child.locator('#show-winners').click();
      await child.locator('#award-group').selectOption('group-1');
      await child.locator('#award-next').click();
      await child.locator('#award-event').fill('台中門市 抽獎結果');
      await child.locator('#award-prize-input').fill('保留的獎品名稱');
      await child.evaluate(()=>awaitAwardPortraits());
      return child.evaluate(()=>JSON.stringify({draw:active().draw,group:awardGroupId,page:awardPage,title:$('award-event').value,prize:$('award-prize-input').value,clean:awardSection.classList.contains('clean')}));
    }
    async function assertRestored(before){
      await child.waitForFunction(()=>!awardExportBusy&&$('award-progress').hidden);
      const after=await child.evaluate(()=>JSON.stringify({draw:active().draw,group:awardGroupId,page:awardPage,title:$('award-event').value,prize:$('award-prize-input').value,clean:awardSection.classList.contains('clean')}));
      assert.equal(after,before,'export preserves exact winners and award view');
      assert.equal(await page.locator('.top').evaluate(n=>n.inert),false);
      assert.equal(await page.locator('.category-switcher').evaluate(n=>n.inert),false);
      assert.equal(await page.locator('iframe').getAttribute('data-award-export-lock'),null);
      assert.equal(await child.locator('#award-progress').isHidden(),true);
    }
    for(const type of ['success','picker-cancel','capture-fail','cancel']){
      fixture=type;calls.length=captures.length=0;
      const before=await setup();
      const reached=new Promise(resolve=>{captureReached=resolve;});
      await child.locator('#award-export').click();
      if(type==='cancel'){
        await reached;
        await child.locator('#award-cancel').click();
        assert.equal(await child.locator('#award-cancel').isDisabled(),true);
        releaseCapture();
      }
      await assertRestored(before);
      const finish=calls.filter(c=>c.action==='finish');
      if(type==='success'){
        assert.equal(captures.length,4);assert.deepEqual(captures.map(c=>[c.group,c.page,c.names.length]),[['group-0',0,2],['group-1',0,20],['group-1',1,1],['group-2',0,10]]);
        assert.deepEqual(captures.map(c=>c.prize),['離線獎品0','保留的獎品名稱','保留的獎品名稱','離線獎品2']);
        assert.deepEqual(calls.filter(c=>c.action==='capture').map(c=>c.body.index),[0,1,2,3]);
        assert.equal(finish.length,1);assert.equal(finish[0].body.commit,true);
        assert.match(await child.locator('#award-export-status').textContent(),/已儲存 4/);
      }else if(type==='picker-cancel')assert.equal(finish.length,0);
      else {assert.equal(finish.length,1);assert.equal(finish[0].body.commit,false);assert.equal(captures.length,1);}
      if(type==='capture-fail')assert.match(await child.locator('#award-export-status').textContent(),/離線模擬儲存失敗/);
      if(type==='cancel')assert.match(await child.locator('#award-export-status').textContent(),/已取消匯出/);
      checks.push(type);
    }
    calls.length=0;
    await setup();
    await child.evaluate(()=>{avatarTransfer={source:active().source,session:'offline-portraits-not-finished'};});
    await child.locator('#award-export').click();
    assert.equal(calls.length,0);
    assert.match(await child.locator('#award-export-status').textContent(),/正在接收頭像/);
    await child.evaluate(()=>{avatarTransfer=null;});
    checks.push('unfinished-portrait-transfer-blocks-export');
    // Parent restores its own inert state on child navigation/unload.
    await child.evaluate(()=>awardParentLock(true));
    assert.equal(await page.locator('.top').evaluate(n=>n.inert),true);
    await child.goto(origin+'/');
    await page.waitForFunction(()=>!document.querySelector('.top').inert);
    checks.push('iframe-navigation-unlocks-parent');
    assert.deepEqual(errors,[]);
    console.log(JSON.stringify({passed:true,checks,slowCachedPortraits:true,captureNeverDraws:true,globalWinnersUnchanged:true,liveDataUsed:false}));
  }finally{releaseCapture?.();await browser.close();}
}
main().catch(error=>{console.error(error);process.exitCode=1;});
