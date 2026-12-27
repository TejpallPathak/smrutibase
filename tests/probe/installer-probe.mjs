// Probe: the installer (B22). When `serve` starts and no superuser exists besides the installer's own
// (__pbinstaller@example.com), PocketBase creates that superuser with a random password, makes a 30-minute auth token
// for it and opens /_/#/pbinstall/<token> in the browser (rundll32 on Windows, open on macOS, xdg-open elsewhere), then
// prints a help text. Creating any other superuser deletes the installer superuser, and its password can't be reset.
// The browser launcher is replaced by a script on a PATH of its own that writes down what it was given, so no browser
// opens. Prints one line per case; run it with pb and sb and diff the outputs.
// Usage: node tests/probe/installer-probe.mjs [pb|sb]
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { logsStored } from '../lib/logs.mjs';
import { exePath, freePort } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const exe = exePath(kind);
const win = process.platform === 'win32';
const work = mkdtempSync(join(tmpdir(), `${kind}-installer-`));
const launcherDir = join(work, 'bin');
const launched = join(launcherDir, 'launched.txt');
mkdirSync(launcherDir);
if (win) {
  writeFileSync(join(launcherDir, 'rundll32.cmd'), '@echo %*>>"%~dp0launched.txt"\r\n');
} else {
  for (const name of ['xdg-open', 'open']) {
    writeFileSync(join(launcherDir, name), '#!/bin/sh\necho "$@" >> "$(dirname "$0")/launched.txt"\n');
    chmodSync(join(launcherDir, name), 0o755);
  }
}
// The servers see only the launcher's folder on their PATH, so the real launcher is never found.
const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => k.toUpperCase() !== 'PATH'));
env.PATH = launcherDir;

const prefix = kind === 'pb' ? 'pb' : 'sb';
const dirs = (data) => [`--dir=${data}`, `--hooksDir=${join(data, `${prefix}_hooks`)}`, `--migrationsDir=${join(data, `${prefix}_migrations`)}`];
let ids = {};
const mask = (s) => {
  for (const [k, v] of Object.entries(ids)) s = s.split(v).join(`<${k}>`);
  return s.split(exe).join('<exe>').replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d/g, '<time>')
    .replace(/127\.0\.0\.1:\d+/g, '<host>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>')
    .replace(/"(created|updated)":"[^"]*"/g, '"$1":"<date>"').replace(/pbc_\d+/g, '<pbc>')
    .replace(/Dashboard: .*/, 'Dashboard: <url>').replace(/^(├─ |└─ |> )/gm, '');
};
const line = (label, value) => console.log(`${mask(label)}: ${mask(typeof value === 'string' ? value : JSON.stringify(value))}`);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const claims = (token) => JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString());

const cli = (data, args) => {
  const r = spawnSync(exe, [...args, ...dirs(data)], { encoding: 'utf8', env, timeout: 60_000 });
  return { code: r.status, out: mask((r.stdout + r.stderr).trim()) };
};

// Starts serve, waits for /api/health, then up to 5 s for the installer's text (or 1.5 s more when none comes).
const serve = async (data) => {
  rmSync(launched, { force: true });
  const port = await freePort();
  const proc = spawn(exe, ['serve', `--http=127.0.0.1:${port}`, '--dev=false', '--automigrate=false', ...dirs(data)], { stdio: ['ignore', 'pipe', 'pipe'], env });
  let stdout = '', stderr = '';
  proc.stdout.setEncoding('utf8').on('data', (d) => (stdout += d));
  proc.stderr.setEncoding('utf8').on('data', (d) => (stderr += d));
  const url = `http://127.0.0.1:${port}`;
  for (let i = 0; ; i++) {
    if (proc.exitCode !== null) throw new Error(`exited (${proc.exitCode}): ${stdout}${stderr}`);
    try { if ((await fetch(url + '/api/health')).ok) break; } catch { /* not yet */ }
    if (i > 1000) throw new Error('not healthy');
    await sleep(20);
  }
  for (let i = 0; i < 250 && !/superuser upsert EMAIL PASS\)?\n/.test(stdout); i++) await sleep(20);
  if (!/superuser upsert/.test(stdout)) await sleep(1500);
  const token = (stdout.match(/pbinstall\/(eyJ[\w-]+\.[\w-]+\.[\w-]+)/) ?? [])[1] ?? '';
  // The launcher runs in the background: give it a moment to write down its arguments.
  for (let i = 0; token && i < 150 && !existsSync(launched); i++) await sleep(20);
  await sleep(100);
  return {
    url, token, stdout: () => stdout, stderr: () => stderr,
    launched: () => (existsSync(launched) ? readFileSync(launched, 'utf8').trim() : ''),
    async stop() {
      const exited = new Promise((r) => proc.once('exit', r));
      proc.kill();
      await Promise.race([exited, sleep(5000)]);
    },
  };
};

const api = async (srv, method, path, body, token) => {
  const h = {};
  if (token) h.authorization = token;
  if (body !== undefined) h['content-type'] = 'application/json';
  const res = await fetch(srv.url + path, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
};
const superusers = async (srv, token) => {
  const r = await api(srv, 'GET', '/api/collections/_superusers/records?sort=email', undefined, token);
  return r.status === 200 ? r.json.items.map((u) => `${u.email} verified=${u.verified}`) : `${r.status} ${JSON.stringify(r.json)}`;
};
// What the server printed after its start banner, and what the launcher was given.
const printed = (label, srv) => {
  const out = srv.stdout().split('\n').filter((l) => !/Server started|REST API|Dashboard/.test(l)).join('\n');
  line(`${label}: printed`, JSON.stringify(mask(out)));
  line(`${label}: stderr`, srv.stderr().trim());
  line(`${label}: launched`, srv.launched());
};

const password = 'p' + randomBytes(18).toString('base64url');
const data1 = join(work, 'data1');
const data2 = join(work, 'data2');
try {
  // ---- 1. a new data folder ----
  let srv = await serve(data1);
  printed('first serve', srv);
  const first = srv.token ? claims(srv.token) : {};
  ids = { ...ids, installer: first.id ?? '-', superusersId: first.collectionId ?? '-' };
  line('first serve: the token', { type: first.type, refreshable: first.refreshable, minutes: Math.round((first.exp - Date.now() / 1000) / 60) });
  line('first serve: the launcher got the printed url', srv.launched().endsWith(srv.stdout().match(/http:\/\/\S+pbinstall\/\S+/)?.[0] ?? '-'));
  line('first serve: superusers with the token', await superusers(srv, srv.token));
  line('first serve: guest list', await superusers(srv));
  const refresh = await api(srv, 'POST', '/api/collections/_superusers/auth-refresh', undefined, srv.token);
  line('first serve: auth-refresh with the token', `${refresh.status} ${JSON.stringify(refresh.status === 200 ? Object.keys(refresh.json) : refresh.json)}`);
  const view = await api(srv, 'GET', `/api/collections/_superusers/records/${first.id}`, undefined, srv.token);
  line('first serve: the installer record', view.status === 200 ? { email: view.json.email, verified: view.json.verified, emailVisibility: view.json.emailVisibility } : view);
  await sleep(300);
  await srv.stop();

  // ---- 2. serve again: the same installer superuser ----
  srv = await serve(data1);
  printed('second serve', srv);
  line('second serve: same installer record', srv.token ? claims(srv.token).id === first.id : 'no token');
  const reset = await api(srv, 'POST', '/api/collections/_superusers/request-password-reset', { email: '__pbinstaller@example.com' });
  line('second serve: password reset for the installer', `${reset.status} ${JSON.stringify(reset.json)}`);
  const created = await api(srv, 'POST', '/api/collections/_superusers/records', { email: 'admin@example.test', password, passwordConfirm: password }, srv.token);
  line('second serve: create a superuser with the token', `${created.status} ${JSON.stringify(created.status === 200 ? { email: created.json.email, verified: created.json.verified } : created.json)}`);
  const signIn = await api(srv, 'POST', '/api/collections/_superusers/auth-with-password', { identity: 'admin@example.test', password });
  const adminToken = signIn.json?.token;
  line('second serve: sign in as the new superuser', signIn.status);
  line('second serve: superusers', await superusers(srv, adminToken));
  line('second serve: the installer token afterwards', await superusers(srv, srv.token));
  await logsStored(srv.url, adminToken);
  const logs = await api(srv, 'GET', `/api/logs?filter=${encodeURIComponent("message~'password' || data.error~'installer'")}&sort=created`, undefined, adminToken);
  line('second serve: logs about the installer', logs.status === 200
    ? logs.json.items.map((l) => `${l.level} ${l.message} ${JSON.stringify(l.data.error ?? '')}`).sort() // the refused email is logged beside its request, in either order
    : logs.status);
  await srv.stop();

  // ---- 3. serve with a superuser: no installer ----
  srv = await serve(data1);
  printed('third serve', srv);
  await srv.stop();

  // ---- 4. the command line: upsert of the installer's email keeps it the installer; another superuser deletes it ----
  srv = await serve(data2);
  const installer2 = srv.token ? claims(srv.token).id : '-';
  ids = { ...ids, installer2 };
  await srv.stop();
  line('cli: upsert the installer email', cli(data2, ['superuser', 'upsert', '__pbinstaller@example.com', password]));
  srv = await serve(data2);
  printed('after the upsert', srv);
  line('after the upsert: same installer record', srv.token ? claims(srv.token).id === installer2 : 'no token');
  const asInstaller = await api(srv, 'POST', '/api/collections/_superusers/auth-with-password', { identity: '__pbinstaller@example.com', password });
  line('after the upsert: sign in as the installer', asInstaller.status);
  await srv.stop();
  line('cli: create another superuser', cli(data2, ['superuser', 'create', 'other@example.test', password]));
  srv = await serve(data2);
  printed('after the create', srv);
  const other = await api(srv, 'POST', '/api/collections/_superusers/auth-with-password', { identity: 'other@example.test', password });
  line('after the create: superusers', await superusers(srv, other.json?.token));
  await srv.stop();
  line('cli: delete the last superuser', cli(data2, ['superuser', 'delete', 'other@example.test']));
} finally {
  for (let i = 0; i < 20; i++) {
    try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await sleep(100); }
  }
}
