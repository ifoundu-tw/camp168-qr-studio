// Offline storage/credential tests. All credentials are synthetic, all files
// live in a fresh temporary directory, and every Graph call is intercepted.
import assert from 'node:assert/strict';
import {createCipheriv, createDecipheriv, createHmac, randomBytes} from 'node:crypto';
import {chmod, mkdtemp, readFile, readdir, rm, unlink, writeFile} from 'node:fs/promises';
import {request} from 'node:http';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {spawn} from 'node:child_process';
import {createPrivateTaskStore, createPrivateCredentialStore} from '../desktop/draw/private-store.mjs';
import {createMetaLogin} from '../desktop/draw/meta-login.mjs';

const directory = await mkdtemp(join(tmpdir(), 'social-draw-private-qa-'));
const key = randomBytes(32);
const fixture = 'QA_PRIVATE_' + randomBytes(20).toString('hex');
const page = '600001', otherPage = '600002';
const source = {version:1, tasks:[{id:'task-fixture', rows:[{name:fixture, text:fixture}]}], ledger:{fixture:{text:fixture}}};
const plaintextBuffers = [];
let failEncryption = false;
async function protect(input, encrypt) {
  if (encrypt) {
    plaintextBuffers.push(input);
    if (failEncryption) throw new Error(fixture);
    const iv = randomBytes(12);
    const cipher = createCipheriv('aes-256-gcm', key, iv);
    const body = Buffer.concat([cipher.update(input), cipher.final()]);
    return Buffer.concat([iv, cipher.getAuthTag(), body]);
  }
  const decipher = createDecipheriv('aes-256-gcm', key, input.subarray(0, 12));
  decipher.setAuthTag(input.subarray(12, 28));
  const value = Buffer.concat([decipher.update(input.subarray(28)), decipher.final()]);
  plaintextBuffers.push(value);
  return value;
}
const options = {directory, protect, useFileLease:true};
const taskFile = join(directory, 'private-tasks.dpapi');
const credentialFile = join(directory, 'private-credentials.dpapi');
const leaseFile = join(directory, 'private-tasks.lock');
const saved = () => createPrivateCredentialStore(options);
let configured = true;
const settings = {appId:'41111111', configId:'52222222', secret:randomBytes(16).toString('hex')};
const appSettings = {
  exists:async () => configured,
  load:async () => configured ? {...settings} : null,
  save:async () => { configured = true; },
  clear:async () => { configured = false; }
};
const login = () => createMetaLogin(appSettings, {credentialStore:saved()});
const sessions = [];
const newLogin = () => { const value = login(); sessions.push(value); return value; };
const originalFetch = globalThis.fetch;
globalThis.fetch = () => assert.fail('No real network request is permitted');

function publicOnly(value) {
  const text = JSON.stringify(value);
  assert(!text.includes(fixture), 'A credential escaped into public state');
  assert(!/"token"|"proof"|"secret"/.test(text), 'A secret field escaped into public state');
}

function callback(state) {
  return new Promise((resolve, reject) => {
    const req = request({hostname:'127.0.0.1', port:8788, headers:{Host:'localhost:8788'},
      path:'/meta/callback?' + new URLSearchParams({state, code:'synthetic-code'}),
      signal:AbortSignal.timeout(10000), agent:false}, res => {
      let text = '';
      res.setEncoding('utf8');
      res.on('data', chunk => { text += chunk; });
      res.once('end', () => resolve({status:res.statusCode, text}));
      res.once('error', reject);
    });
    req.once('error', reject);
    req.end();
  });
}

try {
  const store = createPrivateTaskStore(options);
  assert.equal(await store.load(), null);
  await store.acquire();
  await store.acquire();
  await assert.rejects(createPrivateTaskStore(options).acquire(), {code:'PRIVATE_STORE_LOCKED'});
  await store.save(source);
  const encrypted = await readFile(taskFile);
  assert(!encrypted.includes(Buffer.from(fixture)));
  assert.deepEqual(await createPrivateTaskStore(options).load(), source);
  failEncryption = true;
  await assert.rejects(store.save({...source, ledger:{replaced:true}}), error => !error.message.includes(fixture));
  failEncryption = false;
  assert.deepEqual(await readFile(taskFile), encrypted, 'Failed encryption replaced the last complete state');
  await assert.rejects(store.save({...source, ledger:{large:'x'.repeat(16 * 1024 * 1024)}}));
  assert.deepEqual(await readFile(taskFile), encrypted, 'Oversized state replaced the last complete state');
  await assert.rejects(store.save({...source, version:2}));
  assert.deepEqual(await readFile(taskFile), encrypted);
  if (process.platform === 'win32') {
    await chmod(taskFile, 0o444);
    try {
      await assert.rejects(store.save({...source, ledger:{replaced:true}}));
      assert.deepEqual(await readFile(taskFile), encrypted, 'Failed atomic replacement damaged the previous state');
    } finally { await chmod(taskFile, 0o666); }
  }
  assert(!(await readdir(directory)).some(name => name.endsWith('.tmp')));
  const unsupported = Buffer.from(JSON.stringify({...source, version:2}));
  await writeFile(taskFile, await protect(unsupported, true));
  unsupported.fill(0);
  await assert.rejects(store.load());
  await writeFile(taskFile, encrypted);
  await store.release();
  const successor = createPrivateTaskStore(options);
  await successor.acquire();
  // Release is guarded by the identity nonce, even for another lease owned by
  // the same PID. This is a fixture-only replacement, never a live lock theft.
  const replacement = {pid:process.pid, nonce:randomBytes(24).toString('hex')};
  await writeFile(leaseFile, JSON.stringify(replacement));
  await successor.release();
  assert.deepEqual(JSON.parse(await readFile(leaseFile, 'utf8')), replacement);
  await unlink(leaseFile);
  const child = spawn(process.execPath, ['-e', 'process.exit(0)'], {windowsHide:true, stdio:'ignore'});
  const deadPid = child.pid;
  await new Promise((resolve, reject) => { child.once('exit', resolve); child.once('error', reject); });
  await writeFile(leaseFile, JSON.stringify({pid:deadPid, nonce:randomBytes(24).toString('hex')}));
  await successor.acquire();
  await successor.release();

  const first = newLogin(), second = newLogin();
  assert.deepEqual((await first.state()).savedAssets, []);
  assert.equal(first.getAsset('fb', page), undefined);
  await Promise.all([
    first.savePrivateCredential(page, {token:fixture + '_first', proof:'a'.repeat(64), name:'合成粉專一'}),
    second.savePrivateCredential(otherPage, {token:fixture + '_second', name:'合成粉專二'})
  ]);
  const restored = newLogin();
  assert.equal((await restored.getPrivateAsset(page)).token, fixture + '_first');
  assert.equal((await restored.getPrivateAsset(otherPage)).token, fixture + '_second');
  const restoredState = await restored.state();
  assert.equal(restoredState.assets.length, 0);
  assert.equal(restoredState.savedAssets.length, 2);
  publicOnly(restoredState);
  assert(!JSON.stringify(restoredState).includes('scope'));
  const detached = await restored.getPrivateAsset(page);
  detached.token = 'modified';
  assert.equal((await restored.getPrivateAsset(page)).token, fixture + '_first');
  await assert.rejects(restored.savePrivateCredential('../invalid', {token:fixture}));
  await assert.rejects(restored.savePrivateCredential(page, {token:'invalid\ntoken'}));
  await assert.rejects(restored.savePrivateCredential(page, {token:fixture, proof:'invalid'}));
  await assert.rejects(restored.getPrivateAsset('../invalid'));
  const credentialCipher = await readFile(credentialFile);
  assert(!credentialCipher.includes(Buffer.from(fixture)));
  assert(!credentialCipher.includes(Buffer.from('合成粉專')));
  assert(!(await readdir(directory)).some(name => name.endsWith('.lock') || name.endsWith('.tmp')));

  const refreshedToken = fixture + '_refreshed';
  globalThis.fetch = async (input, init) => {
    const url = new URL(input);
    assert.equal(url.origin, 'https://graph.facebook.com');
    assert.equal(init.redirect, 'error');
    if (url.pathname.endsWith('/oauth/access_token')) return Response.json({access_token:fixture + '_user'});
    assert(url.pathname.endsWith('/me/accounts'));
    return Response.json({data:[{id:page, name:'更新的合成粉專', access_token:refreshedToken},
      {id:'600003', name:'尚未儲存的合成粉專', access_token:fixture + '_not_saved'}]});
  };
  const consent = new URL((await restored.begin()).url);
  assert(!consent.href.includes(fixture));
  const accepted = await callback(consent.searchParams.get('state'));
  assert.equal(accepted.status, 200);
  publicOnly(accepted);
  assert.equal(restored.getAsset('fb', page).token, refreshedToken);
  assert.equal((await restored.getPrivateAsset(page)).token, refreshedToken);
  assert.equal((await restored.getPrivateAsset(page)).proof,
    createHmac('sha256', settings.secret).update(refreshedToken).digest('hex'));
  assert.equal((await restored.getPrivateAsset(otherPage)).token, fixture + '_second');
  assert.equal((await restored.getPrivateAsset('600003')).token, fixture + '_not_saved');
  restored.close();
  assert.equal(restored.getAsset('fb', page), undefined);
  assert.equal((await newLogin().getPrivateAsset(page)).token, refreshedToken);
  publicOnly(await restored.state());

  await writeFile(credentialFile, Buffer.from(fixture));
  const corrupt = await readFile(credentialFile);
  await assert.rejects(newLogin().savePrivateCredential(page, {token:fixture}), error => !error.message.includes(fixture));
  assert.deepEqual(await readFile(credentialFile), corrupt, 'Corrupt credentials were silently overwritten');
  await writeFile(credentialFile, credentialCipher);
  await restored.clear();
  assert.equal(configured, false);
  assert.equal(await restored.getPrivateAsset(page), undefined);
  assert.equal(await second.getPrivateAsset(otherPage), undefined, 'A second helper retained cleared credentials');
  assert.deepEqual((await restored.state()).savedAssets, []);
  assert.deepEqual(await createPrivateTaskStore(options).load(), source, 'Credential clearing removed task data');
  assert.deepEqual((await readdir(directory)).sort(), ['private-tasks.dpapi']);
  let completeRead;
  const delayed = createMetaLogin(appSettings, {credentialStore:{
    load:() => new Promise(resolve => { completeRead = resolve; }),
    clear:async () => {}
  }});
  sessions.push(delayed);
  const inFlight = delayed.getPrivateAsset(page);
  assert(completeRead);
  await delayed.clear();
  completeRead({version:1, pages:{[page]:{platform:'fb', id:page, name:'已清除的合成粉專', token:fixture}}});
  assert.equal(await inFlight, undefined, 'A credential read already in flight survived explicit clear');
  assert.deepEqual((await delayed.state()).savedAssets, [], 'An old read restored labels after explicit clear');
  // Every plaintext buffer owned by storage is wiped after encryption/decryption.
  assert(plaintextBuffers.every(value => value.every(byte => byte === 0)));
  if (process.platform === 'win32') {
    const nativeOptions = {directory:join(directory, 'native-dpapi')};
    const native = createPrivateTaskStore(nativeOptions);
    await native.acquire();
    await assert.rejects(createPrivateTaskStore(nativeOptions).acquire(), {code:'PRIVATE_STORE_LOCKED'});
    await native.release();
    const replacement = createPrivateTaskStore(nativeOptions);
    await replacement.acquire();
    await replacement.release();
    const moduleUrl = new URL('../desktop/draw/private-store.mjs', import.meta.url).href;
    const childCode = 'import {createPrivateTaskStore} from ' + JSON.stringify(moduleUrl) + ';\n' +
      'const store=createPrivateTaskStore(' + JSON.stringify(nativeOptions) + ');\n' +
      'await store.acquire();process.stdout.write("ACQUIRED\\n");process.stdin.resume();';
    const owner = spawn(process.execPath, ['--input-type=module', '-e', childCode],
      {windowsHide:true, stdio:['pipe','pipe','pipe']});
    try {
      await new Promise((resolve, reject) => {
        const timeout = setTimeout(() => { owner.kill(); reject(new Error('Native lease fixture startup timed out')); }, 15000);
        owner.stdout.once('data', value => {
          clearTimeout(timeout);
          try { assert.equal(value.toString().trim(), 'ACQUIRED'); resolve(); } catch (error) { reject(error); }
        });
        owner.once('error', error => { clearTimeout(timeout); reject(error); });
        owner.once('exit', () => { clearTimeout(timeout); reject(new Error('Native lease fixture exited before acquisition')); });
      });
      await assert.rejects(createPrivateTaskStore(nativeOptions).acquire(), {code:'PRIVATE_STORE_LOCKED'});
      const ownerExit = new Promise(resolve => { owner.once('exit', resolve); });
      owner.kill(); // Abrupt parent death must close the hidden child's stdin.
      await ownerExit;
      const contenders = [createPrivateTaskStore(nativeOptions),createPrivateTaskStore(nativeOptions)];
      let winners = [];
      for (let retry = 0; retry < 10 && !winners.length; retry++) {
        const results = await Promise.allSettled(contenders.map(value => value.acquire()));
        winners = results.map((result,index) => result.status === 'fulfilled' ? index : -1).filter(index => index >= 0);
        assert(winners.length <= 1, 'Two replacements acquired the same native lease after parent death');
        for (const result of results) if (result.status === 'rejected') assert.equal(result.reason.code, 'PRIVATE_STORE_LOCKED');
        if (!winners.length) await new Promise(resolve => setTimeout(resolve, 100));
      }
      assert.equal(winners.length, 1, 'Parent death did not release the native lease');
      await contenders[winners[0]].release();
    } finally { if (owner.exitCode === null) owner.kill(); }
    await native.save(source);
    assert.deepEqual(await createPrivateTaskStore(nativeOptions).load(), source);
    const nativeCredentials = createPrivateCredentialStore(nativeOptions);
    await nativeCredentials.update(current => {
      current.pages[page] = {token:fixture, name:'原生加密合成粉專'};
      return current;
    });
    assert.equal((await createPrivateCredentialStore(nativeOptions).load()).pages[page].token, fixture);
    for (const name of ['private-tasks.dpapi', 'private-credentials.dpapi']) {
      assert(!(await readFile(join(nativeOptions.directory, name))).includes(Buffer.from(fixture)));
    }
  }
  console.log('PASS encrypted private state, atomic failure retention, exclusive lease, saved Page restart/refresh/clear, and public secret redaction (offline synthetic fixtures).');
} finally {
  globalThis.fetch = originalFetch;
  for (const session of sessions) session.close();
  key.fill(0);
  await rm(directory, {recursive:true, force:true});
}
