// Runs in the active tab only, after the user clicks the extension. Use the
// displayed Instagram article, never page state, account cookies or an API.
(() => {
  'use strict';
  const origin = 'https://www.instagram.com';
  const hidden = '[hidden],[inert],[aria-hidden="true"],template,noscript,script,style';
  const namePattern = /^[A-Za-z0-9_](?:[A-Za-z0-9._]{0,28}[A-Za-z0-9_])?$/;
  const validName = name => namePattern.test(name) && !name.includes('..');
  const trim = value => (value || '').replace(/[\u200b\u200e\u200f\ufeff]/g,'').trim();
  const clean = value => trim(value).replace(/\s+/gu,' ');
  const changed = '貼文已變更，已停止讀取。';
  const invalid = '無法核對 Instagram 留言和原留言連結，沒有送出。';
  const moreLabel = /^(?:載入更多留言|顯示更多留言|加载更多评论|load more comments|view more comments)$/i;
  const repliesLabel = /^(?:(?:查看|顯示|載入|显示|加载)(?:所有|更多|其他|另外)?(?:[\d,]+(?:則|条)?)?(?:回覆|回复)|(?:view|show|load)(?:all|more|other)?[\d,]*repl(?:y|ies))(?:\([\d,]+\))?$/i;
  const photo = /^https:\/\/((?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:fbcdn\.net|cdninstagram\.com))\/(?:[\w.~-]+\/)*[\w.~-]+\.(?:jpe?g|png|webp|avif)(?:\?[^#]*)?$/i;

  function path(raw) {
    if (typeof raw !== 'string' || !raw || raw.length > 8192 || /[\\\r\n\t]/.test(raw)) return '';
    if (!raw.startsWith('/') && !raw.startsWith(origin+'/')) return '';
    try {
      const u = new URL(raw,origin);
      return u.origin === origin && !u.username && !u.password ? u.pathname : '';
    } catch { return ''; }
  }
  function post(raw) {
    const match = /^\/(?:([a-zA-Z0-9._]{1,30})\/)?((?:p|reel)\/[A-Za-z0-9_-]{1,64})(?:\/c\/([0-9]{1,30}))?\/?$/.exec(path(raw));
    if (!match || (match[1] && !validName(match[1]))) return null;
    return {owner:match[1]?.toLowerCase(),url:origin + '/' + match[2] + '/',id:match[3]};
  }
  function profile(anchor) {
    const name = /^\/([^/]+)\/?$/.exec(path(anchor.getAttribute('href')))?.[1];
    return name && validName(name) ? name.toLowerCase() : '';
  }
  function content(node,handles=null) {
    if (node.nodeType === 3) return node.data;
    if (node.nodeType !== 1 || node.matches(hidden + ',svg,button,[role="button"],time,form,textarea,input,[contenteditable="true"]')) return '';
    if (node.localName === 'br') return '\n';
    if (node.localName === 'img') {
      const alt = node.alt || '';
      return alt.length <= 40 && /\p{Extended_Pictographic}|\p{Regional_Indicator}|\u20e3/u.test(alt) ? alt : '';
    }
    if (handles && node.localName === 'a') {
      const handle = profile(node);
      if (handle && clean(content(node)).toLowerCase() === '@'+handle) handles.add(handle);
      return ' ';
    }
    return [...node.childNodes].map(child=>content(child,handles)).join('');
  }
  function author(heading) {
    const names = new Set();
    for (const a of heading.querySelectorAll('a[href]')) {
      if (a.closest(hidden)) continue;
      const name = profile(a);
      if (name && clean(content(a)).replace(/^@/,'').toLowerCase() === name) names.add(name);
    }
    if (names.size !== 1) throw new Error(invalid);
    return [...names][0];
  }
  function tags(body, name) {
    const accounts = new Set();
    // A pair of real @links may touch each other or the preceding caption.
    // Keep the original text for display and parse only unlinked prose here.
    const prose = content(body,accounts).replace(/(?:https?:\/\/|www\.)\S+/giu,' ');
    accounts.delete(name);
    const pattern = /(?:^|[^\p{L}\p{N}_.@/])@([a-z0-9_](?:[a-z0-9_.]{0,28}[a-z0-9_])?)(?![a-z0-9_@]|\.[a-z0-9_.@])/giu;
    for (const match of prose.matchAll(pattern)) {
      const handle = match[1].toLowerCase();
      if (handle !== name && validName(handle)) accounts.add(handle);
    }
    return accounts.size;
  }
  function portrait(container, name, body, header=null) {
    let found;
    for (const img of container.querySelectorAll('img[alt]')) {
      if ((!header && img.closest('li') !== container) || body.contains(img) || img.closest('[hidden],[inert],[data-emoji]')) continue;
      const label = clean(img.alt).toLowerCase();
      if (label !== name+'的大頭貼照' && label !== name+"'s profile picture") continue;
      const link = img.closest('a[href]');
      if (header && (!link || !container.contains(link) || !(link.compareDocumentPosition(header) & 4))) continue;
      if (link && profile(link) !== name) continue;
      const url = img.currentSrc && img.currentSrc !== img.src ? img.currentSrc : img.getAttribute('src');
      if (!url || url.length > 4096 || /[^\x21-\x7e]|[\\#]|\/\.{1,2}\//.test(url)) continue;
      const match = photo.exec(url);
      if (!match || match[1].length > 253) continue;
      if (found && found !== url) return;
      found = url;
    }
    return found;
  }
  function scoped(root,query) {
    const article = root.matches('article') ? root : null;
    return [...root.querySelectorAll(query)].filter(el => !el.closest(hidden) && el.closest('article') === article);
  }
  function addComment(rows,target,owner,id,name,body,avatarUrl) {
    const text = trim(content(body));
    const prior = rows.get(id);
    if (prior && (prior.name !== name || prior.text !== text)) throw new Error(invalid);
    const row = {id,name,profileUrl:origin+'/'+name+'/',commentUrl:target.url+'c/'+id+'/',
      text,tagCount:tags(body,name),byPage:name===owner};
    if (!row.byPage && (avatarUrl || prior?.avatarUrl)) row.avatarUrl = avatarUrl || prior.avatarUrl;
    rows.set(id,row);
  }
  function result(article,target,owner,rows,direct=false) {
    return {article,direct,data:{schema:'camp168-instagram-v1',postUrl:target.url,pageName:owner,
      expected:null,comments:[...rows.values()]}};
  }

  // The direct post layout has no article, list items or headings. Find the
  // comment pane from the permalink's scrollable ancestor, and verify it
  // against the sibling post date carrying the author's account and code.
  function directPost(doc,target) {
    const panes=new Set();
    for (const t of doc.querySelectorAll('time')) {
      if (t.closest(hidden+',article,[role="dialog"]')) continue;
      const ref=post(t.closest('a[href]')?.getAttribute('href'));
      if (!ref?.id || ref.url!==target.url) continue;
      for (let p=t.parentElement; p && p!==doc.body; p=p.parentElement) {
        if (!p.clientHeight || !/^(auto|scroll|overlay)$/.test(getComputedStyle(p).overflowY)) continue;
        panes.add(p);
        break;
      }
    }
    if (!panes.size) return null;
    if (panes.size!==1) throw new Error('畫面中有多篇貼文，請單獨開啟要抽獎的貼文。');
    const [pane]=panes;
    const outer=pane.parentElement;
    if (!outer || outer===doc.body || outer===doc.documentElement) throw new Error(invalid);
    const owners=new Set();
    for (const t of scoped(outer,'time')) {
      if (pane.contains(t)) continue;
      const ref=post(t.closest('a[href]')?.getAttribute('href'));
      if (!ref || ref.id || !ref.owner) continue;
      if (ref.url!==target.url || (target.owner && ref.owner!==target.owner)) throw new Error(changed);
      owners.add(ref.owner);
    }
    if (!owners.size) return null;
    if (owners.size!==1) throw new Error(changed);
    const [owner]=owners;
    const headerLinks=scoped(outer,'a[href]').filter(a=>!pane.contains(a) && (a.compareDocumentPosition(pane)&4));
    if (!headerLinks.some(a=>profile(a)===owner)) throw new Error(changed);
    const rows=new Map();
    for (const a of scoped(pane,'span > a[href*="/c/"]')) {
      if (a.parentElement.previousElementSibling?.querySelector('a[href]') && !a.querySelector('time'))
        throw new Error(invalid);
    }
    for (const t of scoped(pane,'time')) {
      const stamp=t.closest('a[href]');
      const ref=post(stamp?.getAttribute('href'));
      if (!ref?.id) {
        if (stamp && /\/c\//.test(path(stamp.getAttribute('href')))) throw new Error(invalid);
        continue;
      }
      if (ref.url!==target.url || (ref.owner && ref.owner!==owner)) throw new Error(changed);
      const header=stamp.parentElement?.parentElement;
      const body=header?.nextElementSibling;
      if (!header?.matches('div') || !header.firstElementChild?.matches('span') ||
          header.children[1]!==stamp.parentElement || !stamp.parentElement.matches('span') ||
          !body?.matches('div') || body.querySelector('time') || !pane.contains(body)) throw new Error(invalid);
      const name=author(header.firstElementChild);
      let avatarUrl;
      // Stop as soon as another comment is in scope. A photo must use
      // both this row's own profile link and its exact profile alt text.
      for (let p=header.parentElement; p && p!==pane; p=p.parentElement) {
        if (p.querySelectorAll('time').length!==1) break;
        avatarUrl=portrait(p,name,body,header);
        if (avatarUrl) break;
      }
      addComment(rows,target,owner,ref.id,name,body,avatarUrl);
    }
    return result(pane,target,owner,rows,true);
  }
  function articleFor(doc,target) {
    const articles = [...doc.querySelectorAll('article')].filter(el => !el.closest(hidden));
    const dialogs = articles.filter(el => el.closest('[role="dialog"]'));
    const matches = (dialogs.length ? dialogs : articles).filter(el =>
      scoped(el,'a[href]').some(a => post(a.getAttribute('href'))?.url === target.url));
    if (matches.length > 1) throw new Error('畫面中有多篇貼文，請單獨開啟要抽獎的貼文。');
    if (!matches.length && (dialogs.length ? dialogs : articles).some(el =>
        scoped(el,'time').some(t => post(t.closest('a[href]')?.getAttribute('href'))?.id))) throw new Error(changed);
    return matches[0];
  }
  function scan(doc,url) {
    const target = post(url);
    if (!target || target.id) throw new Error('請開啟 Instagram 單篇貼文。');
    const article = articleFor(doc,target);
    if (!article) return directPost(doc,target);
    const caption = scoped(article,'li h1').find(el => el.closest('li').querySelector('h2'));
    if (!caption) return null;
    const owner = author(caption.closest('li').querySelector('h2'));
    if (target.owner && target.owner !== owner) throw new Error(changed);
    for (const a of scoped(article,'a[href]')) {
      const ref = post(a.getAttribute('href'));
      if (ref?.url === target.url && ref.owner && ref.owner !== owner) throw new Error(changed);
    }
    const rows = new Map();
    // Every visible reply needs its own heading and timestamp. Neither can
    // supply a missing author or link to the surrounding comment.
    const own = (li,selector) => [...li.querySelectorAll(selector)].filter(el =>
      el.closest('li') === li && !el.closest(hidden));
    for (const li of scoped(article,'li')) {
      if (li === caption.closest('li')) continue;
      const headings = own(li,'h3');
      const times = own(li,'time').map(t => t.closest('a[href]'));
      if (!headings.length && !times.length) continue;
      if (headings.length !== 1 || times.length !== 1 || !times[0] || !li.contains(times[0])) throw new Error(invalid);
      const ref = post(times[0].getAttribute('href'));
      if (!ref?.id) throw new Error(invalid);
      if (ref.url !== target.url) throw new Error(changed);
      const name = author(headings[0]);
      const body = headings[0].nextElementSibling;
      if (!body || body.contains(times[0]) || body.querySelector('li,h3')) throw new Error(invalid);
      addComment(rows,target,owner,ref.id,name,body,portrait(li,name,body));
    }
    // A visible timestamp outside the expected row layout signals a markup
    // change. Never send a partial set by silently dropping those comments.
    for (const t of scoped(article,'time')) {
      const ref = post(t.closest('a[href]')?.getAttribute('href'));
      if (!ref?.id) continue;
      const li = t.closest('li');
      if (!li || !rows.has(ref.id)) throw new Error(invalid);
    }
    return result(article,target,owner,rows);
  }
  globalThis.readDrawPost = function readDrawPost(doc,url) {
    const snapshot = scan(doc,url);
    if (!snapshot) throw new Error('尚未找到可核對的 Instagram 貼文與留言。');
    return snapshot.data;
  };

  function controls(article) {
    const more = scoped(article,'button,[role="button"],[aria-expanded="false"]').filter(el => {
      if (el.form || el.closest('a[href],form,[role="menu"],[contenteditable="true"]') ||
          !el.getClientRects().length || getComputedStyle(el).visibility !== 'visible') return false;
      const labels = [el.getAttribute('aria-label'),el.textContent,el.querySelector('svg[aria-label]')?.getAttribute('aria-label')]
        .map(clean).filter(Boolean);
      if (labels.some(s => repliesLabel.test(s.normalize('NFKC').replace(/[\s—–-]+/gu,''))))
        throw new Error('仍有未展開的 Instagram 回覆，沒有送出。請展開回覆後再點一次插件。');
      if (!el.matches('button,[role="button"]') || el.closest('li')?.querySelector('h3,h2')) return false;
      return labels.length && labels.every(label => moreLabel.test(label));
    });
    const busy = scoped(article,'[aria-busy="true"],[role="progressbar"],svg[aria-label^="載入中"]').some(el => el.getClientRects().length);
    if (more.length > 1) throw new Error('無法確認載入留言按鈕，已停止讀取。');
    return {button:more[0],busy};
  }
  function pause(ms,signal) {
    return new Promise((resolve,reject) => {
      const timer=setTimeout(() => {signal?.removeEventListener('abort',abort);resolve();},ms);
      function abort() { clearTimeout(timer); reject(new Error('已停止讀取。')); }
      if (signal?.aborted) abort();
      else signal?.addEventListener('abort',abort,{once:true});
    });
  }

  // IG's cross-posted Facebook total is not an Instagram comment count.
  // Require the last page to settle. A missing response to a click, spinner,
  // incomplete row or timeout cannot silently become a completed import.
  let verified;
  const fingerprint = async data => {
    const fields = [data.postUrl,data.pageName,data.comments.map(r => [r.id,r.name,r.text,r.tagCount])];
    const digest=await crypto.subtle.digest('SHA-256',new TextEncoder().encode(JSON.stringify(fields)));
    return [...new Uint8Array(digest)].join('.');
  };
  globalThis.expandDrawPost = async function expandDrawPost(doc,url,options={}) {
    const {signal,onProgress,timeoutMs=115000,idleMs=13000,settleMs=3200,pollMs=220} = options;
    let activity=Date.now(),lastClick=-Infinity,requested=-1,stableSince=0,previous;
    const start=activity, rows=new Map();
    verified=undefined;
    while (true) {
      if (signal?.aborted) throw new Error('已停止讀取。');
      if (!doc.location || doc.location.origin+doc.location.pathname !== url) throw new Error(changed);
      if (Date.now()-start>=timeoutMs || Date.now()-activity>=idleMs)
        throw new Error('Instagram 留言尚未展開完畢，已停止傳送。請確認登入與網路後重新點插件。');
      const snapshot = scan(doc,url);
      if (!snapshot) { await pause(pollMs,signal); continue; }
      const {article,data} = snapshot;
      if (previous && previous.pageName !== data.pageName) throw new Error(changed);
      const before = rows.size;
      for (const row of data.comments) {
        const known=rows.get(row.id);
        if (known && (known.name!==row.name || known.text!==row.text)) throw new Error(invalid);
        if (known?.avatarUrl && !row.avatarUrl) row.avatarUrl=known.avatarUrl;
        rows.set(row.id,row);
      }
      if (rows.size>20000) throw new Error('這篇貼文的留言超過本機接收上限。');
      if (rows.size>before) {
        activity=Date.now();
        stableSince=0;
        onProgress?.({loaded:rows.size,expected:null,phase:'已讀取 Instagram 留言'});
      }
      const {button,busy} = controls(article);
      // On a direct post the progressbar can be an intersection sentinel:
      // it remains visible until this one comment pane reaches its bottom.
      const scroll=snapshot.direct && article.scrollHeight-article.clientHeight-article.scrollTop>2;
      if (scroll) article.scrollTop=article.scrollHeight;
      if (button || busy || scroll || rows.size===requested || !rows.size) {
        stableSince=0;
        if (button && !busy && rows.size!==requested && Date.now()-lastClick>=450 &&
            !button.matches(':disabled,[aria-disabled="true"]') && getComputedStyle(button).pointerEvents!=='none') {
          requested=rows.size;
          lastClick=Date.now();
          button.click();
        }
      } else {
        stableSince ||= Date.now();
        if (Date.now()-stableSince>=settleMs) {
          if (data.comments.length !== rows.size) throw new Error(invalid);
          verified=await fingerprint(data);
          if (signal?.aborted) throw new Error('已停止讀取。');
          return {...data,completion:'exhausted',expected:rows.size};
        }
      }
      previous=data;
      await pause(pollMs,signal);
    }
  };
  globalThis.confirmDrawPost = async function confirmDrawPost(doc,url,source,total) {
    if (!verified || doc.location?.origin + doc.location?.pathname !== url) return false;
    const snapshot=scan(doc,url);
    if (!snapshot || source!==snapshot.data.postUrl) return false;
    const {button,busy}=controls(snapshot.article);
    const pane=snapshot.article;
    if (button || busy || snapshot.data.comments.length!==total ||
        (snapshot.direct && pane.scrollHeight-pane.clientHeight-pane.scrollTop>2)) return 'count';
    return verified===await fingerprint(snapshot.data);
  };
})();
