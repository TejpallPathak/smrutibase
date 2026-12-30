// Connections: several requests one after the other on one of them, sent whole, all at once or in pieces with pauses; long
// addresses, large and many headers; bodies with a length and in chunks, which the route reads, reads in part or leaves; what
// comes after a refused request. Every answer of a connection is compared, and how the connection ends.
import { connect } from 'node:net';
import { makeApp } from '../lib.mjs';
import { scripts } from '../scripts.mjs';

const { options, cleanup } = scripts('wire', String.raw`
["GET", "POST", "PUT", "DELETE"].forEach((m) => {
  routerAdd(m, "/wire/read", (e) => { const t = readerToString(e.request.body, 1 << 26); return require(__hooks + "/show.js")(e, t.length + " " + $security.md5(t)) }, $apis.bodyLimit(1 << 26))
  routerAdd(m, "/wire/part", (e) => require(__hooks + "/show.js")(e, readerToString(e.request.body, 5)))
  routerAdd(m, "/wire/leave", (e) => require(__hooks + "/show.js")(e, "left"))
  routerAdd(m, "/wire/refuse", (e) => { throw new ForbiddenError("no") })
  routerAdd(m, "/wire/small", (e) => require(__hooks + "/show.js")(e, toString(e.requestInfo().body).length), $apis.bodyLimit(50))
})
`, { files: { 'show.js': String.raw`
module.exports = (e, body) => {
  const q = e.request.url.query(), h = e.request.header, heads = ["X-A", "X-B", "X-Long", ...Array.from({ length: 120 }, (_, i) => "X-" + ["A", "B", "Long"][i % 3] + (i + 1))].filter((k) => h.get(k))
  return e.json(200, [e.request.method, e.request.url.path, q.get("q").length, $security.md5(q.get("q")), heads.length, $security.md5(heads.map((k) => k + ":" + (h.values(k) || []).join("|")).join("\n")), h.get("Cookie").length, e.request.contentLength, body])
}
` } });
export { cleanup, options };
export const share = 0.5;
export async function prepare(p, r) { await makeApp(p, r); }

const word = (r, n) => { const part = Array.from({ length: 1 + r.int(20) }, () => r.pick(['abc', '1', '-', '.', 'XYZ', '~', '_'])).join(''); return part.repeat(Math.ceil(n / part.length)).slice(0, n); };
const length = (r, large) => r.of([10, () => r.int(100)], [3, () => 1000 + r.int(9000)], [1.5, () => 8180 + r.int(30)], [large, () => 30_000 + r.int(300_000)], [large / 3, () => 900_000 + r.int(100_000)]);
function request(r, last) {
  const method = r.pick(['GET', 'GET', 'POST', 'POST', 'PUT', 'DELETE', 'HEAD']), route = r.of([8, () => `/wire/${r.pick(['read', 'read', 'part', 'leave', 'refuse', 'small'])}`], [1, '/api/health'], [1, '/nope'], [1, `/api/collections/docs/records/fuzzdoc00000001`], [1, '/api/collections/docs/records']);
  // (one large part in a request: Go limits the address and the headers together, SmrutiBase each of them)
  const real = method === 'HEAD' && /wire/.test(route) ? 'GET' : method; let large = r.chance(0.15) ? 3 : 0;
  const size = () => { const n = length(r, large); if (n > 20_000) large = 0; return n; };
  const heads = ['Host: x'], query = r.chance(0.6) ? `?q=${word(r, size())}` : '';
  for (let i = r.of([10, () => r.int(4)], [1, () => 90 + r.int(30)], [0.3, () => 500 + r.int(1500)]); i > 0; i--) heads.push(`${r.pick(['X-', 'x-'])}${r.pick(['A', 'b', 'Long'])}${r.int(3) ? i : ''}:${r.pick([' ', '', '  '])}${word(r, r.chance(0.1) ? size() : r.int(30))}${r.pick(['', ' '])}`);
  if (r.chance(0.1)) heads.push(`Cookie: a=${word(r, size())}`);
  let body = Buffer.alloc(0);
  if (real !== 'GET' && real !== 'HEAD' ? r.chance(0.85) : r.chance(0.1)) {
    const data = Buffer.from(r.of([3, () => JSON.stringify({ id: 'nope', t: word(r, size()) })], [2, () => word(r, size())], [1, ''], [1, () => `GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n`]));
    if (r.chance(0.6)) heads.push(data[0] === 123 && r.chance(0.7) ? 'Content-Type: application/json' : 'Content-Type: text/plain');
    if (r.chance(0.35)) {
      heads.push(r.pick(['Transfer-Encoding: chunked', 'transfer-encoding: Chunked'])); const parts = [];
      for (let at = 0; at < data.length;) { const n = Math.min(data.length - at, 1 + r.int(r.pick([10, 5000, 100_000]))); parts.push(Buffer.from(`${r.pick(['', '0'])}${n.toString(16)}${r.pick(['', '', ';a=b'])}\r\n`), data.subarray(at, at + n), Buffer.from('\r\n')); at += n; if (parts.length > 300) { parts.push(Buffer.from(`${(data.length - at).toString(16)}\r\n`), data.subarray(at), Buffer.from('\r\n')); if (at === data.length) parts.splice(-3); break; } }
      body = Buffer.concat([...parts, Buffer.from(`0\r\n${r.pick(['', '', 'X-Trailer: 1\r\n'])}\r\n`)]);
    } else { heads.push(`Content-Length: ${data.length}`); body = data; }
  }
  if (last || r.chance(0.03)) heads.push('Connection: close');
  return { method: real, bytes: Buffer.concat([Buffer.from(`${real} ${route}${query} HTTP/1.1\r\n${heads.join('\r\n')}\r\n\r\n`, 'latin1'), body]), note: `${real} ${route} q ${query.length} heads ${heads.length} of ${heads.join('').length} body ${body.length}${/chunked/i.test(heads.join()) ? ' chunked' : ''}` };
}

/** Sends the pieces with their pauses and reads until the server ends the connection. */
const talk = (s, pieces, together) => new Promise((resolve) => {
  const c = connect(s.port, '127.0.0.1'), got = []; let over = false;
  const timer = setTimeout(() => done('still open after 60 s'), 60_000), done = (end) => { if (over) return; over = true; clearTimeout(timer); c.destroy(); resolve({ end, bytes: Buffer.concat(got) }); };
  c.setNoDelay(true); c.on('data', (d) => got.push(d)); c.on('end', () => done('ended')); c.on('close', () => done('ended')); c.on('error', () => done('reset'));
  c.on('connect', async () => { if (together) return c.write(Buffer.concat(pieces.map((x) => x.bytes))); for (const x of pieces) { if (over) return; c.write(x.bytes); if (x.pause) await new Promise((d) => setTimeout(d, x.pause)); } });
});
/** The answers that came on a connection, without what each server adds to them. One that a reset cut off is no answer. */
export function answers(p, s, { end, bytes }, methods) {
  const out = []; let rest = bytes;
  for (const method of methods) {
    const cut = () => { out.push(rest.length && end !== 'reset' ? `cut off: ${rest.length} bytes` : 'no answer'); rest = Buffer.alloc(0); };
    let at = rest.indexOf('\r\n\r\n'), whole = true; if (at < 0) { cut(); break; }
    const [first, ...head] = rest.subarray(0, at).toString('latin1').split('\r\n'), get = (k) => head.find((h) => h.toLowerCase().startsWith(`${k}:`))?.slice(k.length + 1).trim(), status = first.split(' ')[1]; rest = rest.subarray(at + 4);
    let body = Buffer.alloc(0);
    if (method !== 'HEAD' && status !== '204' && status !== '304') {
      if (/chunked/i.test(get('transfer-encoding') ?? '')) { const parts = []; for (;;) { at = rest.indexOf('\r\n'); const n = parseInt(rest.subarray(0, Math.max(at, 0)).toString(), 16); if (!(rest.length >= at + 4 + n)) { whole = false; break; } parts.push(rest.subarray(at + 2, at + 2 + n)); rest = rest.subarray(at + 4 + n); if (!n) break; } body = Buffer.concat(parts); } else { const n = Number(get('content-length') ?? rest.length); whole = rest.length >= n; if (whole) { body = rest.subarray(0, n); rest = rest.subarray(n); } }
      if (!whole) { cut(); break; }
    }
    if (/^(400|414|431)$/.test(status) && !get('cross-origin-opener-policy')) { out.push('refused'); rest = Buffer.alloc(0); break; } // by the server itself: Go says why, Kestrel doesn't
    out.push(`${status} ${get('content-type') ?? ''} ${p.mask(s, body.toString('utf8'))}`);
  }
  return [...out, ...(rest.length ? [`${rest.length} bytes more`] : []), end];
}

/**
 * A server that refuses a request, or leaves a large body, ends the connection, and what was on its way may get lost: only
 * what came from both is compared then. Go does it sooner than SmrutiBase, which reads on, so its clean end counts.
 */
export function onlyWhatCame(a, b) {
  const lost = (x) => x.at(-1) === 'reset' || x.at(-2) === 'no answer';
  if (lost(a) || (lost(b) && b.at(-1) === 'reset')) { const n = Math.min(...[a, b].map((x) => x.length - 1 - (x.at(-2) === 'no answer' ? 1 : 0))); a.length = n; b.length = n; }
}

export async function step(p, r) {
  const list = Array.from({ length: 1 + r.int(4) }, (_, i, n = 0) => i).map((i, _, all) => request(r, i === all.length - 1)), way = r.pick(['together', 'one by one', 'pieces']);
  // no more than a few pauses, so that a step stays short
  const pieces = way !== 'pieces' ? list : list.flatMap((x) => { const out = []; let at = 0; for (let k = r.int(4); k > 0 && at < x.bytes.length; k--) { const n = 1 + r.int(Math.min(x.bytes.length - at, r.pick([20, 400, 1e6]))); out.push({ bytes: x.bytes.subarray(at, at + n), pause: r.int(4) }); at += n; } out.push({ bytes: x.bytes.subarray(at) }); return out; });
  p.count += list.length;
  const [a, b] = await Promise.all([p.pb, p.sb].map(async (s) => answers(p, s, await talk(s, pieces, way === 'together'), list.map((x) => x.method))));
  onlyWhatCame(a, b);
  if (JSON.stringify(a) === JSON.stringify(b)) return;
  const i = a.findIndex((x, k) => x !== b[k]);
  p.differs(`${way}: ${list.map((x) => x.note).join(' + ')}`, a.join('\n'), b.join('\n'), {}, `${(list[i]?.note ?? 'end').replace(/\d+/g, '#')}: ${(a[i] ?? '').slice(0, 30)} | ${(b[i] ?? '').slice(0, 30)}`.replace(/[0-9a-f]{32}/g, '#'));
}
