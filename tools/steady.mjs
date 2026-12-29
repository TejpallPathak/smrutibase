// Finds tests that pass only with luck: runs them many times at once, each on a few CPUs, as GitHub's small machines do.
// A test that waits a fixed time, or that needs two things to meet, passes on a fast PC and fails on a pull request or,
// worse, on main after the pull request passed.
//
//   node tools/steady.mjs --changed            the probes, suites and classes of unit tests that differ from origin/main (part
//                                              of check.mjs --pr, and of every pull request's CI)
//   node tools/steady.mjs --probes=all         every probe that doesn't measure time or memory
//   node tools/steady.mjs --probes=crons,dev --suites=admin,compat --unit=GoOsTests [--rounds=10] [--cpus=4,2,1] [--minutes=8]
//                         [--shard=1/6]
//
// --cpus: the first round runs on 4 CPUs, the next on 2, then on 1, then on 4 again. A test may need luck on only one of them.
// --minutes: starts no more rounds after that, but three at least. What meets by chance on one machine never does on
// another: a pass here doesn't replace the job "New and changed tests, many times" of CI.
//
// Suites: admin, compat, jshooks, https, fuzz, storm. It needs the published server (check.mjs builds it). Every failure's output is kept in
// artifacts/steady/. On macOS a program can't be tied to CPUs, so there it only runs them at the same time.
import { spawn, spawnSync } from 'node:child_process';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { availableParallelism } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..'), out = join(root, 'artifacts', 'steady');
export const SUITES = {
  admin: { args: ['tests/admin/admin.mjs', '--runs=1'], files: /^(tests\/admin\/|src\/admin-ui\/src\/)/ },
  compat: { args: ['tests/compat/compat.mjs'], files: /^tests\/compat\// },
  jshooks: { args: ['tests/jshooks/jshooks.mjs'], files: /^tests\/jshooks\// },
  https: { args: ['tests/https/https.mjs'], files: /^(tests\/(https\/|lib\/(acme|x509)\.mjs)|tools\/pebble\/|src\/SmrutiBase\/Core\/Acme\/)/ },
  fuzz: { args: ['tests/fuzz/fuzz.mjs', '--count=100'], files: /^tests\/fuzz\/(areas\/|fuzz|lib|grammar|scripts)/ }, // on one CPU all steps would take ten minutes
  storm: { args: ['tests/fuzz/storm.mjs'], files: /^tests\/fuzz\/(storm|lib)/ },
};

/** What to try again for these changed files: probes by name, suites, and classes of unit tests (each in a file of its name). */
export function affected(files) {
  return {
    probes: files.map((f) => /^tests\/probe\/(?:known\/)?([a-z0-9-]+?)(?:-probe\.mjs|(?:\.(?:windows|linux|macos))?\.txt)$/.exec(f)?.[1]).filter((n, i, all) => n && all.indexOf(n) === i).sort(),
    suites: Object.keys(SUITES).filter((name) => files.some((f) => SUITES[name].files.test(f))),
    unit: files.map((f) => /^tests\/unit\/(?:.*\/)?(\w+Tests)\.cs$/.exec(f)?.[1]).filter(Boolean).sort(),
  };
}

/** The places for the rounds: groups of CPUs that don't overlap, and leave a few to the rest of the computer. */
export function places(cpus, each) {
  const count = Math.max(1, Math.floor((cpus - Math.min(4, Math.floor(cpus / 4))) / each));
  return Array.from({ length: count }, (_, i) => Array.from({ length: each }, (_, k) => (i * each + k) % cpus));
}

/** Starts a Node script on some of the CPUs only. What it starts stays on them too. */
export function start(args, cpus) {
  const options = { cwd: root, stdio: ['ignore', 'pipe', 'pipe'] };
  if (process.platform === 'win32') {
    const mask = cpus.reduce((m, c) => m | (1n << BigInt(c)), 0n).toString(16);
    // cmd.exe itself always says 0 after "start": the program's own exit code has to be handed on
    const command = `start "" /affinity ${mask} /b /wait node ${args.map((a) => `"${a}"`).join(' ')} & exit !errorlevel!`;
    return spawn('cmd.exe', ['/d', '/v:on', '/s', '/c', `"${command}"`], { ...options, windowsVerbatimArguments: true });
  }
  return process.platform === 'linux' ? spawn('taskset', ['-c', cpus.join(','), process.execPath, ...args], options) : spawn(process.execPath, args, options);
}

export const finish = (p) => new Promise((done) => {
  let text = '';
  p.stdout.setEncoding('utf8').on('data', (d) => (text += d));
  p.stderr.setEncoding('utf8').on('data', (d) => (text += d));
  p.on('error', (e) => (text += e.message));
  p.on('close', (code) => done({ code, text }));
});

/** The lines of a log that say why this test failed. */
function reasons(log, name) {
  const lines = log.split('\n'), at = lines.findIndex((l) => l.startsWith(`FAIL ${name} (`));
  return (at < 0 ? lines.filter((l) => /\| FAIL|differs|DIFF/.test(l)) : lines.slice(at + 1, at + 14).filter((l, i, all) => l.trim() && !all.slice(0, i + 1).some((x) => /^(ok|FAIL) /.test(x)))).slice(0, 10);
}

async function main() {
  const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
  const list = (name) => arg(name)?.split(',').map((s) => s.trim()).filter(Boolean) ?? [];
  const { expected } = await import(pathToFileURL(join(root, 'tests/probe/expected.mjs')).href);
  let probes = list('probes'), suites = list('suites'), unit = list('unit');
  if (process.argv.includes('--changed')) {
    const git = (...a) => spawnSync('git', a, { cwd: root, encoding: 'utf8' }).stdout.split('\n').filter(Boolean);
    ({ probes, suites, unit } = affected([...git('diff', '--name-only', '--diff-filter=d', arg('base') ?? 'origin/main'), ...git('ls-files', '-o', '--exclude-standard')]));
  }
  const all = spawnSync(process.execPath, ['tests/probe/run.mjs', '--list', '--alone=no'], { cwd: root, encoding: 'utf8' }).stdout.split('\n').map((l) => l.split(':')[0]).filter(Boolean);
  probes = probes[0] === 'all' ? all : probes.filter((p) => all.includes(p));
  const [shard, shards] = (arg('shard') ?? '1/1').split('/').map(Number);
  probes = probes.filter((_, i) => i % shards === shard - 1);
  if (!probes.length && !suites.length && !unit.length) { console.log('Steady: nothing to try again.'); return 0; }
  if (unit.length) {
    const build = spawnSync('dotnet', ['build', 'tests/unit', '-c', 'Release', '-v', 'q', '--nologo'], { cwd: root, encoding: 'utf8' });
    if (build.status !== 0) { console.log(`Steady: the unit tests don't build\n${build.stdout}${build.stderr}`); return 1; }
  }

  const cpus = availableParallelism(), sizes = (arg('cpus') ?? '4,2,1').split(',').map((n) => Math.min(Number(n), cpus)), slots = places(cpus, Math.max(...sizes));
  const rounds = Number(arg('rounds') ?? 10), end = Date.now() + Number(arg('minutes') ?? 600) * 60_000;
  rmSync(out, { recursive: true, force: true, maxRetries: 10 });
  mkdirSync(out, { recursive: true });
  // the probes of a round share a place, three at a time, as in CI; long lists go in parts, so the places stay busy
  const size = Math.max(1, Math.ceil(probes.length / (probes.length > 12 ? 6 : 1))), queue = [];
  const longFirst = [...probes].sort((a, b) => (expected[b]?.seconds ?? 10) - (expected[a]?.seconds ?? 10));
  const parts = Array.from({ length: Math.ceil(probes.length / size) }, (_, i) => longFirst.filter((_, k) => k % Math.ceil(probes.length / size) === i));
  for (let round = 1; round <= rounds; round++) {
    parts.forEach((names, i) => queue.push({ round, names, run: (cpu) => start(['tests/probe/run.mjs', `--only=${names.join(',')}`, '--jobs=3', '--patience=4', `--out=${join(out, `round-${round}-${i + 1}`)}`], cpu) }));
    for (const name of suites) queue.push({ round, names: [name], run: (cpu) => start(SUITES[name].args, cpu) });
    if (unit.length) queue.push({ round, names: ['unit'], run: (cpu) => start(['tools/unit.mjs', `--classes=${unit.join(',')}`], cpu) });
  }
  console.log(`Steady: ${[...suites, ...unit, probes.length > 12 ? `${probes.length} probes` : probes.join(', ')].filter(Boolean).join(', ')}: ${rounds} rounds, ${slots.length} at a time on ${[...new Set(sizes)].join(', ')} CPUs`);
  const failures = new Map(), started = Date.now();
  let tried = 0;
  await Promise.all(slots.map(async (cpu) => {
    for (let job = queue.shift(); job; job = queue.shift()) {
      if (job.round > 3 && Date.now() > end) break;
      tried = Math.max(tried, job.round);
      const { code, text } = await finish(job.run(cpu.slice(0, sizes[(job.round - 1) % sizes.length])));
      const log = text.replace(/\r/g, ''), named = [...log.matchAll(/^FAIL ([a-z0-9-]+) \(/gm)].map((m) => m[1]);
      if (code === 0) continue;
      for (const name of named.length ? named : job.names) {
        const file = join(out, `${name}-round-${job.round}.log`);
        writeFileSync(file, log);
        failures.set(name, [...(failures.get(name) ?? []), { round: job.round, file, why: reasons(log, name) }]);
      }
    }
  }));
  const minutes = ((Date.now() - started) / 60000).toFixed(1);
  for (const [name, list] of [...failures].sort()) console.log(`FAIL ${name}: ${list.length} of ${tried} rounds (round ${list.map((f) => f.round).join(', ')})\n${list[0].why.map((l) => '     ' + l.slice(0, 300)).join('\n')}`);
  const always = [...failures].filter(([, list]) => list.length >= tried).map(([name]) => name).sort(), sometimes = [...failures.keys()].filter((name) => !always.includes(name)).sort();
  if (always.length) console.log(`\nThese failed in every round, so it isn't luck: ${always.join(', ')}`);
  console.log(failures.size ? `\nSteady: ${failures.size} failed${sometimes.length ? `, only sometimes: ${sometimes.join(', ')}` : ''} (${minutes} minutes; artifacts/steady/)` : `\nSteady: every one passed in ${tried} rounds (${minutes} minutes)`);
  return failures.size ? 1 : 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) process.exit(await main());
