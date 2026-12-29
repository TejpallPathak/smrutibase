// Probe: "smrutibase update" (E2) against a server that answers as GitHub does. It runs on SmrutiBase alone: PocketBase's
// command asks its own server, doesn't check what it downloaded, and makes the backup after it has replaced the program.
//
// The newer release is this same program with another version number written into it, packed by the release's own script
// where that takes the build (tools/release/pack-archive.mjs). Every case has a copy of the program in a folder of its
// own. Whatever goes wrong, the program that ran must be there afterwards, byte for byte, and nothing else beside it.
//
// It needs the published program: a build without Native AOT is many files.
// Usage: node tests/probe/update-probe.mjs
import { AsyncLocalStorage } from 'node:async_hooks';
import { execFile, spawn, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { chmodSync, copyFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, statSync, symlinkSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { exePath, freePort } from '../lib/servers.mjs';
import { zipFiles, zipOf } from '../lib/zip.mjs';

const results = [], lines = [], running = new AsyncLocalStorage(); // the cases run side by side and are printed in their order
const check = (name, ok, detail = '') => { results.push(ok); (lines[running.getStore()] ??= []).push((ok ? 'ok   ' : 'FAIL ') + name + (ok ? '' : `\n     ${typeof detail === 'string' ? detail : JSON.stringify(detail)}`)); };
const windows = process.platform === 'win32', mac = process.platform === 'darwin', exe = exePath('sb'), program = windows ? 'smrutibase.exe' : 'smrutibase';
if (existsSync(join(dirname(exe), 'smrutibase.dll'))) { console.log('ok   nothing to do: this build has no Native AOT'); process.exit(0); }
const run = promisify(execFile), scratch = realpathSync(mkdtempSync(join(tmpdir(), 'sb-update-')));
const sha = (b) => createHash('sha256').update(b).digest('hex');
const musl = process.platform === 'linux' && !process.report.getReport().header.glibcVersionRuntime;
const rid = `${windows ? 'win' : mac ? 'osx' : musl ? 'linux-musl' : 'linux'}-${process.arch}`, ending = windows ? '.zip' : '.tar.gz';

// ---- the releases ----------------------------------------------------------------------------------------------------

const version = spawnSync(exe, ['--version'], { encoding: 'utf8' }).stdout.trim().split(' ').at(-1), newer = version.replace(/\d/g, '9');
const libraries = readdirSync(dirname(exe)).filter((f) => /\.(so|dylib|dll)$/.test(f));
/** This program with `to` as its version, in a folder as the release's build leaves it. */
function buildOf(to) {
  const dir = join(scratch, `build-${to}`), bytes = readFileSync(exe); mkdirSync(dir);
  for (let i = -1; (i = bytes.indexOf(`${version}+`, i + 1)) >= 0;) bytes.write(to, i);
  writeFileSync(join(dir, program), bytes, { mode: 0o755 });
  for (const f of libraries) copyFileSync(join(dirname(exe), f), join(dir, f));
  if (mac) spawnSync('codesign', ['--force', '--sign', '-', join(dir, program)]); // a changed program has to be signed again
  return dir;
}
/** An archive with these files in its folder. */
function pack(name, files) {
  const folder = name.slice(0, -ending.length);
  if (windows) return zipOf(files.map(([f, content]) => [`${folder}/${f}`, content]));
  const dir = mkdtempSync(join(scratch, 'pack-')); mkdirSync(join(dir, folder));
  for (const [f, content] of files) writeFileSync(join(dir, folder, f), content, { mode: 0o755 });
  spawnSync('tar', ['-czf', 'out.tar.gz', folder], { cwd: dir, env: { ...process.env, COPYFILE_DISABLE: '1' } });
  return readFileSync(join(dir, 'out.tar.gz'));
}
const nameOf = (v) => `smrutibase-${v}-${rid}${ending}`, archive = nameOf(newer), build = buildOf(newer), newProgram = readFileSync(join(build, program));
let good;
if (windows || mac) {
  const packed = spawnSync(process.execPath, [fileURLToPath(new URL('../../tools/release/pack-archive.mjs', import.meta.url)), `--rid=${rid === 'osx-x64' ? 'osx-arm64' : rid}`, `--version=${newer}`, `--from=${build}`, `--out=${join(scratch, 'out')}`], { encoding: 'utf8' });
  if (packed.status !== 0) throw new Error(packed.stderr);
  good = readFileSync(join(scratch, 'out', readdirSync(join(scratch, 'out')).find((f) => f.endsWith(ending))));
} else good = pack(archive, [['LICENSE', 'MIT'], [program, newProgram], ...libraries.map((f) => [f, readFileSync(join(dirname(exe), f))])]);

// Each case is an "API address" of its own: /<case>/repos/TejpallPathak/smrutibase/releases/latest.
const cases = new Map(), asked = [];
const server = createServer((req, res) => {
  const [, name, ...rest] = req.url.split('/').map(decodeURIComponent), c = cases.get(name); asked.push(`${name} ${req.method} /${rest.join('/')} ${req.headers['user-agent']}`);
  const send = (status, body, headers = {}) => { res.writeHead(status, headers); res.end(body); };
  if (rest.join('/') === 'repos/TejpallPathak/smrutibase/releases/latest') {
    if (c.api) return send(...c.api);
    const files = Object.keys(c.files).map((f) => ({ name: f, browser_download_url: `${base}/${encodeURIComponent(name)}/download/${f}` }));
    return send(200, JSON.stringify({ tag_name: `v${c.version ?? newer}`, html_url: 'https://example.com', body: c.notes ?? '', assets: files }), { 'content-type': 'application/json' });
  }
  const file = rest.at(-1);
  if (rest[0] === 'download') return send(302, '', { location: `/${encodeURIComponent(name)}/stored/${file}` }); // as GitHub's files are
  const content = c.files[file];
  return content === null ? send(404, 'Not Found') : send(200, content);
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const base = `http://127.0.0.1:${server.address().port}`;
const sums = (files) => Object.entries(files).map(([f, b]) => `${sha(b)}  ${f}\n`).join('');
const release = (files, more) => ({ files: { ...files, 'checksums.txt': `${'0'.repeat(64)}  smrutibase-${newer}-other.zip\n${sums(files)}` }, ...more });

/** Runs a command of a copy of the program, whose folder has its data too. */
async function installed(name, definition) {
  const dir = join(scratch, name), bin = join(dir, 'bin'); cases.set(name, definition); mkdirSync(bin, { recursive: true });
  copyFileSync(exe, join(bin, program)); if (!windows) chmodSync(join(bin, program), 0o750);
  for (const f of libraries) copyFileSync(join(dirname(exe), f), join(bin, f));
  const call = async (args, { path = join(bin, program), env = {}, input = '' } = {}) => {
    const p = run(path, [...args, `--dir=${join(dir, 'data')}`], { env: { ...process.env, SB_UPDATE_URL: `${base}/${encodeURIComponent(name)}`, NO_PROXY: '127.0.0.1', NO_COLOR: '1', ...env }, timeout: 120_000 });
    p.child.stdin.on('error', () => {}); p.child.stdin.end(input);
    try { return { code: 0, ...(await p) }; } catch (e) { return { code: e.code, stdout: e.stdout, stderr: e.stderr }; }
  };
  return { dir, bin, call, files: () => readdirSync(bin).sort(), program: () => readFileSync(join(bin, program)), backups: () => (existsSync(join(dir, 'data', 'backups')) ? readdirSync(join(dir, 'data', 'backups')).filter((f) => !f.endsWith('.attrs')) : []) };
}
const old = readFileSync(exe), present = [program, ...libraries].sort();
const all = []; let tests = 0;
const test = (name, definition, body) => { const i = tests++; all.push(() => running.run(i, async () => { const app = await installed(name, definition); try { await body(app); } catch (e) { check(name, false, e.stack); } })); };
const show = (r) => `exit ${r.code}\n     ${r.stdout}\n     ${r.stderr}`;
/** A case that has to end with an error and leave everything as it was. */
const fails = (name, definition, text, { before, args = [], env } = {}) => test(name, definition, async (app) => {
  await before?.(app); const r = await app.call(['update', ...args], { env });
  check(`${name}: refused with its reason`, r.code === 1 && r.stderr.includes(text), show(r));
  check(`${name}: the program and its folder are as before`, app.program().equals(old) && app.files().join() === present.join(), app.files());
});

// ---- what works --------------------------------------------------------------------------------------------------------

test('update', release({ [archive]: good }, { notes: '## Changes\r\n- one\r\n' }), async (app) => {
  const made = await app.call(['superuser', 'create', 'a@example.com', 'Password-123']); if (made.code !== 0) throw new Error(made.stderr);
  const r = await app.call(['update']);
  check('an update tells what it does, and the release notes', r.code === 0 && ['Fetching release information...', `Downloading ${archive}...`, `Extracting ${archive}...`, 'Creating sb_data backup...', 'Replacing the executable...', `v${newer} release notes:`, '## Changes', 'Update completed successfully!'].every((t, i, l) => r.stdout.indexOf(t) > (i ? r.stdout.indexOf(l[i - 1]) : -1)), show(r));
  check('the new program is in its place', app.program().equals(newProgram) || mac, app.files());
  check(windows ? 'the old one is beside it, because Windows can\'t delete a program that runs, and it says so' : 'nothing else is beside it', app.files().join() === (windows ? [...present, `${program}.old`].sort() : present).join() && r.stdout.includes('.old') === windows, app.files());
  if (!windows) check('it keeps the rights of the old one', (statSync(join(app.bin, program)).mode & 0o777) === 0o750);
  check('the backup is made', app.backups().join() === `@update_v${newer}.zip`, app.backups());
  if (app.backups().length) check('the backup has the database', zipFiles(readFileSync(join(app.dir, 'data', 'backups', app.backups()[0]))).some(([f]) => f === 'data.db'));
  const now = await app.call(['--version']); check('it is the new version', now.stdout.trim().endsWith(` version ${newer}`), show(now));
  const login = await app.call(['superuser', 'update', 'a@example.com', 'Password-456']); check('it works with the data', login.code === 0, show(login));
  const again = await app.call(['update']); check('a second update has nothing to do', again.code === 0 && again.stdout.includes(`You already have the latest version ${newer}.`), show(again));
  check('GitHub gets the program\'s name, nothing else', asked.filter((a) => a.startsWith('update ')).every((a) => a.endsWith(' smrutibase')), asked);
});
test('no-backup', release({ [archive]: good }), async (app) => {
  const r = await app.call(['update', '--backup=false']);
  check('--backup=false makes none', r.code === 0 && app.backups().length === 0 && !r.stdout.includes('backup...'), show(r));
});
test('serving', release({ [archive]: good }), async (app) => {
  await app.call(['superuser', 'create', 'a@example.com', 'Password-123']);
  const port = await freePort(), url = `http://127.0.0.1:${port}`, server = spawn(join(app.bin, program), ['serve', `--http=127.0.0.1:${port}`, `--dir=${join(app.dir, 'data')}`], { stdio: 'ignore' }), answers = async () => { try { return (await fetch(`${url}/api/health`)).status; } catch { return 0; } };
  try {
    for (let i = 0; i < 200 && (await answers()) !== 200; i++) await new Promise((r) => setTimeout(r, 50));
    const r = await app.call(['update']); check('a server that runs meanwhile isn\'t stopped', r.code === 0 && (await answers()) === 200 && server.exitCode === null, show(r));
    const twice = await app.call(['update'], {}); check('and the command says that it keeps the old version', r.stdout.includes('until you restart it') && twice.code === 0, show(twice));
  } finally { server.kill(); await new Promise((r) => { if (server.exitCode !== null || server.signalCode) r(); else server.on('exit', r); }); }
});
if (!windows) test('link', release({ [archive]: good }), async (app) => {
  const link = join(app.dir, 'link'); symlinkSync(join(app.bin, program), link);
  const r = await app.call(['update'], { path: link }); check('a link to the program stays a link', r.code === 0 && realpathSync(link) === join(app.bin, program) && (await app.call(['--version'], { path: link })).stdout.includes(newer), show(r));
});
for (const [name, v] of [['same', version], ['older', '0.0.9']]) test(name, release({ [nameOf(v)]: good }, { version: v }), async (app) => {
  const r = await app.call(['update']); check(`a release that is ${name === 'same' ? 'the same' : 'older'} changes nothing`, r.code === 0 && r.stdout.includes(`You already have the latest version ${version}.`) && app.program().equals(old) && app.backups().length === 0, show(r));
});

// ---- what must not change anything -------------------------------------------------------------------------------------

const damaged = Buffer.from(good); damaged[damaged.length >> 1] ^= 1;
fails('damaged', { files: { [archive]: damaged, 'checksums.txt': sums({ [archive]: good }) } }, `${archive} doesn't match its checksum`);
fails('no checksum', { files: { [archive]: good, 'checksums.txt': sums({ 'other.zip': good }) } }, `checksums.txt doesn't name ${archive}`);
fails('no checksums.txt', { files: { [archive]: good } }, 'has no checksums.txt');
fails('no program for this system', release({ 'smrutibase-1-other.zip': good }), 'there is no program for this system in it');
fails('missing file', { files: { [archive]: null, 'checksums.txt': sums({ [archive]: good }) } }, `(404) failed to download ${archive}`);
fails('cut archive', release({ [archive]: good.subarray(0, good.length >> 1) }), windows ? 'can\'t be read' : 'archive');
fails('archive without the program', release({ [archive]: pack(archive, [['README.txt', 'x']]) }), `${archive} has no ${program}`);
fails('other version inside', release({ [archive]: pack(archive, [[program, old], ...libraries.map((f) => [f, readFileSync(join(dirname(exe), f))])]) }), 'the new program doesn\'t start on this system');
fails('not a program', release({ [archive]: pack(archive, [[program, 'text']]) }), 'the new program doesn\'t start on this system');
fails('refused by GitHub', { api: [403, '{"message":"API rate limit exceeded"}'] }, '(403) failed to fetch the latest release:\n{"message":"API rate limit exceeded"}');
fails('no release', { api: [200, '{}'] }, 'no releases found');
fails('no connection', { files: {} }, 'failed to fetch the latest release: Get "http://127.0.0.1:1/', { env: { SB_UPDATE_URL: 'http://127.0.0.1:1' } });
fails('backup refused by a hook', release({ [archive]: good }), 'no backup today', { before: (app) => { mkdirSync(join(app.dir, 'sb_hooks')); writeFileSync(join(app.dir, 'sb_hooks', 'a.pb.js'), 'onBackupCreate((e) => { throw new Error("no backup today"); });'); } });
// a folder that nobody may write to (root may, on Linux and macOS)
if (!windows && process.getuid() !== 0) fails('read-only folder', release({ [archive]: good }), 'the folder of the executable can\'t be written to', { before: (app) => chmodSync(app.bin, 0o555) });
// the program's place is taken when the new one comes: on Windows somebody holds the file open
if (windows) test('held', release({ [archive]: good }), async (app) => {
  mkdirSync(join(app.bin, `${program}.old`)); // the old program can't be moved there
  const r = await app.call(['update']); check('when the program can\'t be moved, it stays', r.code === 1 && r.stderr.includes('failed to rename the current executable') && app.program().equals(old) && !app.files().includes('.smrutibase-update'), show(r));
});

try {
  await Promise.all(Array.from({ length: 6 }, async () => { for (let next; (next = all.shift());) await next(); }));
} finally {
  server.close(); for (const d of readdirSync(scratch)) if (!windows && existsSync(join(scratch, d, 'bin'))) chmodSync(join(scratch, d, 'bin'), 0o755);
  rmSync(scratch, { recursive: true, force: true, maxRetries: 20, retryDelay: 200 });
}
console.log(lines.flat().join('\n'));
console.log(results.every(Boolean) ? `update: all ${results.length} checks passed` : `update: ${results.filter((x) => !x).length} of ${results.length} FAILED`);
process.exit(results.every(Boolean) ? 0 : 1);
