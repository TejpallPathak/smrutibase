// Reads the PNG thumbnails the servers make, so their pixels can be compared: the two PNG encoders compress differently.
import { inflateSync } from 'node:zlib';

/** Decodes an 8-bit RGB/RGBA, non-interlaced PNG to { w, h, type, pixels } (type: the PNG colour type; pixels: RGBA). */
export function decodePng(buf) {
  let p = 8, w = 0, h = 0, type = 0;
  const idat = [];
  while (p < buf.length) {
    const len = buf.readUInt32BE(p), name = buf.toString('ascii', p + 4, p + 8), data = buf.subarray(p + 8, p + 8 + len);
    if (name === 'IHDR') { w = data.readUInt32BE(0); h = data.readUInt32BE(4); type = data[9]; if (data[8] !== 8 || data[12] !== 0) throw new Error('unsupported PNG'); }
    if (name === 'IDAT') idat.push(data);
    p += 12 + len;
  }
  const ch = type === 6 ? 4 : type === 2 ? 3 : 0;
  if (!ch) throw new Error(`unsupported colour type ${type}`);
  const raw = inflateSync(Buffer.concat(idat)), n = w * ch, out = Buffer.alloc(n * h);
  for (let y = 0; y < h; y++) {
    const f = raw[y * (n + 1)], src = raw.subarray(y * (n + 1) + 1, (y + 1) * (n + 1)), row = out.subarray(y * n, (y + 1) * n);
    const prev = y > 0 ? out.subarray((y - 1) * n, y * n) : Buffer.alloc(n);
    for (let i = 0; i < n; i++) {
      const a = i >= ch ? row[i - ch] : 0, b = prev[i], c = i >= ch ? prev[i - ch] : 0;
      const pa = Math.abs(b - c), pb = Math.abs(a - c), pc = Math.abs(a + b - 2 * c);
      const pred = [0, a, b, (a + b) >> 1, pa <= pb && pa <= pc ? a : pb <= pc ? b : c][f];
      row[i] = (src[i] + pred) & 255;
    }
  }
  // RGB and RGBA of an opaque image are the same picture: compare as RGBA.
  const rgba = ch === 4 ? out : Buffer.from(Array.from({ length: w * h }, (_, i) => [out[i * 3], out[i * 3 + 1], out[i * 3 + 2], 255]).flat());
  return { w, h, type, pixels: rgba };
}
