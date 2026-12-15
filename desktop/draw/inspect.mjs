import {watchFile} from 'node:fs';
import {lstat, readFile} from 'node:fs/promises';
import {join, resolve} from 'node:path';
import {facebookSummary} from './diagnostics.mjs';

const args = process.argv.slice(2);
const watching = args.includes('--watch');
if (watching) args.splice(args.indexOf('--watch'),1);
const view = args.includes('--view');
if (view) args.splice(args.indexOf('--view'),1);
const custom = args.length === 2 && args[0] === '--file';
if ((!custom && args.length) || (!custom && !process.env.LOCALAPPDATA)) {
  console.error('用法　node inspect.mjs [--watch] [--view] [--file <檢查摘要.json>]');
  process.exit(2);
}
const file = custom ? resolve(args[1]) :
  join(process.env.LOCALAPPDATA,'Camp168QrStudio','DrawDiagnostics',view ? 'view.json' : 'latest.json');
const loginLabels = new Map(Object.entries({
  idle:'尚未登入', waiting:'等待授權', connecting:'連線中', ready:'授權完成',
  'no-accounts':'沒有可用的粉專', error:'授權失敗'
}));
function validTime(t) {
  return typeof t === 'string' && t.length === 24 && Number.isFinite(Date.parse(t)) &&
    new Date(t).toISOString() === t;
}
function report(data) {
  if (data?.schema !== 1) throw Error();
  if (view) {
    const {rows,names,linkedNames,links,updatedAt} = data;
    if (!validTime(updatedAt) || ![rows,names,linkedNames,links].every(n =>
        Number.isInteger(n) && n >= 0 && n <= 20) ||
        names > rows || links > rows || linkedNames > Math.min(names,links)) throw Error();
    const when = '開發模式最近一次名單分頁檢查　' + updatedAt;
    return when + '\n' + (rows ? '本頁 ' + rows + ' 則，顯示姓名 ' + names +
      '，可點姓名 ' + linkedNames + '，留言連結 ' + links + '。' :
      '沒有顯示經 Facebook API 匯入的名單列。');
  }
  const replay = custom && data.source === 'observed-summary' &&
    typeof data.observedDate === 'string' && /^\d{4}-\d\d-\d\d$/.test(data.observedDate);
  const version = typeof data.version === 'string' && /^\d{1,4}\.\d{1,2}\.\d{1,2}(?:\.\d{1,5})?$/.test(data.version)
    ? data.version : '版本未知';
  const lines = ['美工必備小工具 ' + version + ' ｜ ' + (loginLabels.get(data.login?.status) || '授權狀態未知')];
  if (replay) lines.push('既有觀測摘要重播　' + data.observedDate);
  else if (!validTime(data.updatedAt)) throw Error();
  const fb = data.facebook && facebookSummary(data.facebook,data.facebook.importedAt,replay);
  if (data.facebook && !fb) throw Error();
  if (fb) {
    if (fb.importedAt) lines.push('最近一次 Facebook 匯入　' + fb.importedAt);
    lines.push('Graph API ' + fb.version + ' ｜ ' + (fb.pageLogin ? '粉專授權' : '手動權杖') +
      ' ｜ ' + (fb.usedFallback ? '改用基本欄位' : '已要求完整作者欄位'));
    lines.push('匯入 ' + fb.imported + '，排除粉專 ' + fb.excluded + '，剩餘 ' + fb.participants + ' 則。');
    lines.push('作者 ' + fb.withAuthor + '，姓名 ' + fb.withName + '，帳號 ID ' + fb.withId +
      '，同帳號補全 ' + fb.sameAccount + '，缺姓名 ' + fb.missingNames + '，原留言網址 ' + fb.withLink + '。');
    if (fb.diagnosis === 'no_participants') lines.push('沒有可供檢查的外部留言。');
    else if (fb.diagnosis === 'names_complete') lines.push('每則參與留言均有姓名。');
    else {
      if (!fb.withAuthor) lines.push('整批缺少作者欄位，無法從留言連結推算姓名。');
      lines.push('請核對 Meta 商家驗證、Business Asset User Profile Access 審查、粉專權限與發佈狀態。');
    }
  } else lines.push('尚無 Facebook 匯入統計。');
  if (data.error) {
    const code = n => Number.isInteger(n) && n >= 0 && n <= 999999999 ? String(n) : '—';
    lines.push('最近要求失敗　HTTP ' + code(data.error.status) + '　Meta ' + code(data.error.metaCode) +
      '／' + code(data.error.metaSubcode));
  }
  return lines.join('\n');
}

let previous;
async function readSnapshot() {
  try {
    const info = await lstat(file);
    if (!info.isFile() || info.size > 4096) throw Error();
    return report(JSON.parse((await readFile(file,'utf8')).replace(/^\uFEFF/,'')));
  } catch (error) {
    if (!watching) process.exitCode = 1;
    return error.code === 'ENOENT'
      ? (view ? '等待開發模式的名單分頁檢查。' : '尚未產生診斷摘要，等待新版抽獎服務執行。')
      : '無法驗證診斷摘要。';
  }
}
async function refresh() {
  const message = await readSnapshot();
  if (message !== previous) console.log(message);
  previous = message;
}
if (watching) watchFile(file,{interval:1000},refresh);
await refresh();
