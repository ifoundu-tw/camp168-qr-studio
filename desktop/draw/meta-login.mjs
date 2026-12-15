import {randomBytes, createHmac} from 'node:crypto';
import {createServer} from 'node:http';
import {execFile} from 'node:child_process';
import {access as configAccess, mkdir as configMkdir, readFile as configRead, writeFile as configWrite, rename as configRename, unlink as configUnlink} from 'node:fs/promises';
import {join as configJoin} from 'node:path';
import {createPrivateCredentialStore, validPrivateCredential} from './private-store.mjs';

const metaRedirect = 'http://localhost:8788/meta/callback';
const metaVersion = 'v27.0';
const metaGraph = 'https://graph.facebook.com/' + metaVersion + '/';
const idOnly = /^\d{4,32}$/;
const pageFields = 'id,name,access_token';
const linkedIg = ',instagram_business_account{id,username}';
const pagePermissions = new Map([
  ['pages_show_list', '粉專清單'],
  ['pages_read_engagement', '粉專貼文'],
  ['pages_read_user_content', '粉專留言']
]);

function validSettings(input) {
  const {appId, configId, secret} = input ?? {};
  if (typeof appId !== 'string' || !idOnly.test(appId) ||
      typeof configId !== 'string' || !idOnly.test(configId) ||
      typeof secret !== 'string' || !/^[A-Za-z0-9_-]{16,160}$/.test(secret)) {
    throw new Error('請填入有效的 App ID、Config ID 與 App Secret。');
  }
  return {appId, configId, secret};
}

function protectSettings(data, protect) {
  const operation = protect ? 'Protect' : 'Unprotect';
  const commands = [
    "$ErrorActionPreference = 'Stop'",
    "Add-Type -AssemblyName System.Security",
    "$inputBytes = [Convert]::FromBase64String([Console]::ReadLine())",
    "$outputBytes = [Security.Cryptography.ProtectedData]::" + operation +
      "($inputBytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)",
    "[Console]::WriteLine([Convert]::ToBase64String($outputBytes))"
  ].join('\n');
  const executable = configJoin(process.env.SystemRoot || 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe');
  return new Promise((resolve, reject) => {
    const child = execFile(executable, ['-NoProfile','-NonInteractive','-EncodedCommand',
      Buffer.from(commands, 'utf16le').toString('base64')], {windowsHide:true, timeout:10000, maxBuffer:16384},
    (error, stdout) => {
      const output = stdout?.trim();
      if (error || !output || !/^[A-Za-z0-9+/=]+$/.test(output)) {
        reject(new Error('Windows 無法加密或讀取這台電腦的授權設定。'));
        return;
      }
      resolve(Buffer.from(output, 'base64'));
    });
    child.stdin.on('error', () => {});
    child.stdin.end(data.toString('base64') + '\n');
  });
}

export function createSettingsStore(directory = process.env.LOCALAPPDATA &&
    configJoin(process.env.LOCALAPPDATA, 'SocialDraw')) {
  const file = directory && configJoin(directory, 'meta-login.dpapi');
  return {
    directory,
    async exists() {
      if (!file) return false;
      return configAccess(file).then(() => true, () => false);
    },
    async load() {
      if (!file) return null;
      let ciphertext;
      try { ciphertext = await configRead(file); }
      catch (error) { if (error.code === 'ENOENT') return null; throw error; }
      const plaintext = await protectSettings(ciphertext, false);
      try { return validSettings(JSON.parse(plaintext.toString('utf8'))); }
      finally { plaintext.fill(0); }
    },
    async save(settings) {
      if (!file) throw new Error('找不到 Windows 的本機設定資料夾。');
      const plaintext = Buffer.from(JSON.stringify(settings), 'utf8');
      let ciphertext;
      try { ciphertext = await protectSettings(plaintext, true); }
      finally { plaintext.fill(0); }
      await configMkdir(directory, {recursive:true});
      const stage = file + '.' + randomBytes(8).toString('hex');
      try {
        await configWrite(stage, ciphertext, {flag:'wx'});
        await configRename(stage, file);
      } finally {
        await configUnlink(stage).catch(() => {});
      }
    },
    async clear() {
      if (!file) return;
      try { await configUnlink(file); }
      catch (error) { if (error.code !== 'ENOENT') throw error; }
    }
  };
}

function appProof(token, secret) {
  return createHmac('sha256', secret).update(token).digest('hex');
}

async function readMeta(path, params, token) {
  const url = new URL(path, metaGraph);
  for (const [key, value] of Object.entries(params)) url.searchParams.set(key, value);
  const response = await fetch(url, {
    headers: token ? {Authorization:'Bearer ' + token} : undefined,
    redirect:'error',
    signal:AbortSignal.timeout(18000)
  });
  const data = await response.json();
  if (!response.ok || data.error) {
    const code = data.error?.code;
    throw new Error('Meta 未完成授權或讀取' + (Number.isInteger(code) ? '（代碼 ' + code + '）' : '') + '。請確認應用程式設定及資產權限。');
  }
  return data;
}

function addPage(found, row, secret) {
  if (!idOnly.test(row?.id) || typeof row.access_token !== 'string' || !row.access_token) return;
  const proof = appProof(row.access_token, secret);
  found.set('fb:' + row.id, {platform:'fb', id:row.id, name:row.name || '粉專 ' + row.id, token:row.access_token, proof});
  const ig = row.instagram_business_account;
  if (ig && idOnly.test(ig.id)) {
    found.set('ig:' + ig.id, {platform:'ig', id:ig.id, name:ig.username ? '@' + ig.username : 'Instagram ' + ig.id, token:row.access_token, proof});
  }
}

async function discoverSelectedPages(found, token, appId, secret) {
  const appToken = appId + '|' + secret;
  const {data} = await readMeta('debug_token', {
    input_token:token, appsecret_proof:appProof(appToken, secret)
  }, appToken);
  if (!data?.is_valid || data.app_id !== appId) throw new Error('Meta 回傳的登入授權已失效。請重新授權。');

  const missing = [...pagePermissions].filter(([permission]) => !data.scopes?.includes(permission));
  if (missing.length) return 'Facebook 的授權缺少以下權限：' + missing.map(([, label]) => label).join('、') + '。';

  const selectedPageIds = [...new Set((data.granular_scopes ?? [])
    .filter(item => item.scope === 'pages_show_list')
    .flatMap(item => item.target_ids ?? [])
    .filter(id => typeof id === 'string' && idOnly.test(id)))];
  if (!selectedPageIds.length) return 'Facebook 已授權讀取，但沒有回傳粉專。請確認目標粉專已加入此應用程式的企業整合工具存取範圍。';
  if (selectedPageIds.length > 50) return '此次授權包含超過 50 個粉專。請縮小授權範圍再試。';

  const proof = appProof(token, secret);
  for (let start = 0; start < selectedPageIds.length; start += 5) {
    await Promise.all(selectedPageIds.slice(start, start + 5).map(async id => {
      try {
        const row = await readMeta(id, {fields:pageFields + linkedIg, appsecret_proof:proof}, token)
          .catch(() => readMeta(id, {fields:pageFields, appsecret_proof:proof}, token));
        if (row.id === id) addPage(found, row, secret);
      } catch {
        // One inaccessible Page must not prevent the other selected Pages from loading.
      }
    }));
  }
  return found.size ? '' : 'Facebook 已確認你選了 ' + selectedPageIds.length + ' 個粉專，但沒有核發可讀取留言的粉專權杖。請由粉專管理者確認你的粉專存取權。';
}

async function discoverAssets(token, {appId, secret}) {
  const proof = appProof(token, secret);
  const found = new Map();
  const cursors = new Set();
  const params = {fields:pageFields + linkedIg, limit:'50', appsecret_proof:proof};
  for (let page = 0; page < 20; page++) {
    let batch;
    try {
      batch = await readMeta('me/accounts', params, token);
    } catch (error) {
      if (page > 0) throw error;
      // Facebook-only authorizations can still return their Pages.
      params.fields = pageFields;
      batch = await readMeta('me/accounts', params, token);
    }
    if (!Array.isArray(batch.data)) throw new Error('Meta 沒有回傳可選擇的帳號清單。');
    for (const row of batch.data) addPage(found, row, secret);
    if (!batch.paging?.next) {
      const note = found.size ? '' : await discoverSelectedPages(found, token, appId, secret);
      return {found, note};
    }
    const cursor = batch.paging.cursors?.after;
    if (!cursor || cursors.has(cursor)) break;
    cursors.add(cursor);
    params.after = cursor;
  }
  throw new Error('Meta 帳號清單未完整載入，請縮小授權資產範圍再試。');
}

export function createMetaLogin(settings = createSettingsStore(), options = {}) {
  const credentials = options.credentialStore || createPrivateCredentialStore({directory:settings.directory});
  let callbackServer;
  let expiryTimer;
  let attempt;
  let sequence = 0;
  let assets = new Map();
  let status = 'idle';
  let message = '';
  let savedCredentials;
  let loadingCredentials;
  let credentialEpoch = 0;
  let clearingCredentials = false;

  async function savedPages(refresh = false) {
    if (refresh || !savedCredentials) {
      if (!loadingCredentials) {
        const epoch = credentialEpoch;
        loadingCredentials = credentials.load().then(value => {
          if (epoch === credentialEpoch && !clearingCredentials) savedCredentials = value || {version:1, pages:{}};
          return savedCredentials;
        }).finally(() => { loadingCredentials = undefined; });
      }
      await loadingCredentials;
    }
    return savedCredentials;
  }

  async function refreshSavedPages(found, serial) {
    // Explicit OAuth Page selections survive restart. A narrower subsequent
    // authorization refreshes those Pages without deleting earlier selections.
    if (sequence !== serial || ![...found.values()].some(item => item.platform === 'fb')) return;
    savedCredentials = await credentials.update(current => {
      if (sequence !== serial) return;
      for (const item of found.values()) {
        if (item.platform === 'fb') current.pages[item.id] = validPrivateCredential(item.id, item);
      }
      return current;
    });
  }

  function stopCallback() {
    clearTimeout(expiryTimer);
    callbackServer?.close();
    callbackServer = undefined;
  }

  function cancel() {
    sequence++;
    attempt = undefined;
    stopCallback();
  }

  async function state() {
    const saved = await savedPages();
    return {status, message, configured:await settings.exists(), redirectUri:metaRedirect, assets:[...assets.values()].map(
      ({platform,id,name}) => ({platform,id,name})
    ), savedAssets:Object.values(saved.pages).map(({platform,id,name}) => ({platform,id,name}))};
  }

  function finishPage(res, ok, hasAccounts = true) {
    const text = !ok ? '授權未完成，請回到抽獎台查看狀態。'
      : hasAccounts ? '授權完成，請回到抽獎台選擇粉專和貼文。'
      : 'Facebook 已登入，但沒有可用粉專。請回抽獎台查看如何重試。';
    const nonce = randomBytes(16).toString('base64');
    res.writeHead(ok ? 200 : 400, {'Content-Type':'text/html; charset=utf-8',
      'Cache-Control':'no-store','Referrer-Policy':'no-referrer',
      'Content-Security-Policy':"default-src 'none'; frame-ancestors 'none'; script-src 'nonce-" + nonce + "'"});
    res.end('<!doctype html><meta charset="utf-8"><title>社群抽獎台</title><h1>' + text +
      '</h1><script nonce="' + nonce + '">history.replaceState(null, "", location.pathname)</script>');
  }

  async function callback(req, res) {
    if (req.method !== 'GET' || req.headers.host !== 'localhost:8788') {
      res.writeHead(404).end();
      return;
    }
    const url = new URL(req.url, metaRedirect);
    const current = attempt;
    if (url.pathname !== '/meta/callback' || !current || url.searchParams.get('state') !== current.state) {
      finishPage(res, false);
      return;
    }
    attempt = undefined;
    status = 'connecting';
    try {
      const code = url.searchParams.get('code');
      if (!code || url.searchParams.has('error')) throw new Error('Facebook 授權已取消或未完成。');
      const exchange = await readMeta('oauth/access_token', {
        client_id:current.appId, client_secret:current.secret, redirect_uri:metaRedirect, code
      });
      if (!exchange.access_token) throw new Error('Meta 沒有核發存取權杖。');
      const {found, note} = await discoverAssets(exchange.access_token, current);
      if (sequence !== current.serial) return finishPage(res, false);
      await refreshSavedPages(found, current.serial);
      if (sequence !== current.serial) return finishPage(res, false);
      assets = found;
      status = found.size ? 'ready' : 'no-accounts';
      message = found.size ? '授權完成，請選擇帳號。' : note;
      finishPage(res, true, found.size > 0);
    } catch (error) {
      if (sequence === current.serial) {
        status = 'error';
        message = error.message;
      }
      finishPage(res, false);
    } finally {
      if (sequence === current.serial) stopCallback();
    }
  }

  async function begin() {
    if (callbackServer || status === 'connecting') throw new Error('授權流程已啟動。請先完成或取消。');
    const saved = await settings.load();
    if (!saved) throw new Error('請先完成這台電腦的首次設定。');
    const {appId, configId, secret} = saved;
    if (callbackServer || status === 'connecting') throw new Error('授權流程已啟動。請先完成或取消。');
    const serial = ++sequence;
    const server = createServer((req, res) => void callback(req, res));
    callbackServer = server;
    try {
      await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(8788, '127.0.0.1', resolve);
      });
    } catch {
      callbackServer = undefined;
      throw new Error('無法開啟本機授權回呼埠 8788。請關閉其他抽獎台視窗後重試。');
    }
    const key = randomBytes(32).toString('base64url');
    attempt = {appId, secret, state:key, serial};
    status = 'waiting';
    message = '請在 Facebook 視窗完成登入和授權。';
    expiryTimer = setTimeout(() => {
      cancel();
      status = 'error';
      message = '授權逾時，請重新登入。';
    }, 10 * 60 * 1000);
    expiryTimer.unref();
    const url = new URL('https://www.facebook.com/' + metaVersion + '/dialog/oauth');
    url.search = new URLSearchParams({
      client_id:appId, config_id:configId, redirect_uri:metaRedirect,
      state:key, response_type:'code', override_default_response_type:'true', auth_type:'rerequest'
    });
    return {url:url.href};
  }

  function close() {
    cancel();
    assets.clear();
    status = 'idle';
    message = '';
  }

  return {
    state, begin,
    async save(input) {
      if (callbackServer || status === 'connecting') throw new Error('請先完成或取消目前的授權。');
      await settings.save(validSettings(input));
    },
    async clear() {
      close();
      credentialEpoch++;
      clearingCredentials = true;
      savedCredentials = {version:1, pages:{}};
      await credentials.clear();
      await settings.clear();
      savedCredentials = {version:1, pages:{}};
      clearingCredentials = false;
    },
    getAsset(platform, id) { return assets.get(platform + ':' + id); },
    async savePrivateCredential(pageId, input) {
      if (clearingCredentials) throw new Error('本機授權正在清除，請完成後重新授權。');
      const item = validPrivateCredential(pageId, input);
      const epoch = credentialEpoch;
      const saved = await credentials.update(current => {
        current.pages[pageId] = item;
        return current;
      });
      if (epoch === credentialEpoch && !clearingCredentials) savedCredentials = saved;
    },
    async getPrivateAsset(pageId) {
      if (typeof pageId !== 'string' || !idOnly.test(pageId)) throw new Error('請選擇有效的 Facebook 粉專授權。');
      if (clearingCredentials) return undefined;
      const epoch = credentialEpoch;
      const item = (await savedPages(true)).pages[pageId];
      if (epoch !== credentialEpoch || clearingCredentials) return undefined;
      return item ? {...item} : undefined;
    },
    close
  };
}
