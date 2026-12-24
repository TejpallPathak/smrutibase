// Downloads the PocketBase release pinned in tools/POCKETBASE_VERSION for this OS/CPU,
// verifies it against the checksums.txt published beside it, and extracts it to tools/bin/.
// No dependencies (works on Linux containers without unzip). Usage: node tools/get-pocketbase.mjs [--force]
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync, chmodSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateRawSync } from 'node:zlib';

const here = dirname(fileURLToPath(import.meta.url));
const version = readFileSync(join(here, 'POCKETBASE_VERSION'), 'utf8').trim();
const os = { win32: 'windows', darwin: 'darwin', linux: 'linux' }[process.platform];
const arch = { x64: 'amd64', arm64: 'arm64' }[process.arch];
if (!os || !arch) throw new Error(`No PocketBase build for ${process.platform}/${process.arch}`);

const exe = join(here, 'bin', process.platform === 'win32' ? 'pocketbase.exe' : 'pocketbase');
const stamp = join(here, 'bin', 'pocketbase.version');
if (!process.argv.includes('--force') && existsSync(exe) && existsSync(stamp) && readFileSync(stamp, 'utf8').trim() === version) {
  console.log(`PocketBase ${version} already in ${exe}`);
  process.exit(0);
}

const base = `https://ganigeorgiev.com/meta/pocketbase/pocketbase/download/v${version}/`;
const file = `pocketbase_${version}_${os}_${arch}.zip`;
const get = async (url) => {
  const res = await fetch(url, { redirect: 'follow' });
  if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`);
  return Buffer.from(await res.arrayBuffer());
};

const sums = (await get(base + 'checksums.txt')).toString('utf8');
const expected = sums.split('\n').map((l) => l.trim().split(/\s+/)).find((p) => p[1] === file)?.[0];
if (!expected) throw new Error(`${file} is not listed in checksums.txt`);
const zip = await get(base + file);
const actual = createHash('sha256').update(zip).digest('hex');
if (actual !== expected) throw new Error(`Checksum mismatch for ${file}: expected ${expected}, got ${actual}`);

// Minimal zip reader: find the entry in the central directory and inflate it.
const eocd = zip.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
let p = zip.readUInt32LE(eocd + 16);
const count = zip.readUInt16LE(eocd + 10);
const want = process.platform === 'win32' ? 'pocketbase.exe' : 'pocketbase';
let data;
for (let i = 0; i < count; i++) {
  const method = zip.readUInt16LE(p + 10);
  const size = zip.readUInt32LE(p + 20);
  const nameLen = zip.readUInt16LE(p + 28);
  const extraLen = zip.readUInt16LE(p + 30);
  const commentLen = zip.readUInt16LE(p + 32);
  const local = zip.readUInt32LE(p + 42);
  const name = zip.toString('utf8', p + 46, p + 46 + nameLen);
  if (name === want) {
    const start = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28);
    const raw = zip.subarray(start, start + size);
    data = method === 0 ? raw : inflateRawSync(raw);
    break;
  }
  p += 46 + nameLen + extraLen + commentLen;
}
if (!data) throw new Error(`${want} not found in ${file}`);
mkdirSync(dirname(exe), { recursive: true });
writeFileSync(exe, data);
if (process.platform !== 'win32') chmodSync(exe, 0o755);
writeFileSync(stamp, version + '\n');
console.log(`PocketBase ${version} (${os}_${arch}, sha256 ${actual.slice(0, 12)}…) -> ${exe}`);
