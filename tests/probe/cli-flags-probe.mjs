// Probe: how the command line reads flags and finds commands (PocketBase's cobra and pflag): "--name value" and
// "--name=value", bool flags, "--" ending the flags, unknown flags and shorthands (a negative "migrate down" count is
// one), a flag without its value, bad bool, int and list (--origins) values, the help and version flags, unknown
// commands and their "Did you mean this?" suggestions, and listen addresses that serve refuses before listening. Each
// case runs from a copy of the program in a new temporary folder (a missing --dir would open the default data folder
// beside the program), and prints the exit code, the output (dates, versions, folders and usage texts masked) and
// which data folders exist afterwards. Every case starts with --dev=false: PocketBase turns --dev on by itself under
// temporary folders. Help and usage texts differ by design (other flag descriptions), so
// only where they appear is compared.
// Usage: node tests/probe/cli-flags-probe.mjs [pb|sb]
// Expected differences: none (Windows x64).
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join } from 'node:path';
import { exePath } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const exe = exePath(kind);
const ext = process.platform === 'win32' ? '.exe' : '';

const create = ['superuser', 'create', 'a@example.test', 'Password-123', '--dir=D'];
// [label, args (D = the data folder, M = an empty migrations folder), stdin, commands to run before it]
const cases = [
  ['migrate up, --dir with a space', ['migrate', 'up', '--dir', 'D', '--migrationsDir', 'M']],
  ['--dir with a space before the command', ['--dir', 'D', 'migrate', '--migrationsDir=M']],
  ['unknown flag', ['migrate', 'up', '--nope', '--dir=D', '--migrationsDir=M']],
  ['unknown flag with a value', ['migrate', 'up', '--nope=1', '--dir=D', '--migrationsDir=M']],
  ['unknown shorthand', ['migrate', 'up', '-x', '--dir=D', '--migrationsDir=M']],
  ['two shorthands', ['migrate', 'up', '-hx', '--dir=D', '--migrationsDir=M']],
  ['negative down count', ['migrate', 'down', '-1', '--dir=D', '--migrationsDir=M'], 'n\n'],
  ['down -0', ['migrate', 'down', '-0', '--dir=D', '--migrationsDir=M'], 'n\n'],
  ['-- ends the flags', ['migrate', '--dir=D', '--migrationsDir=M', '--', 'up', '--nope']],
  ['single dash is an argument', ['migrate', 'down', '-', '--dir=D', '--migrationsDir=M'], 'n\n'],
  ['flag without its value', ['migrate', 'up', '--migrationsDir=M', '--dir']],
  ['bool flag alone', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--automigrate']],
  ['bool flag with a bad value', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--automigrate=maybe']],
  ['bool flag with 0 and TRUE', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--automigrate=0', '--hooksWatch=TRUE']],
  ['bool flag does not take the next argument', ['migrate', '--hooksWatch', 'up', '--dir=D', '--migrationsDir=M']],
  ['int flag with a bad value', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--queryTimeout=abc']],
  ['int flag', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--queryTimeout', '5']],
  ['other known flags', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--hooksDir', 'M', '--hooksWatch=false', '--hooksPool=5', '--publicDir', 'M', '--indexFallback=false', '--encryptionEnv', 'X']],
  ['serve flag on migrate', ['migrate', 'up', '--dir=D', '--migrationsDir=M', '--http=127.0.0.1:1']],
  ['serve without the value of --http', ['serve', '--dir=D', '--http']],
  ['superuser with an unknown flag', ['superuser', 'create', 'a@example.test', 'Password-123', '--dir=D', '--nope']],
  ['superuser with --dir after a space', ['superuser', 'create', 'b@example.test', 'Password-123', '--dir', 'D']],
  ['root unknown flag', ['--nope', '--dir=D']],
  ['root unknown shorthand', ['-x', '--dir=D']],
  ['version shorthand on a command', ['migrate', '-v', '--dir=D']],
  ['repeated flag keeps the last', ['migrate', 'up', '--dir=X', '--dir=D', '--migrationsDir=M']],
  ['flag given twice with a space', ['migrate', 'up', '--dir', 'X', '--dir', 'D', '--migrationsDir=M']],
  ['root flag without its value (usage on stderr)', ['--dir']],
  ['root flag with a bad value', ['--queryTimeout=abc', '--dir=D']],
  ['superuser with an unknown flag (usage on stderr)', ['superuser', '--nope', '--dir=D']],
  ['superuser flag without its value', ['superuser', '--dir']],
  ['unknown superuser command', ['superuser', 'nope', '--dir=D']],
  ['superuser help', ['superuser', 'x', '--dir=D', '-h']],
  ['suggestions by prefix', ['s', '--dir=D']],
  ['suggestion by distance', ['serv', '--dir=D']],
  ['suggestion ignoring case', ['Serve', '--dir=D']],
  ['suggestion for migrate', ['migrat', '--dir=D']],
  ['no help command', ['help', '--dir=D']],
  ['-h first takes the next argument', ['-h', 'serve', '--dir=D']],
  ['version flag', ['--dir=D', '--version']],
  ['version shorthand', ['--dir=D', '-v']],
  ['version and help shorthands together', ['--dir=D', '-vh']],
  ['version flag set to false', ['--dir=D', '--version=false']],
  ['help flag set to false', ['--dir=D', '--help=false']],
  ['help flag with a bad value', ['migrate', '--dir=D', '-h=maybe']],
  ['unknown shorthand with a value', ['--dir=D', 'migrate', '-x=1']],
  ['empty argument before the command', ['', 'migrate', '--dir=D']],
  ['bad --origins list', ['serve', '--origins=a"b', '--dir=D']],
  ['unclosed quote in --origins', ['serve', '--origins', '"a,b', '--dir=D']],
  ['--http without a port', ['serve', '--dir=D', '--http=localhost']],
  ['--http with too many colons', ['serve', '--dir=D', '--http=a:b:c']],
  ['--http with a bad port', ['serve', '--dir=D', '--http=127.0.0.1:99999']],
  ['--http with an unknown service', ['serve', '--dir=D', '--http=127.0.0.1:nope']],
  ['--http with an unclosed bracket', ['serve', '--dir=D', '--http=[::1']],
  // on a folder with a superuser (the commands of the last list run first)
  ['upsert with an empty password', ['superuser', 'upsert', 'a@example.test', '', '--dir=D'], '', [create]],
  ['update with an empty password', ['superuser', 'update', 'a@example.test', '', '--dir=D'], '', [create]],
  ['update with a long password', ['superuser', 'update', 'a@example.test', 'x'.repeat(73), '--dir=D'], '', [create]],
  ['ips with an empty address', ['superuser', 'ips', '10.0.0.0/8', '', 'x', '--dir=D'], '', [create]],
];

for (const [label, args, stdin = '', before = []] of cases) {
  const work = mkdtempSync(join(tmpdir(), `flags-${kind}-`));
  try {
    const bin = join(work, 'bin');
    mkdirSync(bin);
    // The program and the files beside it (SmrutiBase's SQLite library on Windows).
    for (const f of readdirSync(dirname(exe))) {
      const p = join(dirname(exe), f);
      if (statSync(p).isFile() && (f === basename(exe) || /\.(dll|so|dylib)$/.test(f))) copyFileSync(p, join(bin, f));
    }
    const program = join(bin, (kind === 'pb' ? 'pocketbase' : 'smrutibase') + ext);
    if (!existsSync(program)) copyFileSync(exe, program);
    mkdirSync(join(work, 'M'));
    const full = (list) => list.map((a) => a.replace(/^(--\w+=)?D$/, (m, p) => (p ?? '') + join(work, 'D')).replace(/^(--\w+=)?M$/, (m, p) => (p ?? '') + join(work, 'M'))
      .replace(/^(--\w+=)?X$/, (m, p) => (p ?? '') + join(work, 'X')));
    // PocketBase turns --dev on by itself under temporary folders (its SQL log would fill the output).
    for (const first of before) spawnSync(program, ['--dev=false', ...full(first)], { cwd: work });
    const r = spawnSync(program, ['--dev=false', ...full(args)], { input: stdin, encoding: 'utf8', timeout: 60_000, cwd: work });
    const mask = (s) => (s ?? '').replaceAll(work, '<w>').replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /g, '<time> ')
      .replaceAll('pocketbase', '<exe>').replaceAll('smrutibase', '<exe>').replaceAll('\r\n', '\n')
      .replace(/ version \S+\n$/, ' version <version>\n').replace(/^Usage:[\s\S]*?\n\n(?=<time> )/, '<usage text>\n');
    // The default data folder: beside the program, or (PocketBase, when the program is under the temporary folder,
    // which it takes for "go run") in the working folder.
    const folders = ['D', 'X', 'pb_data', 'sb_data', join('bin', 'pb_data'), join('bin', 'sb_data')].filter((f) => existsSync(join(work, f)))
      .map((f) => (/[ps]b_data$/.test(f) ? '<default data>' : f));
    // Help texts differ by design (other flags and commands); only their exit code is compared.
    const help = /Usage:/.test(r.stdout ?? '');
    console.log(`${label}: exit ${r.status}; folders ${JSON.stringify(folders)}; ${help ? 'help text' : `stdout ${JSON.stringify(mask(r.stdout))}`}; stderr ${JSON.stringify(mask(r.stderr))}`);
  } finally {
    rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}
