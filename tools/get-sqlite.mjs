// Downloads the SQLite amalgamation pinned in tools/sqlite/VERSION from sqlite.org, verifies its SHA3-256
// (the hash sqlite.org publishes on its download page), and extracts sqlite3.c and sqlite3.h to
// tools/bin/sqlite/. Used to link SQLite into the binary (tools/sqlite/build-static.sh, tools/build-sqlite.mjs).
// --windows takes the Windows pin instead (tools/sqlite/VERSION.windows, into tools/bin/sqlite/windows/): Windows
// stays on SQLite 3.53.x, whose mutexes are faster there (decision D1, RESULTS section 7.2). sqlite.org lists
// only the current release's zip hashes; for an older release, the pinned zip hash was taken from a download whose
// sqlite3.c matched the "SHA3-256 for sqlite3.c" in that release's notes (sqlite.org/releaselog/3_53_4.html).
// No dependencies. Usage: node tools/get-sqlite.mjs [--windows] [--force]
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateRawSync } from 'node:zlib';

const here = dirname(fileURLToPath(import.meta.url));
const windows = process.argv.includes('--windows');
const [version, path, expected] = readFileSync(join(here, 'sqlite', windows ? 'VERSION.windows' : 'VERSION'), 'utf8').trim().split(/\s+/);
const outDir = windows ? join(here, 'bin', 'sqlite', 'windows') : join(here, 'bin', 'sqlite');
const stamp = join(outDir, 'sqlite.version');
if (!process.argv.includes('--force') && existsSync(join(outDir, 'sqlite3.c')) && existsSync(stamp) && readFileSync(stamp, 'utf8').trim() === version) {
  console.log(`SQLite ${version} already in ${outDir}`);
  process.exit(0);
}

const url = `https://sqlite.org/${path}`;
const res = await fetch(url, { redirect: 'follow' });
if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`);
const zip = Buffer.from(await res.arrayBuffer());
const actual = createHash('sha3-256').update(zip).digest('hex');
if (actual !== expected) throw new Error(`SHA3-256 mismatch for ${url}: expected ${expected}, got ${actual}`);

// Minimal zip reader: walk the central directory and inflate the two files we need.
const eocd = zip.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
let p = zip.readUInt32LE(eocd + 16);
const count = zip.readUInt16LE(eocd + 10);
const want = new Set(['sqlite3.c', 'sqlite3.h']);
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
writeFileSync(stamp, version + '\n');
console.log(`SQLite ${version} (sha3-256 ${actual.slice(0, 12)}…) -> ${outDir}`);
