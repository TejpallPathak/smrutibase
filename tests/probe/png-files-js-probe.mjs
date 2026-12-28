// PNG files that $filesystem.createThumb reads: every colour type and depth, interlaced or not, with transparency, short
// palettes and every row filter, compared pixel by pixel; then files with a mistake: each byte changed, with the wrong and
// with a right checksum, cut off at every length, chunks in another order, missing, twice or split, and compressed data
// that is wrong, too short or too long. One line per case; run it with pb and sb and diff the two outputs:
//   node tests/probe/png-files-js-probe.mjs pb > pb.txt; node tests/probe/png-files-js-probe.mjs sb > sb.txt
import { createHash } from 'node:crypto';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { constants, crc32, deflateSync } from 'node:zlib';
import { decodePng } from '../lib/png.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb';
const hooks = mkdtempSync(join(tmpdir(), 'png-files-js-'));
writeFileSync(join(hooks, 'png.pb.js'), String.raw`
routerAdd("POST", "/png", (e) => {
  const fs = $app.newFilesystem(), out = [], bytes = (r) => { try { return toBytes(r) } finally { r.close() } }
  try {
    e.findUploadedFiles("f").forEach((f, i) => {
      const from = "b/" + e.request.url.query().get("part") + "/" + i, to = from + "t"
      fs.uploadFile(f, from)
      try { fs.createThumb(from, to, f.originalName.split("_")[0]); out.push(bytes(fs.getReader(to))) } catch (err) { out.push(String(err).replace(/\[key[^\]]*\]/, "[key]")) }
    })
  } finally { fs.close() }
  return e.json(200, out)
}, $apis.bodyLimit(50000000))`);

let seed = 5;
const next = (n) => (seed = (seed * 48271) % 2147483647) % n;
const chunk = (type, data = Buffer.alloc(0), { length = data.length, crc } = {}) => {
  const body = Buffer.concat([Buffer.from(type, 'latin1'), data]), b = Buffer.alloc(8 + body.length);
  b.writeUInt32BE(length >>> 0, 0); body.copy(b, 4); b.writeUInt32BE(crc ?? crc32(body), 4 + body.length);
  return b;
};
const magic = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
const ihdr = (w, h, depth, type, { interlace = 0, compression = 0, filter = 0 } = {}) => { const b = Buffer.alloc(13); b.writeUInt32BE(w >>> 0, 0); b.writeUInt32BE(h >>> 0, 4); b.set([depth, type, compression, filter, interlace], 8); return b; };
const samples = { 0: 1, 2: 3, 3: 1, 4: 2, 6: 4 };
const passes = [[8, 8, 0, 0], [8, 8, 4, 0], [4, 8, 0, 4], [4, 4, 2, 0], [2, 4, 0, 2], [2, 2, 1, 0], [1, 2, 0, 1]];
/** The rows before the compression: random bytes behind a random filter, or few values so that transparent ones are met. */
const rows = (w, h, depth, type, interlace, few) => Buffer.concat((interlace ? passes : [[1, 1, 0, 0]]).flatMap(([fx, fy, x, y]) => {
  const pw = Math.ceil((w - x) / fx), ph = Math.ceil((h - y) / fy);
  return pw <= 0 || ph <= 0 ? [] : Array.from({ length: ph }, () => Buffer.from([few ? 0 : next(5), ...Array.from({ length: Math.ceil((pw * depth * samples[type]) / 8) }, () => (few ? next(2) * 17 : next(256)))]));
}));
const palette = (n) => Buffer.from(Array.from({ length: 3 * n }, () => next(256)));
const files = []; // [name, bytes, thumb size]
const add = (name, bytes, size = '4x3') => files.push([name, bytes, size]);
const picture = (w, h, depth, type, { interlace = 0, few = false, colors = 1 << depth, trns, data, options } = {}) => Buffer.concat([
  magic, chunk('IHDR', ihdr(w, h, depth, type, { interlace })), ...(type === 3 ? [chunk('PLTE', palette(colors))] : []), ...(trns ? [chunk('tRNS', trns)] : []),
  chunk('IDAT', deflateSync(data ?? rows(w, h, depth, type, interlace, few), options)), chunk('IEND')]);

const kinds = [[1, 0], [2, 0], [4, 0], [8, 0], [16, 0], [8, 2], [16, 2], [1, 3], [2, 3], [4, 3], [8, 3], [8, 4], [16, 4], [8, 6], [16, 6]];
for (const [depth, type] of kinds)
  for (const interlace of [0, 1])
    for (const [w, h] of [[1, 1], [3, 2], [8, 8], [9, 7], [33, 5]]) {
      const name = `type ${type}, ${depth} bits, ${w}x${h}${interlace ? ', interlaced' : ''}`, size = `${w}x${h}`;
      add(name, picture(w, h, depth, type, { interlace }), size);
      if (type < 3) for (const v of [0, 17, 1]) add(`${name}, ${v} transparent`, picture(w, h, depth, type, { interlace, few: true, trns: Buffer.from(Array(2 * samples[type]).fill(v)) }), size);
      if (type === 3) { add(`${name}, 2 transparent`, picture(w, h, depth, type, { interlace, trns: Buffer.from([0, 100]) }), size); add(`${name}, 2 colors of more`, picture(w, h, depth, type, { interlace, colors: 2, trns: Buffer.from([50]) }), size); add(`${name}, more transparent than colors`, picture(w, h, depth, type, { interlace, colors: 1, trns: Buffer.from([9, 99, 199]) }), size); }
    }
add('large', picture(300, 200, 8, 2), '300x200'); add('large and flat', picture(300, 200, 8, 6, { few: true }), '300x200');

// one small file of each way to compress, then every byte of it wrong
const raw = rows(6, 4, 8, 2, 0, false), flat = rows(6, 4, 8, 2, 0, true);
const small = { dynamic: [rows(40, 9, 8, 2, 0, true), {}, 40, 9], fixed: [flat, { strategy: constants.Z_FIXED }, 6, 4], stored: [raw, { level: 0 }, 6, 4] };
for (const [how, [data, options, w, h]] of Object.entries(small)) {
  const whole = picture(w, h, 8, 2, { data, options }), at = whole.indexOf('IDAT') + 4, z = deflateSync(data, options);
  add(`${how}`, whole);
  for (let i = 8; i < whole.length; i++) { const b = Buffer.from(whole); b[i] ^= 1 << next(8); add(`${how}, byte ${i} changed`, b); }
  for (let i = 0; i < whole.length; i++) add(`${how}, cut at ${i}`, whole.subarray(0, i));
  for (let i = 0; i < z.length; i++) for (const bit of [next(4), 4 + next(4)]) { const b = Buffer.from(z); b[i] ^= 1 << bit; add(`${how}, bit ${bit} of data byte ${i} changed`, Buffer.concat([whole.subarray(0, at - 8), chunk('IDAT', b), chunk('IEND')])); }
  for (let i = 0; i < z.length; i++) add(`${how}, data cut at ${i}`, Buffer.concat([whole.subarray(0, at - 8), chunk('IDAT', z.subarray(0, i)), chunk('IEND')]));
  for (const size of [1, 2, 7]) add(`${how}, in parts of ${size}`, Buffer.concat([whole.subarray(0, at - 8), ...Array.from({ length: Math.ceil(z.length / size) }, (_, i) => chunk('IDAT', z.subarray(i * size, (i + 1) * size))), chunk('IEND')]));
  for (const more of [1, 100, 5000]) { add(`${how}, ${more} bytes behind the data`, Buffer.concat([whole.subarray(0, at - 8), chunk('IDAT', Buffer.concat([z, Buffer.alloc(more)])), chunk('IEND')])); add(`${how}, ${more} bytes in the next chunk`, Buffer.concat([whole.subarray(0, at - 8), chunk('IDAT', z), chunk('IDAT', Buffer.alloc(more)), chunk('IEND')])); }
}

const head = chunk('IHDR', ihdr(6, 4, 8, 2)), data = chunk('IDAT', deflateSync(raw)), end = chunk('IEND'), colors = chunk('PLTE', palette(4)), text = chunk('tEXt', Buffer.from('a\0b')), clear = chunk('tRNS', Buffer.alloc(6)), indexed = chunk('IHDR', ihdr(6, 4, 8, 3)), few = chunk('IDAT', deflateSync(Buffer.alloc(28, 0)));
const parts = {
  'no header': [data, end], 'text before the header': [text, head, data, end], 'the header twice': [head, head, data, end], 'the end twice': [head, data, end, end], 'bytes behind the end': [head, data, end, Buffer.from('more')], 'no data': [head, end], 'no end': [head, data], 'only a header': [head], 'the end first': [end, head, data],
  'colors in a colour picture': [head, colors, data, end], 'colors twice': [head, colors, colors, data, end], 'colors behind the data': [head, data, colors, end], 'text behind the data': [head, data, text, end], 'data behind text': [head, data, text, data, end], 'transparency behind the data': [head, data, clear, end], 'transparency before the colors': [indexed, clear, colors, few, end], 'transparency twice': [head, clear, clear, data, end],
  'an indexed picture': [indexed, colors, few, end], 'no colors': [indexed, few, end], 'colors behind text': [indexed, text, colors, text, few, end], 'too much transparency': [indexed, colors, chunk('tRNS', Buffer.alloc(257)), few, end], 'no transparency': [indexed, colors, chunk('tRNS'), few, end], 'transparency of another length': [head, chunk('tRNS', Buffer.alloc(2)), data, end], 'text before the colors, 9,000 letters': [indexed, chunk('tEXt', Buffer.alloc(9000, 65)), colors, few, end],
  'colors of another length': [indexed, chunk('PLTE', palette(4).subarray(1)), few, end], 'zero colors': [indexed, chunk('PLTE'), few, end], '257 colors': [indexed, chunk('PLTE', palette(257)), few, end], '3 colors for 1 bit': [chunk('IHDR', ihdr(6, 4, 1, 3)), chunk('PLTE', palette(3)), few, end], 'colors in a grey picture': [chunk('IHDR', ihdr(6, 4, 8, 0)), colors, few, end], 'transparency with alpha': [chunk('IHDR', ihdr(6, 4, 8, 6)), clear, data, end], 'transparency in grey with alpha': [chunk('IHDR', ihdr(6, 4, 8, 4)), clear, data, end],
  'an end with data': [head, data, chunk('IEND', Buffer.from('x'))], 'an unknown chunk': [head, chunk('abCd', Buffer.from('x')), data, end], 'an unknown necessary chunk': [head, chunk('ABCD', Buffer.from('x')), data, end], 'a chunk with odd letters': [head, chunk('\x01\xff..', Buffer.from('x')), data, end], 'a huge chunk': [head, chunk('tEXt', Buffer.from('x'), { length: 0xffffffff }), data, end], 'a large chunk': [head, chunk('tEXt', Buffer.from('x'), { length: 0x7fffffff }), data, end], 'huge data': [head, chunk('IDAT', deflateSync(raw), { length: 0xffffffff }), end], 'an empty data chunk': [head, chunk('IDAT'), data, end], 'only empty data': [head, chunk('IDAT'), end], 'a data chunk with a wrong checksum behind': [head, data, chunk('IDAT', Buffer.from('x'), { crc: 5 }), end], 'text with a wrong checksum': [head, chunk('tEXt', Buffer.from('x'), { crc: 5 }), data, end],
  'a short header': [chunk('IHDR', ihdr(6, 4, 8, 2).subarray(0, 12)), data, end], 'a long header': [chunk('IHDR', Buffer.concat([ihdr(6, 4, 8, 2), Buffer.alloc(1)])), data, end], 'one row less': [chunk('IHDR', ihdr(6, 5, 8, 2)), data, end], 'one row more': [chunk('IHDR', ihdr(6, 3, 8, 2)), data, end], 'one byte more': [head, chunk('IDAT', deflateSync(Buffer.concat([raw, Buffer.alloc(1)]))), end], 'one byte less': [head, chunk('IDAT', deflateSync(raw.subarray(1))), end], 'a filter that is not there': [head, chunk('IDAT', deflateSync(Buffer.alloc(76, 9))), end], 'a wrong filter in the third row': [head, chunk('IDAT', deflateSync(Buffer.from(Array.from({ length: 76 }, (_, i) => (i === 38 ? 7 : 0))))), end], 'a wrong filter, then too short': [head, chunk('IDAT', deflateSync(Buffer.from(Array.from({ length: 50 }, (_, i) => (i === 19 ? 7 : 0))))), end],
  'a dictionary': [head, chunk('IDAT', deflateSync(raw, { dictionary: Buffer.from('abc') })), end], 'another method': [head, chunk('IDAT', Buffer.from([0x79, 0x9c, 0, 0])), end], 'a large window': [head, chunk('IDAT', Buffer.from([0x88, 0x1c, 0, 0])), end], 'no data in the data': [head, chunk('IDAT', deflateSync(Buffer.alloc(0))), end],
};
for (const [name, list] of Object.entries(parts)) add(name, Buffer.concat([magic, ...list]));
for (const [name, w, h, depth, type, more] of [['no width', 0, 4, 8, 2], ['no height', 6, 0, 8, 2], ['a negative width', -6, 4, 8, 2], ['a huge size', 0x7fffffff, 0x7fffffff, 8, 2], ['a large size', 60000, 60000, 8, 2], ['3 bits', 6, 4, 3, 2], ['4 bits a colour', 6, 4, 4, 2], ['16 bits, indexed', 6, 4, 16, 3], ['type 5', 6, 4, 8, 5], ['another compression', 6, 4, 8, 2, { compression: 1 }], ['another filter', 6, 4, 8, 2, { filter: 1 }], ['another interlace', 6, 4, 8, 2, { interlace: 2 }]])
  add(`a header with ${name}`, Buffer.concat([magic, chunk('IHDR', ihdr(w, h, depth, type, more)), data, end]));

const server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooks] });
try {
  const lines = [];
  await Promise.all(Array.from({ length: Math.ceil(files.length / 100) }, async (_, k) => { // side by side: each part has its own folder
    const i = k * 100, part = files.slice(i, i + 100), form = new FormData();
    for (const [, bytes, size] of part) form.append('f', new File([bytes], `${size}_x.png`));
    const res = await fetch(`${server.url}/png?part=${i}`, { method: 'POST', body: form }), answers = await res.json();
    if (res.status !== 200) throw new Error(JSON.stringify(answers));
    for (const [n, answer] of answers.entries()) {
      let said = answer;
      if (!answer.startsWith('GoError')) { const p = decodePng(Buffer.from(answer, 'base64')); said = `${p.w}x${p.h}, pixels ${createHash('sha256').update(p.pixels).digest('hex').slice(0, 16)}`; }
      lines[i + n] = `${part[n][0]} -> ${said}`;
    }
  }));
  console.log(lines.join('\n'));
} finally {
  await server.stop();
  rmSync(hooks, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
