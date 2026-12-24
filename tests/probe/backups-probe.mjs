// Probe: PocketBase's backups API (create with names, list, file token, download, upload, delete, restore).
// Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/backups-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const norm = (x) => JSON.stringify(x)?.replace(/(pb|sb)_backup_([a-z0-9_]*_)?\d{14}/g, '<auto>').replace(/"[a-z0-9_]+_[a-z0-9]{10}\.zip\\"/g, '"<file>\\"').replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>').replace(/(pb|sb)-test-[A-Za-z0-9]+/g, '<data>');
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.collection('users').create({ email: 'probe@example.com', password: 'probe12345', passwordConfirm: 'probe12345' });
  const user = new PocketBase(srv.url);
  await user.collection('users').authWithPassword('probe@example.com', 'probe12345');
  const guest = new PocketBase(srv.url);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response)}`); }
  };
  const raw = async (label, path, init = {}) => {
    const res = await fetch(srv.url + path, init);
    const type = res.headers.get('content-type') ?? '';
    const body = type.includes('json') ? await res.json() : `${(await res.arrayBuffer()).byteLength} bytes`;
    const headers = ['content-type', 'content-disposition', 'cache-control', 'content-security-policy'].map((h) => `${h}=${res.headers.get(h)}`).join('; ');
    console.log(`${label}: ${res.status} ${norm(body)} | ${norm(headers)}`);
    return res;
  };

  await show('list (guest)', () => guest.backups.getFullList());
  await show('list (user)', () => user.backups.getFullList());
  await show('create (user)', () => user.backups.create(''));
  await show('list empty', () => su.backups.getFullList());
  await show('create default name', async () => { await su.backups.create(''); return (await su.backups.getFullList()).map((b) => b.key); });
  await sleep(1100);
  await show('create named', async () => { await su.backups.create('zz_backup-1.zip'); return (await su.backups.getFullList()).map((b) => b.key); });
  for (const name of ['zz_backup-1.zip', 'Bad Name.zip', 'UPPER.zip', 'noext', 'x.tar', '../evil.zip', 'a'.repeat(200) + '.zip', '.zip', '@auto_x.zip', 'with.dot.zip'])
    await show(`create name ${JSON.stringify(name.length > 40 ? name.slice(0, 12) + '…' : name)}`, () => su.backups.create(name));
  await show('create name via raw body {}', async () => (await fetch(srv.url + '/api/backups', { method: 'POST', headers: { Authorization: su.authStore.token, 'content-type': 'application/json' }, body: '{}' })).status);
  await show('list shape', async () => { const l = await su.backups.getFullList(); return { n: l.length, keys: Object.keys(l[0]).sort(), order: l.map((b) => b.key) }; });

  // file tokens and download
  await show('file token (guest)', () => guest.files.getToken());
  const suToken = await su.files.getToken();
  const userToken = await user.files.getToken();
  console.log(`file token shapes: su=${typeof suToken} user=${typeof userToken}`);
  await raw('download no token', '/api/backups/zz_backup-1.zip');
  await raw('download user token', `/api/backups/zz_backup-1.zip?token=${userToken}`);
  await raw('download superuser auth token as file token', `/api/backups/zz_backup-1.zip?token=${su.authStore.token}`);
  const dl = await raw('download ok', `/api/backups/zz_backup-1.zip?token=${suToken}`);
  await raw('download missing', `/api/backups/nope.zip?token=${suToken}`);
  await raw('download traversal', `/api/backups/..%2Fdata.db?token=${suToken}`);
  await raw('HEAD download', `/api/backups/zz_backup-1.zip?token=${suToken}`, { method: 'HEAD' });
  const zipBytes = new Uint8Array(await (await fetch(`${srv.url}/api/backups/zz_backup-1.zip?token=${suToken}`)).arrayBuffer());
  console.log(`zip magic: ${[...zipBytes.slice(0, 4)].join(',')}`);

  // upload
  const up = (name, bytes, type = 'application/zip') => { const fd = new FormData(); fd.append('file', new File([bytes], name, { type })); return su.backups.upload(fd); };
  await show('upload (user)', () => { const fd = new FormData(); fd.append('file', new File([zipBytes], 'u.zip', { type: 'application/zip' })); return user.backups.upload(fd); });
  await show('upload ok', async () => { await up('uploaded.zip', zipBytes); return (await su.backups.getFullList()).map((b) => b.key); });
  await show('upload same name again', () => up('uploaded.zip', zipBytes));
  await show('upload bad name', () => up('Bad Name.zip', zipBytes));
  await show('upload not a zip', () => up('notzip.zip', new TextEncoder().encode('hello'), 'text/plain'));
  await show('upload text as zip mime', () => up('textzip.zip', new TextEncoder().encode('hello'), 'application/zip'));
  await show('upload no file', () => su.backups.upload(new FormData()));
  await show('upload json body', () => su.send('/api/backups/upload', { method: 'POST', body: { file: 'x' } }));

  // delete
  await show('delete (user)', () => user.backups.delete('uploaded.zip'));
  await show('delete missing', () => su.backups.delete('nope.zip'));
  await show('delete ok', async () => { await su.backups.delete('uploaded.zip'); return (await su.backups.getFullList()).map((b) => b.key); });

  // restore
  await show('restore (user)', () => user.backups.restore('zz_backup-1.zip'));
  await show('restore missing', () => su.backups.restore('nope.zip'));
  await su.collection('users').create({ email: 'after-backup@example.com', password: 'probe12345', passwordConfirm: 'probe12345' });
  await show('restore ok', async () => { await su.backups.restore('zz_backup-1.zip'); return 'accepted'; });
  // PocketBase restores and restarts after it has answered, so wait for the record made after the backup to go (up to 8 s:
  // PocketBase on Windows never gets there).
  const afterBackup = async () => (await su.collection('users').getList(1, 10, { filter: "email = 'after-backup@example.com'" })).totalItems;
  let healthy = false;
  for (const t0 = Date.now(); Date.now() - t0 < 8000;) {
    await sleep(200);
    try { healthy = (await fetch(srv.url + '/api/health')).ok; if (await afterBackup() === 0) break; } catch { healthy = false; }
  }
  console.log(`after restore: healthy=${healthy}`);
  await show('after restore: old token still works', async () => (await su.backups.getFullList()).map((b) => b.key));
  await show('after restore: users created after the backup', afterBackup);
  console.log(`process exited: ${srv.proc.exitCode}`);
  await logsStored(srv.url, su.authStore.token);
  await show('error logs after restore', async () => (await su.logs.getList(1, 5, { filter: 'level > 0 && data.type != "request"', sort: '-created' })).items.map((i) => i.message + ' ' + JSON.stringify(i.data)));
  console.log(`server output after restore: ${JSON.stringify(srv.log().split(/\r?\n/).filter((l) => /restor|restart|error/i.test(l)).slice(-6))}`);
} finally {
  await srv.stop();
}
