// What Go gets when a hook hands it a JavaScript value: every kind of value (sets, maps, typed arrays, buffers, big whole
// numbers, boxed values, symbols, functions, errors, promises, proxies, class instances, getters, cycles, ...), given to
// every place that takes any value: an answer, text, a record's fields, the app's store, a log entry, a database
// parameter, a template.
// Not tried: a set or a map inside itself, where PocketBase's process ends (Go's stack overflow; tests/jsvm has it), a
// Date that is none (its request fails), functions, promises, proxies and an ArrayBuffer itself, of which Go sees only
// goja's own types.
// Usage: node tests/probe/exports-js-probe.mjs pb|sb
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const values = {
  'a set': 'new Set([1, "b", null, [2]])', 'an empty set': 'new Set()', 'a set in an object': '({ tags: new Set(["x", "y"]) })', 'a set of sets': 'new Set([new Set([1]), new Set()])',
  'a set of numbers': 'new Set([3, 1, 2])', 'the same set twice': '(() => { const s = new Set([1]); return [s, s] })()',
  'a map': 'new Map([["a", 1], ["b", { c: 2 }]])', 'an empty map': 'new Map()', 'a map with odd keys': 'new Map([[1, "one"], [{ x: 1 }, null], [undefined, NaN]].slice(0, 2))', 'a map in an array': '[new Map([["k", [1]]])]',
  'WeakMap': 'new WeakMap()', 'WeakSet': 'new WeakSet()', 'a set with more on it': 'Object.assign(new Set([1]), { extra: 2 })', 'a class on Set': 'new (class Tags extends Set { get first() { return 1 } })(["q"])', 'a class on Map': 'new (class M extends Map {})([["q", 1]])',
  'Uint8Array': 'new Uint8Array([104, 105])', 'Uint8ClampedArray': 'new Uint8ClampedArray([104, 105])', 'Int8Array': 'new Int8Array([104, -5])', 'Uint16Array': 'new Uint16Array([1, 65535])', 'Int16Array': 'new Int16Array([1, -300])',
  'Uint32Array': 'new Uint32Array([4294967295])', 'Int32Array': 'new Int32Array([-70000])', 'Float32Array': 'new Float32Array([0.1, 1.5, 16777216, 1e30, 1e-9])', 'Float64Array': 'new Float64Array([0.1, 2, 1e21, -0])', 'BigInt64Array': 'new BigInt64Array([5n, -9223372036854775808n])', 'BigUint64Array': 'new BigUint64Array([18446744073709551615n])',
  'an empty typed array': 'new Int8Array(0)', 'a part of a typed array': 'new Int16Array([1, 2, 3, 4]).subarray(1, 3)', 'Float64Array with NaN': 'new Float64Array([NaN])', 'typed arrays in an object': '({ a: new Int8Array([1]), b: new Uint8Array([1]) })',
  'DataView': 'new DataView(new Uint8Array([104, 105]).buffer)', 'Buffer': 'Buffer.from("hi")', 'toBytes': 'toBytes("hi")',
  'BigInt': '5n', 'a large BigInt': '2n ** 70n', 'a negative large BigInt': '-(2n ** 64n)', 'BigInts in an object': '({ n: 12345678901234567890n })', 'a boxed BigInt': 'Object(7n)',
  'a boxed string': 'new String("abc")', 'a boxed number': 'new Number(1.5)', 'a boxed whole number': 'new Number(3)', 'a boxed boolean': 'new Boolean(false)', 'a symbol': 'Symbol("s")', 'a boxed symbol': 'Object(Symbol("s"))', 'an object with a symbol key': '({ [Symbol("k")]: 1, a: 2 })',

  'an error': 'new Error("bad")', 'a type error': 'new TypeError("bad")', 'an error with more on it': 'Object.assign(new Error("bad"), { code: 5 })', 'an ApiError': 'new BadRequestError("bad", { a: 1 })', 'a regular expression': '/a+/gi',
  'a date': 'new Date(Date.UTC(2024, 1, 3, 4, 5, 6, 789))', 'a date in an array': '[new Date(0)]', 'DateTime': 'new DateTime("2024-02-03 04:05:06.789Z")',
  'a Go time': 'new DateTime("2024-02-03 04:05:06.789Z").time()', 'a Go time in an object': '({ at: new DateTime("2024-02-03 04:05:06.789Z").time() })', 'a Go time past the year 9999': 'new DateTime("2024-02-03 04:05:06.789Z").time().addDate(9000, 0, 0)', 'a span of time': 'new DateTime("2024-02-03 04:05:06Z").sub(new DateTime("2024-02-01 00:00:00Z"))', 'a span in an object': '({ d: new DateTime("2024-02-03 04:05:06Z").sub(new DateTime("2024-02-03 04:05:04Z")) })', 'a month': 'new DateTime("2024-02-03 04:05:06Z").time().month()', 'a weekday in an array': '[new DateTime("2024-02-03 04:05:06Z").time().weekday()]', "a file's mode": '$os.stat(__hooks).mode().perm()', 'JSONRaw': '(() => { const r = new Record(new Collection({ type: "base", name: "made", fields: [{ name: "v", type: "json" }] })); r.set("v", [1, 2]); return r.get("v") })()', 'GeoPoint': '(() => { const r = new Record(new Collection({ type: "base", name: "made", fields: [{ name: "v", type: "geoPoint" }] })); r.set("v", { lon: 1.5, lat: 2 }); return r.get("v") })()',
  'a class instance': 'new (class P { constructor() { this.x = 1; this._y = 2 } get z() { return 3 } m() {} })()', 'private fields': 'new (class P { #x = 1; y = 2 })()', 'a getter': '({ get a() { return 1 }, b: 2 })', 'a getter that throws': '({ get a() { throw new Error("no") } })',
  'no prototype': 'Object.assign(Object.create(null), { a: 1 })', 'inherited': 'Object.create({ a: 1 }, { b: { value: 2, enumerable: true }, c: { value: 3 } })', 'frozen': 'Object.freeze({ a: [1] })',
  'holes': '[1, , 3]', 'a long array with one element': '(() => { const a = []; a[5] = 1; return a })()', 'an array with more on it': 'Object.assign([1], { extra: 2 })', 'an array with a new length': '(() => { const a = [1, 2, 3]; a.length = 1; return a })()', 'arguments': '(function () { return arguments })(1, "b")', 'something like an array': '({ length: 2, 0: "a", 1: "b" })',

  'a generator': '(function* () { yield 1 })()', 'an array iterator': '[1, 2].values()', 'a map iterator': 'new Map([["a", 1]]).entries()', 'something iterable': '({ *[Symbol.iterator]() { yield 1 } })',
  'undefined': 'undefined', 'undefined in an object': '({ a: undefined, b: null })', 'undefined in an array': '[undefined, null]', 'NaN': 'NaN', 'Infinity': '-Infinity', 'NaN in an object': '({ a: NaN })', '-0': '-0', 'a whole double': '3.0', 'past 2^53': '2 ** 53 + 2', '1e21': '1e21', '0.1': '0.1',
  'odd text': '"a\\u0000b\\ud800<>&\\u2028é😀"', 'an empty text': '""', 'true': 'true', 'numbers as keys': '({ 2: "b", 1: "a", x: 0, "-1": 1 })', 'an odd key': '({ "a\\ud800": 1, "": 2 })', 'Math': 'Math', 'JSON': 'JSON', 'Intl': 'typeof Intl',
};
const sinks = {
  'e.json': 'return ["json", v]', 'e.json in an object': 'return ["json", { v }]',
  'toString': 'return T(() => toString(v))', 'String': 'return T(() => String(v))',
  'a json field': 'const r = rec(); r.set("data", v); const now = T(() => r.get("data")); return now + " -> " + T(() => { $app.save(r); return row(r).data })',
  'a text field': 'const r = rec(); r.set("title", v); return T(() => r.get("title")) + " " + T(() => r.getString("title"))', 'a number field': 'const r = rec(); r.set("count", v); return T(() => r.get("count")) + " " + T(() => r.getInt("count"))', 'a bool field': 'const r = rec(); r.set("done", v); return T(() => r.get("done"))',
  'a select field': 'const r = rec(); r.set("tags", v); return T(() => r.get("tags"))', 'a date field': 'const r = rec(); r.set("day", v); return T(() => r.getString("day"))', 'something that is no field': 'const r = rec(); r.set("other", v); return T(() => r.get("other")) + " " + T(() => r.getStringSlice("other"))',
  'the store': 'const k = $security.randomString(10); $app.store().set(k, v); try { const w = $app.store().get(k); return typeof w + " " + T(() => w) + " " + T(() => Array.isArray(w)) } finally { $app.store().remove(k) }',
  'a log entry': 'const id = "log-" + $security.randomString(10); return ["log", id, v]',
  'a database parameter': 'return T(() => { const m = new DynamicModel({ t: "", v: "" }); $app.db().newQuery("select typeof({:a}) as t, coalesce(hex({:a}), \'\') as v").bind({ a: v }).one(m); return m.t + " " + m.v })',
  'a list of parameters': 'return T(() => { const m = arrayOf(new DynamicModel({ id: "" })); $app.db().select("id").from("things").where($dbx.in("title", v)).all(m); return "ran" })',
  'a template': 'return T(() => $template.loadString("{{.v}}|{{printf \\"%T\\" .v}}|{{if .v}}yes{{else}}no{{end}}").render({ v }))',
};

const W = mkdtempSync(join(tmpdir(), 'probe-exports-'));
mkdirSync(join(W, 'hooks'));
writeFileSync(join(W, 'hooks', 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => {
  const { value, sink } = e.requestInfo().body
  // Go gives the members of a map in a random order
  const sorted = (v) => Array.isArray(v) ? v.map(sorted) : v !== null && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v
  const S = (v) => { if (v === null || v === undefined) return String(v); try { return typeof v === "object" ? JSON.stringify(sorted(JSON.parse(JSON.stringify(v)))) : typeof v === "string" ? JSON.stringify(v) : String(v) } catch (err) { return "(json: " + err + ")" } }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "undefined" : S(v) } catch (err) { return "throws " + String(err) } }
  const rec = () => new Record($app.findCollectionByNameOrId("things"))
  const row = (r) => { const m = new DynamicModel({ data: "" }); $app.db().select("data").from("things").where($dbx.hashExp({ id: r.id })).one(m); return m }
  const v = new Function("return " + value)()
  let out
  try { out = new Function("v", "S", "T", "rec", "row", sink)(v, S, T, rec, row) } catch (err) { return e.string(200, "throws " + String(err)) }
  if (Array.isArray(out) && out[0] === "json") { try { return e.json(200, out[1]) } catch (err) { return e.string(200, "throws " + String(err)) } }
  if (Array.isArray(out) && out[0] === "log") { $app.logger().info(out[1], "v", out[2]); return e.string(200, out[1]) }
  return e.string(200, String(out))
}, $apis.requireSuperuserAuth())
`);

const sorted = (text) => { // the same for an answer; its numbers stay as they are written
  const inner = (v) => (Array.isArray(v) ? `[${v.map(inner)}]` : v?.rawJSON !== undefined ? v.rawJSON : v !== null && typeof v === 'object' ? `{${Object.keys(v).sort().map((k) => `${JSON.stringify(k)}:${inner(v[k])}`)}}` : JSON.stringify(v));
  try { return inner(JSON.parse(text, (k, v, { source }) => (typeof v === 'number' ? { rawJSON: source } : v))); } catch { return text; }
};
const srv = await startServer(process.argv[2] ?? 'pb', { extraArgs: [`--hooksDir=${join(W, 'hooks')}`] });
try {
  const send = async (method, path, body, token) => fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token ? { authorization: token } : {}) }, body: body && JSON.stringify(body), signal: AbortSignal.timeout(120_000) });
  const { token } = await (await send('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json();
  const made = await send('POST', '/api/collections', { name: 'things', type: 'base', fields: [{ name: 'title', type: 'text' }, { name: 'count', type: 'number' }, { name: 'done', type: 'bool' }, { name: 'data', type: 'json' }, { name: 'day', type: 'date' }, { name: 'tags', type: 'select', maxSelect: 5, values: ['1', '2', '3', 'x', 'y'] }] }, token);
  if (made.status !== 200) throw new Error(await made.text());
  // several values at a time; what they give is printed in order
  const logs = [], shown = new Map(), left = Object.entries(values);
  await Promise.all(Array.from({ length: 8 }, async () => {
    for (let next; (next = left.shift());) {
      const [name, value] = next, lines = [`== ${name}`];
      for (const [where, sink] of Object.entries(sinks)) {
        const res = await send('POST', '/run', { value, sink }, token), text = await res.text();
        if (where === 'a log entry' && text.startsWith('log-')) logs.push([name, text]);
        else lines.push(`${where}: ${res.status === 200 ? '' : res.status + ' '}${(where.startsWith('e.json') ? sorted(text) : text).replace(/0x[0-9a-f]{6,}/g, '0x<address>').replace(/\r?\n/g, '\\n')}`);
      }
      shown.set(name, lines);
    }
  }));
  const names = Object.keys(values);
  for (const name of names) console.log(shown.get(name).join('\n'));
  logs.sort((a, b) => names.indexOf(a[0]) - names.indexOf(b[0]));
  console.log('== log entries');
  await logsStored(srv.url, token); // some values can't be logged: their entries never come
  const { items } = await (await send('GET', '/api/logs?perPage=500&filter=' + encodeURIComponent('message ~ "log-"'), null, token)).json();
  const found = new Map(items.map((l) => [l.message, l.data]));
  for (const [name, id] of logs) console.log(`${name}: ${found.has(id) ? JSON.stringify(found.get(id)).replace(/0x[0-9a-f]{6,}/g, '0x<address>') : 'no entry'}`);
} finally {
  await srv.stop();
  rmSync(W, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
}
