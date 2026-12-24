// Probe: S3 storage (B5 part 2) - record files and backups on an S3-compatible server, POST /api/settings/test/s3,
// and what each step sends to S3. Uses the fake S3 server in tests/lib/s3.mjs (signatures checked on every request).
// Prints one line per case and per S3 request, so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/s3-probe.mjs [pb|sb]
// Multipart parts go up 5 at a time, in any order: they are printed by number.
// Expected difference: backup zips differ in size, because the two servers' data.db files differ.
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { makePng, pngSize, startServer } from '../lib/servers.mjs';
import { startS3 } from '../lib/s3.mjs';

const kind = process.argv[2] ?? 'pb';
const s3 = await startS3({ buckets: ['files', 'backups'], pageCap: 2 });
const srv = await startServer(kind);
const norm = (x) => (typeof x === 'string' ? x : JSON.stringify(x))
  ?.replace(/[ps]b_settings_test_[A-Za-z0-9]{5}/g, '<test>')
  .replace(/(?<![A-Za-z0-9])[a-z0-9]{15}(?![A-Za-z0-9])/g, '<id>')
  .replace(/pbc_\d+/g, '<colid>')
  .replace(/_[a-z0-9]{10}\.(\w+)/g, '_<rand>.$1')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>')
  .replace(/127\.0\.0\.1:\d+/g, '127.0.0.1:<port>')
  .replace(/upload\d+/g, '<upload>')
  .replace(/boundary=[0-9a-f]{60}/g, 'boundary=<hex>')
  .replace(/"continuation-token":"[^"]+"/g, '"continuation-token":"<token>"')
  .replace(/[a-z0-9]{11}_<rand>/g, '<short>_<rand>'); // names under 3 characters get a random stem
const sorted = (o) => Object.fromEntries(Object.entries(o ?? {}).sort(([a], [b]) => (a < b ? -1 : 1)));
const s3log = async (label) => {
  // A deleted record's folder is removed after the answer: wait until S3 has been quiet for a moment.
  for (let seen = -1; seen !== s3.log.length;) { seen = s3.log.length; await new Promise((r) => setTimeout(r, 150)); }
  const entries = s3.log.splice(0), part = (e) => Number(e.query?.partNumber ?? 0);
  for (let i = 0; i < entries.length; i++) {
    let end = i;
    while (end < entries.length && part(entries[end])) end++;
    if (end - i > 1) entries.splice(i, end - i, ...entries.slice(i, end).sort((a, b) => part(a) - part(b)));
    i = Math.max(i, end - 1);
  }
  for (const e of entries) {
    // Thumbs are compared by their dimensions (PNG compression differs between Go's and .NET's encoders).
    const size = (e.key ?? '').includes('/thumbs_') && e.method === 'PUT' ? '<thumb>' : e.size;
    console.log(`  s3 ${label}: ${e.method} ${norm(e.bucket ?? '')}/${norm(e.key ?? '')} ${norm(e.query ?? {})} ${norm(sorted(e.headers))} size=${size} -> ${e.status}`);
  }
};
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response ?? String(e))}`); }
    await s3log(label);
  };
  const s3settings = (extra = {}) => ({ enabled: true, bucket: 'files', region: s3.region, endpoint: s3.url, accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true, ...extra });
  const raw = async (path, init = {}) => {
    const res = await fetch(srv.url + path, { ...init, headers: { Authorization: su.authStore.token, ...(init.headers ?? {}) } });
    const text = await res.text();
    return `${res.status} ${text}`;
  };

  // ---- test/s3 before anything is enabled, and its validation
  await show('test storage, disabled', () => su.settings.testS3('storage'));
  await show('test backups, disabled', () => su.settings.testS3('backups'));
  await show('test empty body', () => raw('/api/settings/test/s3', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' }));
  await show('test bad name', () => raw('/api/settings/test/s3', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"filesystem":"x"}' }));
  await show('test invalid json', () => raw('/api/settings/test/s3', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{' }));
  await show('test guest', () => fetch(srv.url + '/api/settings/test/s3', { method: 'POST', body: '{"filesystem":"storage"}', headers: { 'Content-Type': 'application/json' } }).then(async (r) => `${r.status} ${await r.text()}`));

  // ---- enable S3 for files
  await show('enable s3', async () => (await su.settings.update({ s3: s3settings() })).s3);
  await show('test storage', () => su.settings.testS3('storage'));
  await show('settings after', async () => (await su.settings.getAll()).s3);

  // wrong credentials and a broken server
  await su.settings.update({ s3: s3settings({ secret: 'wrong-secret' }) });
  await show('test wrong secret', () => su.settings.testS3('storage'));
  await su.settings.update({ s3: s3settings({ accessKey: 'nobody' }) });
  await show('test wrong key', () => su.settings.testS3('storage'));
  await su.settings.update({ s3: s3settings({ bucket: 'missing' }) });
  await show('test missing bucket', () => su.settings.testS3('storage'));
  await su.settings.update({ s3: s3settings({ region: 'eu-west-1' }) });
  await show('test wrong region', () => su.settings.testS3('storage'));
  await su.settings.update({ s3: s3settings({ endpoint: 'http://127.0.0.1:9' }) });
  await show('test closed port', () => su.settings.testS3('storage'));
  await su.settings.update({ s3: s3settings() });
  s3.state.down = true;
  await show('test s3 down', () => su.settings.testS3('storage'));
  s3.state.down = false;

  // ---- record files on S3
  await show('collection', async () => {
    const c = await su.collections.create({
      name: 's3files', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '',
      fields: [{ name: 'title', type: 'text' }, { name: 'docs', type: 'file', maxSelect: 5, maxSize: 10 << 20, thumbs: ['20x20', '0x10'] }],
    });
    return c.name;
  });
  const png = await makePng(64, 48);
  const big = Buffer.alloc(7 << 20, 7); // over PocketBase's 6 MB multipart threshold
  big.write('just some text\n');
  const form = new FormData();
  form.append('title', 'first');
  form.append('docs', new Blob([png], { type: 'image/png' }), 'Photo One.png');
  form.append('docs', new Blob(['hello s3\n'], { type: 'text/plain' }), 'notes.txt');
  form.append('docs', new Blob([big]), 'big.bin');
  let rec;
  await show('create with files', async () => (rec = await su.collection('s3files').create(form)));
  for (const k of s3.keys('files')) {
    const o = s3.object('files', k);
    console.log(`  object ${norm(k)}: type=${o.type} meta=${norm(o.meta)} size=${o.body.length}`);
  }

  const fileUrl = (name, q = '') => `/api/files/s3files/${rec.id}/${name}${q}`;
  const served = async (path, init) => {
    const res = await fetch(srv.url + path, init);
    const body = Buffer.from(await res.arrayBuffer());
    const h = ['content-type', 'content-disposition', 'content-length', 'content-range', 'accept-ranges', 'cache-control', 'content-security-policy']
      .map((n) => `${n}=${res.headers.get(n)}`).join(' ');
    const lm = res.headers.get('last-modified');
    // PNG thumbs are compared by their dimensions: Go's and .NET's PNG encoders compress differently.
    const thumb = /[?&]thumb=/.test(path) && res.headers.get('content-type') === 'image/png';
    if (res.status >= 400) return `${res.status} ${res.headers.get('content-type')} ${body}`;
    return thumb
      ?`${res.status} ${h.replace(/content-length=\d+/, 'content-length=<thumb>')} last-modified=${lm ? 'set' : 'none'} image=${pngSize(body)}`
      : `${res.status} ${h} last-modified=${lm ? 'set' : 'none'} body=${body.length}`;
  };
  const [photo, notes, bigName] = rec.docs;
  await show('get png', () => served(fileUrl(photo)));
  await show('get txt', () => served(fileUrl(notes)));
  await show('get txt download', () => served(fileUrl(notes, '?download=1')));
  await show('head txt', () => served(fileUrl(notes), { method: 'HEAD' }));
  await show('range txt', () => served(fileUrl(notes), { headers: { Range: 'bytes=2-5' } }));
  await show('range txt suffix', () => served(fileUrl(notes), { headers: { Range: 'bytes=-3' } }));
  await show('range two parts', () => served(fileUrl(notes), { headers: { Range: 'bytes=0-1,4-5' } }));
  await show('range bad', () => served(fileUrl(notes), { headers: { Range: 'bytes=100-200' } }));
  const lastModified = (await fetch(srv.url + fileUrl(notes))).headers.get('last-modified');
  s3.log.length = 0;
  await show('if-modified-since', () => served(fileUrl(notes), { headers: { 'If-Modified-Since': lastModified } }));
  console.log(`last-modified matches S3: ${lastModified === s3.object('files', `${rec.collectionId}/${rec.id}/${notes}`).modified.toUTCString()}`);
  await show('get big', () => served(fileUrl(bigName)));
  await show('thumb 100x100', () => served(fileUrl(photo, '?thumb=100x100')));
  await show('thumb 100x100 again', () => served(fileUrl(photo, '?thumb=100x100')));
  await show('thumb 20x20', () => served(fileUrl(photo, '?thumb=20x20')));
  await show('thumb 0x10', () => served(fileUrl(photo, '?thumb=0x10')));
  await show('thumb not allowed', () => served(fileUrl(photo, '?thumb=30x30')));
  await show('thumb of txt', () => served(fileUrl(notes, '?thumb=100x100')));
  await show('missing file', () => served(`/api/files/s3files/${rec.id}/nothere.txt`));
  for (const k of s3.keys('files')) console.log(`  key ${norm(k)} type=${s3.object('files', k).type}`);

  // update: add one, remove one; then delete the record
  const upd = new FormData();
  upd.append('docs+', new Blob(['added\n']), 'added.txt');
  upd.append('docs-', photo);
  await show('update add+remove', async () => (rec = await su.collection('s3files').update(rec.id, upd)));
  await new Promise((r) => setTimeout(r, 300));
  await s3log('after update');
  for (const k of s3.keys('files')) console.log(`  key ${norm(k)}`);
  await show('delete record', () => su.collection('s3files').delete(rec.id));
  await new Promise((r) => setTimeout(r, 500));
  await s3log('after delete');
  console.log(`  keys left: ${norm(s3.keys('files'))}`);

  // S3 failing during uploads and downloads
  const f2 = new FormData();
  f2.append('docs', new Blob(['x\n']), 'x.txt');
  let rec2;
  await show('create ok', async () => (rec2 = await su.collection('s3files').create(f2)));
  s3.state.down = true;
  const f3 = new FormData();
  f3.append('docs', new Blob(['y\n']), 'y.txt');
  await show('create while s3 down', () => su.collection('s3files').create(f3));
  await show('get while s3 down', () => served(`/api/files/s3files/${rec2.id}/${rec2.docs[0]}`));
  await show('list while s3 down', async () => (await su.collection('s3files').getList(1, 10)).totalItems);
  s3.state.down = false;
  await show('records after', async () => (await su.collection('s3files').getFullList()).map((r) => r.docs));
  await su.settings.update({ s3: s3settings({ endpoint: 'http://127.0.0.1:9' }) });
  await show('get with closed port', () => served(`/api/files/s3files/${rec2.id}/${rec2.docs[0]}`));
  await su.settings.update({ s3: { enabled: false } });
  await show('get after disabling s3', () => served(`/api/files/s3files/${rec2.id}/${rec2.docs[0]}`));

  // ---- backups on S3
  await show('enable backups s3', async () => (await su.settings.update({ backups: { s3: s3settings({ bucket: 'backups' }) } })).backups);
  await show('test backups', () => su.settings.testS3('backups'));
  await show('backup create', () => su.backups.create('probe_s3.zip'));
  await new Promise((r) => setTimeout(r, 300));
  await s3log('after backup');
  for (const k of s3.keys('backups')) {
    const o = s3.object('backups', k);
    console.log(`  object ${k}: type=${o.type} meta=${norm(o.meta)}`);
  }
  await show('backup list', async () => (await su.backups.getFullList()).map((b) => ({ key: b.key, size: typeof b.size, modified: typeof b.modified })));
  await show('backup download', async () => {
    const token = await su.files.getToken();
    const res = await fetch(su.backups.getDownloadURL(token, 'probe_s3.zip'));
    const body = Buffer.from(await res.arrayBuffer());
    return `${res.status} ${res.headers.get('content-type')} ${res.headers.get('content-disposition')} zip=${body.subarray(0, 2).toString('latin1') === 'PK'}`;
  });
  await show('backup download missing', async () => {
    const token = await su.files.getToken();
    const res = await fetch(su.backups.getDownloadURL(token, 'nothere.zip'));
    return `${res.status} ${await res.text()}`;
  });
  await show('backup upload', async () => {
    const zip = s3.object('backups', 'probe_s3.zip').body;
    const fd = new FormData();
    fd.append('file', new Blob([zip], { type: 'application/zip' }), 'uploaded.zip');
    return su.backups.upload(fd);
  });
  await show('backup upload duplicate', async () => {
    const zip = s3.object('backups', 'probe_s3.zip').body;
    const fd = new FormData();
    fd.append('file', new Blob([zip], { type: 'application/zip' }), 'uploaded.zip');
    return su.backups.upload(fd);
  });
  await show('backup create duplicate', () => su.backups.create('probe_s3.zip'));
  await show('backup list 2', async () => (await su.backups.getFullList()).map((b) => b.key).sort());
  await show('backup delete', () => su.backups.delete('uploaded.zip'));
  await show('backup delete missing', () => su.backups.delete('nothere.zip'));
  s3.state.down = true;
  await show('backup list while down', () => su.backups.getFullList());
  await show('backup create while down', () => su.backups.create('down.zip'));
  s3.state.down = false;
  console.log(`  backups left: ${norm(s3.keys('backups'))}`);
} finally {
  await srv.stop();
  await s3.stop();
}
