import {createInterface} from 'node:readline';
import {createMetaLogin} from './meta-login.mjs';
import {dispatch} from './bridge.mjs';
import {recordDiagnostics} from './diagnostics.mjs';
import {createReceiver} from './receiver.mjs';

// Private stdin/stdout of this instance only. Never log request contents.
const login = createMetaLogin();
const receiver = createReceiver();
const lines = createInterface({input:process.stdin, crlfDelay:Infinity});
process.stdout.on('error', () => process.exit(1));
for await (const line of lines) {
  let request, result;
  try {
    request = JSON.parse(line);
    if (request.path === '/chrome/start') {
      try { result = {status:200,data:await receiver.start()}; }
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
  process.stdout.write(result.status + ' ' + JSON.stringify(result.data) + '\n');
}
await receiver.close();
login.close();
