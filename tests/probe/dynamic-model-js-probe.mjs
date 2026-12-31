// A DynamicModel's fields and the rows of arrayOf(), on both servers: every kind of field with values of every kind (assigned
// in sloppy and in strict code, from JSON, from a query), its lists and maps changed in place, a query's rows that a script
// sorts, adds to or cuts and then sends with e.json, and models filled by e.bindBody from a form, JSON and XML.
// Each case is a request of its own, because a Go panic ends the whole request; one line for each case.
// Usage: node tests/probe/dynamic-model-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const T = (fn) => { try { return JSON.stringify(fn()) ?? "undefined" } catch (err) { return "throws " + String(err).replace("unable to", "cannot") } }
  return new Function("e", "T", $app.store().get("code"))(e, T)
})
`;

const fields = {
  text: '""', 'text "ab"': '"ab"', whole: '0', half: '1.5', 'minus zero': '-0', yes: 'true', list: '[]', 'list of three': '[1, "a", { b: [2] }]', map: '{}', 'map with a': '{ a: 1 }', 'a DateTime': 'new DateTime("2024-01-02")', 'a time': 'new DateTime("2024-01-02").time()', 'a Date': 'new Date(1704153600000)', 'a GeoPoint': '(() => { const r = new Record(new Collection({ type: "base", name: "places", fields: [{ name: "g", type: "geoPoint" }] })); r.set("g", { lon: 1, lat: 2 }); return r.get("g") })()',
  nullString: 'nullString()', nullInt: 'nullInt()', nullFloat: 'nullFloat()', nullBool: 'nullBool()', nullArray: 'nullArray()', nullObject: 'nullObject()', 'a model': 'new DynamicModel({ x: 0, y: "" })', 'a list of models': 'arrayOf(new DynamicModel({ x: 0, y: "" }))', 'a list of numbers': 'arrayOf(0)', 'a list of texts': 'arrayOf("")', 'a list of dates': 'arrayOf(new DateTime("2024-01-02"))',
};
const plain = { x: '"x"', empty: '""', '"5"': '"5"', '"2024-03-01"': '"2024-03-01"', 5: '5', 1.5: '1.5', '1e20': '1e20', NaN: 'NaN', true: 'true', null: 'null', undefined: 'undefined', '[]': '[]', '[1, [2]]': '[1, [2]]', '{}': '{}', '{ a: 1 }': '{ a: 1 }', '{ x: "7" }': '{ x: "7" }', '[{ x: 5 }, { y: "a" }, null]': '[{ x: 5 }, { y: "a" }, null]' };
const values = { ...plain, 'a Date': 'new Date(0)', 'a Set': 'new Set([1])', 'a Map': 'new Map([["a", 1]])', 'a symbol': 'Symbol("s")', bytes: 'new Uint8Array([1, 2])', 'the same kind': 'SAME' };
const cases = [];
const add = (name, code, request) => cases.push([name, code, request]);
const isPointer = (f) => /^null|model/.test(f);

for (const [f, made] of Object.entries(fields)) {
  const model = `const m = new DynamicModel({ v: ${made}, n: 1 });`;
  add(`${f}: as it is made`, `return e.string(200, T(() => { ${model} return [m, String(m.v), typeof m.v, Array.isArray(m.v), m.v == null] }))`);
  if (/^null(Int|Float)/.test(f)) for (const x of ['1e20', '1e21', '-1.5', '0.1', '1e-7', '9007199254740993']) add(`${f} = ${x} as text`, `return e.string(200, T(() => { ${model} m.v = ${x}; return [String(m.v), m.v + 1, m.v + "a"] }))`);
  for (const [name, v] of Object.entries(values)) {
    // a DateTime takes an object's methods for the keys of a map in PocketBase, and a Go map has no order
    if (/^a (DateTime|time|Date|GeoPoint)$/.test(f) && /Map|Set|bytes/.test(name)) continue;
    for (const strict of ['', '"use strict"; ']) add(`${f} = ${name}${strict ? ', strict' : ''}`, `return e.string(200, T(function () { ${strict}${model} m.v = ${v.replace('SAME', made)}; m.n = 8; return [m, ${isPointer(f) ? 'm.v == null' : 'String(m.v)'}] }))`);
  }
  for (const [name, v] of Object.entries(plain)) if (!['NaN', 'undefined', '1e20'].includes(name)) add(`${f} from JSON ${name}`, `return e.string(200, T(() => { ${model} unmarshal({ v: ${v}, n: 7 }, m); return m }))`);
  if (!/list of/.test(f) && f !== 'a model') for (const sql of ["'2024-02-29 01:02:03.000Z'", '5', '1.5', 'NULL', `'{"a":3}'`, "'x'", "'[1,2]'"]) add(`${f} from a query, ${sql}`, `return e.string(200, T(() => { ${model} $app.db().newQuery(\`select ${sql} as v, 7 as n\`).one(m); return m }))`);
}

// lists and maps changed in place
for (const code of ['m.v.push(5)', 'm.v[0] = "x"', 'm.v[5] = 1', 'm.v.length = 1', 'm.v.sort()', 'm.v.reverse()', 'm.v.splice(1, 1, "a", "b")', 'm.v.pop(); m.v.unshift(9)', 'm.v[1] = null', 'm.v[0] = { a: [1] }; m.v[0].a = 2', 'const a = m.v; a.push(4); m.v.push(5)', 'const a = [4]; m.v = a; a.push(5); m.v.push(6)', 'const n = new DynamicModel({ v: [2] }); n.v = m.v; n.v.push(7)',
  'm.v.foo = 1', 'delete m.v[0]', 'm.v.scan("[7]")', 'm.v.scan("x")', 'm.v.scan(5)', 'm.v.scan(null)', 'm.v = m.v.filter((x) => x > 1)', 'm.v = m.v.concat([1])', '$app.db().newQuery("select \'[8]\' as v").one(m); m.v.push(9)', 'unmarshal({ v: [8] }, m); m.v.push(9)'])
  for (const [f, made] of [['a list', '[3, 1, 2]'], ['a nullArray', 'nullArray()'], ...(code.includes('scan') ? [] : [['a list of numbers', 'arrayOf(0)']])]) add(`${f}: ${code}`, `return e.string(200, T(() => { const m = new DynamicModel({ v: ${made} }); ${f === 'a list' ? '' : 'm.v = [3, 1, 2];'} ${code}; return [m, m.v.length, m.v.indexOf(1), m.v.includes(9), m.v.join("-"), [...m.v].length] }))`);
add('strict: a list has no other properties', 'return e.string(200, T(function () { "use strict"; const m = new DynamicModel({ v: [1] }); m.v.foo = 1; return m }))');
for (const code of ['m.v.set("a", 5)', 'm.v.b = 3', 'm.v.set("a", [1]); m.v.get("a").push(2)', 'm.v.scan(\'{"a":9}\')', 'm.v = { a: 1 }; m.v.set("a", 2)']) for (const [f, made] of [['a map', '{ a: 1 }'], ['a nullObject', 'nullObject()']]) add(`${f}: ${code}`, `return e.string(200, T(() => { const m = new DynamicModel({ v: ${made} }); ${f === 'a map' ? '' : 'm.v = { a: 1 };'} ${code}; return [m, m.v.get("a"), m.v.string()] }))`);
// a point or a date that a script holds is the model's own, until the model gets another
for (const code of ['m.v.lon = 5', 'm.v.scan({ lon: 7 })', 'const p = m.v; p.lon = 8', 'const p = m.v; m.v = { lon: 3, lat: 4 }; p.lon = 9; return [m, p]', 'm.v = { lon: 5 }', 'm.v = { lat: "6" }', 'm.v = { lon: null }', 'const q = P(); m.v = q; q.lon = 11; return [m, q]', 'const q = P(); m.v = q; m.v.lon = 11; return [m, q]', `const p = m.v; $app.db().newQuery("select '{\\"lon\\":4}' as v").one(m); return [m, p]`])
  add(`a held point: ${code}`, `return e.string(200, T(() => { const P = () => ${fields['a GeoPoint']}, m = new DynamicModel({ v: P() }); ${code}; return m }))`);
for (const code of ['m.v.scan("2024-05-05")', 'const p = m.v; p.scan("2024-05-05")', 'const p = m.v; m.v = new DateTime("2023-01-01"); p.scan("2020-01-01"); return [p, m]', 'const q = new DateTime("2022-01-01"); m.v = q; m.v.scan("2020-01-01"); return [q, m]'])
  add(`a held date: ${code}`, `return e.string(200, T(() => { const m = new DynamicModel({ v: new DateTime("2024-01-02") }); ${code}; return m }))`);
for (const code of ['l.push({ lon: 3 }, null)', 'l.push(5)', `$app.db().newQuery("select '{\\"lon\\":4}' as x union select null").column(l)`, 'unmarshal([{ lon: 1 }, null], l)', 'l.push(P()); l[0] = { lat: 9 }'])
  add(`a list of points: ${code}`, `return e.string(200, T(() => { const P = () => ${fields['a GeoPoint']}, l = arrayOf(P()); ${code}; return l }))`);
add('a helper alone', 'return e.string(200, T(() => { const a = nullArray(), b = nullObject(), s = nullString(); a.push(4); return [a, String(a), a.length, b, String(b), s, String(s), Array.isArray(a)] }))');
add('a model in a model', 'return e.string(200, T(() => { const m = new DynamicModel({ v: new DynamicModel({ x: 0, y: "" }) }), o = [JSON.stringify(m)]; m.v = { x: 5, y: "a" }; m.v.x = 6; o.push(JSON.stringify(m)); m.v = { x: 7 }; o.push(JSON.stringify(m), m.v.x); m.v = new DynamicModel({ q: 1 }); o.push(JSON.stringify(m)); return o }))');

// a query's rows, changed by the script and sent
const rows = (code, model = 'new DynamicModel({ x: 0, s: "" })', sql = "select 1 as x, 'a' as s union select 2, 'b' union select 3, 'c'", fill = 'all') => `let a = arrayOf(${model}); $app.db().newQuery(${JSON.stringify(sql)}).${fill}(a); ${code}; return e.json(200, a)`;
for (const code of ['', 'a.sort((x, y) => y.x - x.x)', 'a.reverse()', 'a.push(new DynamicModel({ x: 9, s: "new" }))', 'a.push({ x: 9, s: "new" })', 'a.push({ x: 9 }, { s: "z" })', 'a.unshift({ x: 9 })', 'a.splice(0, 1)', 'a.splice(1, 1, { x: 8 }, { x: 7 })', 'a[0] = { x: 8 }', 'a[0] = null', 'a.length = 1', 'a.length = 0', 'a.pop()', 'a.shift()', 'a[1].s = "changed"', 'a.forEach((r) => { r.s += "!" })', 'a = a.filter((r) => r.x > 1)',
  'a = a.map((r) => ({ y: r.x }))', 'a = [...a, { z: 1 }]', 'a = a.concat([1])', 'a = a.slice(1)', '$app.db().newQuery("select 7 as x, \'z\' as s").all(a)', 'a.push({ x: 4 }); $app.db().newQuery("select 7 as x, \'z\' as s").all(a)', 'a.push({ x: 4 }); $app.store().set("a", a); a = $app.store().get("a")', 'const b = a; b.pop()', 'const m = new DynamicModel({ list: a }); m.list = a; m.list.push({ x: 3 }); a = m',
  'a.push({ x: 9 }); a = { rows: a }', 'const [f] = a; f.x = 5', 'a = [a.at(-1).x, a.findIndex((r) => r.x === 2), a.indexOf(a[1]), a.includes(a[0]), a.reduce((s, r) => s + r.x, 0), a.some((r) => r.x > 2), a.length]', 'a.push(5)', 'unmarshal([{ x: 1 }], a); a.push({ x: 2 })']) add(`rows: ${code || 'as they come'}`, rows(code));
for (const code of ['', 'a.sort((x, y) => y - x)', 'a.push("5")', 'a.push(1.9, null)', 'a[5] = 2', 'a.reverse()', 'a.splice(1, 1)']) add(`numbers: ${code || 'as they come'}`, rows(code, '0', 'select 3 as x union select 1 union select 2', 'column'));
for (const code of ['', 'a.sort((x, y) => x.getString("name") < y.getString("name") ? -1 : 1)', 'a.pop()', 'a.splice(0, 1)', 'a.push(new Record($app.findCollectionByNameOrId("users"), { name: "z" }))']) {
  add(`found records: ${code || 'as they come'}`, `const a = $app.findAllRecords("users"); for (const n of ["b", "a", "c"]) a.push(new Record($app.findCollectionByNameOrId("users"), { name: n })); ${code}; return e.json(200, a.map((r) => r.getString("name")))`);
}

// e.bindBody into models with and without a DateTime: PocketBase takes it for a nested struct, so a form fills nothing after it
const bind = (model) => `const m = new DynamicModel(${model}); return e.string(200, T(() => { e.bindBody(m); return m }) + " " + JSON.stringify(m))`;
const withDate = '{ a: "", d: new DateTime("2020-01-01"), l: [], n: 0, p: nullString() }', withTime = '{ a: "", l: [], n: 0, p: nullString(), q: nullArray(), t: new DateTime("2020-01-01").time(), r: arrayOf(0), s: new DynamicModel({ x: 0 }) }';
const form = (body) => ({ headers: { 'content-type': 'application/x-www-form-urlencoded' }, body }), json = (body) => ({ headers: { 'content-type': 'application/json' }, body }), xml = (body) => ({ headers: { 'content-type': 'text/xml' }, body });
for (const [name, model] of [['with a DateTime', withDate], ['with a time', withTime]]) {
  for (const b of ['a=x&l=1&l=2&n=5', 'l=[1]', 'p=x', 'q=1&q=b', 'r=1&r=2', 's.x=5', 'd=2024-01-02&n=5', 'd.n=5', 'd=&t=', 't=2024-02-29T13:04:05Z', 't=2024-02-29', 't=2024-01-01T1:00:00Z', 'n=x', 'z=1', '@jsonPayload={"d":"2024-01-02","l":[1],"r":[3]}']) add(`form ${b}, ${name}`, bind(model), form(b));
  for (const b of ['{"a":"x","l":[1,{"b":2}],"p":"x","q":[2],"r":[1,2],"s":{"x":3}}', '{"d":"2024-02-29T13:04:05+05:30","t":"2024-02-29T13:04:05+05:30"}', '{"d":"x"}', '{"d":5}', '{"t":5}', '{"t":"x"}', '{"t":"2024-01-01T00:00:00+24:00"}', '{"d":null,"t":null,"l":null,"p":null,"q":null,"r":null,"s":null}', '{"l":{}}']) add(`JSON ${b}, ${name}`, bind(model), json(b));
  for (const b of ['<r><A>x</A><N>5</N><P>y</P></r>', '<r><D>2024-01-02</D><N>5</N></r>', '<r><T>2024-02-29T13:04:05Z</T></r>', '<r><T>x</T></r>', '<r><L>1</L><L>2</L><R>1</R><R>2</R><S><X>4</X></S></r>']) add(`XML ${b}, ${name}`, bind(model), xml(b));
}

for (const b of ['{"r":["x"]}', '{"r":{}}', '{"r":[1,2.5]}', '{"s":5}', '{"s":{"x":"5"}}']) add(`JSON ${b}, only the error`, `const m = new DynamicModel(${withTime}); return e.string(200, T(() => e.bindBody(m)))`, json(b));

const dir = mkdtempSync(join(tmpdir(), `dynamic-model-js-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks + String.raw`
routerAdd("POST", "/code", (e) => { $app.store().set("code", e.requestInfo().body.code); return e.noContent(204) }, $apis.requireSuperuserAuth())
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = (path, init) => fetch(srv.url + path, { method: 'POST', signal: AbortSignal.timeout(120_000), ...init });
  const { token } = await (await post('/api/collections/_superusers/auth-with-password', json(JSON.stringify({ identity: srv.email, password: srv.password })))).json();
  for (const [name, code, request] of cases) {
    await post('/code', { headers: { 'content-type': 'application/json', authorization: token }, body: JSON.stringify({ code }) });
    const res = await post('/run', request ?? {}), text = await res.text();
    console.log(`${name}: ${res.status === 200 ? text : `${res.status} ${text}`}`);
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
