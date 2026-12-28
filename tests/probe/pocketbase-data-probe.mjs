// Probe: moving an app from PocketBase to SmrutiBase, with everything in it (B67). An app with every kind of collection,
// field, rule and setting (tests/lib/app-data.mjs) comes from three PocketBase versions: the pinned one, filled here, and
// stored backups of 0.36 and 0.23, the first version with today's tables. Each backup is
//   - opened as a data folder by the pinned PocketBase, which converts older data: the reference
//   - restored into a running SmrutiBase, and
//   - opened as a data folder by SmrutiBase.
// Then the same requests go to all three, reads first and then changes of the data and of the collections, and every
// answer must be the reference's. At the end the databases have the same schema, and PocketBase opens SmrutiBase's folder.
// Data of PocketBase 0.22 and older is refused and stays as it is.
//
// Usage: node tests/probe/pocketbase-data-probe.mjs
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { addForeignIndexes, fillApp, userPassword } from '../lib/app-data.mjs';
import { decodePng } from '../lib/png.mjs';
import { exePath, freePort, root, startServer } from '../lib/servers.mjs';
import { zipFiles, zipOf } from '../lib/zip.mjs';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';

const results = [];
const check = (name, ok, detail = '') => {
  results.push(ok);
  console.log((ok ? 'ok   ' : 'FAIL ') + name + (ok ? '' : '\n     ' + detail));
};
const scratch = mkdtempSync(join(tmpdir(), 'pb-data-'));
const running = new Set();
const email = 'admin@example.com', password = 'p' + randomBytes(18).toString('base64url');

/** Opens a data folder with one of the two programs; null when it ends instead of starting. */
async function open(kind, dir) {
  const port = await freePort(), url = `http://127.0.0.1:${port}`;
  const proc = spawn(exePath(kind), ['serve', `--http=127.0.0.1:${port}`, `--dir=${dir}`, `--hooksDir=${join(dir, 'none')}`, `--migrationsDir=${join(dir, 'none')}`, '--automigrate=false', '--dev=false'], { stdio: ['ignore', 'pipe', 'pipe'] });
  let log = '';
  for (const s of [proc.stdout, proc.stderr]) s.setEncoding('utf8').on('data', (d) => { log += d; });
  const ended = new Promise((r) => proc.once('close', r));
  const server = { url, dir, log: () => log, stop: () => { running.delete(server); proc.kill(); return ended; } };
  running.add(server);
  for (let i = 0; i < 600; i++) {
    try { if ((await fetch(url + '/api/health')).ok) return server; } catch { /* not listening yet */ }
    if (proc.exitCode !== null) { await ended; running.delete(server); return { ...server, url: null }; }
    await new Promise((r) => setTimeout(r, 50));
  }
  throw new Error(`${kind} did not start: ${log}`);
}
const signIn = async (url) => {
  const su = new PocketBase(url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(email, password);
  return su;
};
const unzip = (files, dir) => {
  for (const [name, content] of files) {
    mkdirSync(dirname(join(dir, name)), { recursive: true });
    writeFileSync(join(dir, name), content);
  }
  return dir;
};
const editDb = (bytes, work) => {
  const path = join(scratch, `edit-${results.length}-${randomBytes(4).toString('hex')}.db`);
  writeFileSync(path, bytes);
  const db = new DatabaseSync(path);
  try { work(db); } finally { db.close(); }
  return readFileSync(path);
};

// Go writes the fields that ?fields= picks in random order, and so the indexes that its migration adds to a list (the
// ext_ ones of app-data.mjs); a view's fields get random ids at every save, and a sign-in or a save stamps its own time.
const plain = (x) => {
  if (Array.isArray(x)) {
    const added = x.filter((v) => /^CREATE (UNIQUE )?INDEX `ext_/.test(v));
    return [...x.filter((v) => !added.includes(v)), ...added.sort()].map(plain);
  }
  if (!x || typeof x !== 'object') return typeof x === 'string' ? x.replace(/^_clone_\w{4}$/, '_clone_') : x;
  const stamped = x.collectionName === '_authOrigins' || x.indexes;
  return Object.fromEntries(Object.keys(x).sort().map((k) => [k, k === 'updated' && stamped ? '<now>' : plain(x[k])]));
};
const get = (path, auth) => async (url, su) => {
  const res = await fetch(url + path, { headers: auth ? { authorization: auth === 'superuser' ? su.authStore.token : auth } : {} });
  const type = res.headers.get('content-type') ?? '', body = Buffer.from(await res.arrayBuffer());
  // a thumb is compressed by each program in its own way: its pixels are the same
  if (type === 'image/png') { const { width, height, pixels } = decodePng(body); return [res.status, type, width, height, Buffer.from(pixels).toString('base64')]; }
  return [res.status, type, type.includes('json') ? plain(JSON.parse(body.toString())) : body.toString('base64')];
};

async function move(version, files) {
  const [ref, folder, target] = await Promise.all([open('pb', unzip(files, join(scratch, version, 'ref'))), open('sb', unzip(files, join(scratch, version, 'folder'))), startServer('sb')]);
  const lines = [], differ = [];
  let same = 0;
  try {
    const before = new PocketBase(target.url);
    await before.collection('_superusers').authWithPassword(target.email, target.password);
    const form = new FormData();
    form.append('file', new File([zipOf(files)], 'pb_backup.zip', { type: 'application/zip' }));
    await before.backups.upload(form);
    await before.backups.restore('pb_backup.zip');

    const servers = [['PocketBase', ref.url], ['restored', target.url], ['opened', folder.url]];
    const clients = await Promise.all(servers.map(([, url]) => signIn(url)));
    const compare = async (what, ask) => {
      const answers = [];
      for (const [i, [, url]] of servers.entries()) {
        try { answers.push(JSON.stringify(plain(await ask(url, clients[i])))); }
        catch (e) { answers.push(`${e.status} ${JSON.stringify(plain(e.response ?? String(e)))}`); }
      }
      for (const i of [1, 2]) {
        if (answers[i] === answers[0]) { same++; continue; }
        let at = 0;
        while (answers[i][at] === answers[0][at]) at++;
        differ.push(`${what} (${servers[i][0]}): PocketBase ...${answers[0].slice(Math.max(0, at - 40), at + 120)}... SmrutiBase ...${answers[i].slice(Math.max(0, at - 40), at + 120)}...`);
      }
    };
    const member = new PocketBase(ref.url);
    const { token } = await member.collection('Members').authWithPassword('u1@example.com', userPassword);

    await compare('collections', get('/api/collections?perPage=500&sort=id', 'superuser'));
    await compare('settings', get('/api/settings', 'superuser'));
    await compare('crons', get('/api/crons', 'superuser'));
    await compare('auth methods', get('/api/collections/Members/auth-methods'));
    const stored = await clients[0].logs.getList(1, 1, { sort: 'created' });
    await compare('the oldest log entry', get(`/api/logs/${stored.items[0].id}`, 'superuser'));
    for (const c of await clients[0].collections.getFullList())
      for (const [who, auth] of [['superuser', 'superuser'], ['a user', token], ['a guest', null]])
        await compare(`${c.name} for ${who}`, get(`/api/collections/${c.name}/records?perPage=500${c.type === 'view' ? '' : '&sort=id'}&expand=r1,r2,fav`, auth));
    for (const [collection, query] of [['docs', 'filter=(n>1)'], ['docs', 'filter=(j.a.b.1>1)'], ['docs', "filter=(r1.name~'e')"], ['tags', 'filter=(docs_via_r1.n>0)'], ['docs', 'sort=-n,t'],
      ['docs', 'filter=(d>"2000-01-01")'], ['docs', 'fields=id,t:excerpt(5)'], ['docs', "filter=(s2:each='a')"], ['docs', 'filter=(s2:length>1)'], ['docs', 'filter=(geoDistance(g.lon,g.lat,10,0)<500)']])
      await compare(`${collection}?${query}`, get(`/api/collections/${collection}/records?${encodeURI(query)}`, 'superuser'));

    const docs = await clients[0].collection('docs').getFullList();
    for (const r of docs)
      for (const name of [r.f1, ...r.f2].filter(Boolean)) {
        await compare(`file ${name}`, get(`/api/files/docs/${r.id}/${name}`));
        await compare(`thumb of ${name}`, get(`/api/files/docs/${r.id}/${name}?thumb=20x20`));
      }
    const guarded = docs.find((r) => r.f2.length > 0);
    await compare('a protected file', async (url, su) => (await fetch(`${url}/api/files/docs/${guarded.id}/${guarded.f2[0]}?token=${await su.files.getToken()}`)).text());

    await compare("a user's old token", async (url) => (await fetch(`${url}/api/collections/Members/auth-refresh`, { method: 'POST', headers: { authorization: token } })).status);
    for (const [nick, pass] of [['u1', userPassword], ['u2', userPassword], ['u1', 'another-password']])
      await compare(`${nick} signs in${pass === userPassword ? '' : ' with a wrong password'}`, async (url) => {
        const { record } = await new PocketBase(url).collection('Members').authWithPassword(`${nick}@example.com`, pass);
        return record;
      });

    // the app goes on: records, relations, then the collection itself
    const tags = await clients[0].collection('tags').getFullList({ sort: 'name' });
    await compare('every record updated', async (url, su) => {
      const out = [];
      for (const r of docs) {
        const { updated, ...rest } = await su.collection('docs').update(r.id, { 'n+': 1, 's2+': 'b', 'r2-': tags[0].id, t: r.t + '!' });
        out.push(rest, updated > r.updated);
      }
      return out;
    });
    await compare('a refused update', (url, su) => su.collection('docs').update(docs[0].id, { em: 'nope', s1: 'zz', i: 1.5 }));
    await compare('a second tag of the same name', (url, su) => su.collection('tags').create({ name: 'RED' }));
    await compare('a deleted tag', async (url, su) => {
      await su.collection('tags').delete(tags[1].id);
      return su.collection('docs').getFullList({ sort: 'id', fields: 'id,r1,r2' });
    });
    await compare('a changed collection', async (url, su) => {
      const c = await su.collections.getOne('docs');
      c.fields.find((x) => x.name === 't').name = 'title';
      const fields = [...c.fields.filter((x) => x.name !== 'u'), { id: 'number123', name: 'extra', type: 'number' }];
      const views = await su.collections.getFullList({ filter: "type = 'view'" });
      for (const v of views) await su.collections.delete(v.id); // they read the renamed field
      return su.collections.update('docs', { fields, indexes: ['CREATE INDEX `idx_docs_t` ON `docs` (`title`)'] });
    });
    await compare('its records', get('/api/collections/docs/records?perPage=500&sort=id&fields=id,title,extra', 'superuser'));
    await compare('an import of every collection', async (url, su) => su.collections.import(await su.collections.getFullList(), false));
    lines.push([`${version}: all ${same + differ.length} answers are PocketBase's`, differ.length === 0, `${differ.length} differ:\n       ` + differ.slice(0, 8).join('\n       ')]);
  } finally {
    await Promise.all([ref.stop(), folder.stop()]);
  }

  const look = (dir) => {
    const db = new DatabaseSync(join(dir, 'data.db'));
    try {
      return {
        schema: db.prepare("SELECT type, name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name").all().map((r) => `${r.type} ${r.name} ${r.sql}`).join('\n'),
        migrations: db.prepare('SELECT file FROM _migrations ORDER BY file').all().map((r) => r.file).join(' '),
        intact: db.prepare('PRAGMA integrity_check').all().map((r) => r.integrity_check).join(' '),
      };
    } finally { db.close(); }
  };
  const [expected, actual] = [look(ref.dir), look(folder.dir)];
  lines.push([`${version}: the database has PocketBase's schema and migrations`, JSON.stringify(actual) === JSON.stringify(expected) && actual.intact === 'ok', `${JSON.stringify(actual).slice(0, 1500)}\n     ${JSON.stringify(expected).slice(0, 1500)}`]);
  await target.stop();

  // and back: PocketBase goes on with the folder that SmrutiBase changed
  const back = await open('pb', folder.dir);
  const again = await open('pb', ref.dir);
  const answers = [];
  for (const s of [again, back]) {
    if (!s.url) { answers.push(s.log()); continue; }
    const su = await signIn(s.url);
    answers.push(JSON.stringify([await get('/api/collections?perPage=500&sort=id', 'superuser')(s.url, su), (await get('/api/collections/docs/records?perPage=500&sort=id&fields=id,title,extra,r2,j', 'superuser')(s.url, su))]));
    await s.stop();
  }
  lines.push([`${version}: PocketBase opens the folder again`, !!back.url && answers[0] === answers[1], answers.map((a) => a.slice(0, 600)).join('\n     ')]);
  return lines;
}

try {
  // The stored backups have a superuser with a password that nobody knows: it gets this run's.
  const source = await startServer('pb');
  const su = new PocketBase(source.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(source.email, source.password);
  await fillApp(su);
  await su.collection('_superusers').create({ email, password, passwordConfirm: password });
  await signIn(source.url); // from a known device: the sign-ins after the move store no new one
  await su.backups.create('backup.zip');
  const current = zipFiles(Buffer.from(await (await fetch(`${source.url}/api/backups/backup.zip?token=${await su.files.getToken()}`)).arrayBuffer())).filter(([n]) => n !== 'types.d.ts');
  await source.stop();
  let known;
  editDb(current.find(([n]) => n === 'data.db')[1], (db) => { known = db.prepare('SELECT password, tokenKey FROM _superusers WHERE email = ?').get(email); });
  const version = readFileSync(join(root, 'tools', 'POCKETBASE_VERSION'), 'utf8').trim();
  const withDb = (files, work) => files.map(([n, content]) => [n, n === 'data.db' ? editDb(content, work) : content]);
  const old = (v) => withDb(zipFiles(readFileSync(join(root, 'tests', 'lib', 'pocketbase-data', `${v}.zip`))), (db) => {
    db.prepare('UPDATE _superusers SET email = ?, password = ?, tokenKey = ?').run(email, known.password, known.tokenKey);
  });
  const moved = await Promise.all([move(version, withDb(current, addForeignIndexes)), move('0.36.0', old('0.36.0')), move('0.23.0', old('0.23.0'))]);
  for (const line of moved.flat()) check(...line);

  // PocketBase 0.22: the tables have the same names and other columns.
  const dir = join(scratch, '0.22');
  mkdirSync(dir);
  const db = new DatabaseSync(join(dir, 'data.db'));
  db.exec("CREATE TABLE _admins (id TEXT PRIMARY KEY NOT NULL, email TEXT); CREATE TABLE _params (id TEXT PRIMARY KEY NOT NULL, key TEXT, value JSON, created TEXT, updated TEXT);"
    + " CREATE TABLE _collections (id TEXT PRIMARY KEY NOT NULL, system BOOLEAN, type TEXT, name TEXT, schema JSON, indexes JSON, listRule TEXT, options JSON, created TEXT, updated TEXT);"
    + " INSERT INTO _collections VALUES ('a', 0, 'base', 'posts', '[]', '[]', NULL, '{}', '', '')");
  db.close();
  const bytes = readFileSync(join(dir, 'data.db'));
  const before = join(scratch, '0.22-copy');
  cpSync(dir, before, { recursive: true });
  const refused = await open('sb', dir);
  check('a data folder of PocketBase 0.22 is refused, with the way out', !refused.url && refused.log().includes('the data is from PocketBase 0.22 or older: start a current PocketBase with it once, which converts it'), refused.log());
  const tables = (path) => { const d = new DatabaseSync(path); try { return JSON.stringify([d.prepare('SELECT sql FROM sqlite_schema ORDER BY name').all(), d.prepare('SELECT * FROM _collections').all()]); } finally { d.close(); } };
  check('and stays as it was', tables(join(dir, 'data.db')) === tables(join(before, 'data.db')));
  const cli = spawnSync(exePath('sb'), ['superuser', 'create', email, password, `--dir=${dir}`], { encoding: 'utf8' });
  check('also for the command line', cli.status !== 0 && /PocketBase 0\.22 or older/.test(cli.stderr + cli.stdout), `${cli.status} ${cli.stderr}${cli.stdout}`);
  const target = await startServer('sb');
  const admin = new PocketBase(target.url);
  await admin.collection('_superusers').authWithPassword(target.email, target.password);
  const form = new FormData();
  form.append('file', new File([zipOf([['data.db', bytes]])], 'old.zip', { type: 'application/zip' }));
  await admin.backups.upload(form);
  const answer = await admin.backups.restore('old.zip').then(() => 'restored', (e) => `${e.status} ${e.response.message}`);
  check('so is its backup', answer === '400 The backup is from PocketBase 0.22 or older. Start a current PocketBase with its data once, then make a new backup there.', answer);
  check('and the server goes on', (await admin.collections.getFullList()).some((c) => c.name === 'users'));
  await target.stop();
} finally {
  await Promise.all([...running].map((s) => s.stop()));
  rmSync(scratch, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
const failed = results.filter((ok) => !ok).length;
console.log(failed === 0 ? `pocketbase-data: all ${results.length} checks passed` : `pocketbase-data: ${failed} of ${results.length} checks FAILED`);
process.exitCode = failed === 0 ? 0 : 1;
