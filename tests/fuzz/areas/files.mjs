// Files: uploads of every kind and size with odd names, what is stored and served (ranges, thumbs, tokens), replaced and
// deleted files, and pictures of random sizes whose thumbs are compared pixel by pixel.
import { deflateSync } from 'node:zlib';
import { decodePng } from '../../lib/png.mjs';
import { makeApp } from '../lib.mjs';

const crcTable = Array.from({ length: 256 }, (_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
const crc = (b) => { let c = 0xffffffff; for (const x of b) c = crcTable[(c ^ x) & 255] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };
const chunk = (type, data) => { const b = Buffer.concat([Buffer.from(type), data]), out = Buffer.alloc(8); out.writeUInt32BE(data.length, 0); out.writeUInt32BE(crc(b), 4); return Buffer.concat([out.subarray(0, 4), b, out.subarray(4)]); };
/** A PNG of random pixels in one of the colour types; sometimes with a mistake in it. */
function png(r) {
  const [w, h] = [1 + r.int(r.pick([4, 40, 120])), 1 + r.int(r.pick([4, 40, 120]))], type = r.pick([0, 2, 3, 4, 6]), depth = type === 3 ? r.pick([1, 2, 4, 8]) : type === 0 ? r.pick([1, 2, 4, 8, 16]) : r.pick([8, 8, 16]);
  const per = { 0: 1, 2: 3, 3: 1, 4: 2, 6: 4 }[type], line = Math.ceil((w * per * depth) / 8), rows = [], smooth = r.chance(0.5);
  for (let y = 0; y < h; y++) { const b = Buffer.alloc(line + 1); b[0] = r.int(5); for (let x = 0; x < line; x++) b[x + 1] = type === 3 && depth === 8 ? r.int(8) : smooth ? (x * 3 + y) & 255 : r.int(256); rows.push(b); }
  const head = Buffer.alloc(13); head.writeUInt32BE(w, 0); head.writeUInt32BE(h, 4); head[8] = depth; head[9] = type;
  const parts = [chunk('IHDR', head)];
  if (type === 3) { parts.push(chunk('PLTE', Buffer.from(Array.from({ length: 3 * Math.min(256, 2 ** depth) }, () => r.int(256))))); if (r.chance(0.5)) parts.push(chunk('tRNS', Buffer.from([0, 128]))); } else if (r.chance(0.2) && type !== 4 && type !== 6) parts.push(chunk('tRNS', Buffer.alloc(type === 0 ? 2 : 6)));
  if (r.chance(0.2)) parts.push(chunk('tEXt', Buffer.from('a\0b')));
  parts.push(chunk('IDAT', deflateSync(Buffer.concat(rows))), chunk('IEND', Buffer.alloc(0)));
  const all = Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), ...parts]);
  return r.chance(0.08) ? all.subarray(0, r.int(all.length)) : all;
}
/** A BMP with 24 or 32 bits or a palette. */
function bmp(r) {
  const [w, h] = [1 + r.int(30), 1 + r.int(30)], bits = r.pick([8, 24, 32]), line = Math.ceil((w * bits) / 32) * 4, palette = bits === 8 ? 1024 : 0, b = Buffer.alloc(54 + palette + line * h, 0);
  b.write('BM'); b.writeUInt32LE(b.length, 2); b.writeUInt32LE(54 + palette, 10); b.writeUInt32LE(40, 14); b.writeInt32LE(w, 18); b.writeInt32LE(r.chance(0.3) ? -h : h, 22); b.writeUInt16LE(1, 26); b.writeUInt16LE(bits, 28);
  for (let i = 54; i < b.length; i++) b[i] = r.int(256);
  return b;
}
const kinds = {
  png, bmp, text: (r) => Buffer.from('0123456789\n'.repeat(r.int(60))), html: () => Buffer.from('<!DOCTYPE html><script>1</script>'), svg: () => Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"/>'), json: () => Buffer.from('{"a":1}'), empty: () => Buffer.alloc(0),
  gif: (r) => Buffer.from(r.chance(0.5) ? 'R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7' : 'R0lGODdhAgACAPAAAP8AAAAA/ywAAAAAAgACAAACAoRRADs=', 'base64'), bytes: (r) => Buffer.from(Array.from({ length: r.int(300) }, () => r.int(256))), pdf: () => Buffer.from('%PDF-1.4\n%%EOF'), zip: () => Buffer.from('504b0506' + '00'.repeat(18), 'hex'), xml: () => Buffer.from('<?xml version="1.0"?><a/>'), utf16: () => Buffer.from('fffe61006200', 'hex'),
};
const names = ['a.txt', 'A B.TXT', 'ünï.png', 'x', '.hidden', 'a.b.c.tar.gz', 'very'.repeat(40) + '.png', '../../up.txt', 'a/b.txt', 'a\\b.txt', 'nul.txt', 'x.', ' .png', '😀.png', 'a%20b.txt', "it's.png", 'x.html', 'CamelCaseName.JPG', 'a__b--c.txt', 'x.verylongextensionname', '"q".txt'];

export async function prepare(p, r) {
  await makeApp(p, r);
  const f = (name, more) => ({ id: `f_${name}`, name, type: 'file', maxSelect: 1, ...more });
  await p.send({ method: 'POST', path: '/api/collections', as: 'su', body: { id: 'fuzzfiles000001', name: 'store', type: 'base', listRule: '', viewRule: '@request.auth.id != ""', createRule: '', updateRule: '', deleteRule: '',
    fields: [f('any', { maxSelect: 4, thumbs: ['10x10', '20x0', '0x15', '30x20t', '30x20b', '25x30f', '200x200'] }), f('one', { maxSize: 400 }), f('pic', { mimeTypes: ['image/png', 'image/bmp', 'image/gif'], thumbs: ['16x16', '33x7f'] }), f('safe', { protected: true, thumbs: ['8x8'] })] } });
  p.records = [];
}
const same = (x) => { // two PNGs with the same pixels are the same picture (Go's compressor writes other bytes)
  if (x.pb.buffer.equals(x.sb.buffer)) return true;
  try { const [a, b] = [decodePng(x.pb.buffer), decodePng(x.sb.buffer)]; return a.width === b.width && a.height === b.height && Buffer.from(a.data ?? a.pixels).equals(Buffer.from(b.data ?? b.pixels)); } catch { return false; }
};
export async function step(p, r) {
  const files = () => r.pick([1, 1, 2, 3]);
  const act = p.records.length < 3 ? 'create' : r.of([3, 'create'], [3, 'update'], [9, 'get'], [0.7, 'delete'], [0.7, 'token']);
  if (act === 'create' || act === 'update') {
    const target = act === 'update' ? r.pick(p.records) : { id: r.id() }, form = new FormData(), said = [];
    for (const field of r.some(['any', 'any+', '+any', 'one', 'pic', 'safe'], 3)) for (let i = field.includes('any') ? files() : 1; i > 0; i--) { const kind = field === 'pic' ? r.pick(['png', 'png', 'bmp', 'gif', 'text']) : r.pick(Object.keys(kinds)), data = kinds[kind](r), name = r.pick(names); form.append(field, new File([data], name, { type: r.pick(['', 'image/png', 'text/html', 'x/y']) })); said.push(`${field}=${kind} ${data.length} ${name.slice(0, 30)}`); }
    if (act === 'create') form.append('id', target.id);
    else for (const s of ['pb', 'sb']) if (r.chance(0)) target[s].any = [];
    const drop = act === 'update' && target.pb.any?.length ? r.int(target.pb.any.length) : -1, how = r.pick(['any-', 'any', 'one', '']);
    const request = (s) => { const own = new FormData(); for (const [k, v] of form) typeof v === 'string' ? own.append(k, v) : own.append(k, v, v.name); if (drop >= 0 && how) own.append(how, how === 'one' ? '' : target[s.kind].any[drop] ?? 'nope'); return own; };
    p.count++;
    const [pb, sb] = await Promise.all([p.pb, p.sb].map((s) => p.ask(s, { method: act === 'create' ? 'POST' : 'PATCH', path: `/api/collections/store/records${act === 'create' ? '' : `/${target.id}`}`, body: request(s), as: 'ann' })));
    const [a, b] = [p.pb, p.sb].map((s, i) => `${[pb, sb][i].status} ${p.mask(s, [pb, sb][i].text)}`);
    if (a !== b) p.differs(`${act} ${said.join(', ')} ${drop} ${how}`, a, b, {});
    if (pb.status === 200 && sb.status === 200) { [target.pb, target.sb] = [JSON.parse(pb.text), JSON.parse(sb.text)]; if (act === 'create') { p.records.push(target); p.fixed.add(target.id); } } else if (pb.status !== sb.status) { await p.send({ method: 'DELETE', path: `/api/collections/store/records/${target.id}`, as: 'su' }, { check: false }); p.records = p.records.filter((x) => x !== target); }
    return;
  }
  const t = r.pick(p.records);
  if (act === 'delete') { await p.send({ method: 'DELETE', path: `/api/collections/store/records/${t.id}`, as: 'ann' }); p.records = p.records.filter((x) => x !== t); p.gone = t; return; }
  if (act === 'token') { const x = await p.send({ method: 'POST', path: '/api/files/token', as: r.pick(['ann', 'ann', 'su', undefined]) }); if (x.pb.status === 200) p.token = { pb: JSON.parse(x.pb.text).token, sb: JSON.parse(x.sb.text).token }; return; }
  const from = r.chance(0.05) && p.gone ? p.gone : t, field = r.pick(['any', 'any', 'one', 'pic', 'pic', 'safe']), at = r.int(3);
  const name = (k) => encodeURIComponent([from[k][field]].flat()[at] ?? [from[k][field]].flat()[0] ?? 'nope');
  if (name('pb') === '' || name('pb') === 'nope') return;
  const q = new URLSearchParams(); if (r.chance(0.6)) q.set('thumb', r.pick(['10x10', '20x0', '0x15', '30x20t', '30x20b', '25x30f', '200x200', '100x100', '16x16', '33x7f', '8x8', '9x9', 'x', '0x0', '10x10 '])); if (r.chance(0.15)) q.set('download', r.pick(['1', 'true', '0', '']));
  const token = r.chance(field === 'safe' ? 0.7 : 0.1) ? r.pick(['own', 'own', 'bad']) : '', headers = {};
  if (r.chance(0.2) && !q.has('thumb')) headers.range = r.pick(['bytes=0-4', 'bytes=2-', 'bytes=-3', 'bytes=0-0,2-3', 'bytes=9999-', 'x']); if (r.chance(0.1)) headers['if-modified-since'] = 'Mon, 01 Jan 2035 00:00:00 GMT';
  const request = { method: r.pick(['GET', 'GET', 'GET', 'HEAD']), path: (s) => `/api/files/${r_collection}/${from.id}/${name(s.kind)}?${q}${token ? `&token=${token === 'own' ? p.token?.[s.kind] ?? '' : 'x'}` : ''}`, headers, as: r.pick([undefined, 'ann']) }, r_collection = r.pick(['store', 'store', 'STORE', 'fuzzfiles000001', 'docs']);
  const x = await p.send(request, { check: false });
  const head = (s, y) => p.mask(s, `${y.status} ${['content-type', 'content-disposition', 'content-security-policy', 'content-range', 'accept-ranges', 'cache-control', 'x-content-type-options', 'vary', 'content-encoding'].map((h) => `${h}=${y.headers.get(h)}`).join(' ')}`);
  // a thumb's length is its compressor's
  const [a, b] = [`${head(p.pb, x.pb)} ${x.pb.status >= 400 ? x.pb.text : ''}`, `${head(p.sb, x.sb)} ${x.sb.status >= 400 ? x.sb.text : ''}`];
  const note = `${request.method} ${field} ${[from.pb[field]].flat()[at] ?? [from.pb[field]].flat()[0]} ${q} ${token} ${JSON.stringify(headers)} of ${r_collection}`;
  if (a !== b) p.differs(note, a, b, request); else if (x.pb.status < 300 && !headers.range && !same(x)) p.differs(`${note}: other bytes`, `200 ${x.pb.buffer.length} ${x.pb.buffer.toString('hex').slice(0, 300)}`, `200 ${x.sb.buffer.length} ${x.sb.buffer.toString('hex').slice(0, 300)}`, request, `other bytes, thumb ${q.get('thumb')}`);
}
