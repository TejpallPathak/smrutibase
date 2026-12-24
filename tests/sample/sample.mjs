// The sample server (samples/custom-server) built as a developer builds it, then checked through the API.
//  1. The library is packed into the sample's packages/ folder (dotnet pack src/SmrutiBase); the admin UI must be built.
//  2. The sample is published with Native AOT from that package, with its own NuGet cache (artifacts/sample-packages),
//     so the package just packed is the one used. Any trim/AOT warning fails the run.
//  3. The binary runs on a throwaway data folder: its migration, hooks, route and cron job are checked with the SDK.
// Usage: node tests/sample/sample.mjs [--static-sqlite=<dir holding <rid>/libe_sqlite3.a or <rid>/e_sqlite3.lib>] [--jit]
//        [--no-build]
//   --static-sqlite packs those static SQLite libraries into the package (as a release does), and the run then checks
//   that the sample links SQLite in: one file, no shared SQLite library beside it.
//   --jit publishes without Native AOT (-p:PublishAot=false --self-contained), the simpler path docs/EXTENDING.md
//   offers when a machine has no native toolchain, into artifacts/custom-server-<rid>-jit.
//   --no-build skips packing and publishing and runs the binary already in artifacts/custom-server-<rid>[-jit].
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync } from 'node:fs';
import { join, resolve } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { root, startServer } from '../lib/servers.mjs';

const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const staticSqlite = arg('static-sqlite') ? resolve(arg('static-sqlite')) : null;
const noBuild = process.argv.includes('--no-build');
const jit = process.argv.includes('--jit');

const musl = process.platform === 'linux' && !process.report.getReport().header.glibcVersionRuntime;
const rid = `${{ win32: 'win', darwin: 'osx', linux: musl ? 'linux-musl' : 'linux' }[process.platform]}-${process.arch}`;
const ext = process.platform === 'win32' ? '.exe' : '';
const sampleDir = join(root, 'samples', 'custom-server');
const packagesDir = join(sampleDir, 'packages');
const cacheDir = join(root, 'artifacts', 'sample-packages');
const outDir = join(root, 'artifacts', `custom-server-${rid}${jit ? '-jit' : ''}`);
const exe = join(outDir, 'custom-server' + ext);

function run(cmd, args, cwd) {
  const r = spawnSync(cmd, args, { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  const output = (r.stdout ?? '') + (r.stderr ?? '');
  if (r.status !== 0) throw new Error(`${cmd} ${args.join(' ')} failed (${r.status}):\n${output}`);
  return output;
}

const rows = [];
const check = (step, ok, detail) => rows.push({ step, ok: !!ok, detail });

// --- 1 and 2: pack, then publish the sample from the package ---------------------------------------------------
if (!noBuild) {
  const libVersion = readFileSync(join(root, 'src', 'Directory.Build.props'), 'utf8').match(/<Version>([^<]+)<\/Version>/)[1];
  const sampleVersion = readFileSync(join(sampleDir, 'CustomServer.csproj'), 'utf8').match(/Include="SmrutiBase" Version="([^"]+)"/)[1];
  if (libVersion !== sampleVersion) throw new Error(`the sample references SmrutiBase ${sampleVersion}, the library is ${libVersion}: update samples/custom-server/CustomServer.csproj`);

  for (const f of readdirSync(packagesDir)) if (f.endsWith('.nupkg')) rmSync(join(packagesDir, f));
  const pack = ['pack', join(root, 'src', 'SmrutiBase'), '-c', 'Release', '-o', packagesDir, '-nologo'];
  if (staticSqlite) pack.push(`-p:SqliteStaticLibs=${staticSqlite}`);
  run('dotnet', pack, root);
  const nupkg = readdirSync(packagesDir).find((f) => f.endsWith('.nupkg'));
  console.log(`packed ${nupkg}${staticSqlite ? ` with the static SQLite libraries in ${staticSqlite}` : ''}`);

  // A package version is cached once per folder; this folder's copy of SmrutiBase goes, so the new one is used.
  rmSync(join(cacheDir, 'smrutibase'), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  mkdirSync(cacheDir, { recursive: true });
  rmSync(outDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  const started = performance.now();
  const publishArgs = ['publish', '-c', 'Release', '-r', rid, '--packages', cacheDir, '-o', outDir, '-nologo'];
  if (jit) publishArgs.push('-p:PublishAot=false', '--self-contained');
  const publish = run('dotnet', publishArgs, sampleDir);
  const seconds = ((performance.now() - started) / 1000).toFixed(0);
  const warnings = [...new Set(publish.match(/warning (IL|AOT)\d+[^\r\n]*/g) ?? [])];
  for (const w of warnings) console.log(w);
  check(jit ? 'publish with JIT (no Native AOT) from the package' : 'publish with Native AOT from the package', warnings.length === 0,
    `${warnings.length} trim/AOT warnings, ${seconds} s`);
}

const files = readdirSync(outDir).filter((f) => !/\.(pdb|dbg|json)$/.test(f));
const sqliteBeside = files.filter((f) => /e_sqlite3/.test(f));
const size = (n) => `${(n / 1048576).toFixed(1)} MB`;
const linked = !jit && !!staticSqlite && existsSync(join(staticSqlite, rid, process.platform === 'win32' ? 'e_sqlite3.lib' : 'libe_sqlite3.a'));
const folderSize = readdirSync(outDir, { recursive: true }).reduce((n, f) => n + (statSync(join(outDir, f)).isFile() ? statSync(join(outDir, f)).size : 0), 0);
check(linked ? 'SQLite linked in: one file' : 'published files', linked ? sqliteBeside.length === 0 : files.includes('custom-server' + ext),
  jit ? `${files.length} files, ${size(folderSize)} in all` : `${files.join(', ')} (custom-server${ext} ${size(statSync(exe).size)})`);

// --- 3: run it ---------------------------------------------------------------------------------------------------
process.env.SMRUTIBASE_EXE = exe;
const srv = await startServer('sb');
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);

  // The migration ran at serve.
  const memos = await su.collections.getOne('memos');
  check('migration: the memos collection', memos.fields.map((f) => f.name).join(',') === 'id,title,body,words,owner,created,updated'
    && memos.listRule === 'owner = @request.auth.id', `fields ${memos.fields.map((f) => f.name).join(', ')}; listRule "${memos.listRule}"`);

  const users = {};
  for (const name of ['alice', 'bob']) {
    const password = 'p' + Math.random().toString(36).slice(2) + 'Aa1!';
    const user = await su.collection('users').create({ email: `${name}@example.test`, password, passwordConfirm: password, verified: true });
    const pb = new PocketBase(srv.url);
    pb.autoCancellation(false);
    await pb.collection('users').authWithPassword(`${name}@example.test`, password);
    users[name] = { id: user.id, pb };
  }
  const { alice, bob } = users;

  // The request hook trims the title; the model hook counts the words.
  const created = await alice.pb.collection('memos').create({ title: '  First memo  ', body: 'one two three', owner: alice.id });
  check('request hook: title trimmed', created.title === 'First memo', `title "${created.title}"`);
  const blank = await alice.pb.collection('memos').create({ title: '   ', owner: alice.id }).then(() => 200, (e) => `${e.status} ${JSON.stringify(e.response.data)}`);
  check('request hook: a title of spaces is blank', blank.startsWith('400') && blank.includes('validation_required'), blank);
  check('model hook on create: words counted', created.words === 3, `words ${created.words}`);
  const updated = await alice.pb.collection('memos').update(created.id, { body: 'a b c d e', words: 99 });
  check('model hook on update: words counted again', updated.words === 5, `words ${updated.words} (99 sent)`);

  // The migration's rules: bob sees none of alice's memos and can't create one in her name.
  const bobList = await bob.pb.collection('memos').getList(1, 10);
  const bobView = await bob.pb.collection('memos').getOne(created.id).then(() => 200, (e) => e.status);
  const bobAsAlice = await bob.pb.collection('memos').create({ title: 'mine', owner: alice.id }).then(() => 200, (e) => e.status);
  check('rules: owner only', bobList.totalItems === 0 && bobView === 404 && bobAsAlice === 400,
    `bob's list ${bobList.totalItems} items, view ${bobView}, create as alice ${bobAsAlice}`);

  // The route.
  const stats = await alice.pb.send('/api/memos/stats', {});
  const bobStats = await bob.pb.send('/api/memos/stats', {});
  const guestStats = await guest.send('/api/memos/stats', {}).then(() => 200, (e) => e.status);
  check('route: /api/memos/stats', stats.memos === 1 && stats.words === 5 && bobStats.memos === 0 && guestStats === 401,
    `alice ${JSON.stringify(stats)}, bob ${JSON.stringify(bobStats)}, guest ${guestStats}`);

  // The cron job: listed, run through the API, and its digest in the logs.
  const crons = await su.crons.getFullList();
  const job = crons.find((j) => j.id === 'memosDigest');
  check('cron: job listed', job?.expression === '0 * * * *', `${crons.map((j) => j.id).join(', ')}`);
  await su.crons.run('memosDigest');
  let digest;
  for (let i = 0; i < 50 && !digest; i++) {
    digest = (await su.logs.getList(1, 10, { filter: 'message = "memos digest"' })).items[0];
    if (!digest) await new Promise((r) => setTimeout(r, 100));
  }
  check('cron: run, digest logged', digest?.data?.memos === 1 && digest?.data?.words === 5, `log data ${JSON.stringify(digest?.data ?? null)}`);

  // The admin UI comes from the package.
  const ui = await fetch(srv.url + '/_/');
  const html = await ui.text();
  check('admin UI at /_/', ui.status === 200 && html.includes('<sb-root'), `${ui.status}, ${html.length} bytes`);
} catch (e) {
  check('unexpected error', false, `${String(e?.stack ?? e).split('\n')[0]} ${JSON.stringify(e?.response ?? '')} at ${String(e?.stack ?? '').split('\n').find((l) => l.includes('sample.mjs'))?.trim() ?? ''}`);
  console.log(srv.log());
} finally {
  await srv.stop();
}

console.log('\n| Sample step | Result | Detail |\n|---|---|---|');
for (const r of rows) console.log(`| ${r.step} | ${r.ok ? 'pass' : 'FAIL'} | ${r.detail.replaceAll('|', '\\|')} |`);
const failed = rows.filter((r) => !r.ok).length;
console.log(`\nSample: ${rows.length - failed}/${rows.length} steps passed (${rid}${jit ? ', JIT' : ''})`);
process.exit(failed ? 1 : 0);
