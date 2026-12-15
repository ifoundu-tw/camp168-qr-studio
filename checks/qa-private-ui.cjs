const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {chromium} = require('playwright');

// Every request is fulfilled from workspace assets or an in-memory service.
// This browser has a fresh profile and cannot contact Facebook or local accounts.
const root = path.resolve(__dirname,'..');
const studioOrigin = 'https://camp168-qr.local';
const drawOrigin = 'https://draw.camp168-qr.local';
const calls = [];
const errors = [];
const clock = () => new Date().toISOString();
const initial = {
  id:'task-existing',name:'既有任務',pageId:'100',postInput:'https://www.facebook.com/100/posts/200',postId:'100_200',
  mode:'text',message:'活動資訊',keyword:'有興趣',publicReply:'已私',includeExisting:false,status:'paused',
  image:null,serials:[],createdAt:clock(),updatedAt:clock(),lastCheckedAt:clock(),nextCheckAt:null,
  counts:{total:3,pending:1,sent:1,publicSent:1,failed:0,uncertain:1,ignored:0,serialUsed:0,serialTotal:0},
  comments:[
    {id:'200_301',name:'',text:'有興趣，請提供資訊',privateStatus:'uncertain',publicStatus:'none',error:'送出結果不明',retryable:true,permalink:'https://evil.example/redirect'},
    {id:'200_302',name:'<img src=x onerror=window.xss=1>',text:'<script>window.xss=2</script>有興趣',privateStatus:'sent',publicStatus:'sent',error:'',retryable:false,permalink:'https://www.facebook.com/100/posts/200?comment_id=302'},
    {id:'200_303',name:'',text:'有興趣',privateStatus:'pending',publicStatus:'pending',error:'',retryable:false}
  ]
};
let tasks = [initial];
let sequence = 0;
let receiverWaiting = false;
let readOnly = false;
const snapshot = () => ({tasks:structuredClone(tasks),assets:[{platform:'fb',id:'100',name:'CAMP168 粉專'}],
  auth:{configured:true,status:'ready',message:''},readOnly});
const types = {'.html':'text/html','.js':'text/javascript','.css':'text/css','.ico':'image/x-icon'};
const json = (route,body,status = 200) => route.fulfill({status,contentType:'application/json',body:JSON.stringify(body)});

(async () => {
  const browser = await chromium.launch({headless:true,channel:'chrome'});
  const context = await browser.newContext({viewport:{width:940,height:740}});
  await context.addInitScript(() => {
    window.receivedPrivateMessages = [];
    window.addEventListener('message',event => {
      if (event.data?.type === 'camp168:private-tab') window.receivedPrivateMessages.push(event.data.active);
    });
  });
  await context.route('**/*',async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (![studioOrigin,drawOrigin].includes(url.origin)) {
      errors.push('Unexpected network: ' + url.origin);
      return route.abort();
    }
    if (request.method() === 'POST') {
      const body = request.postDataJSON();
      calls.push({path:url.pathname,body,headers:request.headers()});
      if (url.pathname.startsWith('/private/')) {
        assert.equal(request.headers()['x-draw-meta'],'1');
        assert.match(request.headers()['content-type'],/application\/json/);
        const action = url.pathname.split('/').at(-1);
        const selected = tasks.find(item => item.id === body.id);
        if (action === 'create') {
          tasks.unshift({...body,id:'task-' + ++sequence,status:'draft',postId:'',createdAt:clock(),updatedAt:clock(),comments:[],counts:{total:0,ignored:0,publicSent:0}});
        } else if (action === 'update') {
          assert.ok(['draft','paused'].includes(selected.status));
          Object.assign(selected,body,{updatedAt:clock()});
        } else if (action === 'start') {
          assert.notEqual(selected.status,'active');
          selected.status = 'active';
          selected.postId = '100_200';
          selected.nextCheckAt = new Date(Date.now() + 60000).toISOString();
          selected.updatedAt = clock();
        } else if (action === 'pause') {
          selected.status = 'paused';
          selected.updatedAt = clock();
        } else if (action === 'enrich') {
          assert.equal(body.postId,selected.postId);
          assert.equal(body.postUrl,'https://www.facebook.com/100/posts/200');
          assert.equal(body.rows[0].commentId,'303');
          for (const row of body.rows) {
            const known = selected.comments.filter(comment => comment.id === row.commentId || comment.id.endsWith('_' + row.commentId));
            if (known.length === 1 && !known[0].name) known[0].name = row.name;
          }
        } else if (action === 'retry') {
          assert.ok(!selected.comments.find(row => row.id === body.commentId)?.privateStatus.includes('uncertain'));
        }
        return json(route,snapshot());
      }
      if (url.pathname === '/chrome/start') { receiverWaiting = true; return json(route,{state:'waiting',extensionReady:true}); }
      if (url.pathname === '/chrome/close') { receiverWaiting = false; return json(route,{state:'idle'}); }
      if (url.pathname === '/chrome/poll' && receiverWaiting) return json(route,{state:'ready',payload:{schema:'camp168-facebook-v1',postUrl:'https://www.facebook.com/100/posts/200',comments:[{id:'303',name:'測試姓名'}]}});
      if (url.pathname === '/meta-login/state') return json(route,{configured:true,status:'ready',assets:snapshot().assets});
      if (url.pathname === '/meta-login/begin') return json(route,{opened:true});
      return json(route,{state:'waiting'});
    }
    const directory = url.origin === studioOrigin ? 'dist' : 'desktop/draw/public';
    const file = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
    if (file.includes('..')) return route.abort();
    try {
      const bytes = await fs.readFile(path.join(root,directory,file));
      return route.fulfill({status:200,contentType:types[path.extname(file)] || 'application/octet-stream',body:bytes});
    } catch { return route.fulfill({status:404,body:''}); }
  });
  const page = await context.newPage();
  page.on('pageerror',error => errors.push(error.message));
  try {
    await page.goto(studioOrigin);
    await page.locator('[data-category="private"]').click();
    await page.locator('#privateTool iframe').waitFor();
    const frame = page.frameLocator('#privateTool iframe');
    const privateFrame = page.frames().find(frame => frame.url() === drawOrigin + '/private.html');
    await frame.locator('#task-title').waitFor({state:'visible'});
    assert.equal(await frame.locator('#task-title').textContent(),'既有任務');
    assert.deepEqual(await privateFrame.evaluate(() => window.receivedPrivateMessages),[true]);
    assert.equal(calls.filter(call => /\/(start|retry|enrich)$/.test(call.path)).length,0,'opening tool never starts tasks or names');
    await page.locator('[data-category="codes"]').click();
    await page.waitForTimeout(60);
    assert.equal(await privateFrame.evaluate(() => window.receivedPrivateMessages.at(-1)),false);
    await page.locator('[data-category="private"]').click();
    await page.waitForTimeout(60);
    assert.equal(await privateFrame.evaluate(() => window.receivedPrivateMessages.at(-1)),true);

    await frame.locator('#results-tab').click();
    assert.equal(await frame.locator('#count-names').textContent(),'2');
    assert.equal(await frame.locator('#comment-rows img').count(),0);
    assert.equal(await frame.locator('#comment-rows script').count(),0);
    assert.equal(await privateFrame.evaluate(() => window.xss),undefined);
    assert.match(await frame.locator('#comment-rows').textContent(),/<img src=x/);
    assert.equal(await frame.locator('#comment-rows tr').first().locator('button').count(),0,'uncertain has no resend');
    assert.equal(await frame.locator('#comment-rows a[href*="evil"]').count(),0,'outbound URLs stay on Facebook');
    assert.equal(await frame.locator('#uncertain-help').isVisible(),true);
    await frame.locator('#enrich-names').click();
    await frame.locator('#enrich-status').filter({hasText:'已補上 1'}).waitFor();
    assert.equal(tasks.find(item => item.id === 'task-existing').comments[2].id,'200_303');
    assert.equal(await frame.locator('#count-names').textContent(),'1');
    await page.screenshot({path:path.join(__dirname,'qa-private-desktop.png'),fullPage:false});

    // Invalid external input is rejected before a request leaves the page.
    await frame.locator('#create-name').fill('新活動');
    await frame.locator('#create-page').selectOption('100');
    await frame.locator('#create-post').fill('https://example.com/post');
    await frame.locator('#create-task').click();
    assert.equal(calls.filter(call => call.path === '/private/create').length,0);
    assert.equal(await frame.locator('#create-error').isVisible(),true);
    await frame.locator('#create-post').fill('https://www.facebook.com/100/posts/200');
    await frame.locator('#create-task').click();
    await frame.locator('#task-title').filter({hasText:'新活動'}).waitFor();
    const created = tasks[0];
    assert.equal(created.status,'draft');
    assert.equal(created.includeExisting,false);
    assert.equal(created.keyword,'有興趣');
    assert.equal(created.publicReply,'已私');
    assert.equal(calls.filter(call => call.path === '/private/start').length,0);
    await frame.locator('#task-start').click();
    assert.match(await frame.locator('#settings-error').textContent(),/私訊文字/);
    assert.equal(calls.filter(call => call.path === '/private/start').length,0);
    await frame.locator('#edit-message').fill('尚未儲存的訊息');
    assert.equal(await frame.locator('#task-start').isDisabled(),true);
    await page.waitForTimeout(3250);
    assert.equal(await frame.locator('#edit-message').inputValue(),'尚未儲存的訊息','poll preserves unsaved edits');
    await frame.locator('#save-task').click();
    await frame.locator('#save-task').waitFor({state:'visible'});
    await frame.locator('#task-start').waitFor({state:'visible'});
    await page.waitForTimeout(100);
    assert.equal(created.message,'尚未儲存的訊息');
    assert.equal(calls.filter(call => call.path === '/private/start').length,0,'saving never activates');

    // Image MIME/size and decoded local preview are validated without uploads.
    await frame.locator('#edit-mode').selectOption('image');
    await frame.locator('#edit-image').setInputFiles({name:'large.png',mimeType:'image/png',buffer:Buffer.alloc(2 * 1024 * 1024 + 1)});
    assert.match(await frame.locator('#settings-error').textContent(),/2 MB/);
    await frame.locator('#edit-image').setInputFiles({name:'fake.png',mimeType:'image/png',buffer:Buffer.from('not an image')});
    await frame.locator('#settings-error').filter({hasText:'格式與檔案內容不符'}).waitFor();
    const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a9XcAAAAASUVORK5CYII=','base64');
    await frame.locator('#edit-image').setInputFiles({name:'tiny.png',mimeType:'image/png',buffer:png});
    await frame.locator('#image-preview-wrap').waitFor({state:'visible'});
    assert.equal(await frame.locator('#image-preview').evaluate(img => img.complete && img.naturalWidth > 0),true);
    await frame.locator('#save-task').click();
    await page.waitForTimeout(100);
    assert.match(created.image.dataUrl,/^data:image\/png;base64,/);
    assert.equal(created.mode,'image');
    assert.equal(created.message,'');
    assert.equal(calls.filter(call => call.path === '/private/start').length,0);

    await frame.locator('#edit-mode').selectOption('serial');
    await frame.locator('#edit-serials').fill('CODE1\nCODE1');
    await frame.locator('#edit-template').fill('您的序號：{序號}');
    const savesBefore = calls.filter(call => call.path === '/private/update').length;
    await frame.locator('#save-task').click();
    assert.match(await frame.locator('#settings-error').textContent(),/重複/);
    assert.equal(calls.filter(call => call.path === '/private/update').length,savesBefore);
    await frame.locator('#edit-serials').fill('CODE1\nCODE2');
    await frame.locator('#edit-template').fill('沒有替代欄位');
    await frame.locator('#save-task').click();
    assert.match(await frame.locator('#settings-error').textContent(),/\{序號\}/);
    await frame.locator('#edit-template').fill('您的序號：{序號}');
    await frame.locator('#save-task').click();
    await page.waitForTimeout(100);
    assert.deepEqual(created.serials,['CODE1','CODE2']);
    assert.equal(created.message,'您的序號：{序號}');
    await frame.locator('#task-start').click();
    await frame.locator('#task-status').filter({hasText:'處理中'}).waitFor();
    assert.equal(calls.filter(call => call.path === '/private/start').length,1,'only explicit start activates');
    assert.equal(await frame.locator('#edit-name').isDisabled(),true);
    await frame.locator('#task-pause').click();
    await frame.locator('#task-status').filter({hasText:'已暫停'}).waitFor();
    assert.equal(await frame.locator('#edit-name').isDisabled(),false);

    // Draft edits survive selection changes and active records stay available.
    await frame.locator('#settings-tab').click();
    await frame.locator('#edit-name').fill('未儲存名稱');
    await frame.locator('.task-item').filter({hasText:'既有任務'}).click();
    await frame.locator('.task-item').filter({hasText:'新活動'}).click();
    assert.equal(await frame.locator('#edit-name').inputValue(),'未儲存名稱');
    await page.screenshot({path:path.join(__dirname,'qa-private-settings.png'),fullPage:false});
    const desktopOverflow = await privateFrame.evaluate(() => ({width:document.documentElement.scrollWidth > innerWidth,height:document.documentElement.scrollHeight > innerHeight + 2}));
    assert.equal(desktopOverflow.width,false,'desktop content fits horizontally');
    console.log('Desktop frame overflow:',desktopOverflow);

    await page.setViewportSize({width:375,height:844});
    await page.screenshot({path:path.join(__dirname,'qa-private-narrow.png'),fullPage:false});
    assert.equal(await privateFrame.evaluate(() => document.documentElement.scrollWidth > innerWidth),false,'narrow content fits horizontally');
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth),false,'main navbar fits narrow viewport');
    readOnly = true;
    await page.waitForTimeout(3250);
    assert.equal(await frame.locator('#task-start').isDisabled(),true);
    assert.equal(await frame.locator('#create-task').isDisabled(),true);
    assert.equal(await frame.locator('#edit-name').isDisabled(),true);
    assert.deepEqual(errors,[]);
    console.log('PASS private UI: isolated navigation, explicit activation, text/image/serial validation, pause, name enrichment, uncertain safeguards, XSS, retained edits, responsive layout, read-only lease.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
