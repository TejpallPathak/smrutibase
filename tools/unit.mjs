// Runs some classes of the unit tests with their built program, and stops it when it hangs: a test that waits for
// something that never comes would otherwise hold a job until its time limit. For the repeated runs (tools/steady.mjs);
// `dotnet test --project tests/unit -c Release` runs them all.
// Usage: node tools/unit.mjs --classes=BackupZipTests,GoOsTests [--limit=120]   (build first: dotnet build tests/unit -c Release)
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const exe = join(root, 'tests', 'unit', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'SmrutiBase.Tests.exe' : 'SmrutiBase.Tests');
if (!existsSync(exe)) throw new Error(`${exe} is missing: dotnet build tests/unit -c Release`);
const classes = arg('classes').split(','), limit = Number(arg('limit') ?? 120), started = Date.now();

const program = spawn(exe, classes.flatMap((c) => ['-class', `*.${c}`]), { stdio: ['ignore', 'pipe', 'pipe'] });
let text = '', hangs = false;
for (const s of [program.stdout, program.stderr]) s.setEncoding('utf8').on('data', (d) => { text += d; });
const timer = setTimeout(() => { hangs = true; program.kill('SIGKILL'); }, limit * 1000);
const code = await new Promise((done) => program.on('close', done));
clearTimeout(timer);
const seconds = Math.round((Date.now() - started) / 1000), total = Number(/Total: (\d+)/.exec(text)?.[1] ?? 0);
if (code === 0 && total > 0) console.log(`ok   unit (${seconds} s) ${total} tests of ${classes.join(', ')}`);
else {
  const lines = text.split(/\r?\n/), at = lines.findIndex((l) => /\[FAIL\]/.test(l));
  console.log(`FAIL unit (${seconds} s)`);
  console.log((hangs ? [`   stopped after ${limit} s: a test of ${classes.join(', ')} hangs`] : total === 0 ? [`   no test ran (exit code ${code})`, ...lines.slice(0, 5)] : lines.slice(at, at + 10)).join('\n'));
  process.exitCode = 1;
}
