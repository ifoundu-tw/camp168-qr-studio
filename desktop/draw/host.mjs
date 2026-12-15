import {createInterface} from 'node:readline';
import {createMetaLogin} from './meta-login.mjs';
import {dispatch} from './bridge.mjs';
import {recordDiagnostics,recordChromeStatus,recordPrivateStatus} from './diagnostics.mjs';
import {createReceiver} from './receiver.mjs';
import {fileURLToPath} from 'node:url';
import {join} from 'node:path';
import {execFileSync} from 'node:child_process';
import {existsSync} from 'node:fs';
import {createPrivateTasks} from './private-tasks.mjs';

// Only the already-running .15 development host needs this compatibility
// path. Newer hosts copy the current verified folder in DrawConnection.
const devFolder=fileURLToPath(new URL('./chrome',import.meta.url));
const developer=process.platform==='win32' &&
  devFolder.endsWith(join('camp168-qr-studio','desktop','draw','chrome')) &&
  existsSync(join(devFolder,'manifest.json'));
const legacySetup=developer && process.env.CAMP168_DRAW_VERSION==='2026.12.15.15';

// Private stdin/stdout of this instance only. Never log request contents.
const login = createMetaLogin();
const receiver = createReceiver();
const privateTasks = createPrivateTasks({login});
await privateTasks.init().catch(() => {});
const lines = createInterface({input:process.stdin, crlfDelay:Infinity});
process.stdout.on('error', () => process.exit(1));
for await (const line of lines) {
  let request, result;
  try {
    request = JSON.parse(line);
    if (typeof request.path === 'string' && request.path.startsWith('/private/')) {
      try {
        const action = request.path.slice('/private/'.length);
        const data = action === 'status' ? await privateTasks.diagnostics()
          : await privateTasks.dispatch(action,request.body ?? {});
        result = {status:200,data};
      } catch (error) {
        result = {status:400,data:{error:typeof error?.message === 'string' ? error.message : '無法處理文章任務。'}};
      }
    } else if (request.path === '/chrome/start' && request.body?.copyDevExtension===true && legacySetup) {
      // Only the local setup button requests this. No path or argument comes
      // from the browser, and the network receiver has no clipboard action.
      try {
        execFileSync(join(process.env.SystemRoot,'System32','clip.exe'),[],{
          input:Buffer.from(devFolder,'utf16le'),windowsHide:true,timeout:2000
        });
        result={status:200,data:{copied:true}};
      } catch { result={status:200,data:{copied:false,folder:devFolder}}; }
    } else if (request.path === '/chrome/start') {
      try {
        result = {status:200,data:await receiver.start(request.body?.platform)};
        if (legacySetup) result.data.legacySetup=true;
      }
      catch { result = {status:409,data:{error:'無法開啟接收。請先停止其他小工具視窗的接收，再重試。'}}; }
    } else if (request.path === '/chrome/poll') {
      result = {status:200,data:receiver.poll()};
    } else if (request.path === '/chrome/close') {
      await receiver.close();
      result = {status:200,data:{state:'idle'}};
    } else result = await dispatch(login,request);
  } catch {
    result = {status:500,data:{error:'抽獎服務無法處理此次要求。'}};
  }
  if (typeof request?.path !== 'string' || !request.path.startsWith('/chrome/'))
    await recordDiagnostics(login,request,result);
  else if (developer && result.data?.state)
    await recordChromeStatus(result.data,receiver.diagnostics());
  await recordPrivateStatus(await privateTasks.diagnostics());
  process.stdout.write(result.status + ' ' + JSON.stringify(result.data) + '\n');
}
await receiver.close();
await privateTasks.close();
login.close();
