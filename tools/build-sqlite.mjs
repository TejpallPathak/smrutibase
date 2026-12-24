// Builds SQLite for one runtime identifier as a static library, to link it into a Native AOT program
// (-p:SqliteStaticLib=<path>; src/SmrutiBase.Server does it by default on Windows):
//   tools/bin/sqlite/<rid>/e_sqlite3.lib    Windows (tools/sqlite/build-static.cmd: MSVC, found with vswhere), from the
//                                           Windows pin, tools/sqlite/VERSION.windows (decision D1)
//   tools/bin/sqlite/<rid>/libe_sqlite3.a   Linux and macOS (tools/sqlite/build-static.sh: cc), from tools/sqlite/VERSION
// It fetches the source first (tools/get-sqlite.mjs) and skips the build when the library is already there from the
// same pin, options and build scripts. Linux builds for this machine only; release builds for older glibc or for musl
// run tools/sqlite/build-static.sh inside the AlmaLinux 8 or Alpine container, as .github/workflows/matrix.yml does.
// Windows can also build for its other CPU.
// Usage: node tools/build-sqlite.mjs [--rid=<rid>] [--force]     The library's path is the last line printed.
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { existsSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { hostRid } from './build-quickjs.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=').slice(1).join('=');
const force = process.argv.includes('--force');

export function libraryPath(rid) {
  return join(here, 'bin', 'sqlite', rid, rid.startsWith('win-') ? 'e_sqlite3.lib' : 'libe_sqlite3.a');
}

function main() {
  const rid = arg('rid') ?? hostRid();
  const windows = rid.startsWith('win-');
  const cpu = rid.split('-').pop();
  const out = libraryPath(rid);
  if (!windows && rid !== hostRid()) {
    throw new Error(`can't build ${rid} on ${hostRid()}: run tools/sqlite/build-static.sh on a ${rid} machine or container`);
  }

  const get = spawnSync(process.execPath, [join(here, 'get-sqlite.mjs'), ...(windows ? ['--windows'] : []), ...(force ? ['--force'] : [])], { stdio: 'inherit' });
  if (get.status !== 0) process.exit(get.status ?? 1);
  const src = windows ? join(here, 'bin', 'sqlite', 'windows') : join(here, 'bin', 'sqlite');
  const script = join(here, 'sqlite', windows ? 'build-static.cmd' : 'build-static.sh');

  const stampFile = `${out}.stamp`;
  const stamp = createHash('sha256')
    .update(readFileSync(join(here, 'sqlite', windows ? 'VERSION.windows' : 'VERSION')))
    .update(readFileSync(join(here, 'sqlite', 'options.txt')))
    .update(readFileSync(join(here, 'sqlite', 'cipher-stubs.c')))
    .update(readFileSync(script))
    .digest('hex');
  if (!force && existsSync(out) && existsSync(stampFile) && readFileSync(stampFile, 'utf8').trim() === stamp) {
    console.log(`SQLite for ${rid} already built`);
    console.log(out);
    process.exit(0);
  }

  const started = Date.now();
  const r = windows
    ? spawnSync('cmd.exe', ['/d', '/s', '/c', `""${script}" "${src}" "${out}" ${cpu}"`], { stdio: 'inherit', windowsVerbatimArguments: true })
    : spawnSync('sh', [script, src, out], { stdio: 'inherit' });
  if (r.status !== 0) {
    console.error(`SQLite build for ${rid} failed${r.error ? `: ${r.error.message}` : ''}`);
    process.exit(r.status ?? 1);
  }
  writeFileSync(stampFile, stamp + '\n');
  console.log(`built in ${((Date.now() - started) / 1000).toFixed(1)} s`);
  console.log(out);
}

const same = (a, b) => { try { return realpathSync.native(a) === realpathSync.native(b); } catch { return false; } };
if (process.argv[1] && same(process.argv[1], fileURLToPath(import.meta.url))) main();
