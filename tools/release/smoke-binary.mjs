// Checks one built smrutibase binary before it is shipped: its --version, then the 15-step smoke test
// (tests/smoke/smoke.mjs) against `serve` on a throwaway data folder, and a JavaScript hooks route that tries what
// depends on the platform (tests/smoke/hooks/). Used by the release workflow on every platform.
// Usage: node tools/release/smoke-binary.mjs --exe=<path> [--expect-version=0.1.0] [--image=<docker image>] [--label=<text>]
//   --expect-version is the version in src/Directory.Build.props when it isn't given.
//   --image runs the binary inside that container (the binary's folder mounted read-only, the host's network, so the
//   smoke test's fake S3 and SMTP servers on 127.0.0.1 are reachable), for a build this runner can't run itself (musl)
//   or to start it on an older C library (almalinux:8-minimal for glibc 2.28). Without it, the binary runs here.
// Needs `npm ci` in tests/ (the smoke test uses the PocketBase SDK). The superuser password is random and never printed.
import { spawnSync, spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { freePort, root, startServer } from '../../tests/lib/servers.mjs';

const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const exe = arg('exe') ? resolve(arg('exe')) : null;
const expectVersion = arg('expect-version') ?? /<Version>([^<]+)/.exec(readFileSync(join(root, 'src', 'Directory.Build.props'), 'utf8'))[1];
const image = arg('image');
const label = arg('label') ?? (image ? `${basename(exe ?? '')} in ${image}` : basename(exe ?? ''));
if (!exe || !existsSync(exe)) throw new Error(`smoke-binary: --exe=<path to the binary> is missing or not found (${exe})`);

const hooks = join(root, 'tests', 'smoke', 'hooks');
const inImage = (args, extra = []) => ['run', '--rm', '--network', 'host', '-v', `${dirname(exe)}:/app:ro`, ...extra, image, `/app/${basename(exe)}`, ...args];
let failed = false;

// The image is fetched first: a `docker run` that has to pull it writes the progress to stderr, between the program's lines.
if (image) {
  const p = spawnSync('docker', ['pull', '-q', image], { encoding: 'utf8' });
  if (p.status !== 0) console.log(`docker pull ${image}: exit ${p.status} ${(p.stderr ?? p.error?.message ?? '').trim()}`);
}

// --version: "<program name> version <version>" on stdout, as cobra prints it.
const v = image ? spawnSync('docker', inImage(['--version']), { encoding: 'utf8' }) : spawnSync(exe, ['--version'], { encoding: 'utf8' });
const versionLine = (v.stdout ?? '').trim();
const version = /version (\S+)$/.exec(versionLine)?.[1];
console.log(`--version: ${versionLine || `(exit ${v.status}, ${v.error?.message ?? ((v.stderr ?? '').trim() || 'no output')})`}`);
if (v.status !== 0 || !version || version !== expectVersion) {
  console.log(`FAIL: --version should print ${expectVersion}`);
  failed = true;
}

// The smoke test against `serve`.
async function smoke(url, email, password) {
  const r = spawnSync(process.execPath, [join(root, 'tests', 'smoke', 'smoke.mjs'), `--url=${url}`, `--label=${label}`], {
    encoding: 'utf8', env: { ...process.env, SMOKE_EMAIL: email, SMOKE_PASSWORD: password }, timeout: 600_000,
  });
  process.stdout.write(r.stdout ?? '');
  process.stderr.write(r.stderr ?? '');
  // The hooks file's route: 200 when every part is "ok".
  let js;
  try { const x = await fetch(`${url}/smoke-js`, { signal: AbortSignal.timeout(30_000) }); js = { ok: x.status === 200, text: `${x.status} ${await x.text()}` }; }
  catch (err) { js = { ok: false, text: String(err?.cause ?? err) }; }
  console.log(`  ${js.ok ? 'pass' : 'FAIL'} JavaScript hooks (${js.text})`);
  return r.status === 0 && js.ok;
}

if (!image) {
  process.env.SMRUTIBASE_EXE = exe;
  const server = await startServer('sb', { extraArgs: [`--hooksDir=${hooks}`] });
  try {
    if (!(await smoke(server.url, server.email, server.password))) {
      failed = true;
      console.log(`server output (last lines):\n${server.log().split('\n').slice(-40).join('\n')}`);
    }
  } finally {
    await server.stop();
  }
} else {
  const port = await freePort();
  const name = `sb-smoke-${randomBytes(4).toString('hex')}`;
  const email = 'admin@example.test';
  const password = 'p' + randomBytes(18).toString('base64url');
  const app = `/app/${basename(exe)}`;
  const run = spawn('docker', ['run', '--rm', '--name', name, '--network', 'host', '-e', 'PW', '-v', `${dirname(exe)}:/app:ro`, '-v', `${hooks}:/hooks:ro`, image,
    'sh', '-c', `${app} superuser create ${email} "$PW" --dir=/tmp/d && exec ${app} serve --http=127.0.0.1:${port} --dir=/tmp/d --hooksDir=/hooks --migrationsDir=/tmp/m --automigrate=false`],
  { env: { ...process.env, PW: password }, stdio: ['ignore', 'pipe', 'pipe'] });
  let output = '';
  run.stdout.setEncoding('utf8').on('data', (d) => { output += d; });
  run.stderr.setEncoding('utf8').on('data', (d) => { output += d; });
  const url = `http://127.0.0.1:${port}`;
  let healthy = false;
  for (const started = performance.now(); performance.now() - started < 120_000 && run.exitCode === null;) {
    try { if ((await fetch(`${url}/api/health`)).ok) { healthy = true; break; } } catch { /* not listening yet */ }
    await new Promise((r) => setTimeout(r, 200));
  }
  try {
    if (!healthy || !(await smoke(url, email, password))) {
      failed = true;
      console.log(`${healthy ? '' : 'FAIL: the server did not become healthy in 120 s\n'}server output (last lines):\n${output.split('\n').slice(-40).join('\n')}`);
    }
  } finally {
    spawnSync('docker', ['rm', '-f', name], { stdio: 'ignore' });
  }
}

console.log(failed ? `smoke-binary: FAIL (${label})` : `smoke-binary: pass (${label})`);
process.exit(failed ? 1 : 0);
