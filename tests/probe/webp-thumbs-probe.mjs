// Probe: thumbnails of WebP files (TASKS B15). Uploads every .webp file of a folder (tests/lib/webp by default: Go's own
// test images), asks for thumbs of several sizes and prints each one's headers, size and a hash of its decoded pixels.
// Then damaged and unusual files (cut short, an animation, a wrong size in the header, a huge canvas), with the warning
// each one leaves in the log, and 240 files with bytes changed at random. Run it with `pb` and `sb` and diff: all lines must match.
//
//   node tests/probe/webp-thumbs-probe.mjs pb [folder] > pb.txt
//   node tests/probe/webp-thumbs-probe.mjs sb [folder] > sb.txt
//
// The time of the first requests goes to stderr.
import { createHash } from 'node:crypto';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { decodePng } from '../lib/png.mjs';
import { logsStored } from '../lib/logs.mjs';
import { root, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const folder = process.argv[3] ?? join(root, 'tests', 'lib', 'webp');
const sizes = ['100x100', '40x0', '0x33', '60x60f', '30x50t', '700x20b', '2000x0'];
const hash = (b) => createHash('sha1').update(b).digest('hex').slice(0, 16);
const chunk = (id, data) => {
  const head = Buffer.alloc(8);
  head.write(id, 'ascii');
  head.writeUInt32LE(data.length, 4);
  return Buffer.concat([head, data, Buffer.alloc(data.length & 1)]);
};
const riff = (...chunks) => {
  const body = Buffer.concat([Buffer.from('WEBP'), ...chunks]);
  const head = Buffer.alloc(8);
  head.write('RIFF', 'ascii');
  head.writeUInt32LE(body.length, 4);
  return Buffer.concat([head, body]);
};
const vp8x = (flags, w, h) => {
  const b = Buffer.alloc(10);
  b[0] = flags;
  b.writeUIntLE(w - 1, 4, 3);
  b.writeUIntLE(h - 1, 7, 3);
  return chunk('VP8X', b);
};

const srv = await startServer(kind);
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.collections.create({ name: 'webps', type: 'base', viewRule: '', fields: [{ name: 'img', type: 'file', maxSelect: 1, maxSize: 20 << 20, thumbs: sizes }] });
  const upload = async (name, bytes) => {
    const fd = new FormData();
    fd.append('img', new Blob([bytes]), name);
    return su.collection('webps').create(fd);
  };
  const files = readdirSync(folder).filter((f) => f.endsWith('.webp')).sort();
  let ms = 0;
  for (const file of files) {
    const rec = await upload(file, readFileSync(join(folder, file)));
    for (const thumb of sizes) {
      const t0 = performance.now();
      const res = await fetch(su.files.getURL(rec, rec.img, { thumb }));
      const buf = Buffer.from(await res.arrayBuffer());
      ms += performance.now() - t0;
      const type = res.headers.get('content-type');
      const d = type === 'image/png' ? decodePng(buf) : null;
      console.log(`${file} ${thumb}: ${res.status} ${type} ${d ? `${d.w}x${d.h} type=${d.type} pixels=${hash(d.pixels)}` : `${buf.length} bytes ${hash(buf)}`}`);
    }
  }
  console.error(`${kind}: first requests of ${files.length} files: ${ms.toFixed(0)} ms`);

  const lossy = readFileSync(join(root, 'tests', 'lib', 'webp', 'blue-purple-pink.lossy.webp'));
  const lossless = readFileSync(join(root, 'tests', 'lib', 'webp', 'gopher-doc.4bpp.lossless.webp'));
  const alpha = readFileSync(join(root, 'tests', 'lib', 'webp', 'yellow_rose.lossy-with-alpha.webp'));
  const edit = (b, at, ...bytes) => { const c = Buffer.from(b); c.set(bytes, at); return c; };
  const frame = lossy.subarray(12), image = lossless.subarray(12);
  const [w, h] = [frame.readUInt16LE(14) & 0x3fff, frame.readUInt16LE(16) & 0x3fff];
  const odd = {
    'lossy cut at 12': lossy.subarray(0, 12), 'lossy cut at 16': lossy.subarray(0, 16), 'lossy cut at 25': lossy.subarray(0, 25), 'lossy cut at 40': lossy.subarray(0, 40),
    'lossy cut in half': lossy.subarray(0, lossy.length >> 1), 'lossy without its last byte': lossy.subarray(0, -1),
    'lossless cut at 22': lossless.subarray(0, 22), 'lossless cut in half': lossless.subarray(0, lossless.length >> 1), 'lossless without its last 9 bytes': lossless.subarray(0, -9),
    'alpha cut at 40': alpha.subarray(0, 40), 'alpha cut in half': alpha.subarray(0, alpha.length >> 1),
    'a wrong sync code': edit(lossy, 23, 0), 'not a key frame': edit(lossy, 20, lossy[20] | 1), 'a wrong VP8L magic byte': edit(lossless, 20, 0x2e), 'a wrong VP8L version': edit(lossless, 24, lossless[24] | 0x20),
    'VP8X, then the frame': riff(vp8x(0, w, h), frame), 'VP8X with another size': riff(vp8x(0, w + 1, h), frame), 'VP8X with alpha, no ALPH': riff(vp8x(16, w, h), frame),
    'VP8X, unknown chunks, then the frame': riff(vp8x(0, w, h), chunk('ICCP', Buffer.alloc(7)), chunk('ABCD', Buffer.alloc(2)), frame),
    'VP8X twice': riff(vp8x(0, w, h), vp8x(0, w, h), frame), 'VP8X, then lossless with another size': riff(vp8x(0, 5, 5), image), 'VP8X alone': riff(vp8x(0, w, h)),
    'raw alpha, no filter': riff(vp8x(16, w, h), chunk('ALPH', Buffer.concat([Buffer.from([0]), Buffer.from(Array.from({ length: w * h }, (_, i) => i & 255))])), frame),
    'raw alpha, horizontal filter': riff(vp8x(16, w, h), chunk('ALPH', Buffer.concat([Buffer.from([4]), Buffer.from(Array.from({ length: w * h }, (_, i) => (i * 7) & 3))])), frame),
    'raw alpha, vertical filter': riff(vp8x(16, w, h), chunk('ALPH', Buffer.concat([Buffer.from([8]), Buffer.from(Array.from({ length: w * h }, (_, i) => (i * 5) & 3))])), frame),
    'raw alpha, gradient filter': riff(vp8x(16, w, h), chunk('ALPH', Buffer.concat([Buffer.from([12]), Buffer.from(Array.from({ length: w * h }, (_, i) => (i * 3) & 3))])), frame),
    'raw alpha, too short': riff(vp8x(16, w, h), chunk('ALPH', Buffer.alloc(9)), frame), 'alpha of an unknown kind': riff(vp8x(16, w, h), chunk('ALPH', Buffer.from([2, 0])), frame),
    'an animation': riff(vp8x(2, w, h), chunk('ANIM', Buffer.alloc(6)), chunk('ANMF', Buffer.concat([Buffer.alloc(16), frame]))),
    'a huge canvas': riff(vp8x(0, 16000, 16000), frame), 'a canvas past 2^31': riff(vp8x(0, 1 << 24, 1 << 24), frame),
    'a RIFF size that is too small': edit(lossy, 4, 20, 0, 0, 0), 'a chunk size that is too large': edit(lossy, 16, 255, 255, 255, 0),
  };
  const mask = (s) => s.replace(/"[a-z0-9]{15}"/g, '"<id>"').replace(/pbc_\d+/g, '<colid>').replace(/<colid>\/[a-z0-9]{15}/g, '<colid>/<id>').replace(/_[a-z0-9]{10}\./g, '_<rand>.')
    .replace(/"[a-z0-9]{40}"/g, '"<etag>"');
  for (const [name, bytes] of Object.entries(odd)) {
    const rec = await upload('odd.webp', bytes);
    const res = await fetch(su.files.getURL(rec, rec.img, { thumb: '40x0' }));
    const buf = Buffer.from(await res.arrayBuffer());
    const type = res.headers.get('content-type');
    const d = type === 'image/png' ? decodePng(buf) : null;
    console.log(`${name}: ${res.status} ${type} ${d ? `${d.w}x${d.h} pixels=${hash(d.pixels)}` : buf.equals(bytes) ? 'the original' : `${buf.length} bytes`}`);
  }
  // bytes changed at random (always the same ones): the decoders must read the same picture, or refuse it, bit for bit
  let seed = 20261222;
  const rand = (n) => ((seed = (Math.imul(seed, 1103515245) + 12345) & 0x7fffffff) >>> 8) % n;
  for (const file of ['blue-purple-pink.lossy.webp', 'video-001.lossy.webp', 'yellow_rose.lossy-with-alpha.webp', 'gopher-doc.2bpp.lossless.webp', 'gopher-doc.8bpp.lossless.webp', 'gopher-doc.with-alpha.lossless.webp']) {
    const good = readFileSync(join(root, 'tests', 'lib', 'webp', file));
    for (let n = 1; n <= 40; n++) {
      const bytes = Buffer.from(good);
      for (let i = 0; i <= n % 4; i++) bytes[26 + rand(n % 2 ? 60 : bytes.length - 26)] = rand(256);
      const rec = await upload('odd.webp', bytes);
      const res = await fetch(su.files.getURL(rec, rec.img, { thumb: '100x100' }));
      const buf = Buffer.from(await res.arrayBuffer());
      const d = res.headers.get('content-type') === 'image/png' ? decodePng(buf) : null;
      console.log(`${file} damaged ${n}: ${res.status} ${d ? `${d.w}x${d.h} pixels=${hash(d.pixels)}` : buf.equals(bytes) ? 'the original' : buf.toString('utf8').slice(0, 200)}`);
    }
  }
  await logsStored(srv.url, su.authStore.token);
  const logs = await su.logs.getList(1, 500, { filter: 'level > 0', sort: '@rowid' });
  console.log(`warnings: ${logs.items.length}`);
  for (const l of logs.items) console.log(mask(`  ${l.level} ${l.message} ${JSON.stringify(Object.fromEntries(Object.entries(l.data ?? {}).sort()))}`));
} finally {
  await srv.stop();
}
