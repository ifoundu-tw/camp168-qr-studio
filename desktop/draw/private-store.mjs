import {randomBytes} from 'node:crypto';
import {execFile} from 'node:child_process';
import {mkdir, open, readFile, rename, unlink} from 'node:fs/promises';
import {join} from 'node:path';

const maxBytes = 16 * 1024 * 1024;
const pageId = /^\d{4,32}$/;
const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const defaultDirectory = () => process.env.LOCALAPPDATA && join(process.env.LOCALAPPDATA, 'SocialDraw');
const storageError = () => new Error('無法安全讀取或儲存本機私人工作資料。');

// Secret material travels through anonymous child-process pipes only, never an
// argument, environment variable, temporary plaintext file, or the host stdout.
export function protectPrivateData(data, protect) {
  if (process.platform !== 'win32') return Promise.reject(storageError());
  const operation = protect ? 'Protect' : 'Unprotect';
  const commands = [
    "$ErrorActionPreference = 'Stop'",
    'Add-Type -AssemblyName System.Security',
    '$inputBytes = [Convert]::FromBase64String([Console]::ReadLine())',
    '$outputBytes = [Security.Cryptography.ProtectedData]::' + operation +
      '($inputBytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)',
    '[Console]::WriteLine([Convert]::ToBase64String($outputBytes))'
  ].join('\n');
  const executable = join(process.env.SystemRoot || 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe');
  return new Promise((resolve, reject) => {
    const child = execFile(executable, ['-NoProfile', '-NonInteractive', '-EncodedCommand',
      Buffer.from(commands, 'utf16le').toString('base64')],
    {windowsHide:true, timeout:30000, maxBuffer:Math.ceil(maxBytes * 1.5) + 65536}, (error, stdout) => {
      const output = stdout?.trim();
      if (error || !output || !/^[A-Za-z0-9+/=]+$/.test(output)) return reject(storageError());
      resolve(Buffer.from(output, 'base64'));
    });
    child.stdin.on('error', () => {});
    child.stdin.end(data.toString('base64') + '\n');
  });
}

function validateTasks(value) {
  if (!record(value) || value.version !== 1 || !Array.isArray(value.tasks) || !record(value.ledger)) throw storageError();
  return value;
}

export function validPrivateCredential(id, input) {
  if (typeof id !== 'string' || !pageId.test(id) || !record(input) ||
      typeof input.token !== 'string' || !input.token || input.token.length > 8192 || /\s|[\x00-\x1f\x7f]/.test(input.token) ||
      (input.proof !== undefined && (typeof input.proof !== 'string' || !/^[a-fA-F0-9]{64}$/.test(input.proof))) ||
      (input.name !== undefined && (typeof input.name !== 'string' || input.name.length > 200 || /[\x00-\x1f\x7f]/.test(input.name)))) {
    throw new Error('請選擇有效的 Facebook 粉專授權。');
  }
  return {platform:'fb', id, name:input.name || '粉專 ' + id, token:input.token,
    ...(input.proof === undefined ? {} : {proof:input.proof})};
}

function validateCredentials(value) {
  if (!record(value) || value.version !== 1 || !record(value.pages) || Object.keys(value.pages).length > 200) throw storageError();
  const pages = {};
  for (const [id, item] of Object.entries(value.pages)) pages[id] = validPrivateCredential(id, item);
  return {version:1, pages};
}

function lockedError() {
  const error = new Error('另一個抽獎服務正在使用本機私人工作資料。請關閉其他視窗後重試。');
  error.code = 'PRIVATE_STORE_LOCKED';
  return error;
}

function createFileLease(directory, stem) {
  const file = directory && join(directory, stem + '.lock');
  let identity;
  let pending = Promise.resolve();

  async function readIdentity() {
    try {
      const raw = await readFile(file, 'utf8');
      const value = JSON.parse(raw);
      if (!record(value) || !Number.isSafeInteger(value.pid) || value.pid < 1 ||
          typeof value.nonce !== 'string' || !/^[a-f0-9]{48}$/.test(value.nonce)) throw lockedError();
      return {raw, value};
    } catch (error) {
      if (error.code === 'ENOENT') return null;
      throw lockedError();
    }
  }

  return {
    acquire() {
      const operation = pending.then(async () => {
        if (identity) return;
        if (!file) throw storageError();
        await mkdir(directory, {recursive:true});
        for (let retry = 0; retry < 4; retry++) {
          const next = {pid:process.pid, nonce:randomBytes(24).toString('hex')};
          let handle;
          try {
            handle = await open(file, 'wx', 0o600);
            await handle.writeFile(JSON.stringify(next), 'utf8');
            await handle.sync();
            identity = next;
            return;
          } catch (error) {
            if (error.code !== 'EEXIST') {
              await handle?.close().catch(() => {});
              if (handle) await unlink(file).catch(() => {});
              handle = undefined;
              throw storageError();
            }
          } finally { await handle?.close(); }
          const stale = await readIdentity();
          if (!stale) continue;
          try { process.kill(stale.value.pid, 0); throw lockedError(); }
          catch (error) { if (error.code !== 'ESRCH') throw lockedError(); }
          // A PID must be confirmed absent, and the ownership nonce must still
          // match before a dead helper's lease is removed. EPERM fails closed.
          const current = await readIdentity();
          if (!current || current.raw !== stale.raw) continue;
          try { await unlink(file); }
          catch (error) { if (error.code !== 'ENOENT') throw lockedError(); }
        }
        throw lockedError();
      });
      pending = operation.catch(() => {});
      return operation;
    },
    release() {
      const operation = pending.then(async () => {
        if (!identity) return;
        const current = await readIdentity();
        if (current?.value.pid === identity.pid && current.value.nonce === identity.nonce) {
          try { await unlink(file); }
          catch (error) { if (error.code !== 'ENOENT') throw storageError(); }
        }
        identity = undefined;
      });
      pending = operation.catch(() => {});
      return operation;
    }
  };
}

function createWindowsLease(directory, stem) {
  let pending = Promise.resolve(), active, lost = false;
  const commands = [
    "$ErrorActionPreference = 'Stop'",
    '$config = [Console]::ReadLine() | ConvertFrom-Json',
    '$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value',
    '$scope = $sid + "|" + [IO.Path]::GetFullPath($config.directory).ToUpperInvariant() + "|" + $config.stem',
    '$sha = [Security.Cryptography.SHA256]::Create()',
    '$hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($scope))).Replace("-", "")',
    '$sha.Dispose()',
    '$mutex = New-Object Threading.Mutex($false, ("Global\\SocialDraw-" + $hash))',
    '$owned = $false',
    'try {',
    '  try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }',
    '  if (!$owned) { [Console]::WriteLine("BUSY"); [Console]::Out.Flush(); exit 0 }',
    '  [Console]::WriteLine("ACQUIRED"); [Console]::Out.Flush()',
    '  while ($null -ne [Console]::ReadLine()) {}',
    '} finally { if ($owned) { $mutex.ReleaseMutex() }; $mutex.Dispose() }'
  ].join('\n');
  const executable = join(process.env.SystemRoot || 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe');
  function serialize(work) {
    const result = pending.then(work);
    pending = result.catch(() => {});
    return result;
  }
  return {
    acquire:() => serialize(async () => {
      if (active) return;
      if (!directory) throw storageError();
      let startupTimer, output = '', settled = false, resolveExit;
      const exited = new Promise(resolve => { resolveExit = resolve; });
      await new Promise((resolve, reject) => {
        const child = execFile(executable, ['-NoProfile', '-NonInteractive', '-EncodedCommand',
          Buffer.from(commands, 'utf16le').toString('base64')], {windowsHide:true, maxBuffer:4096}, () => {
          clearTimeout(startupTimer);
          if (active?.child === child) { if (!active.releasing) lost = true; active = undefined; }
          resolveExit();
          if (!settled) { settled = true; reject(storageError()); }
        });
        startupTimer = setTimeout(() => {
          if (settled) return;
          settled = true; child.kill(); reject(storageError());
        }, 10000);
        child.stdin.on('error', () => {});
        child.stdout.on('data', chunk => {
          if (settled) return;
          output += chunk.toString('utf8');
          if (!output.includes('\n')) return;
          settled = true; clearTimeout(startupTimer);
          if (output.trim() === 'ACQUIRED') {
            lost = false; active = {child, exited, releasing:false}; resolve();
          } else { child.stdin.end(); reject(output.trim() === 'BUSY' ? lockedError() : storageError()); }
        });
        child.stdin.write(JSON.stringify({directory, stem}) + '\n');
      });
    }),
    release:() => serialize(async () => {
      const current = active;
      if (!current) return;
      current.releasing = true;
      current.child.stdin.end();
      await current.exited;
      lost = false;
    }),
    assert() { if (lost) throw storageError(); }
  };
}

function encryptedFile({directory = defaultDirectory(), protect = protectPrivateData, useFileLease = false} = {}, stem, validate) {
  const file = directory && join(directory, stem + '.dpapi');
  let pending = Promise.resolve();
  const serialize = action => {
    const result = pending.then(action);
    pending = result.catch(() => {});
    return result;
  };
  async function load() {
    if (!file) return null;
    let ciphertext;
    try { ciphertext = await readFile(file); }
    catch (error) { if (error.code === 'ENOENT') return null; throw storageError(); }
    if (!ciphertext.length || ciphertext.length > maxBytes + 65536) throw storageError();
    let plaintext;
    try {
      const decrypted = await protect(ciphertext, false);
      plaintext = Buffer.isBuffer(decrypted) ? decrypted : Buffer.from(decrypted);
      if (plaintext.length > maxBytes) throw storageError();
      return validate(JSON.parse(plaintext.toString('utf8')));
    } catch { throw storageError(); }
    finally { plaintext?.fill(0); }
  }
  async function save(value) {
    if (!file) throw storageError();
    let plaintext, ciphertext;
    try {
      plaintext = Buffer.from(JSON.stringify(validate(value)), 'utf8');
      if (plaintext.length > maxBytes) throw storageError();
      ciphertext = Buffer.from(await protect(plaintext, true));
    } catch { throw storageError(); }
    finally { plaintext?.fill(0); }
    if (!ciphertext?.length || ciphertext.length > maxBytes + 65536) throw storageError();
    const stage = file + '.' + randomBytes(16).toString('hex') + '.tmp';
    let handle;
    try {
      await mkdir(directory, {recursive:true});
      handle = await open(stage, 'wx', 0o600);
      await handle.writeFile(ciphertext);
      await handle.sync();
      await handle.close();
      handle = undefined;
      await rename(stage, file);
    } catch { throw storageError(); }
    finally {
      await handle?.close().catch(() => {});
      await unlink(stage).catch(() => {});
    }
  }
  async function clear() {
    if (!file) return;
    try { await unlink(file); }
    catch (error) { if (error.code !== 'ENOENT') throw storageError(); }
  }
  const lease = process.platform === 'win32' && !useFileLease ? createWindowsLease(directory, stem) : createFileLease(directory, stem);
  return {load, save, clear, serialize, lease};
}

export function createPrivateTaskStore(options = {}) {
  const store = encryptedFile(options, 'private-tasks', validateTasks);
  return {
    load:() => store.serialize(() => { store.lease.assert?.(); return store.load(); }),
    save:state => store.serialize(async () => { store.lease.assert?.(); await store.save(state); store.lease.assert?.(); }),
    acquire:() => store.lease.acquire(),
    release:() => store.lease.release()
  };
}

export function createPrivateCredentialStore(options = {}) {
  const store = encryptedFile(options, 'private-credentials', validateCredentials);
  async function exclusive(action) {
    return store.serialize(async () => {
      // Credential transactions are short; another helper may be completing a
      // refresh as the replacement helper starts. Never steal a live lease.
      for (let retry = 0; ; retry++) {
        try { await store.lease.acquire(); break; }
        catch (error) {
          if (error.code !== 'PRIVATE_STORE_LOCKED' || retry >= 30) throw error;
          await new Promise(resolve => setTimeout(resolve, 100));
        }
      }
      try { return await action(); }
      finally { await store.lease.release(); }
    });
  }
  return {
    load:() => store.serialize(store.load),
    update:change => exclusive(async () => {
      const current = await store.load() || {version:1, pages:{}};
      const updated = await change(current);
      if (updated !== undefined && updated !== null) await store.save(updated);
      return updated === undefined || updated === null ? current : updated;
    }),
    clear:() => exclusive(store.clear)
  };
}
