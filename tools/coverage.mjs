// Which code no test reaches (TASKS T4). Run by hand, on Windows; it takes about four minutes:
//
//   node tools/coverage.mjs [--only=probes,compat] [--report] [--file=Backups] [--min=6]
//
// It builds the server, the C# test hosts and the unit tests without Native AOT, has Microsoft's dotnet-coverage count the
// lines of SmrutiBase.Core and SmrutiBase.Jsvm that run, and runs the suites on those builds: the probes (without those that
// measure time or memory), compat, the hooks suites, migrations, HTTPS, the skill, the admin UI and the unit tests. Then it lists
// the files with the most lines that nothing reached, and the methods. --only runs some of the suites (their names are below),
// --report only reads the last run again, --file=<text> lists every method with unreached lines in the files whose path has
// that text, --min leaves out methods with fewer such lines (6).
//
// What it says and what it doesn't: a line that no test reaches is untested; a line that ran may still give a wrong answer
// that nobody compares. A step that fails here is printed but doesn't stop the run: these builds are slower than the real
// server, and not one file (the probe cli-flags copies the program alone, so it always fails here). Code for another
// system counts as not reached.
//
// Everything is in artifacts/coverage/ (untested.txt has the whole list). The tool is installed there from nuget.org and is
// never part of the product.
import { spawn, spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const out = join(root, 'artifacts', 'coverage');
const xml = join(out, 'coverage.xml');

/**
 * Reads a Cobertura report: for each file (from src/ on) its lines and whether one of the builds reached them, and its
 * methods. The compiler's own methods count for the one they were written in: `<SaveAsync>d__7.MoveNext()` and
 * `<Save>b__0()` are SaveAsync and Save.
 */
export function readCoverage(text) {
  const files = new Map();
  let file, type, method;
  for (const [, tag, attributes] of text.matchAll(/<(class|method|line|\/methods)\b([^>]*)>/g)) {
    const get = (name) => new RegExp(`(?:^|\\s)${name}="([^"]*)"`).exec(attributes)?.[1].replaceAll('&lt;', '<').replaceAll('&gt;', '>').replaceAll('&amp;', '&');
    if (tag === '/methods') {
      method = null; // the class's own list of its lines follows
    } else if (tag === 'class') {
      const path = get('filename').replaceAll('\\', '/');
      const at = path.lastIndexOf('/src/');
      const name = at >= 0 ? path.slice(at + 1) : path;
      file = /(^|\/)obj\//.test(name) ? null : files.get(name) ?? files.set(name, { lines: new Map(), methods: new Map() }).get(name);
      type = get('name');
      method = null;
    } else if (!file) {
      continue;
    } else if (tag === 'method') {
      const written = /<([\w.]+)>[bdg]__/.exec(`${type}.${get('name')}`)?.[1] ?? get('name');
      const owner = type.replace(/[.+/]<.*$/, '').split(/[.+/]/).pop();
      const label = `${owner}.${written}`;
      method = file.methods.get(label) ?? file.methods.set(label, new Set()).get(label);
    } else {
      const number = Number(get('number'));
      file.lines.set(number, (file.lines.get(number) ?? false) || Number(get('hits')) > 0);
      method?.add(number);
    }
  }
  return files;
}

/** The lists: files by unreached lines, and the methods with at least `min` of them, those that never ran first. */
export function untested(files, { min = 6, file = '' } = {}) {
  let lines = 0, reached = 0;
  const byFile = [], methods = [];
  for (const [path, f] of files) {
    const missed = [...f.lines.values()].filter((hit) => !hit).length;
    lines += f.lines.size;
    reached += f.lines.size - missed;
    if (missed) byFile.push({ path, missed, lines: f.lines.size });
    if (file && !path.toLowerCase().includes(file.toLowerCase())) continue;
    for (const [name, numbers] of f.methods) {
      const left = [...numbers].filter((n) => !f.lines.get(n)).sort((a, b) => a - b);
      if (left.length >= min) methods.push({ path, name, missed: left.length, lines: numbers.size, from: left[0], to: left.at(-1) });
    }
  }
  byFile.sort((a, b) => b.missed - a.missed || (a.path < b.path ? -1 : 1));
  methods.sort((a, b) => (b.missed === b.lines) - (a.missed === a.lines) || b.missed - a.missed || (a.path < b.path ? -1 : 1));
  return { lines, reached, byFile, methods };
}

function report({ min, file }) {
  const files = readCoverage(readFileSync(xml, 'utf8'));
  const all = untested(files, { min, file });
  const method = (m) => `${String(m.missed).padStart(5)} of ${String(m.lines).padStart(4)}  ${m.name}  ${m.path}:${m.from}${m.to === m.from ? '' : `-${m.to}`}`;
  const never = all.methods.filter((m) => m.missed === m.lines), partly = all.methods.filter((m) => m.missed < m.lines);
  const text = [
    `${all.reached} of ${all.lines} lines reached (${((100 * all.reached) / all.lines).toFixed(1)}%)`,
    '', 'Lines not reached, by file:', ...all.byFile.map((f) => `${String(f.missed).padStart(5)} of ${String(f.lines).padStart(4)}  ${f.path}`),
    '', `Methods that never ran (${min} lines or more):`, ...never.map(method),
    '', `Methods with ${min} or more lines that never ran:`, ...partly.map(method),
  ];
  writeFileSync(join(out, 'untested.txt'), text.join('\n') + '\n');
  const show = (title, rows, n) => console.log(`\n${title}\n${rows.slice(0, n).join('\n')}${rows.length > n ? `\n      ... and ${rows.length - n} more` : ''}`);
  console.log(text[0]);
  if (!file) show('Lines not reached, by file:', all.byFile.map((f) => `${String(f.missed).padStart(5)} of ${String(f.lines).padStart(4)}  ${f.path}`), 25);
  show(`Methods that never ran${file ? ` in *${file}*` : ''} (${min} lines or more):`, never.map(method), file ? 1000 : 30);
  show(`Methods with ${min} or more lines that never ran${file ? ` in *${file}*` : ''}:`, partly.map(method), file ? 1000 : 30);
  console.log('\nThe whole list: artifacts/coverage/untested.txt');
}

const run = (cmd, args, options = {}) => {
  const r = spawnSync(cmd, args, { cwd: root, encoding: 'utf8', ...options });
  if (r.status !== 0) throw new Error(`${cmd} ${args.slice(0, 3).join(' ')} failed:\n${((r.stdout ?? '') + (r.stderr ?? '')).slice(-3000)}${r.error?.message ?? ''}`);
  return r.stdout;
};

// The engine as quickjs.dll, from the static library: without Native AOT .NET loads it by name. It exports what the binding calls.
function buildEngine() {
  const library = run(process.execPath, [join(root, 'tools', 'build-quickjs.mjs'), '--rid=win-x64']).trim().split(/\r?\n/).at(-1);
  const native = readFileSync(join(root, 'src', 'SmrutiBase.Jsvm', 'QuickJs', 'Native.cs'), 'utf8');
  const names = new Set([...native.matchAll(/LibraryImport\(Lib(?:, EntryPoint = "(\w+)")?[^\]]*\)\][^(;]*?(\w+)\(/g)].map((m) => m[1] ?? m[2]));
  writeFileSync(join(out, 'quickjs.def'), `LIBRARY quickjs\r\nEXPORTS\r\n${[...names].map((n) => `  ${n}\r\n`).join('')}`);
  const vswhere = join(process.env['ProgramFiles(x86)'], 'Microsoft Visual Studio', 'Installer', 'vswhere.exe');
  const vs = run(vswhere, ['-latest', '-products', '*', '-requires', 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64', '-property', 'installationPath']).trim();
  writeFileSync(join(out, 'engine.cmd'), ['@echo off', `set "PATH=%PATH%;${dirname(vswhere)}"`, `call "${join(vs, 'VC', 'Auxiliary', 'Build', 'vcvarsall.bat')}" x64 >nul || exit /b 1`,
    `link /nologo /DLL /OUT:quickjs.dll /DEF:quickjs.def "${library}" msvcrt.lib vcruntime.lib ucrt.lib kernel32.lib || exit /b 1`, ''].join('\r\n'));
  const link = spawnSync('cmd.exe', ['/d', '/s', '/c', `""${join(out, 'engine.cmd')}""`], { cwd: out, encoding: 'utf8', windowsVerbatimArguments: true });
  if (link.status !== 0) throw new Error(`linking quickjs.dll failed:\n${link.stdout}${link.stderr}`);
}

async function measure(only) {
  if (process.platform !== 'win32' || process.arch !== 'x64') throw new Error('tools/coverage.mjs runs on Windows x64 only: it links the engine as a DLL with MSVC');
  rmSync(out, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  const runs = join(out, 'run');
  mkdirSync(runs, { recursive: true });
  console.log('Building without Native AOT...');
  run('dotnet', ['tool', 'install', 'dotnet-coverage', '--tool-path', join(out, 'tool')]);
  const tool = join(out, 'tool', 'dotnet-coverage.exe');
  buildEngine();
  // the programs, each in a folder of its own; all have the same two libraries (Debug, so that every line keeps its place)
  run('dotnet', ['publish', 'src/SmrutiBase.Server', '-c', 'Debug', '-r', 'win-x64', '-p:PublishAot=false', '-p:SmrutiBaseStaticSqlite=false', '--self-contained', 'false', '-o', join(runs, 'smrutibase')]);
  for (const [project, name] of [['tests/hooks/host', 'hookshost'], ['tests/migrations/host', 'migrationshost'], ['tests/hookorder', 'hookorder'], ['tests/unit', 'unit']]) {
    run('dotnet', ['build', project, '-c', 'Debug', '-v', 'q', '-nologo']);
    cpSync(join(root, project, 'bin', 'Debug', 'net11.0'), join(runs, name), { recursive: true });
  }

  const session = `smrutibase-${process.pid}`;
  const collector = spawn(tool, ['collect', '--session-id', session, '--server-mode', '--output-format', 'cobertura', '--output', xml], { stdio: ['ignore', 'pipe', 'pipe'] });
  const ended = new Promise((done) => collector.once('exit', done));
  await new Promise((ready) => collector.stdout.once('data', ready));
  try {
    for (const library of ['SmrutiBase.Core', 'SmrutiBase.Jsvm']) {
      const plain = join(out, `${library}.dll`);
      for (const name of ['smrutibase', 'hookshost', 'migrationshost', 'hookorder', 'unit']) {
        const dll = join(runs, name, `${library}.dll`);
        if (!existsSync(dll)) continue;
        cpSync(dll, plain);
        cpSync(join(runs, name, `${library}.pdb`), join(out, `${library}.pdb`));
        run(tool, ['instrument', '--session-id', session, '--output', dll, plain]);
      }
    }
    for (const name of ['smrutibase', 'unit']) cpSync(join(out, 'quickjs.dll'), join(runs, name, 'quickjs.dll'));

    // hooks need the 16 MB stacks that the real server's threads have (src/SmrutiBase.Jsvm/build/SmrutiBase.Jsvm.targets)
    const config = join(runs, 'smrutibase', 'smrutibase.runtimeconfig.json');
    const settings = JSON.parse(readFileSync(config, 'utf8'));
    settings.runtimeOptions.configProperties = { ...settings.runtimeOptions.configProperties, 'System.Threading.DefaultStackSize': 16 << 20 };
    writeFileSync(config, JSON.stringify(settings, null, 2));

    const env = { ...process.env, SMRUTIBASE_EXE: join(runs, 'smrutibase', 'smrutibase.exe'), TEST_HOSTS: runs };
    const step = (name, cmd, ...args) => new Promise((done) => {
      if (only && !only.includes(name)) return done();
      const start = performance.now();
      let text = '';
      const p = spawn(cmd, args, { cwd: root, env, stdio: ['ignore', 'pipe', 'pipe'] });
      for (const s of [p.stdout, p.stderr]) s.setEncoding('utf8').on('data', (d) => (text += d));
      p.once('close', (code) => {
        writeFileSync(join(out, `${name}.log`), text);
        console.log(`${code === 0 ? 'ran   ' : 'failed'}  ${name} (${((performance.now() - start) / 1000).toFixed(0)} s)${code === 0 ? '' : `: artifacts/coverage/${name}.log`}`);
        done();
      });
    });
    const node = (name, ...args) => step(name, process.execPath, ...args);
    console.log('Running the suites...');
    await Promise.all([
      node('probes', 'tests/probe/run.mjs', '--alone=no'),
      node('compat', 'tests/compat/compat.mjs').then(() => node('admin', 'tests/admin/admin.mjs', '--runs=1')),
      node('jshooks', 'tests/jshooks/jshooks.mjs').then(() => node('migrations', 'tests/migrations/migrations.mjs')).then(() => node('fuzz', 'tests/fuzz/fuzz.mjs', '--count=200')),
      node('hooks', 'tests/hooks/hooks.mjs').then(() => node('skill', 'tests/skill/skill.mjs')).then(() => node('https', 'tests/https/https.mjs')),
      step('unit', join(runs, 'unit', 'SmrutiBase.Tests.exe')),
    ]);
  } finally {
    spawnSync(tool, ['shutdown', session], { encoding: 'utf8', timeout: 60_000 });
    await Promise.race([ended, new Promise((done) => setTimeout(done, 60_000).unref())]);
    if (collector.exitCode === null) collector.kill();
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const args = Object.fromEntries(process.argv.slice(2).map((a) => a.replace(/^--/, '').split('=')));
  if (!('report' in args)) await measure(args.only?.split(','));
  report({ min: Number(args.min ?? 6), file: args.file ?? '' });
  process.exit(0);
}
