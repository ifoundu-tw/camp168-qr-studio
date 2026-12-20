'use strict';
// Synthetic, offline UI checks. Never reads the live-test folder or contacts
// Facebook, the installed program, its receiver, or a user browser profile.
const fs=require('node:fs');
const path=require('node:path');
const assert=require('node:assert/strict');
const {chromium}=require('playwright');
const sourceArg=process.argv[2]==='--source'?process.argv[3]:process.argv[2];
assert(process.argv[2]!=='--source'||sourceArg,'--source requires a public directory.');
const source=path.resolve(sourceArg||path.join(__dirname,'../desktop/draw/public'));
const output=fs.mkdtempSync(path.join(__dirname,'.qa-awards-'));
const origin='https://draw.camp168-qr.local';
const longPrize='全家戶外野餐露營豪華裝備禮盒與多功能收納組合'.repeat(4).slice(0,80);
const asciiPrize='OutdoorAdventurePremiumGiftSet'.repeat(4).slice(0,80);

async function main(){
  fs.mkdirSync(output,{recursive:true});
  const browser=await chromium.launch({headless:true,channel:'chrome'});
  const context=await browser.newContext({offline:true,serviceWorkers:'block',acceptDownloads:false,viewport:{width:1280,height:900}});
  const errors=[],checks=[];
  try{
    await context.routeWebSocket('**/*',socket=>{errors.push('Unexpected WebSocket');socket.close();});
    await context.route('**/*',route=>{
      const request=route.request(),url=new URL(request.url());
      if(url.origin!==origin){errors.push('Unexpected external request');return route.abort();}
      if(request.method()==='GET'){
        if(url.pathname==='/favicon.ico')return route.fulfill({status:204});
        const file={'/':'index.html','/app.js':'app.js','/draw.css':'draw.css'}[url.pathname];
        if(!file){errors.push('Unexpected asset request');return route.abort();}
        return route.fulfill({path:path.join(source,file)});
      }
      if(url.pathname==='/meta-login/state')return route.fulfill({json:{configured:false,status:'idle',assets:[]}});
      if(url.pathname==='/chrome/close')return route.fulfill({json:{state:'idle'}});
      if(['/chrome/start','/chrome/poll'].includes(url.pathname))return route.fulfill({json:{state:'waiting',extensionReady:true,extensionVersion:'2026.12.15.9'}});
      errors.push('Unexpected local action');return route.abort();
    });
    const page=await context.newPage();
    page.setDefaultTimeout(7000);
    page.on('pageerror',error=>errors.push(error.message));
    await page.goto(origin+'/');
    await page.waitForFunction(()=>document.querySelector('main').dataset.chromeState==='connected');
    const settle=()=>page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
    async function load(key,count,prize='獎項名稱即時顯示'){
      await page.evaluate(({key,count})=>{
        stopReceiver();
        $('award-page').hidden=true;main.hidden=false;
        platform=key;methods[key]='free';state[key]=newActivity(key==='ig'?'account':'comment');
        const post=key==='ig'?'https://www.instagram.com/p/AwardQa_20/':'https://www.facebook.com/AwardQa/posts/123456789';
        const comments=Array.from({length:count},(_,index)=>{
          const id=String(2000000000000+index),name=key==='ig'?'award.qa.'+index:'離線姓名'+(index+1);
          return {id,name,text:'僅供離線功能檢查的留言內容',tagCount:0,byPage:false,
            profileUrl:key==='ig'?'https://www.instagram.com/'+name+'/':'https://www.facebook.com/award.qa.'+index,
            commentUrl:key==='ig'?post+'c/'+id+'/':post+'?comment_id='+id};
        });
        const payload={schema:key==='ig'?'camp168-instagram-v1':'camp168-facebook-v1',postUrl:post,pageName:key==='ig'?'award.qa':'AwardQa',expected:count,comments,...(key==='ig'?{completion:'exhausted'}:{})};
        const source=useChromePost(payload),activity=active();
        activity.draw={rows:activity.comments.map((row,index)=>({...row,importNumber:index+1,status:'pass'})),want:count,fromChromeView:true};
        const canvas=document.createElement('canvas');canvas.width=canvas.height=128;
        const ctx=canvas.getContext('2d');ctx.fillStyle='#227766';ctx.fillRect(0,0,128,128);ctx.fillStyle='#eebbaa';ctx.fillRect(25,25,78,78);
        const data=canvas.toDataURL('image/jpeg',.8);
        portraitBooks.set(source,new Map(activity.comments.map(row=>[row.account,data])));
        render();
      },{key,count});
      await page.locator('#show-winners').click();
      await page.locator('#award-prize-input').fill(prize);
      await settle();
      await page.waitForFunction(expected=>document.querySelectorAll('#award-list canvas.portrait').length===expected,Math.min(count,20));
    }
    async function inspect(expected,label){
      await settle();
      const result=await page.evaluate(()=>{
        const root=$('award-page'),card=$('award-card'),list=$('award-list'),items=[...list.children],bounds=card.getBoundingClientRect(),grid=list.getBoundingClientRect();
        const inside=(small,big)=>small.left>=big.left-1&&small.right<=big.right+1&&small.top>=big.top-1&&small.bottom<=big.bottom+1;
        const rows=new Map();
        for(const item of items){const rect=item.getBoundingClientRect(),top=Math.round(rect.top);if(!rows.has(top))rows.set(top,[]);rows.get(top).push(rect);}
        const last=[...rows.values()].at(-1),center=last?(last[0].left+last.at(-1).right)/2:0;
        const prize=$('award-prize'),prizeBox=prize.getBoundingClientRect();
        return {people:items.length,columns:Number(root.dataset.columns),rows:rows.size,
          allInside:items.every(item=>inside(item.getBoundingClientRect(),bounds)),
          textFits:items.every(item=>{const label=item.querySelector('.award-name');return inside(label.getBoundingClientRect(),item.getBoundingClientRect())&&label.scrollWidth<=label.clientWidth+1;}),
          avatars:items.filter(item=>{const canvas=item.querySelector('canvas.portrait');return canvas&&canvas.width===128&&canvas.height===128;}).length,
          prizeFits:prize.hidden||(inside(prizeBox,bounds)&&prizeBox.bottom<=grid.top+1&&prize.scrollWidth<=prize.clientWidth+1),
          centeredLastRow:Math.abs(center-(grid.left+grid.right)/2)<=1,
          pageFooterInside:$('award-page-number').hidden||inside($('award-page-number').getBoundingClientRect(),bounds),
          noScroll:root.scrollHeight<=innerHeight+1,
          meta:$('award-meta').textContent,prizeText:prize.textContent,prizeHidden:prize.hidden,
          onlyWinnersOnCard:!card.querySelector('input,button,a')&&!/條件|關鍵字|測試結果|聖誕|高雄/.test(card.textContent)};
      });
      assert.equal(result.people,expected,label+': winner count');
      assert.equal(result.avatars,expected,label+': avatars');
      for(const key of ['allInside','textFits','prizeFits','centeredLastRow','pageFooterInside','noScroll','onlyWinnersOnCard'])assert(result[key],label+': '+key+' '+JSON.stringify(result));
      checks.push({label,...result});return result;
    }
    for(const viewport of [{width:1280,height:900},{width:1180,height:760},{width:390,height:844}]){
      await page.setViewportSize(viewport);
      for(const count of [1,6,10,20,21]){
        const label=viewport.width+'x'+viewport.height+'/'+count;
        await load('fb',count);
        await inspect(Math.min(count,20),label+'/controls');
        const csvBefore=await page.evaluate(()=>resultsCsv());
        await page.locator('#award-prize-input').fill(longPrize);
        assert.equal(await page.locator('#award-prize').textContent(),longPrize);
        await inspect(Math.min(count,20),label+'/long-prize');
        await page.locator('#award-clean').click();
        await inspect(Math.min(count,20),label+'/clean');
        await page.keyboard.press('Escape');
        assert.equal(await page.locator('#award-tools').isVisible(),true);
        await page.locator('#award-prize-input').fill('');
        const blank=await inspect(Math.min(count,20),label+'/blank-prize');
        assert.equal(blank.prizeHidden,true);
        assert.equal(await page.evaluate(()=>resultsCsv()),csvBefore,'Prize edits changed the original CSV.');
        if(count===21){
          await page.locator('#award-next').click();
          await page.waitForFunction(()=>document.querySelectorAll('#award-list canvas.portrait').length===1);
          await inspect(1,label+'/last-page');
          assert.equal(await page.locator('#award-page-number').textContent(),'2 / 2');
          await page.locator('#award-prize-input').focus();
          await page.keyboard.press('ArrowLeft');
          assert.equal(await page.locator('#award-page-number').textContent(),'2 / 2','Prize input arrow navigated pages.');
          await page.locator('#award-clean').focus();await page.keyboard.press('ArrowLeft');
          await page.waitForFunction(()=>document.querySelectorAll('#award-list canvas.portrait').length===20);
          await inspect(20,label+'/keyboard-prev');
        }
      }
      // Cover the remaining hero arrangements and every partial final row.
      for(const count of [2,3,4,5,7,8,9,11,12,13,14,15,16,17,18,19]){
        await load('fb',count,'');
        await inspect(count,viewport.width+'x'+viewport.height+'/'+count+'/remaining-layout');
      }
    }
    await page.setViewportSize({width:1280,height:900});
    await load('fb',10,'粉專獎項');
    await page.locator('#award-event').fill('自訂活動標題');await settle();
    assert.equal(await page.locator('#award-title').textContent(),'自訂活動標題');
    assert.equal(await page.locator('#award-prize').textContent(),'粉專獎項');
    await page.locator('#award-close').click();
    await load('ig',6,'Instagram 獎項');
    await inspect(6,'instagram/avatars');
    await page.locator('#award-close').click();
    await page.locator('#fb').click();await page.locator('#show-winners').click();await settle();
    assert.equal(await page.locator('#award-prize-input').inputValue(),'粉專獎項');
    assert.equal(await page.locator('#award-title').textContent(),'自訂活動標題');
    await page.locator('#award-close').click();
    await page.locator('#ig').click();await page.locator('#show-winners').click();await settle();
    assert.equal(await page.locator('#award-prize-input').inputValue(),'Instagram 獎項');
    await page.locator('#award-prize-input').fill(asciiPrize);await inspect(6,'ascii-prize');
    await page.locator('#award-clean').click();await settle();
    await page.screenshot({path:path.join(output,'award-6-clean.png')});
    await page.keyboard.press('Escape');assert(await page.locator('#award-tools').isVisible());
    await page.keyboard.press('Escape');assert(await page.locator('main').isVisible());
    await load('fb',20,longPrize);await page.locator('#award-clean').click();await settle();
    await page.screenshot({path:path.join(output,'award-20-clean.png')});
    await page.keyboard.press('Escape');
    await page.locator('#award-event').fill('活動標題'.repeat(8));
    await inspect(20,'long-title-and-prize');
    await load('fb',1,'');
    await page.evaluate(()=>{portraitBooks.set(active().source,new Map());drawAwardPage();});await settle();
    assert.equal(await page.locator('#award-list canvas.portrait').count(),0);
    assert((await page.locator('#award-list .award-initial').textContent()).trim());
    assert.deepEqual(errors,[]);
    const report={source,liveDataUsed:false,randomDrawInvoked:false,checks:checks.length,viewports:3,
      counts:Array.from({length:21},(_,index)=>index+1),prizeMaxlength:await page.locator('#award-prize-input').getAttribute('maxlength'),
      platformPrizeAndTitleRetained:true,titleLive:true,prizeLive:true,blankPrizeHidden:true,
      longChineseAndAsciiPrize:true,portraitCanvas128:true,missingPortraitInitial:true,
      csvUnchanged:true,cleanEscapeAndNavigation:true,allRequestsIntercepted:true,results:checks};
    fs.writeFileSync(path.join(output,'checks.json'),JSON.stringify(report,null,2)+'\n');
    console.log(JSON.stringify({passed:true,checks:checks.length,liveDataUsed:false,randomDrawInvoked:false,temporaryReport:true}));
   }finally{
    await browser.close();
    assert.equal(path.dirname(fs.realpathSync(output)),fs.realpathSync(__dirname));
    assert.match(path.basename(output),/^\.qa-awards-/);
    fs.rmSync(output,{recursive:true,force:true});
  }
}
main().catch(error=>{console.error(error.message);process.exitCode=1;});
