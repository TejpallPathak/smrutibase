// The exact bytes of JSON answers (TASKS B16): text with every kind of character stored in a record and read back from
// each kind of answer: a record, a list, ?fields= with an excerpt, an error that repeats what was sent, a realtime
// event, the request log, a collection, the settings, a batch and a JS route. Each answer is printed as it came, with
// what isn't ASCII or not printable shown as <U+XXXX>, and whether its Content-Length is right. Ids, dates and random names
// are masked. Where Go writes a map's keys in random order (?fields=, a JS route's object) the keys are sorted.
//
//   node tests/probe/json-text-probe.mjs pb > pb.txt
//   node tests/probe/json-text-probe.mjs sb > sb.txt
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const texts = {
  plain: 'plain text', html: `<a href="x">it's & more</a> 1+1=2`, hindi: 'स्मृति याद', emoji: '😀 👨‍👩‍👧 🇮🇳', controls: '\u0001\b\t\n\u000b\f\r\u001f', del: '\u007f\u0080\u009f',
  separators: '\u2028 \u2029 \u00a0 \ufeff', slash: 'a/b \\ c', accents: 'é ü ß ñ Ā', private: '\ue000 \uffff \ufffd', cjk: '日本語 한국어 العربية', quote: '"', long: 'ä'.repeat(300),
};
const hooksDir = mkdtempSync(join(tmpdir(), 'json-text-'));
writeFileSync(join(hooksDir, 't.pb.js'), `
routerAdd("GET", "/js/{id}", (e) => { const r = $app.findRecordById("texts", e.request.pathValue("id")); $app.logger().warn("json " + r.get("t"), "text", r.get("t")); return e.json(200, { text: r.get("t"), json: r.get("j"), record: r }) })
`);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooksDir}`] });
const abort = new AbortController();
try {
  const show = (s) => [...s.replace(/\b(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z)\b/g, '<date>').replace(/"(id|collectionId)":"[a-z0-9_]{15,}"/g, '"$1":"<id>"').replace(/texts\/records\/[a-z0-9]{15}/g, 'texts/records/<id>').replace(/_[a-z0-9]{10}\./g, '_<r>.').replace(/"execTime":[\d.]+/, '"execTime":0')]
    .map((c) => { const n = c.codePointAt(0); return n >= 0x20 && n < 0x7f ? c : `<U+${n.toString(16).toUpperCase().padStart(4, '0')}>`; }).join('').replace(/(<U\+00E4>){20,}/g, (m) => `<U+00E4>x${m.length / 8}`);
  const raw = async (method, path, body, token) => {
    const res = await fetch(server.url + path, { method, headers: { ...(typeof body === 'string' ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) }, body });
    const bytes = Buffer.from(await res.arrayBuffer());
    return { status: res.status, text: bytes.toString('utf8'), length: res.headers.get('content-length'), bytes: bytes.length };
  };
  const sorted = (v) => Array.isArray(v) ? v.map(sorted) : v !== null && typeof v === 'object'
    ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v;
  const map = (r) => ({ ...r, text: JSON.stringify(sorted(JSON.parse(r.text))) });
  const print = (name, r) => console.log(`${name}: ${r.status} ${r.length === null || r.length === String(r.bytes) ? 'length ok' : `length ${r.length} of ${r.bytes}`}${/<date>|<id>/.test(show(r.text)) ? '' : ` ${r.bytes} bytes`} ${show(r.text)}`);
  const token = JSON.parse((await raw('POST', '/api/collections/_superusers/auth-with-password', JSON.stringify({ identity: server.email, password: server.password }))).text).token;
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await raw('PATCH', '/api/settings', JSON.stringify({ batch: { enabled: true }, logs: { minLevel: 0 } }), token);
  const made = await raw('POST', '/api/collections', JSON.stringify({ name: 'texts', type: 'base', ...open, fields: [{ name: 't', type: 'text' }, { name: 'j', type: 'json' }, { name: 's', type: 'select', values: Object.values(texts).filter((x) => x.trim() === x && x.length < 100 && x.length > 1), maxSelect: 5 }, { name: 'e', type: 'email' }] }), token);
  if (made.status !== 200) throw new Error(made.text);
  const ids = {};
  for (const [name, t] of Object.entries(texts)) {
    const r = await raw('POST', '/api/collections/texts/records', JSON.stringify({ t, j: { [t]: [t] } }));
    print(`create ${name}`, r);
    ids[name] = JSON.parse(r.text).id;
  }
  // escapes in what the client sends, kept or not
  for (const [name, body] of [['\\u escapes', '{"t":"\\u0928\\ud83d\\ude00\\u003c","j":{"a":"\\u0928\\/\\u003c"}}'], ['half a pair', '{"t":"a\\ud83db"}'], ['a number\'s text', '{"j":{"n":1.50,"e":1E3,"big":12345678901234567890}}'], ['spaces', '{"j": { "b" : [ 1 , 2 ] , "a" : null } }'], ['bad UTF-8', Buffer.from([0x7b, 0x22, 0x74, 0x22, 0x3a, 0x22, 0xff, 0x22, 0x7d])]]) {
    const res = await fetch(server.url + '/api/collections/texts/records', { method: 'POST', headers: { 'content-type': 'application/json' }, body });
    const b = Buffer.from(await res.arrayBuffer());
    print(`create with ${name}`, { status: res.status, text: b.toString('utf8'), length: res.headers.get('content-length'), bytes: b.length });
  }
  print('list', await raw('GET', '/api/collections/texts/records?sort=t&perPage=100'));
  print('fields', map(await raw('GET', `/api/collections/texts/records/${ids.html}?fields=t`)));
  print('excerpt', map(await raw('GET', `/api/collections/texts/records/${ids.hindi}?fields=t:excerpt(4,true)`)));
  print('filter', map(await raw('GET', `/api/collections/texts/records?fields=t&filter=${encodeURIComponent("t ~ 'याद' || t = '\"'")}&sort=t`)));
  print('error', await raw('POST', '/api/collections/texts/records', JSON.stringify({ s: ['<\'स्मृति\'>'], e: 'é' })));
  print('unknown collection', await raw('GET', '/api/collections/nope/records'));
  print('batch', await raw('POST', '/api/batch', JSON.stringify({ requests: [{ method: 'POST', url: '/api/collections/texts/records', body: { t: texts.hindi + texts.html } }] })));
  print('batch error', await raw('POST', '/api/batch', JSON.stringify({ requests: [{ method: 'POST', url: '/api/collections/texts/records', body: { e: '\'' } }] })));
  print('collection', map(await raw('GET', '/api/collections/texts?fields=fields', undefined, token)));
  print('settings', map(await raw('PATCH', '/api/settings?fields=meta', JSON.stringify({ meta: { appName: texts.hindi + ' <\'+&>' } }), token)));
  for (const n of ['html', 'hindi', 'emoji', 'controls', 'separators']) print(`JS route, ${n}`, map(await raw('GET', '/js/' + ids[n])));
  print('search in the URL', map(await raw('GET', '/api/collections/texts/records?fields=t&filter=' + encodeURIComponent('t = "it\'s <स्मृति>"'))));

  // a realtime event, as it comes over the wire
  const sse = await fetch(server.url + '/api/realtime', { signal: abort.signal });
  const reader = sse.body.getReader();
  const first = Buffer.from((await reader.read()).value).toString('utf8');
  await raw('POST', '/api/realtime', JSON.stringify({ clientId: first.match(/"clientId":"([^"]+)"/)[1], subscriptions: ['texts/*'] }));
  await raw('PATCH', `/api/collections/texts/records/${ids.html}`, JSON.stringify({ t: texts.html + texts.emoji }));
  console.log('realtime: ' + show(Buffer.from((await reader.read()).value).toString('utf8')).replace(/^id:\S+?<U\+000A>/, ''));

  await logsStored(server.url, token);
  print('logs', await raw('GET', `/api/logs?perPage=50&sort=@rowid&skipTotal=1&filter=${encodeURIComponent('message ~ "json " || (message ~ "filter" && message ~ "PATCH" = false && message ~ "/texts/")')}`, undefined, token));
  const db = new DatabaseSync(join(server.dataDir, 'auxiliary.db'), { readOnly: true });
  for (const r of db.prepare("SELECT data FROM _logs WHERE message LIKE 'json %' ORDER BY rowid").all()) console.log('stored log data: ' + show(r.data));
  db.close();
  const data = new DatabaseSync(join(server.dataDir, 'data.db'), { readOnly: true });
  for (const r of data.prepare('SELECT t, j FROM texts ORDER BY rowid').all()) console.log(`stored json: ${show(String(r.j))}`);
  data.close();
} finally {
  abort.abort();
  await server.stop();
  rmSync(hooksDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
