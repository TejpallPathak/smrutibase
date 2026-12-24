// The migrations suite: the `migrate` command (up, down [n], history-sync, create) and `serve` applying pending
// migrations, the same scenario on PocketBase and SmrutiBase. PocketBase loads tests/migrations/pb_migrations/*.js from
// its migrations folder. SmrutiBase runs twice: as tests/migrations/host, a C# program on the library whose migrations
// do the same (built here first), and as the smrutibase server loading the same .js files (its JavaScript plugin; the
// server must be published first). Each step compares the exit code, stdout and stderr (dates, folders, file extensions
// and timestamps masked), then the state of data.db: the app's rows in _migrations, the mig_* collections and their
// records. A third run compares --automigrate and `migrate collections` on PocketBase and the smrutibase server: a series
// of collection changes through the API, the migration files they write (their whole text, the types reference's folder
// masked), then those files applied to and reverted from a new data folder, and what the declarations file does.
// Usage: node tests/migrations/migrations.mjs [--only=host|js|auto] [--json=out.json]
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { exePath, freePort, label, root } from '../lib/servers.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// Each optional migration, by the name MIG_CASES and this suite use; the .js and .cs files have the same base name.
const CASES = {
  posts: '1700000001_create_posts', seed: '1700000002_seed_posts', nullup: '1700000003_null_up', tags: '1700000004_create_tags',
  late: '1700000005_late_tags', dup: '1700000006_bad_duplicate', record: '1700000007_bad_record', view: '1700000008_bad_view',
  name: '1700000009_bad_name', downfail: '1700000010_down_fails',
};

// js: the server loads the .js files from its migrations folder (PocketBase, and smrutibase with its JavaScript plugin);
// otherwise the C# host gets the cases in MIG_CASES.
async function scenario(kind, { exe = exePath(kind), js = kind === 'pb' } = {}) {
  if (!existsSync(exe)) throw new Error(`${label(kind)} not found at ${exe}`);
  const work = mkdtempSync(join(tmpdir(), `mig-${kind}-`));
  const data = join(work, 'data'), migs = join(work, 'migs'), hooks = join(work, 'hooks'), created = join(work, 'created');
  mkdirSync(hooks);
  // The work folder as written, with "/", and inside Go's %q quotes (each "\" doubled).
  const mask = (s) => (s ?? '')
    .replaceAll(work.replaceAll('\\', '\\\\'), '<w>').replaceAll(work, '<w>').replaceAll(work.replaceAll('\\', '/'), '<w>')
    .replace(/\b\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /g, '<time> ')
    .replace(/\b(17000000\d\d_[a-z_]+)\.(js|cs)\b/g, '$1.<ext>')
    .replace(/\b\d{10}_(add_orders_table|collections_snapshot)\.(js|cs)\b/g, '<stamp>_$1.<ext>');

  // The migrations folder holds the .js files of this step's cases; the C# host gets them in MIG_CASES.
  const setCases = (cases) => {
    rmSync(migs, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
    mkdirSync(migs);
    if (js) for (const c of cases) copyFileSync(join(root, 'tests', 'migrations', 'pb_migrations', `${CASES[c]}.js`), join(migs, `${CASES[c]}.js`));
  };
  const flags = (dir, migrationsDir) => [`--dir=${dir}`, `--migrationsDir=${migrationsDir}`, `--hooksDir=${hooks}`, '--automigrate=false', '--dev=false'];
  const env = (cases) => ({ ...process.env, MIG_CASES: cases.join(',') });

  const cli = (args, { cases = [], stdin = '', dir = data, migrationsDir = migs } = {}) => {
    setCases(cases);
    const r = spawnSync(exe, [...args, ...flags(dir, migrationsDir)], { input: stdin, encoding: 'utf8', env: env(cases), timeout: 60_000 });
    if (r.error) throw r.error;
    return { code: r.status, stdout: mask(r.stdout), stderr: mask(r.stderr) };
  };

  // `serve`: either it fails before listening (its exit code and output), or /api/health answers and it is stopped.
  const serve = async (cases) => {
    setCases(cases);
    const port = await freePort();
    const proc = spawn(exe, ['serve', `--http=127.0.0.1:${port}`, ...flags(data, migs)], { stdio: ['ignore', 'pipe', 'pipe'], env: env(cases) });
    let stdout = '', stderr = '';
    proc.stdout.on('data', (d) => (stdout += d));
    proc.stderr.on('data', (d) => (stderr += d));
    const closed = new Promise((r) => proc.once('close', (code) => r(code)));
    let exitCode = null;
    closed.then((code) => (exitCode = code));
    const started = performance.now();
    for (;;) {
      if (exitCode !== null) return { code: exitCode, stdout: mask(stdout), stderr: mask(stderr) };
      try {
        const res = await fetch(`http://127.0.0.1:${port}/api/health`);
        if (res.ok) {
          proc.kill();
          await closed;
          return { health: res.status };
        }
      } catch { /* not listening yet */ }
      if (performance.now() - started > 30_000) {
        proc.kill();
        await closed;
        throw new Error(`${label(kind)} serve did not answer in 30 s:\n${stdout}${stderr}`);
      }
      await sleep(20);
    }
  };

  // data.db after a step: the app's _migrations rows (16-digit Unix microseconds), the mig_* collections with their
  // fields, and their records without the random id.
  const state = () => {
    const file = join(data, 'data.db');
    if (!existsSync(file)) return 'no data.db';
    const db = new DatabaseSync(file);
    try {
      const migrations = db.prepare("SELECT file, applied FROM _migrations WHERE file LIKE '17000000%' ORDER BY file").all()
        .map((r) => `${mask(r.file)} ${/^\d{16}$/.test(String(r.applied)) ? '<microseconds>' : r.applied}`);
      const collections = {};
      for (const c of db.prepare("SELECT id, name, type, fields FROM _collections WHERE name LIKE 'mig%' ORDER BY name").all()) {
        const records = db.prepare(`SELECT * FROM \`${c.name}\` ORDER BY rowid`).all().map(({ id, ...rest }) => rest);
        collections[c.name] = { id: c.id, type: c.type, fields: JSON.parse(c.fields).map((f) => `${f.id} ${f.name} ${f.type}`), records };
      }
      const table = db.prepare("SELECT sql FROM sqlite_schema WHERE name = '_migrations'").get()?.sql ?? 'missing';
      return { table, migrations, collections };
    } finally {
      db.close();
    }
  };

  const results = [];
  const step = async (name, fn) => {
    let out;
    try { out = { ...(await fn()), state: state() }; }
    catch (err) { out = { exception: String(err?.stack ?? err) }; }
    results.push({ name, out });
  };

  try {
    const base = ['posts', 'seed', 'nullup', 'tags'];
    const three = ['posts', 'seed', 'nullup'];
    const password = 'p' + randomBytes(18).toString('base64url');
    await step('superuser create: the bootstrap applies no app migration', () => cli(['superuser', 'create', 'admin@example.test', password], { cases: base }));
    await step('migrate with no argument applies the pending ones', () => cli(['migrate'], { cases: base }));
    await step('migrate up: nothing new', () => cli(['migrate', 'up'], { cases: base }));
    await step('down, answer n', () => cli(['migrate', 'down'], { cases: base, stdin: 'n\n' }));
    await step('down, empty answer (the default is no)', () => cli(['migrate', 'down'], { cases: base, stdin: '\n' }));
    await step('down, no input at all', () => cli(['migrate', 'down'], { cases: base }));
    await step('down, answer "maybe" then "Y"', () => cli(['migrate', 'down'], { cases: base, stdin: 'maybe\nY\n' }));
    // Counts read as spf13/cast reads them; all within the 3 applied app migrations (PocketBase's list also holds its
    // 8 system migrations, which a larger count would reach; SmrutiBase has none yet).
    for (const n of ['2.0', '0x1', '02', '0o2', '0b11', ' 1', '+1', '2.5', '.5', '1e1', 'abc', '0', '']) {
      await step(`down ${JSON.stringify(n)}, answer n`, () => cli(['migrate', 'down', n], { cases: base, stdin: 'n\n' }));
    }
    await step('down 1 with an extra argument, answer no', () => cli(['migrate', 'down', '1', 'extra'], { cases: base, stdin: 'no\n' }));
    await step('down 2, answer yes', () => cli(['migrate', 'down', '2'], { cases: base, stdin: 'yes\n' }));
    await step('down abc (0), answer y: nothing to revert', () => cli(['migrate', 'down', 'abc'], { cases: base, stdin: 'y\n' }));
    await step('up: the reverted ones run again (a second seed record)', () => cli(['migrate', 'up'], { cases: base }));
    await step('history-sync without the tags migration', () => cli(['migrate', 'history-sync'], { cases: three }));
    await step('up with the tags migration back: its collection exists', () => cli(['migrate', 'up'], { cases: base }));
    await step('unknown command', () => cli(['migrate', 'nope'], { cases: three }));
    await step('up: a good and a failing migration, all rolled back', () => cli(['migrate', 'up'], { cases: [...three, 'late', 'dup'] }));
    await step('serve with a failing migration stops before listening', () => serve([...three, 'late', 'dup']));
    await step('serve applies a pending migration before listening', () => serve([...three, 'late']));
    await step('up: an invalid record', () => cli(['migrate', 'up'], { cases: [...three, 'late', 'record'] }));
    await step('up: an invalid view', () => cli(['migrate', 'up'], { cases: [...three, 'late', 'view'] }));
    await step('up: an invalid collection name', () => cli(['migrate', 'up'], { cases: [...three, 'late', 'name'] }));
    await step('up: a migration whose down fails', () => cli(['migrate', 'up'], { cases: [...three, 'late', 'downfail'] }));
    await step('down: the revert fails and nothing changes', () => cli(['migrate', 'down'], { cases: [...three, 'late', 'downfail'], stdin: 'y\n' }));
    await step('down after it is gone from the list: nothing listed', () => cli(['migrate', 'down'], { cases: [...three, 'late'], stdin: 'n\n' }));

    const listing = () => (existsSync(created)
      ? readdirSync(created).map((f) => `${mask(f)} ${readFileSync(join(created, f), 'utf8').includes('\r') ? 'CRLF' : 'LF'}`)
      : 'no folder');
    await step('create without a name', () => cli(['migrate', 'create'], { cases: three, migrationsDir: created }));
    await step('create, answer n', async () => ({ ...cli(['migrate', 'create', 'Add Orders Table'], { cases: three, stdin: 'n\n', migrationsDir: created }), files: listing() }));
    await step('create, answer y', async () => ({ ...cli(['migrate', 'create', 'Add Orders Table'], { cases: three, stdin: 'y\n', migrationsDir: created }), files: listing() }));
    // the file's text differs by language (a C# snapshot is C#); the automigrate run compares the JavaScript one
    await step('collections, answer n', async () => ({ ...cli(['migrate', 'collections'], { cases: three, stdin: 'n\n', migrationsDir: join(work, 'snap') }), folder: existsSync(join(work, 'snap')) }));
    await step('collections, answer y', async () => ({ ...cli(['migrate', 'collections'], { cases: three, stdin: 'y\n', migrationsDir: join(work, 'snap') }), files: readdirSync(join(work, 'snap')).map(mask) }));
    const helpData = join(work, 'help-data');
    await step('migrate --help opens no data folder', async () => {
      const r = cli(['migrate', '--help'], { cases: three, dir: helpData });
      return { code: r.code, dataFolder: existsSync(helpData) };
    });
  } finally {
    for (let i = 0; i < 20; i++) {
      try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await sleep(100); }
    }
  }
  return results;
}

// ---- --automigrate and `migrate collections`: what they write, and that it works ----
async function automigrate(kind) {
  const work = mkdtempSync(join(tmpdir(), `automig-${kind}-`));
  const data = join(work, 'data'), migs = join(work, 'migs'), hooks = join(work, 'hooks');
  mkdirSync(hooks);
  writeFileSync(join(hooks, 'empty.pb.js'), '');
  writeFileSync(join(hooks, 'kept.pb.js'), '// mine\n');
  const mask = (s) => (s ?? '')
    .replaceAll(work.replaceAll('\\', '\\\\'), '<w>').replaceAll(work, '<w>').replaceAll(work.replaceAll('\\', '/'), '<w>')
    .replace(/\b\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /g, '<time> ').replace(/\b\d{10}_/g, '<stamp>_').replace(/\.\.\/[ps]b_data\/types/g, '../<data>/types')
    .replace(/_clone_\w{4}/g, '_clone_<id>'); // a view field's id is random
  const args = (dir, migrationsDir) => [`--dir=${dir}`, `--migrationsDir=${migrationsDir}`, `--hooksDir=${hooks}`, '--dev=false'];
  const cli = (command, { stdin = '', dir = data, migrationsDir = migs } = {}) => {
    const r = spawnSync(exePath(kind), [...command, ...args(dir, migrationsDir)], { input: stdin, encoding: 'utf8', timeout: 60_000 });
    if (r.error) throw r.error;
    return { code: r.status, stdout: mask(r.stdout), stderr: mask(r.stderr) };
  };
  // the collections a script or the API made, without dates and secrets, and the applied migrations
  const state = (dir) => {
    const db = new DatabaseSync(join(dir, 'data.db'));
    try {
      const rows = db.prepare('SELECT * FROM _collections WHERE system = 0 ORDER BY name').all().map(({ created, updated, ...c }) => ({
        ...c, fields: JSON.parse(mask(c.fields)), indexes: JSON.parse(c.indexes), options: JSON.parse(c.options.replace(/"secret":"[^"]{50}"/g, '"secret":"<secret>"')) }));
      const applied = db.prepare("SELECT file, applied FROM _migrations WHERE file NOT LIKE '%.go' ORDER BY file").all().map((m) => `${mask(m.file)} ${/^\d{16}$/.test(String(m.applied)) ? '<microseconds>' : m.applied}`);
      return { collections: rows, applied };
    } finally {
      db.close();
    }
  };
  const results = [];
  const step = async (name, fn) => {
    let out;
    try { out = await fn(); } catch (err) { out = { exception: String(err?.stack ?? err) }; }
    results.push({ name, out });
  };
  let server;
  const stop = async () => {
    if (!server) return;
    const closed = new Promise((r) => server.once('close', r));
    server.kill();
    await closed;
    server = null;
  };
  try {
    const password = 'p' + randomBytes(18).toString('base64url');
    await step('superuser create writes types.d.ts; an empty hooks file gets a reference to it', () => {
      const out = cli(['superuser', 'create', 'admin@example.test', password]);
      const types = readFileSync(join(data, 'types.d.ts'), 'utf8');
      return { ...out, stamp: /^\/\/ [0-9a-f]{10}\n\/\/ GENERATED CODE/.test(types), declares: ['declare var $app: PocketBase', 'declare function routerAdd(', 'declare namespace $dbx'].map((d) => types.includes(d)),
        empty: readFileSync(join(hooks, 'empty.pb.js'), 'utf8'), kept: readFileSync(join(hooks, 'kept.pb.js'), 'utf8') };
    });
    await step('types.d.ts: another version is replaced, this version is left alone', () => {
      const file = join(data, 'types.d.ts'), text = readFileSync(file, 'utf8');
      const run = (content) => { writeFileSync(file, content); cli(['migrate', 'history-sync']); return readFileSync(file, 'utf8'); };
      return { older: run('// 0000000000\nold') === text, short: run('x') === text, same: run(text.slice(0, 13) + '\nmine') === text.slice(0, 13) + '\nmine' };
    });

    const port = await freePort();
    let printed = '';
    server = spawn(exePath(kind), ['serve', `--http=127.0.0.1:${port}`, ...args(data, migs)], { stdio: ['ignore', 'pipe', 'pipe'] });
    server.stdout.on('data', (d) => (printed += d));
    server.stderr.on('data', (d) => (printed += d));
    const url = `http://127.0.0.1:${port}`;
    for (const t = performance.now(); ;) {
      try { if ((await fetch(url + '/api/health')).ok) break; } catch { /* not listening yet */ }
      if (performance.now() - t > 30_000) throw new Error(`${label(kind)} did not answer in 30 s:\n${printed}`);
      await sleep(20);
    }
    const send = async (method, path, body, token) => {
      const res = await fetch(url + path, { method, headers: { ...(body ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) }, body: body ? JSON.stringify(body) : undefined });
      const text = await res.text();
      return { status: res.status, body: text ? JSON.parse(text) : null };
    };
    const token = (await send('POST', '/api/collections/_superusers/auth-with-password', { identity: 'admin@example.test', password })).body.token;
    // One change, and the files it wrote. Two files of one second and name would be the same file, so each waits for the next second.
    let known = new Set();
    const change = (name, method, path, body) => step(name, async () => {
      await sleep(1010 - (Date.now() % 1000));
      const res = await send(method, path, body, token);
      await sleep(200); // SmrutiBase answers before the file is written; Go sends a small answer when the handler ends
      const files = existsSync(migs) ? readdirSync(migs).filter((f) => !known.has(f)) : [];
      files.forEach((f) => known.add(f));
      return { status: res.status, files: files.map((f) => ({ name: mask(f), text: mask(readFileSync(join(migs, f), 'utf8')) })) };
    });
    const field = async (collection, name) => (await send('GET', `/api/collections/${collection}`, null, token)).body.fields.find((f) => f.name === name);
    await change('create a base collection', 'POST', '/api/collections', { id: 'autoposts000001', name: 'posts', type: 'base', listRule: "@request.auth.id != '' && title != \"<b> & 'c'\"", viewRule: '',
      indexes: ['CREATE UNIQUE INDEX `idx_posts_title` ON `posts` (`title`)'], fields: [
        { name: 'title', type: 'text', max: 200, pattern: '^[a-zé\\d "]+$' }, { name: 'n', type: 'number', min: -1.5, max: 1e21, onlyInt: false }, { name: 'tags', type: 'select', values: ['a', 'é', '`b`'], maxSelect: 2 },
        { name: 'owner', type: 'relation', collectionId: '_pb_users_auth_', cascadeDelete: true, maxSelect: 1 }, { name: 'docs', type: 'file', maxSelect: 3, mimeTypes: ['image/png'], thumbs: ['10x10'] },
        { name: 'at', type: 'date', min: '2024-01-02 03:04:05.000Z' }, { name: 'data', type: 'json' }, { name: 'made', type: 'autodate', onCreate: true }] });
    await change('create an auth collection (its OAuth2 providers stay out of the file)', 'POST', '/api/collections', { id: 'automembers0001', name: 'members', type: 'auth', authRule: 'verified = true',
      oauth2: { enabled: true, mappedFields: { name: 'nick' }, providers: [{ name: 'github', clientId: 'id', clientSecret: 'do-not-write-this' }] }, fields: [{ name: 'nick', type: 'text' }, { name: 'created', type: 'autodate', onCreate: true }] });
    await change('create a view', 'POST', '/api/collections', { id: 'autoview0000001', name: 'titles', type: 'view', viewQuery: 'SELECT id, nick FROM members' });
    await change('update rules, the name and an index', 'PATCH', '/api/collections/posts', { name: 'articles', listRule: null, createRule: 'n > 1', indexes: ['CREATE INDEX `idx_n` ON `posts` (`n`)'] });
    const title = await field('articles', 'title');
    const kept = (await send('GET', '/api/collections/articles', null, token)).body.fields.filter((f) => !['title', 'n', 'docs'].includes(f.name));
    await change('remove, add and change fields', 'PATCH', '/api/collections/articles', { createRule: null, indexes: [], fields: [...kept, { ...title, name: 'headline', max: 0 }, { name: 'note', type: 'editor' }] });
    await change('no change writes nothing', 'PATCH', '/api/collections/articles', { name: 'articles' });
    const now = (await send('GET', '/api/collections/articles', null, token)).body.fields;
    await change('a new order of the fields alone writes nothing', 'PATCH', '/api/collections/articles', { fields: [now[0], ...now.slice(1).reverse()] });
    await change('auth options: only the changed keys', 'PATCH', '/api/collections/members', { otp: { enabled: true, length: 6 }, authToken: { duration: 3600 }, passwordAuth: { identityFields: ['email'] } });
    await change('a view\'s query', 'PATCH', '/api/collections/titles', { viewQuery: 'SELECT id, nick, created FROM members' });
    await change('a refused change writes nothing', 'PATCH', '/api/collections/articles', { listRule: 'nope = 1' });
    await change('a name that ends with test', 'POST', '/api/collections', { id: 'automytest00001', name: 'mytest', type: 'base', fields: [] });
    await change('delete it', 'DELETE', '/api/collections/mytest');
    await change('an import writes nothing', 'PUT', '/api/collections/import', { collections: [{ id: 'autoimport00001', name: 'imported', type: 'base', fields: [] }], deleteMissing: false });
    await stop();
    await step('the database after them', () => state(data));
    await step('migrate up: they are applied already', () => cli(['migrate', 'up']));

    const copy = join(work, 'copy');
    await step('a new data folder: the files applied', () => ({ ...cli(['migrate', 'up'], { dir: copy }), state: state(copy) }));
    await step('and all of them reverted', () => ({ ...cli(['migrate', 'down', String(known.size)], { dir: copy, stdin: 'y\n' }), state: state(copy) }));

    const snap = join(work, 'snap'), restored = join(work, 'restored');
    await step('migrate collections: a snapshot of every collection', () => {
      const out = cli(['migrate', 'collections'], { stdin: 'y\n', migrationsDir: snap });
      return { ...out, files: readdirSync(snap).map((f) => ({ name: mask(f), text: mask(readFileSync(join(snap, f), 'utf8')) })) };
    });
    await step('the snapshot applied to a new data folder', () => ({ ...cli(['migrate', 'up'], { dir: restored, migrationsDir: snap }), state: state(restored) }));
  } finally {
    await stop();
    for (let i = 0; i < 20; i++) {
      try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await sleep(100); }
    }
  }
  return results;
}

const only = process.argv.find((a) => a.startsWith('--only='))?.slice(7);
const serverExe = exePath('sb'); // the published smrutibase server (SMRUTIBASE_EXE overrides it)
const hostExe = join(root, 'tests', 'migrations', 'host', 'bin', 'Release', 'net11.0', 'migrationshost' + (process.platform === 'win32' ? '.exe' : ''));
if (!only || only === 'host') {
  const build = spawnSync('dotnet', ['build', join(root, 'tests', 'migrations', 'host'), '-c', 'Release', '-v', 'q', '-nologo'], { encoding: 'utf8' });
  if (build.status !== 0) throw new Error(`building tests/migrations/host failed:\n${build.stdout}${build.stderr}`);
}

// each scenario has folders and ports of its own, so they run at the same time
const wanted = (name) => !only || only === name;
const [pb, host, js, autoPb, autoSb] = await Promise.all([
  wanted('host') || wanted('js') ? scenario('pb') : null,
  wanted('host') ? scenario('sb', { exe: hostExe, js: false }) : null,
  wanted('js') ? scenario('sb', { exe: serverExe, js: true }) : null,
  wanted('auto') ? automigrate('pb') : null,
  wanted('auto') ? automigrate('sb') : null,
]);
const runs = [];
if (host) runs.push({ title: 'C# migrations (tests/migrations/host)', pb, rows: host });
if (js) runs.push({ title: 'the same .js files on the smrutibase server', pb, rows: js });
if (autoSb) runs.push({ title: '--automigrate and migrate collections on the smrutibase server', pb: autoPb, rows: autoSb });

const report = [];
let failed = false;
for (const run of runs) {
  const rows = run.pb.map((p, i) => ({ name: p.name, same: JSON.stringify(p.out) === JSON.stringify(run.rows[i]?.out), pb: p.out, sb: run.rows[i]?.out }));
  console.log(`\n## PocketBase vs ${run.title}\n\n| Step | Result |\n|---|---|`);
  for (const r of rows) console.log(`| ${r.name} | ${r.same ? 'identical' : 'DIFFERENT'} |`);
  for (const r of rows.filter((x) => !x.same)) {
    console.log(`\n--- ${r.name}\nPocketBase: ${JSON.stringify(r.pb, null, 2)}\nSmrutiBase: ${JSON.stringify(r.sb, null, 2)}`);
  }
  const ok = rows.filter((x) => x.same).length;
  if (ok !== rows.length) failed = true;
  console.log(`\nIdentical: ${ok}/${rows.length} (${run.title})`);
  report.push({ title: run.title, rows });
}
console.log('');
const jsonArg = process.argv.find((a) => a.startsWith('--json='));
if (jsonArg) writeFileSync(jsonArg.slice(7), JSON.stringify(report, null, 2));
process.exit(failed ? 1 : 0);
