// Downloads Pebble, Let's Encrypt's own test certificate authority, at the version pinned in tools/pebble/VERSION for
// this OS/CPU, checks its SHA-256 (as GitHub publishes it with the release) and extracts it to tools/bin/. Only the HTTPS
// suite uses it (tests/https/https.mjs); it is never shipped. To raise the version, take the new hashes from
//   gh release view <tag> -R letsencrypt/pebble --json assets
// No dependencies. Usage: node tools/get-pebble.mjs [--force]
import { createHash } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateRawSync } from 'node:zlib';
import { download } from './download.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const [version, ...hashes] = readFileSync(join(here, 'pebble', 'VERSION'), 'utf8').trim().split(/\r?\n/);
const os = { win32: 'windows', darwin: 'darwin', linux: 'linux' }[process.platform];
const arch = { x64: 'amd64', arm64: 'arm64' }[process.arch];
const file = `pebble-${os}-${arch}.zip`;
const expected = hashes.map((l) => l.trim().split(/\s+/)).find(([, name]) => name === file)?.[0];
if (!expected) throw new Error(`tools/pebble/VERSION has no hash of ${file}`);

const name = process.platform === 'win32' ? 'pebble.exe' : 'pebble';
const exe = join(here, 'bin', name), stamp = join(here, 'bin', 'pebble.version');
if (!process.argv.includes('--force') && existsSync(exe) && existsSync(stamp) && readFileSync(stamp, 'utf8').trim() === version) {
  console.log(`Pebble ${version} already in ${exe}`);
  process.exit(0);
}

const url = `https://github.com/letsencrypt/pebble/releases/download/${version}/${file}`;
const zip = await download(url);
const actual = createHash('sha256').update(zip).digest('hex');
if (actual !== expected) throw new Error(`Checksum mismatch for ${url}: expected ${expected}, got ${actual}`);

// Minimal zip reader: the program's entry in the central directory, inflated.
let p = zip.readUInt32LE(zip.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06])) + 16), data;
while (!data && zip.readUInt32LE(p) === 0x02014b50) {
  const size = zip.readUInt32LE(p + 20), nameLen = zip.readUInt16LE(p + 28), local = zip.readUInt32LE(p + 42);
  if (zip.toString('utf8', p + 46, p + 46 + nameLen).split('/').pop() === name) {
    const start = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28), raw = zip.subarray(start, start + size);
    data = zip.readUInt16LE(p + 10) === 0 ? raw : inflateRawSync(raw);
  }
  p += 46 + nameLen + zip.readUInt16LE(p + 30) + zip.readUInt16LE(p + 32);
}
if (!data) throw new Error(`${name} not found in ${file}`);
mkdirSync(dirname(exe), { recursive: true });
writeFileSync(exe, data);
if (process.platform !== 'win32') chmodSync(exe, 0o755);
writeFileSync(stamp, version + '\n');
console.log(`Pebble ${version} (${os}-${arch}, sha256 ${actual.slice(0, 12)}…) -> ${exe}`);
