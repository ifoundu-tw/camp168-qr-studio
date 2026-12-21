'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const dir=path.resolve(__dirname,'../desktop/draw/chrome');
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});
 try{
  const context=await browser.newContext({offline:true,serviceWorkers:'block'});
  const report={schema:'camp168-draw-debug-v1',code:'FBDBG-STALLED',counts:{expected:425,top:423,verifiedReplies:1,accounted:424,missing:1},trace:[]};
  await context.addInitScript(report=>{
    globalThis.chrome={runtime:{sendMessage:async()=>({ok:true,id:1,platform:'fb',style:'error',text:'採集未完成\n[FBDBG]\n'+JSON.stringify(report)})}};
    Object.defineProperty(navigator,'clipboard',{value:{writeText:async text=>{globalThis.copiedDebug=text;}}});
  },report);
  const errors=[];const page=await context.newPage();page.on('pageerror',error=>errors.push(error.message));
  await page.route('**/*',route=>{const file={'/':'popup.html','/popup.js':'popup.js','/popup.css':'popup.css'}[new URL(route.request().url()).pathname];return file?route.fulfill({path:path.join(dir,file)}):route.abort();});
  await page.goto('https://debug.test/');
  await page.locator('#debug-details').waitFor({state:'visible'});
  assert.equal(await page.locator('#status').textContent(),'採集未完成');
  await page.locator('#debug-details summary').click();
  assert.deepEqual(JSON.parse(await page.locator('#debug-report').inputValue()),report);
  await page.locator('#debug-copy').click();
  assert.deepEqual(JSON.parse(await page.evaluate(()=>copiedDebug)),report);
  assert.match(await page.locator('#debug-status').textContent(),/已複製/);
  await page.evaluate(()=>render({platform:'ig',style:'success',text:'已送達'}));
  assert.equal(await page.locator('#debug-details').isVisible(),false);
  assert.equal(await page.locator('#debug-report').inputValue(),'');
  await page.evaluate(()=>render({platform:'fb',style:'error',text:'失敗\n[FBDBG]\n{bad'}));
  assert.equal(await page.locator('#debug-details').isVisible(),false);
  assert.equal(await page.locator('#status').textContent(),'失敗');
  assert.deepEqual(errors,[]);
  console.log(JSON.stringify({passed:true,copy:true,normalViewClears:true,malformedSafe:true,liveDataUsed:false}));
 }finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
