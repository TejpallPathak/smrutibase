// Makes the backups of older PocketBase versions that tests/probe/pocketbase-data-probe.mjs restores, in
// tests/lib/pocketbase-data/: downloads each version (checked against its checksums.txt), fills it with
// tests/lib/app-data.mjs and keeps its backup. Run it by hand, only when app-data.mjs changes: the files differ each time.
// The superuser's password is random and never printed; the probe gives the superuser another one.
// Usage: node tools/gen-pocketbase-backups.mjs   (needs npm ci in tests/)
import { spawn, spawnSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { addForeignIndexes, fillApp } from '../tests/lib/app-data.mjs';
import { freePort, root } from '../tests/lib/servers.mjs';
import { zipEntries, zipFiles, zipOf, zipRead } from '../tests/lib/zip.mjs';
import PocketBase from '../tests/node_modules/pocketbase/dist/pocketbase.es.mjs';
import { download } from './download.mjs';

// The first version with today's tables, and the last one before PocketBase's newest system migration.
const versions = ['0.23.0', '0.36.0'];

const os = { win32: 'windows', darwin: 'darwin', linux: 'linux' }[process.platform];
const arch = { x64: 'amd64', arm64: 'arm64' }[process.arch];
const target = join(root, 'tests', 'lib', 'pocketbase-data');
mkdirSync(target, { recursive: true });

for (const version of versions) {
  const dir = mkdtempSync(join(tmpdir(), 'pb-backup-'));
  let server;
  try {
    const base = `https://github.com/pocketbase/pocketbase/releases/download/v${version}/`;
    const file = `pocketbase_${version}_${os}_${arch}.zip`;
    const sum = (await download(base + 'checksums.txt')).toString('utf8').split('\n').map((l) => l.trim().split(/\s+/)).find((p) => p[1] === file)?.[0];
    const zip = await download(base + file);
    if (createHash('sha256').update(zip).digest('hex') !== sum) throw new Error(`checksum mismatch for ${file}`);
    const exe = join(dir, process.platform === 'win32' ? 'pocketbase.exe' : 'pocketbase');
    writeFileSync(exe, zipRead(zip, zipEntries(zip).find((e) => /^pocketbase(\.exe)?$/.test(e.name))));
    chmodSync(exe, 0o755);

    const email = 'admin@example.com', password = 'p' + randomBytes(18).toString('base64url');
    const data = [`--dir=${join(dir, 'data')}`, `--hooksDir=${join(dir, 'none')}`, `--migrationsDir=${join(dir, 'none')}`];
    const made = spawnSync(exe, ['superuser', 'create', email, password, ...data], { encoding: 'utf8' });
    if (made.status !== 0) throw new Error(`${version}: superuser create failed: ${made.stderr || made.stdout}`);
    const port = await freePort(), url = `http://127.0.0.1:${port}`;
    server = spawn(exe, ['serve', `--http=127.0.0.1:${port}`, '--automigrate=false', '--dev=false', ...data], { stdio: 'ignore' });
    for (let i = 0; ; i++) {
      try { if ((await fetch(url + '/api/health')).ok) break; } catch { /* not listening yet */ }
      if (server.exitCode !== null || i > 200) throw new Error(`${version} did not start`);
      await new Promise((r) => setTimeout(r, 50));
    }
    const su = new PocketBase(url);
    su.autoCancellation(false);
    await su.collection('_superusers').authWithPassword(email, password);
    await fillApp(su);
    await su.backups.create('backup.zip');
    const backup = Buffer.from(await (await fetch(`${url}/api/backups/backup.zip?token=${await su.files.getToken()}`)).arrayBuffer());
    const files = zipFiles(backup).filter(([name]) => name !== 'types.d.ts');
    const db = join(dir, 'edit.db');
    writeFileSync(db, files.find(([name]) => name === 'data.db')[1]);
    const edit = new DatabaseSync(db);
    addForeignIndexes(edit);
    edit.exec('VACUUM');
    edit.close();
    writeFileSync(join(target, `${version}.zip`), zipOf(files.map(([name, content]) => [name, name === 'data.db' ? readFileSync(db) : content])));
    console.log(`${version}: tests/lib/pocketbase-data/${version}.zip`);
  } finally {
    if (server && server.exitCode === null) await new Promise((r) => { server.once('exit', r); server.kill(); });
    rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}
