'use strict';

// Offline synthetic DOM only. No persistent profile, real Facebook request,
// installed extension, or live receiver is opened by this test.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright');
const script = path.resolve(process.argv[2] || path.join(__dirname, '../desktop/draw/chrome/reader.js'));
const origin = 'https://www.facebook.com';
const post = origin + '/FakeBusiness/posts/200002';
const first = '100000000000000001';
const second = '100000000000000002';
const child = '100000000000000003';
const unknown = '100000000000000099';
const encode = (id, postId = '200002') => encodeURIComponent(Buffer.from('comment:' + postId + '_' + id).toString('base64'));

function article(id, options = {}) {
  const {name = '離線使用者' + id.slice(-1), profile = '/user.' + id.slice(-1),
    text = '合成聖誕高雄留言', parent = null, source = post,
    authorId = id, authorPost = '200002', extraQuery = '', nested = '', hidden = false} = options;
  const author = profile + (profile.includes('?') ? '&amp;' : '?') + 'comment_id=' + encode(authorId, authorPost);
  const timestamp = source + '?comment_id=' + (parent || id) + (parent ? '&amp;reply_comment_id=' + id : '') + extraQuery;
  return '<div role="article" aria-label="' + name + '的留言，2天"' + (hidden ? ' aria-hidden="true"' : '') + '>' +
    '<a href="' + author + '"><span dir="auto">' + name + '</span></a>' +
    '<div dir="auto">' + text + '</div><a href="' + timestamp + '"><span dir="auto">2天</span></a>' +
    '<button data-unsafe="send">回覆</button><button data-unsafe="like">讚</button>' + nested + '</div>';
}

function documentHtml(content, raw = 3, outside = '') {
  return '<!doctype html><meta charset="utf-8"><style>main{min-height:240px} [role=article]{min-height:60px}</style>' +
    outside + '<main role="dialog"><h2>離線粉專的貼文</h2><h3><a href="/FakeBusiness/">離線粉專</a></h3>' +
    '<button id="raw" aria-label="回應離線粉專的貼文，' + raw + '則留言">留言</button>' +
    '<div id="rows">' + content + '</div><div id="pager"></div></main>';
}

async function main() {
  const browser = await chromium.launch({channel:'msedge', headless:true,
    args:['--disable-background-networking','--disable-sync','--host-resolver-rules=MAP * ~NOTFOUND']});
  const results = [];
  try {
    const context = await browser.newContext({offline:true, serviceWorkers:'block', acceptDownloads:false});
    const unexpected = [];
    await context.route('**/*', route => {
      unexpected.push(route.request().method() + ' ' + route.request().url());
      return route.abort();
    });

    async function scenario(name, html, setup, expectSuccess = true, entryUrl = post, allowPartial = false) {
      const page = await context.newPage();
      await page.route(entryUrl, route => route.fulfill({status:200, contentType:'text/html', body:html}));
      try {
        await page.goto(entryUrl);
        await page.evaluate(() => {
          globalThis.qaClicks = [];
          document.addEventListener('click', event => {
            const target = event.target.closest('[data-unsafe]');
            if (target) {
              qaClicks.push(target.getAttribute('data-unsafe'));
              event.preventDefault();
            }
          }, true);
        });
        if (setup) await setup(page);
        await page.addScriptTag({path:script});
        const outcome = await page.evaluate(async allowPartial => {
          const progress = [];
          try {
            const data = await expandDrawPost(document, location.href, {
              timeoutMs:2500, idleMs:1100, allowIncomplete:allowPartial, onProgress: value => progress.push(value)
            });
            const confirmed = confirmDrawPost(document, location.href, data.postUrl, data.expected);
            const raw=document.getElementById('raw'); const count=Number(/([0-9]+)則留言/.exec(raw.getAttribute('aria-label'))[1]);
            raw.setAttribute('aria-label', '回應離線粉專的貼文，'+(count+1)+'則留言');
            const changed = confirmDrawPost(document, location.href, data.postUrl, data.expected);
            return {data, confirmed, changed, progress, clicks:qaClicks,
              mountedReplies:document.querySelectorAll('[href*="reply_comment_id="]').length};
          } catch (error) {
            return {error:error.message, progress, clicks:qaClicks};
          }
        },allowPartial);
        assert.deepEqual(outcome.clicks, [], name + ': unsafe UI was activated');
        if (expectSuccess) {
          assert(!outcome.error, name + ': ' + outcome.error);
          assert.deepEqual(Object.keys(outcome.data).sort(), (allowPartial?['collection','comments','expected','pageName','postUrl','schema']:['comments','expected','pageName','postUrl','schema']));
          if(allowPartial){assert.equal(outcome.data.collection.missing,1);assert.equal(outcome.data.collection.rawTotal,3);assert.equal(outcome.data.collection.partial,true);}
          assert.equal(outcome.data.expected, 2, name + ': top-level expected count');
          assert.equal(outcome.data.comments.length, 2, name + ': top-level roster length');
          assert.deepEqual(outcome.data.comments.map(row => row.id).sort(), [first, second]);
          assert.equal(outcome.confirmed, true, name + ': final confirmation');
          assert.equal(outcome.changed, 'count', name + ': changed Facebook raw total');
          assert(!JSON.stringify(outcome.data).includes('replyIds'), name + ': audit leaked to wire');
        } else {
          assert(outcome.error, name + ': unverified difference was accepted');
          const report=JSON.parse(outcome.error.split('\n[FBDBG]\n')[1]);
          assert.equal(report.schema,'camp168-draw-debug-v1');
          assert.equal(report.counts.accounted,report.counts.top+report.counts.verifiedReplies);
          assert.equal(report.counts.missing,report.counts.expected===null?null:report.counts.expected-report.counts.accounted);
          assert(report.controls && report.dom && report.trace.length<=40);
          assert.doesNotMatch(JSON.stringify(report),/離線使用者|聖誕|facebook\.com|profileUrl|comment_id|100000000000000/);

        }
        results.push({name, result:'pass'});
        return outcome;
      } finally { await page.close(); }
    }

    await scenario('authorized partial sends verified top2 and records missing1',documentHtml(article(first)+article(second)),null,true,post,true);

    const validReply = article(child, {parent:first, text:'我想抽聖誕禮物，台中自取'});
    const both = article(first, {nested:validReply}) + article(second);
    await scenario('top2 + verified reply1 = raw3; wire contains only top2', documentHtml(both));
    const pfbid = origin + '/FakeBusiness/posts/pfbidExample';
    await scenario('pfbid entry resolves verified numeric source for top and reply', documentHtml(both), null, true, pfbid);
    await scenario('pfbid source binds reply to parent encoded numeric post', documentHtml(
      article(first, {source:pfbid, nested:article(child, {parent:first, source:pfbid})}) +
      article(second, {source:pfbid})), null, true, pfbid);

    const expanded = await scenario('expands trusted parent 查看1則回覆 control',
      documentHtml(article(first, {nested:'<button id="expand-replies">查看1則回覆</button><div id="reply-slot"></div>'}) + article(second)),
      page => page.evaluate(reply => {
        document.getElementById('expand-replies').onclick = event => {
          event.currentTarget.remove();
          setTimeout(() => document.getElementById('reply-slot').innerHTML = reply, 30);
        };
      }, validReply));
    assert(expanded.mountedReplies > 0, 'reply expansion did not render the child');

    const siblingThread=(parent,button='<button id="expand-replies">查看1則回覆</button>')=>'<div><div>'+parent+'</div><div>'+button+'<div id="reply-slot"></div></div></div>';
    const showSibling = reply => page => page.evaluate(reply => {
      document.getElementById('expand-replies').onclick=event=>{event.currentTarget.remove();document.getElementById('reply-slot').innerHTML=reply;};
    },reply);
    await scenario('expands bounded sibling reply branch',documentHtml(siblingThread(article(first))+article(second)),showSibling(validReply));
    await scenario('two sibling replies explain raw4 without changing top roster',documentHtml(siblingThread(article(first),' <button id="expand-replies">查看2則回覆</button>')+article(second),4),showSibling(validReply+article('100000000000000004',{parent:first})));
    await scenario('ambiguous sibling container is never clicked',documentHtml(siblingThread(article(first)+article(second),'<button data-unsafe="ambiguous">查看1則回覆</button>')),null,false);
    await scenario('sibling reply control before parent is ignored',documentHtml('<div><div><button data-unsafe="before-parent">查看1則回覆</button></div><div>'+article(first)+'</div></div>'+article(second)),null,false);
    await scenario('unverified sibling parent is ignored',documentHtml(siblingThread('<div role="article" aria-label="unverified">unverified</div>','<button data-unsafe="unverified">查看1則回覆</button>')+article(first)+article(second)),null,false);

    for (const [name, options] of [
      ['reply timestamp from different post', {source:origin+'/FakeBusiness/posts/200003'}],
      ['profile base64 child mismatch', {authorId:unknown}],
      ['profile base64 post mismatch', {authorPost:'200003'}],
      ['reply parent absent', {parent:unknown}],
      ['reply child equals parent', {parent:child}],
      ['reply child collides with top-level ID', {id:second}],
      ['duplicate reply query parameters', {extraQuery:'&amp;reply_comment_id='+unknown}],
      ['hidden reply cannot justify total difference', {hidden:true}]
    ]) {
      const {id = child, ...other} = options;
      const invalid = article(id, {parent:first, ...other});
      await scenario(name, documentHtml(article(first, {nested:invalid}) + article(second)), null, false);
    }

    await scenario('same reply repeated counts once', documentHtml(article(first, {nested:validReply+validReply}) + article(second)));
    await scenario('same reply conflicts across two present parents',
      documentHtml(article(first, {nested:validReply}) + article(second, {nested:article(child, {parent:second})})), null, false);
    await scenario('same child conflicts across two profiles',
      documentHtml(article(first, {nested:validReply + article(child, {parent:first, profile:'/different.user', name:'不同作者'})}) + article(second)), null, false);
    await scenario('raw difference without a verified reply is rejected',
      documentHtml(article(first) + article(second)), null, false);

    const virtual = await scenario('virtualized parent and reply unmount before final top-level row',
      documentHtml(article(first, {nested:validReply})),
      page => page.evaluate(secondRow => {
        const more = document.createElement('button');
        more.textContent = '查看更多留言';
        more.onclick = () => {
          more.remove();
          setTimeout(() => document.getElementById('rows').innerHTML = secondRow, 35);
        };
        document.getElementById('pager').append(more);
      }, article(second)));
    assert.equal(virtual.mountedReplies, 0, 'virtual fixture did not unmount the audited reply');

    await scenario('reply controls outside a verified parent are ignored',
      documentHtml(article(first)+article(second), 3, '<button data-unsafe="unrelated-replies">查看1則回覆</button>'), null, false);
    assert.deepEqual(unexpected, [], 'Unexpected external request');
    console.log(JSON.stringify({status:'pass', cases:results.length, results}, null, 2));
  } finally { await browser.close(); }
}

main().catch(error => { console.error(error.stack || error); process.exitCode = 1; });
