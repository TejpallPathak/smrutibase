// A storm: many clients at once with random requests (records, files, batches, lists, realtime, sign-ins), while a
// superuser changes collections and settings and makes backups. What must hold: every request is answered, none with a 5xx,
// the server lives, the database is sound, each stored file belongs to a record and each record's files are there, and the
// numbers that were counted up are right. Runs against one server; SmrutiBase by default.
// Usage: node tests/fuzz/storm.mjs [--kind=sb|pb] [--seed=1] [--seconds=25] [--clients=24]
import { mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';
import { random } from './lib.mjs';

const arg = (name, other) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=')[1] ?? other;
const kind = arg('kind', 'sb'), seed = arg('seed', '1'), seconds = Number(arg('seconds', '25')), clients = Number(arg('clients', '24'));
const hooks = mkdtempSync(join(tmpdir(), 'storm-'));
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
onRecordEnrich((e) => { e.record.withCustomData(true); e.record.set("seen", 1); return e.next() }, "items")
onRecordAfterCreateSuccess((e) => { e.next(); $app.runInTransaction((tx) => { const c = tx.findRecordById("totals", "total0000000000"); c.set("made+", 1); tx.save(c) }) }, "items")
routerAdd("GET", "/sum", (e) => { const r = new DynamicModel({ n: 0, c: 0 }); $app.db().newQuery("SELECT coalesce(sum(n), 0) as n, count(*) as c FROM items").one(r); return e.json(200, r) })
// from one account to another, in a transaction inside a transaction; some fail after the first half. An error that is caught
// inside takes nothing back (as in PocketBase, the inner transaction is part of the outer one): 1000 more for each transfer
routerAdd("POST", "/transfer", (e) => {
  const b = e.requestInfo().body
  e.app.runInTransaction((tx) => {
    const from = tx.findRecordById("accounts", b.from); from.set("n-", b.n); tx.save(from)
    if (b.fail === 1) throw new BadRequestError("stopped halfway")
    try { tx.runInTransaction((inner) => { const x = inner.findRecordById("accounts", b.to); x.set("n+", 1000); inner.save(x); throw new Error("inside") }) } catch (_) {}
    tx.runInTransaction((inner) => { const to = inner.findRecordById("accounts", b.to); to.set("n+", b.n); inner.save(to) })
    const log = new Record(tx.findCollectionByNameOrId("transfers")); log.set("n", b.n); log.set("id", b.id); tx.save(log)
    if (b.fail === 2) throw new BadRequestError("stopped at the end")
  })
  return e.json(200, { ok: true })
})

cronAdd("often", "* * * * *", () => { $app.countRecords("items") })
`);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`, '--hooksWatch=false'] });
const answers = {}, wrong = [], slow = [];
let requests = 0, stop = false;
const ask = async (method, path, body, token, options = {}) => {
  const at = performance.now(); requests++;
  try {
    const res = await fetch(server.url + path, { method, signal: AbortSignal.timeout(120_000), headers: { ...(body !== undefined && !(body instanceof FormData) && { 'content-type': 'application/json' }), ...(token && { authorization: token }) }, body: body === undefined ? undefined : body instanceof FormData ? body : JSON.stringify(body) });
    const text = await res.text(), ms = performance.now() - at;
    answers[res.status] = (answers[res.status] ?? 0) + 1;
    if (res.status >= 500 && !options.may?.includes(res.status)) wrong.push(`${res.status} ${method} ${path} ${JSON.stringify(body)?.slice(0, 200)}: ${text.slice(0, 300)}`);
    if (ms > 8000) slow.push(`${(ms / 1000).toFixed(1)} s ${method} ${path}`);
    try { return { status: res.status, data: JSON.parse(text) }; } catch { return { status: res.status, data: text }; }
  } catch (e) { answers.none = (answers.none ?? 0) + 1; if (!stop || e.name === 'TimeoutError') wrong.push(`no answer (${e.cause?.code ?? e.name}) ${method} ${path} after ${((performance.now() - at) / 1000).toFixed(1)} s`); return { status: 0, data: {} }; }
};
let failed = true;
try {
  const su = (await ask('POST', '/api/collections/_superusers/auth-with-password', { identity: server.email, password: server.password })).data.token, open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await ask('POST', '/api/collections', { name: 'totals', type: 'base', ...open, fields: [{ name: 'made', type: 'number' }] }, su);
  await ask('POST', '/api/collections/totals/records', { id: 'total0000000000', made: 0 }, su);
  await ask('POST', '/api/collections', { id: 'stormitems00001', name: 'items', type: 'base', ...open, fields: [{ name: 't', type: 'text' }, { name: 'n', type: 'number' }, { name: 'f', type: 'file', maxSelect: 5 }] }, su);
  await ask('PATCH', '/api/collections/items', { fields: [...(await ask('GET', '/api/collections/items', undefined, su)).data.fields, { name: 'parent', type: 'relation', collectionId: 'stormitems00001', maxSelect: 1, cascadeDelete: false }] }, su);
  await ask('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 50 } }, su);
  await ask('POST', '/api/collections', { name: 'accounts', type: 'base', ...open, fields: [{ name: 'n', type: 'number' }] }, su); await ask('POST', '/api/collections', { name: 'transfers', type: 'base', ...open, fields: [{ name: 'n', type: 'number' }] }, su);
  const accounts = Array.from({ length: 8 }, (_, i) => `account${String(i).padStart(8, '0')}`); for (const id of accounts) await ask('POST', '/api/collections/accounts/records', { id, n: 1000 }, su);
  const users = [];
  for (let i = 0; i < 4; i++) { const email = `u${i}@example.test`; await ask('POST', '/api/collections/users/records', { email, password: 'long-enough-1', passwordConfirm: 'long-enough-1' }, su); users.push((await ask('POST', '/api/collections/users/auth-with-password', { identity: email, password: 'long-enough-1' })).data.token); }
  let made = 0, added = 0, moved = 0; const live = [], sent = new Map();
  const create = async (r) => {
    const id = r.id(), files = r.chance(0.3) ? 1 + r.int(3) : 0; let body = { id, t: 'x'.repeat(r.int(50)), n: 0, parent: live.length && r.chance(0.3) ? r.pick(live) : '' };
    if (files) { const form = new FormData(); for (const [k, v] of Object.entries(body)) form.append(k, String(v)); for (let i = 0; i < files; i++) form.append('f', new File([Buffer.alloc(r.int(3000), 65 + i)], `f${i}.txt`)); body = form; }
    const x = await ask('POST', '/api/collections/items/records', body, r.pick(users)); sent.set(id, [x.status, x.data.message]); if (x.status === 200) { made++; live.push(id); }
  };
  const client = async (n) => {
    const r = random(`storm:${seed}:${n}`);
    while (!stop) await r.of([5, () => create(r)], [6, async () => { if (!live.length) return; if ((await ask('PATCH', `/api/collections/items/records/${r.pick(live)}`, { 'n+': 1 }, r.pick(users))).status === 200) added++; }],
      [1, async () => { if (!live.length) return; const form = new FormData(); form.append('f+', new File(['new'], 'n.txt')); const id = r.pick(live), x = await ask('PATCH', `/api/collections/items/records/${id}`, form); sent.set(id, [...(sent.get(id) ?? []), 'f+', x.status]); }], [6, () => ask('GET', `/api/collections/items/records?perPage=${r.pick([1, 30, 200])}&filter=${encodeURIComponent(r.pick(["n > 1", "t ~ 'xx'", "parent.n >= 0", "items_via_parent.t != ''"]))}&expand=parent&sort=${r.pick(['-created', 'n', '@random'])}`)],
      [3, () => live.length && ask('GET', `/api/collections/items/records/${r.pick(live)}`)], [1, () => ask('POST', '/api/collections/users/auth-with-password', { identity: `u${r.int(4)}@example.test`, password: r.chance(0.7) ? 'long-enough-1' : 'wrong' })],
      [1, async () => { const ids = Array.from({ length: 5 }, () => r.id()), bad = r.chance(0.3); const x = await ask('POST', '/api/batch', { requests: [...ids.map((id) => ({ method: 'POST', url: '/api/collections/items/records', body: { id, n: 0, t: 'batch' } })), ...(bad ? [{ method: 'PATCH', url: '/api/collections/items/records/nope', body: {} }] : [])] }, r.pick(users)); if (x.status === 200) { made += 5; live.push(...ids); } }],
      [1, async () => { const c = new AbortController(); try { const res = await fetch(server.url + '/api/realtime', { signal: c.signal }), first = new TextDecoder().decode((await res.body.getReader().read()).value), clientId = first.match(/"clientId":"([^"]+)"/)[1]; await ask('POST', '/api/realtime', { clientId, subscriptions: ['items/*', 'totals/*'] }); await new Promise((d) => setTimeout(d, r.int(400))); } catch { /* the server may be stopping */ } c.abort(); }],
      [2, async () => { const [from, to] = r.some(accounts, 2).concat(accounts).slice(0, 2); if (from !== to && (await ask('POST', '/transfer', { from, to, n: 1 + r.int(9), id: r.id(), fail: r.pick([0, 0, 0, 1, 2]) })).status === 200) moved++; }],
      [1, () => ask('GET', '/sum')], [0.5, () => ask('GET', '/api/collections/items/records', undefined, 'not.a.token')]);
  };
  const admin = async () => {
    const r = random(`storm:${seed}:admin`); let k = 0;
    while (!stop) {
      await r.of([3, async () => { const c = (await ask('GET', '/api/collections/items', undefined, su)).data; if (!c.fields) return; const extra = c.fields.filter((f) => f.name.startsWith('extra')); await ask('PATCH', '/api/collections/items', { fields: extra.length > 1 ? c.fields.filter((f) => f !== extra[0]) : [...c.fields, { name: `extra${k++}`, type: r.pick(['text', 'number', 'json', 'select']), values: ['a'] }], indexes: r.chance(0.5) ? ['CREATE INDEX idx_storm_n ON items (n)'] : [] }, su); }],
        [2, () => ask('PATCH', '/api/settings', { meta: { appName: `storm ${k++}` }, logs: { maxDays: 5 } }, su)], [1, async () => { const name = `b${k++}.zip`; const x = await ask('POST', '/api/backups', { name }, su); if (x.status === 204) await ask('DELETE', `/api/backups/${name}`, undefined, su); }],
        [1, () => ask('GET', '/api/logs/stats', undefined, su)], [1, () => ask('POST', '/api/collections', { name: `other${k++}`, type: 'base', listRule: '', fields: [{ name: 'a', type: 'text' }] }, su)], [1, () => ask('POST', '/api/crons/__pbDBOptimize__', undefined, su)]);
      await new Promise((d) => setTimeout(d, r.int(250)));
    }
  };
  setTimeout(() => { stop = true; }, seconds * 1000);
  await Promise.all([...Array.from({ length: clients }, (_, n) => client(n)), admin()]);
  // ---- what must hold ----
  const sql = async (query) => (await ask('POST', '/api/sql', { query }, su)).data.rows;
  const sum = (await ask('GET', '/sum')).data, total = (await ask('GET', '/api/collections/totals/records/total0000000000')).data.made;
  const check = (what, is, should) => { if (JSON.stringify(is) !== JSON.stringify(should)) wrong.push(`${what}: ${JSON.stringify(is)}, not ${JSON.stringify(should)}`); };
  check('records', sum.c, made); check('n+ applied', sum.n, added); check('counted by the hook', total, made);
  const money = await sql('SELECT sum(n) FROM accounts'); check('the money of all accounts', Number(money?.[0]?.[0]), 8000 + 1000 * moved); check('transfers that were stored', Number((await sql('SELECT count(*) FROM transfers'))?.[0]?.[0]), moved);
  check('the database', await sql('PRAGMA integrity_check'), [['ok']]);
  const named = (await sql("SELECT group_concat(items.id || '/' || je.value) FROM items, json_each(items.f) je"))?.[0]?.[0]?.split(',') ?? [], folder = join(server.dataDir, 'storage', 'stormitems00001');
  const rows = (await sql('SELECT count(*) FROM items, json_each(items.f) je'))?.[0]?.[0];
  let stored = []; try { stored = readdirSync(folder, { recursive: true }).map((f) => f.replaceAll('\\', '/')).filter((f) => f.includes('/') && !f.endsWith('.attrs')); } catch { /* none */ }
  check('files on disk', stored.length, Number(rows));
  check('files without a record', stored.filter((f) => !named.includes(f)), []); check('records without their file', named.filter((f) => !stored.includes(f)), []);
  if (process.env.STORM_WHY) for (const f of stored.filter((x) => !named.includes(x))) console.log('orphan', f, JSON.stringify(await sql(`SELECT id, f FROM items WHERE id = '${f.split('/')[0]}'`)), JSON.stringify(sent.get(f.split('/')[0])));
  const temporary = readdirSync(server.dataDir).filter((f) => /tmp|temp/i.test(f) && !/^\.[ps]b_temp/.test(f)); if (temporary.length) wrong.push(`left in the data folder: ${temporary.join(' ')}`);
  failed = wrong.length > 0;
  console.log(`${kind}, seed ${seed}: ${requests} requests in ${seconds} s by ${clients} clients, answers ${JSON.stringify(answers)}, ${made} records, ${rows} files, ${moved} transfers`);
} finally {
  const said = server.stderr().split('\n').filter((l) => /rror|xception|anic/.test(l));
  await server.stop(); rmSync(hooks, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  for (const [title, list] of [['wrong', wrong], ['slow', slow], ['said by the server', said]]) if (list.length) console.log(`${title} (${list.length}):\n  ${[...new Set(list.map((l) => l.replace(/\d{7,}|[a-z0-9]{15}/g, '#')))].slice(0, 12).join('\n  ')}`);
}
console.log(failed ? 'Storm: FAILED' : 'Storm: all held');
process.exit(failed ? 1 : 0);
