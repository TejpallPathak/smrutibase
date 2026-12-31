// The command line: random commands, arguments and flags one after the other on one data folder of each program's own
// (superusers, migrations up, down and created), then the exit code, the output and the folder. Help and usage texts
// differ by design, so only where they appear is compared. "serve" never gets as far as listening: its --http is wrong,
// and nothing beside it can be taken for a domain, which would open port 443 to the network, whatever --http says
// (tests/tools/fuzz-cli.test.mjs).
import { spawn } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join } from 'node:path';
import { exePath } from '../../lib/servers.mjs';

const kinds = ['pb', 'sb'], work = {}, program = {};
export const share = 0.1;
export const cleanup = () => { for (const k of kinds) if (work[k]) rmSync(work[k], { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); };

export async function prepare() {
  for (const k of kinds) {
    const exe = exePath(k), from = dirname(exe), w = (work[k] = mkdtempSync(join(tmpdir(), `cli-${k}-`))), bin = join(w, 'bin');
    mkdirSync(bin); mkdirSync(join(w, 'M'));
    for (const f of readdirSync(from)) if (statSync(join(from, f)).isFile() && (f === basename(exe) || (k === 'sb' && !/\.(pdb|zip|gz|dbg)$/.test(f)))) cpSync(join(from, f), join(bin, f));
    program[k] = join(bin, basename(exe));
    for (const [n, name] of [[1, 'one'], [2, 'two'], [3, 'three']]) writeFileSync(join(w, 'M', `170000000${n}_${name}.js`), `/// <reference path="../D/types.d.ts" />\nmigrate((app) => { app.save(new Collection({ name: '${name}', type: 'base', fields: [{ name: 't', type: 'text' }] })); }, (app) => { app.delete(app.findCollectionByNameOrId('${name}')); })\n`);
  }
}

// ("update" would go to the internet, so there is a proxy that nobody listens on)
function run(k, args, stdin) {
  const own = args.map((a) => a.replace(/^((?:--\w+=)?)([DMX])$/, (m, flag, name) => flag + join(work[k], name)));
  return new Promise((done) => {
    const c = spawn(program[k], ['--dev=false', ...own], { cwd: work[k], env: { ...process.env, HTTPS_PROXY: 'http://127.0.0.1:1', NO_PROXY: '' } }), out = ['', ''], timer = setTimeout(() => c.kill(), 30_000);
    c.stdout.setEncoding('utf8').on('data', (d) => { out[0] += d; }); c.stderr.setEncoding('utf8').on('data', (d) => { out[1] += d; });
    c.stdin.on('error', () => {}); c.stdin.end(stdin); c.on('close', (code) => { clearTimeout(timer); done([code, ...out]); });
  });
}
const mask = (k, s) => s.replaceAll(work[k], '<w>').replaceAll(work[k].replaceAll('\\', '\\\\'), '<w>').replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /g, '<time> ').replace(/\x1b\[\d*m/g, '')
  .replaceAll('pocketbase', '<exe>').replaceAll('smrutibase', '<exe>').replace(/\b[ps]b_(data|hooks|migrations|public)\b/g, '<$1>').replaceAll('\r\n', '\n').replace(/ version \S+\n$/, ' version <version>\n')
  .replace(/^Usage:[\s\S]*?\n\n(?=<time> )/, '<usage text>\n').replace(/\b\d{8}\b/g, '<code>').replace(/\b1[789]\d{8}(?=_)/g, '<now>');

const mails = ['a@example.com', 'b@example.com', 'A@EXAMPLE.COM', 'bad', '', ' a@example.com', 'x@y', 'ü@example.com', '"q"@example.com', '-a@example.com'];
const words = ['Password-123', 'Password-456', 'short', '', 'pässwörd-123', 'a b c d e f g', '-Password-1', 'x'.repeat(72), 'x'.repeat(73)];
/** Random flags. After "serve" each has its value behind "=", so that none can take the next argument. */
function flags(r, joined) {
  const known = [['automigrate', ['true', 'false', '0', 'T', 'maybe', '']], ['hooksWatch', ['false', 'FALSE', 'x']], ['indexFallback', ['1', 'no']], ['queryTimeout', ['5', '-1', '0x10', '1_0', 'abc', '99999999999999999999', ' 5']], ['hooksPool', ['1', '3', '1.5', '']], ['encryptionEnv', ['', 'NOT_SET']], ['hooksDir', ['X']], ['publicDir', ['X']]];
  const out = [];
  for (let n = r.pick([0, 0, 1, 1, 2]); n > 0; n--) {
    const [name, values] = r.pick(known), v = r.pick(values);
    out.push(...r.of([5, () => [`--${name}=${v}`]], [joined ? 0 : 2, () => [`--${name}`, v]], [1, () => [`--${name}`.slice(0, 3 + r.int(6)) + (joined ? '=1' : '')]], [0.5, () => [r.pick(['--nope', '--nope=1', '-x', '-xh', '-x=1', '---dir', '--=1', '--=', '-'])]], [0.4, () => [r.pick(['-h', '--help', '--help=false', '-v', '--version', '-hv', '--version=x'])]]));
  }
  return joined ? out.filter((f) => f !== '-') : out; // alone, it is an argument
}
export function commandLine(r) {
  const base = ['--dir=D', '--migrationsDir=M'], stdin = r.pick(['', 'y\n', 'n\n', 'Y\n', 'yes\n', '\n', 'x\n']);
  const kind = r.of([5, 'superuser'], [4, 'migrate'], [1, 'serve'], [1, 'odd']);
  if (kind === 'serve') return [[...base, ...flags(r, true), 'serve', `--http=${r.pick(['127.0.0.1:99999', 'localhost', 'a:b:c', '127.0.0.1:nope', '[::1', '127.0.0.1:-1', '127.0.0.1:65536'])}`, ...flags(r, true)], ''];
  let args;
  if (kind === 'superuser') {
    const sub = r.pick(['create', 'create', 'upsert', 'update', 'delete', 'otp', 'ips', 'list', '', 'Create']);
    args = ['superuser', sub, ...(sub === 'ips' ? r.some(['127.0.0.1', '10.0.0.0/8', '::1', 'bad', '', '1.2.3', '10.0.0.1/33'], 2) : [r.pick(mails), ...(/delete|otp/.test(sub) && r.chance(0.8) ? [] : [r.pick(words)])])];
    if (r.chance(0.12)) args = args.slice(0, 1 + r.int(3)); if (r.chance(0.08)) args.push('more');
  } else if (kind === 'migrate') args = ['migrate', ...r.of([4, () => ['up']], [4, () => ['down', ...r.pick([[], ['1'], ['2'], ['0'], ['x'], ['-1'], ['3'], ['1', '2'], ['01'], ['1.5']])]], [1, () => ['history-sync']], [1, () => ['create', ...r.pick([['a b'], ['Ünï'], [''], ['x/y'], [], ['CamelCase'], ['a', 'b']])]], [0.6, () => ['collections']], [1, () => []], [1, () => [r.pick(['nope', 'UP', 'dwn'])]])];
  else args = r.some(['migrat', 'supersuer', 'help', '', 'x', 'completion', 'bash', '--', 'superuser', 'super', 'version', 'Migrate', 'update2'], 3).filter((x) => x !== 'help' || true);
  const extra = flags(r, false), at = r.int(args.length + 1);
  return [r.chance(0.7) ? [...base, ...args.slice(0, at), ...extra, ...args.slice(at)] : [...args.slice(0, at), ...extra, ...args.slice(at), ...base], stdin];
}
export async function step(p, r) {
  const [args, stdin] = commandLine(r);
  // PocketBase's own first migrations can be reverted too, so that there are always enough of the app's
  if (args.includes('down')) await Promise.all(kinds.map((k) => run(k, ['--dir=D', '--migrationsDir=M', 'migrate', 'up'], '')));
  const out = await Promise.all(kinds.map((k) => run(k, args, stdin))); p.count++;
  const [a, b] = out.map(([code, o, e], i) => { const k = kinds[i]; return `${String(code).padStart(3)} ${/Usage:/.test(o) || /shell/.test(o) ? 'help text' : JSON.stringify(mask(k, o))} ${JSON.stringify(mask(k, e))} ${readdirSync(join(work[k], 'M')).map((f) => mask(k, f).replace(/^\d+/, (n) => (n.length === 10 && n > '1750000000' ? '<now>' : n))).sort().join(',')} ${[...readdirSync(work[k]), ...readdirSync(join(work[k], 'bin'))].map((f) => mask(k, f)).filter((f) => /^(D|X|<\w+>)$/.test(f)).sort().join(',')}`; });
  if (/Fetching release/.test(a) && /Fetching release/.test(b)) return;
  if (a !== b) p.differs(`${JSON.stringify(args)} ${JSON.stringify(stdin)}`, a, b, {});
}
