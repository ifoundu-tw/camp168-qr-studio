// Graph API transport for 臉書已私. Tokens are headers, never URL parameters.
const origin = 'https://graph.facebook.com';
const version = 'v27.0';
const numeric = /^\d+$/;
const graphId = /^\d+(?:_\d+){0,2}$/;
const facebookHosts = new Set(['facebook.com','www.facebook.com','m.facebook.com','web.facebook.com']);
const keyPattern = /^[A-Za-z0-9_-]{1,160}$/;

export class PrivateGraphError extends Error {
  constructor(message, {outcome = 'failed', auth = false, limited = false, routing = false, code, subcode} = {}) {
    super(message);
    this.name = 'PrivateGraphError';
    this.outcome = outcome;
    this.auth = auth;
    this.limited = limited;
    this.routing = routing;
    if (Number.isInteger(code)) this.code = code;
    if (Number.isInteger(subcode)) this.subcode = subcode;
  }
}

function invalid(message) { throw new PrivateGraphError(message); }
function requireId(value, page = false) {
  if (typeof value !== 'string' || !(page ? numeric : graphId).test(value)) invalid('無法辨識粉專、貼文或留言 ID。');
  return value;
}
function parseUrl(value) {
  try {
    const url = new URL(value);
    return url.protocol === 'https:' && !url.port && !url.username && !url.password &&
      ![...url.searchParams.keys()].some(key => /^(?:access_token|appsecret_proof|code)$/i.test(key)) ? url : null;
  } catch { return null; }
}
function postKey(url) {
  if (!url || !facebookHosts.has(url.hostname)) return null;
  const parts = url.pathname.split('/').filter(Boolean);
  if (['permalink.php','story.php','photo.php','photo','watch'].includes(parts[0])) {
    const key = url.searchParams.get('story_fbid') ?? url.searchParams.get('fbid') ?? url.searchParams.get('v');
    return keyPattern.test(key ?? '') ? key : null;
  }
  if (parts[1] === 'posts' && parts.length === 4 && numeric.test(parts[3])) return parts[3];
  const [type, key] = parts.slice(-2);
  if (['posts','reel','videos','photos'].includes(type) && keyPattern.test(key ?? '')) return key;
  if (parts.includes('photos') && numeric.test(key ?? '')) return key;
  return null;
}
function canonicalPostId(value) {
  const url = parseUrl(value);
  if (!url || !facebookHosts.has(url.hostname)) return '';
  const parts = url.pathname.split('/').filter(Boolean);
  return parts[1] === 'posts' && [3,4].includes(parts.length) &&
    /^[A-Za-z0-9._-]+$/.test(parts[0]) && numeric.test(parts.at(-1)) ? parts.at(-1) : '';
}
function decodeAttribute(value) {
  return value.replace(/&(?:amp|quot|apos|lt|gt|#\d+|#x[0-9a-f]+);/gi, entity => {
    const named = {'&amp;':'&','&quot;':'"','&apos;':"'",'&lt;':'<','&gt;':'>'};
    if (named[entity.toLowerCase()]) return named[entity.toLowerCase()];
    const code = entity[2].toLowerCase() === 'x' ? parseInt(entity.slice(3,-1),16) : parseInt(entity.slice(2,-1),10);
    return code > 0 && code <= 0x10ffff ? String.fromCodePoint(code) : '';
  });
}
function metadataPostId(html) {
  // Read only actual head metadata, excluding script payloads and comments.
  const head = /<head\b[^>]*>([\s\S]*?)<\/head\s*>/i.exec(html)?.[1];
  if (!head) return '';
  const cleaned = head.replace(/<!--[\s\S]*?-->/g,'').replace(/<(script|style)\b[^>]*>[\s\S]*?<\/\1\s*>/gi,'');
  const candidates = [];
  for (const tag of cleaned.match(/<(?:meta|link)\b(?:[^"'<>]|"[^"]*"|'[^']*')*>/gi) ?? []) {
    const attributes = new Map();
    let duplicate = false;
    for (const match of tag.matchAll(/([^\s=<>/]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+))/g)) {
      const key = match[1].toLowerCase();
      if (attributes.has(key)) duplicate = true;
      attributes.set(key,decodeAttribute(match[2] ?? match[3] ?? match[4]));
    }
    if (duplicate) continue;
    let value;
    if (/^<meta\b/i.test(tag) && attributes.get('property')?.toLowerCase() === 'og:url') value = attributes.get('content');
    if (/^<link\b/i.test(tag) && attributes.get('rel')?.toLowerCase().split(/\s+/).includes('canonical')) value = attributes.get('href');
    if (value !== undefined) {
      if (value.length > 2048) return '';
      const id = canonicalPostId(value);
      if (!id) return '';
      candidates.push(id);
    }
  }
  return candidates.length && new Set(candidates).size === 1 ? candidates[0] : '';
}
function share(url) {
  return url && ((facebookHosts.has(url.hostname) && /^\/share\/(?:[prv]\/)?[A-Za-z0-9_-]+\/?$/.test(url.pathname)) ||
    (url.hostname === 'fb.watch' && /^\/[A-Za-z0-9_-]+\/?$/.test(url.pathname)));
}
function safePost(record) {
  const url = parseUrl(record.permalink_url);
  return {id:record.id, title:(record.message || '貼文 ' + record.id).replace(/\s+/g, ' ').slice(0, 150),
    url:url && facebookHosts.has(url.hostname) ? url.href : ''};
}

export function createPrivateGraph({fetchImpl = globalThis.fetch} = {}) {
  async function publicMetadataId(value, signal) {
    let url = parseUrl(value);
    if (!url || !facebookHosts.has(url.hostname)) return '';
    const deadline = AbortSignal.timeout(20000);
    const boundedSignal = signal ? AbortSignal.any([signal,deadline]) : deadline;
    const maxBytes = 2 * 1024 * 1024;
    for (let hop = 0; hop <= 4; hop++) {
      // Public HTML is never requested through the authenticated Graph transport.
      url.search = ''; url.hash = '';
      let response;
      try {
        response = await fetchImpl(url,{method:'GET',redirect:'manual',credentials:'omit',cache:'no-store',referrerPolicy:'no-referrer',
          headers:{Accept:'text/html'},signal:boundedSignal});
        if (response.status >= 300 && response.status < 400) {
          const location = response.headers.get('Location');
          await response.body?.cancel();
          if (!location || hop === 4) return '';
          const next = parseUrl(new URL(location,url).href);
          if (!next || !facebookHosts.has(next.hostname)) return '';
          url = next; continue;
        }
        if (!response.ok || !/^text\/html\b|^application\/xhtml\+xml\b/i.test(response.headers.get('Content-Type') ?? '')) {
          await response.body?.cancel(); return '';
        }
        const reader = response.body?.getReader();
        if (!reader) return '';
        const chunks = []; let size = 0;
        try {
          for (;;) {
            const {done,value:chunk} = await reader.read();
            if (done) break;
            // The body may be megabytes long. Retain only a bounded prefix ending at </head>.
            const piece = chunk.subarray(0,maxBytes-size);
            size += piece.byteLength; chunks.push(piece);
            if (boundedSignal.aborted) { await reader.cancel(); return ''; }
            const prefix = Buffer.concat(chunks,size).toString('utf8');
            const end = /<\/head\s*>/i.exec(prefix);
            if (end) {
              await reader.cancel();
              return metadataPostId(prefix.slice(0,end.index+end[0].length));
            }
            if (size >= maxBytes) { await reader.cancel(); return ''; }
          }
        } finally { reader.releaseLock(); }
        return ''; // An incomplete head never supplies a candidate ID.
      } catch { return ''; }
    }
    return '';
  }
  async function request(path, credential, {params = {}, body, signal} = {}) {
    if (typeof credential?.token !== 'string' || !/^[A-Za-z0-9._~-]{8,4096}$/.test(credential.token)) {
      throw new PrivateGraphError('請重新提供粉專權杖。', {auth:true});
    }
    const url = new URL('/' + version + '/' + path, origin);
    for (const [key, value] of Object.entries(params)) url.searchParams.set(key, String(value));
    if (credential.proof) {
      if (!/^[a-f0-9]{64}$/i.test(credential.proof)) invalid('粉專授權資料無效，請重新授權。');
      url.searchParams.set('appsecret_proof', credential.proof);
    }
    let response, data;
    try {
      response = await fetchImpl(url, {method:body === undefined ? 'GET' : 'POST',
        headers:{Authorization:'Bearer ' + credential.token, ...(body === undefined ? {} : {'Content-Type':'application/json'})},
        ...(body === undefined ? {} : {body:JSON.stringify(body)}), redirect:'error',
        signal:signal ?? AbortSignal.timeout(45000)});
      data = await response.json();
    } catch {
      throw new PrivateGraphError('Meta 連線失敗或逾時；送出結果可能尚未確認。', {outcome:'uncertain'});
    }
    if (!response.ok || data?.error) {
      const error = data?.error ?? {};
      const code = error.code, subcode = error.error_subcode;
      const routing = (code === 10 && subcode === 2018300) || (code === 100 && subcode === 2534037);
      const auth = !routing && (response.status === 401 || [102,190,10,200,294].includes(code));
      const limited = response.status === 429 || [4,17,32,613,80001].includes(code);
      const suffix = Number.isInteger(code) ? '（Meta ' + code + (Number.isInteger(subcode) ? '/' + subcode : '') + '）' : '';
      const message = routing ? '此對話目前由其他應用程式接管，請先完成對話交接後再重試。' :
        (auth ? '粉專權杖或權限不足，請重新授權後啟動。' : limited ? 'Meta 已限制傳送頻率，請稍後重新啟動。' : 'Meta 未完成這項操作。') + suffix;
      const result = new PrivateGraphError(message,
        {outcome:!routing && (response.status >= 500 || error.is_transient) ? 'uncertain' : 'failed', auth, limited, routing, code, subcode});
      // Retain only the fact of a field rejection, never Meta's potentially sensitive message.
      result.fieldRejected = [100,10,200,2500].includes(code) && !error.is_transient &&
        /\bfields?\b|\bfrom\b|\bpermalink_url\b/.test(error.message ?? '');
      throw result;
    }
    return data;
  }

  async function resolveInput(input, signal) {
    if (typeof input !== 'string' || input.length > 2048) invalid('請輸入 Facebook 貼文 ID 或完整網址。');
    if (/^\d+(?:_\d+)?$/.test(input)) return {key:input, direct:true};
    let url = parseUrl(input);
    for (let hop = 0; url && hop <= 4; hop++) {
      const key = postKey(url);
      if (key) return {key, direct:false,url:url.href};
      if (!share(url) || hop === 4) break;
      url.search = ''; url.hash = '';
      let location;
      try {
        const response = await fetchImpl(url, {redirect:'manual', signal:signal ?? AbortSignal.timeout(15000)});
        location = response.status >= 300 && response.status < 400 ? response.headers.get('Location') : null;
        await response.body?.cancel();
      } catch { break; }
      if (!location) break;
      url = parseUrl(new URL(location, url).href);
    }
    invalid('無法辨識貼文網址，請改用完整貼文網址或 Meta 貼文 ID。');
  }

  async function resolvePost({pageId, input, credential, signal}) {
    requireId(pageId, true);
    const resolved = await resolveInput(typeof input === 'string' ? input.trim() : input, signal);
    let {key} = resolved;
    const {direct} = resolved;
    if (!direct && /^pfbid[A-Za-z0-9]+$/.test(key)) key = await publicMetadataId(resolved.url,signal) || key;
    if (key.includes('_') && key.split('_')[0] !== pageId) invalid('這則貼文不屬於所選粉專。');
    // Even canonical IDs are read back before any write; bare IDs without an owner are never trusted.
    if (/^\d+(?:_\d+)?$/.test(key)) {
      const candidate = key.includes('_') ? key : pageId + '_' + key;
      let record;
      try { record = await request(candidate, credential, {params:{fields:'id,from{id},message,permalink_url'}, signal}); }
      catch (error) {
        if (error.auth && !error.fieldRejected) throw error;
        if (error.outcome === 'uncertain') throw error;
      }
      if (record?.from?.id && record.from.id !== pageId) invalid('這則貼文不屬於所選粉專。');
      if (record && graphId.test(record.id ?? '') &&
          (record.from?.id === pageId || (record.id === candidate && record.id.startsWith(pageId + '_')))) {
        return safePost(record);
      }
    }
    const cursors = new Set();
    const params = {fields:'id,message,permalink_url', limit:'100'};
    for (let page = 0; page < 40; page++) {
      const response = await request(pageId + '/published_posts', credential, {params, signal});
      if (!Array.isArray(response.data)) invalid('Meta 貼文清單不完整，未啟動任務。');
      for (const record of response.data) {
        if (!/^\d+_\d+$/.test(record.id ?? '') || !record.id.startsWith(pageId + '_')) continue;
        if (record.id === key || record.id.split('_')[1] === key || (!direct && postKey(parseUrl(record.permalink_url)) === key)) return safePost(record);
      }
      if (!response.paging?.next) invalid('所選粉專中找不到這則已發布貼文。');
      const after = response.paging.cursors?.after;
      if (typeof after !== 'string' || !after || cursors.has(after) || after.length > 2048) invalid('貼文分頁未完成，未啟動任務。');
      cursors.add(after); params.after = after;
    }
    invalid('已達貼文搜尋上限，請改用 Meta 貼文 ID。');
  }

  async function listComments({pageId, postId, credential, signal}) {
    requireId(pageId, true); requireId(postId);
    const params = {fields:'id,message,from{id,name},created_time,permalink_url,can_reply_privately,can_comment', filter:'toplevel', limit:'100'};
    const cursors = new Set(), rows = new Map();
    for (let page = 0; page < 150; page++) {
      let response;
      try { response = await request(postId + '/comments', credential, {params, signal}); }
      catch (error) {
        if (!error.fieldRejected || params.fields === 'id,message,created_time') throw error;
        params.fields = params.fields.includes('can_reply_privately') ? 'id,message,from{id,name},created_time,permalink_url' : 'id,message,created_time';
        try { response = await request(postId + '/comments', credential, {params, signal}); }
        catch (second) {
          if (!second.fieldRejected || params.fields === 'id,message,created_time') throw second;
          params.fields = 'id,message,created_time';
          response = await request(postId + '/comments', credential, {params, signal});
        }
      }
      if (!Array.isArray(response.data)) invalid('留言分頁未完成，未處理不完整名單。');
      for (const item of response.data) {
        if (!graphId.test(item.id ?? '')) invalid('Meta 留言 ID 無效，未處理不完整名單。');
        const authorId = typeof item.from?.id === 'string' ? item.from.id : '';
        const link = parseUrl(item.permalink_url);
        const row = {id:item.id, text:typeof item.message === 'string' ? item.message.slice(0, 4000) : '',
          name:typeof item.from?.name === 'string' ? item.from.name.slice(0, 200) : '', authorId,
          createdTime:typeof item.created_time === 'string' ? item.created_time : '', byPage:authorId === pageId,
          ...(typeof item.can_reply_privately === 'boolean' ? {canReplyPrivately:item.can_reply_privately} : {}),
          ...(typeof item.can_comment === 'boolean' ? {canComment:item.can_comment} : {}),
          permalink:link && facebookHosts.has(link.hostname) ? link.href : ''};
        const previous = rows.get(row.id);
        if (previous && ((previous.authorId && row.authorId && previous.authorId !== row.authorId) || previous.text !== row.text)) {
          invalid('留言在分頁期間變更，請重新檢查；未處理不完整名單。');
        }
        if (!previous) rows.set(row.id, row);
        if (rows.size > 5000) invalid('留言超過每個任務 5,000 筆上限，未處理不完整名單。');
      }
      if (!response.paging?.next) return [...rows.values()];
      const after = response.paging.cursors?.after;
      if (typeof after !== 'string' || !after || cursors.has(after) || after.length > 2048) invalid('留言分頁未完成，未處理不完整名單。');
      cursors.add(after); params.after = after;
    }
    invalid('留言分頁超過上限，未處理不完整名單。');
  }

  async function uploadImage({pageId, image, credential, signal}) {
    requireId(pageId, true);
    if (typeof image?.dataUrl !== 'string' || !/^data:image\/(?:png|jpeg|gif|webp);base64,[A-Za-z0-9+/]+={0,2}$/.test(image.dataUrl)) invalid('請選擇有效的 PNG、JPEG、GIF 或 WebP 圖片。');
    const [, mime, content] = /^data:(image\/[^;]+);base64,(.*)$/.exec(image.dataUrl);
    const bytes = Buffer.from(content, 'base64');
    if (bytes.length > 2 * 1024 * 1024 || !bytes.length) invalid('圖片須小於 2 MiB。');
    // The upload endpoint takes multipart source; the resulting reusable ID is sent in ONE reply.
    const url = new URL('/' + version + '/' + pageId + '/message_attachments', origin);
    if (credential?.proof) url.searchParams.set('appsecret_proof', credential.proof);
    if (!/^[A-Za-z0-9._~-]{8,4096}$/.test(credential?.token ?? '')) throw new PrivateGraphError('請重新提供粉專權杖。', {auth:true});
    if (credential.proof && !/^[a-f0-9]{64}$/i.test(credential.proof)) invalid('粉專授權資料無效。');
    const form = new FormData();
    form.set('message', JSON.stringify({attachment:{type:'image', payload:{is_reusable:true}}}));
    form.set('filedata', new Blob([bytes], {type:mime}), 'private-image.' + (mime === 'image/jpeg' ? 'jpg' : mime.split('/')[1]));
    let response, data;
    try {
      response = await fetchImpl(url, {method:'POST', headers:{Authorization:'Bearer ' + credential.token}, body:form,
        redirect:'error', signal:signal ?? AbortSignal.timeout(60000)});
      data = await response.json();
    } catch { throw new PrivateGraphError('圖片上傳結果尚未確認，請稍後重新啟動。', {outcome:'uncertain'}); }
    if (!response.ok || data?.error) {
      const code = data?.error?.code;
      throw new PrivateGraphError('Meta 無法上傳圖片。' + (Number.isInteger(code) ? '（Meta ' + code + '）' : ''),
        {outcome:response.status >= 500 ? 'uncertain' : 'failed', auth:[10,190,200].includes(code), code});
    }
    if (!graphId.test(data?.attachment_id ?? '')) throw new PrivateGraphError('Meta 未確認圖片附件 ID。', {outcome:'uncertain'});
    return {attachmentId:data.attachment_id};
  }

  return {resolvePost, listComments, uploadImage,
    async sendPrivate({pageId, commentId, text, attachmentId, credential, signal}) {
      requireId(pageId, true); requireId(commentId);
      if (attachmentId) requireId(attachmentId);
      if (!attachmentId && (typeof text !== 'string' || !text.trim() || text.length > 2000)) invalid('私訊文字須為 1 到 2,000 字。');
      const message = attachmentId ? {attachment:{type:'image', payload:{attachment_id:attachmentId}}} : {text};
      const result = await request(pageId + '/messages', credential,
        {body:{recipient:{comment_id:commentId}, message}, signal});
      if (typeof result?.message_id !== 'string' || !result.message_id) throw new PrivateGraphError('Meta 未確認私訊 ID，請人工確認結果。', {outcome:'uncertain'});
      return {id:result.message_id};
    },
    async sendPublic({commentId, text, credential, signal}) {
      requireId(commentId);
      if (typeof text !== 'string' || !text.trim() || text.length > 1000) invalid('公開回覆須為 1 到 1,000 字。');
      const result = await request(commentId + '/comments', credential, {body:{message:text}, signal});
      if (!graphId.test(result?.id ?? '')) throw new PrivateGraphError('Meta 未確認公開回覆 ID，請人工確認結果。', {outcome:'uncertain'});
      return {id:result.id};
    }
  };
}
