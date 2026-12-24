// Probe: PNG thumbnails. Uploads a few PNGs (gradient, noisy photo-like, transparent, flat), fetches thumbs at several
// sizes and prints, per thumb, its size, byte count and a hash of the decoded pixels. Run it with `pb` and `sb` and
// diff: the pixel hashes must match (the resize is a port of PocketBase's), the byte counts show how well each
// server's PNG encoder compresses. The last line is the time of the 24 first requests (each makes a thumb); it is noisy,
// so compare two builds by running them alternately several times (SMRUTIBASE_EXE picks the build).
// Usage: node tests/probe/png-thumbs-probe.mjs [pb|sb]
import { createHash } from 'node:crypto';
import { crc32, deflateSync } from 'node:zlib';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { decodePng } from '../lib/png.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

/** A PNG of width x height with `channels` (3 = RGB, 4 = RGBA); px(x, y) returns the channel values. */
function png(width, height, channels, px) {
  const rows = [];
  for (let y = 0; y < height; y++) {
    const row = Buffer.alloc(1 + width * channels);
    for (let x = 0; x < width; x++) row.set(px(x, y), 1 + x * channels);
    rows.push(row);
  }
  const chunk = (type, data) => {
    const len = Buffer.alloc(4); len.writeUInt32BE(data.length);
    const td = Buffer.concat([Buffer.from(type, 'ascii'), data]);
    const crc = Buffer.alloc(4); crc.writeUInt32BE(crc32(td) >>> 0);
    return Buffer.concat([len, td, crc]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0); ihdr.writeUInt32BE(height, 4); ihdr.set([8, channels === 4 ? 6 : 2, 0, 0, 0], 8);
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', ihdr), chunk('IDAT', deflateSync(Buffer.concat(rows))), chunk('IEND', Buffer.alloc(0))]);
}

let seed = 12345;
const rand = () => ((seed = (seed * 1103515245 + 12345) & 0x7fffffff) / 0x7fffffff);
const images = {
  gradient: png(64, 48, 3, (x, y) => [(x * 4) & 255, (y * 5) & 255, 128]),
  photo: png(400, 300, 3, (x, y) => [
    Math.min(255, Math.round(128 + 100 * Math.sin(x / 23) * Math.cos(y / 17) + rand() * 30)),
    Math.min(255, Math.round(90 + 80 * Math.cos((x + y) / 40) + rand() * 30)),
    Math.min(255, Math.round(60 + (x * y) / 800 + rand() * 30))]),
  transparent: png(120, 90, 4, (x, y) => [200, (x * 2) & 255, (y * 3) & 255, Math.min(255, Math.hypot(x - 60, y - 45) * 4) | 0]),
  flat: png(300, 200, 3, () => [30, 120, 200]),
};
const sizes = ['100x100', '50x0', '0x50', '200x200f', '30x30t', '320x240b'];

const srv = await startServer(kind);
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.collections.create({ name: 'pngs', type: 'base', viewRule: '', fields: [{ name: 'img', type: 'file', maxSelect: 1, maxSize: 10 << 20, thumbs: sizes }] });
  let total = 0, ms = 0;
  for (const [name, bytes] of Object.entries(images)) {
    const fd = new FormData();
    fd.append('img', new Blob([bytes]), `${name}.png`);
    const rec = await su.collection('pngs').create(fd);
    for (const thumb of sizes) {
      const t0 = performance.now();
      const res = await fetch(su.files.getURL(rec, rec.img, { thumb })); // the first request makes the thumb
      const buf = Buffer.from(await res.arrayBuffer());
      ms += performance.now() - t0;
      const d = decodePng(buf);
      total += buf.length;
      console.log(`${name} ${thumb}: ${res.status} ${d.w}x${d.h} type=${d.type} bytes=${buf.length} pixels=${createHash('sha1').update(d.pixels).digest('hex').slice(0, 12)}`);
    }
  }
  console.log(`total bytes: ${total}`);
  console.log(`first requests (thumb made): ${ms.toFixed(1)} ms`);
} finally {
  await srv.stop();
}
