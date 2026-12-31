// What hooks do to answers and records (TASKS B74): values of every kind in a record's expand and custom data, hidden fields
// when an enrich hook doesn't go on, long lists and batches with an enrich hook, the records of a list request replaced,
// a record without an id, a table that changes while a record is saved or read, and finders with odd arguments. One line per
// case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/hook-answers-js-probe.mjs [pb|sb]
import { mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', dir = mkdtempSync(join(tmpdir(), `hook-answers-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), String.raw`
onRecordEnrich((e) => {
  const code = $app.store().get("enrich")
  if (!code) return e.next()
  return new Function("e", code)(e)
}, "notes")
onRecordCreateExecute((e) => { const code = $app.store().get("execute"); if (code) new Function("e", code)(e); return e.next() }, "notes")
onRecordUpdateExecute((e) => { const code = $app.store().get("execute"); if (code) new Function("e", code)(e); return e.next() }, "notes")
onRecordsListRequest((e) => { const code = $app.store().get("list"); if (code) new Function("e", code)(e); return e.next() }, "notes")
routerAdd("POST", "/set", (e) => { for (const [k, v] of Object.entries(e.requestInfo().body)) $app.store().set(k, toString(v)); return e.string(200, "") })
routerAdd("POST", "/run", (e) => { try { const v = new Function("e", e.requestInfo().body.code)(e); return v === undefined ? null : e.json(200, v) } catch (err) { return e.string(200, "throws " + String(err)) } })
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
const mask = (t) => t.replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, (m) => (m.startsWith('2024') || m.startsWith('1970') ? m : '<time>')).replace(/_[a-z0-9]{10}\./g, '_<random>.').replace(/\b(?!note)[a-z0-9]{15}\b/g, '<id>');
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
let su = '';
const call = async (method, path, body, token) => {
  const form = body instanceof FormData, res = await fetch(srv.url + path, { method, headers: { ...(!form && { 'content-type': 'application/json' }), ...(token && { authorization: token }) }, body: body === undefined ? undefined : form ? body : JSON.stringify(body) });
  const text = await res.text(); let shown = text; try { shown = JSON.stringify(sorted(JSON.parse(text))); } catch { /* text */ }
  return { status: res.status, text, line: mask(`${res.status} ${shown}`) };
};
const set = (values) => call('POST', '/set', { enrich: '', execute: '', list: '', ...values });
const run = async (code) => console.log(`${code} -> ${(await call('POST', '/run', { code }, su)).line.slice(0, 700)}`);
try {
  su = JSON.parse((await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text).token;
  const notes = '/api/collections/notes/records', open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await call('POST', '/api/collections', { id: 'hooksnotes00001', name: 'notes', type: 'base', ...open, fields: [{ name: 't', type: 'text' }, { name: 'n', type: 'number' }, { name: 'secret', type: 'text', hidden: true }, { name: 'f', type: 'file', maxSelect: 3 }, { name: 'extra', type: 'text' }, { name: 'j', type: 'json' }] }, su);
  await call('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 100 } }, su);
  await call('POST', notes, { id: 'note00000000001', t: 'one', n: 1, secret: 's', extra: 'x' }, su);
  await call('POST', notes, { id: 'note00000000002', t: 'two', n: 2 }, su);

  console.log('=== values in expand and custom data');
  const values = ['5', '1.5', '-0', '1e21', '"<b>&"', 'null', 'undefined', '[1, "a", null]', '{ b: { c: [1.5] }, a: 1 }', 'new DateTime("2024-01-02 03:04:05Z")', 'new DateTime("2024-01-02 03:04:05Z").time()', '(() => { const r = new Record(new Collection({ type: "base", name: "places", fields: [{ name: "g", type: "geoPoint" }] })); r.set("g", { lon: 1, lat: 2 }); return r.get("g") })()', '$app.findRecordById("notes", "note00000000002")', '[$app.findRecordById("notes", "note00000000002")]', '{ rec: $app.findRecordById("notes", "note00000000002") }', 'r.get("j")', 'r.collection().name', 'new Uint8Array([1, 2])', 'new Set([1, 2])', '10n'];
  for (const v of values) for (const [how, code] of [['setExpand', `r.setExpand({ x: ${v} })`], ['mergeExpand', `r.setExpand({ y: 1 }); r.mergeExpand({ x: ${v} })`], ['set expand', `r.set("expand", { x: ${v} })`], ['custom', `r.set("x", ${v}); r.withCustomData(true)`]]) {
    const x = await call('POST', '/run?fields=x,expand', { code: `const r = $app.findRecordById("notes", "note00000000001"); ${code}; return r` }, su);
    console.log(`${how} ${v}: ${x.line}`);
  }
  await run('const d = new Date(0), r = $app.findRecordById("notes", "note00000000001"); r.set("x", d); r.withCustomData(true); return [JSON.parse(JSON.stringify(r)).x === JSON.parse(JSON.stringify([d.toISOString() && d]))[0] || JSON.parse(JSON.stringify(r)).x.slice(0, 4)]');
  await set({ enrich: 'e.record.setExpand({ total: 5, list: [1, { a: null }] }); return e.next()' });
  for (const q of ['', '?expand=nope', '?fields=t,expand.total', '?fields=expand.list.a']) console.log(`an answer with it ${q}: ${(await call('GET', `${notes}/note00000000001${q}`)).line}`);
  console.log('=== an enrich hook that goes on, or not');
  for (const [name, enrich] of Object.entries({ on: 'return e.next()', 'not on': 'return null', 'shown first': 'e.record.unhide("secret"); return null', 'hidden first': 'e.record.hide("t"); return e.next()', 'hidden after': 'e.next(); e.record.hide("t", "secret")' })) {
    await set({ enrich });
    for (const token of [su, undefined]) console.log(`${name} ${token ? 'superuser' : 'guest'}: ${(await call('GET', `${notes}/note00000000001`, undefined, token)).line} | list ${(await call('GET', `${notes}?perPage=1&sort=id`, undefined, token)).line}`);
  }
  console.log('=== batches and long lists with an enrich hook');
  await set({ enrich: 'e.record.set("x", (e.requestInfo.body.t || "") + e.requestInfo.method); e.record.withCustomData(true); return e.next()' });
  const item = (i) => ({ method: 'POST', url: '/api/collections/notes/records?fields=t,x', body: { id: `note0000000010${i}`, t: `b${i}` } });
  console.log(`batch: ${(await call('POST', '/api/batch', { requests: [item(1), item(2), { method: 'PATCH', url: '/api/collections/notes/records/note00000000101?fields=n,x', body: { 'n+': 5, t: 'up' } }, { method: 'PUT', url: '/api/collections/notes/records?fields=t,x', body: { id: 'note00000000102', t: 'put' } }, { method: 'DELETE', url: '/api/collections/notes/records/note00000000102' }] }, su)).line}`);
  await call('POST', '/api/sql', { query: "INSERT INTO notes (id, t) WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 1000) SELECT printf('many%011d', x), 'm' FROM c" }, su);
  await set({ enrich: 'e.next(); e.record.set("x", 1); e.record.withCustomData(true)' });
  for (const n of [30, 200, 1000]) { const x = await call('GET', `${notes}?perPage=${n}&skipTotal=1`); let made; try { made = JSON.parse(x.text).items.filter((i) => i.x === 1).length; } catch { made = x.line.slice(0, 200); } console.log(`a list of ${n}: ${x.status} ${made} went through the hook`); }
  await run('return $app.findRecordsByFilter("notes", "id ~ \'many\'", "id", 0, 0).length');
  await call('POST', '/api/sql', { query: "DELETE FROM notes WHERE id LIKE 'many%' OR id LIKE 'note000000001%'" }, su);
  console.log('=== the records of a list request');
  for (const list of ['e.records = e.records.slice(0, 1)', 'e.records = []', 'e.records.forEach((x) => { x.set("t", "z") })', 'e.records.sort((a, b) => b.getInt("n") - a.getInt("n"))', 'e.result.items = e.records.slice(0, 1)', 'e.result.totalItems = 9; e.result.page = 3', 'e.records = e.records.slice(0, 1); e.records[0].set("t", "changed")']) { await set({ list }); console.log(`${list}: ${(await call('GET', `${notes}?sort=id&fields=*,-j`)).line}`); }
  console.log('=== what a superuser sees of records that a hook added');
  await call('PATCH', '/api/collections/notes', { fields: [...JSON.parse((await call('GET', '/api/collections/notes', undefined, su)).text).fields, { name: 'r', type: 'relation', collectionId: 'hooksnotes00001', maxSelect: 1 }] }, su);
  await call('PATCH', `${notes}/note00000000002`, { r: 'note00000000001' }, su);
  for (const list of ['', '$app.expandRecords(e.records, ["r"], null)', '$app.expandRecords(e.records, ["r"], (c, ids) => $app.findRecordsByIds(c.id, ids))', '$app.expandRecords(e.records, ["r"], null); e.records[1].expandedOne("r").unhide("secret")', 'e.records = e.records.slice(0, 1)', 'e.records = $app.findRecordsByFilter("notes", "n > 0", "id", 5)', 'e.result.items = $app.findRecordsByFilter("notes", "n > 0", "id", 5)']) {
    await set({ list });
    for (const q of ['', '&expand=r']) console.log(`${list}${q}: ${(await call('GET', `${notes}?sort=id&fields=id,secret,expand.r.id,expand.r.secret${q}`, undefined, su)).line}`);
  }
  await set({});
  console.log('=== a record that a hook changes before it is written');
  for (const execute of ['e.record.set("id", "")', 'e.record.set("id", "note00000000077")', 'e.record.set("t", null)', 'e.record.set("n", "7")']) { await set({ execute }); console.log(`${execute}: ${(await call('POST', `${notes}?fields=id,t,n`, { id: 'note00000000050', t: 'q' })).line}`); }
  for (const id of ['', 'note00000000078', 'note00000000001']) await run(`const x = new Record($app.findCollectionByNameOrId("notes"), { t: "gone" }); $app.save(x); x.set("id", "${id}"); $app.delete(x); return [$app.countRecords("notes", $dbx.hashExp({ t: "gone" })), $app.countRecords("notes", $dbx.hashExp({ id: "note00000000001" }))]`);
  await set({}); console.log(`stored: ${(await call('GET', `${notes}?sort=id&fields=id,t,n`)).line}`);
  console.log('=== a column that is gone while the collection still has its field');
  await set({ execute: '$app.db().newQuery("ALTER TABLE notes DROP COLUMN extra").execute()' });
  const form = new FormData(); form.append('id', 'note00000000060'); form.append('f', new File(['a'], 'left.txt'));
  console.log(`a create with a file: ${(await call('POST', notes, form)).line}`);
  await set({});
  console.log(`its file is gone: ${!readdirSync(join(srv.dataDir, 'storage', 'hooksnotes00001'), { recursive: true }).some((f) => /left_\w+\.txt$/.test(f))}`);
  for (const path of [`${notes}?sort=id`, `${notes}/note00000000001`, `${notes}?filter=extra='x'`, `${notes}?sort=extra`]) console.log(`${path}: ${(await call('GET', path)).line}`);
  await run('return $app.findFirstRecordByFilter("notes", "n = 1").get("extra")'); await run('return $app.findFirstRecordByData("notes", "t", "one").id');
  console.log('=== finders with odd arguments');
  for (const c of ['5', 'null', 'undefined', '{}', '[]', '"nope"', 'true', '$app.findCollectionByNameOrId("notes")']) for (const f of [`findRecordById(${c}, "x")`, `findFirstRecordByFilter(${c}, "id = 'x'")`, `findRecordsByIds(${c}, ["x"])`, `findAuthRecordByEmail(${c}, "x")`]) await run(`return $app.${f}`);
  for (const c of ['"notes"', '5', '$app.findCollectionByNameOrId("users")']) await run(`return $app.findAllOTPsByCollection(${c}).length`);
  await call('PATCH', '/api/collections/users', { oauth2: { enabled: true, providers: [{ name: 'google', clientId: 'a', clientSecret: 'b' }] } }, su);
  await run(`const u = new Record($app.findCollectionByNameOrId("users"), { email: "a@example.test", password: "long-enough-1" }); $app.save(u); for (const [id, day] of [["1", "2024-01-01 00:00:00.000Z"], ["2", "2024-03-01 00:00:00.000Z"], ["3", "2024-02-01 00:00:00.000Z"]]) { const x = new Record($app.findCollectionByNameOrId("_externalAuths")); x.load({ collectionRef: u.collection().id, recordRef: u.id, provider: "p" + id, providerId: id }); $app.save(x); $app.db().newQuery("UPDATE _externalAuths SET created = {:d} WHERE providerId = {:i}").bind({ d: day, i: id }).execute() } return $app.findFirstExternalAuthByExpr($dbx.exp("provider like 'p%'")).providerId()`);
} finally {
  await srv.stop(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
