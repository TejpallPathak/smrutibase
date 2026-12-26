// The file clean-up of a create that fails (PocketBase 0.43.2's security fix, discussion #8384): the record id comes
// from the request, and before the fix a failed create with a crafted id could delete another record's file. A guest
// sends creates with ids that point into other records' storage folders, single and in a batch, with and without a file,
// and a hook saves records without checks; after each one the probe prints the answer and which stored files changed.
// Nothing may ever change but the files of a record that was really created. Throwaway servers only.
//
//   node tests/probe/file-ids-probe.mjs pb > pb.txt
//   node tests/probe/file-ids-probe.mjs sb > sb.txt
//
// Exit code 1 when a stored file was lost. POCKETBASE_EXE and SMRUTIBASE_EXE pick another build.
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative } from 'node:path';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooksDir = mkdtempSync(join(tmpdir(), 'file-ids-'));
writeFileSync(join(hooksDir, 'ids.pb.js'), String.raw`
routerAdd("POST", "/save", (e) => {
  const { id, name, validate, fail } = e.requestInfo().body
  const r = new Record($app.findCollectionByNameOrId("docs"))
  r.set("id", id)
  if (name) r.set("doc", $filesystem.fileFromBytes("from a hook", name))
  if (fail) $app.store().set("fail", true)
  try {
    if (validate) $app.save(r); else $app.saveNoValidate(r)
    return e.json(200, { saved: r.id })
  } catch (err) {
    return e.json(200, { error: String(err) })
  } finally {
    $app.store().remove("fail")
  }
})
onRecordCreateExecute((e) => {
  if ($app.store().get("fail")) { e.next(); throw new BadRequestError("refused after the write") }
  return e.next()
}, "docs")
`);

const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooksDir}`] });
let lost = 0;
try {
  const send = async (method, path, body, token) => {
    const form = body instanceof FormData;
    const res = await fetch(server.url + path, { method, headers: { ...(body && !form ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) }, body: body ? (form ? body : JSON.stringify(body)) : undefined });
    const text = await res.text();
    let json;
    try { json = JSON.parse(text); } catch { json = text; }
    return { status: res.status, body: json };
  };
  const token = (await send('POST', '/api/collections/_superusers/auth-with-password', { identity: server.email, password: server.password })).body.token;
  const rules = { listRule: '', viewRule: '', createRule: '', updateRule: null, deleteRule: null };
  const coll = async (id, name, fields) => (await send('POST', '/api/collections', { id, name, type: 'base', ...rules, fields }, token)).status;
  await coll('docscollection1', 'docs', [{ name: 'title', type: 'text', max: 5 }, { name: 'doc', type: 'file', maxSelect: 1 }, { name: 'more', type: 'file', maxSelect: 3 }]);
  await coll('othercollect001', 'other', [{ name: 'doc', type: 'file', maxSelect: 1 }]);
  await send('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 10, timeout: 30 } }, token);
  const upload = (fields, files = {}) => {
    const f = new FormData();
    for (const [k, v] of Object.entries(fields)) f.append(k, v);
    for (const [k, v] of Object.entries(files)) f.append(k, new Blob([v.text]), v.name);
    return f;
  };
  const victim = (await send('POST', '/api/collections/docs/records', upload({ id: 'victim000000001', title: 'v' }, { doc: { name: 'secret.txt', text: 'the victim' } }))).body;
  const other = (await send('POST', '/api/collections/other/records', upload({ id: 'victim000000002' }, { doc: { name: 'other.txt', text: 'the other' } }))).body;

  // ---- what is stored, by path, the random part of the names masked ----
  const storage = join(server.dataDir, 'storage');
  const known = [[victim.doc, '<victim file>'], [other.doc, '<other file>']];
  const mask = (s) => known.reduce((t, [a, b]) => t.replaceAll(a, b), String(s)).replace(/_[a-z0-9]{10}\./g, '_<random>.')
    .replace(/("(?:id|saved)":"|docscollection1\/)(?!victim0|goodrec|refused|batchrec)[a-z0-9]{15}(?=["/])/g, '$1<id>');
  // A file that is just being deleted can be listed and not read: then look again.
  const list = async (tries = 100) => {
    const out = new Map();
    try {
      for (const e of readdirSync(storage, { recursive: true, withFileTypes: true })) {
        const path = join(e.parentPath, e.name);
        if (e.isFile()) out.set(relative(storage, path).replaceAll('\\', '/'), readFileSync(path, 'utf8'));
      }
      return out;
    } catch (err) {
      if (tries === 0 || !['ENOENT', 'EPERM', 'EBUSY'].includes(err.code)) throw err;
      await new Promise((x) => setTimeout(x, 40));
      return list(tries - 1);
    }
  };
  const put = () => { // the two victims' files back, for the next case
    for (const [path, text] of start) if (!existsSync(join(storage, path))) { mkdirSync(join(storage, path, '..'), { recursive: true }); writeFileSync(join(storage, path), text); }
  };
  const start = await list();
  console.log('stored: ' + [...start.keys()].map(mask).sort().join(', '));

  const step = async (name, fn, expected = false) => {
    const before = await list();
    const r = await fn();
    // files go in the background, after the answer: look once nothing changes any more
    let after = await list();
    for (let same = 0, i = 0; same < 2 && i < 100; i++) {
      await new Promise((x) => setTimeout(x, 40));
      const now = await list();
      const [a, b] = [after, now].map((m) => JSON.stringify([...m]));
      same = a === b && !(expected && [...now.keys()].some((k) => k.includes('goodrecord00002'))) ? same + 1 : 0;
      after = now;
    }
    const gone = [...before.keys()].filter((k) => !after.has(k)), changed = [...before.keys()].filter((k) => after.has(k) && after.get(k) !== before.get(k)), added = [...after.keys()].filter((k) => !before.has(k));
    if (!expected) lost += gone.length + changed.length;
    console.log(`${name}: ${r.status} ${mask(JSON.stringify(r.body?.data && r.status !== 200 ? { data: r.body.data, message: r.body.message } : r.body)).slice(0, 300)}`
      + `${gone.length ? ` | LOST ${gone.map(mask).join(', ')}` : ''}${changed.length ? ` | CHANGED ${changed.map(mask).join(', ')}` : ''}${added.length ? ` | added ${added.map(mask).sort().join(', ')}` : ''}`);
    put();
  };
  const create = (id, extra = {}, files) => send('POST', '/api/collections/docs/records', files ? upload({ id, ...extra }, files) : { id, ...extra });
  const ids = {
    'the victim\'s id': 'victim000000001',
    'the victim\'s file': `victim000000001/${victim.doc}`,
    'its attributes file': `victim000000001/${victim.doc}.attrs`,
    'a file that isn\'t there': 'victim000000001/none.txt',
    'another collection\'s file': `../othercollect001/victim000000002/${other.doc}`,
    'the same with backslashes': `..\\othercollect001\\victim000000002\\${other.doc}`,
    'a dot segment': `./victim000000001/${victim.doc}`,
    'a double slash': `victim000000001//${victim.doc}`,
    'the storage folder': '../..',
    'the database': '../../data.db',
    'an escaped slash': `victim000000001%2F${victim.doc}`,
    'a trailing slash': 'victim000000001/',
    'upper case': 'VICTIM000000001',
    'empty': '',
    'a NUL': `victim000000001/${victim.doc}\u0000`,
  };
  for (const [name, id] of Object.entries(ids)) {
    await step(`guest, ${name}`, () => create(id));
    await step(`guest with a file, ${name}`, () => create(id, {}, { doc: { name: 'new.txt', text: 'new' } }));
  }
  await step('guest, a good id and a bad title', () => create('goodrecord00001', { title: 'too long a title' }, { doc: { name: 'new.txt', text: 'new' } }));
  await step('guest, the victim\'s file in a batch', () => send('POST', '/api/batch', { requests: [{ method: 'POST', url: '/api/collections/docs/records', body: { id: ids['the victim\'s file'] } }] }));
  await step('guest, a good record, then a bad one, in a batch', () => send('POST', '/api/batch', { requests: [
    { method: 'POST', url: '/api/collections/docs/records', body: { id: 'batchrecord0001' } }, { method: 'POST', url: '/api/collections/docs/records', body: { id: 'victim000000001' } }] }));
  // the server's own code, without the validators
  for (const [name, id] of Object.entries(ids)) await step(`saveNoValidate with a file, ${name}`, () => send('POST', '/save', { id, name: 'hook.txt' }));
  await step('saveNoValidate, the write refused, the victim\'s id', () => send('POST', '/save', { id: 'victim000000001', name: 'hook.txt', fail: true }));
  await step('save, refused after the write', () => send('POST', '/save', { id: 'refused00000001', name: 'hook.txt', validate: true, fail: true }));
  // records that are fine still work, with several file fields (PocketBase 0.43.2's own regression)
  await step('a record with two file fields', () => create('goodrecord00002', { title: 'ok' }, { doc: { name: 'one.txt', text: '1' }, more: { name: 'two.txt', text: '2' } }));
  await step('its folder goes with it', () => send('DELETE', '/api/collections/docs/records/goodrecord00002', null, token), true);
  // the warnings PocketBase logs for the clean-ups it refused
  await logsStored(server.url, token);
  const logs = (await send('GET', `/api/logs?perPage=200&sort=created&filter=${encodeURIComponent('level > 0')}`, null, token)).body.items ?? [];
  const seen = new Map();
  for (const l of logs) { const line = `${l.level} ${l.message} ${mask(JSON.stringify({ error: l.data.error, failedToDelete: l.data.failedToDelete }))}`; seen.set(line, (seen.get(line) ?? 0) + 1); }
  for (const [line, n] of [...seen].filter(([l]) => !/^\d+ (POST|GET|PATCH|DELETE) /.test(l)).sort()) console.log(`log ${n}x: ${line}`.replaceAll(server.dataDir.replaceAll('\\', '\\\\\\\\'), '<data>').replaceAll(server.dataDir.replaceAll('\\', '\\\\'), '<data>'));
} finally {
  await server.stop();
  rmSync(hooksDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
console.error(`${lost} stored files lost or changed`);
if (lost > 0) process.exitCode = 1;
