// The skill for people who build on SmrutiBase, and for their coding agents (skills/smrutibase/), checked against the
// program itself, so that it can't fall behind:
//   - its files: name and description, links, the versions it names
//   - every command and flag of the program is on its commands page, and every command and flag it names exists
//   - every member of $app, $apis, $security, ... it names exists in a hook
//   - its examples run: each code block with "file=" is written into a project of its own, the commands of the "sh run"
//     block start the program there, and the scripts and requests must do what the skill says
//   - its C# lines are those of samples/custom-server, which tests/sample builds and checks
// Usage: node tests/skill/skill.mjs      (SMRUTIBASE_EXE overrides the program)
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, relative } from 'node:path';
import { exePath, freePort } from '../lib/servers.mjs';

const root = join(import.meta.dirname, '..', '..'), skill = join(root, 'skills', 'smrutibase');
const exe = exePath('sb');
let passed = 0;
const failures = [];
const check = (name, ok, detail = '') => {
  if (ok) passed++; else failures.push(name);
  console.log(`${ok ? 'pass' : 'FAIL'}  ${name}${ok || detail === '' ? '' : `\n      ${typeof detail === 'string' ? detail : JSON.stringify(detail)}`}`);
};
const same = (name, got, want) => check(name, JSON.stringify(got) === JSON.stringify(want), `got ${JSON.stringify(got)}, expected ${JSON.stringify(want)}`);

// ---- The files ----
const pages = readdirSync(skill, { recursive: true }).map(String).filter((f) => f.endsWith('.md')).map((f) => f.replaceAll('\\', '/')).sort();
const texts = Object.fromEntries(pages.map((p) => [p, readFileSync(join(skill, p), 'utf8').replaceAll('\r\n', '\n')]));
const all = Object.values(texts).join('\n');
const main = texts['SKILL.md'];

const front = /^---\n([\s\S]*?)\n---\n/.exec(main)?.[1] ?? '';
const field = (name) => new RegExp(`^${name}: (.+)$`, 'm').exec(front)?.[1] ?? '';
same('the skill has its folder\'s name', field('name'), 'smrutibase');
check('its description has 1 to 1,024 characters', field('description').length >= 1 && field('description').length <= 1024, field('description').length);
check('SKILL.md has at most 500 lines (details belong in references/)', main.split('\n').length <= 500);
const broken = pages.flatMap((p) => [...texts[p].matchAll(/\]\((?!https?:)([^)#]+)/g)].filter((m) => !existsSync(join(skill, dirname(p), m[1]))).map((m) => `${p}: ${m[1]}`));
same('every link between its pages works', broken, []);
same('SKILL.md links to every page', pages.filter((p) => p !== 'SKILL.md' && !main.includes(`](${p})`)), []);
// Links into this repository name files that exist.
const gone = [...all.matchAll(/smrutibase\/(?:blob|tree)\/main\/([\w./-]*\w)/g)].map((m) => m[1]).filter((f) => !existsSync(join(root, f)));
same('every file of the repository it links to exists', gone, []);

const version = /<Version>([^<]+)</.exec(readFileSync(join(root, 'src', 'Directory.Build.props'), 'utf8'))[1];
const pocketbase = readFileSync(join(root, 'tools', 'POCKETBASE_VERSION'), 'utf8').trim().split('.').slice(0, 2).join('.');
check(`it is written for this version (${version}, the API of PocketBase ${pocketbase})`,
  main.includes(`Written for SmrutiBase ${version}, which has the API of PocketBase ${pocketbase}.`));

// ---- Commands and flags ----
const help = (...args) => spawnSync(exe, [...args, '--help'], { encoding: 'utf8' }).stdout;
const section = (text, title) => new RegExp(`^${title}:\\n((?:  .*\\n)+)`, 'm').exec(text.replaceAll('\r\n', '\n'))?.[1] ?? '';
const commandsOf = (text) => [...section(text, 'Available Commands').matchAll(/^ {2}(\S+)/gm)].map((m) => m[1]);
const flagsOf = (text) => [...text.matchAll(/^ +(?:-\w, )?--([A-Za-z]+)/gm)].map((m) => m[1]);
const commands = commandsOf(help()).flatMap((c) => [c, ...commandsOf(help(c)).map((s) => `${c} ${s}`)]);
commands.push(...[...help('migrate').matchAll(/^- (\S+)/gm)].map((m) => `migrate ${m[1]}`));
const flags = [...new Set([...flagsOf(help()), ...commandsOf(help()).flatMap((c) => flagsOf(help(c)))])];
const commandsPage = texts['references/commands.md'];
check('the program\'s help could be read', commands.length > 10 && flags.length > 12, { commands, flags });
same('every command of the program is on the commands page', commands.filter((c) => c !== 'migrate' && c !== 'superuser' && !commandsPage.includes(`./smrutibase ${c}`)), []);
same('every flag of the program is on the commands page', flags.filter((f) => !new RegExp(`\`--${f}\\b`).test(commandsPage)), []);
const lines = all.split('\n').filter((l) => /smrutibase(?:\.exe)? |^\| `--|`--/.test(l));
same('every flag it names exists', [...new Set(lines.flatMap((l) => [...l.matchAll(/(?<![\w-])--([A-Za-z]+)/g)].map((m) => m[1])))].filter((f) => !flags.includes(f)), []);
const named = [...all.matchAll(/smrutibase(?:\.exe)? (serve|superuser|migrate)(?: ([a-z][a-z-]*))?/g)].map((m) => (m[2] && m[1] !== 'serve' ? `${m[1]} ${m[2]}` : m[1]));
same('every command it names exists', [...new Set(named)].filter((c) => !commands.includes(c)), []);

// ---- The C# lines are the sample's ----
const sample = readFileSync(join(root, 'samples', 'custom-server', 'Program.cs'), 'utf8').replaceAll('\r\n', '\n');
const csharp = [...all.matchAll(/^```csharp sample\n([\s\S]*?)^```$/gm)].flatMap((m) => m[1].trim().split(/\n{2,}/));
check('the C# page has code from the sample', csharp.length >= 4, csharp.length);
same('its C# is in samples/custom-server/Program.cs', csharp.filter((c) => !sample.includes(c)), []);

// ---- The examples, in a project of their own ----
const project = mkdtempSync(join(tmpdir(), 'sb-skill-'));
const files = {};
for (const page of pages) {
  for (const [, info, code] of texts[page].matchAll(/^```(.+)\n([\s\S]*?)^```$/gm)) {
    const name = /\bfile=(\S+)/.exec(info)?.[1];
    if (!name) continue;
    if (files[name]) throw new Error(`two examples write ${name}`);
    files[name] = { page, code };
  }
}
const port = await freePort(), url = `http://127.0.0.1:${port}`;
const write = (name, code) => {
  mkdirSync(dirname(join(project, name)), { recursive: true });
  writeFileSync(join(project, name), code.replaceAll('127.0.0.1:8090', `127.0.0.1:${port}`));
};
// The members the skill names, looked up in a hook: those of the table of old names must be gone, all others must exist.
// The calls of the hooks page's table "Often used" run there too.
const membersOf = (text) => [...new Set([...text.matchAll(/(\$\w+)\.(\w+)(?=\(|`)/g)].map((m) => `${m[1]}.${m[2]}`))].sort();
const oldNames = [...main.slice(main.indexOf('| Old, never write it'), main.indexOf('## Choose the way')).matchAll(/^\| (`.+?) \| /gm)].map((m) => m[1]).join('\n');
const old = membersOf(oldNames), members = membersOf(all).filter((m) => !old.includes(m));
write('sb_hooks/skill-test.pb.js', `routerAdd("GET", "/skill-test", (e) => e.json(200, {
${[...members, ...old].map((m) => `  ${JSON.stringify(m)}: typeof ${m},`).join('\n')}
}))
routerAdd("GET", "/skill-calls", (e) => {
  const first = $app.findFirstRecordByFilter("notes", "title = {:t}", { t: "First note" })
  $app.expandRecord(first, ["owner"])
  const model = new DynamicModel({ total: 0 })
  $app.db().newQuery("SELECT COUNT(*) AS total FROM notes WHERE id = {:id}").bind({ id: first.id }).one(model)
  const record = new Record($app.findCollectionByNameOrId("teams"))
  record.set("name", "Made by a hook")
  record.set("members", [first.getString("owner")])
  $app.save(record)
  const found = $app.findRecordById("teams", record.id).getString("name")
  $app.delete(record)
  let gone = false
  try { $app.findRecordById("teams", record.id) } catch (_) { gone = true }
  $app.store().set("k", { n: 1 })
  return e.json(200, {
    owner: first.expandedOne("owner").getString("email"), total: model.total, found, gone, store: $app.store().get("k").n,
    http: $http.send({ url: "http://" + e.request.host + "/api/health", method: "GET", headers: {}, timeout: 10 }).json.code,
    random: $security.randomString(32).length, hmac: $security.equal($security.hs256("a", "b"), $security.hs256("a", "b")),
    html: $template.loadString("<p>{{.name}}</p>").render({ name: "<b>" }),
  })
})\n`);
// The settings of the server page have rate limits, which this test's own requests would meet: they come at the end.
const late = Object.keys(files).filter((f) => files[f].page === 'references/deploy.md');
for (const [name, { code }] of Object.entries(files)) if (!late.includes(name)) write(name, code);
symlinkSync(join(root, 'tests', 'node_modules'), join(project, 'node_modules'), 'junction');

// "sh run": the lines a reader types, with the program's path, a password and data folders inside the project.
const password = 'p' + randomBytes(18).toString('base64url');
const typed = [...all.matchAll(/^```sh run\n([\s\S]*?)^```$/gm)].flatMap((m) => m[1].trim().split('\n'));
const argsOf = (line) => [...line.replace(/"<[^>]+>"/, password).replaceAll('127.0.0.1:8090', `127.0.0.1:${port}`).matchAll(/"([^"]*)"|(\S+)/g)].map((m) => m[1] ?? m[2]).slice(1);
const place = ['--dir=sb_data', '--publicDir=sb_public'];
let server, output = '';
async function serve(args) {
  server = spawn(exe, [...args, ...place], { cwd: project, stdio: ['ignore', 'pipe', 'pipe'] });
  server.stdout.setEncoding('utf8').on('data', (d) => (output += d));
  server.stderr.setEncoding('utf8').on('data', (d) => (output += d));
  for (const started = performance.now(); ;) {
    if (server.exitCode !== null) throw new Error(`the program ended (${server.exitCode}):\n${output}`);
    if (await fetch(url + '/api/health').then((r) => r.ok, () => false)) return;
    if (performance.now() - started > 20_000) throw new Error(`the program didn't answer in 20 s:\n${output}`);
    await new Promise((r) => setTimeout(r, 50));
  }
}
async function stop() {
  if (!server || server.exitCode !== null || server.signalCode !== null) return;
  const ended = new Promise((r) => server.once('exit', r));
  server.kill();
  await ended;
}
const script = (name) => {
  const r = spawnSync(process.execPath, [name], { cwd: project, encoding: 'utf8', timeout: 30_000 });
  return r.status === 0 ? r.stdout.trim().split(/\r?\n/) : `exit code ${r.status}: ${r.stderr}`;
};
const call = async (method, path, { token, body } = {}) => {
  const r = await fetch(url + path, {
    method, headers: { ...(token && { authorization: token }), ...(body && { 'content-type': 'application/json' }) }, body: body && JSON.stringify(body),
  });
  const text = await r.text();
  let json = text;
  try { json = JSON.parse(text); } catch { /* no JSON */ }
  return { status: r.status, body: json };
};
const signIn = async (collection, identity, pass) => (await call('POST', `/api/collections/${collection}/auth-with-password`, { body: { identity, password: pass } })).body;

try {
  same('its commands make a superuser, then serve', typed.map((l) => argsOf(l)[0]), ['superuser', 'serve']);
  const made = spawnSync(exe, [...argsOf(typed[0]), ...place], { cwd: project, encoding: 'utf8' });
  check('superuser create works as written', made.status === 0, made.stdout + made.stderr);
  await serve(argsOf(typed[1]));

  // SKILL.md: the app script.
  same('the app script of SKILL.md', script('app.mjs'), ['First note']);
  // The data script of the rules page.
  same('the data script of the rules page', script('data.mjs'), ['create Water the plants', 'Garden', 'Every second day', '2 0']);

  const ann = await signIn('users', 'ann@example.com', 'correct horse'), bob = await signIn('users', 'bob@example.com', 'correct horse');
  const admin = await signIn('_superusers', 'admin@example.com', password);
  const notes = '/api/collections/notes/records', tasks = '/api/collections/tasks/records', teams = '/api/collections/teams/records';
  const annNote = (await call('GET', notes, { token: ann.token })).body.items[0];

  // The table "what a request gets when it doesn't pass", and "When something is wrong".
  const refused = async (method, path, options) => { const r = await call(method, path, options); return [r.status, r.body.message ?? r.body.items?.length]; };
  same('list: 200 without the records that fail', await refused('GET', notes, { token: bob.token }), [200, 0]);
  same('list without sign-in: the same', await refused('GET', notes), [200, 0]);
  same('view: 404', (await refused('GET', `${notes}/${annNote.id}`, { token: bob.token }))[0], 404);
  same('update: 404', (await refused('PATCH', `${notes}/${annNote.id}`, { token: bob.token, body: { title: 'x' } }))[0], 404);
  same('delete: 404', (await refused('DELETE', `${notes}/${annNote.id}`, { token: bob.token }))[0], 404);
  const foreign = await call('POST', notes, { token: bob.token, body: { title: 'x', owner: ann.record.id } });
  same('create for somebody else: 400 with empty data', [foreign.status, foreign.body.message, foreign.body.data], [400, 'Failed to create record.', {}]);
  same('a null rule: 403', await refused('PATCH', `${teams}/x`, { token: bob.token, body: { name: 'x' } }), [403, 'Only superusers can perform this action.']);
  same('an owner can\'t be changed, but sent as it is', [
    (await call('PATCH', `${notes}/${annNote.id}`, { token: ann.token, body: { owner: bob.record.id } })).status,
    (await call('PATCH', `${notes}/${annNote.id}`, { token: ann.token, body: { owner: ann.record.id, body: 'three more words' } })).status], [404, 200]);
  const blank = await call('POST', notes, { token: ann.token, body: { title: '', owner: ann.record.id } });
  same('a wrong field is named', [blank.status, Object.keys(blank.body.data), Object.keys(blank.body.data.title ?? {}).sort()], [400, ['title'], ['code', 'message']]);
  same('a wrong token: 401, even at sign-in', (await call('POST', '/api/collections/users/auth-with-password',
    { token: 'wrong.token.here', body: { identity: 'ann@example.com', password: 'correct horse' } })).status, 401);
  same('a team\'s tasks are its members\' alone', [(await call('GET', tasks, { token: bob.token })).body.totalItems, (await call('GET', tasks, { token: ann.token })).body.totalItems], [1, 0]);

  // The hooks page.
  const noteOf = async (id) => (await call('GET', `${notes}/${id}`, { token: ann.token })).body;
  same('the hook counts the words of an update', (await noteOf(annNote.id)).words, 3);
  const second = (await call('POST', notes, { token: ann.token, body: { title: 'Second', body: 'two words', owner: ann.record.id } })).body;
  same('and of a create', second.words, 2);
  same('the route for signed-in users', [(await call('GET', '/api/notes/stats')).status, (await call('GET', '/api/notes/stats', { token: ann.token })).body], [401, { notes: 2, words: 5 }]);
  const bobNote = (await call('POST', notes, { token: bob.token, body: { title: 'Bob\'s', owner: bob.record.id } })).body;
  const mixed = await call('POST', '/api/notes/finish', { token: ann.token, body: { ids: [second.id, bobNote.id] } });
  same('the transaction finishes none when one is refused', [mixed.status, mixed.body.message, (await noteOf(second.id)).done], [403, 'That isn\'t your note.', false]);
  same('and all otherwise', [(await call('POST', '/api/notes/finish', { token: ann.token, body: { ids: [second.id] } })).body, (await noteOf(second.id)).done], [{ finished: 1 }, true]);
  await call('POST', '/api/sql', { token: admin.token, body: { query: `UPDATE notes SET updated = '2020-01-01 00:00:00.000Z' WHERE id = '${second.id}'` } });
  const cron = (await call('POST', '/api/crons/deleteFinishedNotes', { token: admin.token })).status;
  let left;
  for (let i = 0; i < 40 && (left = (await call('GET', notes, { token: ann.token })).body.items.map((n) => n.id)).length > 1; i++) await new Promise((r) => setTimeout(r, 50));
  same('the job deletes old finished notes only', [cron, left], [204, [annNote.id]]);
  let limit;
  for (let i = 1; i <= 101 && !(limit?.status >= 400); i++) limit = { ...(await call('POST', notes, { token: ann.token, body: { title: `Note ${i}`, owner: ann.record.id } })), i };
  same('the limit of 100 notes', [limit.i, limit.status, limit.body.message], [100, 400, 'You can keep 100 notes at most.']);
  const types = (await call('GET', '/skill-test')).body;
  same('every $ member it names exists', members.filter((m) => types[m] !== 'function'), []);
  same('the old names are gone, as it says', [old.length > 1, old.filter((m) => types[m] !== 'undefined')], [true, []]);
  same('the calls of the table "Often used"', (await call('GET', '/skill-calls')).body, { // e.json writes the keys in order, as Go does
    found: 'Made by a hook', gone: true, hmac: true, html: '<p>&lt;b&gt;</p>', http: 200, owner: 'ann@example.com', random: 32, store: 1, total: 1,
  });
  check('the types file for editors is where it says', existsSync(join(project, 'sb_data', 'types.d.ts')));

  // The server page: its settings migration, with the flags of its service.
  await stop();
  for (const name of late) write(name, files[name].code);
  const service = /^ExecStart=\S+ (.+)$/m.exec(texts['references/deploy.md'])[1].replace('127.0.0.1:8090', `127.0.0.1:${port}`).split(' ');
  await serve(service);
  const settings = (await call('GET', '/api/settings', { token: (await signIn('_superusers', 'admin@example.com', password)).token })).body;
  same('the server page\'s settings are stored', [settings.meta?.appName, settings.trustedProxy?.headers, settings.rateLimits?.enabled, settings.batch?.enabled, settings.logs?.maxDays, settings.backups?.cronMaxKeep],
    ['Notes', ['X-Real-IP'], true, false, 7, 7]);
  let limited = 0;
  for (let i = 0; i < 10; i++) if ((await call('POST', '/api/collections/users/auth-with-password', { body: { identity: 'x@example.com', password: 'wrong password' } })).status === 429) limited++;
  check('and its rate limits work', limited > 0);
  const applied = readdirSync(join(project, 'sb_migrations')).sort();
  same('no migration was written by the program', applied, Object.keys(files).filter((f) => f.startsWith('sb_migrations/')).map((f) => f.slice(14)).sort());
  await stop();
  const down = spawnSync(exe, ['migrate', 'down', String(applied.length - 1), ...place], { cwd: project, encoding: 'utf8', input: 'y\n' });
  check('its migrations can be taken back', down.status === 0 && down.stdout.includes('Reverted 1766500100_create_teams.js'), down.stdout + down.stderr);
} catch (err) {
  check('the examples ran to the end', false, `${err.stack}\n${output.slice(-2000)}`);
} finally {
  await stop();
  rmSync(join(project, 'node_modules'), { force: true, recursive: false });
  for (let i = 0; i < 20 && existsSync(project); i++) {
    try { rmSync(project, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); } catch { await new Promise((r) => setTimeout(r, 100)); }
  }
}

console.log(failures.length ? `\nSkill: ${failures.length} of ${passed + failures.length} checks failed (${relative(root, skill).replaceAll('\\', '/')})` : `\nSkill: all ${passed} checks passed`);
process.exit(failures.length ? 1 : 0);
