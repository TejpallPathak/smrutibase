// $http.send in hooks against a server that answers byte for byte what a random plan says: status lines, headers, cookies,
// lengths, chunks, compressed bodies and redirects, right and broken; and random requests, whose bytes must be the same.
import { createServer } from 'node:net';
import { brotliCompressSync, gzipSync } from 'node:zlib';
import { lines, scripts } from '../scripts.mjs';

const { options, cleanup: removeHooks } = scripts('http', '', { env: { NO_PROXY: '*' } });
export { options };
export const share = 0.5;
const plans = new Map(), asked = { pb: new Map(), sb: new Map() }; let server;
export async function prepare() {
  server = createServer((c) => {
    let got = Buffer.alloc(0); c.on('error', () => {});
    c.on('data', (d) => {
      got = Buffer.concat([got, d]);
      const at = got.indexOf('\r\n\r\n'); if (at < 0) return;
      const head = got.subarray(0, at).toString('latin1'), m = /^[\w-]+ \/(pb|sb)\/(\d+)(\/\S*)? /.exec(head); if (!m) return c.end('HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n');
      const length = Number(/^content-length: *(\d+)/im.exec(head)?.[1] ?? 0); if (!/^transfer-encoding:/im.test(head) ? got.length < at + 4 + length : !got.includes('0\r\n\r\n', at)) return;
      const list = asked[m[1]]; list.set(m[2], (list.get(m[2]) ?? '') + got.toString('latin1').replaceAll(`/${m[1]}/`, '/<kind>/') + '\n#');
      const plan = plans.get(Number(m[2])); got = Buffer.alloc(0);
      const answer = m[3]?.startsWith('/then') ? { bytes: [Buffer.from('HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nthen')], closes: true } : plan;
      // The answer to a HEAD is over with its headers: without "Connection: close" the client uses the connection again, and
      // a body that came late would stand before the next answer. So only the headers are sent then.
      const keeps = head.startsWith('HEAD ') && answer && !answer.closes;
      if (!answer) return c.destroy(); // a request that came again after its case was over
      (async () => { for (const b of keeps ? headersOnly(answer) : answer.bytes) { c.write(Buffer.from(b.toString('latin1').replaceAll('<kind>', m[1]), 'latin1')); if (answer.bytes.length > 1) await new Promise((next) => setTimeout(next, 5)); } if (!keeps) c.end(); })();
    });
  });
  await new Promise((done) => server.listen(0, '127.0.0.1', done));
}
/** The parts of an answer without the bytes of its body. */
function headersOnly({ bytes, body }) {
  let left = bytes.reduce((n, b) => n + b.length, 0) - body; const parts = [];
  for (const b of bytes) { if (left > 0) parts.push(b.subarray(0, left)); left -= b.length; }
  return parts;
}
export const cleanup = async () => { removeHooks(); server?.close(); };

function plan(r) {
  const status = r.of([12, 'HTTP/1.1 200 OK'], [1, 'HTTP/1.1 200'], [1, 'HTTP/1.0 200 OK'], [1, 'HTTP/1.1 404 Not Found'], [1, 'HTTP/1.1 204 No Content'], [1, 'HTTP/1.1 304 Not Modified'], [0.5, 'HTTP/1.1 999 x'], [0.5, 'HTTP/1.1 20 OK'], [0.5, 'HTTP/2 200 OK'], [0.5, 'HTTP/1.1  200 OK'], [0.5, 'nonsense'], [0.5, 'HTTP/1.1 abc OK'], [0.5, 'http/1.1 200 ok'], [0.5, 'HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK'], [0.5, 'HTTP/1.1 103 Early Hints\r\nLink: x\r\n\r\nHTTP/1.1 200 OK'], [2, () => `HTTP/1.1 ${r.pick([301, 302, 303, 307, 308, 300, 305])} Go`]);
  const heads = [], add = (chance, list) => { if (r.chance(chance)) heads.push(r.pick(list)); };
  let body = Buffer.from(r.pick(['', 'text', '{"a":1}', '{"a":1', '[1,2]', '"x"', 'é😀', '\ufeff{"a":1}', 'x'.repeat(3000), '\0\xff', 'null', '5']), 'utf8');
  if (/ 30[0-8] /.test(status)) heads.push(`Location: ${r.pick(['/<kind>/1/then', '//', 'then?x=1', '', '/<kind>/1/then#f', 'ftp://x/y', ':bad', '/<kind>/1/th en', '/<kind>/1/then/é', '?q=1'])}`);
  add(0.6, ['Content-Type: application/json', 'Content-Type: text/html; charset=latin1', 'content-type:text/plain', 'Content-Type:']); add(0.4, ['X-A: 1', 'x-a:  two  ', 'X-A: é', 'X-A:\tt', 'X-A: 1\r\n folded', 'X A: 1', 'X-A : 1', ': x', 'nocolon', 'X-A: a\r\nX-A: b', 'X-Long: ' + 'y'.repeat(5000)]);
  add(0.4, ['Set-Cookie: a=1; Path=/; HttpOnly', 'Set-Cookie: a="q v"; Max-Age=5; Secure; SameSite=Lax', 'Set-Cookie: =x', 'Set-Cookie: a', 'Set-Cookie: a=1; Expires=Thu, 29 Feb 2024 10:00:00 GMT; Domain=.x.test', 'Set-Cookie: a=1\r\nSet-Cookie: b=2; Max-Age=0', 'Set-Cookie: a b=1', 'Set-Cookie: a=1; Expires=nope; x=y', 'Set-Cookie: a=é;Partitioned']);
  const how = r.of([8, 'length'], [3, 'chunked'], [2, 'close'], [1, 'wrong'], [1, 'both'], [0.5, 'broken chunks']);
  if (r.chance(0.2)) { const coding = r.pick(['gzip', 'gzip', 'br', 'deflate', 'GZIP', 'x']); heads.push(`Content-Encoding: ${coding}`); if (/gzip/i.test(coding)) { body = gzipSync(body); if (r.chance(0.2)) body = body.subarray(0, r.int(body.length)); if (r.chance(0.1)) body = Buffer.concat([body, Buffer.from('junk')]); } else if (coding === 'br') body = brotliCompressSync(body); }
  if (how === 'length' || how === 'both') heads.push(`Content-Length: ${body.length}`); if (how === 'wrong') heads.push(`Content-Length: ${r.pick([body.length + 5, Math.max(0, body.length - 2), 'x', '-1', '+3', ''])}`);
  if (how === 'chunked' || how === 'both' || how === 'broken chunks') {
    heads.push(`Transfer-Encoding: ${r.pick(['chunked', 'chunked', 'Chunked', 'gzip, chunked', 'identity'])}`); const cut = r.int(body.length + 1);
    body = Buffer.concat([...[body.subarray(0, cut), body.subarray(cut)].filter((x) => x.length).flatMap((x) => [Buffer.from(`${x.length.toString(16)}${r.pick(['', '', ';ext=1', ' '])}\r\n`), x, Buffer.from('\r\n')]), Buffer.from(r.pick(['0\r\n\r\n', '0\r\n\r\n', '0\r\nX-Trailer: 1\r\n\r\n', '0\r\n']))]);
    if (how === 'broken chunks') body = Buffer.from(r.pick(['zz\r\nabc\r\n0\r\n\r\n', '3\r\nabcdef\r\n0\r\n\r\n', '5\r\nab', '-1\r\n', '']));
  }
  if (how !== 'close' || !/ 200/.test(status) || r.chance(0.7)) heads.push('Connection: close'); // every answer ends its connection: one that is just closing would be used again by chance
  const all = Buffer.concat([Buffer.from(`${status}\r\n${heads.map((h) => h + '\r\n').join('')}\r\n`, 'utf8'), body]), cut = r.chance(0.15) ? r.int(all.length) : 0;
  const short = !cut && r.chance(0.03);
  const bytes = cut ? [all.subarray(0, cut), all.subarray(cut)] : short ? [all.subarray(0, r.int(all.length))] : [all], sent = bytes.reduce((n, b) => n + b.length, 0);
  return { bytes, closes: short || heads.includes('Connection: close'), body: Math.max(0, sent - (all.length - body.length)), says: `${status} | ${heads.join(' | ')} | ${body.subarray(0, 60).toString('latin1')}`.slice(0, 500) };
}
const J = JSON.stringify;
const request = (r) => {
  const o = [], method = r.pick(['', '"GET"', '"POST"', '"PUT"', '"DELETE"', '"HEAD"', '"get"', '"PATCH"', '"X-Y"', '"OPTIONS"', '""', '"BAD METHOD"']); if (method) o.push(`method: ${method}`);
  if (r.chance(0.5)) o.push(`body: ${r.pick(['"text"', 'JSON.stringify({ a: 1 })', '""', '"é"', 'toBytes("abc")', '(() => { const f = new FormData(); f.append("b", "1"); f.append("b", "é"); return f })()', '{ a: 1 }', '5', 'null', '"x".repeat(5000)'])}`);
  if (r.chance(0.15)) o.push(`data: { a: ${r.pick(['1', '"x"', 'null', '[1, 2]'])} }`);
  // (of two wrong headers, and of one name in two cases, Go takes either)
  const wrong = r.of([4, []], [1, () => [r.pick(['"X-É": "é"', '"": "x"', '"Bad Name": "1"', '"X-Line": "a\\nb"'])]]);
  if (r.chance(0.5)) o.push(`headers: { ${[...wrong, ...r.some(['"content-type": "application/json"', r.pick(['"X-Own": "1"', '"x-own": 5']), '"X-B": "a b"', '"User-Agent": "mine"', '"Host": "other.test"', '"Content-Length": "2"', r.pick(['"accept-encoding": "gzip"', '"Accept-Encoding": "identity"']), '"Cookie": "a=1"', '"X-N": null', '"Connection": "close"', '"Range": "bytes=0-1"', '"Transfer-Encoding": "chunked"'], 4)].join(', ')} }`);
  o.push(`timeout: ${r.pick(['60', '60', '60', '60.7'])}`); // (0 is no limit; no answer here may depend on the computer's speed)
  return o.join(', ');
};
let next = 10;
export async function step(p, r) {
  const list = Array.from({ length: 12 }, () => { const id = next++, x = plan(r); plans.set(id, x); x.bytes = x.bytes.map((b) => Buffer.from(b.toString('latin1').replaceAll('/1/then', `/${id}/then`), 'latin1')); x.id = id; return [id, x, request(r)]; });
  await lines(p, list.map(([id, x, o]) => ['http', `const who = $app.dataDir().includes("pb-test-") ? "pb" : "sb"; let x; try { x = $http.send({ url: "http://127.0.0.1:${server.address().port}/" + who + "/${id}${r.pick(['', '', '/a%20b?q=é&r= x', '?a=1#frag', '//x/../y'])}"${o ? ', ' : ''}${o} }) } catch (err) { if (/deadline exceeded/.test(String(err))) console.log("STUCK ${id}"); throw err }; return [x.statusCode, x.headers, x.cookies, x.raw, x.json, x.body] /* ${x.says.replaceAll('*/', '')} */`]), { normal: (t) => t.replace(/\/(pb|sb)\//g, '/<kind>/').replace(/127\.0\.0\.1:\d+->/g, '<me>->') });
  // every answer comes at once, so a request at its limit is a mistake in this test
  for (const s of [p.pb, p.sb]) if (/STUCK/.test(s.log())) throw new Error(`a request got no answer: ${s.log().match(/STUCK.*/)[0]}`);
  for (const [id, , o] of list) { const [a, b] = ['pb', 'sb'].map((k) => (asked[k].get(String(id)) ?? 'nothing').replace(/boundary=\w+/g, 'boundary=<b>').replace(/--[0-9a-f]{60}/g, '--<b>')); if (a !== b) p.differs(`the request for { ${o} }`, `200 ${a}`, `200 ${b}`, {}, `request ${shape(a, b)}`); for (const k of ['pb', 'sb']) asked[k].delete(String(id)); plans.delete(id); }
}
const shape = (a, b) => { let i = 0; while (i < a.length && a[i] === b[i]) i++; return `${a.slice(Math.max(0, i - 16), i + 16)} | ${b.slice(Math.max(0, i - 16), i + 16)}`.replace(/\d+/g, '#'); };
