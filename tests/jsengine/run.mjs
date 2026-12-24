// JS engine check for B9 (decision D11, docs/TASKS.md): publishes the Jint and QuickJS-ng programs with Native AOT,
// counts their trim/AOT warnings, compares sizes with an empty AOT program, runs the language checks, then
// interleaved rounds of the hook benchmark and a few pure-JS loops. Prints Markdown tables.
// Usage: node tests/jsengine/run.mjs [--rounds=3] [--server-size]
//   --server-size also publishes a temporary copy of the server (src/SmrutiBase + src/SmrutiBase.Server) with and
//   without Jint, to show Jint's cost in the real server (two extra AOT publishes).
//   QuickJS-ng is built from the pinned source by tools/build-quickjs.mjs (MSVC on Windows, cc on Linux and macOS).
import { spawnSync } from 'node:child_process';
import { cpSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { cpus, tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const arg = (name, dflt) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=')[1] ?? dflt;
const rounds = Number(arg('rounds', '3'));
const rid = `${{ win32: 'win', linux: 'linux', darwin: 'osx' }[process.platform]}-${process.arch === 'arm64' ? 'arm64' : 'x64'}`;
const exe = process.platform === 'win32' ? '.exe' : '';

function run(cmd, args, opts = {}) {
  const r = spawnSync(cmd, args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, ...opts });
  if (r.status !== 0) throw new Error(`${cmd} ${args.join(' ')} failed (${r.status}):\n${r.stdout}\n${r.stderr}`);
  return r.stdout;
}

/** Publishes a project from scratch (so every warning is printed again); returns the exe and the distinct IL/AOT warnings. */
function publish(project, name, exeName, extra = []) {
  const out = join(here, 'out', name);
  for (const d of ['bin', 'obj']) rmSync(join(dirname(project), d), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  rmSync(out, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  const log = run('dotnet', ['publish', project, '-c', 'Release', '-r', rid, '-o', out, '--nologo', ...extra]);
  const warnings = new Set(log.split('\n').filter((l) => /warning (IL|AOT)\d+/.test(l)).map((l) => l.replace(/\s*\[[^\]]*\]\s*$/, '').trim()));
  return { exe: join(out, `${exeName}${exe}`), warnings: [...warnings] };
}

const median = (xs) => [...xs].sort((a, b) => a - b)[Math.floor(xs.length / 2)];
const json = (exePath, ...args) => JSON.parse(run(exePath, args).trim().split('\n').pop());
const mb = (bytes) => (bytes / 1048576).toFixed(2);

// The library's path is the last line tools/build-quickjs.mjs prints.
const quickJsLib = run('node', [join(root, 'tools', 'build-quickjs.mjs'), `--rid=${rid}`], { cwd: root }).trim().split('\n').pop().trim();

console.log(`Publishing with Native AOT for ${rid}…`);
const builds = { jint: publish(join(here, 'jint', 'jint-check.csproj'), 'jint', 'jint-check') };
builds.quickjs = publish(join(here, 'quickjs', 'quickjs-check.csproj'), 'quickjs', 'quickjs-check', [`-p:QuickJsLib=${quickJsLib}`]);
const baseline = publish(join(here, 'jint', 'jint-check.csproj'), 'baseline', 'jint-check', ['-p:Baseline=true']);
const baseSize = statSync(baseline.exe).size;

console.log(`\nMachine: ${cpus().length} logical CPUs, ${process.platform} ${process.arch}. Rounds: ${rounds}.\n`);
console.log('| Engine | IL/AOT warnings | Program size | Added to an empty AOT program |');
console.log('|---|---|---|---|');
for (const [name, b] of Object.entries(builds)) {
  const size = statSync(b.exe).size;
  console.log(`| ${name} | ${b.warnings.length} | ${mb(size)} MB | +${mb(size - baseSize)} MB |`);
}

console.log('\nLanguage checks:');
for (const [name, b] of Object.entries(builds)) {
  const result = json(b.exe, 'features').result;
  const parts = result.split(' | ');
  const bad = parts.filter((p) => !p.endsWith(':ok'));
  console.log(`- ${name}: ${parts.length - bad.length}/${parts.length} ok${bad.length ? ` (${bad.join('; ')})` : ''}`);
}

// Interleaved rounds: the engines take turns, so a change in machine speed affects both alike.
const bench = Object.fromEntries(Object.keys(builds).map((k) => [k, []]));
const loops = [
  ['empty loop', 1_000_000, 'i'],
  ['split/map/join', 100_000, "('ab-cd-' + i).split('-').map((x) => x.toUpperCase()).join('/')"],
  ['regex test', 100_000, "/^\\d{4}-\\d{2}-\\d{2}$/.test('2026-12-07')"],
  ['recursive fib(15)', 1_000, '(function f(n) { return n < 2 ? n : f(n - 1) + f(n - 2); })(15)'],
];
const loopTimes = Object.fromEntries(Object.keys(builds).map((k) => [k, loops.map(() => [])]));
for (let r = 0; r < rounds; r++) {
  const order = Object.keys(builds);
  if (r % 2) order.reverse();
  for (const name of order) {
    bench[name].push(json(builds[name].exe, 'bench'));
    loops.forEach(([, n, expr], i) => loopTimes[name][i].push(json(builds[name].exe, 'loop', String(n), expr).us));
  }
}

console.log('\n| Engine | Engine start with prelude | Load hooks.js | One hook call | Error thrown by the hook |');
console.log('|---|---|---|---|---|');
for (const [name, rs] of Object.entries(bench)) {
  const m = (k) => median(rs.map((x) => x[k])).toFixed(1);
  console.log(`| ${name} | ${m('startUs')} µs | ${m('loadUs')} µs | ${m('callUs')} µs | ${rs[0].thrown} |`);
}

console.log(`\nPure JS, µs per iteration (median of ${rounds} rounds, each the median of 5 runs):\n`);
console.log(`| Loop body | ${Object.keys(builds).join(' | ')} |`);
console.log(`|---|${Object.keys(builds).map(() => '---|').join('')}`);
loops.forEach(([label], i) => console.log(`| ${label} | ${Object.keys(builds).map((k) => median(loopTimes[k][i]).toFixed(3)).join(' | ')} |`));

console.log('\nMemory for 15 engines with hooks.js loaded:');
for (const [name, b] of Object.entries(builds)) {
  const p = json(b.exe, 'pool');
  console.log(`- ${name}: ${(p.bytes / 1024).toFixed(0)} KB (${p.what})`);
}

if (process.argv.includes('--server-size')) {
  // The real server with and without Jint, published from the same temporary copy.
  const tmp = mkdtempSync(join(tmpdir(), 'sb-jint-size-'));
  try {
    const noBuildDirs = { recursive: true, filter: (p) => !/[\\/](bin|obj)$/.test(p) };
    for (const dir of ['SmrutiBase', 'SmrutiBase.Server']) cpSync(join(root, 'src', dir), join(tmp, dir), noBuildDirs);
    const server = join(tmp, 'SmrutiBase.Server', 'SmrutiBase.Server.csproj');
    const plain = publish(server, 'smrutibase-plain', 'smrutibase');
    const csproj = join(tmp, 'SmrutiBase', 'SmrutiBase.csproj');
    writeFileSync(csproj, readFileSync(csproj, 'utf8').replace('</Project>', '  <ItemGroup><PackageReference Include="Jint" Version="4.18.2" /></ItemGroup>\n</Project>'));
    const cli = join(tmp, 'SmrutiBase', 'SmrutiApp.cs');
    const anchor = '        switch (command)\n        {\n';
    if (!readFileSync(cli, 'utf8').includes(anchor)) throw new Error('SmrutiApp.cs changed: update the jsprobe patch in run.mjs');
    writeFileSync(cli, readFileSync(cli, 'utf8').replace(anchor,
      anchor + '            case "jsprobe":\n                Console.WriteLine(new Jint.Engine().Evaluate("[1,2,3].map(x => x * 2).join()").ToString());\n                return 0;\n'));
    const withJint = publish(server, 'smrutibase-jint', 'smrutibase');
    const a = statSync(plain.exe).size, b = statSync(withJint.exe).size;
    console.log(`\nServer binary: ${mb(a)} MB without Jint, ${mb(b)} MB with it (+${mb(b - a)} MB). Warnings with Jint: ${withJint.warnings.length - plain.warnings.length} more:`);
    for (const w of withJint.warnings.filter((w) => !plain.warnings.includes(w))) console.log(`  ${w.replace(/^.*warning /, 'warning ')}`);
    console.log(`jsprobe: ${run(withJint.exe, ['jsprobe']).trim()}`);
  } finally {
    rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}
