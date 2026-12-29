// Values that a hook puts into records and queries (TASKS B79): dates that keep the place they were made in, records found by
// a date, texts with control characters and numbers that JSON doesn't have (NaN, Infinity) in json and number fields, and
// what a save and an answer make of them. Expressions first, one line each; then records saved by a hook and read through
// the API. The same on PocketBase and SmrutiBase.
// Usage: node tests/probe/record-values-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', dir = mkdtempSync(join(tmpdir(), `record-values-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => {
  const S = (v) => (v === undefined ? "undefined" : typeof v === "number" ? (Object.is(v, -0) ? "-0" : String(v)) : typeof v === "string" ? JSON.stringify(v) : Array.isArray(v) ? "[" + v.map(S).join(", ") + "]" : JSON.stringify(v) + " " + String(v))
  const code = e.requestInfo().body.code
  try { const v = new Function("e", code)(e); return code.includes("e.json") ? null : e.string(200, S(v)) } catch (err) { return e.string(200, "throws " + String(err)) }
})
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
let su = '';
const call = async (method, path, body) => { const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(su && { authorization: su }) }, body: body && JSON.stringify(body) }); return { status: res.status, text: await res.text() }; };
const mask = (t) => t.replace(/unable to (unmarshal|marshal)/g, 'cannot $1').replace(/( within "\/json") after offset \d+/, '$1').replace(/\b20(?!2[34])\d\d-\d\d-\d\d[ T]\d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/\b20(?:2[5-9]|[3-9]\d)-\d\d-\d\d[ T]\d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/\b[a-z0-9]{15}\b/g, (id) => (/^rec/.test(id) ? id : '<id>'));
const run = async (code) => { const full = /\breturn\b/.test(code) ? code : `return ${code}`; console.log(mask(`${code} -> ${(await call('POST', '/run', { code: full })).text}`).slice(0, 900)); };
try {
  su = JSON.parse((await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text).token;
  await call('POST', '/api/collections', { id: 'recvalues000001', name: 'vals', type: 'base', fields: ['text', 'number', 'json', 'date', 'bool', 'editor', 'geoPoint'].map((type) => ({ name: type, type })) });

  console.log('=== dates keep their place');
  const dates = ['new DateTime("2024-07-01 12:00:00.000Z")', 'new DateTime("2024-07-01T12:00:00+02:00")', 'new DateTime("2024-07-01 12:00:00", "Europe/Berlin")', 'new DateTime("2024-07-01 12:00:00", "Asia/Tokyo")', 'new DateTime("2024-07-01 12:00:00", "Nope/Nope")', 'new DateTime("2024-07-01 12:00:00.000Z").add(3600000000000)'];
  for (const d of dates) for (const f of ['', '.unix()', '.time().string()', '.time().location().string()', '.time().hour()', '.addDate(0, 8, 0).string()', '.addDate(0, 8, 0).time().hour()', '.time().zone()', '.isZero()', '.sub(new DateTime("2024-01-01 00:00:00.000Z")).hours()', '.equal(new DateTime("2024-07-01 10:00:00.000Z"))']) await run(`${d}${f}`);
  await run('const d = new DateTime(); return [d.isZero(), Math.abs(d.time().unix() * 1000 - Date.now()) < 5000, d.time().location().string()]');
  await run('const r = new Record($app.findCollectionByNameOrId("vals")); r.set("date", new DateTime("2024-07-01 12:00:00", "Asia/Tokyo")); return [r.getString("date"), r.getDateTime("date").time().location().string(), r.get("date").time().hour()]');

  await run('const d = new DateTime(""); return [Math.abs(d.time().unix() * 1000 - Date.now()) < 5000, d.time().location().string()]');

  // (a zone by its name is known to PocketBase on Linux and macOS only, one by its difference everywhere)
  for (const set of ['r.set("date", new DateTime("2024-07-01T12:00:00+02:00"))', 'r.set("date", "2024-07-01T12:00:00+02:00")', 'r.load({ date: "2024-07-01T12:00:00-03:30" })', 'r.set("date", "2024-07-01T12:00:00+02:00"); r.set("date", "2024-07-01 12:00:00.000Z")', 'r.set("date", new Date(0))', 'r.set("date", "nope")', 'r.set("date", new DateTime("2024-07-01T12:00:00+02:00")); $app.save(r)', 'r.setRaw("date", new DateTime("2024-07-01T12:00:00+02:00"))'])
    await run(`const r = new Record($app.findCollectionByNameOrId("vals")); ${set}; const all = [r, r.clone(), r.fresh(), r.original()].map((x) => { const t = x.get("date").time(); return [t.string().replace("+0000 UTC", "UTC"), t.hour()] }); return [all, r.getDateTime("date").time().hour(), r.getString("date"), r.publicExport().date.time().hour(), r.isNew() ? 0 : $app.findRecordById("vals", r.id).get("date").time().hour()]`);

  console.log('=== found by a date');
  await run('const r = new Record($app.findCollectionByNameOrId("vals")); r.set("id", "rec000000000001"); r.set("date", "2024-07-01 12:00:00.000Z"); r.set("text", "a"); r.set("number", 1.5); r.set("bool", true); $app.save(r); return r.id');
  for (const [field, value] of [['date', 'new DateTime("2024-07-01 12:00:00.000Z")'], ['date', 'new DateTime("2024-07-01T14:00:00+02:00")'], ['date', '"2024-07-01 12:00:00.000Z"'], ['date', 'new Date(Date.UTC(2024, 6, 1, 12))'], ['date', 'null'], ['number', '1.5'], ['number', '"1.5"'], ['bool', 'true'], ['bool', '1'], ['text', '["a", "b"]'], ['text', '[]'], ['text', '{ a: 1 }'], ['nope', '1'], ['text', 'undefined']])
    await run(`$app.findFirstRecordByData("vals", "${field}", ${value}).id`);
  for (const [filter, params] of [['date = {:d}', '{ d: new DateTime("2024-07-01T14:00:00+02:00") }'], ['date >= {:d}', '{ d: new Date(Date.UTC(2024, 0, 1)) }'], ['number = {:n}', '{ n: NaN }'], ['number < {:n}', '{ n: Infinity }'], ['text = {:t}', '{ t: "a\\u0000" }']]) await run(`$app.findRecordsByFilter("vals", "${filter}", "", 5, 0, ${params}).length`);

  console.log('=== control characters and numbers without JSON');
  const values = ['"a\\u0001b"', '"tab\\tline\\nend"', '"\\u0000"', '"\\u007f\\u0080"', '"\\u2028"', '{ k: "\\u0001" }', '["\\u001f"]', 'NaN', 'Infinity', '-Infinity', '[NaN]', '{ n: Infinity }', '-0', '1e400', '1e21', '"\\ud800"'];
  for (const [i, v] of values.entries()) for (const field of ['json', 'number', 'text', 'editor']) await run(`const r = new Record($app.findCollectionByNameOrId("vals")); r.set("id", "rec1${field.slice(0, 2)}${String(i).padStart(9, '0')}"); r.set("${field}", ${v}); let j; try { j = JSON.stringify(r.publicExport()["${field}"]) } catch (err) { j = "no JSON " + err } const got = [r.getString("${field}"), r.getFloat("${field}"), j]; try { $app.save(r); got.push("saved") } catch (err) { got.push(String(err)) } return got`);
  for (const v of ['NaN', 'Infinity', '"\\u0001"']) for (const f of [`return e.json(200, { x: ${v} })`, `const r = new Record($app.findCollectionByNameOrId("vals")); r.set("number", ${v}); return e.json(200, r)`, `const r = new Record($app.findCollectionByNameOrId("vals")); r.set("json", ${v}); return e.json(200, r)`, `const r = new Record($app.findCollectionByNameOrId("vals")); r.set("other", ${v}); r.withCustomData(true); return JSON.stringify(r)`, `$app.logger().info("x", "v", ${v}); return 1`]) await run(f);
  console.log('=== a value in itself, and values nested deeply');
  for (const make of ['const a = {}; a.a = a', 'const a = [1]; a.push({ a })', 'let a = 1; for (let i = 0; i < 1500; i++) a = [a]']) for (const put of ['r.set("x", a); r.withCustomData(true)', 'r.setExpand({ x: a })', 'r.set("json", a)'])
    await run(`${make}; const r = new Record($app.findCollectionByNameOrId("vals")); ${put}; return JSON.stringify(r).length`);
  for (const v of ['[1, { b: NaN }]', '{ a: [1.5, 1e21, "é<", null, true], z: { b: new DateTime("2024-01-02 03:04:05Z") }, "q\\"": [[]] }', 'new Record($app.findCollectionByNameOrId("vals"), { text: "inner" })', '[new Record($app.findCollectionByNameOrId("vals"), { text: "inner" })]']) for (const put of ['r.set("x", v); r.withCustomData(true)', 'r.setExpand({ x: v })'])
    await run(`const v = ${v}, r = new Record($app.findCollectionByNameOrId("vals")); ${put}; return JSON.stringify(r)`);
  const list = JSON.parse((await call('GET', '/api/collections/vals/records?perPage=200&sort=id&skipTotal=1')).text).items; console.log(`read back: ${list.length}`);
  for (const r of list) console.log(mask(`${r.id} ${JSON.stringify([r.text, r.number, r.json, r.editor])}`));
} finally { await srv.stop(); rmSync(dir, { recursive: true, force: true }); }
