// How deeply nested values cross between Go and a JS hook, one line per case, so the outputs of PocketBase and
// SmrutiBase can be compared with diff: Go values handed to JavaScript (a request body, JWT claims) and JavaScript
// values handed to Go (createJWT's payload, e.json, a record's JSON field), at 100, 101, 1,000, 9,999 and 10,000
// levels, and a cyclic object.
// Usage: node tests/probe/js-nesting-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/nest", (e) => {
  const body = e.requestInfo().body
  const n = body.n || 0
  // an object nested n levels deep: {"a":{"a":...{"a":1}}}, built without recursion
  const deep = (levels) => {
    let v = 1
    for (let i = 0; i < levels; i++) v = { a: v }
    return v
  }
  const depthOf = (v) => {
    let d = 0
    while (v !== null && typeof v === "object") { d++; v = Array.isArray(v) ? v[0] : v.a }
    return d
  }
  const run = (fn) => { try { return { value: String(fn()) } } catch (err) { return { error: String(err) } } }
  const cases = {
    body: () => depthOf(body.deep),
    createJWT: () => {
      const t = $security.createJWT({ d: deep(n) }, "secret", 60)
      return depthOf($security.parseUnverifiedJWT(t).d)
    },
    createJWTCycle: () => {
      const o = { x: 1 }
      o.self = o
      return $security.createJWT(o, "secret", 60).length
    },
    createJWTNaN: () => $security.createJWT({ a: [1, NaN] }, "secret", 60),
    createJWTFunc: () => $security.createJWT({ a: { f: () => 1 } }, "secret", 60),
    unmarshal: () => {
      const x = {}
      unmarshal({ deep: deep(n) }, x)
      return "no error"
    },
    unmarshalCycle: () => {
      const o = { x: 1 }
      o.self = o
      unmarshal(o, new Record())
      return "no error"
    },
    unmarshalNaN: () => {
      unmarshal({ a: NaN }, new Record())
      return "no error"
    },
  }
  if (body.name === "json") return e.json(200, deep(n))
  if (body.name === "jsonCycle") {
    const o = { x: 1 }
    o.self = o
    return e.json(200, o)
  }
  if (body.name === "jsonListCycle") {
    const o = [1]
    o.push(o)
    return e.json(200, { list: o })
  }
  if (body.name === "jsonNaN") return e.json(200, { a: [1, { "b/c~d": NaN }] })
  if (body.name === "jsonFunc") return e.json(200, { a: [() => 1] })
  if (body.name === "jsonEmptyDeep") {
    let v = {}
    for (let i = 0; i < n; i++) v = { a: v }
    return e.json(200, v)
  }
  return e.json(200, run(cases[body.name]))
})
`;

const dir = mkdtempSync(join(tmpdir(), `js-nesting-probe-${kind}-`));
writeFileSync(join(dir, 'nesting.pb.js'), hooks);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
const post = async (body) => {
  const res = await fetch(server.url + '/nest', { method: 'POST', headers: { 'content-type': 'application/json' }, body: typeof body === 'string' ? body : JSON.stringify(body) });
  const text = await res.text();
  return { status: res.status, text };
};
// the depth of a JSON answer, or the answer itself when it isn't a deep object
const show = (r) => {
  let v;
  try { v = JSON.parse(r.text); } catch { return `${r.status} ${JSON.stringify(r.text.slice(0, 300))}`; }
  if (v && typeof v === 'object' && 'a' in v) {
    let d = 0;
    while (v !== null && typeof v === 'object') { d++; v = v.a; }
    return `${r.status} depth ${d}`;
  }
  return `${r.status} ${JSON.stringify(v)}`;
};
const nested = (n) => `${'['.repeat(n)}1${']'.repeat(n)}`;

try {
  for (const n of [100, 101, 1000, 9998, 9999, 10000]) {
    // the body is an object, so the array is one level below it
    console.log(`body with ${n} arrays -> ${show(await post(`{"name":"body","deep":${nested(n)}}`))}`);
  }
  for (const n of [100, 101, 1000, 9998, 9999, 10000]) console.log(`createJWT(${n}) -> ${show(await post({ name: 'createJWT', n }))}`);
  console.log(`createJWT(cycle) -> ${show(await post({ name: 'createJWTCycle' }))}`);
  console.log(`createJWT(NaN) -> ${show(await post({ name: 'createJWTNaN' }))}`);
  console.log(`createJWT(func) -> ${show(await post({ name: 'createJWTFunc' }))}`);
  for (const n of [100, 1000, 9998, 9999, 10000]) console.log(`unmarshal(${n}) -> ${show(await post({ name: 'unmarshal', n }))}`);
  console.log(`unmarshal(cycle) -> ${show(await post({ name: 'unmarshalCycle' }))}`);
  console.log(`unmarshal(NaN) -> ${show(await post({ name: 'unmarshalNaN' }))}`);
  for (const n of [100, 101, 1000, 9999, 10000, 10001]) console.log(`e.json(${n}) -> ${show(await post({ name: 'json', n }))}`);
  console.log(`e.json(cycle) -> ${show(await post({ name: 'jsonCycle' }))}`);
  console.log(`e.json(list cycle) -> ${show(await post({ name: 'jsonListCycle' }))}`);
  console.log(`e.json(NaN) -> ${show(await post({ name: 'jsonNaN' }))}`);
  console.log(`e.json(func) -> ${show(await post({ name: 'jsonFunc' }))}`);
  // an empty object at the innermost level: written as {} without a push, so 10,001 levels pass
  for (const n of [10000, 10001, 10002]) console.log(`e.json(${n} with {} inside) -> ${show(await post({ name: 'jsonEmptyDeep', n }))}`);

  // The request log of the e.json calls that failed: the error, with a long JSON pointer shortened.
  const su = new PocketBase(server.url);
  await su.collection('_superusers').authWithPassword(server.email, server.password);
  await logsStored(server.url, su.authStore.token);
  const logs = (await su.logs.getList(1, 200, { filter: "data.url = '/nest' && level > 0", sort: 'created' })).items;
  console.log(`request log: ${logs.length} entries with an error`);
  const short = (s) => String(s ?? '').replace(/(\/a){3,}/g, (m) => `/a x${m.length / 2}`).replace(/(\/self){3,}/g, (m) => `/self x${m.length / 5}`);
  // sorted: PocketBase logs requests that follow each other closely in either order
  for (const l of logs.map((l) => `  ${l.level} ${l.data.status} error ${JSON.stringify(short(l.data.error))} details ${JSON.stringify(short(l.data.details))}`).sort()) console.log(l);
} finally {
  await server.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
