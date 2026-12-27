// The _collections and _params tables (data.db) and _logs (auxiliary.db) against PocketBase, and the upgrade of
// SmrutiBase's older tables.
//
// 1. A fresh PocketBase and a fresh SmrutiBase get the same collections (one with a select field whose values hold
//    '+', '<', '&' and Hindi text, and a view over _collections). Their system tables' text in sqlite_master and the
//    stored fields, indexes and options columns must be byte-identical.
// 2. SmrutiBase's data folder is turned back into the form older builds made (no column defaults, no type index;
//    _logs with one index on created), with three log entries, then (A) opened by the server and (B) zipped and
//    restored into a fresh server through the backups API. Both must end with PocketBase's tables and every row,
//    view, setting and log entry kept.
//
// Usage (from tests/): node probe/system-tables-probe.mjs   (needs tools/bin/pocketbase and the published smrutibase)
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { copyFileSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { crc32 } from 'node:zlib';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { exePath, freePort, startServer } from '../lib/servers.mjs';

const exe = exePath('sb');
const email = 'tables@example.com';
const password = 'p' + randomBytes(18).toString('base64url'); // a letter first: "-" would make it a flag of the command line
const results = [];
const check = (name, ok, detail = '') => {
  results.push(ok);
  console.log((ok ? 'ok   ' : 'FAIL ') + name + (ok ? '' : '\n     ' + detail));
};

// The tables as SmrutiBase made them before they followed PocketBase's init migration.
const OLD_COLLECTIONS = 'CREATE TABLE `_collections` (\n  `id` TEXT PRIMARY KEY NOT NULL, `name` TEXT UNIQUE NOT NULL, `type` TEXT NOT NULL, `system` BOOLEAN NOT NULL,\n  `fields` JSON NOT NULL, `indexes` JSON NOT NULL,\n  `listRule` TEXT, `viewRule` TEXT, `createRule` TEXT, `updateRule` TEXT, `deleteRule` TEXT,\n  `options` JSON NOT NULL, `created` TEXT NOT NULL, `updated` TEXT NOT NULL)';
const OLD_PARAMS = "CREATE TABLE `_params` (`id` TEXT PRIMARY KEY NOT NULL, `value` JSON DEFAULT NULL,\n  `created` TEXT DEFAULT '' NOT NULL, `updated` TEXT DEFAULT '' NOT NULL)";
const OLD_LOGS = "CREATE TABLE `_logs` (`id` TEXT PRIMARY KEY NOT NULL, `level` INTEGER DEFAULT 0 NOT NULL,\n  `message` TEXT DEFAULT '' NOT NULL, `data` JSON DEFAULT '{}' NOT NULL, `created` TEXT DEFAULT '' NOT NULL)";
const OLD_LOGS_INDEX = 'CREATE INDEX `idx_logs_created` ON `_logs` (`created`)';

const running = new Set();
const dirs = [];
const tempDir = () => {
  const d = mkdtempSync(join(tmpdir(), 'sb-tables-'));
  dirs.push(d);
  return d;
};

async function serve(dir) {
  const port = await freePort();
  const proc = spawn(exe, ['serve', `--http=127.0.0.1:${port}`, `--dir=${dir}`, `--migrationsDir=${join(dir, 'none')}`, '--automigrate=false'], { stdio: ['ignore', 'pipe', 'pipe'] });
  let out = '';
  proc.stdout.setEncoding('utf8').on('data', (d) => { out += d; });
  proc.stderr.setEncoding('utf8').on('data', (d) => { out += d; });
  const stop = () => new Promise((ok) => {
    running.delete(stop);
    if (proc.exitCode !== null) return ok();
    proc.once('exit', ok);
    proc.kill();
  });
  running.add(stop);
  const url = `http://127.0.0.1:${port}`;
  for (let i = 0; ; i++) {
    try { if ((await fetch(url + '/api/health')).ok) break; } catch { /* not listening yet */ }
    if (proc.exitCode !== null || i > 300) throw new Error('smrutibase did not start: ' + out);
    await new Promise((r) => setTimeout(r, 100));
  }
  return { url, stop };
}

function superuser(dir) {
  const r = spawnSync(exe, ['superuser', 'create', email, password, `--dir=${dir}`], { encoding: 'utf8', timeout: 60_000 });
  if (r.status !== 0) throw new Error('superuser create failed: ' + r.stdout + r.stderr);
}

async function signIn(url, user = email, pass = password) {
  const pb = new PocketBase(url);
  await pb.collection('_superusers').authWithPassword(user, pass);
  return pb;
}

async function makeCollections(pb) {
  await pb.collections.create({
    name: 'posts', type: 'base',
    fields: [
      { name: 'title', type: 'text', pattern: '^[a-z+]*$' },
      { name: 'tags', type: 'select', maxSelect: 3, values: ['a+b', 'हिंदी', '<x>&'] },
    ],
    indexes: ['CREATE INDEX `idx_title` ON `posts` (`title`)'],
  });
  const rec = await pb.collection('posts').create({ title: 'hello', tags: ['a+b', 'हिंदी'] });
  await pb.collections.create({ name: 'cv', type: 'view', viewQuery: 'SELECT id, name FROM _collections' });
  await pb.settings.update({ meta: { appName: 'Tables probe' } });
  return rec;
}

// sqlite_master's text for the system tables (in row order), and their rows.
function snapshot(dir) {
  const db = new DatabaseSync(join(dir, 'data.db'), { readOnly: true });
  const aux = new DatabaseSync(join(dir, 'auxiliary.db'), { readOnly: true });
  try {
    return {
      logsSchema: aux.prepare("SELECT type, name, sql FROM sqlite_master WHERE tbl_name = '_logs' ORDER BY rowid")
        .all().map((r) => `${r.type} ${r.name} ${JSON.stringify(r.sql)}`),
      logs: aux.prepare('SELECT * FROM _logs ORDER BY rowid').all().map((r) => JSON.stringify(r)),
      schema: db.prepare("SELECT type, name, sql FROM sqlite_master WHERE name IN ('_collections', '_params', 'idx__collections_type') ORDER BY rowid")
        .all().map((r) => `${r.type} ${r.name} ${JSON.stringify(r.sql)}`),
      stored: Object.fromEntries(db.prepare("SELECT name, fields, indexes, options FROM _collections WHERE name IN ('posts', 'cv')").all()
        .map((r) => [r.name, { fields: r.fields, indexes: r.indexes, options: r.options }])),
      collections: db.prepare('SELECT * FROM _collections ORDER BY rowid').all().map((r) => JSON.stringify(r)),
      params: db.prepare('SELECT * FROM _params ORDER BY rowid').all().map((r) => JSON.stringify(r)),
    };
  } finally {
    db.close();
    aux.close();
  }
}

// SmrutiBase's older tables: each moved aside, made again with the old statement and filled in row order.
function makeOld(dir) {
  const db = new DatabaseSync(join(dir, 'data.db'));
  db.exec('PRAGMA legacy_alter_table = ON');
  db.exec('BEGIN');
  db.exec('DROP INDEX IF EXISTS idx__collections_type');
  for (const [table, sql] of [['_collections', OLD_COLLECTIONS], ['_params', OLD_PARAMS]]) {
    const cols = db.prepare(`SELECT name FROM pragma_table_info('${table}')`).all().map((r) => '`' + r.name + '`').join(', ');
    db.exec(`ALTER TABLE \`${table}\` RENAME TO \`old_${table}\``);
    db.exec(sql);
    db.exec(`INSERT INTO \`${table}\` (${cols}) SELECT ${cols} FROM \`old_${table}\` ORDER BY rowid`);
    db.exec(`DROP TABLE \`old_${table}\``);
  }
  db.exec('COMMIT');
  db.exec('PRAGMA legacy_alter_table = OFF');
  db.exec('PRAGMA wal_checkpoint(TRUNCATE)');
  db.close();

  // _logs with its one index, and three entries from now (a start deletes those older than logs.maxDays).
  const aux = new DatabaseSync(join(dir, 'auxiliary.db'));
  const now = new Date().toISOString().replace('T', ' ');
  aux.exec('BEGIN');
  for (const index of ['idx_logs_level', 'idx_logs_message', 'idx_logs_created_hour']) aux.exec(`DROP INDEX IF EXISTS ${index}`);
  aux.exec('ALTER TABLE `_logs` RENAME TO `old__logs`');
  aux.exec(OLD_LOGS);
  aux.exec('INSERT INTO `_logs` (id, level, message, data, created) SELECT id, level, message, data, created FROM `old__logs` ORDER BY rowid');
  aux.exec('DROP TABLE `old__logs`');
  aux.exec(OLD_LOGS_INDEX);
  const insert = aux.prepare('INSERT INTO `_logs` (id, level, message, data, created) VALUES (?, ?, ?, ?, ?)');
  insert.run('oldlog000000001', 0, 'GET /api/health', '{"status":200,"type":"request"}', now);
  insert.run('oldlog000000002', 8, 'POST /api/x', '{"error":"Not Found.","status":404,"type":"request"}', now);
  insert.run('oldlog000000003', 4, 'a message', '{"k":"हिंदी"}', now);
  aux.exec('COMMIT');
  aux.exec('PRAGMA wal_checkpoint(TRUNCATE)');
  aux.close();
}

// A zip of files at its root, stored without compression (all a backup needs).
function zipFiles(files) {
  const locals = [];
  const centrals = [];
  let offset = 0;
  for (const [name, data] of files) {
    const n = Buffer.from(name);
    const crc = crc32(data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4); local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(data.length, 18); local.writeUInt32LE(data.length, 22); local.writeUInt16LE(n.length, 26);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6);
    central.writeUInt32LE(crc, 16); central.writeUInt32LE(data.length, 20); central.writeUInt32LE(data.length, 24);
    central.writeUInt16LE(n.length, 28); central.writeUInt32LE(offset, 42);
    locals.push(local, n, data);
    centrals.push(central, n);
    offset += 30 + n.length + data.length;
  }
  const dir = Buffer.concat(centrals);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(files.length, 8); end.writeUInt16LE(files.length, 10);
  end.writeUInt32LE(dir.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, dir, end]);
}

try {
  // 1. PocketBase and SmrutiBase, each fresh, with the same collections.
  const pbSrv = await startServer('pb');
  let reference;
  try {
    await makeCollections(await signIn(pbSrv.url, pbSrv.email, pbSrv.password));
    reference = snapshot(pbSrv.dataDir);
  } finally {
    await pbSrv.stop();
  }
  const a = tempDir();
  superuser(a);
  let srv = await serve(a);
  const rec = await makeCollections(await signIn(srv.url));
  await srv.stop();
  const fresh = snapshot(a);
  check('fresh: the system tables as PocketBase makes them', JSON.stringify(fresh.schema) === JSON.stringify(reference.schema),
    'pb: ' + JSON.stringify(reference.schema) + '\n     sb: ' + JSON.stringify(fresh.schema));
  check('fresh: _logs and its indexes as PocketBase makes them', JSON.stringify(fresh.logsSchema) === JSON.stringify(reference.logsSchema),
    'pb: ' + JSON.stringify(reference.logsSchema) + '\n     sb: ' + JSON.stringify(fresh.logsSchema));
  for (const name of ['posts', 'cv']) {
    for (const col of ['fields', 'indexes', 'options']) {
      check(`fresh: ${name}.${col} stored as PocketBase stores it`, fresh.stored[name]?.[col] === reference.stored[name]?.[col],
        'pb: ' + reference.stored[name]?.[col] + '\n     sb: ' + fresh.stored[name]?.[col]);
    }
  }

  // 2. The older form; a copy of it is the old backup for part B.
  makeOld(a);
  const old = snapshot(a);
  check('old form made', old.schema.length === 2 && old.schema.some((l) => l.includes("DEFAULT '' NOT NULL"))
    && old.logsSchema.some((l) => l.includes('idx_logs_created ')) && old.logs.length >= 3, JSON.stringify([old.schema, old.logsSchema]));
  // The log entries of the old folder come first, in order, followed by those of the requests made since.
  const logsKept = (s) => JSON.stringify(s.logs.slice(0, old.logs.length)) === JSON.stringify(old.logs);
  const zip = zipFiles(['data.db', 'auxiliary.db'].map((f) => [f, readFileSync(join(a, f))]));

  // A. The server opens the older database.
  srv = await serve(a);
  let pb = await signIn(srv.url);
  check('A: every collection kept', (await pb.collections.getFullList()).length === fresh.collections.length);
  const got = await pb.collection('posts').getOne(rec.id);
  check('A: record readable', got.title === 'hello' && JSON.stringify(got.tags) === JSON.stringify(['a+b', 'हिंदी']), JSON.stringify(got));
  check('A: view over _collections works', (await pb.collection('cv').getFullList()).length === fresh.collections.length);
  check('A: settings kept', (await pb.settings.getAll()).meta.appName === 'Tables probe');
  await srv.stop();
  const upgraded = snapshot(a);
  check('A: the system tables as PocketBase makes them', JSON.stringify(upgraded.schema) === JSON.stringify(reference.schema), JSON.stringify(upgraded.schema));
  check('A: every row kept, in order', JSON.stringify([upgraded.collections, upgraded.params]) === JSON.stringify([fresh.collections, fresh.params]));
  check('A: _logs as PocketBase makes it', JSON.stringify(upgraded.logsSchema) === JSON.stringify(reference.logsSchema), JSON.stringify(upgraded.logsSchema));
  check('A: every log entry kept, in order', logsKept(upgraded), JSON.stringify(upgraded.logs.slice(0, old.logs.length)));

  // B. A backup of the older database restored into a fresh server (its superuser is the same email and password).
  const b = tempDir();
  superuser(b);
  srv = await serve(b);
  pb = await signIn(srv.url);
  await pb.backups.upload({ file: new File([zip], 'old_backup.zip') });
  await pb.backups.restore('old_backup.zip');
  let list = [];
  for (let i = 0; i < 100 && !list.some((c) => c.name === 'posts'); i++) {
    await new Promise((r) => setTimeout(r, 100));
    try {
      pb = await signIn(srv.url);
      list = await pb.collections.getFullList();
    } catch { /* restoring */ }
  }
  check('B: every collection of the backup', list.length === fresh.collections.length, String(list.length));
  check('B: record readable', (await pb.collection('posts').getOne(rec.id)).title === 'hello');
  check('B: view over _collections works', (await pb.collection('cv').getFullList()).length === fresh.collections.length);
  check('B: settings of the backup', (await pb.settings.getAll()).meta.appName === 'Tables probe');
  await srv.stop();
  const restored = snapshot(b);
  check('B: the system tables as PocketBase makes them', JSON.stringify(restored.schema) === JSON.stringify(reference.schema), JSON.stringify(restored.schema));
  check('B: every row kept, in order', JSON.stringify([restored.collections, restored.params]) === JSON.stringify([fresh.collections, fresh.params]));
  check('B: _logs as PocketBase makes it', JSON.stringify(restored.logsSchema) === JSON.stringify(reference.logsSchema), JSON.stringify(restored.logsSchema));
  check('B: every log entry of the backup kept, in order', logsKept(restored), JSON.stringify(restored.logs.slice(0, old.logs.length)));
} catch (e) {
  check('no error', false, `${e?.status ?? ''} ${e?.url ?? ''} ${JSON.stringify(e?.response ?? String(e?.stack ?? e))}`);
} finally {
  for (const stop of [...running]) await stop();
  for (const d of dirs) {
    try { rmSync(d, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); } catch { /* still in use */ }
  }
}
const failed = results.filter((ok) => !ok).length;
console.log(failed ? `system tables: ${failed} of ${results.length} checks failed` : `system tables: all ${results.length} checks passed`);
process.exitCode = failed ? 1 : 0;
