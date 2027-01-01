// Starts PocketBase ("pb") or SmrutiBase ("sb") on a throwaway data folder and a free 127.0.0.1 port.
// The superuser is created before `serve` with a random password that is never printed.
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes, randomInt } from 'node:crypto';
import { cpSync, existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import './sdk-refresh.mjs';

export const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
process.env.DOTNET_CLI_TELEMETRY_OPTOUT ??= '1'; // building a C# program for a test tells nobody about it

/**
 * What a test server gets, so that it never asks somebody else's server: a proxy that nobody listens on. Requests to this
 * computer don't go through it. (PocketBase loads the picture of a new OAuth2 user past every proxy: a test must not let
 * one of a real address be loaded.)
 */
export const noInternet = Object.fromEntries(['HTTPS_PROXY', 'https_proxy', 'HTTP_PROXY', 'http_proxy'].map((k) => [k, 'http://127.0.0.1:1']).concat(['NO_PROXY', 'no_proxy'].map((k) => [k, '127.0.0.1,localhost,::1'])));
const ext = process.platform === 'win32' ? '.exe' : '';

export function exePath(kind) {
  if (kind === 'pb') return process.env.POCKETBASE_EXE ?? join(root, 'tools', 'bin', 'pocketbase' + ext);
  if (kind === 'sb') {
    if (process.env.SMRUTIBASE_EXE) return process.env.SMRUTIBASE_EXE;
    const rid = `${{ win32: 'win', darwin: 'osx', linux: 'linux' }[process.platform]}-${process.arch}`;
    return join(root, 'artifacts', `smrutibase-${rid}`, 'smrutibase' + ext);
  }
  throw new Error(`unknown server kind ${kind}`);
}

/**
 * The program of a C# project on the library (tests/hooks/host, for example), built first. TEST_HOSTS names a folder that
 * holds ready ones, as <name>/<name>.exe: tools/coverage.mjs runs the suites on builds that count what they reach.
 */
export function hostProgram(project, name) {
  if (process.env.TEST_HOSTS) return join(process.env.TEST_HOSTS, name, name + ext);
  const build = spawnSync('dotnet', ['build', join(root, project), '-c', 'Release', '-v', 'q', '-nologo'], { encoding: 'utf8' });
  if (build.status !== 0) throw new Error(`building ${project} failed:\n${build.stdout}${build.stderr}`);
  return join(root, project, 'bin', 'Release', 'net11.0', name + ext);
}

export const label = (kind) => (kind === 'pb' ? 'PocketBase' : '.NET (SmrutiBase)');

const listens = (port) => new Promise((done) => {
  const srv = createServer();
  srv.once('error', () => done(null)); // taken, or reserved by Windows
  srv.listen(port, '127.0.0.1', () => done(srv));
});

const BLOCK = 40;
let block = null, turn = Promise.resolve();

async function nextPort() {
  for (;;) {
    if (!block || block.next === block.first + BLOCK) {
      const first = 20_000 + BLOCK * randomInt(300), claim = await listens(first);
      if (!claim) continue; // another test program has this block
      claim.unref();
      block = { first, next: first + 1 };
    }
    const port = block.next++, srv = await listens(port);
    if (!srv) continue;
    await new Promise((r) => srv.close(r));
    return port;
  }
}

/**
 * A port nobody listens on, for a server that is started later. No other test gets the same one, in this program or in
 * another that runs beside it: each program claims blocks of 40 ports by listening on a block's first port until it ends,
 * and gives each port of its blocks once. The ports (20000 to 31999) are outside the ranges systems take ports for outgoing
 * connections from (32768 and up on Linux, 49152 and up on macOS and Windows): the many connections of the tests that run
 * beside this one could take such a port before the server does.
 */
export function freePort() {
  const port = turn.then(nextPort);
  turn = port.catch(() => {});
  return port;
}

/** Runs a program to its end, while this one goes on: the fake servers of a test in it still answer. */
function run(exe, args) {
  return new Promise((done, failed) => {
    let stdout = '', stderr = '';
    const proc = spawn(exe, args, { stdio: ['ignore', 'pipe', 'pipe'], timeout: 60_000 });
    proc.stdout.setEncoding('utf8').on('data', (d) => { stdout += d; });
    proc.stderr.setEncoding('utf8').on('data', (d) => { stderr += d; });
    proc.on('error', failed).on('close', (status) => done({ status, stdout, stderr }));
  });
}

/** @returns {Promise<{kind,url,port,dataDir,email,password,proc,log:()=>string,stdout:()=>string,stderr:()=>string,stop:()=>Promise<void>}>} */
export async function startServer(kind, { publicDir, port, extraArgs = [], env = {}, from } = {}) {
  const exe = exePath(kind);
  if (!existsSync(exe)) throw new Error(`${label(kind)} not found at ${exe}`);
  port ??= await freePort();
  const dataDir = mkdtempSync(join(tmpdir(), `${kind}-test-`));
  const remove = async () => {
    for (let i = 0; i < 20; i++) {
      try { rmSync(dataDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; }
      catch { await new Promise((r) => setTimeout(r, 100)); }
    }
  };
  /** A server that didn't start leaves no folder behind: some tests start one that must fail. */
  const failed = async (message) => { await remove(); return new Error(message); };
  if (from) cpSync(from.dataDir, dataDir, { recursive: true }); // a copy of another server's folder, with its superuser
  const email = 'admin@example.test';
  // A letter first: a base64url password can start with "-", which PocketBase's CLI (cobra) reads as a flag.
  const password = from?.password ?? 'p' + randomBytes(18).toString('base64url');

  // Both look for their hooks and migrations folders next to the data dir (pb_hooks and pb_migrations, sb_hooks and
  // sb_migrations): point them at missing folders inside it, unless the test gives its own (the last flag wins).
  const dirs = kind === 'pb'
    ? [`--hooksDir=${join(dataDir, 'pb_hooks')}`, `--migrationsDir=${join(dataDir, 'pb_migrations')}`]
    : [`--hooksDir=${join(dataDir, 'sb_hooks')}`, `--migrationsDir=${join(dataDir, 'sb_migrations')}`];
  // The superuser is created without the test's own hooks (they would run for the command too).
  const su = from ? { status: 0 } : await run(exe, ['superuser', 'create', email, password, `--dir=${dataDir}`, ...dirs]);
  if (su.status !== 0) throw await failed(`${label(kind)} superuser create failed (${su.status}): ${su.stderr || su.stdout}`);

  const args = ['serve', `--http=127.0.0.1:${port}`, `--dir=${dataDir}`, '--dev=false', '--automigrate=false'];
  if (publicDir) args.push(`--publicDir=${publicDir}`);
  args.push(...dirs, ...extraArgs);

  let output = '', stdout = '', stderr = '';
  const proc = spawn(exe, args, { stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, ...noInternet, ...env } });
  proc.stdout.setEncoding('utf8').on('data', (d) => { output += d; stdout += d; });
  proc.stderr.setEncoding('utf8').on('data', (d) => { output += d; stderr += d; });
  const url = `http://127.0.0.1:${port}`;
  const started = performance.now();
  for (;;) {
    if (proc.exitCode !== null) throw await failed(`${label(kind)} exited (${proc.exitCode}) during startup:\n${output}`);
    try {
      const res = await fetch(url + '/api/health');
      if (res.ok) break;
    } catch { /* not listening yet */ }
    if (performance.now() - started > 90_000) { // many servers that start at once on a slow computer take their time
      proc.kill();
      throw await failed(`${label(kind)} did not become healthy in 90 s:\n${output}`);
    }
    await new Promise((r) => setTimeout(r, 20));
  }
  // It answers before the last line of its start message is here, and a test may read what it printed.
  for (let i = 0; i < 250 && !/REST API: .*\n/.test(stdout); i++) await new Promise((r) => setTimeout(r, 20));

  return {
    kind, url, port, dataDir, email, password, proc,
    log: () => output,
    stdout: () => stdout,
    stderr: () => stderr,
    /** Ends the program; its folder stays, for a server that starts `from` this one. */
    async end() {
      if (proc.exitCode !== null) return;
      const exited = new Promise((r) => proc.once('exit', r));
      proc.kill();
      await Promise.race([exited, new Promise((r) => setTimeout(r, 5000))]);
    },
    async stop() {
      await this.end();
      await remove();
    },
  };
}

/** The schema used by every test and benchmark (tests/lib/schema.json), sent as the same JSON to both servers. */
export const schema = Object.fromEntries(JSON.parse(readFileSync(join(root, 'tests', 'lib', 'schema.json'), 'utf8')).map((c) => [c.name, c]));

/** Signs in as superuser over raw HTTP and creates the shared schema. Returns the superuser token. */
export async function setupSchema(server) {
  const auth = await fetch(`${server.url}/api/collections/_superusers/auth-with-password`, {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ identity: server.email, password: server.password }),
  });
  if (!auth.ok) throw new Error(`superuser login failed: ${auth.status} ${await auth.text()}`);
  const { token } = await auth.json();
  for (const c of Object.values(schema)) {
    const res = await fetch(`${server.url}/api/collections`, {
      method: 'POST', headers: { 'content-type': 'application/json', authorization: token }, body: JSON.stringify(c),
    });
    if (!res.ok) throw new Error(`create collection ${c.name} failed: ${res.status} ${await res.text()}`);
  }
  return token;
}

/** A small valid PNG (RGB gradient) for upload and thumbnail tests. */
export async function makePng(width = 64, height = 48) {
  const { deflateSync, crc32 } = await import('node:zlib');
  const rows = [];
  for (let y = 0; y < height; y++) {
    const row = Buffer.alloc(1 + width * 3);
    for (let x = 0; x < width; x++) row.set([(x * 4) & 255, (y * 5) & 255, 128], 1 + x * 3);
    rows.push(row);
  }
  const chunk = (type, data) => {
    const len = Buffer.alloc(4); len.writeUInt32BE(data.length);
    const td = Buffer.concat([Buffer.from(type, 'ascii'), data]);
    const crc = Buffer.alloc(4); crc.writeUInt32BE(crc32(td) >>> 0);
    return Buffer.concat([len, td, crc]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0); ihdr.writeUInt32BE(height, 4); ihdr.set([8, 2, 0, 0, 0], 8);
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', ihdr), chunk('IDAT', deflateSync(Buffer.concat(rows))), chunk('IEND', Buffer.alloc(0)),
  ]);
}

export const pngSize = (buf) => (buf.length > 24 && buf.readUInt32BE(12) === 0x49484452 ? `${buf.readUInt32BE(16)}x${buf.readUInt32BE(20)}` : 'not-png');

/**
 * The answers of `n` requests that run at the same time, 150 of them at most: Windows lets 200 new connections wait and
 * refuses more when the server is slow to take them.
 */
export async function atOnce(n, fn) {
  const answers = new Array(n);
  let next = 0;
  await Promise.all(Array.from({ length: Math.min(n, 150) }, async () => { while (next < n) { const i = next++; answers[i] = await fn(i); } }));
  return answers;
}
