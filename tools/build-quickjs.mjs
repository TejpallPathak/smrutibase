// Builds QuickJS-ng (pinned in tools/quickjs/VERSION) for one runtime identifier as a static library, to link the
// JavaScript engine into Native AOT programs (src/SmrutiBase.Jsvm/build/SmrutiBase.Jsvm.targets):
//   tools/bin/quickjs/<rid>/libquickjs.a   Linux and macOS (tools/quickjs/build-static.sh: cc, or clang)
//   tools/bin/quickjs/<rid>/quickjs.lib    Windows (tools/quickjs/build-static.cmd: MSVC, found with vswhere)
// It fetches the source first (tools/get-quickjs.mjs) and skips the build when the library is already there from the
// same version, glue and build script. Linux builds for this machine's CPU and C library only; to build for older
// glibc or for musl, run tools/quickjs/build-static.sh inside that container, as .github/workflows/matrix.yml does.
// Windows and macOS can also build for their other CPU.
// Usage: node tools/build-quickjs.mjs [--rid=<rid>] [--force]     The library's path is the last line printed.
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { existsSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=').slice(1).join('=');
const force = process.argv.includes('--force');

// The macOS version the objects are built for: .NET's own minimum, which the Native AOT link uses
// (AppleMinOSVersion in Microsoft.DotNet.ILCompiler's Microsoft.NETCore.Native.Unix.targets). Re-check it when .NET
// is raised: a newer value here makes the link warn that the objects were built for a newer macOS.
const macosMin = '14.0';

export function hostRid() {
  const cpu = { x64: 'x64', arm64: 'arm64' }[process.arch];
  if (!cpu) throw new Error(`unsupported CPU: ${process.arch}`);
  if (process.platform === 'win32') return `win-${cpu}`;
  if (process.platform === 'darwin') return `osx-${cpu}`;
  if (process.platform === 'linux') return process.report.getReport().header.glibcVersionRuntime ? `linux-${cpu}` : `linux-musl-${cpu}`;
  throw new Error(`unsupported OS: ${process.platform}`);
}

export function libraryPath(rid) {
  return join(here, 'bin', 'quickjs', rid, rid.startsWith('win-') ? 'quickjs.lib' : 'libquickjs.a');
}

function main() {
  const rid = arg('rid') ?? hostRid();
  const cpu = rid.split('-').pop();
  const out = libraryPath(rid);

  const get = spawnSync(process.execPath, [join(here, 'get-quickjs.mjs'), ...(force ? ['--force'] : [])], { stdio: 'inherit' });
  if (get.status !== 0) process.exit(get.status ?? 1);
  const src = join(here, 'bin', 'quickjs', 'src');

  let script, cflags = '';
  if (rid.startsWith('win-')) {
    script = join(here, 'quickjs', 'build-static.cmd');
  } else {
    script = join(here, 'quickjs', 'build-static.sh');
    if (rid.startsWith('osx-')) {
      cflags = `-target ${cpu === 'x64' ? 'x86_64' : 'arm64'}-apple-macos${macosMin}`;
    } else if (rid !== hostRid()) {
      throw new Error(`can't build ${rid} on ${hostRid()}: run tools/quickjs/build-static.sh on a ${rid} machine or container`);
    }
  }

  const stampFile = `${out}.stamp`;
  const stamp = createHash('sha256')
    .update(readFileSync(join(here, 'quickjs', 'VERSION')))
    .update(readFileSync(join(here, 'quickjs', 'engine.c')))
    .update(readFileSync(join(here, 'quickjs', 'collate.c')))
    .update(readFileSync(join(here, 'quickjs', 'collate-tables.h')))
    .update(readFileSync(join(here, 'quickjs', 'glue.c')))
    .update(readFileSync(script))
    .update(cflags)
    .digest('hex');
  if (!force && existsSync(out) && existsSync(stampFile) && readFileSync(stampFile, 'utf8').trim() === stamp) {
    console.log(`QuickJS-ng for ${rid} already built`);
    console.log(out);
    process.exit(0);
  }

  const started = Date.now();
  const r = rid.startsWith('win-')
    ? spawnSync('cmd.exe', ['/d', '/s', '/c', `""${script}" "${src}" "${out}" ${cpu}"`], { stdio: 'inherit', windowsVerbatimArguments: true })
    : spawnSync('sh', [script, src, out], { stdio: 'inherit', env: { ...process.env, CFLAGS: [process.env.CFLAGS, cflags].filter(Boolean).join(' ') } });
  if (r.status !== 0) {
    console.error(`QuickJS-ng build for ${rid} failed${r.error ? `: ${r.error.message}` : ''}`);
    process.exit(r.status ?? 1);
  }
  writeFileSync(stampFile, stamp + '\n');
  console.log(`built in ${((Date.now() - started) / 1000).toFixed(1)} s`);
  console.log(out);
}

// Only when run as a script: tests/jsvm/jsvm.mjs imports hostRid and libraryPath.
const same = (a, b) => { try { return realpathSync.native(a) === realpathSync.native(b); } catch { return false; } };
if (process.argv[1] && same(process.argv[1], fileURLToPath(import.meta.url))) main();
