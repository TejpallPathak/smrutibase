// --encryptionEnv (TASKS B11): the settings stored in data.db encrypted with the value of an environment variable, as
// PocketBase stores them (AES-256-GCM, the nonce first, in base64). The probe runs commands and the settings API with a
// key, without it, with a wrong one and with one of the wrong length, switches encryption on for an existing data
// folder, and reads the stored value itself with the key. The last part moves the encrypted settings row between
// PocketBase and SmrutiBase, each of which must read the other's. Throwaway folders and random keys only; no key and no
// ciphertext is printed.
//
//   node tests/probe/encryption-probe.mjs pb > pb.txt
//   node tests/probe/encryption-probe.mjs sb > sb.txt      (--restore adds SmrutiBase's restore under another key)
//
// Known difference (2 lines): a stored value too short to hold a nonce ends PocketBase with a Go panic (exit code 2);
// SmrutiBase stops with an error.
import { spawn, spawnSync } from 'node:child_process';
import { createDecipheriv, randomBytes } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { exePath, freePort } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const work = mkdtempSync(join(tmpdir(), `enc-${kind}-`));
const key = randomBytes(16).toString('hex'), other = randomBytes(16).toString('hex'); // 32 characters each
const password = 'p' + randomBytes(18).toString('base64url');
const flags = (data) => [`--dir=${data}`, `--hooksDir=${join(work, 'none')}`, `--migrationsDir=${join(work, 'none')}`, '--dev=false', '--automigrate=false'];
const envOf = (value) => ({ ...process.env, TEST_ENC: value ?? '' });
const mask = (s) => String(s).replaceAll(work, '<w>').replaceAll(work.replaceAll('\\', '\\\\'), '<w>').replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /g, '').trim();
const cli = (data, args, { value, env = true, server = kind } = {}) => {
  const r = spawnSync(exePath(server), [...args, ...flags(data), ...(env ? ['--encryptionEnv=TEST_ENC'] : [])], { encoding: 'utf8', timeout: 60_000, env: envOf(value) });
  return `${r.status} ${JSON.stringify(mask(r.stdout))} ${JSON.stringify(mask(r.stderr))}`;
};
// What is stored: its SQLite type, and whether it is plain JSON or opens with a key.
const row = (data) => { const db = new DatabaseSync(join(data, 'data.db'), { readOnly: true }); try { return db.prepare("SELECT typeof(value) AS t, value AS v, created, updated FROM _params WHERE id = 'settings'").get(); } finally { db.close(); } };
const open = (text, k) => {
  const all = Buffer.from(text, 'base64');
  const d = createDecipheriv('aes-256-gcm', Buffer.from(k), all.subarray(0, 12));
  d.setAuthTag(all.subarray(-16));
  return Buffer.concat([d.update(all.subarray(12, -16)), d.final()]).toString('utf8');
};
const stored = (data) => {
  const r = row(data), text = typeof r.v === 'string' ? r.v : Buffer.from(r.v).toString('utf8');
  const about = (json) => { const s = JSON.parse(json); return `${Object.keys(s).join(',')}; appName ${s.meta.appName}; smtp password ${JSON.stringify(s.smtp.password)}`; };
  if (text.startsWith('{')) return `${r.t}, plain: ${about(text)}`;
  for (const [name, k] of [['the key', key], ['the other key', other]]) try { return `${r.t}, ${/^[A-Za-z0-9+/]+=*$/.test(text) ? 'base64' : 'not base64'}, opens with ${name}: ${about(open(text, k))}`; } catch { /* another key */ }
  return `${r.t}, unreadable`;
};
const serve = async (data, value, fn, { server = kind, extra = [] } = {}) => {
  const port = await freePort(), url = `http://127.0.0.1:${port}`;
  const proc = spawn(exePath(server), ['serve', `--http=127.0.0.1:${port}`, ...flags(data), '--encryptionEnv=TEST_ENC', ...extra], { stdio: ['ignore', 'pipe', 'pipe'], env: envOf(value) });
  let text = '';
  proc.stdout.setEncoding('utf8').on('data', (d) => (text += d));
  proc.stderr.setEncoding('utf8').on('data', (d) => (text += d));
  const closed = new Promise((r) => proc.once('close', r));
  try {
    for (const t = performance.now(); ;) {
      if (proc.exitCode !== null) return `exited ${proc.exitCode}: ${mask(text)}`;
      try { if ((await fetch(url + '/api/health')).ok) break; } catch { /* not yet */ }
      if (performance.now() - t > 20_000) throw new Error('no answer: ' + text);
      await new Promise((r) => setTimeout(r, 25));
    }
    const send = async (method, path, body, token) => {
      const res = await fetch(url + path, { method, headers: { ...(body ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) }, body: body ? JSON.stringify(body) : undefined });
      const t = await res.text();
      return { status: res.status, body: t ? JSON.parse(t) : null };
    };
    const token = (await send('POST', '/api/collections/_superusers/auth-with-password', { identity: 'enc@example.test', password })).body.token;
    return await fn((m, p, b) => send(m, p, b, token));
  } finally {
    if (proc.exitCode === null) proc.kill();
    await closed;
  }
};
const settings = (send) => send('GET', '/api/settings').then((r) => `${r.status} appName ${r.body?.meta?.appName}, smtp host ${r.body?.smtp?.host}, smtp password shown: ${'password' in (r.body?.smtp ?? {})}`);
const create = ['superuser', 'create', 'enc@example.test', password];
const out = (name, value) => console.log(`${name}: ${value}`);

try {
  const a = join(work, 'a');
  out('create with a key', cli(a, create, { value: key }));
  out('stored', stored(a));
  out('serve with the key', await serve(a, key, async (send) => {
    const first = await settings(send);
    const patch = await send('PATCH', '/api/settings', { meta: { appName: 'Enc app' }, smtp: { host: 'mail.example.test', password: 'mail secret' } });
    return `${first} | ${patch.status} | ${await settings(send)}`;
  }));
  out('stored after a save', stored(a));
  const before = row(a).v;
  out('another start with the key', await serve(a, key, settings));
  out('it did not store them again', String(Buffer.compare(Buffer.from(before), Buffer.from(row(a).v)) === 0));
  out('without the variable', cli(a, ['migrate', 'history-sync']));
  out('without the flag', cli(a, ['migrate', 'history-sync'], { value: key, env: false }));
  out('serve without the variable', await serve(a, '', settings));
  out('with another key', cli(a, ['migrate', 'history-sync'], { value: other }));
  for (const [name, k] of [['a short key', 'short'], ['31 characters', key.slice(1)], ['33 characters', key + 'x'], ['16 characters (AES-128)', key.slice(16)], ['24 characters (AES-192)', key.slice(8)], ['32 characters, more bytes', 'é' + key.slice(1)]]) {
    out(`${name}, existing settings`, cli(a, ['migrate', 'history-sync'], { value: k }));
    out(`${name}, a new folder`, cli(join(work, 'k' + k.length + name.length), create, { value: k }));
  }
  out('still readable', await serve(a, key, settings));

  const b = join(work, 'b');
  out('create without a key', cli(b, create));
  out('stored', stored(b));
  out('serve with a key later', await serve(b, key, settings));
  out('stored after that start', stored(b));
  out('a save with the key', await serve(b, key, async (send) => { const r = await send('PATCH', '/api/settings', { meta: { appName: 'Later' } }); return `${r.status} | ${await settings(send)}`; }));
  out('stored after the save', stored(b));

  // the stored value broken by hand
  const broken = (text) => { const db = new DatabaseSync(join(b, 'data.db')); db.prepare("UPDATE _params SET value = ? WHERE id = 'settings'").run(text); db.close(); };
  for (const [name, text] of [['not base64', '***'], ['too short', 'AAAA'], ['empty', ''], ['JSON of another type', '[1]'], ['a changed byte', (() => { const x = Buffer.from(String(row(a).v), 'base64'); x[20] ^= 1; return x.toString('base64'); })()]]) {
    broken(text);
    out(`stored value ${name}, with the key`, cli(b, ['migrate', 'history-sync'], { value: key }).slice(0, 300));
    out(`stored value ${name}, without`, cli(b, ['migrate', 'history-sync']).slice(0, 300));
  }

  // the other server's encrypted settings
  const from = kind === 'pb' ? 'sb' : 'pb', c = join(work, 'c'), d = join(work, 'd');
  cli(c, create, { value: key, server: from });
  await serve(c, key, (send) => send('PATCH', '/api/settings', { meta: { appName: 'Moved' }, smtp: { password: 'moved secret' } }), { server: from });
  cli(d, create, { value: key });
  const moved = row(c).v, db = new DatabaseSync(join(d, 'data.db'));
  db.prepare("UPDATE _params SET value = ? WHERE id = 'settings'").run(moved);
  db.close();
  out('the other server\'s settings row', await serve(d, key, settings));

  // SmrutiBase only (PocketBase restores by restarting, which it can't on Windows): a backup with another key
  if (kind === 'sb' && process.argv.includes('--restore')) {
    const backup = async (send) => {
      const made = await send('POST', '/api/backups', { name: 'enc.zip' });
      return `${made.status}`;
    };
    const e1 = join(work, 'e1'), e2 = join(work, 'e2');
    cli(e1, create, { value: key });
    cli(e2, create, { value: other });
    out('backup under the key', await serve(e1, key, backup));
    mkdirSync(join(e2, 'backups'), { recursive: true });
    copyFileSync(join(e1, 'backups', 'enc.zip'), join(e2, 'backups', 'enc.zip'));
    out('restored under another key', await serve(e2, other, async (send) => {
      const r = await send('POST', '/api/backups/enc.zip/restore');
      await new Promise((x) => setTimeout(x, 1500));
      return `${r.status} ${JSON.stringify(r.body)} | then ${await settings(send)}`;
    }));
    out('restored under its own key', await serve(e1, key, async (send) => {
      await send('PATCH', '/api/settings', { meta: { appName: 'After the backup' } });
      const r = await send('POST', '/api/backups/enc.zip/restore');
      await new Promise((x) => setTimeout(x, 1500));
      return `${r.status} | then ${await settings(send)}`;
    }));
  }
} finally {
  for (let i = 0; i < 20; i++) { try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await new Promise((r) => setTimeout(r, 100)); } }
}
