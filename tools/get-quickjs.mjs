// Downloads the QuickJS-ng amalgamation pinned in tools/quickjs/VERSION (version, release asset, SHA-256) from the
// project's GitHub release, verifies the SHA-256 that GitHub publishes for the asset, and extracts quickjs-amalgam.c,
// quickjs.h and quickjs-libc.h to tools/bin/quickjs/src/. tools/build-quickjs.mjs compiles them.
// No dependencies. Usage: node tools/get-quickjs.mjs [--force]
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateRawSync } from 'node:zlib';

const here = dirname(fileURLToPath(import.meta.url));
const [version, asset, expected] = readFileSync(join(here, 'quickjs', 'VERSION'), 'utf8').trim().split(/\s+/);
const outDir = join(here, 'bin', 'quickjs', 'src');
const stamp = join(outDir, 'quickjs.version');
if (!process.argv.includes('--force') && existsSync(join(outDir, 'quickjs-amalgam.c')) && existsSync(stamp)
  && readFileSync(stamp, 'utf8').trim() === `${version} ${expected}`) {
  console.log(`QuickJS-ng ${version} already in ${outDir}`);
  process.exit(0);
}

const url = `https://github.com/quickjs-ng/quickjs/releases/download/${version}/${asset}`;
const res = await fetch(url, { redirect: 'follow' });
if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`);
const zip = Buffer.from(await res.arrayBuffer());
const actual = createHash('sha256').update(zip).digest('hex');
if (actual !== expected) throw new Error(`SHA-256 mismatch for ${url}: expected ${expected}, got ${actual}`);

// Minimal zip reader: walk the central directory and inflate the files we need.
const eocd = zip.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
let p = zip.readUInt32LE(eocd + 16);
const count = zip.readUInt16LE(eocd + 10);
const want = new Set(['quickjs-amalgam.c', 'quickjs.h', 'quickjs-libc.h']);
mkdirSync(outDir, { recursive: true });
for (let i = 0; i < count; i++) {
  const method = zip.readUInt16LE(p + 10);
  const size = zip.readUInt32LE(p + 20);
  const nameLen = zip.readUInt16LE(p + 28);
  const extraLen = zip.readUInt16LE(p + 30);
  const commentLen = zip.readUInt16LE(p + 32);
  const local = zip.readUInt32LE(p + 42);
  const name = zip.toString('utf8', p + 46, p + 46 + nameLen).split('/').pop();
  if (want.delete(name)) {
    const start = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28);
    const raw = zip.subarray(start, start + size);
    writeFileSync(join(outDir, name), method === 0 ? raw : inflateRawSync(raw));
  }
  p += 46 + nameLen + extraLen + commentLen;
}
if (want.size) throw new Error(`${[...want].join(', ')} not found in ${url}`);
writeFileSync(stamp, `${version} ${expected}\n`);
console.log(`QuickJS-ng ${version} (sha256 ${actual.slice(0, 12)}…) -> ${outDir}`);
