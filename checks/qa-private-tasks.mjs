// Offline contract tests: no Facebook request or message can leave this process.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {createPrivateTasks} from '../desktop/draw/private-tasks.mjs';
import {createPrivateGraph,PrivateGraphError} from '../desktop/draw/private-graph.mjs';

const originalFetch = globalThis.fetch;
globalThis.fetch = () => assert.fail('Real network is forbidden in private-task QA');
const date = Date.parse('2026-12-16T02:00:00Z');
const pageId = '600001', postId = pageId + '_700001';
const token = 'SYNTHETIC_PRIVATE_TOKEN_123456', proof = 'a'.repeat(64);
const asset = {platform:'fb',id:pageId,name:'測試粉專',token,proof};
const comment = (id, extra = {}) => ({id:'700001_' + id,text:'有興趣',name:'',authorId:'800001',
  createdTime:'2026-12-16T01:50:00Z',byPage:false,...extra});
const config = {name:'測試任務',pageId,postInput:postId,mode:'text',message:'謝謝留言',publicReply:'已私',keyword:'有興趣',includeExisting:false};
const engines = [];
function memory(initial = null) {
  let value = structuredClone(initial), fail = false;
  const writes = [];
  return {load:async () => structuredClone(value), save:async next => {
    if (fail) throw new Error('synthetic disk error');
    value = structuredClone(next); writes.push(structuredClone(next));
  }, snapshot:() => structuredClone(value), writes, fail:() => { fail = true; }};
}
function setup({store = memory(), comments = [], graphOptions = {}, initialCredential = true, now = () => date} = {}) {
  const calls = [], source = [...comments];
  let available = initialCredential;
  const login = {state:async () => ({configured:true,status:'ready',assets:[asset],savedAssets:[asset]}),
    getAsset:() => undefined,savePrivateCredential:async () => { available = true; },
    getPrivateAsset:async () => available ? asset : undefined};
  const graph = {
    resolvePost:async () => ({id:postId,title:'測試貼文',url:'https://www.facebook.com/test/posts/700001'}),
    listComments:async () => structuredClone(source),
    uploadImage:async () => ({attachmentId:'990001'}),
    sendPrivate:async args => {
      calls.push(['private',args.commentId,args.text,args.attachmentId]);
      const durable = store.snapshot().tasks.flatMap(task => task.comments).find(row => row.id === args.commentId);
      assert.equal(durable.privateStatus,'sending','Private intent must be durable before sending');
      return {id:'mid.synthetic.' + args.commentId};
    },
    sendPublic:async args => {
      calls.push(['public',args.commentId,args.text]);
      const durable = store.snapshot().tasks.flatMap(task => task.comments).find(row => row.id === args.commentId);
      assert.equal(durable.privateStatus,'sent','Public reply requires durable private success');
      assert.equal(durable.publicStatus,'sending','Public intent must be durable before sending');
      return {id:'990001_' + args.commentId.split('_').at(-1)};
    },...graphOptions};
  const engine = createPrivateTasks({login,store,graph,now,intervalMs:3600000}); engines.push(engine);
  return {engine,store,calls,source,graph,login,clearCredential:() => { available = false; }};
}
async function draft(f, changes = {}) {
  const state = await f.engine.dispatch('create',{...config,...changes});
  return state.tasks.at(-1).id;
}
async function drain(engine) {
  // Start/check background jobs are scheduled on a zero-delay timer.
  await new Promise(resolve => setTimeout(resolve,5));
  return engine.dispatch('state');
}
async function check(f,id) {
  await f.engine.dispatch('check',{id});
  return drain(f.engine);
}
function noSecrets(value) {
  const serialized = JSON.stringify(value);
  assert(!serialized.includes(token)); assert(!serialized.includes(proof));
  assert(!/"token"|"proof"|"secret"/.test(serialized));
}
let passed = 0;
async function test(name, work) {
  await work(); passed++; process.stdout.write('ok ' + name + '\n');
}

try {
  await test('draft defaults, validation and baseline send only newly discovered comments',async () => {
    const f = setup({comments:[comment('1')]}); await f.engine.init();
    const id = await draft(f,{message:''});
    assert.equal((await f.engine.dispatch('state')).tasks[0].status,'draft');
    await assert.rejects(f.engine.dispatch('start',{id}),/填寫私訊/);
    await f.engine.dispatch('update',{id,message:'謝謝留言'});
    const started = await f.engine.dispatch('start',{id});
    assert.equal(started.tasks[0].status,'active'); assert.equal(f.calls.length,0,'Start must return without sending');
    await drain(f.engine); assert.equal(f.calls.length,0);
    f.source.push(comment('2'));
    const state = await check(f,id);
    assert.deepEqual(f.calls.map(call => call.slice(0,2)),[['private','700001_2'],['public','700001_2']]);
    assert.equal(state.tasks[0].counts.publicSent,1); assert.equal(state.tasks[0].counts.ignored,1);
    await check(f,id); assert.equal(f.calls.length,2);
    noSecrets(state); noSecrets(f.engine.diagnostics());
    assert.deepEqual(Object.keys(f.engine.diagnostics()).sort(),['active','blocked','done','draft','failed','lastScanAt','paused','readOnly','ready','tasks','uncertain'].sort());
  });

  await test('serials are reserved exactly once, survive definite failure, and do not cross-task duplicate',async () => {
    const f = setup({comments:[comment('11'),comment('12')]});
    const send = f.graph.sendPrivate; let failOnce = true;
    f.graph.sendPrivate = async args => {
      if (args.commentId === '700001_11' && failOnce) { failOnce = false; throw new PrivateGraphError('明確拒絕',{outcome:'failed'}); }
      return send(args);
    };
    const id = await draft(f,{mode:'serial',message:'序號：{序號}',serials:['A1','A2','A3'],includeExisting:true});
    await f.engine.dispatch('start',{id}); let state = await drain(f.engine);
    assert.equal(state.tasks[0].comments.find(row => row.id === '700001_11').serial,'A1');
    assert.equal(state.tasks[0].comments.find(row => row.id === '700001_12').serial,'A2');
    await f.engine.dispatch('retry',{id,commentId:'700001_11'});
    assert.equal(f.calls.find(call => call[1] === '700001_11')[2],'序號：A1');
    await f.engine.dispatch('pause',{id});
    const second = await draft(f,{mode:'serial',message:'序號：{序號}',serials:['A1','A2','A3'],includeExisting:true});
    f.source.push(comment('13'));
    await f.engine.dispatch('start',{id:second}); state = await drain(f.engine);
    assert.equal(state.tasks[1].comments.find(row => row.id === '700001_13').serial,'A3');
    assert.equal(f.calls.filter(call => call[0] === 'private').length,3);
    assert.equal(state.tasks[1].comments.filter(row => row.skipReason === 'duplicate').length,2);
  });

  await test('public failure retries only public; unknown private outcome cannot retry',async () => {
    const f = setup({comments:[comment('21')]});
    const send = f.graph.sendPublic; let fails = true;
    f.graph.sendPublic = async args => { if (fails) { fails = false; throw new PrivateGraphError('公開回覆被拒絕',{outcome:'failed'}); } return send(args); };
    const id = await draft(f,{includeExisting:true}); await f.engine.dispatch('start',{id}); await drain(f.engine);
    await f.engine.dispatch('retry',{id,commentId:'700001_21'});
    assert.equal(f.calls.filter(call => call[0] === 'private').length,1);
    assert.equal(f.calls.filter(call => call[0] === 'public').length,1);
    f.graph.sendPrivate = async () => { throw new Error('synthetic timeout ' + token); };
    f.source.push(comment('22'));
    const state = await check(f,id);
    const row = state.tasks[0].comments.find(item => item.id === '700001_22');
    assert.equal(row.privateStatus,'uncertain'); assert.equal(row.publicStatus,'none'); assert.equal(row.retryable,false);
    await assert.rejects(f.engine.dispatch('retry',{id,commentId:row.id}),/人工確認/);
    noSecrets(state);
  });

  await test('restart recovers in-flight intent as uncertain and retains explicit activation',async () => {
    const f = setup({comments:[comment('31')]});
    const id = await draft(f,{includeExisting:true}); await f.engine.dispatch('start',{id}); await drain(f.engine);
    const saved = f.store.snapshot(), row = saved.tasks[0].comments[0];
    row.privateStatus = 'sending'; row.publicStatus = 'none';
    const ledger = Object.values(saved.ledger)[0]; ledger.privateStatus = 'sending'; ledger.publicStatus = 'none';
    const restored = setup({store:memory(saved),comments:[comment('31')]});
    const state = await restored.engine.init();
    assert.equal(state.tasks[0].status,'active'); assert.equal(state.tasks[0].comments[0].privateStatus,'uncertain');
    assert.equal(Object.values(restored.store.snapshot().ledger)[0].privateStatus,'uncertain');
    await restored.engine.dispatch('check',{id}); assert.equal(restored.calls.length,0);
    await assert.rejects(restored.engine.dispatch('retry',{id,commentId:'700001_31'}),/人工確認/);
  });

  await test('auth loss blocks durably and configuration edits never activate',async () => {
    const f = setup(); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    f.clearCredential(); f.source.push(comment('41'));
    let state = await check(f,id); assert.equal(state.tasks[0].status,'blocked'); assert.equal(f.calls.length,0);
    state = await f.engine.dispatch('update',{id,message:'新內容'}); assert.equal(state.tasks[0].status,'blocked');
    assert.equal(f.store.snapshot().tasks[0].status,'blocked');
  });

  await test('partial scans and over-limit lists never advance scan time or send',async () => {
    let current = date;
    const f = setup({now:() => current}); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    const before = f.store.snapshot().tasks[0].lastCheckedAt; current += 120000;
    f.graph.listComments = async () => { throw new PrivateGraphError('留言分頁未完成，未處理不完整名單。'); };
    let state = await check(f,id); assert.equal(state.tasks[0].lastCheckedAt,before); assert.equal(f.calls.length,0);
    f.graph.listComments = async () => Array.from({length:5001},(_,i) => comment(String(100000 + i)));
    state = await check(f,id); assert.equal(state.tasks[0].lastCheckedAt,before); assert.equal(f.calls.length,0);
  });

  await test('self, expired, unavailable, unmatched and undated comments are ignored',async () => {
    const f = setup({comments:[comment('51',{byPage:true}),comment('52',{createdTime:'2026-12-01T00:00:00Z'}),
      comment('53',{canReplyPrivately:false}),comment('54',{canComment:false}),comment('55',{text:'其他留言'}),
      comment('56',{createdTime:''}),comment('57',{text:'已私'}),comment('58')]});
    const id = await draft(f,{includeExisting:true}); await f.engine.dispatch('start',{id}); const state = await drain(f.engine);
    assert.equal(state.tasks[0].counts.ignored,7); assert.equal(state.tasks[0].counts.publicSent,1);
    assert.deepEqual(f.calls.map(call => call[1]),['700001_58','700001_58']);
  });

  await test('single active owner per post, and concurrent checks deduplicate',async () => {
    const f = setup(); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    const second = await draft(f); await assert.rejects(f.engine.dispatch('start',{id:second}),/執行中/);
    f.source.push(comment('61'));
    await Promise.all([f.engine.dispatch('check',{id}),f.engine.dispatch('check',{id}),f.engine.dispatch('check',{id})]);
    await drain(f.engine);
    assert.equal(f.calls.length,2);
  });

  await test('status and immediate pause stay responsive during a send and stop the next row',async () => {
    const f = setup(); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    let release, entered;
    const waiting = new Promise(resolve => { release = resolve; });
    const started = new Promise(resolve => { entered = resolve; });
    const send = f.graph.sendPrivate;
    f.graph.sendPrivate = async args => { entered(); await waiting; return send(args); };
    f.source.push(comment('62'),comment('63'));
    const check = f.engine.dispatch('check',{id}); await started;
    const state = await f.engine.dispatch('state'); assert.equal(state.tasks[0].comments.find(row => row.id === '700001_62').privateStatus,'sending');
    const pause = f.engine.dispatch('pause',{id});
    assert.equal((await f.engine.dispatch('state')).tasks[0].status,'paused');
    await pause; // Pause persists and returns while the network promise is still blocked.
    assert.equal(f.store.snapshot().tasks[0].status,'paused');
    release(); await check; await drain(f.engine);
    assert.equal(f.calls.filter(call => call[0] === 'private').length,1);
    assert.equal(f.calls[0][1],'700001_62');
    assert.equal(f.store.snapshot().tasks[0].status,'paused');
  });

  await test('a scan sends at most ten comment rows and rate limiting blocks the remaining queue',async () => {
    const f = setup(); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    f.source.push(...Array.from({length:12},(_,i) => comment(String(1000 + i))));
    let state = await check(f,id);
    assert.equal(state.tasks[0].counts.publicSent,10); assert.equal(state.tasks[0].counts.pending,2);
    f.graph.sendPrivate = async () => { throw new PrivateGraphError('頻率受限',{outcome:'failed',limited:true,code:613}); };
    state = await check(f,id); assert.equal(state.tasks[0].status,'blocked');
    assert.equal(state.tasks[0].counts.failed,1); assert.equal(state.tasks[0].counts.pending,1);
  });

  await test('cleared credentials are checked again after the durable sending save',async () => {
    const store = memory(); let f, revoked = false;
    const baseSave = store.save;
    store.save = async value => {
      await baseSave(value);
      if (!revoked && value.tasks.some(task => task.comments.some(row => row.privateStatus === 'sending'))) { revoked = true; f.clearCredential(); }
    };
    f = setup({store}); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    f.source.push(comment('64'));
    const state = await check(f,id);
    assert.equal(f.calls.length,0); assert.equal(state.tasks[0].status,'blocked');
    assert.equal(state.tasks[0].comments[0].privateStatus,'failed');
  });

  await test('success followed by a failed acknowledgement save never sends the public reply',async () => {
    const f = setup(); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    const send = f.graph.sendPrivate;
    f.graph.sendPrivate = async args => { const result = await send(args); f.store.fail(); return result; };
    f.source.push(comment('65'));
    const state = await check(f,id);
    assert.equal(f.calls.length,1); assert.equal(state.readOnly,true);
    assert.equal(state.tasks[0].comments[0].privateStatus,'uncertain');
    assert.equal(f.store.snapshot().tasks[0].comments[0].privateStatus,'sending');
  });

  await test('partial optional names require known ID and verified same-post suffix',async () => {
    const f = setup({comments:[comment('71'),comment('72',{name:'原姓名'}),comment('73')]});
    const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    await assert.rejects(f.engine.dispatch('enrich',{id,postId,rows:[{commentId:'71',name:'某人'}]}),/已驗證/);
    await assert.rejects(f.engine.dispatch('enrich',{id,postId,postUrl:'https://www.facebook.com/test/posts/999999',rows:[{commentId:'71',name:'某人'}]}),/不符/);
    const state = await f.engine.dispatch('enrich',{id,postId,postUrl:'https://m.facebook.com/test/posts/700001?mibextid=test',
      rows:[{commentId:'71',name:'某人'},{commentId:'700001_72',name:'衝突姓名'},{commentId:'9999',name:'未知'}]});
    assert.equal(state.tasks[0].comments.find(row => row.id === '700001_71').name,'某人');
    assert.equal(state.tasks[0].comments.find(row => row.id === '700001_72').name,'原姓名');
    assert.equal(state.tasks[0].comments.length,3); assert.equal(f.calls.length,0);
  });

  await test('disk failure before intent prevents all external sends',async () => {
    const f = setup(); const id = await draft(f); await f.engine.dispatch('start',{id}); await drain(f.engine);
    f.source.push(comment('81')); f.store.fail();
    const state = await check(f,id); assert.equal(f.calls.length,0); assert.equal(state.readOnly,true);
  });

  await test('single-store lease blocks competing engine, then reacquires after exit',async () => {
    let holder = false;
    const stored = memory();
    const lease = () => ({...stored,acquire:async () => { if (holder) { const e = new Error('locked'); e.code = 'PRIVATE_STORE_LOCKED'; throw e; } holder = true; },release:async () => { holder = false; }});
    const a = setup({store:lease()}), b = setup({store:lease()});
    await a.engine.init(); const blocked = await b.engine.init(); assert.equal(blocked.readOnly,true);
    await assert.rejects(b.engine.dispatch('create',config),/另一個程式/);
    await a.engine.close(); assert.equal((await b.engine.dispatch('state')).readOnly,false);
  });

  await test('image mode uploads once and sends one attachment private message per comment',async () => {
    const f = setup({comments:[comment('91')]}); let uploads = 0;
    f.graph.uploadImage = async () => { uploads++; return {attachmentId:'990001'}; };
    const id = await draft(f,{mode:'image',message:'不應另送文字',image:{dataUrl:'data:image/png;base64,aGVsbG8=',name:'fixture.png'},includeExisting:true});
    await f.engine.dispatch('start',{id}); await drain(f.engine); await check(f,id);
    assert.equal(uploads,1); assert.equal(f.calls.filter(call => call[0] === 'private').length,1); assert.equal(f.calls[0][3],'990001');
  });

  await test('start shares one overall 100-second deadline across resolve, baseline and image upload',async () => {
    const f = setup(), signals = [], timeouts = [];
    f.graph.resolvePost = async args => { signals.push(args.signal); return {id:postId,title:'fixture',url:'https://www.facebook.com/test/posts/700001'}; };
    f.graph.listComments = async args => { signals.push(args.signal); return []; };
    f.graph.uploadImage = async args => { signals.push(args.signal); return {attachmentId:'990001'}; };
    const id = await draft(f,{mode:'image',image:{dataUrl:'data:image/png;base64,aGVsbG8='}});
    const timeout = AbortSignal.timeout;
    AbortSignal.timeout = milliseconds => { timeouts.push(milliseconds); return timeout(milliseconds); };
    try { await f.engine.dispatch('start',{id}); }
    finally { AbortSignal.timeout = timeout; }
    assert.equal(signals.length,3); assert(signals[0] instanceof AbortSignal);
    assert(signals.every(signal => signal === signals[0])); assert.deepEqual(timeouts,[100000]);
    await drain(f.engine);
  });

  await test('Graph resolves owned posts, paginates by cursor, and never puts token in URLs',async () => {
    const requests = [];
    const graph = createPrivateGraph({fetchImpl:async (url,options) => {
      requests.push([url.href,options]);
      assert.equal(url.origin,'https://graph.facebook.com'); assert.equal(options.headers.Authorization,'Bearer ' + token);
      assert(!url.searchParams.has('access_token')); assert.equal(url.searchParams.get('appsecret_proof'),proof);
      if (url.pathname.endsWith('/' + postId)) return Response.json({id:postId,from:{id:pageId},message:'測試',permalink_url:'https://www.facebook.com/test/posts/700001'});
      if (url.pathname.endsWith('/comments')) return Response.json(url.searchParams.get('after') ? {data:[{id:'700001_102',message:'B',created_time:'2026-12-16T01:00:00Z'}]} :
        {data:[{id:'700001_101',message:'A',from:{id:'800001',name:'Name'},created_time:'2026-12-16T01:00:00Z',can_reply_privately:true}],
          paging:{next:'https://evil.example/?access_token=NEVER_FOLLOW_THIS',cursors:{after:'cursor-2'}}});
      throw new Error('unexpected');
    }});
    const post = await graph.resolvePost({pageId,input:'https://www.facebook.com/test/posts/700001',credential:asset}); assert.equal(post.id,postId);
    const rows = await graph.listComments({pageId,postId,credential:asset}); assert.equal(rows.length,2); assert.equal(rows[0].name,'Name'); assert.equal(requests.length,3);
    await assert.rejects(graph.resolvePost({pageId,input:'123456_700001',credential:asset}),/不屬於/);
    await assert.rejects(graph.resolvePost({pageId,input:'https://evil.example/posts/700001',credential:asset}),/無法辨識/);
    const contradictory = createPrivateGraph({fetchImpl:async () => Response.json({id:postId,from:{id:'999999'}})});
    await assert.rejects(contradictory.resolvePost({pageId,input:postId,credential:asset}),/不屬於/);
  });

  await test('pfbid metadata resolves only agreeing canonical post IDs before authenticated ownership validation',async () => {
    const requests = [], url = 'https://www.facebook.com/NUITOUTDOOR/posts/pfbidQA123';
    const canonical = 'https://www.facebook.com/NUITOUTDOOR/posts/some-slug/700001/';
    const shared = AbortSignal.timeout(100000);
    const graph = createPrivateGraph({fetchImpl:async (target,options) => {
      requests.push([target.href,options]);
      if (target.hostname !== 'graph.facebook.com') {
        assert.equal(options.redirect,'manual'); assert.equal(options.credentials,'omit');
        assert.deepEqual(options.headers,{Accept:'text/html'});
        assert(!target.href.includes(proof)); assert(!target.href.includes(token)); assert(options.signal instanceof AbortSignal);
        if (target.hostname === 'www.facebook.com') return new Response('',{status:302,headers:{Location:'https://m.facebook.com/NUITOUTDOOR/posts/pfbidQA123'}});
        return new Response('<html><head><meta content="'+canonical+'?a=1&amp;b=2" property="og:url"><link href=\''+canonical+'\' rel="canonical"></head></html>',{headers:{'Content-Type':'text/html; charset=utf-8'}});
      }
      assert.equal(options.headers.Authorization,'Bearer '+token); assert.equal(target.searchParams.get('appsecret_proof'),proof);
      assert.equal(target.pathname,'/v27.0/'+postId); assert.equal(options.signal,shared);
      return Response.json({id:postId,from:{id:pageId},permalink_url:canonical});
    }});
    const resolved = await graph.resolvePost({pageId,input:url,credential:asset,signal:shared});
    assert.equal(resolved.id,postId); assert.equal(requests.length,3);
    assert.equal((await graph.resolvePost({pageId,input:canonical,credential:asset,signal:shared})).id,postId);
    const f = setup(); const id = await draft(f,{postInput:canonical});
    assert.equal((await f.engine.dispatch('state')).tasks.find(task=>task.id===id).postInput,canonical);
    const denied = createPrivateGraph({fetchImpl:async target => target.hostname !== 'graph.facebook.com' ?
      new Response('<html><head><link rel="canonical" href="'+canonical+'"></head></html>',{headers:{'Content-Type':'text/html'}}) :
      Response.json({id:postId,from:{id:'999999'}})});
    await assert.rejects(denied.resolvePost({pageId,input:url,credential:asset}),/不屬於/);
  });

  await test('pfbid metadata rejects mismatches, unsafe redirects, oversized or unrelated HTML without arbitrary lookup',async () => {
    const input = 'https://www.facebook.com/NUITOUTDOOR/posts/pfbidQA123';
    const canonical = 'https://www.facebook.com/NUITOUTDOOR/posts/slug/700001/';
    const html = body => new Response(body,{headers:{'Content-Type':'text/html'}});
    const fixtures = [
      () => { throw new Error('synthetic HTML failure'); },
      () => new Response('',{status:302,headers:{Location:'https://evil.example/posts/700001'}}),
      () => new Response('',{status:302,headers:{Location:'http://www.facebook.com/test/posts/700001'}}),
      () => new Response('',{status:302,headers:{Location:'https://www.facebook.com/test/posts/700001?access_token=NEVER'}}),
      () => new Response('',{status:302,headers:{Location:input}}),
      () => new Response('<head></head>',{headers:{'Content-Type':'application/json'}}),
      () => new Response('<head></head>',{headers:{'Content-Type':'text/html','Content-Length':String(2*1024*1024+1)}}),
      () => html('x'.repeat(2*1024*1024+1)),
      () => html('<html><head><meta property="og:url" content="'+canonical+'"><link rel="canonical" href="https://www.facebook.com/test/posts/700002/"></head></html>'),
      () => html('<html><head><meta property="og:url" content="https://evil.example/test/posts/700001"><link rel="canonical" href="'+canonical+'"></head></html>'),
      () => html('<html><head><!-- <link rel="canonical" href="'+canonical+'"> --><script>var fake=\'<meta property="og:url" content="'+canonical+'">\';</script></head><body>story_fbid=700001</body></html>'),
      () => html('<html><head></head><body><link rel="canonical" href="'+canonical+'"></body></html>'),
      () => html('<html><head><link rel="canonical" href="https://www.facebook.com/test/photos/700001"></head></html>')
    ];
    for (const fixture of fixtures) {
      let publicRequests = 0, graphRequests = 0;
      const graph = createPrivateGraph({fetchImpl:async (url,options) => {
        assert(['www.facebook.com','graph.facebook.com'].includes(url.hostname));
        if (url.hostname === 'graph.facebook.com') {
          graphRequests++; assert.equal(url.pathname,'/v27.0/'+pageId+'/published_posts');
          return Response.json({data:[]});
        }
        publicRequests++; assert(publicRequests <= 5); assert.deepEqual(options.headers,{Accept:'text/html'}); return fixture();
      }});
      await assert.rejects(graph.resolvePost({pageId,input,credential:asset}),/找不到/);
      assert.equal(graphRequests,1); assert(publicRequests>=1);
    }
    let fetched = false;
    const arbitrary = createPrivateGraph({fetchImpl:async () => { fetched=true; throw new Error('must not fetch'); }});
    await assert.rejects(arbitrary.resolvePost({pageId,input:'https://evil.example/test/posts/pfbidQA123',credential:asset}),/無法辨識/);
    assert.equal(fetched,false);
  });

  await test('pfbid reads only a small complete head even when the Facebook body exceeds two MiB',async () => {
    const canonical = 'https://www.facebook.com/NUITOUTDOOR/posts/slug/700001/';
    let cancelled = false, reads = 0;
    const parts = ['<html><head><meta property="og:url" content="'+canonical+'"><link rel="canonical" href="'+canonical+'"></he',
      'ad><body>', 'UNNEEDED_BODY'.repeat(300000)];
    const stream = new ReadableStream({
      pull(controller) {
        reads++;
        if (reads > 2) assert.fail('The HTML body was read after the head completed');
        controller.enqueue(new TextEncoder().encode(parts[reads-1]));
      },
      cancel() { cancelled = true; }
    },{highWaterMark:0});
    const graph = createPrivateGraph({fetchImpl:async url => url.hostname === 'graph.facebook.com' ?
      Response.json({id:postId,from:{id:pageId}}) :
      new Response(stream,{headers:{'Content-Type':'text/html','Content-Length':'2992039'}})});
    const resolved = await graph.resolvePost({pageId,input:'https://www.facebook.com/NUITOUTDOOR/posts/pfbidQA123',credential:asset});
    assert.equal(resolved.id,postId); assert.equal(reads,2); assert.equal(cancelled,true);
    for (const head of ['<html><head>'+ 'x'.repeat(2*1024*1024)+'</head>', '<html><head><link rel="canonical" href="'+canonical+'">']) {
      const rejected = createPrivateGraph({fetchImpl:async url => url.hostname === 'graph.facebook.com' ? Response.json({data:[]}) :
        new Response(head,{headers:{'Content-Type':'text/html','Content-Length':'2992039'}})});
      await assert.rejects(rejected.resolvePost({pageId,input:'https://www.facebook.com/NUITOUTDOOR/posts/pfbidQA123',credential:asset}),/找不到/);
    }
  });

  await test('Graph rejects incomplete pagination and classifies transport ambiguity versus auth denial',async () => {
    let requests = 0;
    const partial = createPrivateGraph({fetchImpl:async () => { requests++; return Response.json({data:[],paging:{next:'yes',cursors:{after:'same'}}}); }});
    await assert.rejects(partial.listComments({pageId,postId,credential:asset}),/分頁未完成/); assert.equal(requests,2);
    for (const mode of ['network','server','auth']) {
      const graph = createPrivateGraph({fetchImpl:async () => {
        if (mode === 'network') throw new Error(token);
        return Response.json({error:{code:mode === 'auth' ? 190 : 2,message:token}}, {status:mode === 'auth' ? 400 : 500});
      }});
      await assert.rejects(graph.sendPrivate({pageId,commentId:'700001_1',text:'hello',credential:asset}),error => {
        assert(!error.message.includes(token)); assert.equal(error.outcome,mode === 'auth' ? 'failed' : 'uncertain'); assert.equal(error.auth,mode === 'auth'); return true;
      });
    }
    const limited = createPrivateGraph({fetchImpl:async () => Response.json({error:{code:613,message:token}},{status:429})});
    await assert.rejects(limited.sendPrivate({pageId,commentId:'700001_1',text:'hello',credential:asset}),error => error.limited && error.outcome === 'failed');
  });

  await test('conversation routing failures are definite, block the task and never become auth or public replies',async () => {
    const message = '此對話目前由其他應用程式接管，請先完成對話交接後再重試。';
    for (const [code,subcode] of [[10,2018300],[100,2534037]]) {
      let attempts = 0;
      const transport = createPrivateGraph({fetchImpl:async () => {
        attempts++; return Response.json({error:{code,error_subcode:subcode,message:'untrusted '+token}},{status:400});
      }});
      await assert.rejects(transport.sendPrivate({pageId,commentId:'700001_1',text:'hello',credential:asset}),error => {
        assert.equal(error.routing,true); assert.equal(error.auth,false); assert.equal(error.outcome,'failed');
        assert.equal(error.message,message); assert.equal(error.code,code); assert.equal(error.subcode,subcode); return true;
      });
      const f = setup({comments:[comment('81'),comment('82')],graphOptions:{sendPrivate:transport.sendPrivate}});
      const id = await draft(f,{includeExisting:true}); await f.engine.dispatch('start',{id});
      const state = await drain(f.engine);
      assert.equal(attempts,2); assert.equal(state.tasks[0].status,'blocked'); assert.equal(state.tasks[0].lastError,message);
      const failed = state.tasks[0].comments.find(row=>row.id==='700001_81');
      assert.equal(failed.privateStatus,'failed'); assert.equal(failed.publicStatus,'none'); assert.equal(failed.error,message);
      assert.equal(state.tasks[0].comments.find(row=>row.id==='700001_82').privateStatus,'pending');
      assert.equal(f.store.snapshot().tasks[0].status,'blocked'); assert.equal(f.calls.length,0);
      await assert.rejects(f.engine.dispatch('check',{id}),/先啟動/); await drain(f.engine);
      assert.equal(attempts,2,'Blocked routing failures must never retry automatically'); noSecrets(state);
    }
    for (const [code,subcode,auth] of [[10,999999,true],[100,999999,false],[190,2018300,true]]) {
      const graph = createPrivateGraph({fetchImpl:async()=>Response.json({error:{code,error_subcode:subcode}},{status:400})});
      await assert.rejects(graph.sendPrivate({pageId,commentId:'700001_1',text:'hello',credential:asset}),error=>{
        assert.equal(error.routing,false); assert.equal(error.auth,auth); assert.equal(error.outcome,'failed'); return true;
      });
    }
  });

  await test('Graph sends private text or attachment using comment ID, then public comment reply',async () => {
    const bodies = [];
    const graph = createPrivateGraph({fetchImpl:async (url,options) => {
      assert(!url.href.includes(token)); assert.equal(options.headers.Authorization,'Bearer ' + token);
      if (url.pathname.endsWith('/message_attachments')) {
        assert(options.body instanceof FormData); assert.equal(JSON.parse(options.body.get('message')).attachment.payload.is_reusable,true);
        assert.equal(options.body.get('filedata').size,5); return Response.json({attachment_id:'990001'});
      }
      bodies.push([url.pathname,JSON.parse(options.body)]);
      return Response.json(url.pathname.endsWith('/messages') ? {message_id:'mid.synthetic'} : {id:'700001_900001'});
    }});
    await graph.sendPrivate({pageId,commentId:'700001_1',text:'Hello',credential:asset});
    const attachment = await graph.uploadImage({pageId,image:{dataUrl:'data:image/png;base64,aGVsbG8='},credential:asset});
    await graph.sendPrivate({pageId,commentId:'700001_2',text:'ignored',attachmentId:attachment.attachmentId,credential:asset});
    await graph.sendPublic({commentId:'700001_1',text:'已私',credential:asset});
    assert.deepEqual(bodies[0][1],{recipient:{comment_id:'700001_1'},message:{text:'Hello'}});
    assert.deepEqual(bodies[1][1],{recipient:{comment_id:'700001_2'},message:{attachment:{type:'image',payload:{attachment_id:'990001'}}}});
    assert.deepEqual(bodies[2][1],{message:'已私'});
  });

  await test('real host serial stdin loop returns check/state/pause while a synthetic send is blocked',async () => {
    const fixtureModules = {
      './meta-login.mjs':`export function createMetaLogin(){return {state:async()=>({configured:true,assets:[],savedAssets:[]}),getAsset:()=>undefined,savePrivateCredential:async()=>{},getPrivateAsset:async()=>({token:'SYNTHETIC_OFFLINE_TOKEN'}),close(){}}}`,
      './private-store.mjs':`export function createPrivateTaskStore(){let value=null;return {acquire:async()=>{},release:async()=>{},load:async()=>value,save:async(next)=>{value=structuredClone(next)}}}`,
      './diagnostics.mjs':`export async function recordDiagnostics(){};export async function recordChromeStatus(){};export async function recordPrivateStatus(){}`,
      './bridge.mjs':`export async function dispatch(){return {status:404,data:{}}}`,
      './receiver.mjs':`export function createReceiver(){return {close:async()=>{}}}`,
      './private-graph.mjs':`export class PrivateGraphError extends Error{};export function createPrivateGraph(){let lists=0;return {
        resolvePost:async()=>({id:'600001_700001',title:'offline',url:'https://www.facebook.com/test/posts/700001'}),
        listComments:async()=>++lists<3?[]:[1,2].map(id=>({id:'700001_'+id,text:'有興趣',authorId:'800001',createdTime:new Date().toISOString(),byPage:false})),
        sendPrivate:async()=>{process.stderr.write('PRIVATE_ENTERED\\n');await new Promise(r=>setTimeout(r,500));process.stderr.write('PRIVATE_SENT\\n');return {id:'mid.offline'}},
        sendPublic:async()=>{process.stderr.write('PUBLIC_SENT\\n');return {id:'700001_900001'}}}}`
    };
    const source = `import {registerHooks} from 'node:module';\nconst sources=${JSON.stringify(fixtureModules)};\n` +
      `globalThis.fetch=()=>{throw new Error('Offline host fixture forbids network')};\n` +
      `registerHooks({resolve(specifier,context,next){if(Object.hasOwn(sources,specifier))return {url:'data:text/javascript,'+encodeURIComponent(sources[specifier]),shortCircuit:true};return next(specifier,context)}});`;
    const hostPath = fileURLToPath(new URL('../desktop/draw/host.mjs',import.meta.url));
    const child = spawn(process.execPath,['--import','data:text/javascript;base64,'+Buffer.from(source).toString('base64'),hostPath],{windowsHide:true,stdio:['pipe','pipe','pipe']});
    let stdout = '', stderr = '', exited = false;
    const lines = [], waiters = [];
    child.stdout.setEncoding('utf8'); child.stderr.setEncoding('utf8');
    child.stdout.on('data',chunk => {
      stdout += chunk;
      let index;
      while ((index = stdout.indexOf('\n')) >= 0) {
        const line = stdout.slice(0,index); stdout = stdout.slice(index+1);
        if (waiters.length) waiters.shift()(line); else lines.push(line);
      }
    });
    child.stderr.on('data',chunk => { stderr += chunk; });
    const exit = new Promise((resolveExit,reject) => { child.once('error',reject); child.once('exit',code => { exited = true; resolveExit(code); }); });
    async function nextLine() {
      let timeout;
      try { return await Promise.race([lines.length ? Promise.resolve(lines.shift()) : new Promise(resolveLine => waiters.push(resolveLine)),
        new Promise((_,reject) => { timeout = setTimeout(() => reject(new Error('Host response timed out: ' + stderr)),3000); })]); }
      finally { clearTimeout(timeout); }
    }
    async function request(action,body={}) {
      child.stdin.write(JSON.stringify({path:'/private/'+action,body})+'\n');
      const line = await nextLine();
      assert(line.startsWith('200 '),line);
      return JSON.parse(line.slice(4));
    }
    try {
      const created = await request('create',config), id = created.tasks[0].id;
      await request('start',{id});
      await new Promise(r=>setTimeout(r,30)); // Complete the empty baseline's scheduled scan.
      const checkResponse = await request('check',{id});
      assert.equal(checkResponse.tasks[0].status,'active');
      const deadline = Date.now()+3000;
      while (!stderr.includes('PRIVATE_ENTERED') && Date.now()<deadline) await new Promise(r=>setTimeout(r,5));
      assert(stderr.includes('PRIVATE_ENTERED'),'Synthetic send never started');
      const status = await request('state'); assert.equal(status.tasks[0].comments.filter(row=>row.privateStatus==='sending').length,1);
      const paused = await request('pause',{id}); assert.equal(paused.tasks[0].status,'paused');
      assert(!stderr.includes('PRIVATE_SENT'),'Pause waited for the synthetic network call');
      child.stdin.end(); assert.equal(await exit,0,stderr);
      assert.equal(stderr.split('PRIVATE_ENTERED').length-1,1,'Pause allowed a second comment to send');
      assert.equal(stderr.split('PUBLIC_SENT').length-1,1);
    } finally {
      if (!exited) { child.kill(); await exit; }
    }
  });
  process.stdout.write('PASS ' + passed + ' private-task/Graph offline checks\n');
} finally {
  for (const engine of engines) await engine.close();
  globalThis.fetch = originalFetch;
}
