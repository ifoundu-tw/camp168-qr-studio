import {createServer} from 'node:http';
import {once} from 'node:events';

const host = '127.0.0.1';
const port = 18789;
const origin = 'chrome-extension://kmlgmoalmegfgfnloenibbofeihofmgj';
const schema = 'camp168-facebook-v1';
const lifetime = 150_000;
const extensionFreshness = 70_000;
const maxBytes = 8 * 1024 * 1024;

// Keep only the expected wire format in memory. The draw UI separately
// checks the post, profile URLs, comment IDs and completeness before import.
function validRoster(value) {
  return value?.schema === schema && Object.keys(value).length === 5 &&
    typeof value.postUrl === 'string' && typeof value.pageName === 'string' &&
    (value.expected === null || (Number.isInteger(value.expected) && value.expected > 0 && value.expected <= 20000)) &&
    Array.isArray(value.comments) && value.comments.length > 0 && value.comments.length <= 20000 &&
    value.comments.every(row => typeof row?.id === 'string' && /^\d{1,30}$/.test(row.id) &&
      typeof row.name === 'string' && typeof row.text === 'string' &&
      typeof row.byPage === 'boolean' && typeof row.profileUrl === 'string' && typeof row.commentUrl === 'string' &&
      (Object.hasOwn(row,'tagCount')
        ? Object.keys(row).length === 7 && Number.isInteger(row.tagCount) && row.tagCount >= 0 && row.tagCount <= 20000
        : Object.keys(row).length === 6));
}

function receive(req, res, session) {
  const headers = req.headers;
  const status = req.url === '/status';
  const reply = (code, body = {ok:false}) => {
    res.writeHead(code, {
      'Cache-Control':'no-store', 'Connection':'close',
      'Content-Type':'application/json; charset=utf-8', 'X-Content-Type-Options':'nosniff'
    });
    res.end(code === 204 ? undefined : JSON.stringify(body));
  };
  if (req.headersDistinct.host?.length !== 1 || headers.host !== host + ':' + port ||
      req.headersDistinct.origin?.length !== 1 || headers.origin !== origin ||
      (!status && req.url !== '/roster') || session.state !== 'waiting') return reply(403);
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
  if (req.method !== 'POST' || (status && headers['x-camp168'] !== 'check')) return reply(403);
  res.setHeader('Access-Control-Allow-Origin', origin);
  if (req.headersDistinct['content-type']?.length !== 1 || headers['content-encoding'] ||
      !/^application\/json(?:\s*;\s*charset=utf-8)?$/i.test(headers['content-type'])) return reply(415);
  const limit = status ? 2 : maxBytes;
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
    if (session.state !== 'waiting') return reply(409);
    let roster;
    try {
      const body = new TextDecoder('utf-8', {fatal:true}).decode(Buffer.concat(chunks));
      if (status) {
        if (body !== '' && body !== '{}') return reply(400);
        session.extensionUntil = Date.now() + extensionFreshness;
        return reply(200,{service:schema,state:'waiting'});
      }
      roster = JSON.parse(body);
      if (!validRoster(roster)) return reply(400);
    } catch { return reply(400); }
    session.state = 'ready';
    session.payload = roster;
    session.server.close();
    reply(200, {ok:true});
  });
}

// Only open on an explicit desktop request. No HTTP endpoint can retrieve
// the roster. The private desktop bridge consumes it once or it expires.
export function createReceiver() {
  let current;
  let expired = false;
  function close() {
    expired = false;
    if (current) {
      current.state = 'idle';
      current.payload = undefined;
      clearTimeout(current.timer);
      if (current.server.listening) current.server.close();
      current.server.closeAllConnections();
      current = undefined;
    }
    return {state:'idle'};
  }
  async function start() {
    if (current?.state === 'waiting') return {state:'waiting'};
    if (current) throw new Error('已有接收作業，請先完成或取消。');
    expired = false;
    const session = current = {state:'starting'};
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
    server.on('error', expire);
    session.timer = setTimeout(expire, lifetime);
    session.state = 'waiting';
    return {state:'waiting'};
  }
  function poll() {
    if (current?.state === 'waiting' && current.extensionUntil > Date.now())
      return {state:'waiting',extensionReady:true};
    if (current?.state !== 'ready') return {state:current ? 'waiting' : expired ? 'expired' : 'idle'};
    const payload = current.payload;
    close();
    return {state:'ready',payload};
  }
  return {start,poll,close};
}
