import {createServer} from 'node:http';
import {once} from 'node:events';
import {randomBytes} from 'node:crypto';

const host = '127.0.0.1';
const port = 18789;
const origin = 'chrome-extension://kmlgmoalmegfgfnloenibbofeihofmgj';
const schema = 'camp168-facebook-v1';
const instagramSchema = 'camp168-instagram-v1';
const instagramUser = /^(?!\.{1,2}$)[a-zA-Z0-9._]{1,30}$/;
const lifetime = 150_000;
const extensionFreshness = 70_000;
const maxBytes = 8 * 1024 * 1024;
const avatarLifetime = 30_000;
const avatarBatch = 12;
const maxAvatar = 32768;
const jpegPrefix = 'data:image/jpeg;base64,';
const jpegEnd = Buffer.from([0xff,0xd9]);

// Keep only the expected wire format in memory. The draw UI separately
// checks the post, profile URLs, comment IDs and completeness before import.
function validPartialCollection(value,total) {
  return value && Object.keys(value).length===5 && value.partial===true &&
    ['stalled','timeout'].includes(value.reason) &&
    Number.isInteger(value.rawTotal) && value.rawTotal>0 && value.rawTotal<=20000 &&
    Number.isInteger(value.verifiedReplies) && value.verifiedReplies>=0 &&
    Number.isInteger(value.missing) && value.missing>0 &&
    value.rawTotal===total+value.verifiedReplies+value.missing;
}

function validRoster(value,platform) {
  const instagram=platform==='ig';
  const valid=value?.schema === (instagram ? instagramSchema : schema) &&
    Object.keys(value).length === (instagram ? 6 : Object.hasOwn(value,'collection') ? 6 : 5) &&
    (!Object.hasOwn(value,'collection') || (!instagram && value.expected===value.comments?.length && validPartialCollection(value.collection,value.comments.length))) &&
    typeof value.postUrl === 'string' && typeof value.pageName === 'string' &&
    (value.expected === null || (Number.isInteger(value.expected) && value.expected > 0 && value.expected <= 20000)) &&
    Array.isArray(value.comments) && value.comments.length > 0 && value.comments.length <= 20000 &&
    value.comments.every(row => typeof row?.id === 'string' && /^\d{1,30}$/.test(row.id) &&
      typeof row.name === 'string' && typeof row.text === 'string' &&
      typeof row.byPage === 'boolean' && typeof row.profileUrl === 'string' && typeof row.commentUrl === 'string' &&
      (Object.hasOwn(row,'tagCount')
        ? Object.keys(row).length === 7 && Number.isInteger(row.tagCount) && row.tagCount >= 0 && row.tagCount <= 20000
        : Object.keys(row).length === 6));
  if (!valid || !instagram) return valid;
  if (value.completion!=='exhausted' ||
      !/^https:\/\/www\.instagram\.com\/(?:p|reel)\/[A-Za-z0-9_-]{1,64}\/$/.test(value.postUrl) ||
      !instagramUser.test(value.pageName) || value.expected!==value.comments.length) return false;
  const ids=new Set();
  for (const row of value.comments) {
    if (ids.has(row.id) || !instagramUser.test(row.name) || row.text.length>65536 ||
        !Object.hasOwn(row,'tagCount') || (row.name.toLowerCase()===value.pageName.toLowerCase() && !row.byPage) ||
        row.profileUrl!=='https://www.instagram.com/'+row.name.toLowerCase()+'/' ||
        row.commentUrl!==value.postUrl+'c/'+row.id+'/') return false;
    ids.add(row.id);
  }
  return true;
}

function validAvatar(data) {
  if (typeof data !== 'string' || data.length > maxAvatar || !data.startsWith(jpegPrefix)) return false;
  const source = data.slice(jpegPrefix.length);
  const bytes = Buffer.from(source,'base64');
  if (bytes.toString('base64') !== source || bytes.length < 24 || bytes.readUInt16BE(0) !== 0xffd8 ||
      bytes.readUInt16BE(bytes.length-2) !== 0xffd9) return false;
  // Require a 128x128 frame before the first scan. Read segment lengths
  // rather than looking for a byte pattern that can also occur in metadata.
  let frame = false;
  for (let pos=2; pos<bytes.length-2;) {
    if (bytes[pos++] !== 0xff) return false;
    while (bytes[pos] === 0xff) pos++;
    const marker = bytes[pos++];
    if (pos+2 > bytes.length-2 || marker === 0xd9) return false;
    const size = bytes.readUInt16BE(pos);
    if (size < 2 || pos+size > bytes.length-2) return false;
    if (marker === 0xc0 || marker === 0xc1 || marker === 0xc2) {
      if (frame || size < 11 || bytes[pos+2] !== 8 ||
          bytes.readUInt16BE(pos+3) !== 128 || bytes.readUInt16BE(pos+5) !== 128) return false;
      frame = true;
    }
    if (marker === 0xda) return frame && size >= 8 && pos+size < bytes.length-2 &&
      bytes.indexOf(jpegEnd,pos+size) === bytes.length-2;
    pos += size;
  }
  return false;
}

function avatarProfiles(roster) {
  const profiles = new Map();
  // IG identity and the per-comment permalink have already been checked.
  if (roster.schema===instagramSchema) {
    for (const row of roster.comments) if (!row.byPage) profiles.set(row.id,row.name.toLowerCase());
    return profiles;
  }
  const owner = /^https:\/\/www\.facebook\.com\/([a-z0-9][a-z0-9._-]{0,99})\/posts\/(?:\d{1,30}|pfbid[a-z0-9_-]{1,170})$/i.exec(roster.postUrl)?.[1].toLowerCase();
  if (!owner || roster.expected !== roster.comments.length) return profiles;
  for (const row of roster.comments) {
    const match = /^https:\/\/www\.facebook\.com\/(?:profile\.php\?id=(\d{1,30})|([a-z0-9][a-z0-9._-]{0,99})\/?)$/i.exec(row.profileUrl);
    const key = (match?.[1] || match?.[2] || '').toLowerCase();
    // Leave duplicate IDs ineligible even if one copy would be eligible.
    const valid = !profiles.has(row.id) && !row.byPage && key && key !== owner &&
      row.commentUrl === roster.postUrl + '?comment_id=' + row.id;
    profiles.set(row.id,valid ? key : null);
  }
  return profiles;
}

function finishAvatars(session) {
  const avatars = session.avatars;
  if (!avatars || avatars.done) return;
  avatars.done = true;
  if (session.transfer) session.transfer.complete = true;
  clearTimeout(avatars.timer);
  avatars.profiles.clear();
  avatars.seen.clear();
  // Only stop the network listener. A pending roster and accepted batches
  // must still be delivered even if the first desktop poll was delayed.
  if (session.server.listening) session.server.close();
}

function acceptAvatars(value,session,reply) {
  const avatars = session.avatars;
  if (!value || value.session !== avatars.token) return reply(403);
  const hasStats = Object.hasOwn(value,'stats');
  if (Object.keys(value).length !== (hasStats ? 4 : 3) || typeof value.done !== 'boolean' ||
      !Array.isArray(value.items) || value.items.length > avatarBatch) return reply(400);
  if (hasStats && (!value.done || value.items.length || !validAvatarStats(value.stats))) return reply(400);
  const profiles = new Set();
  let total = avatars.bytes;
  for (const item of value.items) {
    const profile = avatars.profiles.get(item?.id);
    if (!profile || avatars.seen.has(profile) || profiles.has(profile) ||
        Object.keys(item).length !== 2 || !validAvatar(item.data)) return reply(400);
    total += item.data.length;
    if (total > maxBytes) return reply(413);
    profiles.add(profile);
  }
  // Commit the whole batch only after checking every item. Keep the total
  // across polls, so draining the queue cannot bypass the session budget.
  avatars.bytes = total;
  session.transfer.received += value.items.length;
  if (hasStats) session.transfer.stats = {...value.stats};
  for (const profile of profiles) avatars.seen.add(profile);
  if (value.items.length) avatars.batches.push(value.items);
  if (value.done) finishAvatars(session);
  reply(200,{ok:true});
}

function validAvatarStats(stats) {
  return stats && Object.keys(stats).length === 4 &&
    ['submitted','loaded','failed','sent'].every(key =>
      Number.isInteger(stats[key]) && stats[key] >= 0 && stats[key] <= 20000) &&
    stats.sent <= stats.loaded && stats.loaded <= stats.submitted &&
    stats.loaded + stats.failed === stats.submitted;
}

function receive(req, res, session) {
  const headers = req.headers;
  const status = req.url === '/status';
  const withAvatars = req.url === '/roster?avatars=1';
  const batch = req.url === '/avatars';
  const accepting = () => batch
    ? session.avatars && !session.avatars.done && (session.state === 'ready' || session.state === 'avatars')
    : session.state === 'waiting' && (status || withAvatars || req.url === '/roster');
  const reply = (code, body = {ok:false}) => {
    res.writeHead(code, {
      'Cache-Control':'no-store', 'Connection':'close',
      'Content-Type':'application/json; charset=utf-8', 'X-Content-Type-Options':'nosniff'
    });
    res.end(code === 204 ? undefined : JSON.stringify(body));
  };
  if (req.headersDistinct.host?.length !== 1 || headers.host !== host + ':' + port ||
      req.headersDistinct.origin?.length !== 1 || headers.origin !== origin ||
      !accepting()) return reply(403);
  if (req.method === 'OPTIONS') {
    const allowed = status ? ['content-type','x-camp168'] : ['content-type'];
    const requested = headers['access-control-request-headers'] || '';
    if (headers['access-control-request-method'] !== 'POST' ||
        (requested && requested.split(',').some(h => !allowed.includes(h.trim().toLowerCase())))) return reply(403);
    res.setHeader('Access-Control-Allow-Origin', origin);
    res.setHeader('Access-Control-Allow-Methods', 'POST');
    res.setHeader('Access-Control-Allow-Headers', allowed.join(', '));
    return reply(204);
  }
  const probe = status && /^check(?:\/(\d{4}\.\d{1,2}\.\d{1,2}\.\d{1,5}))?$/.exec(headers['x-camp168']);
  if (req.method !== 'POST' || (status && !probe)) return reply(403);
  res.setHeader('Access-Control-Allow-Origin', origin);
  if (req.headersDistinct['content-type']?.length !== 1 || headers['content-encoding'] ||
      !/^application\/json(?:\s*;\s*charset=utf-8)?$/i.test(headers['content-type'])) return reply(415);
  const limit = status ? 2 : batch ? avatarBatch*(maxAvatar+128)+256 : maxBytes;
  if (Number(headers['content-length']) > limit) return reply(413);
  const chunks = [];
  let size = 0;
  req.on('error', () => res.destroy());
  req.on('data', chunk => {
    if (res.writableEnded) return;
    size += chunk.length;
    if (size > limit) return reply(413);
    chunks.push(chunk);
  });
  req.on('end', () => {
    if (res.writableEnded || res.destroyed) return;
    if (!accepting()) return reply(409);
    let roster;
    try {
      const body = new TextDecoder('utf-8', {fatal:true}).decode(Buffer.concat(chunks));
      if (status) {
        if (body !== '' && body !== '{}') return reply(400);
        session.extensionVersion = probe[1] || 'legacy';
        session.extensionUntil = Date.now() + extensionFreshness;
        return reply(200,{service:schema,state:'waiting',...(session.platform==='ig'?{platform:'ig'}:{})});
      }
      roster = JSON.parse(body);
      if (batch) return acceptAvatars(roster,session,reply);
      if (!validRoster(roster,session.platform)) return reply(400);
    } catch { return reply(400); }
    session.state = 'ready';
    session.payload = roster;
    session.transfer = {
      ...(session.platform==='ig' ? {platform:'ig'} : {}),
      startedAt:new Date().toISOString(),comments:roster.comments.length,
      participants:roster.comments.filter(row=>!row.byPage).length,
      avatarsRequested:withAvatars,received:0,complete:!withAvatars
    };
    if (withAvatars) {
      const token = randomBytes(16).toString('hex');
      session.avatars = {token,profiles:avatarProfiles(roster),seen:new Set(),batches:[],bytes:0,done:false,
        timer:setTimeout(()=>finishAvatars(session),avatarLifetime)};
      // A roster arriving near the original deadline gets a full transfer
      // window. Uncollected data still has a finite in-memory lifetime.
      session.armExpiry();
      return reply(200,{ok:true,avatarSession:token});
    }
    session.server.close();
    reply(200, {ok:true});
  });
}

// Only open on an explicit desktop request. No HTTP endpoint can retrieve
// the roster. The private desktop bridge consumes it once or it expires.
export function createReceiver() {
  let current;
  let lastTransfer;
  let expired = false;
  function close() {
    expired = false;
    if (current) {
      if (current.transfer) lastTransfer = current.transfer;
      current.state = 'idle';
      current.payload = undefined;
      clearTimeout(current.timer);
      if (current.avatars) {
        clearTimeout(current.avatars.timer);
        current.avatars = undefined;
      }
      if (current.server.listening) current.server.close();
      current.server.closeAllConnections();
      current = undefined;
    }
    return {state:'idle'};
  }
  async function start(platform='fb') {
    if (platform!=='fb' && platform!=='ig') throw new Error('不支援的接收平台。');
    if (current?.state === 'waiting' && current.platform===platform) return {state:'waiting'};
    if (current) throw new Error('已有接收作業，請先完成或取消。');
    expired = false;
    const session = current = {state:'starting',platform};
    const server = session.server = createServer({
      headersTimeout:5_000, requestTimeout:12_000, connectionsCheckingInterval:1_000, maxHeaderSize:8192
    }, (req,res) => receive(req,res,session));
    server.maxConnections = 4;
    server.setTimeout(10_000);
    try {
      server.listen({host,port,exclusive:true});
      await once(server, 'listening');
    } catch {
      if (session === current) close();
      throw new Error('無法開啟本機接收服務，請確認沒有其他視窗正在接收。');
    }
    if (current !== session) {
      server.close();
      throw new Error('已取消接收。');
    }
    const expire = () => {
      if (session === current) {
        close();
        expired = true;
      }
    };
    server.on('error', () => session.avatars ? finishAvatars(session) : expire());
    session.armExpiry = () => {
      clearTimeout(session.timer);
      session.timer = setTimeout(expire,lifetime);
    };
    session.armExpiry();
    session.state = 'waiting';
    return {state:'waiting'};
  }
  function poll() {
    if (current?.avatars) {
      const {token:avatarSession,batches,done} = current.avatars;
      if (current.state === 'ready') {
        const payload = current.payload;
        current.payload = undefined;
        current.state = 'avatars';
        return {state:'ready',payload,avatarSession};
      }
      const items = batches.shift() || [];
      const finished = done && !batches.length;
      if (finished) close();
      return {state:'avatars',avatarSession,items,done:finished};
    }
    if (current?.state === 'waiting' && current.extensionUntil > Date.now())
      return {state:'waiting',extensionReady:true,extensionVersion:current.extensionVersion};
    if (current?.state !== 'ready') return {state:current ? 'waiting' : expired ? 'expired' : 'idle'};
    const payload = current.payload;
    close();
    return {state:'ready',payload};
  }
  function diagnostics() {
    const value = current?.transfer || lastTransfer;
    return value ? {...value,...(value.stats ? {stats:{...value.stats}} : {})} : null;
  }
  return {start,poll,close,diagnostics};
}
