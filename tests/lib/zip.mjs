// Zip files as the backup tests need them: reading one through its central directory, and making one, damaged or not.
import { crc32, deflateRawSync, inflateRawSync } from 'node:zlib';

/** Each entry's name, method (8 = deflated), sizes, Unix mode and where its data starts, in the zip's order. */
export function zipEntries(buf) {
  let eocd = buf.length - 22;
  while (eocd >= 0 && buf.readUInt32LE(eocd) !== 0x06054b50) eocd--;
  if (eocd < 0) throw new Error('not a zip file');
  const count = buf.readUInt16LE(eocd + 10);
  let off = buf.readUInt32LE(eocd + 16);
  const out = [];
  for (let i = 0; i < count; i++) {
    const nlen = buf.readUInt16LE(off + 28), elen = buf.readUInt16LE(off + 30), clen = buf.readUInt16LE(off + 32);
    out.push({
      name: buf.toString('utf8', off + 46, off + 46 + nlen), method: buf.readUInt16LE(off + 10),
      csize: buf.readUInt32LE(off + 20), usize: buf.readUInt32LE(off + 24),
      mode: buf.readUInt32LE(off + 38) >>> 16, local: buf.readUInt32LE(off + 42),
    });
    off += 46 + nlen + elen + clen;
  }
  return out;
}

/** An entry's content. */
export function zipRead(buf, e) {
  const start = e.local + 30 + buf.readUInt16LE(e.local + 26) + buf.readUInt16LE(e.local + 28);
  const data = buf.subarray(start, start + e.csize);
  return e.method === 0 ? data : inflateRawSync(data);
}

/** The whole zip as [name, content] pairs, which zipOf takes again. */
export const zipFiles = (buf) => zipEntries(buf).map((e) => [e.name, zipRead(buf, e)]);

/** A zip of [name, content] pairs. `badChecksumOf` names an entry that gets a wrong checksum. */
export function zipOf(files, { badChecksumOf } = {}) {
  const parts = [], central = [];
  let offset = 0;
  for (const [name, content] of files) {
    const n = Buffer.from(name), raw = Buffer.from(content), data = deflateRawSync(raw);
    const crc = name === badChecksumOf ? crc32(raw) ^ 1 : crc32(raw);
    const head = Buffer.alloc(30);
    head.writeUInt32LE(0x04034b50, 0);
    head.writeUInt16LE(20, 4);
    head.writeUInt16LE(0x800, 6); // the name is UTF-8
    head.writeUInt16LE(8, 8);
    head.writeUInt32LE(crc >>> 0, 14);
    head.writeUInt32LE(data.length, 18);
    head.writeUInt32LE(raw.length, 22);
    head.writeUInt16LE(n.length, 26);
    const entry = Buffer.alloc(46);
    entry.writeUInt32LE(0x02014b50, 0);
    entry.writeUInt16LE(20, 4);
    head.copy(entry, 6, 4, 30);
    entry.writeUInt32LE(offset, 42);
    parts.push(head, n, data);
    central.push(entry, n);
    offset += head.length + n.length + data.length;
  }
  const directory = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(files.length, 8);
  end.writeUInt16LE(files.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...parts, directory, end]);
}
