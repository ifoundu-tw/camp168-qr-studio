import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {join} from 'node:path';
import {access} from 'node:fs/promises';
import {createWorker} from './worker.mjs';

// Only the OAuth dialog opens in the user's usual browser. No tokens, app
// secrets or authorization codes are passed to the process on the command line.
export async function openMetaBrowser(value) {
  const url = new URL(value);
  if (url.origin !== 'https://www.facebook.com' || !/^\/v\d+\.\d+\/dialog\/oauth$/.test(url.pathname))
    throw new Error('Facebook 授權網址不正確。');
  for (const root of [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], process.env.LOCALAPPDATA]) {
    if (!root) continue;
    const chrome = join(root, 'Google/Chrome/Application/chrome.exe');
    try {
      await access(chrome);
      const child = spawn(chrome, [value], {stdio:'ignore',detached:true,windowsHide:true});
      await once(child, 'spawn');
      child.unref();
      return;
    } catch {}
  }
  try {
    const executable = join(process.env.SystemRoot, 'System32/WindowsPowerShell/v1.0/powershell.exe');
    const child = spawn(executable, ['-NoProfile','-NonInteractive','-Command',
      "Start-Process -FilePath $env:SOCIAL_DRAW_LOGIN_URL -ErrorAction Stop"],
      {stdio:'ignore',windowsHide:true,env:{...process.env,SOCIAL_DRAW_LOGIN_URL:value}});
    if ((await once(child,'exit'))[0] === 0) return;
  } catch {}
  throw new Error('無法開啟 Facebook 授權視窗，請確認預設瀏覽器。');
}

export async function dispatch(login, {path, body, token}, openBrowser = openMetaBrowser) {
  const ok = data => ({status:200,data});
  if (path === '/api/meta') {
    const headers = {'X-Draw-Meta':'1','Content-Type':'application/json'};
    if (token) {
      if (!/^[A-Za-z0-9._~-]{8,4096}$/.test(token) || /^[a-f\d]{32}$/i.test(token))
        return {status:400,data:{error:'請使用粉專存取權杖。App Secret 請填在「首次設定」。'}};
      headers.Authorization = 'Bearer ' + token;
    }
    const worker = createWorker('', '', login.getAsset);
    const result = await worker.fetch(new Request('https://draw.camp168-qr.local/api/meta', {
      method:'POST', headers, body:JSON.stringify(body)
    }));
    return {status:result.status,data:await result.json()};
  }
  try {
    switch (path) {
      case '/meta-login/begin': {
        const {url} = await login.begin();
        try { await openBrowser(url); }
        catch (error) { login.close(); throw error; }
        return ok({opened:true});
      }
      case '/meta-login/save': await login.save(body); break;
      case '/meta-login/state': break;
      case '/meta-login/cancel': login.close(); break;
      case '/meta-login/clear': await login.clear(); break;
      default: return {status:404,data:{error:'不支援的抽獎操作。'}};
    }
    return ok(await login.state());
  } catch (error) {
    const message = error.code ? '無法存取本機授權設定。' : error.message;
    return {status:400,data:{error:message}};
  }
}
