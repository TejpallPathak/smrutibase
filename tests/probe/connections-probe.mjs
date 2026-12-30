// What the server takes from a client before any route runs (TASKS B86): long addresses, large and many headers, headers in
// other encodings, a whole URL as the address, uploads that pause, several requests on one connection, and bodies of GET
// and DELETE requests, which the rules see. One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/connections-probe.mjs [pb|sb]
import { connect } from 'node:net';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', dir = mkdtempSync(join(tmpdir(), `connections-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), String.raw`
routerAdd("GET", "/show", (e) => e.json(200, { q: e.request.url.query().get("q").length, a: e.request.header.get("X-A").slice(0, 40), length: e.request.header.get("X-A").length, host: e.request.host, all: (e.request.header.values("X-A") || []).map((x) => x.length), none: e.request.header.values("X-Nope"), info: (e.requestInfo().headers["x_a"] || "").length }))
routerAdd("POST", "/show", (e) => e.json(200, readerToString(e.request.body).length))
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] });
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
/** Sends the parts, each after its pause, and gives every answer until the server ends the connection: status and body. */
const talk = (...parts) => new Promise((resolve) => {
  const socket = connect(srv.port, '127.0.0.1'), got = [];
  const done = () => {
    const out = []; let rest = Buffer.concat(got);
    for (let at; (at = rest.indexOf('\r\n\r\n')) >= 0;) {
      const head = rest.subarray(0, at).toString('latin1'), length = Number(/^content-length: (\d+)/im.exec(head)?.[1] ?? 0), body = rest.subarray(at + 4, at + 4 + length).toString('utf8'); rest = rest.subarray(at + 4 + length);
      let shown = body; try { shown = JSON.stringify(sorted(JSON.parse(body))); } catch { /* text */ }
      // refused by the server itself: Go says why in a text, SmrutiBase's server says nothing
      out.push(/^HTTP\/1.1 (414|431)/.test(head) ? 'too large' : `${head.split(' ')[1]} ${shown.slice(0, 260)}`);
    }
    resolve(out.join(' + ') || 'no answer');
  };
  socket.on('data', (d) => got.push(d)); socket.on('error', done); socket.on('close', done);
  socket.on('connect', async () => { for (const part of parts) { if (typeof part === 'number') await wait(part); else if (!socket.destroyed) socket.write(part); } });
});
const get = (path, ...heads) => `GET ${path} HTTP/1.1\r\n${['Host: x.test', 'Connection: close', ...heads].join('\r\n')}\r\n\r\n`;
const show = async (name, answer) => console.log(`${name} -> ${(await answer).replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>')}`);
try {
  const su = (await (await fetch(`${srv.url}/api/collections/_superusers/auth-with-password`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json()).token;
  const post = (path, body, method = 'POST') => fetch(srv.url + path, { method, headers: { authorization: su, 'content-type': 'application/json' }, body: JSON.stringify(body) });
  const rule = '@request.body.key = "open"';
  await post('/api/collections', { name: 'notes', type: 'base', listRule: rule, viewRule: rule, deleteRule: rule, fields: [{ name: 't', type: 'text' }] });
  await post('/api/collections', { name: 'free', type: 'base', listRule: '', viewRule: '', createRule: '', fields: [{ name: 't', type: 'text' }] });
  await post('/api/settings', { batch: { enabled: true } }, 'PATCH');
  for (let i = 0; i < 4; i++) { await post('/api/collections/notes/records', { id: `note0000000000${i}`, t: `n${i}` }); await post('/api/collections/free/records', { id: `free0000000000${i}`, t: `f${i}` }); }

  console.log('=== long addresses and large headers');
  for (const n of [100, 950, 3400]) await show(`a filter with ${n} letters of another script`, talk(get(`/api/collections/free/records?fields=id&skipTotal=1&filter=${encodeURIComponent(`t = '${'न'.repeat(n)}' || t = 'f2'`)}`)));
  for (const n of [100, 8100, 8200, 70_000, 1_000_000, 1_060_000]) await show(`an address of ${n} letters`, talk(get(`/show?q=${'a'.repeat(n)}`)));
  for (const n of [100, 33_000, 1_000_000, 1_060_000]) await show(`a header of ${n} letters`, talk(get('/show', `X-A: ${'a'.repeat(n)}`)));
  for (const n of [99, 101, 498, 499]) await show(`${n} headers and two more`, talk(get('/api/health', ...Array.from({ length: n }, (_, i) => `X-${i}: 1`))));
  await show('one name 499 times', talk(get('/api/health', ...Array(499).fill('X-A: 1'))));
  await show('a cookie of 40,000 letters', talk(get('/api/health', `Cookie: a=${'b'.repeat(40_000)}`)));

  console.log('=== headers');
  await show('a letter as UTF-8', talk(get('/show', 'X-A: é')));
  await show('a letter as one byte, as browsers send it', talk(Buffer.from(get('/show', 'X-A: caf\xe9'), 'latin1')));
  await show('two of a name', talk(get('/show', 'X-A: 1', 'x-a: 2')));
  await show('a whole URL as the address', talk(get('http://x.test/show')));
  await show('a whole URL with another host', talk(get('http://other.test:81/show')));

  console.log('=== connections');
  const upload = JSON.stringify({ id: 'slow00000000001', t: 'x'.repeat(60) }), head = `POST /api/collections/free/records?fields=id HTTP/1.1\r\nHost: x\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: ${upload.length}\r\n\r\n`;
  await show('an upload that pauses', talk(head, 6500, upload.slice(0, 20), 200, upload.slice(20)));
  const one = (method, path, body = '', ...heads) => `${method} ${path} HTTP/1.1\r\nHost: x\r\n${[...heads, `Content-Length: ${body.length}`].join('\r\n')}\r\n\r\n${body}`;
  await show('five requests at once', talk(one('GET', '/show?q=1') + one('POST', '/show', '12345') + one('POST', '/nope', 'nobody reads this') + one('POST', '/show', get('/api/health')) + get('/show?q=22')));

  console.log('=== bodies of GET and DELETE');
  const ask = (method, path, body, type = 'application/json', chunked = false) => talk(`${method} ${path} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n${type ? `Content-Type: ${type}\r\n` : ''}${chunked ? `Transfer-Encoding: chunked\r\n\r\n${body.length.toString(16)}\r\n${body}\r\n0\r\n\r\n` : `Content-Length: ${body.length}\r\n\r\n${body}`}`);
  const list = '/api/collections/notes/records?fields=id', view = (i) => `/api/collections/notes/records/note0000000000${i}?fields=id`;
  for (const [body, type] of [['{"key":"open"}'], ['{"key":"shut"}'], [''], ['{"key":'], ['key=open', 'application/x-www-form-urlencoded'], ['{"key":"open"}', 'text/plain'], ['{"key":"open"}', ''], ['x', 'text/plain'], ['[]']]) for (const chunked of [false, true]) {
    await show(`GET a list with ${JSON.stringify(body)} ${type ?? ''}${chunked ? ' in chunks' : ''}`, ask('GET', list, body, type, chunked));
    await show(`GET a record with ${JSON.stringify(body)} ${type ?? ''}${chunked ? ' in chunks' : ''}`, ask('GET', view(0), body, type, chunked));
  }
  await show('a rule that needs a body, without one', talk(get(view(0))));
  await show('DELETE with the wrong body', ask('DELETE', view(1), '{"key":"shut"}')); await show('DELETE with the body', ask('DELETE', view(1), '{"key":"open"}'));
  const batch = async (requests) => { const res = await fetch(`${srv.url}/api/batch`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ requests }) }); return `${res.status} ${JSON.stringify(sorted(await res.json()))}`; };
  await show('DELETE in a batch with the wrong body', batch([{ method: 'DELETE', url: view(2), body: { key: 'shut' } }])); await show('DELETE in a batch with the body', batch([{ method: 'DELETE', url: view(2), body: { key: 'open' } }]));
  await show('what is left', fetch(`${srv.url}/api/collections/notes/records?fields=id&sort=id`, { headers: { authorization: su } }).then((r) => r.text()).then((t) => JSON.stringify(sorted(JSON.parse(t)))));
} finally { await srv.stop(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
