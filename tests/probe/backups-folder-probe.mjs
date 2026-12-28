// Probe: what a backup holds and what a restore replaces (B18). PocketBase zips its whole data folder but the
// excluded entries (backups, its temporary folder, .notify, .autocert_cache, lost+found, and what an onBackupCreate
// handler adds) and restores everything but the restore's exclude list. Section 1 lists the zip of a data folder with
// extra files and folders, section 2 a zip whose handler changed the exclude list, section 3 the data folder after
// restores (one of them with a handler that keeps a folder). Section 2c has a link to a folder among them.
// Usage: node tests/probe/backups-folder-probe.mjs [pb|sb]
// Both keep a FILE.attrs sidecar beside each stored file and each local backup (the type, original name and MD5 the
// filesystem stored with it), so the listings show them; a backup's MD5 is masked (the databases in it differ).
// Left out of the listings: types.d.ts, which each server writes with its own version. Section 3 compares only on Linux and macOS: PocketBase refuses restores on
// Windows ("restore is not supported on Windows"), and SmrutiBase restores in-process on every OS.
import { mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';
import { zipEntries, zipRead } from '../lib/zip.mjs';

const kind = process.argv[2] ?? 'pb';
const hooksDir = mkdtempSync(join(tmpdir(), `${kind}-backup-hooks-`));
writeFileSync(join(hooksDir, 'main.pb.js'), `
onBackupCreate((e) => {
  if (e.name.startsWith('ex_')) {
    const list = [];
    for (let i = 0; i < e.exclude.length; i++) if (e.exclude[i] !== 'lost+found') list.push(e.exclude[i]);
    list.push('custom/', './extra.txt', 'storage2/sub', '/backups_old', 'data.db', 'zz_none');
    e.exclude = list;
  }
  e.next();
});
onBackupRestore((e) => {
  if (e.name.startsWith('keep_')) {
    const list = [];
    for (let i = 0; i < e.exclude.length; i++) list.push(e.exclude[i]);
    list.push('custom');
    e.exclude = list;
  }
  e.next();
});
`);

const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooksDir}`, '--hooksWatch=false'] });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const dir = srv.dataDir;
const put = (path, text) => {
  mkdirSync(join(dir, ...path.split('/').slice(0, -1)), { recursive: true });
  writeFileSync(join(dir, ...path.split('/')), text);
};

let ids = {};
const mask = (s) => {
  for (const [k, v] of Object.entries(ids)) s = s.split(v).join(`<${k}>`);
  return s.replace(/[a-z0-9_]+_[a-z0-9]{10}\.txt/g, '<file>.txt');
};

try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const col = await su.collections.create({ name: 'docs', type: 'base', fields: [{ name: 'f', type: 'file', maxSelect: 1, maxSize: 1000 }] });
  ids.col = col.id;
  const form = new FormData();
  form.append('f', new Blob(['first']), 'a.txt');
  const rec1 = await su.collection('docs').create(form);
  ids.rec1 = rec1.id;

  put('extra.txt', 'extra-1');
  put('custom/b.txt', 'custom-b-1');
  put('custom/nested/c.txt', 'custom-c');
  put('.hidden', 'hidden');
  put('lost+found/l.txt', 'lost');
  put('.autocert_cache/a.txt', 'cert');
  put('.notify/n.txt', 'notify');
  put('storage/manual.txt', 'manual');
  put('storage2/sub/s.txt', 'sub');
  put('storage2/t.txt', 'storage2');
  put('backups_old/x.txt', 'old');
  put('data.db.bak', 'not a db');
  put('empty.txt', '');
  put('Zz.txt', 'upper');
  put('a b.txt', 'space');
  put('é.txt', 'accent');

  const download = async (key) => {
    const token = await su.files.getToken();
    const res = await fetch(`${srv.url}/api/backups/${encodeURIComponent(key)}?token=${token}`);
    return Buffer.from(await res.arrayBuffer());
  };
  const listZip = async (key) => {
    const buf = await download(key);
    for (const e of zipEntries(buf)) {
      if (e.name === 'types.d.ts') continue;
      const db = /^(data|auxiliary)\.db$/.test(e.name);
      const text = db ? '' : ` ${JSON.stringify(zipRead(buf, e).toString('utf8'))}`;
      // an empty file is stored by .NET and deflated by Go: both read back the same, so only other files show it
      console.log(`  ${mask(e.name)}${e.usize > 0 ? ` method=${e.method}` : ''}${db ? '' : ` size=${e.usize}`}${text}`);
    }
  };

  console.log('== 1. a backup of the data folder');
  await su.backups.create('full.zip');
  await listZip('full.zip');

  console.log('== 2. onBackupCreate changed the exclude list');
  await su.backups.create('ex_partial.zip');
  await listZip('ex_partial.zip');

  console.log('== 2b. the backups folder');
  for (const name of readdirSync(join(dir, 'backups')).sort()) {
    let text = readFileSync(join(dir, 'backups', name), 'utf8');
    if (name.endsWith('.attrs')) text = text.replace(/"md5":"[^"]*"/, '"md5":"<md5>"');
    console.log(`  ${name}${name.endsWith('.attrs') ? ` ${text}` : ''}`);
  }

  console.log('== 2c. a link to a folder');
  // Neither server can put it in the zip, and neither leaves it out without a word: the backup fails. The reason is in
  // the request log.
  const linked = mkdtempSync(join(tmpdir(), `${kind}-linked-`));
  writeFileSync(join(linked, 'a.txt'), 'on another disk');
  symlinkSync(linked, join(dir, 'linked'), 'junction');
  try {
    await su.backups.create('linked.zip');
    console.log('created');
  } catch (e) {
    console.log(`${e.status} ${JSON.stringify(e.response)}`);
  }
  unlinkSync(join(dir, 'linked'));
  rmSync(linked, { recursive: true });
  await logsStored(srv.url, su.authStore.token);
  const [failed] = (await su.logs.getList(1, 1, { filter: 'data.status = 400 && data.url = "/api/backups"', sort: '-created' })).items;
  console.log(`log: ${failed?.data.details.replace(join(dir, 'linked'), '<data folder>/linked')}`);
  console.log(`backups: ${(await su.backups.getFullList()).map((b) => b.key).join(', ')}`);

  console.log('== 3. restores');
  // the data folder's files and the records after a restore (backups, the temporary folder and the databases left out)
  const tree = (base = dir, prefix = '') => {
    const out = [];
    for (const name of readdirSync(base).sort()) {
      const rel = prefix + name;
      if (!prefix && /^(backups|\.pb_temp_to_delete|\.sb_temp|types\.d\.ts|(data|auxiliary)\.db(-wal|-shm)?)$/.test(name)) continue;
      const path = join(base, name);
      if (statSync(path).isDirectory()) out.push(...tree(path, rel + '/'));
      else out.push(`${mask(rel)}=${JSON.stringify(readFileSync(path, 'utf8'))}`);
    }
    return out;
  };
  const records = async () => (await su.collection('docs').getFullList()).map((r) => `${mask(r.id)}:${mask(r.f)}`).sort().join(', ');
  const restore = async (key, until) => {
    try {
      await su.backups.restore(key);
      console.log(`restore ${key}: ok`);
    } catch (e) {
      console.log(`restore ${key}: ${e.status} ${JSON.stringify(e.response)}`);
    }
    // PocketBase restores after answering and restarts; wait until the data says it is done
    for (let i = 0; i < 60; i++) {
      try {
        await su.collection('_superusers').authWithPassword(srv.email, srv.password);
        if (await until()) return;
      } catch { /* restarting */ }
      await sleep(500);
    }
    console.log(`restore ${key}: no change seen`);
  };

  put('extra.txt', 'extra-2');
  rmSync(join(dir, 'custom', 'nested'), { recursive: true });
  put('new_after.txt', 'new');
  put('custom/new.txt', 'custom-new');
  put('lost+found/l2.txt', 'lost-2');
  put('.notify/n2.txt', 'notify-2');
  const form2 = new FormData();
  form2.append('f', new Blob(['second']), 'b.txt');
  ids.rec2 = (await su.collection('docs').create(form2)).id;
  await su.collection('docs').delete(rec1.id);
  console.log(`before: ${await records()}`);
  await restore('full.zip', async () => (await records()).includes('<rec1>'));
  console.log(`records: ${await records()}`);
  for (const line of tree()) console.log(`  ${line}`);

  await su.backups.create('keep_x.zip');
  put('custom/b.txt', 'custom-b-3');
  put('custom/z.txt', 'custom-z');
  put('extra.txt', 'extra-3');
  await restore('keep_x.zip', async () => readFileSync(join(dir, 'extra.txt'), 'utf8') === 'extra-1');
  for (const line of tree().filter((l) => l.startsWith('custom/') || l.startsWith('extra'))) console.log(`  ${line}`);
} finally {
  await srv.stop();
  rmSync(hooksDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
