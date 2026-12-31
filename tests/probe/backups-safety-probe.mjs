// Probe: backups that somebody can rely on (B66). It runs on SmrutiBase alone, because PocketBase fails such backups
// (section 1), answers 204 before it restores and can't restore on Windows at all (sections 2 and 3).
//
// 1. A record file that is deleted or replaced while a backup reads the data folder is in the backup: its data.db still
//    names it. The requests meet the backup on purpose: a large file comes before "storage", and they are sent when the
//    databases are in the zip and the large file is being read.
// 2. A damaged backup is refused, and the server goes on with the data it has. Unusual but good ones are restored.
// 3. A restore that can't move the data folder's content puts back what it moved.
// 4. A hook that restores inside a transaction gets an error. It waited for its own transaction, and every write of the
//    server with it. (A backup there: app-js-probe.mjs, on both servers.)
// 5. The app's migrations that are newer than the backup run after the restore, as they do at PocketBase's restart. One
//    that fails is reported, and leaves the restored data as it is.
// 6. A backup on S3 is restored like a local one. When S3 is down, breaks off in the middle or has only half of the file,
//    the server goes on with the data it has.
//
// Usage: node tests/probe/backups-safety-probe.mjs
import { randomBytes } from 'node:crypto';
import { chmodSync, closeSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startS3 } from '../lib/s3.mjs';
import { startServer } from '../lib/servers.mjs';
import { zipFiles, zipOf } from '../lib/zip.mjs';

const results = [];
const check = (name, ok, detail = '') => {
  results.push(ok);
  console.log((ok ? 'ok   ' : 'FAIL ') + name + (ok ? '' : '\n     ' + detail));
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const scratch = mkdtempSync(join(tmpdir(), 'sb-safety-'));
const hooks = join(scratch, 'hooks');
mkdirSync(hooks);
writeFileSync(join(hooks, 'main.pb.js'), `
routerAdd('POST', '/restore-in-transaction', (e) => {
  try {
    $app.runInTransaction((tx) => { tx.restoreBackup('good.zip'); });
  } catch (err) {
    return e.string(200, String(err));
  }
  return e.string(200, 'restored');
});
`);
const migrations = join(scratch, 'migrations');
mkdirSync(migrations);
writeFileSync(join(migrations, '1_plans.js'), `migrate((app) => {
  if (app.store().get('failing')) throw new Error('not today');
  app.save(new Collection({ name: 'plans', type: 'base', fields: [{ name: 'title', type: 'text' }] }));
})`);
writeFileSync(join(hooks, 'failing.pb.js'), `routerAdd('POST', '/failing/{on}', (e) => { $app.store().set('failing', e.request.pathValue('on') === 'yes'); return e.noContent(204) });`);
const s3 = await startS3({ buckets: ['backups'] });
const srv = await startServer('sb', { extraArgs: [`--hooksDir=${hooks}`, '--hooksWatch=false', `--migrationsDir=${migrations}`] });
const dir = srv.dataDir, tempDir = join(dir, '.sb_temp');

const su = new PocketBase(srv.url);
su.autoCancellation(false);
const signIn = () => { su.authStore.clear(); return su.collection('_superusers').authWithPassword(srv.email, srv.password); };
const form = (text) => {
  const f = new FormData();
  f.append('t', text);
  f.append('f', new Blob([text]), 'a.txt');
  return f;
};
const docs = su.collection('docs');
const download = async (key) => Buffer.from(await (await fetch(`${srv.url}/api/backups/${key}?token=${await su.files.getToken()}`)).arrayBuffer());
const databaseOf = (bytes, work) => {
  const path = join(scratch, 'data.db');
  rmSync(path, { force: true });
  writeFileSync(path, bytes);
  const db = new DatabaseSync(path);
  let result;
  try { result = work(db); }
  finally { db.close(); }
  return result ?? readFileSync(path); // closed first: until then the changes are in its -wal file
};

try {
  await signIn();
  const { id: collection } = await su.collections.create({
    name: 'docs', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 't', type: 'text' }, { name: 'f', type: 'file', maxSelect: 1 }],
  });

  console.log('== 1. files that go while a backup is made');
  const kept = await docs.create(form('kept'));
  const deleted = await docs.create(form('deleted'));
  const replaced = await docs.create(form('replaced'));
  const large = join(dir, 'a-large.bin');
  writeFileSync(large, randomBytes(60_000_000));
  // The zip is made in the temporary folder: past the databases once it has a few MB and their copies are gone.
  const readsLargeFile = () => {
    if (!existsSync(tempDir)) return false;
    const names = readdirSync(tempDir);
    const zip = names.find((n) => n.startsWith('sb_backup_'));
    return !!zip && !names.some((n) => n.endsWith('.db')) && statSync(join(tempDir, zip)).size > 2_000_000;
  };
  let done = false;
  const backup = su.backups.create('busy.zip').catch(async (e) => {
    await sleep(4000); // until the log has it
    const { items } = await su.logs.getList(1, 1, { filter: 'data.status = 400 && data.url ~ "/api/backups"' });
    throw new Error(`the backup failed: ${JSON.stringify(items[0]?.data ?? e.response)}`);
  }).finally(() => { done = true; });
  while (!done && !readsLargeFile()) await sleep(1);
  const met = !done;
  let late;
  await Promise.all([
    docs.delete(deleted.id), docs.update(replaced.id, form('replacement')),
    docs.create(form('late')).then((r) => { late = r; }), backup,
  ]);
  check('the requests came while the backup read the large file', met);
  const files = zipFiles(await download('busy.zip'));
  const content = new Map(files);
  const stored = databaseOf(content.get('data.db'), (db) => db.prepare('SELECT id, t, f FROM docs ORDER BY t').all());
  check('the backup has the records of the moment it began', JSON.stringify(stored.map((r) => r.t)) === '["deleted","kept","replaced"]', JSON.stringify(stored));
  for (const r of stored) {
    const name = `storage/${collection}/${r.id}/${r.f}`;
    check(`the file of the record "${r.t}" is in it`, content.get(name)?.toString() === r.t, `${name}: ${content.get(name)}`);
    check('  with its type and original name', /"a\.txt"/.test(content.get(name + '.attrs') ?? ''), `${name}.attrs: ${content.get(name + '.attrs')}`);
  }
  check('a file stored meanwhile is left out', !files.some(([n]) => n.includes(late.id)), late.id);
  check('no file is in it twice', content.size === files.length, `${files.length} entries, ${content.size} names`);
  check('the live server has what the requests did', JSON.stringify((await docs.getFullList()).map((r) => r.t).sort()) === '["kept","late","replacement"]');
  rmSync(large);

  console.log('== 2. restores of unusual and damaged backups');
  await docs.delete(late.id);
  await su.backups.delete('busy.zip');
  await su.backups.create('good.zip');
  const good = await download('good.zip');
  const all = zipFiles(good);
  const dataDb = new Map(all).get('data.db');
  const withFile = (name, bytes) => [...all.filter(([n]) => n !== name), ...(bytes === undefined ? [] : [[name, bytes]])];
  const withSql = (...sql) => withFile('data.db', databaseOf(dataDb, (db) => { for (const s of sql) db.exec(s); }));
  const junk = Buffer.from(Array.from({ length: 20_000 }, (_, i) => (i * 7) & 255));
  const halfJunk = Buffer.from(dataDb).fill(0x5a, dataDb.length >> 1);
  const damaged = Buffer.from(good).fill(0x33, 2000, 2400);
  const missing = 'Missing or invalid backup file.';
  // [what it is, the zip, null when it is restored or the message that refuses it]
  const cases = [
    ['the backup as it was made', good, null],
    ['no auxiliary.db', zipOf(withFile('auxiliary.db')), null],
    ['an empty auxiliary.db', zipOf(withFile('auxiliary.db', '')), null],
    ['an auxiliary.db that is no database', zipOf(withFile('auxiliary.db', junk)), null],
    ['a data.db of another page size', zipOf(withSql('PRAGMA journal_mode=DELETE', 'PRAGMA page_size=8192', 'VACUUM')), null],
    ['an entry with a "/" in front', zipOf([...all, ['/abs/a.txt', 'a']]), null],
    ['no data.db', zipOf(withFile('data.db')), missing],
    ['an empty data.db', zipOf(withFile('data.db', '')), missing],
    ['a data.db that is no database', zipOf(withFile('data.db', junk)), missing],
    ['a data.db whose second half is damaged', zipOf(withFile('data.db', halfJunk)), missing],
    ['a data.db without collections', zipOf(withSql('DELETE FROM _collections')), missing],
    ['a data.db with a collection that can\'t be read', zipOf(withSql("UPDATE _collections SET fields = '{not json' WHERE name = 'docs'")), missing],
    ['settings that can\'t be read', zipOf(withSql("UPDATE _params SET value = '{not json' WHERE id = 'settings'")), "The backup's settings can't be read with this server's encryption key."],
    ['the data folder itself instead of its content', zipOf(all.map(([n, b]) => ['sb_data/' + n, b])), missing],
    ['an entry that leads out of the folder', zipOf([...all, ['../../evil.txt', 'evil']]), missing],
    ['an entry with a wrong checksum', zipOf([...all, ['z.txt', 'some text']], { badChecksumOf: 'z.txt' }), missing],
    ['a zip with damaged bytes', damaged, missing],
    ['a zip that is cut off', good.subarray(0, good.length - 300), missing],
  ];
  let n = 0;
  for (const [what, zip, refused] of cases) {
    await docs.create(form(`live ${++n}`)); // isn't in any backup: it stays only when nothing is replaced
    const before = (await docs.getFullList({ sort: 't' })).map((r) => r.t);
    const upload = new FormData();
    upload.append('file', new File([zip], `case${n}.zip`, { type: 'application/zip' }));
    await su.backups.upload(upload);
    let answer = null;
    try { await su.backups.restore(`case${n}.zip`); }
    catch (e) { answer = e.response.message ?? String(e); }
    let state;
    try {
      await signIn();
      const now = await docs.getFullList({ sort: 't' });
      const wrong = [];
      for (const r of now) if (await (await fetch(su.files.getURL(r, r.f))).text() !== r.t) wrong.push(r.t);
      state = { records: now.map((r) => r.t), wrong };
      await docs.delete((await docs.create(form('new'))).id);
      await su.logs.getList(1, 1);
      if (readdirSync(tempDir).length > 0) state.left = readdirSync(tempDir);
    } catch (e) { state = { ...state, error: `${e.status} ${JSON.stringify(e.response)}` }; }
    const expected = { records: refused ? before : ['kept', 'replacement'], wrong: [] };
    check(`${what}: ${refused ? 'refused, nothing changed' : 'restored'}`, answer === refused && JSON.stringify(state) === JSON.stringify(expected), `answer ${answer}; ${JSON.stringify(state)}`);
    if (JSON.stringify(state) !== JSON.stringify(expected)) break; // the next ones need a server that works
  }
  check('nothing was written outside the data folder', !existsSync(join(dir, '..', 'evil.txt')) && !existsSync(join(dir, 'evil.txt')));

  console.log('== 3. a data folder that can\'t be moved');
  // A folder that the system refuses to move: on Windows one with an open file in it, elsewhere one without the right
  // to write (its "..", which a move changes). The superuser of a Unix system may do that too.
  const stuck = join(dir, 'zz-stuck');
  if (process.platform !== 'win32' && process.getuid() === 0) check('left out: root may move every folder', true);
  else {
    mkdirSync(stuck);
    writeFileSync(join(stuck, 'a.txt'), 'stuck');
    writeFileSync(join(dir, 'b.txt'), 'b');
    await docs.create(form('before the stuck restore'));
    const listing = () => readdirSync(dir).filter((x) => !/\.db(-wal|-shm)?$/.test(x)).sort().join(', ');
    const before = listing();
    const open = process.platform === 'win32' ? openSync(join(stuck, 'a.txt'), 'r') : null;
    if (open === null) chmodSync(stuck, 0o555);
    let answer = 'restored';
    try { await su.backups.restore('good.zip'); }
    catch (e) { answer = `${e.status} ${e.response.message}`; }
    if (open === null) chmodSync(stuck, 0o755); else closeSync(open);
    check('the restore says that it failed', answer === '400 Failed to restore backup.', answer);
    check('the data folder has everything it had', listing() === before, `before ${before}\n     after  ${listing()}`);
    const now = await docs.getFullList();
    const files = await Promise.all(now.map(async (r) => (await (await fetch(su.files.getURL(r, r.f))).text()) === r.t));
    check('so do the records', now.some((r) => r.t === 'before the stuck restore') && files.every(Boolean), JSON.stringify(now.map((r) => r.t)));
    await su.backups.restore('good.zip');
    await signIn();
    check('and the next restore works', JSON.stringify((await docs.getFullList({ sort: 't' })).map((r) => r.t)) === '["kept","replacement"]');
  }

  console.log('== 4. a restore inside a transaction');
  await docs.create(form('before the transaction'));
  const answer = await fetch(srv.url + '/restore-in-transaction', { method: 'POST', signal: AbortSignal.timeout(120_000) }).then((r) => r.text(), String);
  check('it is refused', answer === "GoError: a backup can't be restored from within a transaction", answer);
  const after = await fetch(srv.url + '/api/collections/docs/records', { method: 'POST', headers: { authorization: su.authStore.token }, body: form('after'), signal: AbortSignal.timeout(120_000) }).then((r) => r.status, String);
  check('and the server goes on writing', after === 200, String(after));
  check('with the data it had', (await docs.getFullList()).some((r) => r.t === 'before the transaction'));

  console.log('== 5. migrations that are newer than the backup');
  const withoutPlans = new FormData();
  withoutPlans.append('file', new File([zipOf(withSql('DROP TABLE plans', "DELETE FROM _collections WHERE name = 'plans'", "DELETE FROM _migrations WHERE file = '1_plans.js'"))], 'older.zip', { type: 'application/zip' }));
  await su.backups.upload(withoutPlans);
  const plans = async () => (await su.collections.getFullList()).some((c) => c.name === 'plans');
  await su.backups.restore('older.zip');
  await signIn();
  check('they run after the restore', await plans());
  await fetch(srv.url + '/failing/yes', { method: 'POST' });
  const told = await su.backups.restore('older.zip').then(() => 'restored', (e) => `${e.status} ${e.response.message}`);
  check('one that fails is reported', told === '400 The backup is restored, but a migration that is newer than it failed.', told);
  await signIn();
  check('the restored data is there, without the change', !(await plans()) && (await docs.getFullList()).length === 2);
  await fetch(srv.url + '/failing/no', { method: 'POST' });
  await su.backups.restore('good.zip');
  await signIn();
  check('and the next restore works again', await plans());

  // --- 6. A backup on S3 ----------------------------------------------------------------------------------------------
  console.log('== 6. a backup on S3');
  const toS3 = { endpoint: s3.url, region: s3.region, bucket: 'backups', accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true, enabled: true };
  await su.settings.update({ backups: { s3: toS3 } });
  const titles = async () => (await docs.getFullList()).map((d) => d.t).sort().join(','), before = await titles();
  await su.backups.create('far.zip');
  check('a backup goes to S3', s3.keys('backups').some((k) => k === 'far.zip') && !existsSync(join(dir, 'backups', 'far.zip')), s3.keys('backups').join(','));
  const live = await docs.create(form('live'));
  const restore = async () => { try { await su.backups.restore('far.zip'); return 'restored'; } catch (e) { return `${e.status} ${e.response?.message}`; } };
  const goesOn = async (what, answer) => {
    check(`${what}: refused`, /^400 /.test(answer), answer);
    const file = await fetch(su.files.getURL(live, live.f));
    check(`${what}: the server goes on with its data and files`, (await titles()).includes('live') && file.status === 200 && (await file.text()) === 'live');
    check(`${what}: nothing is left behind`, !existsSync(tempDir) || readdirSync(tempDir).length === 0, existsSync(tempDir) ? readdirSync(tempDir).join(',') : '');
  };
  s3.state.down = true;
  await goesOn('S3 is down', await restore());
  s3.state.down = false; s3.state.cut = true;
  await goesOn('S3 breaks off in the middle', await restore());
  s3.state.cut = false;
  const object = s3.object('backups', 'far.zip'), whole = object.body;
  object.body = whole.subarray(0, whole.length >> 1);
  await goesOn('half a file on S3', await restore());
  object.body = whole;
  check('the whole backup is restored from S3', (await restore()) === 'restored');
  await signIn();
  check('its data is there, and nothing that came later', (await titles()) === before && (await fetch(su.files.getURL(live, live.f))).status === 404, await titles());
  const [first] = await docs.getFullList();
  check('and its files', (await (await fetch(su.files.getURL(first, first.f))).text()) === first.t);
  check('and nothing is left behind', !existsSync(tempDir) || readdirSync(tempDir).length === 0);
} finally {
  await srv.stop();
  await s3.stop();
  rmSync(scratch, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
const failed = results.filter((ok) => !ok).length;
console.log(failed === 0 ? `backups-safety: all ${results.length} checks passed` : `backups-safety: ${failed} of ${results.length} checks FAILED`);
process.exitCode = failed === 0 ? 0 : 1;
