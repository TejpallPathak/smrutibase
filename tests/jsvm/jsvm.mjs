// Checks the QuickJS-ng binding layer (src/SmrutiBase.Jsvm/QuickJs) on this machine: builds QuickJS-ng from the
// pinned source (tools/build-quickjs.mjs), publishes tests/jsvm with Native AOT (zero IL/AOT warnings) and runs it.
// Usage: node tests/jsvm/jsvm.mjs [--rid=<rid>] [--quickjs-lib=<path>] [--no-build]
//   --quickjs-lib=<path>  link a QuickJS-ng library built elsewhere (inside a container) instead of building one here
//   --no-build            run the program published before, from artifacts/jsvm-check-<rid>/
// Expect: "jsvm: all checks passed (N checks)"; it also prints the JavaScript stack each kind of thread allows.
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=').slice(1).join('=');
const noBuild = process.argv.includes('--no-build');
const { hostRid } = await import('../../tools/build-quickjs.mjs');

function run(cmd, args, capture = false) {
  const r = spawnSync(cmd, args, { cwd: root, stdio: capture ? 'pipe' : 'inherit', encoding: 'utf8' });
  if (capture) process.stdout.write((r.stdout ?? '') + (r.stderr ?? ''));
  if (r.error) console.error(r.error.message);
  return { code: r.status ?? 1, out: (r.stdout ?? '') + (r.stderr ?? ''), stdout: r.stdout ?? '' };
}

const rid = arg('rid') ?? hostRid();
const out = join(root, 'artifacts', `jsvm-check-${rid}`);
const exe = join(out, rid.startsWith('win-') ? 'jsvm-check.exe' : 'jsvm-check');
const version = readFileSync(join(root, 'tools', 'quickjs', 'VERSION'), 'utf8').trim().split(/\s+/)[0].replace(/^v/, '');

if (!noBuild) {
  let lib = arg('quickjs-lib');
  if (!lib) {
    const b = run('node', ['tools/build-quickjs.mjs', `--rid=${rid}`], true);
    if (b.code !== 0) process.exit(b.code);
    lib = b.stdout.trim().split(/\r?\n/).pop();
  }
  const started = Date.now();
  const p = run('dotnet', ['publish', 'tests/jsvm', '-c', 'Release', '-r', rid, `-p:QuickJsStaticLib=${lib}`, '-o', out], true);
  const warnings = p.out.match(/warning (IL|AOT)\d+/g) ?? [];
  if (warnings.length) console.error(`${warnings.length} trim/AOT warnings`);
  if (p.code !== 0 || warnings.length) process.exit(p.code || 1);
  console.log(`published in ${((Date.now() - started) / 1000).toFixed(1)} s`);
}

const r = spawnSync(exe, [`--expect-version=${version}`], { stdio: 'inherit', timeout: 600_000 });
if (r.error) console.error(r.error.message);
process.exit(r.status ?? 1);
