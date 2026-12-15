import {mkdir, readFile, rename, lstat, unlink, writeFile} from 'node:fs/promises';
import {isAbsolute, join} from 'node:path';
import {randomUUID} from 'node:crypto';

const loginStates = new Set(['idle','waiting','connecting','ready','no-accounts','error']);
const countFields = ['imported','excluded','participants','withAuthor','withName','withId','withLink','sameAccount'];
let previousPrivate = '', privateTime = 0;
export async function recordPrivateStatus(value) {
  try {
    if (!value || typeof value.ready !== 'boolean' || typeof value.readOnly !== 'boolean') return;
    const summary = {ready:value.ready,readOnly:value.readOnly};
    for (const key of ['tasks','active','draft','paused','blocked','done','failed','uncertain']) {
      if (!Number.isInteger(value[key]) || value[key] < 0 || value[key] > 100000) return;
      summary[key] = value[key];
    }
    const key = JSON.stringify(summary), now = Date.now();
    if (key === previousPrivate && now-privateTime < 30000) return;
    const root = process.env.LOCALAPPDATA;
    if (!root || !isAbsolute(root) || /^[\\/]{2}/.test(root)) return;
    const folder = join(root,'Camp168QrStudio','DrawDiagnostics');
    await mkdir(folder,{recursive:true});
    const stage = join(folder,randomUUID()+'.tmp');
    try {
      const candidate = process.env.CAMP168_DRAW_VERSION || '';
      const version = /^\d{4}\.\d{1,2}\.\d{1,2}\.\d{1,5}$/.test(candidate) ? candidate : 'unknown';
      await writeFile(stage,JSON.stringify({schema:1,version,updatedAt:new Date(now).toISOString(),...summary}),{flag:'wx',mode:0o600});
      await rename(stage,join(folder,'private.json'));
      previousPrivate = key; privateTime = now;
    } finally { await unlink(stage).catch(() => {}); }
  } catch { /* Diagnostics never affect task execution. */ }
}

// Developer diagnostics: only the most recent connection state and a
// validated version. Never serialize a roster, a header, an ID or a URL.
let previousChrome='', chromeTime=0;
export async function recordChromeStatus(data,aggregate=null) {
  try {
    const root=process.env.LOCALAPPDATA;
    if (!root || !isAbsolute(root) || /^[\\/]{2}/.test(root)) return;
    const state=['idle','waiting','ready','avatars','expired'].includes(data.state) ? data.state : 'unknown';
    const version=typeof data.extensionVersion==='string' &&
      /^(?:legacy|\d{4}\.\d{1,2}\.\d{1,2}\.\d{1,5})$/.test(data.extensionVersion) ? data.extensionVersion : '';
    const transfer=avatarTransferSummary(aggregate);
    const key=state+'|'+version+'|'+JSON.stringify(transfer);
    const now=Date.now();
    if (previousChrome===key && now-chromeTime<30000) return;
    const folder=join(root,'Camp168QrStudio','DrawDiagnostics');
    await mkdir(folder,{recursive:true});
    const temp=join(folder,randomUUID()+'.tmp');
    try {
      await writeFile(temp,JSON.stringify({updatedAt:new Date(now).toISOString(),state,version,...(transfer ? {transfer} : {})}),{flag:'wx',mode:0o600});
      await rename(temp,join(folder,'extension.json'));
      previousChrome=key;
      chromeTime=now;
    } finally { await unlink(temp).catch(()=>{}); }
  } catch { /* Diagnostics must never interrupt delivery. */ }
}

function avatarTransferSummary(value) {
  if (!value || !timestamp(value.startedAt) ||
      typeof value.avatarsRequested !== 'boolean' || typeof value.complete !== 'boolean' ||
      !['comments','participants','received'].every(key =>
        Number.isInteger(value[key]) && value[key] >= 0 && value[key] <= 20000) ||
      value.participants > value.comments || value.received > value.participants) return null;
  const result = {startedAt:value.startedAt,comments:value.comments,participants:value.participants,
    avatarsRequested:value.avatarsRequested,received:value.received,complete:value.complete};
  if (value.platform==='ig') result.platform='ig';
  const stats=value.stats;
  if (stats && ['submitted','loaded','failed','sent'].every(key =>
      Number.isInteger(stats[key]) && stats[key] >= 0 && stats[key] <= 20000) &&
      stats.sent <= stats.loaded && stats.loaded <= stats.submitted &&
      stats.loaded + stats.failed === stats.submitted) {
    result.stats={submitted:stats.submitted,loaded:stats.loaded,failed:stats.failed,sent:stats.sent};
  }
  return result;
}

function loginSummary({status,configured,assets}) {
  const list = Array.isArray(assets) ? assets : [];
  const fb = list.filter(item => item?.platform === 'fb').length;
  const ig = list.filter(item => item?.platform === 'ig').length;
  return {status:loginStates.has(status) ? status : 'unknown', configured:configured === true, assets:fb + ig, fb, ig};
}

function timestamp(value) {
  return typeof value === 'string' && value.length === 24 &&
    Number.isFinite(Date.parse(value)) && new Date(value).toISOString() === value;
}

// Re-project even an existing snapshot. Nothing from an API response, request
// or previous file is copied wholesale, including strings in numeric fields.
export function facebookSummary(stats, importedAt, observedOnly = false) {
  if ((!timestamp(importedAt) && !(observedOnly && importedAt === null)) ||
      typeof stats?.version !== 'string' || !/^v\d{1,3}\.\d{1,2}$/.test(stats.version) ||
      typeof stats.pageLogin !== 'boolean' || typeof stats.usedFallback !== 'boolean') return null;
  const summary = {importedAt,version:stats.version,usedFallback:stats.usedFallback,pageLogin:stats.pageLogin};
  for (const key of countFields) {
    const count = stats[key];
    if (!Number.isInteger(count) || count < 0 || count > 15000) return null;
    summary[key] = count;
  }
  const {imported,excluded,participants,withAuthor,withName,withId,withLink,sameAccount} = summary;
  if (imported !== excluded + participants || withAuthor > participants || withLink > participants ||
      withName > withAuthor || withId > withAuthor || sameAccount > withId || withName + sameAccount > participants)
    return null;
  summary.missingNames = participants - withName - sameAccount;
  summary.diagnosis = !participants ? 'no_participants' : !summary.missingNames ? 'names_complete' :
    !withAuthor ? 'author_field_absent' : summary.missingNames === participants ? 'names_absent' : 'names_partial';
  return summary;
}

function errorSummary(at,status,message) {
  // Only recognize the two fixed, local message templates that carry Graph codes.
  const codes = typeof message === 'string' && (
    /^Meta 無法讀取資料，請確認權杖、讀取權限及貼文 ID。（Meta 代碼 (\d{1,9})(?:／(\d{1,9}))?）$/.exec(message) ||
    /^Meta 未完成授權或讀取（代碼 (\d{1,9})）。請確認應用程式設定及資產權限。$/.exec(message));
  return {at,status,metaCode:codes?.[1] ? Number(codes[1]) : null,metaSubcode:codes?.[2] ? Number(codes[2]) : null};
}

async function previousImport(file) {
  try {
    const info = await lstat(file);
    if (!info.isFile() || info.size > 4096) return null;
    const {facebook} = JSON.parse(await readFile(file,'utf8'));
    return facebookSummary(facebook,facebook?.importedAt);
  } catch { return null; }
}

export async function recordDiagnostics(login,request,{status,data}) {
  try {
    const root = process.env.LOCALAPPDATA;
    if (!root || !isAbsolute(root) || /^[\\/]{2}/.test(root)) return;
    const folder = join(root,'Camp168QrStudio','DrawDiagnostics');
    const file = join(folder,'latest.json');
    const appVersion = process.env.CAMP168_DRAW_VERSION ?? '';
    const version = /^\d{1,4}\.\d{1,2}\.\d{1,2}(?:\.\d{1,5})?$/.test(appVersion) ? appVersion : 'unknown';
    const updatedAt = new Date().toISOString();
    const state = await login.state();
    const imported = request?.path === '/api/meta' && request.body?.platform === 'fb' &&
      ['comments','url'].includes(request.body.action) && status === 200;
    const facebook = imported ? facebookSummary(data?.authorStats,updatedAt) : await previousImport(file);
    const error = Number.isInteger(status) && status >= 400 && status <= 599
      ? errorSummary(updatedAt,status,data?.error)
      : state.status === 'error' ? errorSummary(updatedAt,200,state.message) : null;
    const summary = {schema:1,version,updatedAt,login:loginSummary(state),facebook,error};
    await mkdir(folder,{recursive:true});
    const stage = join(folder,randomUUID() + '.tmp');
    try {
      await writeFile(stage,JSON.stringify(summary,null,2) + '\n',{flag:'wx',mode:0o600});
      await rename(stage,file);
    } finally {
      await unlink(stage).catch(() => {});
    }
  } catch {
    // Diagnostics are optional and must never change the private protocol.
  }
}
