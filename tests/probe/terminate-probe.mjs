// Probe: OnTerminate and OnBootstrapClear, with the hooks suite's handlers (tests/hooks/pb_hooks for PocketBase, the
// C# host tests/hooks/host for SmrutiBase). Those handlers write the order they ran in to the file named by
// HOOKS_TERMINATE_FILE. Cases: a command that ends by itself (superuser create), a failing command (superuser create
// with a taken email), an unknown command, no command, the help and version flags (which never open the data folder),
// and a running server stopped the way a user stops it: Ctrl+C and Ctrl+Break on Windows (tests/lib/ctrl-c.cs starts
// the server in a hidden console of its own and sends the event), SIGINT and SIGTERM elsewhere. Prints one line per
// case; run it with pb and sb and diff the outputs.
// Usage: node tests/probe/terminate-probe.mjs [pb|sb]
// Expected differences: none (63 lines, Windows; the Linux and macOS cases are SIGINT and SIGTERM).
import { spawn, spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { exePath, freePort, root } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const win = process.platform === 'win32';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const line = (label, value) => console.log(`${label}: ${typeof value === 'string' ? value : JSON.stringify(value)}`);

let exe = exePath(kind);
if (kind === 'sb') {
  const build = spawnSync('dotnet', ['build', join(root, 'tests', 'hooks', 'host'), '-c', 'Release', '-v', 'q', '-nologo'], { encoding: 'utf8' });
  if (build.status !== 0) throw new Error(`building tests/hooks/host failed:\n${build.stdout}${build.stderr}`);
  exe = join(root, 'tests', 'hooks', 'host', 'bin', 'Release', 'net11.0', 'hookshost' + (win ? '.exe' : ''));
}
const hooksArgs = kind === 'pb' ? [`--hooksDir=${join(root, 'tests', 'hooks', 'pb_hooks')}`] : [];
const dataDir = mkdtempSync(join(tmpdir(), `${kind}-terminate-`));
const file = join(tmpdir(), `terminate-probe-${kind}-${process.pid}.txt`);
const notes = () => {
  const text = existsSync(file) ? readFileSync(file, 'utf8') : 'no file (the handler stopped at e.next(), which threw the error of the command)';
  rmSync(file, { force: true });
  return text;
};
const env = { ...process.env, HOOKS_TERMINATE_FILE: file };
const alive = (pid) => {
  try { process.kill(pid, 0); return true; } catch { return false; }
};

try {
  rmSync(file, { force: true });
  const password = 'p' + Math.random().toString(36).slice(2) + 'Aa1';
  const su = spawnSync(exe, ['superuser', 'create', 'admin@example.test', password, `--dir=${dataDir}`, ...hooksArgs], { encoding: 'utf8', env });
  line('superuser create: exit code', su.status);
  line('superuser create: the hooks', notes());

  const taken = spawnSync(exe, ['superuser', 'create', 'admin@example.test', password, `--dir=${dataDir}`, ...hooksArgs], { encoding: 'utf8', env });
  line('superuser create, taken email: exit code', taken.status);
  line('superuser create, taken email: stderr', taken.stderr.replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /, '<time> ').trim());
  line('superuser create, taken email: the hooks', notes());

  const unknown = spawnSync(exe, ['nope', `--dir=${dataDir}`, ...hooksArgs], { encoding: 'utf8', env });
  line('unknown command: exit code', unknown.status);
  line('unknown command: stderr', unknown.stderr.replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /, '<time> ').replace(/"(pocketbase|hookshost)(\.exe)?"/, '"<exe>"').trim());
  line('unknown command: the hooks', notes());

  // No command: the bootstrap runs, then the usage is printed. The help and version flags skip the bootstrap
  // (PocketBase's skipBootstrap), so the data folder is never created. PocketBase loads pb_hooks in OnBootstrap, so it has
  // no OnTerminate handler in those cases while the C# host has one: their hooks lines are left out.
  const mask = (s) => s.replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /, '<time> ').replace(/"(pocketbase|hookshost)(\.exe)?"/, '"<exe>"')
    .replace(/^(pocketbase|hookshost)(\.exe)? version \S+/, '<exe> version <version>').trim();
  const flagCases = [
    ['no command', []],
    ['--help', ['--help']],
    ['-h', ['-h']],
    ['serve --help', ['serve', '--help']],
    ['superuser create --help', ['superuser', 'create', '--help']],
    ['--help before an unknown word', ['--help', 'nope']],
    ['unknown command --help', ['nope', '--help']],
    ['--version', ['--version']],
    ['-v', ['-v']],
    ['--version before serve', ['--version', 'serve']],
    ['serve --version', ['serve', '--version']],
    ['serve -v', ['serve', '-v']],
  ];
  for (const [label, args] of flagCases) {
    const dir = join(dataDir, 'flags-' + label.replace(/\W+/g, '-'));
    const r = spawnSync(exe, [...args, `--dir=${dir}`, ...hooksArgs], { encoding: 'utf8', env });
    line(`${label}: exit code`, r.status);
    line(`${label}: data folder created`, existsSync(dir));
    if (/version|-v/.test(label)) line(`${label}: stdout`, mask(r.stdout));
    else line(`${label}: printed the usage`, r.stdout.includes('Usage:'));
    line(`${label}: stderr`, mask(r.stderr));
    const hooks = notes();
    if (label === 'no command') line(`${label}: the hooks`, hooks);
  }

  // dotnet keeps a single file's build state by the file's path, and the probe runs on both servers at the same time:
  // each builds a copy of its own.
  const helper = join(dataDir, 'ctrl-c', `ctrl-c-${process.pid}.dll`);
  if (win) {
    const copy = join(dataDir, `ctrl-c-${process.pid}.cs`);
    copyFileSync(join(root, 'tests', 'lib', 'ctrl-c.cs'), copy);
    const build = spawnSync('dotnet', ['build', copy, '-o', join(dataDir, 'ctrl-c'), '-v', 'q', '-nologo'], { encoding: 'utf8' });
    const states = join(tmpdir(), 'dotnet', 'runfile');
    for (const d of existsSync(states) ? readdirSync(states) : []) {
      if (d.startsWith(`ctrl-c-${process.pid}-`)) rmSync(join(states, d), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
    }
    if (build.status !== 0) throw new Error(`building ctrl-c.cs failed:\n${build.stdout}${build.stderr}`);
  }
  for (const sig of win ? ['Ctrl+C', 'Ctrl+Break'] : ['SIGINT', 'SIGTERM']) {
    const port = await freePort();
    const args = ['serve', `--http=127.0.0.1:${port}`, `--dir=${dataDir}`, '--dev=false', '--automigrate=false', ...hooksArgs];
    let pid;
    let exited;
    if (win) {
      // A hidden console of its own, so that the event reaches only the server.
      const start = spawnSync('dotnet', [helper, 'start', exe, ...args], { encoding: 'utf8', env });
      pid = Number(start.stdout.trim());
      if (start.status !== 0 || !pid) throw new Error(`ctrl-c.cs start failed: ${start.stdout}${start.stderr}`);
    } else {
      const proc = spawn(exe, args, { stdio: 'ignore', env });
      pid = proc.pid;
      exited = new Promise((r) => proc.once('exit', (code, signal) => r({ code, signal })));
    }
    let healthy = false;
    for (let i = 0; i < 400 && !healthy; i++) {
      try { healthy = (await fetch(`http://127.0.0.1:${port}/api/health`)).ok; } catch { await sleep(25); }
    }
    line(`serve, ${sig}: started`, healthy);
    if (win) {
      const send = spawnSync('dotnet', [helper, 'send', String(pid), sig === 'Ctrl+C' ? 'c' : 'break'], { encoding: 'utf8' });
      if (send.status !== 0) {
        if (alive(pid)) process.kill(pid);
        throw new Error(`ctrl-c.cs send failed (exit ${send.status}): ${send.stdout}${send.stderr}`);
      }
    } else {
      process.kill(pid, sig);
    }
    let gone = false;
    for (let i = 0; i < 200 && !gone; i++) {
      gone = !alive(pid);
      if (!gone) await sleep(25);
    }
    line(`serve, ${sig}: exited within 5 s`, gone);
    if (exited && gone) line(`serve, ${sig}: exit`, await exited);
    if (!gone) process.kill(pid);
    line(`serve, ${sig}: the hooks`, notes());
  }
} finally {
  for (let i = 0; i < 20; i++) {
    try { rmSync(dataDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await sleep(100); }
  }
  rmSync(file, { force: true });
}
