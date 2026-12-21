// User-initiated, read-only extraction from one displayed Facebook post.
// Accept only linked author and timestamp pairs on the same comment. Neither
// a name in the message nor the position of a comment proves its identity.
(() => {
  'use strict';
  const origin = 'https://www.facebook.com';
  const domain = /^(?:(?:www|m|web)\.)?facebook\.com$/;
  const number = /^\d{1,30}$/;
  const postKey = /^(?:\d{1,30}|pfbid[a-z0-9_-]{1,170})$/i;
  const account = /^[a-z\d][a-z\d._-]{0,99}$/i;
  const systemPath = /^(?:me|login|logout|home|help|messages|checkpoint|posts|settings|photos?|watch|groups|stories|reel|videos?|share|events|marketplace|notifications|friends|search|dialog|permalink|hashtag|.*\.php)$/i;
  const hidden = '[hidden],[aria-hidden="true"],[inert],script,style,template,noscript';
  const rowSelector = '[role="article"][aria-label]';
  const compact = s => (s || '').replace(/[\u200b\u200e\u200f\ufeff]/g,'').replace(/\s+/gu,' ').trim().normalize('NFC');
  // The receiver still gets only top-level comments and the original five
  // fields. Raw Facebook totals and independently linked replies stay here.
  const audits = new WeakMap();
  let completedAudit = null;

  function facebook(href) {
    if (typeof href !== 'string' || !href || href.length > 8192 || /[\\\r\n\t]/.test(href)) return null;
    try {
      const u = new URL(href,origin);
      if (u.protocol !== 'https:' || u.port || u.username || u.password || !domain.test(u.hostname)) return null;
      return u;
    } catch { return null; }
  }
  function post(u) {
    if (!u) return null;
    const parts = /^\/([^/]+)\/posts\/([^/]+)\/?$/.exec(u.pathname);
    const legacy = /^\/(?:permalink|story)\.php$/.test(u.pathname);
    if (!parts && !legacy) return null;
    const owner = parts ? parts[1] : u.searchParams.get('id');
    const key = parts ? parts[2] : u.searchParams.get('story_fbid');
    return owner && key && account.test(owner) && !systemPath.test(owner) && postKey.test(key)
      ? {owner,key,url:origin + '/' + owner + '/posts/' + key} : null;
  }
  function person(u) {
    if (!u) return null;
    const user = /^\/([^/]+)\/?$/.exec(u.pathname)?.[1];
    const id = user === 'profile.php' ? u.searchParams.get('id') :
      /^\/people\/[^/]+\/(\d+)\/?$/.exec(u.pathname)?.[1];
    if (id && number.test(id)) return {key:id, url:origin + '/profile.php?id=' + id};
    if (!user || !account.test(user) || systemPath.test(user)) return null;
    return {key:user.toLowerCase(),url:origin + '/' + user};
  }
  function commentKey(u) {
    const ids = u.searchParams.getAll('comment_id');
    if (ids.length !== 1 || u.searchParams.has('reply_comment_id')) return null;
    const value = ids[0];
    if (number.test(value)) return {id:value};
    if (!/^[a-z0-9_+/-]{8,126}={0,2}$/i.test(value)) return null;
    try {
      const decoded = atob(value.replace(/-/g,'+').replace(/_/g,'/'));
      const parts = /^comment:(\d{1,30})_(\d{1,30})$/.exec(decoded);
      if (parts) return {post:parts[1],id:parts[2]};
    } catch {}
    return null;
  }

  // Inspect the raw authority before URL parsing can normalize credentials,
  // an explicit :443, escaped labels, or Unicode dots into a different URL.
  const photoSource = /^https:\/\/((?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+fbcdn\.net)\/(?:[\w.~-]+\/)*[\w.~-]+\.(?:jpe?g|png|webp|avif)(?:\?[^#]*)?$/i;
  function photoUrl(raw) {
    if (!raw || raw.length > 4096 || /[^\x21-\x7e]|[\\#]|\/\.{1,2}\//.test(raw)) return;
    const match = photoSource.exec(raw);
    if (!match || match[1].length > 253) return;
    try {
      const url = new URL(raw);
      if (url.hostname === match[1].toLowerCase() && !url.port && !url.username && !url.password)
        return url.href;
    } catch { /* A missing photo never invalidates an otherwise verified comment. */ }
  }
  function pictureSource(image) {
    if (image.localName === 'img') {
      if (/\p{Extended_Pictographic}|\p{Regional_Indicator}|\u20e3/u.test(image.alt)) return;
      const src = image.getAttribute('src');
      // For ordinary src, check the original spelling. With srcset the
      // selected currentSrc can legitimately differ from the placeholder.
      return photoUrl(image.currentSrc && image.currentSrc !== image.src ? image.currentSrc : src);
    }
    const href = image.getAttribute('href');
    const legacy = image.getAttributeNS('http://www.w3.org/1999/xlink','href') || image.getAttribute('xlink:href');
    if (href && legacy && href !== legacy) return;
    return photoUrl(href ?? legacy);
  }
  // A linked portrait can include SVG <title> or <desc> text. Neither is
  // the person's visible name, even when the same link contains that name.
  function profileText(anchor) {
    if (!anchor.querySelector('svg')) return compact(anchor.textContent);
    let text = '';
    function collect(node) {
      if (node.nodeType === 3) text += node.data;
      else if (node.nodeType === 1 && node.localName !== 'svg') {
        for (const child of node.childNodes) collect(child);
      }
    }
    collect(anchor);
    return compact(text);
  }
  const portraitBoundary = '[role="article"],[hidden],[inert],script,style,template,noscript,button,[role="button"],[role="menu"],[role="toolbar"],footer,form,[data-comment-text],[data-ad-preview="message"],[data-ad-preview="attachment"],[data-link-preview],[contenteditable="true"],[data-emoji],[data-tag],[data-badge]';
  function authorPhoto(row, author, stamp, body) {
    let found;
    for (const image of row.querySelectorAll('img,svg image')) {
      // A decorative duplicate of the visible author link is often marked
      // aria-hidden. Keep the article, message and identity checks separate.
      if (image.closest(portraitBoundary) !== row || body?.contains(image)) continue;
      const anchor = image.closest('a[href]');
      if (!anchor || !row.contains(anchor) || (anchor !== author.anchor && profileText(anchor))) continue;
      if (!(anchor.compareDocumentPosition(stamp.anchor) & 4) ||
          (body && (body.compareDocumentPosition(anchor) & 4))) continue;
      const link = facebook(anchor.getAttribute('href'));
      if (!link || person(link)?.key !== author.profile.key || link.searchParams.has('reply_comment_id') ||
          link.searchParams.getAll('id').length > 1) continue;
      if (link.searchParams.has('comment_id')) {
        const key = commentKey(link);
        const postId = author.post || stamp.post || (number.test(stamp.source.key) && stamp.source.key);
        if (key?.id !== stamp.id || (key.post && postId && key.post !== postId)) continue;
      } else {
        // Without the comment id, accept only a separate leading profile
        // link outside inline comment text. Never infer identity from order.
        if (!(anchor.compareDocumentPosition(author.anchor) & 4)) continue;
        const inline = image.closest('[dir="auto"]');
        if (inline && row.contains(inline) && !inline.contains(author.anchor)) continue;
      }
      const url = pictureSource(image);
      if (!url) continue;
      if (found && found !== url) return;
      found = url;
    }
    return found;
  }

  // Never use innerHTML, read form values, or load image URLs. Only preserve
  // rendered text, line breaks, tagged names, and inline emoji alternatives.
  function message(row, author, stamp) {
    const ignored = hidden + ',button,[role="button"],[role="menu"],[role="article"],[role="toolbar"],footer,form,svg,input,textarea,select,[contenteditable="true"],[data-link-preview],[data-ad-preview="attachment"]';
    const content = [...row.querySelectorAll('[data-ad-preview="message"],[data-comment-text],[dir="auto"]')]
      .filter(el => el.closest(ignored) === row && !el.contains(author.anchor) && !el.contains(stamp.anchor) &&
        !author.anchor.contains(el) && !stamp.anchor.contains(el) && (author.anchor.compareDocumentPosition(el) & 4));
    // Prefer an explicit message body. Do not scan the entire article: its
    // author, footer, replies and shared-link previews also contain profiles.
    const direct = content.find(el => el.matches('[data-comment-text],[data-ad-preview="message"]'));
    const body = direct || content.find(el => !el.closest('a') && !el.matches('h1,h2,h3,[role="heading"]'));
    if (!body) return {text:'',tagCount:0};

    const normalize = text => compact(text).normalize('NFKC').toLowerCase();
    const aliases = new Set([normalize(author.name),author.profile.key]);
    const tagged = new Set();
    let text = '', plain = '';
    function append(value, prose=true) {
      text += value;
      plain += prose ? value : ' ';
    }
    function read(el) {
      if (el.nodeType === 3) return append(el.data);
      if (el.nodeType !== 1) return;
      if (el.tagName === 'IMG') {
        const alt = el.getAttribute('alt') || '';
        if (alt.length <= 40 && /\p{Extended_Pictographic}|\p{Regional_Indicator}|\u20e3/u.test(alt)) append(alt,false);
        return;
      }
      if (el.matches(ignored + ',h1,h2,h3,[role="heading"]')) return;
      if (el.tagName === 'A' && el.hasAttribute('href')) {
        const url = facebook(el.getAttribute('href'));
        const profile = person(url);
        const label = compact(el.textContent);
        const name = label.replace(/^(?:[@＠]\s*)+/u,'');
        // Facebook displays a real tag as a linked name, usually without @.
        // Keep duplicate occurrences visible but count the account only once.
        if (profile && profile.key !== author.profile.key && name && /[\p{L}\p{N}]/u.test(name) &&
            !url.searchParams.has('reply_comment_id') && url.searchParams.getAll('id').length <= 1 &&
            (!url.searchParams.has('comment_id') || commentKey(url)?.id === stamp.id) &&
            !/^(?:https?:|www\.|(?:m\.)?facebook\.com\/)/i.test(name)) {
          tagged.add(profile.key);
          aliases.add(profile.key);
          aliases.add(normalize(name));
          text = text.replace(/[@＠]+[\u200b\u200e\u200f\ufeff]*$/u,'');
          append('@'+name,false);
        } else append(label,false);
        return;
      }
      if (el.tagName === 'BR') return append('\n');
      // Read the whole message, including inline tags before or after a
      // block. Keep line boundaries without consuming sibling previews.
      let line = false;
      for (const child of el.childNodes) {
        if (child.nodeType === 1 && child.matches('div[dir="auto"]') && !child.matches(ignored)) {
          if (line) append('\n');
          line = true;
        }
        read(child);
      }
    }
    read(body);
    // Match plain @handles separately. Never parse the rendered names back
    // into accounts (different profiles can have the same visible name).
    const prose = normalize(plain).replace(/(?:https?:\/\/|www\.|(?:m\.)?facebook\.com\/)\S+/gu,' ');
    for (const hit of prose.matchAll(/(?:^|[^\p{L}\p{N}_.@\/])@([\p{L}\p{N}_]+(?:\.[\p{L}\p{N}_]+)*)/gu)) {
      if (!aliases.has(hit[1])) tagged.add('@'+hit[1]);
    }
    return {text:text.trim(),tagCount:tagged.size,body};
  }

  function readRow(row) {
    const label = compact(row.getAttribute('aria-label'));
    const authors = [], stamps = [];
    for (const a of row.querySelectorAll('a[href]')) {
      if (a.closest(rowSelector) !== row || a.closest(hidden)) continue;
      const u = facebook(a.getAttribute('href'));
      const key = u && commentKey(u);
      if (!key) continue;
      const source = post(u);
      if (source) {
        if (key.post && number.test(source.key) && source.key !== key.post) continue;
        stamps.push({source,anchor:a,...key});
        continue;
      }
      const profile = person(u);
      const name = profileText(a);
      if (profile && name && name.length <= 200 && label.includes(name))
        authors.push({profile,name,anchor:a,...key});
    }
    const pairs = new Map();
    for (const author of authors) {
      for (const stamp of stamps) {
        if (author.id !== stamp.id || !(author.anchor.compareDocumentPosition(stamp.anchor) & 4)) continue;
        const source = stamp.source;
        const postId = number.test(source.key) ? source.key : stamp.post;
        if (postId && author.post && author.post !== postId) continue;
        const key = [source.url,stamp.id,author.profile.key,author.name].join('\n');
        pairs.set(key,{author,stamp,source,row});
      }
    }
    return pairs.size === 1 ? pairs.values().next().value : null;
  }

  function readReplyRow(row) {
    const label = compact(row.getAttribute('aria-label'));
    const authors = [], stamps = [];
    for (const anchor of row.querySelectorAll('a[href]')) {
      if (anchor.closest(rowSelector) !== row || anchor.closest(hidden)) continue;
      const url = facebook(anchor.getAttribute('href'));
      if (!url) continue;
      const source = post(url);
      if (source) {
        const parents = url.searchParams.getAll('comment_id');
        const children = url.searchParams.getAll('reply_comment_id');
        if (parents.length !== 1 || children.length !== 1 ||
            !number.test(parents[0]) || !number.test(children[0]) || parents[0] === children[0]) continue;
        stamps.push({source,anchor,parentId:parents[0],id:children[0]});
        continue;
      }
      const key = commentKey(url), profile = person(url), name = profileText(anchor);
      // A numeric-only author link cannot independently prove the child or
      // its post. Require Facebook's encoded comment:<post>_<child> pair.
      if (key?.post && profile && name && name.length <= 200 && label.includes(name))
        authors.push({anchor,profile,name,...key});
    }
    const pairs = new Map();
    for (const author of authors) for (const stamp of stamps) {
      if (author.id !== stamp.id || !(author.anchor.compareDocumentPosition(stamp.anchor) & 4) ||
          (number.test(stamp.source.key) && stamp.source.key !== author.post)) continue;
      const value = {id:stamp.id,parentId:stamp.parentId,postId:author.post,
        source:stamp.source.url,profileUrl:author.profile.url,name:author.name};
      pairs.set(JSON.stringify(value),value);
    }
    return pairs.size === 1 ? pairs.values().next().value : null;
  }

  function topProof({author,stamp,source}) {
    return {id:stamp.id,postId:author.post || (number.test(source.key) ? source.key : ''),
      source:source.url,profileUrl:author.profile.url,name:author.name};
  }
  const sameProof = (a,b) => a && b && JSON.stringify(a) === JSON.stringify(b);
  function validReply(reply, tops) {
    const parent = tops.get(reply.parentId);
    return parent && parent.id !== reply.id && parent.source === reply.source &&
      parent.postId === reply.postId && !tops.has(reply.id);
  }

  function metadata(scope, pageKeys) {
    let pageName = '';
    const counts = new Set(), headings = new Map();
    for (const el of scope.querySelectorAll('h1,h2,h3,[role="heading"],[role="button"],button')) {
      const parent = el.closest(rowSelector);
      if (el.closest(hidden) || (parent && !parent.querySelector(rowSelector))) continue;
      const label = compact(el.getAttribute('aria-label') || el.textContent);
      if (label.length > 400) continue;
      const owner = /^(?:回應|回應了)?(.+?)的貼文(?:$|[，,])/.exec(label) ||
        /^(?:React to )?(.+?)(?:'s|’s) post(?:$|[，,])/i.exec(label);
      if (!pageName && owner) pageName = owner[1].trim();
      const count = /(?:^|[，,：:]\s*)([0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)\s*(?:則留言|条评论|comments?)$/i.exec(label);
      if (count) counts.add(Number(count[1].replace(/,/g,'')));
    }
    for (const a of scope.querySelectorAll('h1 a[href],h2 a[href],h3 a[href],[role="heading"] a[href]')) {
      const parent = a.closest(rowSelector);
      if (a.closest(hidden) || (parent && !parent.querySelector(rowSelector))) continue;
      const u = facebook(a.getAttribute('href'));
      if (!u || u.searchParams.has('comment_id')) continue;
      const profile = person(u);
      const label = compact(a.textContent);
      if (profile && label && label.length <= 200) headings.set(profile.key,label);
    }
    const exact = [...pageKeys].find(key => headings.has(key));
    if (exact) pageName = headings.get(exact);
    else if (pageName && headings.size === 1 && pageKeys.size === 1 && scope.matches?.('[role="dialog"]')) {
      // A numeric post path and a vanity URL in the post heading may both
      // identify the Page. Require a single heading matching the post title.
      const [[key,label]] = headings;
      if (pageName === label && number.test(key) !== number.test([...pageKeys][0])) pageKeys.add(key);
    }
    return {pageName,expected:counts.size === 1 ? [...counts][0] : null};
  }

  globalThis.readDrawPost = function readDrawPost(doc, postUrl) {
    // Inert HTML has no trustworthy location. Infer the post only if *all*
    // independently verified timestamp links identify a single post.
    const infer = (postUrl == null || postUrl === '') &&
      (doc.nodeType === 11 || (doc.nodeType === 9 && !doc.defaultView));
    const target = typeof postUrl === 'string' && /^https:\/\//i.test(postUrl) && post(facebook(postUrl));
    if (!target && !infer) throw new Error('請開啟 Facebook 粉絲專頁的單篇貼文。');
    // A public pfbid URL can resolve to a numeric post in comment links.
    // Never join different post URLs simply because their titles match.
    const groups = new Map();
    for (const row of doc.querySelectorAll(rowSelector)) {
      if (row.closest(hidden)) continue;
      const pair = readRow(row);
      if (!pair) continue;
      const {owner,key,url} = pair.source;
      if (target) {
        if (number.test(target.owner) === number.test(owner) && target.owner.toLowerCase() !== owner.toLowerCase()) continue;
        if (key !== target.key && (number.test(target.key) ? pair.author.post !== target.key : !number.test(key))) continue;
      }
      if (!groups.has(url)) groups.set(url,[]);
      groups.get(url).push(pair);
    }
    if (!groups.size) throw new Error('尚未找到可核對的姓名與原留言連結。請開啟單篇貼文並展開留言。');
    const exact = [...groups.values()].filter(group => group[0].source.key === target?.key);
    const selected = exact.length ? exact : [...groups.values()];
    if (selected.length !== 1) throw new Error('畫面中有多篇貼文的留言，請單獨開啟要抽獎的貼文。');
    const pairs = selected[0], source = pairs[0].source;
    const pageKeys = new Set([source.owner.toLowerCase()]);
    if (target) pageKeys.add(target.owner.toLowerCase());
    const scope = pairs[0].row.closest('[role="dialog"]') || doc;
    const {pageName,expected} = metadata(scope,pageKeys);
    const rows = new Map();
    for (const {row,author,stamp} of pairs) {
      const id = stamp.id;
      const name = author.name;
      const profileUrl = author.profile.url;
      const commentUrl = source.url + '?comment_id=' + id;
      const {text,tagCount,body} = message(row,author,stamp);
      const byPage = pageKeys.has(author.profile.key);
      const prior = rows.get(id);
      if (prior && (prior.profileUrl !== profileUrl || prior.name !== name || (prior.tagCount || 0) !== tagCount || prior.text !== text))
        throw new Error('同一則留言出現不同的作者或內容。請重新載入貼文再試。');
      const avatarUrl = !byPage && (authorPhoto(row,author,stamp,body) || prior?.avatarUrl);
      rows.set(id,{id,name,profileUrl,commentUrl,text,byPage,...(tagCount || /[@＠]/u.test(text) ? {tagCount} : {}),
        ...(avatarUrl ? {avatarUrl} : {})});
    }
    const comments = [...rows.values()];
    const ownerName = comments.find(c=>c.byPage)?.name;
    const result = {schema:'camp168-facebook-v1', postUrl:source.url, pageName:ownerName || pageName, expected, comments};
    const tops = new Map();
    for (const pair of pairs) {
      const proof = topProof(pair), prior = tops.get(proof.id);
      if (prior && !sameProof(prior,proof)) throw new Error('同一則留言的貼文資料不一致。');
      tops.set(proof.id,proof);
    }
    const replies = new Map();
    for (const row of doc.querySelectorAll(rowSelector)) {
      if (row.closest(hidden)) continue;
      const reply = readReplyRow(row);
      if (!reply || reply.source !== source.url) continue;
      const prior = replies.get(reply.id);
      if (rows.has(reply.id) || (prior && !sameProof(prior,reply)))
        throw new Error('同一個回覆 ID 出現不同的留言資料。');
      replies.set(reply.id,reply);
    }
    audits.set(result,{rawTotal:expected,tops,replies});
    return result;
  };

  // Re-read the visible comment links in the same isolated document. Facebook
  // can render a numeric permalink for a post opened using a pfbid URL.
  globalThis.confirmDrawPost = function confirmDrawPost(doc, url, source, total) {
    const target = post(facebook(url));
    if (!target || post(facebook(doc.location.href))?.url !== target.url) return false;
    const scope = liveScope(doc,target);
    if (!scope) return false;
    try {
      const current = globalThis.readDrawPost(scope,url);
      if (current.postUrl !== source) return false;
      const audit = audits.get(current);
      const verified = completedAudit;
      if (verified && verified.doc === doc && verified.url === target.url && verified.source === source &&
          verified.topTotal === total) {
        if (audit.rawTotal !== verified.rawTotal || (!verified.partial && audit.rawTotal !== total + verified.replies.size)) return 'count';
        for (const [id,proof] of audit.tops)
          if (!sameProof(verified.tops.get(id),proof)) return 'count';
        for (const [id,reply] of audit.replies)
          if (!validReply(reply,verified.tops) || !sameProof(verified.replies.get(id),reply)) return 'count';
      } else if (current.expected !== total) return 'count';
      const canonical = post(facebook(source));
      if (!canonical) return false;
      if (target.key === canonical.key) return true;
      // No inference from page names alone. Require an independent post link
      // inside this view, or document-level canonical metadata for this post.
      if (number.test(target.key) === number.test(canonical.key)) return false;
      const metadata = [...doc.querySelectorAll('link[rel="canonical"],meta[property="og:url"]')];
      if (metadata.some(el => post(facebook(el.href || el.content))?.url === source)) return true;
      const links = [...scope.querySelectorAll('a[href]')].filter(el => !el.closest(hidden) &&
        !el.closest(rowSelector) && !facebook(el.href)?.searchParams.has('comment_id'));
      if (links.some(el => post(facebook(el.href))?.url === target.url)) return true;
      // Numeric aliases must also be tied to the current post in the dialog.
      // FB encodes the numeric post key in the author's comment link.
      return scope.matches?.('[role="dialog"]') === true && number.test(canonical.key) &&
        links.some(el => el.closest('h1,h2,h3,[role="heading"]') &&
          person(facebook(el.href))?.key === target.owner.toLowerCase()) &&
        [...scope.querySelectorAll(rowSelector)].some(el => {
          const pair = readRow(el);
          return pair?.source.url === source && pair.author.post === canonical.key;
        });
    } catch { return false; }
  };

  // Use the post in the active dialog. Facebook can keep another copy and
  // unrelated posts mounted in the feed while its dialog is open.
  function liveScope(doc, target) {
    const dialogs = [...doc.querySelectorAll('[role="dialog"]')].filter(el =>
      !el.closest(hidden) && el.getClientRects().length);
    const fits = el => {
      const source = post(facebook(el.getAttribute('href')));
      if (!source || el.closest(hidden)) return false;
      if (number.test(source.owner) === number.test(target.owner) &&
          source.owner.toLowerCase() !== target.owner.toLowerCase()) return false;
      return source.key === target.key || number.test(source.key) !== number.test(target.key);
    };
    const matchingRow = root => [...root.querySelectorAll(rowSelector+' a[href*="comment_id="]')].find(fits);
    for (const el of dialogs.reverse()) {
      const stamp = matchingRow(el);
      if (stamp) return stamp.closest('[role="dialog"]');
    }
    if (dialogs.some(d => d.querySelector(rowSelector+' a[href*="comment_id="]'))) return null;
    const stamp = matchingRow(doc);
    return stamp?.closest('[role="feed"] > [role="article"],main,[role="main"]') ||
      (stamp ? doc : null);
  }

  const more = /^(?:查看|顯示|載入|檢視|显示|加载)(?:更多|先前的?|之前的?|較早的?|更早的?|其他|另外)\s*(?:[\d,]+\s*則?)?\s*(?:留言|评论)$|^(?:view|see|load|show) (?:\d+ )?(?:more|previous|earlier) comments?$/i;
  const hiddenMore = /^(?:查看|檢視|顯示|显示)(?:[\d,]+\s*則?)?隱藏的?留言$|^查看隐藏的?评论$|^(?:view|see|show) hidden comments?$/i;
  const replyMore = /^(?:(?:查看|檢視|顯示|显示|載入|加载)\s*(?:更多|先前的?|之前的?)?\s*(?:[\d,]+\s*則?\s*)?(?:回覆|回复)|(?:view|see|show|load)\s+(?:(?:more|previous)\s+)?(?:[\d,]+\s+)?repl(?:y|ies))$/i;
  const currentFilter = /^(?:最相關|最相關的留言|最相关|熱門留言|最新|最新留言|從新到舊|most relevant|top comments|newest|most recent)$/i;
  const allFilter = /^(?:所有留言|全部留言|所有评论|全部评论|all comments)$/i;
  function visibleControl(el) {
    if (el.closest(hidden+',a[href],form,[contenteditable="true"],[aria-disabled="true"],[disabled]') ||
        !el.getClientRects().length) return false;
    const style = getComputedStyle(el);
    return style.visibility === 'visible' && style.pointerEvents !== 'none';
  }
  function buttons(scope) {
    return [...scope.querySelectorAll('button,[role="button"],[role="combobox"]')].filter(el => {
      if (el.closest(rowSelector) || el.closest('[role="menu"]')) return false;
      return visibleControl(el);
    });
  }
  const named = (el, pattern) => pattern.test(compact(el.getAttribute('aria-label'))) ||
    pattern.test(compact(el.textContent));
  function replyButtons(scope,tops,source) {
    return [...scope.querySelectorAll('button,[role="button"]')].filter(el => {
      if (!visibleControl(el) || !named(el,replyMore) || el.closest('[role="menu"]')) return false;
      let row = el.closest(rowSelector), pair = row && readRow(row);
      if (!row) {
        // Facebook also renders replies in a sibling branch of the parent.
        // Accept only its bounded, two-branch thread wrapper, never the
        // page/list root or a container holding multiple top-level comments.
        for (let wrapper=el.parentElement, depth=0; wrapper && wrapper!==scope && depth<8; wrapper=wrapper.parentElement,depth++) {
          if (wrapper.matches('body,main,[role="main"],[role="dialog"],[role="feed"],form')) break;
          const articles=[...wrapper.querySelectorAll(rowSelector)];
          if (!articles.length) continue;
          const branches=[...wrapper.children];
          if (wrapper.tagName!=='DIV' || branches.length!==2 || branches.some(branch=>branch.tagName!=='DIV' || branch.matches(rowSelector)) ||
              !branches[1].contains(el) || articles.length>32) break;
          const parents=articles.map(article=>({row:article,pair:readRow(article)})).filter(item=>item.pair);
          if (parents.length!==1) break;
          const parent=parents[0];
          if (!branches[0].contains(parent.row) || parent.row.closest(hidden) ||
              !(parent.row.compareDocumentPosition(el)&4) || parent.pair.source.url!==source ||
              !sameProof(tops.get(parent.pair.stamp.id),topProof(parent.pair))) break;
          const valid=articles.every(article=>article===parent.row || (()=>{
            const reply=readReplyRow(article);
            return reply && reply.parentId===parent.pair.stamp.id && validReply(reply,tops);
          })());
          if (valid) {row=parent.row;pair=parent.pair;}
          break;
        }
      }
      if (!pair || pair.source.url !== source || !sameProof(tops.get(pair.stamp.id),topProof(pair))) return false;
      // Only the parent's ordinary view-replies control, never a button in
      // message content, a nested reply, or an unrelated article.
      const {body} = message(row,pair.author,pair.stamp);
      return !body?.contains(el);
    });
  }
  function scrollArea(row, scope, doc) {
    for (let p=row?.parentElement; p && p!==doc.body; p=p.parentElement) {
      if (p.clientHeight && p.scrollHeight > p.clientHeight + 4 &&
          /^(?:auto|scroll|overlay)$/.test(getComputedStyle(p).overflowY)) return p;
      if (p === scope && scope.matches?.('[role="dialog"]')) break;
    }
    return scope.matches?.('[role="dialog"]') ? null : doc.scrollingElement;
  }
  function pause(ms, signal) {
    return new Promise((resolve,reject) => {
      const done = () => { signal?.removeEventListener('abort',abort); resolve(); };
      const timer = setTimeout(done,ms);
      function abort() { clearTimeout(timer); reject(new Error('已停止讀取。')); }
      if (signal?.aborted) abort();
      else signal?.addEventListener('abort',abort,{once:true});
    });
  }

  // Trigger only ordinary controls in this post. Check each batch as it
  // appears so a recycled DOM row never changes the roster by position.
  globalThis.expandDrawPost = async function expandDrawPost(doc, postUrl, options = {}) {
    const {signal,onProgress,timeoutMs=115000,idleMs=12000,allowIncomplete=true} = options;
    const target = post(facebook(postUrl));
    const start = Date.now(), rows = new Map();
    const tops = new Map(), replyCandidates = new Map(), replies = new Map();
    completedAudit = null;
    let changedAt=start, lastAction=0, latest, expected=null, filterChecked=false;
    let lastProgress='', lastNudge=0, lastPressed=null, previousCount=0;
    let failureCode='FBDBG-FAILED';
    const trace=[];
    function note(action) {
      trace.push({ms:Date.now()-start,action,top:rows.size,replies:replies.size,expected});
      if(trace.length>40)trace.shift();
    }
    function diagnostic() {
      const report={schema:'camp168-draw-debug-v1',readerVersion:'2026.12.21.4',code:failureCode,
        elapsedMs:Date.now()-start,idleMs:Date.now()-changedAt,
        counts:{expected,top:rows.size,verifiedReplies:replies.size,replyCandidates:replyCandidates.size,
          accounted:rows.size+replies.size,missing:expected===null?null:expected-rows.size-replies.size},trace};
      try {
        const scope=liveScope(doc,target);
        report.page={ready:doc.readyState,visibility:doc.visibilityState,scopeFound:Boolean(scope)};
        if(!scope)return report;
        const articles=[...scope.querySelectorAll(rowSelector)];
        report.dom={articles:articles.length,hidden:0,top:0,replies:0,unparsed:0,unparsedWithReplyLink:0};
        for(const row of articles) {
          if(row.closest(hidden)){report.dom.hidden++;continue;}
          if(readRow(row))report.dom.top++;
          else if(readReplyRow(row))report.dom.replies++;
          else {report.dom.unparsed++;if(row.querySelector('a[href*="reply_comment_id="]'))report.dom.unparsedWithReplyLink++;}
        }
        report.unverifiedReplies={parentMissing:0,postMismatch:0,sourceMismatch:0,other:0};
        for(const reply of replyCandidates.values()) {
          if(validReply(reply,tops))continue;
          const parent=tops.get(reply.parentId);
          report.unverifiedReplies[!parent?'parentMissing':parent.postId!==reply.postId?'postMismatch':parent.source!==reply.source?'sourceMismatch':'other']++;
        }
        const eligible=new Set(replyButtons(scope,tops,latest?.postUrl));
        const controls=buttons(scope);
        report.controls={more:controls.filter(el=>named(el,more)).length,hiddenMore:controls.filter(el=>named(el,hiddenMore)).length,filter:controls.filter(el=>named(el,currentFilter)).length,replyEligible:eligible.size,replyCandidates:[]};
        for(const el of scope.querySelectorAll('button,[role="button"]')) {
          if(!named(el,replyMore))continue;
          const item={visible:visibleControl(el),eligible:eligible.has(el),inArticle:Boolean(el.closest(rowSelector)),ancestors:[]};
          for(let p=el.parentElement,depth=0;p&&p!==scope&&depth<8;p=p.parentElement,depth++) {
            item.ancestors.push({tag:['DIV','SPAN','UL','LI','SECTION','ARTICLE','MAIN'].includes(p.tagName)?p.tagName:'OTHER',children:p.children.length,articles:p.querySelectorAll(rowSelector).length});
          }
          report.controls.replyCandidates.push(item);
          if(report.controls.replyCandidates.length===12)break;
        }
        const last=[...scope.querySelectorAll(rowSelector+' a[href*="comment_id="]')].reverse().find(el=>post(facebook(el.getAttribute('href')))?.url===latest?.postUrl&&!el.closest(hidden));
        const area=scrollArea(last,scope,doc);
        report.scroll=area?{top:Math.round(area.scrollTop),height:area.scrollHeight,client:area.clientHeight,atEnd:area.scrollHeight-area.clientHeight-area.scrollTop<=3}:null;
        report.loading=scope.querySelectorAll('[role="progressbar"],[aria-busy="true"]').length;
      }catch{report.probeFailed=true;}
      return report;
    }
    const progress = phase => {
      const stamp = [rows.size,expected,phase].join(':');
      if (stamp !== lastProgress) {note('progress');onProgress?.({loaded:rows.size,expected,phase});}
      lastProgress=stamp;
    };
    function check() {
      if (signal?.aborted) throw new Error('已停止讀取。');
      if (!target || !doc.defaultView || post(facebook(doc.location.href))?.url !== target.url)
        throw new Error('貼文已變更，已停止讀取。');
      if (Date.now()-start >= timeoutMs || Date.now()-changedAt >= idleMs) {
        failureCode=Date.now()-start>=timeoutMs?'FBDBG-TIMEOUT':'FBDBG-STALLED';
        throw new Error('已核對 ' + rows.size + ' 則主留言、' + replies.size + ' 則回覆，合計 ' +
          (rows.size + replies.size) + '／' + (expected ?? '？') + ' 則。仍有留言或回覆無法載入，尚未傳送。請保留原貼文，再開啟擴充功能重試。');
      }
    }
    try {
    while (true) {
      check();
      const scope = liveScope(doc,target);
      if (!scope) {
        progress('等待貼文顯示留言');
        await pause(320,signal);
        continue;
      }
      let snapshot;
      try { snapshot = globalThis.readDrawPost(scope,postUrl); }
      catch (e) {
        if (!e.message.startsWith('尚未找到')) throw e;
        progress('等待留言連結');
        await pause(360,signal);
        continue;
      }
      if (snapshot.expected) {
        if (expected && expected !== snapshot.expected)
          throw new Error('讀取期間留言總數有變動。已停止傳送，請重新確認貼文。');
        expected=snapshot.expected;
        if (expected>20000) throw new Error('這篇貼文超過 20,000 則上限。');
      }
      if (latest && snapshot.postUrl !== latest.postUrl)
        throw new Error('載入了不同的貼文，已停止讀取。請單獨開啟活動貼文。');
      latest=snapshot;
      const audit = audits.get(snapshot);
      for (const [id,proof] of audit.tops) {
        const prior = tops.get(id);
        if (prior && !sameProof(prior,proof)) throw new Error('同一則留言的貼文資料已變更。');
        if (replyCandidates.has(id)) throw new Error('回覆 ID 與頂層留言重複。');
        tops.set(id,proof);
      }
      for (const [id,reply] of audit.replies) {
        const prior = replyCandidates.get(id);
        if (tops.has(id) || (prior && !sameProof(prior,reply)))
          throw new Error('同一個回覆 ID 出現不同的留言資料。');
        replyCandidates.set(id,reply);
      }
      for (const [id,reply] of replyCandidates) {
        if (validReply(reply,tops)) replies.set(id,reply);
      }
      for (const row of snapshot.comments) {
        const prior=rows.get(row.id);
        if (prior && (prior.name!==row.name || prior.profileUrl!==row.profileUrl ||
            prior.byPage!==row.byPage || prior.tagCount!==row.tagCount || prior.text!==row.text))
          throw new Error('同一則留言的姓名或內容已變更。已停止傳送，請重新確認貼文。');
        // Facebook can unmount a lazy photo while its comment stays mounted.
        if (!row.avatarUrl && prior?.avatarUrl) row.avatarUrl = prior.avatarUrl;
        rows.set(row.id,row);
      }
      if (previousCount!==rows.size+replies.size) {
        previousCount=rows.size+replies.size;
        changedAt=Date.now();
        lastPressed=null;
      }
      if (rows.size+replies.size===expected) {
        completedAudit = {doc,url:target.url,source:latest.postUrl,rawTotal:expected,
          topTotal:rows.size,tops:new Map(tops),replies:new Map(replies)};
        expected = rows.size;
        progress(replies.size ? '已核對頂層留言，已排除 ' + replies.size +
          ' 則回覆（原總數 ' + completedAudit.rawTotal + '）' : '已核對全部留言');
        return {...latest,expected,comments:[...rows.values()]};
      }
      if (rows.size+replies.size>20000 || (expected && rows.size+replies.size>expected))
        throw new Error('已讀筆數超過貼文總數。已停止傳送，請重新確認貼文。');
      const controls = buttons(scope);
      if (!filterChecked) {
        filterChecked=true;
        const sort=controls.find(el=>named(el,currentFilter) &&
          (el.hasAttribute('aria-haspopup') || el.hasAttribute('aria-expanded') || el.getAttribute('role')==='combobox'));
        if (sort) {
          progress('切換為所有留言');
          const menus = new Set([...doc.querySelectorAll('[role="menu"],[role="listbox"]')].filter(visibleControl));
          if (sort.getAttribute('aria-expanded')!=='true') sort.click();
          for (let attempt=0;attempt<10;attempt++) {
            await pause(150,signal);
            check();
            const all = [...doc.querySelectorAll('[role="menuitemradio"],[role="menuitem"],[role="option"],[role="radio"]')]
              .filter(el=>visibleControl(el) && !el.closest(rowSelector) &&
                (!menus.has(el.closest('[role="menu"],[role="listbox"]')) ||
                 el.closest('[role="menu"],[role="listbox"]')?.id===sort.getAttribute('aria-controls')) &&
                (named(el,allFilter)||[...el.querySelectorAll('span')].some(x=>named(x,allFilter))));
            if (all.length===1) {
              all[0].click();
              rows.clear(); tops.clear(); replyCandidates.clear(); replies.clear();
              previousCount=0; latest=null; expected=null;
              changedAt=Date.now();
              await pause(540,signal);
              break;
            }
          }
          continue;
        }
      }
      const now = Date.now();
      const button = controls.find(el=>named(el,more)) || controls.find(el=>named(el,hiddenMore)) ||
        replyButtons(scope,tops,snapshot.postUrl)[0];
      const loading = [...scope.querySelectorAll('[role="progressbar"],[aria-busy="true"]')]
        .some(el=>!el.closest(rowSelector) && !el.closest(hidden) && el.getClientRects().length);
      if (button) {
        progress(named(button,hiddenMore)?'查看隱藏的留言':named(button,replyMore)?'核對已展開回覆':'載入更多留言');
        if (!loading && (lastPressed!==button || now-lastAction>3200)) {
          lastPressed=button;
          lastAction=now;
          button.scrollIntoView({block:'nearest',behavior:'instant'});
          note(named(button,replyMore)?'click-replies':named(button,hiddenMore)?'click-hidden':'click-more');
          button.click();
        }
      } else {
        progress(expected ? '自動捲動載入留言' : '核對貼文總數');
        const anchor = [...scope.querySelectorAll(rowSelector+' a[href*="comment_id="]')].reverse()
          .find(el=>post(facebook(el.getAttribute('href')))?.url===snapshot.postUrl && !el.closest(hidden));
        const area = scrollArea(anchor,scope,doc);
        if (area && !loading) {
          const end=area.scrollHeight-area.clientHeight;
          if (end-area.scrollTop>3) area.scrollTop=end;
          else if (now-changedAt>1700 && now-lastNudge>2800 && end>0) {
            area.scrollTop=Math.max(0,end-Math.min(360,area.clientHeight*.65));
            lastNudge=now;
          }
        }
      }
      await pause(380,signal);
    }
    } catch(error) {
      const report=diagnostic();
      globalThis.camp168DrawDiagnostics=report;
      // The owner permits sending the verified subset when loading stalls.
      // URL, identity, duplicate and conflicting-proof failures still abort.
      if(allowIncomplete && ['FBDBG-STALLED','FBDBG-TIMEOUT'].includes(failureCode) &&
          latest && rows.size>0 && Number.isInteger(expected) && expected>rows.size+replies.size &&
          !signal?.aborted && post(facebook(doc.location.href))?.url===target?.url) {
        completedAudit={doc,url:target.url,source:latest.postUrl,rawTotal:expected,
          topTotal:rows.size,tops:new Map(tops),replies:new Map(replies),partial:true};
        const collection={partial:true,rawTotal:expected,verifiedReplies:replies.size,
          missing:expected-rows.size-replies.size,reason:failureCode==='FBDBG-STALLED'?'stalled':'timeout'};
        return {...latest,expected:rows.size,comments:[...rows.values()],collection};
      }
      error.message+='\n[FBDBG]\n'+JSON.stringify(report);
      throw error;
    }
  };
})();
