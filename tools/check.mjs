// One command for the whole local check: build, then every test that runs on this machine.
// Usage: node tools/check.mjs [--no-build] [--only=step,step] [--skip=step,step]
//        node tools/check.mjs --pr [--no-build]   before every pull request: what its CI runs, in parallel (below)
// Steps, in order: pocketbase, admin-ui, quickjs, sqlite, publish, unit, tools, jsvm, compat, routes, jshooks, migrations,
// skill, probes, fuzz, storm, sample, admin, frontends. The quickjs step builds QuickJS-ng from its pinned source, which the
// server links in (it skips an unchanged build); on Windows the sqlite step builds SQLite from the Windows pin, which
// the server links in there (elsewhere it is skipped); the jsvm step publishes the binding's check program; the sample
// step packs the library (on Windows with that SQLite) and publishes samples/custom-server from the package (both also
// with --no-build).
// Each test starts its own throwaway servers on free 127.0.0.1 ports and stops them when it ends.
import { spawn, spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const args = Object.fromEntries(process.argv.slice(2).map((a) => a.replace(/^--/, '').split('=')));
const list = (v) => (v ? String(v).split(',').map((s) => s.trim()) : null);
const only = list(args.only);
const skip = new Set(list(args.skip) ?? []);
if ('no-build' in args) ['pocketbase', 'admin-ui', 'quickjs', 'sqlite', 'publish'].forEach((s) => skip.add(s));

const win = process.platform === 'win32';
const os = { win32: 'win', darwin: 'osx', linux: 'linux' }[process.platform];
const rid = `${os}-${process.arch}`;
const publishDir = join('artifacts', `smrutibase-${rid}`);

// Runs a command; returns its exit code. `capture` also returns the output (printed as well).
function run(cmd, cmdArgs, { cwd = root, capture = false } = {}) {
  const shell = win && cmd === 'npm'; // npm is a .cmd file on Windows, which needs a shell
  const r = spawnSync(cmd, cmdArgs, { cwd, shell, stdio: capture ? 'pipe' : 'inherit', encoding: 'utf8' });
  if (capture) process.stdout.write((r.stdout ?? '') + (r.stderr ?? ''));
  if (r.error) console.error(r.error.message);
  return { code: r.status ?? 1, out: (r.stdout ?? '') + (r.stderr ?? '') };
}
const npmCi = (dir) => (existsSync(join(root, dir, 'node_modules')) ? 0 : run('npm', ['ci', '--no-audit', '--no-fund'], { cwd: join(root, dir) }).code);

const steps = [
  ['pocketbase', 'Reference PocketBase (pinned, checksum-verified)', () => run('node', ['tools/get-pocketbase.mjs']).code],
  ['admin-ui', 'Admin UI build, embedded into the server', () =>
    npmCi('src/admin-ui') ||
    run('node', ['node_modules/@angular/cli/bin/ng.js', 'build'], { cwd: join(root, 'src/admin-ui') }).code ||
    run('node', ['tools/embed-admin.mjs']).code],
  ['quickjs', `QuickJS-ng static library (${rid}), from its pinned source`, () => run('node', ['tools/build-quickjs.mjs', `--rid=${rid}`]).code],
  ['sqlite', `SQLite static library (${rid}), from the Windows pin`, () => (win ? run('node', ['tools/build-sqlite.mjs', `--rid=${rid}`]).code : 0)],
  ['publish', `Native AOT publish (${rid}), zero IL/AOT warnings`, () => {
    // Emptied first: a publish leaves files it no longer writes (an e_sqlite3.dll from a build without SQLite linked in).
    rmSync(join(root, publishDir), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
    const r = run('dotnet', ['publish', 'src/SmrutiBase.Server', '-c', 'Release', '-r', rid, '-o', publishDir], { capture: true });
    const warnings = r.out.match(/warning (IL|AOT)\d+/g) ?? [];
    if (warnings.length) console.error(`${warnings.length} trim/AOT warnings`);
    return r.code || (warnings.length ? 1 : 0);
  }],
  ['unit', "Unit tests, with PocketBase's own test tables", () => run('dotnet', ['test', '--project', 'tests/unit', '-c', 'Release']).code],
  ['tools', "The tools' own tests", () => run('node', ['--test', 'tests/tools/*.test.mjs']).code],
  ['jsvm', 'QuickJS-ng (pinned source) and its binding layer, under Native AOT', () => run('node', ['tests/jsvm/jsvm.mjs']).code],
  ['compat', 'PocketBase JS SDK compatibility (both servers)', () => npmCi('tests') || run('node', ['tests/compat/compat.mjs']).code],
  ['routes', 'Custom routes, middlewares and request hooks (both servers)', () => npmCi('tests') || run('node', ['tests/hooks/hooks.mjs']).code],
  ['jshooks', 'JavaScript hooks: the same pb_hooks files on both servers', () => npmCi('tests') || run('node', ['tests/jshooks/jshooks.mjs']).code],
  ['migrations', 'The migrate command and pending migrations at serve (both servers)', () => npmCi('tests') || run('node', ['tests/migrations/migrations.mjs']).code],
  ['https', 'Automatic HTTPS against a real certificate authority (Pebble), and against PocketBase', () => npmCi('tests') || run('node', ['tests/https/https.mjs']).code],
  ['skill', 'The skill for people who use SmrutiBase: its examples, commands and flags', () => npmCi('tests') || run('node', ['tests/skill/skill.mjs']).code],
  ['probes', 'Every feature, line by line against PocketBase; memory, speed and concurrency checks', () => npmCi('tests') || run('node', ['tests/probe/run.mjs']).code],
  ['fuzz', 'The same random requests to both servers, from a fixed seed', () => npmCi('tests') || run('node', ['tests/fuzz/fuzz.mjs']).code],
  ['storm', 'Many clients at once while collections, settings and backups change', () => npmCi('tests') || run('node', ['tests/fuzz/storm.mjs']).code],
  ['sample', 'The sample server: the library packed, the sample published from the package, then checked', () =>
    npmCi('tests') || run('node', ['tests/sample/sample.mjs', ...(win ? ['--static-sqlite=tools/bin/sqlite'] : [])]).code],
  ['admin', 'Admin UI in a headless browser', () => npmCi('tests') || run('node', ['tests/admin/admin.mjs', '--runs=1']).code],
  ['frontends', 'HTML, Angular, React, Vue, Svelte (both servers)', () =>
    npmCi('tests/frontends') ||
    run('node', ['build.mjs'], { cwd: join(root, 'tests/frontends') }).code ||
    run('node', ['run.mjs'], { cwd: join(root, 'tests/frontends') }).code],
];

// --pr: everything a pull request's CI would find is found here first, in a few minutes: that the change has a test
// (tools/test-guard.mjs; --reason="No test needed: ..." when none is possible), then every test. After the publish, every
// C# project is built once, and the probes run beside the other suites. The two that publish with Native AOT (one by one:
// they restore the same projects) and the browser tests come after the suites that build on the library, and last,
// alone, the probes that measure time or memory. The step clean-copy builds every C# project and runs the unit tests in a
// folder with only the files git would send, as CI does: a file that is only on this machine fails there.
// Each step's output is in artifacts/check/<step>.log.
if ('pr' in args) {
  const logs = join(root, 'artifacts', 'check');
  mkdirSync(logs, { recursive: true });
  const results = [];
  const step = (name, cmd, cmdArgs, cwd = root) => new Promise((done) => {
    const t = performance.now();
    let out = '';
    const p = spawn(cmd, cmdArgs, { cwd, stdio: ['ignore', 'pipe', 'pipe'] });
    p.stdout.setEncoding('utf8').on('data', (d) => (out += d));
    p.stderr.setEncoding('utf8').on('data', (d) => (out += d));
    p.on('error', (err) => (out += err.message));
    p.on('close', (code) => {
      writeFileSync(join(logs, `${name}.log`), out);
      const summary = out.split(/\r?\n/).filter((l) => /^(Identical: |Sample: |Probes: |Skill: |Fuzz: |Storm: |Steady: every |Steady: nothing |test-guard: |HTTPS: |.*all checks passed|All |  total: )/.test(l)).join('; ');
      results.push({ name, ok: code === 0, s: ((performance.now() - t) / 1000).toFixed(0), summary });
      console.log(`${code === 0 ? 'pass' : 'FAIL'}  ${name} (${results.at(-1).s} s) ${summary}`);
      if (code !== 0) console.log(out.split(/\r?\n/).slice(-25).join('\n'));
      done(code === 0);
    });
  });
  const node = (name, ...rest) => step(name, 'node', rest);
  const cleanCopy = async () => {
    const dir = mkdtempSync(join(tmpdir(), 'sb-clean-'));
    const files = spawnSync('git', ['ls-files', '-co', '--exclude-standard', '-z'], { cwd: root, encoding: 'utf8', maxBuffer: 1 << 26 }).stdout.split('\0');
    for (const f of files.filter((f) => f && existsSync(join(root, f)))) { // a deleted file is still listed until the commit
      mkdirSync(dirname(join(dir, f)), { recursive: true });
      copyFileSync(join(root, f), join(dir, f));
    }
    const quiet = ['-c', 'Release', '-nodeReuse:false', '-p:UseSharedCompilation=false']; // no compiler stays and holds the folder
    if (await step('clean-copy-build', 'dotnet', ['build', 'SmrutiBase.slnx', '-nologo', '-v', 'q', ...quiet], dir))
      await step('clean-copy', 'dotnet', ['test', '--project', 'tests/unit', '-c', 'Release', '--no-build'], dir);
    rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  };
  await node('test-guard', 'tools/test-guard.mjs', `--reason=${args.reason ?? ''}`);
  if (!('no-build' in args)) {
    for (const name of ['pocketbase', 'admin-ui', 'quickjs', 'sqlite', 'publish']) {
      const [, title, fn] = steps.find(([n]) => n === name);
      console.log(`=== ${title}`);
      if (fn() !== 0) process.exit(1);
    }
  }
  if (npmCi('tests') || npmCi('tests/frontends')) process.exit(1); // a fresh clone has no node_modules yet
  const built = await step('build', 'dotnet', ['build', 'SmrutiBase.slnx', '-c', 'Release', '-nologo', '-v', 'q']);
  if (built) {
    const suites = async () => {
      await step('unit', 'dotnet', ['test', '--project', 'tests/unit', '-c', 'Release', '--no-build']);
      await Promise.all([node('compat', 'tests/compat/compat.mjs'), node('routes', 'tests/hooks/hooks.mjs'), node('jshooks', 'tests/jshooks/jshooks.mjs'), node('skill', 'tests/skill/skill.mjs'), node('tools', '--test', 'tests/tools/*.test.mjs')]);
      // after the hooks suite, whose build touches the same library
      await Promise.all([node('migrations', 'tests/migrations/migrations.mjs'), node('https', 'tests/https/https.mjs'), node('fuzz', 'tests/fuzz/fuzz.mjs').then(() => node('storm', 'tests/fuzz/storm.mjs'))]);
      await Promise.all([
        node('jsvm', 'tests/jsvm/jsvm.mjs').then(() => node('sample', 'tests/sample/sample.mjs', ...(win ? ['--static-sqlite=tools/bin/sqlite'] : []))),
        node('admin', 'tests/admin/admin.mjs', '--runs=1'),
        step('frontends-build', 'node', ['build.mjs'], join(root, 'tests/frontends')).then((ready) => ready && step('frontends', 'node', ['run.mjs'], join(root, 'tests/frontends'))),
      ]);
    };
    // everything at once keeps the computer busy, and one on battery is three times slower: only a test that hangs is stopped
    await Promise.all([suites(), node('probes', 'tests/probe/run.mjs', '--alone=no', '--patience=4').then(cleanCopy)]);
    await node('probes-alone', 'tests/probe/run.mjs', '--alone=only', '--patience=4');
    await node('steady', 'tools/steady.mjs', '--changed', '--rounds=6'); // new and changed tests again, on few CPUs
  }
  const failed = results.filter((r) => !r.ok).map((r) => r.name);
  console.log(failed.length ? `\nNOT ready for a pull request: ${failed.join(', ')} failed (artifacts/check/).` : '\nReady for a pull request: everything its CI runs passes here.');
  process.exit(failed.length ? 1 : 0);
}

const results = [];
for (const [name, title, fn] of steps) {
  if ((only && !only.includes(name)) || skip.has(name)) continue;
  console.log(`\n=== ${name}: ${title} ===`);
  const t = performance.now();
  const code = fn();
  results.push({ name, ok: code === 0, s: ((performance.now() - t) / 1000).toFixed(1) });
  if (code !== 0) break; // later steps depend on earlier ones
}

console.log('\n| Step | Result | Seconds |\n|---|---|---|');
for (const r of results) console.log(`| ${r.name} | ${r.ok ? 'pass' : 'FAIL'} | ${r.s} |`);
const failed = results.some((r) => !r.ok);
console.log(failed ? '\nStopped at the first failure (see its output above).' : '\nAll steps passed.');
process.exit(failed ? 1 : 0);
