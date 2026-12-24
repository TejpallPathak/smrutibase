// Probe: what Go's JSON decoder says about a request body, and how deep one may be (TASKS B19, B25).
//
// 1. About 150 broken or wrongly typed bodies, each bound in a JS route into a record's fields (a map), a struct
//    (DynamicModel) and nothing at all (e.requestInfo()): the error a script catches, with Go's text, JSON pointer and
//    offset. Where a body has several mistakes, Go names the first one in the text.
// 2. The same kind of bodies on PocketBase's own routes, with the details their request log keeps.
// 3. Values nested up to 10,001 levels: in a record's json field through JSON, form data and a batch, read back, listed,
//    filtered, changed, sent to a realtime client, in rules (@request.body) and in hooks.
//
//   node tests/probe/json-body-probe.mjs pb > pb.txt
//   node tests/probe/json-body-probe.mjs sb > sb.txt
//
// Go's json writes "cannot" or "unable to" at random, once per process: both are printed as "cannot". Go writes a map's
// keys in random order: they are printed sorted.
//
// Known differences: a body of null is an empty body in e.requestInfo() (Go: a nil map, which JSON.stringify shows as
// null); a list with a value of 9,998 or 9,999 levels is answered, where PocketBase's encoder fails after it sent the
// 200 and leaves the answer empty.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { EventSource } from 'eventsource';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

globalThis.EventSource = EventSource;
const kind = process.argv[2] ?? 'pb';
const hooks = String.raw`
routerAdd("POST", "/bind/{kind}", (e) => {
  const text = (fn) => { try { return fn() } catch (err) { return "error: " + String(err) } }
  switch (e.request.pathValue("kind")) {
    case "struct": return e.string(200, text(() => {
      const m = new DynamicModel({ title: "", n: 0, ok: false, list: [], map: {}, f: -0.5 })
      e.bindBody(m)
      return JSON.stringify(m)
    }))
    case "info": return e.string(200, text(() => { const b = e.requestInfo().body; return JSON.stringify(b, b && Object.keys(b).length < 20 ? Object.keys(b).concat("a", "b", "x", "y", "k").sort() : undefined) }))
    case "depth": return e.string(200, text(() => {
      let v = e.requestInfo().body.data, d = 0
      while (v !== null && typeof v === "object") { d++; v = Array.isArray(v) ? v[0] : v.a }
      return "depth " + d
    }))
    case "record": return e.string(200, text(() => {
      const r = $app.findFirstRecordByFilter("deep", "title = 'one'")
      let v = JSON.parse(r.getString("data")), d = 0
      while (v !== null && typeof v === "object") { d++; v = Array.isArray(v) ? v[0] : v.a }
      return "depth " + d
    }))
  }
})
`;
const dir = mkdtempSync(join(tmpdir(), `json-body-${kind}-`));
writeFileSync(join(dir, 'a.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
const go = (s) => s.replaceAll('unable to', 'cannot');
const show = (s) => go(s).replace(/[\u0000-\u001f\u007f-\u009f\u200b-\u200f\u2028\u2029\ufeff\ufffd]/g, (c) => `<U+${c.charCodeAt(0).toString(16).padStart(4, '0').toUpperCase()}>`);
const send = async (path, body, { method = 'POST', token, type = 'application/json' } = {}) => {
  const res = await fetch(srv.url + path, { method, headers: { ...(type ? { 'content-type': type } : {}), ...(token ? { authorization: token } : {}) }, body });
  return { status: res.status, text: await res.text() };
};

try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const token = su.authStore.token;
  await su.settings.update({ batch: { enabled: true, maxRequests: 10, timeout: 10, maxBodySize: 0 }, logs: { minLevel: -4, maxDays: 5 } });

  // ---------------------------------------------------------------- 1. broken bodies
  const latin = (s) => Buffer.from(s, 'latin1');
  const bodies = [
    '', ' ', '\n\t ', '{', '[', '}', ']', ',', ':', '{"', '{"a', '{"a"', '{"a":', '{"a":1', '{"a":1,', '{"a":1,}', '{"a":1 "b":2}', '{"a" 1}', '{"a",1}', '{"a"::1}', '{a:1}', "{'a':1}",
    '{,}', '{"a":}', '{"a":,"b":1}', '{1:2}', '{null:1}', '{[]:1}', '{{}:1}', '{"a":1]', '{"a":[1}', '{"a":[1,]}', '{"a":[,1]}', '{"a":[1 2]}', '{"a":[1:2]}', '{"a":{"b":1}', '{"a":{"b":{"c":[1,{"d":x}]}}}',
    '{"a":nul}', '{"a":nulL}', '{"a":n', '{"a":tru}', '{"a":True}', '{"a":fals', '{"a":falsy}', '{"a":undefined}', '{"a":NaN}', '{"a":Infinity}', '{"a":-}', '{"a":-x}', '{"a":+1}', '{"a":01}', '{"a":1.}', '{"a":1.x}', '{"a":.5}', '{"a":1e}', '{"a":1e+}', '{"a":1ex}', '{"a":0x10}', '{"a":1_000}', '{"a":--1}',
    '{"a":"x', '{"a":"x\n"}', '{"a":"\t"}', '{"a":"\\x"}', '{"a":"\\"}', '{"a":"\\u12"}', '{"a":"\\u12G4"}', '{"a":"\\u"}', '{"a":"\\ud800"}', '{"a":"\\ud800x"}', '{"a":"\\ud800\\u0041"}', '{"a":"\\udc00"}', '{"a":"\\ud83d\\ude00"}', '{"\\ud800":1}', '{"a":"\\u00', '{"a":"\\é"}', '{"a":"\\`"}', '{"a":"\\ "}',
    latin('{"a":"\xff"}'), latin('{"a":"\xc3"}'), latin('{"a":"\xe2\x82"}'), latin('{"\xff":1}'), latin('{"a":\xff}'), latin('\xef\xbb\xbf{"a":1}'), latin('{"a":"\xed\xa0\x80"}'), latin('\xff'), '{"a":é}', '{"a":\u2028}', '{"a":1}\u00a0', '\u00a0{"a":1}', '{"a":\0}', '{"a":\x7f}',
    '{"a":1,"a":2}', '{"a":{"b":1,"b":2}}', '{"a":[{"b":1},{"b":1,"c":2,"b":3}]}', '{"é":1,"\\u00e9":2}', '{"a/b~c":{"x":1,"x":2}}', '{"a":1,"a":x}', '{"a":1,"a"', '{"a":x,"a":1}',
    '{"a":1e400}', '{"a":-1e400}', '{"a":1e-400}', '{"a":[1,[2,1e999]]}', `{"a":1${'0'.repeat(400)}}`, '{"a":1e400,x}', '{"a":1e400,"a":1}', '{"a":[1e400}', '{"a":12345678901234567890}',
    '1', '"s"', 'true', 'null', 'nul', '[]', '[1', '[x', ' [1]', '  1', '{"a":1} x', '{"a":1}{', '{"a":1}]', '/* c */{"a":1}', '{"a":1 /* c */}', '{"a":1}// c', '#', '<a>', 'a=1&b=2',
    '{"title":1}', '{"title":[1,2]}', '{"title":[1,x]}', '{"title":{"a":1,"a":2}}', '{"title":true,"n":"x"}', '{"n":"5"}', '{"n":1.5}', '{"n":1e2}', '{"n":9223372036854775808}', '{"n":null,"title":null}', '{"ok":1}', '{"ok":"true"}', '{"list":{}}', '{"list":{x', '{"list":"a"}', '{"list":[1,"a",{"b":1e400}]}',
    '{"map":[]}', '{"map":[x', '{"map":{"a":1e400}}', '{"map":{"a":1,"a":2}}', '{"f":"1"}', '{"f":1e400}', '{"title":1,x', '{"title":1,"title":2}', '{"title":"a","title":"b","n":"x"}', '{"n":"x","title":"a","title":"b"}', '{"TITLE":"a","title":"b"}', '{"ti_tle":"a"}', '{"title":"a","other":{"x":1,"x":2}}', '{"other":[1,2,{"y":x}],"title":1}', '{"title":"ok","n":3,"list":[1],"map":{"k":"v"},"ok":true,"f":1.5}',
    ` {"title":\n 1}`, `{"${'k'.repeat(120)}":{"${'m'.repeat(60)}":x}}`, `{"a":{"${'b/'.repeat(40)}":{"c":{"d":{"e":[1,2,x]}}}}}`, `{"a":"${'x'.repeat(90)}\\q"}`,
  ];
  const label = (b) => { const s = Buffer.isBuffer(b) ? b.toString('latin1').replace(/[\x80-\xff]/g, (c) => `<${c.charCodeAt(0).toString(16)}>`) : show(b); return s.length > 80 ? s.slice(0, 60) + `...(${s.length})` : s; };
  for (const b of bodies) {
    const out = [];
    for (const k of ['info', 'struct']) out.push(`${k} ${show((await send(`/bind/${k}`, b)).text)}`);
    console.log(`${label(b)} -> ${out.join(' | ')}`);
  }

  // ---------------------------------------------------------------- 2. PocketBase's own routes and the log
  await su.collections.create({ name: 'deep', type: 'base', listRule: '', viewRule: '', createRule: '@request.body.nope:isset = false', updateRule: '', deleteRule: '', fields: [{ name: 'title', type: 'text' }, { name: 'data', type: 'json', maxSize: 100000 }] });
  const routes = [['POST', '/api/collections/deep/records'], ['POST', '/api/collections/users/auth-with-password'], ['POST', '/api/collections/users/request-otp'], ['PATCH', '/api/settings'], ['POST', '/api/collections'], ['PUT', '/api/collections/import'], ['POST', '/api/batch'], ['POST', '/api/realtime'], ['POST', '/api/backups'], ['POST', '/api/settings/test/s3']];
  const broken = ['{"a":x}', '{"a":1,"a":2}', '{"identity":1,x', '{"identity":"a","password":[1,x]}', '{"meta":{"appName":1,"appURL":x}}', '{"name":1,x}', '{"requests":[{"method":1,x', '{"filesystem":5,"filesystem":x', '{"collections":{x', '{"clientId":1,x', '{"fields":[{"name":1}],x'];
  for (const [method, path] of routes) {
    for (const b of broken) {
      const r = await send(path, b, { method, token });
      console.log(`${method} ${path} ${b}: ${r.status} ${show(r.text).slice(0, 200)}`);
    }
  }
  const form = async (path, entries, method = 'POST') => {
    const fd = new FormData();
    for (const [k, v] of entries) fd.append(k, v);
    const res = await fetch(srv.url + path, { method, headers: { authorization: token }, body: fd });
    return `${res.status} ${show(await res.text()).replace(/"id":"[a-z0-9]{15}"/g, '"id":"<id>"').replace(/pbc_\d+/g, '<colid>').slice(0, 300)}`;
  };
  for (const v of ['{"title":x}', '{"title":"a"} x', '{"title":"a","title":"b"}', '[1]', '', ' ']) console.log(`form @jsonPayload ${JSON.stringify(v)}: ${await form('/api/collections/deep/records', [['@jsonPayload', v]])}`);
  await logsStored(srv.url, token);
  const logs = await su.logs.getList(1, 500, { filter: "data.status >= 400 && data.url !~ '/bind/'", sort: '@rowid', skipTotal: true });
  // sorted: PocketBase logs requests that follow each other closely in either order
  for (const l of logs.items.map((l) => `log ${l.level} ${l.message} ${l.data.status} ${show(JSON.stringify([l.data.error, l.data.details]))}`).sort()) console.log(l);

  // ---------------------------------------------------------------- 3. deep values
  const arrays = (n) => '['.repeat(n) + '1' + ']'.repeat(n);
  const objects = (n) => '{"a":'.repeat(n) + '1' + '}'.repeat(n);
  // the depth of the value under "data" in an answer, read without a JSON parser of limited depth
  const depth = (text) => { const m = /"data":([[{]+(?:"a":[[{]*)*)/.exec(text); return m ? `depth ${(m[1].match(/[[{]/g) ?? []).length}` : show(text).slice(0, 220); };
  const events = [];
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);
  await guest.collection('deep').subscribe('*', (e) => events.push(e));
  for (const n of [20, 63, 64, 65, 66, 100, 999, 1000, 1001, 5000, 9996, 9997, 9998, 9999, 10000, 10001]) {
    for (const [shape, value] of [['arrays', arrays(n)], ['objects', objects(n)]]) {
      const made = await send('/api/collections/deep/records', `{"title":"one","data":${value}}`);
      const id = /"id":"([a-z0-9]{15})"/.exec(made.text)?.[1];
      const out = [`create ${made.status} ${depth(made.text)}`];
      out.push(`hook ${(await send('/bind/depth', `{"data":${value}}`)).text}`);
      if (id) {
        const get = async (path) => { const res = await fetch(srv.url + path); return `${res.status} ${depth(await res.text())}`; };
        out.push(`view ${await get(`/api/collections/deep/records/${id}`)}`);
        out.push(`list ${await get(`/api/collections/deep/records?filter=${encodeURIComponent(`id="${id}"`)}`)}`);
        out.push(`fields ${await get(`/api/collections/deep/records/${id}?fields=data`)}`);
        out.push(`record in a hook ${show((await send('/bind/record', '{}')).text)}`);
        const patched = await send(`/api/collections/deep/records/${id}`, `{"data":${value}}`, { method: 'PATCH' });
        out.push(`update ${patched.status} ${depth(patched.text)}`);
        await send(`/api/collections/deep/records/${id}`, undefined, { method: 'DELETE', type: null });
      }
      console.log(`${n} ${shape}: ${out.join('; ')}`);
      if (shape === 'arrays') {
        const batch = await send('/api/batch', `{"requests":[{"method":"POST","url":"/api/collections/deep/records","body":{"title":"b","data":${value}}}]}`);
        console.log(`${n} batch: ${batch.status} ${depth(batch.text)}`);
        const f = new FormData();
        f.append('@jsonPayload', `{"title":"f","data":${value}}`);
        const res = await fetch(`${srv.url}/api/collections/deep/records`, { method: 'POST', body: f });
        console.log(`${n} form: ${res.status} ${depth(await res.text())}`);
        const settings = await send('/api/settings', `{"unknown":${value}}`, { method: 'PATCH', token });
        console.log(`${n} settings, an unknown member: ${settings.status}`);
        const login = await send('/api/collections/users/auth-with-password', `{"identity":"x@example.test","password":"12345678","unknown":${value}}`);
        console.log(`${n} sign-in, an unknown member: ${login.status}`);
      }
    }
  }
  // A rule reads a JSON value of the body as the text Go writes: sorted names, float64 numbers.
  await su.collections.create({ name: 'ruled', type: 'base', createRule: '@request.body.data = title', fields: [{ name: 'title', type: 'text' }, { name: 'data', type: 'json', maxSize: 100000 }] });
  for (const [value, texts] of [
    ['{"b":1,"a":[1,{"d":1,"c":2}]}', ['{"a":[1,{"c":2,"d":1}],"b":1}', '{"b":1,"a":[1,{"d":1,"c":2}]}']],
    ['{"a":1e21,"b":1e-7,"c":1.0}', ['{"a":1e+21,"b":1e-7,"c":1}', '{"a":1e+21,"b":1e-07,"c":1}', '{"a":1E+21,"b":1E-07,"c":1}', '{"a":1e21,"b":1e-7,"c":1.0}']],
    ['{"a":100000000000000000000,"b":0.000001,"c":-0,"d":12345678901234567890}', ['{"a":100000000000000000000,"b":0.000001,"c":-0,"d":12345678901234567000}', '{"a":1e+20,"b":1e-06,"c":0,"d":12345678901234567000}', '{"a":100000000000000000000,"b":0.000001,"c":0,"d":12345678901234567000}']],
    ['{"a":"<é&\\u0001/\\u2028"}', ['{"a":"<é&\\u0001/\u2028"}', '{"a":"\\u003cé\\u0026\\u0001/\\u2028"}']],
    [objects(3000), [objects(3000), 'x']], [arrays(3000), [arrays(3000), 'x']], [objects(9990), ['x']], [arrays(9990), ['x']],
  ]) for (const text of texts) console.log(`rule on ${show(value).slice(0, 80)} = ${show(text).slice(0, 80)}: ${(await send('/api/collections/ruled/records', `{"title":${JSON.stringify(text)},"data":${value}}`)).status}`);

  const filters = ['data.a.a.a != null', 'data != null', 'data:length > 0'];
  await send('/api/collections/deep/records', `{"title":"filter","data":${objects(200)}}`);
  for (const f of filters) { const res = await fetch(`${srv.url}/api/collections/deep/records?filter=${encodeURIComponent(`title="filter" && ${f}`)}`); console.log(`filter ${f} on 200 levels: ${res.status} ${/"totalItems":\d+/.exec(await res.text())}`); }
  await new Promise((r) => setTimeout(r, 500));
  console.log(`realtime events: ${events.length}, creates ${events.filter((e) => e.action === 'create').length}`);
  await guest.realtime.unsubscribe();
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit(0);
