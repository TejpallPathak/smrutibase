// The value of a json field, as it was sent and as it is answered (TASKS B77): JSON texts with white space, needless escapes,
// numbers of every form and names that come twice, sent as text, in a form, by a hook and by another program, then read as
// a record, a list, picked by ?fields=, in a hook and as a realtime event (where a line break would end the event's line).
// Then half of a surrogate pair, which .NET refuses to read as text, in every place that takes JSON. One line per case.
// Usage: node tests/probe/json-values-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', hooks = mkdtempSync(join(tmpdir(), 'json-values-js-'));
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => { try { const v = new Function("e", e.request.header.get("x-code"))(e); return v === undefined ? e.string(200, "nothing") : e.json(200, v) } catch (err) { return e.string(200, "throws " + String(err)) } })
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`] });
// ?fields= writes the members in Go's random map order
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
let su = '';
const call = async (method, path, body, headers = {}) => {
  const form = body instanceof FormData, res = await fetch(srv.url + path, { method, headers: { ...(!form && { 'content-type': 'application/json' }), authorization: su, ...headers }, body: body === undefined || form || typeof body === 'string' ? body : JSON.stringify(body) });
  return { status: res.status, text: await res.text() };
};
const show = async (what, method, path, body, headers, { order = false } = {}) => {
  let { status, text } = await call(method, path, body, headers);
  if (order) try { text = JSON.stringify(sorted(JSON.parse(text))); } catch { /* no JSON */ }
  console.log(`${what}: ${status} ${JSON.stringify(text.replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/"secret":"[^"]*"/g, '')).slice(1, -1).slice(0, 700)}`);
};
/** A realtime client that has every event as it came. `next` waits for one, `ready` gives one that is there already. */
async function listen(subscriptions) {
  const stop = new AbortController(), res = await fetch(srv.url + '/api/realtime', { signal: stop.signal }), decoder = new TextDecoder();
  let seen = '', wake = () => {};
  (async () => { try { for await (const part of res.body) { seen += decoder.decode(part, { stream: true }); wake(); } } catch { /* stopped */ } })();
  const ready = (name) => { const at = seen.indexOf(`event:${name}`), end = seen.indexOf('\n\n', at); if (at < 0 || end < 0) return; const event = seen.slice(at, end); seen = seen.slice(0, at) + seen.slice(end + 2); return event; };
  // an event that never comes, or comes in pieces, must not hold up the rest
  const next = async (name) => { for (const end = Date.now() + 10_000; Date.now() < end;) { const event = ready(name); if (event) return event; await new Promise((go) => { wake = go; setTimeout(go, 500); }); } return `event:${name}: none in 10 seconds`; };
  const clientId = (await next('PB_CONNECT')).match(/"clientId":"([^"]+)"/)[1];
  return { clientId, next, ready, stop: () => stop.abort(), subscribed: subscriptions && (await call('POST', '/api/realtime', { clientId, subscriptions })).status };
}
/** The topics on which a client gets a record's changes. PocketBase sends each event on its own, in any order: all have come when every change came on the same topics, and nothing follows. */
async function topics(client, plain, changes) {
  const got = new Map(changes.map((t) => [t, new Set()])), names = (t) => [...got.get(t)].sort().join(' | ');
  const take = (event) => got.get(/"t":"(\w+)"/.exec(event)?.[1])?.add(decodeURIComponent(event.split('\n')[0].slice(6)));
  for (;;) {
    const event = await client.next('notes/');
    if (event.includes(': none in')) return `${changes.map(names).join(' || ')} ${event}`;
    take(event);
    while (changes.every((t) => got.get(t).has(plain) && names(t) === names(changes[0]))) {
      await new Promise((go) => setTimeout(go, 200));
      const more = client.ready('notes/');
      if (!more) return names(changes[0]);
      take(more);
    }
  }
}

try {
  su = JSON.parse((await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text).token;
  await call('POST', '/api/collections', { id: 'jsonvalues00001', name: 'notes', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '', fields: [{ name: 't', type: 'text' }, { name: 'j', type: 'json' }, { name: 'm', type: 'select', values: ['a', 'b'], maxSelect: 2 }] });
  await call('PATCH', '/api/settings', { batch: { enabled: true } });
  const id = 'one000000000000', one = `/api/collections/notes/records/${id}`;
  await call('POST', '/api/collections/notes/records', { id });

  console.log('=== a JSON text');
  const texts = ['{ "a": 1 }', '{"a":\t1,\n"b" : [ 1 , 2 ] }', '{\r\n  "a": {\r\n    "b": "c d"\r\n  }\r\n}', '{"a":"\\u0041"}', '{"a":"\\/x"}', '{"\\u0061":1}', '{"a":"\\u00e9"}', '{"a":"\\ud83d\\ude00"}', '{"a":"\\u0001\\u001f\\u007f\\u001F\\u000a"}', '{"a":"\\u2028\\u003c<&"}', '{"a":"\\b\\f\\n\\r\\t\\"\\\\"}', '{"a":"x \\\\"}', '{"a b":"c  d"}', '{"a":1.0}', '{"a":1E5}', '{"a":-0}',
    '{"a":100000000000000000000000}', '{"a":12345678901234567890}', '{"a":0.1000}', '{"a":1e-7}', '{"a":1,"a":2}', '{"a":1,"\\u0061":2}', '{"a":{"b":1,"b":1}}', '[1, 2]', ' 5 ', ' "x" ', '"\\u0041"', 'true ', '\n{}', '1.50', '[ ]', '{ }', '"a b"', 'null', ' null ', 'x', '"', '{"a":}', '[1,]'];
  const client = await listen(['notes/*']);
  for (const [i, t] of texts.entries()) {
    const name = JSON.stringify(t), form = new FormData(); form.append('j', t);
    await show(`${name} text`, 'PATCH', one, { j: t });
    await show(`${name} view`, 'GET', one); await show(`${name} picked`, 'GET', `${one}?fields=j`, undefined, {}, { order: true }); await show(`${name} picked deeper`, 'GET', `${one}?fields=j.a`, undefined, {}, { order: true });
    await show(`${name} form`, 'PATCH', one, form); await show(`${name} stored`, 'POST', '/api/sql?fields=rows', { query: 'select j from notes' });
    await show(`${name} in a hook`, 'POST', '/run', '{}', { 'x-code': `const r = $app.findRecordById("notes", "${id}"); return { record: r, value: r.get("j"), text: r.getString("j"), again: JSON.stringify(r), parsed: JSON.stringify(JSON.parse(r.getString("j"))) }` }, { order: true });
    await call('PATCH', one, { t: `n${i}` });
    let event; do event = await client.next('notes/*'); while (!event.includes(`"t":"n${i}"`) && !event.includes(': none in'));
    console.log(`${name} event: ${JSON.stringify(event.replace(/id:\S+/, '').replace(/"(created|updated)":"[^"]*",?/g, ''))}`);
  }
  client.stop();
  for (const t of ['{ "a": 1 }', '{"a":"\\u0041"}', '{"a":\n1}']) { await call('POST', '/api/sql', { query: `update notes set j = '${t}'` }); await show(`${JSON.stringify(t)} by another program`, 'GET', one); await show(`${JSON.stringify(t)} list`, 'GET', '/api/collections/notes/records?skipTotal=1'); }

  console.log('=== half of a surrogate pair');
  for (const [i, [name, bad]] of Object.entries({ high: '\\ud83d', low: '\\ude00', apart: '\\ud83d \\ude00', swapped: '\\ude00\\ud83d', whole: '\\ud83d\\ude00' }).entries()) {
    const own = `lone0000000000${i}`, path = `/api/collections/notes/records/${own}`, picked = { order: true };
    await show(`${name}, text`, 'POST', '/api/collections/notes/records?fields=t,j', `{"id":"${own}","t":"x${bad}y"}`, {}, picked);
    await show(`${name}, name of a member`, 'POST', '/api/collections/notes/records?fields=t', `{"id":"lonk0000000000${i}","${bad}":"x"}`);
    await call('POST', '/api/collections/notes/records', { id: own, t: 'plain' });
    await show(`${name}, json`, 'PATCH', `${path}?fields=j`, `{"j":{"a":"x${bad}y"}}`); await show(`${name}, name in json`, 'PATCH', `${path}?fields=j`, `{"j":{"${bad}":1}}`);
    await show(`${name}, json as text`, 'PATCH', `${path}?fields=j`, { j: `{"a":"x${bad}y"}` }); await show(`${name}, view`, 'GET', `${path}?fields=j`); await show(`${name}, select`, 'PATCH', `${path}?fields=m`, `{"m":["a","${bad}"]}`);
    const payload = new FormData(); payload.append('@jsonPayload', `{"t":"x${bad}y"}`); await show(`${name}, form's payload`, 'PATCH', `${path}?fields=t`, payload);
    const form = new FormData(); form.append('j', `{"a":"x${bad}y"}`); await show(`${name}, form's json`, 'PATCH', `${path}?fields=j`, form);
    await show(`${name}, sign in`, 'POST', '/api/collections/users/auth-with-password', `{"identity":"${bad}","password":"x"}`); await show(`${name}, settings`, 'PATCH', '/api/settings?fields=meta.appName', `{"meta":{"appName":"x${bad}y"}}`);
    await show(`${name}, rule`, 'PATCH', '/api/collections/notes?fields=listRule', `{"listRule":"t != 'x${bad}y'"}`); await show(`${name}, sql`, 'POST', '/api/sql?fields=rows', `{"query":"select 'x${bad}y'"}`);
    await show(`${name}, batch`, 'POST', '/api/batch', `{"requests":[{"method":"PATCH","url":"${path}?fields=t,j","body":{"t":"x${bad}y","j":["${bad}"]}}]}`, {}, picked);
    await show(`${name}, hook reads`, 'POST', '/run', `{"t":"x${bad}y"}`, { 'x-code': 'return e.requestInfo().body' });
    await show(`${name}, hook writes`, 'POST', '/run?fields=t,j', '{}', { 'x-code': `const r = $app.findRecordById("notes", "${own}"); r.set("t", "x${bad}y"); r.set("j", { a: "x${bad}y" }); $app.save(r); return r` }, picked);
    const c = await listen(), options = (o) => `notes/${own}?options=${encodeURIComponent(o)}`;
    await show(`${name}, subscription`, 'POST', '/api/realtime', { clientId: c.clientId, subscriptions: [options(`{"query":{"filter":"t = 'none'","x":"${bad}"}}`), options(`{"query":{"x":"${bad}","filter":"t = 'none'"}}`), options(`{"headers":{"${bad}":"1"}}`), `notes/${own}`] });
    for (const t of ['now', 'then', 'last']) await call('PATCH', path, { t });
    console.log(`${name}, events: ${(await topics(c, `notes/${own}`, ['now', 'then', 'last'])).replaceAll(`notes/${own}`, 'it')}`);
    await show(`${name}, topic`, 'POST', '/api/realtime', `{"clientId":"${c.clientId}","subscriptions":["x${bad}y"]}`); c.stop();
  }
} finally { await srv.stop(); rmSync(hooks, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
