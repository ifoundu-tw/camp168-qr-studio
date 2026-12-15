const graph = {
  fb: 'https://graph.facebook.com',
  ig: 'https://graph.instagram.com'
};
const version = 'v27.0';
const idPattern = /^\d+(?:_\d+)?$/;
const postKey = /^[A-Za-z0-9_-]{1,160}$/;
const facebookHosts = new Set(['facebook.com', 'www.facebook.com', 'm.facebook.com', 'web.facebook.com']);
const instagramHosts = new Set(['instagram.com', 'www.instagram.com', 'm.instagram.com']);
const headers = {'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff', 'Referrer-Policy': 'no-referrer'};

function json(body, status = 200) {
  return Response.json(body, {status, headers});
}

class MetaError extends Error {}

class FieldError extends MetaError {}

async function graphRead(platform, path, token, params, signal, asset) {
  const url = new URL('/' + version + '/' + path, graph[asset ? 'fb' : platform]);
  for (const [key, value] of Object.entries(params)) url.searchParams.set(key, value);
  if (asset?.proof) url.searchParams.set('appsecret_proof', asset.proof);
  const response = await fetch(url, {
    headers: {Authorization: 'Bearer ' + token},
    redirect: 'error',
    signal
  });
  const data = await response.json();
  if (!response.ok || data.error) {
    const {code, error_subcode: subcode} = data.error ?? {};
    const suffix = Number.isInteger(code) ? '（Meta 代碼 ' + code +
      (Number.isInteger(subcode) ? '／' + subcode : '') + '）' : '';
    // Only a field-specific Graph rejection warrants retrying a smaller projection.
    const fieldError = [100, 10, 200, 2500].includes(code) && !data.error.is_transient &&
      /\bpermalink_url\b|\bfrom\s*\{|\bfields?\b.{0,48}\b(?:from|name)\b|\b(?:from|name)\b.{0,16}\bfield\b/i.test(data.error.message ?? '');
    const ErrorType = fieldError ? FieldError : MetaError;
    throw new ErrorType('Meta 無法讀取資料，請確認權杖、讀取權限及貼文 ID。' + suffix);
  }
  return data;
}

function makePost(platform, data) {
  const content = (data.message || data.caption || '').replace(/\s+/g, ' ').trim();
  const date = (data.created_time || data.timestamp || '').slice(0, 10);
  return {
    id: data.id,
    title: [date, content.slice(0, 85) || '貼文 ' + data.id].filter(Boolean).join(' · '),
    link: platform === 'fb' ? data.permalink_url || '' : data.permalink || ''
  };
}

function parsePostUrl(value) {
  if (typeof value !== 'string' || value.length > 2048) return null;
  try {
    const url = new URL(value);
    return url.protocol === 'https:' && !url.port && !url.username && !url.password ? url : null;
  } catch {
    return null;
  }
}

function permalinkKey(platform, url) {
  if (!url) return null;
  const parts = url.pathname.split('/').filter(Boolean);
  if (platform === 'ig' && instagramHosts.has(url.hostname)) {
    const [type, key] = parts.slice(-2);
    return ['p','reel','reels','tv'].includes(type) && postKey.test(key ?? '') ? key : null;
  }
  if (platform !== 'fb' || !facebookHosts.has(url.hostname)) return null;
  if (['permalink.php','story.php','photo.php','photo','watch'].includes(parts[0])) {
    const key = url.searchParams.get('story_fbid') ?? url.searchParams.get('fbid') ?? url.searchParams.get('v');
    return postKey.test(key ?? '') ? key : null;
  }
  const [type, key] = parts.slice(-2);
  if (['posts','reel','videos','photos'].includes(type) && postKey.test(key ?? '')) return key;
  if (parts.includes('photos') && /^\d+$/.test(key ?? '')) return key;
  return null;
}

function isFacebookShare(url) {
  return (facebookHosts.has(url.hostname) && /^\/share\/(?:[prv]\/)?[A-Za-z0-9_-]+\/?$/.test(url.pathname))
    || (url.hostname === 'fb.watch' && /^\/[A-Za-z0-9_-]+\/?$/.test(url.pathname));
}

async function resolveKey(platform, value, signal) {
  let url = parsePostUrl(value);
  for (let hop = 0; url && hop <= 4; hop++) {
    const key = permalinkKey(platform, url);
    if (key) return key;
    if (platform !== 'fb' || !isFacebookShare(url) || hop === 4) break;
    url.search = '';
    url.hash = '';
    let location;
    try {
      const response = await fetch(url, {redirect:'manual', signal});
      location = response.status >= 300 && response.status < 400 ? response.headers.get('Location') : null;
      await response.body?.cancel();
    } catch {
      break;
    }
    if (!location) break;
    url = parsePostUrl(new URL(location, url).href);
  }
  throw new MetaError('無法辨識這個貼文網址。若是 Facebook 分享連結，請先開啟貼文，再複製瀏覽器網址列中的網址。');
}

async function postCollection(platform, token, signal, asset) {
  if (platform === 'fb') {
    return {path:(asset?.id ?? 'me') + '/published_posts', fields:'id,message,created_time,permalink_url'};
  }
  if (asset) return {path:asset.id + '/media', fields:'id,caption,timestamp,permalink'};
  const owner = await graphRead(platform, 'me', token, {fields:'user_id'}, signal);
  const id = String(owner.user_id ?? owner.id ?? '');
  if (!idPattern.test(id)) throw new MetaError('無法辨識 Instagram 帳號 ID。');
  return {path:id + '/media', fields:'id,caption,timestamp,permalink'};
}

async function posts(platform, token, signal, asset) {
  const {path, fields} = await postCollection(platform, token, signal, asset);
  const result = await graphRead(platform, path, token, {fields, limit:'50'}, signal, asset);
  return result.data.map(post => makePost(platform, post));
}

async function commentsByUrl(platform, url, token, signal, asset) {
  const wanted = await resolveKey(platform, url, signal);
  const {path, fields} = await postCollection(platform, token, signal, asset);
  const params = {fields, limit:'100'};
  const cursors = new Set();
  for (let page = 0; page < 40; page++) {
    const result = await graphRead(platform, path, token, params, signal, asset);
    if (!Array.isArray(result.data)) throw new MetaError('Meta 未回傳可辨識的貼文清單。');
    for (const item of result.data) {
      const post = makePost(platform, item);
      const key = permalinkKey(platform, parsePostUrl(post.link));
      if (key === wanted || (platform === 'fb' && /^\d+$/.test(wanted) && post.id?.split('_')[1] === wanted)) {
        return comments(platform, post.id, token, signal, post, asset);
      }
    }
    if (!result.paging?.next) throw new MetaError('已授權的帳號中找不到這則貼文。請確認是你管理的粉專或 IG 帳號發布的貼文。');
    const after = result.paging.cursors?.after;
    if (!after || cursors.has(after)) throw new MetaError('貼文清單分頁未完成，請重試或改用貼文 ID 匯入。');
    cursors.add(after);
    params.after = after;
  }
  throw new MetaError('已達貼文搜尋上限。較早的貼文請改用貼文 ID 匯入。');
}

function addFacebookComment(rows, item, pageId) {
  const name = typeof item.from?.name === 'string' ? item.from.name.trim() : '';
  const account = String(item.from?.id ?? '').trim();
  const text = item.message ?? '';
  const url = parsePostUrl(item.permalink_url);
  const expectedId = /^(?:\d+_)?(\d+)$/.exec(item.id)?.[1];
  const commentLink = url && facebookHosts.has(url.hostname) && permalinkKey('fb', url) &&
    (!expectedId || [expectedId, item.id].includes(url.searchParams.get('comment_id'))) &&
    ![...url.searchParams.keys()].some(key => /^(?:access_token|appsecret_proof|code)$/i.test(key)) ? url.href : '';
  const previous = rows.get(item.id);
  if (!previous) {
    rows.set(item.id, {commentId:item.id, byPage:pageId === account, account, name, text, commentLink});
    return;
  }

  // Adjacent pages can overlap. Never combine conflicting identities or edits.
  if ((previous.account && account && previous.account !== account) ||
      (previous.name && name && previous.name !== name) ||
      (previous.text && text && previous.text !== text)) return;
  previous.account ||= account;
  previous.name ||= name;
  previous.text ||= text;
  previous.commentLink ||= commentLink;
  previous.byPage = pageId === previous.account;
}

// Reuse only unambiguous names returned for exactly the same account in
// this post. Never infer an author from a shared message or a mention.
function fillKnownNames(rows, names) {
  for (const row of rows) {
    if (!row.name && !row.byPage && names.get(row.account)) {
      row.name = names.get(row.account);
      row.nameFromAccount = true;
    }
  }
}

async function comments(platform, id, token, signal, post, asset) {
  const isFb = platform === 'fb';
  if (typeof id !== 'string' || !idPattern.test(id)) throw new MetaError('Meta 未回傳可辨識的貼文 ID。');
  if (!post) {
    const fields = isFb ? 'id,message,created_time,permalink_url' : 'id,caption,timestamp,permalink';
    const record = await graphRead(platform, id, token, {fields}, signal, asset);
    post = makePost(platform, record);
  }
  const pageId = isFb ? /^(\d+)_\d+$/.exec(post.id ?? '')?.[1] ?? asset?.id : undefined;
  const fbFields = 'id,message,from{id,name},permalink_url';
  const params = {fields: isFb ? fbFields : 'id,text,from,username', limit:'100'};
  if (isFb) params.filter = 'toplevel';

  const commentsById = new Map();
  const withFrom = new Set();
  const names = new Map();
  const cursors = new Set();
  for (let page = 0; page < 150; page++) {
    let response;
    try {
      response = await graphRead(platform, id + '/comments', token, params, signal, asset);
    } catch (error) {
      if (!(error instanceof FieldError) || params.fields !== fbFields) throw error;
      // Keep the same cursor and use the v16 fields for all remaining pages.
      params.fields = 'id,message,from';
      response = await graphRead(platform, id + '/comments', token, params, signal, asset);
    }
    if (!Array.isArray(response.data)) throw new MetaError('Meta 未回傳可辨識的留言清單。');
    for (const item of response.data) {
      if (!item.id) continue;
      if (isFb) {
        if (item.from && typeof item.from === 'object') withFrom.add(item.id);
        // Check every observation before collapsing overlapping pages.
        const account = String(item.from?.id ?? '').trim();
        const name = typeof item.from?.name === 'string' ? item.from.name.trim() : '';
        if (account && name && account !== pageId) {
          if (!names.has(account)) names.set(account, name);
          else if (names.get(account) !== name) names.set(account, null);
        }
        addFacebookComment(commentsById, item, pageId);
      } else if (!commentsById.has(item.id)) {
        const name = item.from?.username ?? item.username ?? '';
        const account = name.toLowerCase() || item.from?.id || '';
        commentsById.set(item.id, {account:String(account), name, text:item.text ?? ''});
      }
    }
    if (!response.paging?.next) {
      const rows = [...commentsById.values()];
      if (!isFb) return {post, comments:rows};
      const participants = rows.filter(row => !row.byPage);
      const authorStats = {
        version, usedFallback:params.fields !== fbFields, pageLogin:Boolean(asset),
        imported:rows.length, excluded:rows.length - participants.length,
        participants:participants.length,
        withAuthor:participants.filter(row => withFrom.has(row.commentId)).length,
        withName:participants.filter(row => row.name).length,
        withId:participants.filter(row => row.account).length,
        withLink:participants.filter(row => row.commentLink).length
      };
      fillKnownNames(rows, names);
      authorStats.sameAccount = participants.filter(row => row.nameFromAccount).length;
      return {post, comments:rows, authorStats};
    }
    const cursor = response.paging.cursors?.after;
    if (!cursor || cursors.has(cursor)) throw new MetaError('留言分頁未完成，請重新匯入。');
    cursors.add(cursor);
    params.after = cursor;
  }
  throw new MetaError('這則貼文的留言超過本版一次可匯入的分頁上限，未匯入不完整名單。');
}

export function createWorker(html, client, getAuthorizedAsset) {
  return {
    async fetch(request) {
      const {pathname} = new URL(request.url);
      if (request.method === 'GET' && (pathname === '/' || pathname === '/app.js')) {
        const isApp = pathname === '/app.js';
        return new Response(isApp ? client : html, {headers: {
          ...headers,
          'Content-Type': isApp ? 'text/javascript; charset=utf-8' : 'text/html; charset=utf-8',
          'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'self'; base-uri 'none'"
        }});
      }
      if (request.method !== 'POST' || pathname !== '/api/meta') return json({error:'找不到此路徑。'}, 404);
      const payload = await request.json().catch(() => null);
      const {platform, action, id, url, assetId} = payload ?? {};
      const bearer = /^Bearer ([A-Za-z0-9._~-]{8,4096})$/.exec(request.headers.get('Authorization') || '')?.[1];
      const asset = !bearer && request.headers.get('X-Draw-Meta') === '1'
        ? getAuthorizedAsset?.(platform, assetId) : undefined;
      const token = bearer ?? asset?.token;
      if (!token) return json({error:'請先授權並選擇帳號，或貼上有效的 Meta 存取權杖。'}, 400);
      if (!Object.hasOwn(graph, platform) || !['posts','comments','url'].includes(action)) {
        return json({error:'無法辨識平台或匯入方式。'}, 400);
      }
      if (action === 'comments' && (typeof id !== 'string' || !idPattern.test(id))) {
        return json({error:'請輸入 Meta API 的貼文 ID。'}, 400);
      }
      if (action === 'url' && !parsePostUrl(url)) return json({error:'請輸入完整的 HTTPS 貼文網址。'}, 400);

      try {
        const signal = AbortSignal.timeout(105000);
        if (action === 'posts') return json({posts: await posts(platform, token, signal, asset)});
        if (action === 'url') return json(await commentsByUrl(platform, url, token, signal, asset));
        return json(await comments(platform, id, token, signal, undefined, asset));
      } catch (error) {
        const message = error instanceof MetaError ? error.message : 'Meta 連線失敗或逾時，請稍後重試。';
        return json({error:message}, 502);
      }
    }
  };
}
