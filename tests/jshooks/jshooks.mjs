// The JavaScript hooks suite (B9 phase 2): PocketBase and SmrutiBase load the same hooks folder (tests/jshooks/hooks,
// given with --hooksDir) and answer the same raw requests. Each step compares the status, chosen headers and body,
// and what the handlers printed to stdout and stderr (Go's log prefix removed); then the request logs. The load cases
// start `superuser create` with small hooks folders that fail in different ways, with --hooksWatch on (PocketBase
// prints the error and goes on) and off (a Go panic: exit code 2). The last case changes a hooks file under a running
// server: on Windows both print that the app must be restarted; on Linux and macOS both restart the process (execve).
// The migration load cases put .js files in the migrations folder (each runs at registration, before the hooks).
// Usage: node tests/jshooks/jshooks.mjs [--scenario-only | --load-only] [--kinds=pb,sb] [--json=out.json]
import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { exePath, label, root, startServer } from '../lib/servers.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const HEADERS = ['content-type', 'location', 'x-js', 'content-length'];
const hooksDir = join(root, 'tests', 'jshooks', 'hooks');
// A handler's script is "pb.js" in the working directory, so require("./...") in a handler starts from there.
process.chdir(root);

// Go's log prefix ("2006/01/02 15:04:05 ") and ANSI colours are removed, and the test folders' paths are named. What
// each engine words its own way is masked: the column of an error's position (goja points at `new`, QuickJS-ng at
// the constructor's name, and goja adds its bytecode position: "pb.js:3:9(12)"; the line is compared), and the
// messages of the TypeErrors and SyntaxErrors the engines raise themselves. Go's json v2 writes "cannot" or
// "unable to" in its errors, picked at random once per process; SmrutiBase always writes "cannot".
function normText(text, dirs = {}) {
  let t = text.replace(/\x1b\[[0-9;]*m/g, '').replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /gm, '')
    .replace(/(\.js:\d+):\d+(\(\d+\))?/g, '$1')
    // The engines word these errors differently: the message is masked, the position kept. A compile error holds its
    // position inside the message ("file: Line 3:2 ..."); any other error ends with " at " and its first frame.
    .replace(/((?:TypeError|SyntaxError): )([^\n]*?)(?=\\?"|$| \[recovered)/gm, (_, name, rest) => {
      const compile = /^(.+?: Line \d+:\d+ )/.exec(rest);
      if (compile) return name + compile[1] + '<message>';
      const frame = /^.*?( at (?:[\w$.<>]+ \()?(?:\S+:\d+|native)\)?)$/.exec(rest);
      return name + '<message>' + (frame ? frame[1] : '');
    })
    .replaceAll('json: unable to ', 'json: cannot ');
  for (const [name, dir] of Object.entries(dirs)) {
    t = t.split(dir).join(name).split(dir.replaceAll('\\', '/')).join(name).split(dir.replaceAll('\\', '\\\\')).join(name);
  }
  return t;
}
const lines = (text, dirs) => normText(text, dirs).split('\n').filter((l) => l !== '');

async function raw(base, path, { method = 'GET', token, headers = {}, body } = {}) {
  const h = { ...headers };
  if (token) h.authorization = token;
  const res = await fetch(base + path, { method, headers: h, body, redirect: 'manual' });
  const text = await res.text();
  let parsed = text;
  if ((res.headers.get('content-type') ?? '').includes('json') && text !== '') {
    try { parsed = JSON.parse(text); } catch { /* keep the text */ }
  }
  const picked = Object.fromEntries(HEADERS.map((k) => [k, res.headers.get(k)]).filter(([, v]) => v !== null));
  // Go sends an answer over 2 KB in chunks, SmrutiBase with its length
  if (Buffer.byteLength(text) > 2048) delete picked['content-length'];
  return { status: res.status, body: { headers: picked, body: parsed } };
}

async function scenario(kind) {
  // The watcher is off here and has a test of its own (watchCase). On GitHub's Windows runners the fresh checkout's folders
  // still report a change while the first server runs, and its message then lands in the compared output.
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooksDir}`, '--hooksPool=2', '--hooksWatch=false'], env: { JSHOOKS_VAR: 'from the environment' } });
  const fake = await startOAuth2();
  const r = [];
  const dirs = { '<hooks>': hooksDir, '<root>': root };
  const t0 = performance.now();
  // Each step: its answer, then what the server printed while it ran.
  // A handler can print after e.next() has sent the answer. PocketBase sends a small answer only when the handler
  // returns, so its line always comes first; SmrutiBase sends it at once, so on a slow machine the line can come after
  // the answer. Waiting until the server has printed nothing for 40 ms keeps each line with its own request (found on
  // the linux-arm64 runner: the create request before step "delete request refused" printed into that step).
  const settle = async () => {
    for (let i = 0, n = -1; i < 50; i++) {
      const now = server.stdout().length + server.stderr().length;
      if (now === n) return;
      n = now;
      await sleep(40);
    }
  };
  let outMark = 0, errMark = 0;
  const step = async (name, fn) => {
    await settle();
    outMark = server.stdout().length;
    errMark = server.stderr().length;
    let out;
    try {
      out = await fn();
    } catch (err) {
      out = { status: 'EXCEPTION', body: String(err?.stack ?? err) };
    }
    await settle();
    const printed = { stdout: lines(server.stdout().slice(outMark), dirs), stderr: lines(server.stderr().slice(errMark), dirs) };
    r.push({ name, status: out.status, body: { answer: out.body, printed } });
  };
  try {
    const base = server.url;
    const get = (path, opts) => raw(base, path, opts);
    const auth = await get('/api/collections/_superusers/auth-with-password', {
      method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: server.email, password: server.password }),
    });
    const st = auth.body.body.token;
    const json = (path, data, token) => get(path, { method: 'POST', token, headers: { 'content-type': 'application/json' }, body: JSON.stringify(data) });
    const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
    for (const name of ['jsposts', 'jsblocked', 'jsother']) await json('/api/collections', { name, type: 'base', ...open, fields: [{ name: 'title', type: 'text' }] }, st);
    const password = 'p' + randomBytes(18).toString('base64url');
    await json('/api/collections/users/records', { email: 'js-user@example.test', password, passwordConfirm: password });
    const ut = (await json('/api/collections/users/auth-with-password', { identity: 'js-user@example.test', password })).body.body.token;
    const post = (await json('/api/collections/jsposts/records', { title: 'p1' }, st)).body.body;
    const uid = (await get('/api/collections/users/records', { token: st })).body.body.items[0].id;
    await json('/api/collections', { name: 'jsrec', type: 'base', ...open, fields: [
      { name: 'title', type: 'text' }, { name: 'num', type: 'number' }, { name: 'flag', type: 'bool' }, { name: 'mail', type: 'email' },
      { name: 'site', type: 'url' }, { name: 'body', type: 'editor' }, { name: 'when', type: 'date' },
      { name: 'one', type: 'select', values: ['x', 'y', 'z'], maxSelect: 1 }, { name: 'many', type: 'select', values: ['x', 'y', 'z'], maxSelect: 3 },
      { name: 'data', type: 'json' }, { name: 'rel', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 1 }, { name: 'point', type: 'geoPoint' },
      { name: 'created', type: 'autodate', onCreate: true }, { name: 'updated', type: 'autodate', onCreate: true, onUpdate: true },
    ] }, st);
    await json('/api/collections', { name: 'jsneed', type: 'base', fields: [{ name: 'name', type: 'text', required: true }, { name: 'cnt', type: 'number', min: 1 }] }, st);
    const alpha = (await json('/api/collections/jsrec/records', {
      title: 'alpha', num: 1.5, flag: true, mail: 'a@example.test', site: 'https://example.test/x', body: '<p>hi</p>',
      when: '2024-01-02 03:04:05.678Z', one: 'y', many: ['x', 'z'], data: { k: [1, 'two', null], n: 2.5 }, rel: uid, point: { lon: 1.5, lat: -2.25 },
    }, st)).body.body;
    const beta = (await json('/api/collections/jsrec/records', { title: 'beta' }, st)).body.body;

    await settle(); // the records above print from a hook, and that output can still be on its way
    r.push({ name: 'load: what the hooks printed while they loaded and at bootstrap', status: 200,
      body: { stdout: lines(server.stdout(), dirs).filter((l) => !/^(Server started|> )/.test(l)).sort(), stderr: lines(server.stderr(), dirs) } });

    // ---- answers ----
    await step('json: a map (sorted keys, Go number formats)', () => get('/js/json'));
    await step('json: NaN fails after the status is written', () => get('/js/json-nan'));
    for (const name of ['inf', 'top-nan', 'slash', 'func', 'date', 'undefined', 'bigint']) await step(`json: ${name}`, () => get(`/js/json-${name}`));
    await step('json: another status and an array', () => get('/js/json-status'));
    await step('json: ?fields= picks', () => get('/js/json-fields?fields=a,b.c'));
    await step('routerAdd: the method is upper-cased', () => get('/js/lower'));
    await step('string', () => get('/js/string'));
    await step('html', () => get('/js/html'));
    await step('blob from an array of numbers', () => get('/js/blob'));
    for (const name of ['string', 'typed', 'buffer', 'big']) await step(`blob: ${name}`, () => get(`/js/blob-${name}`));
    await step('noContent', () => get('/js/nocontent'));
    await step('redirect', () => get('/js/redirect'));
    await step('a handler that writes nothing', () => get('/js/nothing'));
    await step('a handler given as source text', () => get('/js/string-handler'));
    await step('written() and status() after an answer, then a second answer', () => get('/js/written'));
    await step('realIP, remoteIP, isTLS, hasSuperuserAuth', () => get('/js/ip', { token: st }));
    await step('$app.store() from a handler', () => get('/js/store', { method: 'POST' }));
    await step('e.app and $app', () => get('/js/app'));
    await step('setAll, set and getAll', async () => {
      const r = await get('/js/getall');
      delete r.body.headers['content-length']; // __execStart's decimals vary
      return r;
    });

    // ---- errors ----
    for (const name of ['bad', 'notfound', 'forbidden', 'unauthorized', 'toomany', 'internal', 'api', 'api-empty', 'plain', 'string',
      'returned', 'helper', 'helper-thrown', 'props', 'caught', 'isolated', 'after-write', 'type']) {
      await step(`errors: ${name}`, () => get(`/js/err/${name}`));
    }

    // ---- middlewares ----
    await step('middlewares: global ones by priority, then the route\'s own', () => get('/js/mw'));
    await step('middlewares: a route middleware answers', () => get('/js/mw-stop'));
    await step('middlewares: a route middleware throws', () => get('/js/mw-throw'));

    // ---- $apis ----
    await step('$apis.requireAuth(): a guest', () => get('/js/auth'));
    await step('$apis.requireAuth(): a superuser', () => get('/js/auth', { token: st }));
    await step('$apis.requireAuth("users"): a superuser', () => get('/js/auth-users', { token: st }));
    await step('$apis.requireAuth("users"): a user', () => get('/js/auth-users', { token: ut }));
    await step('$apis.requireSuperuserAuth(): a user', () => get('/js/superuser', { token: ut }));
    await step('$apis.requireSuperuserAuth(): a superuser', () => get('/js/superuser', { token: st }));
    await step('$apis.requireGuestOnly(): a user', () => get('/js/guest', { token: ut }));
    await step('$apis.requireGuestOnly(): a guest', () => get('/js/guest'));
    await step('$apis.bodyLimit(5): 9 bytes', () => get('/js/limit', { method: 'POST', body: '123456789' }));
    await step('$apis.bodyLimit(5): 3 bytes', () => get('/js/limit', { method: 'POST', body: '123' }));
    await step('$apis.skipSuccessActivityLog()', () => get('/js/skiplog'));

    // ---- hooks with tags ----
    await step('hooks: a create hook tagged with the collection blocks it', () => json('/api/collections/jsblocked/records', { title: 'x' }));
    await step('hooks: other collections aren\'t affected', () => json('/api/collections/jsother/records', { title: 'x' }).then((x) => ({ status: x.status, body: x.body.body.title })));
    await step('hooks: a view hook answers instead', () => get(`/api/collections/jsposts/records/${post.id}`));
    await step('hooks: untagged and tagged list hooks', () => get('/api/collections/jsposts/records'));
    await step('hooks: an untagged list hook on another collection', () => get('/api/collections/jsother/records').then((x) => ({ status: x.status, body: x.body.body.totalItems })));
    await step('hooks: an async hook that throws', () => get(`/api/collections/jsposts/records/${post.id}`, { method: 'DELETE' }));

    // ---- promises ----
    await step('promises: an async handler', () => get('/js/async'));
    await step('promises: an async handler that throws', () => get('/js/async-error'));

    // ---- cron ----
    const crons = () => get('/api/crons', { token: st }).then((x) => ({ status: x.status, body: x.body.body.map((j) => `${j.id} ${j.expression}`) }));
    await step('cron: the jobs added at load (one removed)', crons);
    await step('cron: run a job', () => get('/api/crons/js_job', { method: 'POST', token: st }));
    await step('cron: a handler adds a job', () => get('/js/cron-add', { method: 'POST' }));
    await step('cron: the list with it', crons);
    await step('cron: run it', () => get('/api/crons/js_dyn', { method: 'POST', token: st }));
    await step('cron: a handler removes it', () => get('/js/cron-remove', { method: 'POST' }));
    await step('cron: the list without it', crons);
    await step('cron: a bad expression in a handler', () => get('/js/cron-bad', { method: 'POST' }));

    // ---- require ----
    await step('require: files, JSON, folders, node_modules, cycles, core modules', () => get('/js/require'));
    await step('require: relative to the working directory', () => get('/js/require-relative'));
    for (const name of ['missing', 'builtin-missing', 'module-missing', 'bad-json', 'throws', 'syntax', 'caught']) {
      await step(`require: ${name}`, () => get(`/js/require-${name}`));
    }

    // ---- the rest ----
    await step('process.env', () => get('/js/env'));
    await step('sleep()', () => get('/js/sleep'));
    await step('console: util.format verbs, stdout and stderr', () => get('/js/console'));
    await step('the pool: 5 slow requests at once with --hooksPool=2', async () => {
      const all = await Promise.all([1, 2, 3, 4, 5].map(() => get('/js/slow')));
      return { status: 200, body: all.map((x) => `${x.status} ${x.body.body}`) };
    });

    // ---- the request, record, app, collection and settings API (step 3) ----
    await step('api: the request: url, headers, path values, e.response.header()', () => get('/js/api/request/abc?x=1&y=two&y=three&z=a%20b+c~!*()%27%E2%82%AC%F0%9F%98%80%2B', { headers: { 'X-Test': 'test header' } }));
    await step('api: a global middleware refuses a path', () => get('/js/api/refused'));
    await step('api: e.requestInfo() with a JSON body', () => get('/js/api/info?a=1&a=2&b=x', {
      method: 'POST', token: ut, headers: { 'content-type': 'application/json', 'X-Custom-Header': 'custom' }, body: JSON.stringify({ a: 1, base_updated: '2024', list: [1, 'x'] }),
    }));
    await step('api: e.requestInfo() with a form body', () => get('/js/api/info?q=1', {
      method: 'POST', token: st, headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'a=1&a=2&c=three',
    }));
    await step('api: e.auth: a guest', () => get('/js/api/auth'));
    await step('api: e.auth: a user', () => get('/js/api/auth', { token: ut }));
    await step('api: e.auth: a superuser', () => get('/js/api/auth', { token: st }));
    await step('api: record values: every field type', () => get(`/js/api/values/${alpha.id}`));
    await step('api: record values: empty values', () => get(`/js/api/values/${beta.id}`));
    await step('api: record helpers and the record as JSON', () => get(`/js/api/record/${alpha.id}`));
    await step('api: record.set, new Record(collection, data), load', () => get('/js/api/set', { method: 'POST' }));
    await step('api: save, saveNoValidate, validate, delete', () => get('/js/api/save', { method: 'POST' }));
    await step('api: the finders', () => get('/js/api/find'));
    await step("api: errors a handler doesn't catch: no rows is a 404", async () => {
      const out = {};
      for (const kind of ['record', 'collection', 'query', 'rethrown', 'wrapped', 'transaction', 'sql']) out[kind] = await get(`/js/api/uncaught/${kind}`);
      return { status: 200, body: out };
    });
    await step('api: new Collection, fields.add, getByName, removeByName, save, delete', () => get('/js/api/collection', { method: 'POST' }));
    await step('api: an auth collection\'s options, changed and unmarshal()', () => get('/js/api/users'));
    await step('api: the settings', () => get('/js/api/settings'));
    await step('api: the settings changed and saved', () => get('/js/api/settings', { method: 'POST' }));
    await step('api: the stored settings', () => get('/api/settings?fields=meta.appName,logs.maxDays,backups.cronMaxKeep,rateLimits.rules,trustedProxy', { token: st }));
    await step('api: DateTime, $os.getenv, unmarshal', () => get('/js/api/misc'));
    await step('api: $security hashes, random strings, JWT, encrypt and decrypt', () => get('/js/api/security'));
    await step('api: $app.db() and $dbx: DynamicModel, arrayOf, records, a transaction, errors', () => get('/js/api/dbx', { method: 'POST' }));
    await step('api: a Go panic from $dbx is not caught by the script', () => get('/js/api/dbx-panic'));
    await step("api: a builder's model() and queryBuilder()", () => get('/js/api/dbx-model', { method: 'POST' }));
    await step('api: MailerMessage, newMailClient().send(), errors thrown by the mailer hook, $mails', () => get('/js/api/mails', { method: 'POST', token: st }));
    await step("api: the mailer hook's error, not caught by the route", () => get('/js/api/mails-uncaught', { method: 'POST', token: st }));
    await step('api: $http.send to this server (FormData, legacy data, a text body) and its errors', () => json('/js/api/http', { base }));
    await step('api: $filesystem on the app storage, file values, toString, toBytes, readerToString', () => get('/js/api/files', { method: 'POST' }));
    await step('api: e.findUploadedFiles stored and read back', () => {
      const fd = new FormData();
      fd.append('title', 'two files');
      fd.append('doc', new Blob(['first file'], { type: 'text/plain' }), 'First Doc.txt');
      fd.append('doc', new Blob(['<p>2</p>']), 'dir/second.html');
      return get('/js/api/uploads', { method: 'POST', body: fd });
    });
    await step('api: $os and $filepath: files, walk, os.Root, dirFS, a modification time, errors', () => get('/js/api/os', { method: 'POST' }));
    await step('api: $os.cmd and $os.exec: output, exit code, folder, environment, input, a missing program', () => get('/js/api/exec', { method: 'POST' }));
    await step('api: $template: files, dirFS, escaping in each context, raw, a record, a date, errors', () => get('/js/api/template', { method: 'POST' }));
    await step('api: e.request: form values, cookies, basic auth, the body; new Cookie and e.setCookie', () => get('/js/api/request?z=4&x=q', {
      method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded', cookie: 'a=1; q="q x"; a=2' }, body: 'x=1&x=2&y=3',
    }));
    await step('api: e.request: a multipart form and its files', () => {
      const fd = new FormData();
      fd.append('title', 'Hello');
      fd.append('doc', new Blob(['file body']), 'notes.txt');
      return get('/js/api/multipart', { method: 'POST', body: fd });
    });
    await step('api: e.bindBody: JSON twice, then the request info, a wrong type', () => get('/js/api/bind', {
      method: 'POST', headers: { 'content-type': 'application/json' }, body: '{"Title":"t","count":5,"tags":["a",1],"nested":{"k":[1]},"flag":"no"}',
    }));
    await step('api: e.xml, e.stream, e.flush and e.fileFS with a range', async () => {
      const parts = [];
      for (const [kind, headers] of [['xml'], ['xml-map'], ['stream'], ['flush'], ['file', { range: 'bytes=0-6' }], ['file-missing']])
        parts.push([kind, await get(`/js/api/answer/${kind}`, { headers })]);
      return { status: parts[0][1].status, body: parts.map(([kind, a]) => ({ kind, status: a.status, answer: a.body })) };
    });
    await step('api: count, filter functions, tokens, expandRecord, canAccessRecord with new RequestInfo, raw values', () => get('/js/api/find', { method: 'POST' }));
    await step('api: tables and views: columns, info, view fields, a dry run, an import', () => get('/js/api/tables', { method: 'POST' }));
    await step('api: transactions with onComplete, contexts, the cron scheduler, logs, time zones, the realtime broker', () => get('/js/api/app', { method: 'POST' }));
    await step('api: Buffer, hooks bound on $app, field and collection methods, a dry submit, query contexts', () => get('/js/api/extras', { method: 'POST' }));
    await step('api: store functions, ignoreUnchangedFields, URLs, settings checks, durations', () => get('/js/api/members', { method: 'POST' }));
    await step('api: lists changed in place, settings sections as JSON, store objects, a file time in a record, error classes after a transaction', () => get('/js/api/live', { method: 'POST' }));
    await step('api: the own keys of Go values, spread, destructured and detached methods', () => get('/js/api/keys', { method: 'POST' }));
    await step('api: a query hook, scan and unmarshalJSON, hooks bound and unbound, a file system hook', () => get('/js/api/rare', { method: 'POST' }));
    await step('api: e.bindBody of an XML body, and one that is cut off', async () => {
      const xml = (body) => get('/js/api/xml', { method: 'POST', headers: { 'content-type': 'application/xml' }, body });
      return { status: 200, body: [await xml('<m><name>ann &amp; bo</name><n>5</n><ok>true</ok></m>'), await xml('<m><name>ann')] };
    });
    await step('api: routes and a group added in onServe', async () => {
      const a = await fetch(`${base}/js/onserve/a/7`);
      return { status: 200, body: [a.status, a.headers.get('x-group'), await a.text(), await get('/js/onserve-post', { method: 'POST' }), (await get('/js/onserve-post')).status] };
    });
    await step('$apis: gzip, static from $os.dirFS, enrichRecord, recordAuthResponse', async () => {
      const parts = [];
      for (const [path, encoding] of [['gzip/json', 'gzip'], ['gzip/raw', 'gzip'], ['gzip/raw', 'identity'], ['fs/data.json', 'identity'], ['fs/withindex', 'identity'], ['fs/none', 'identity']]) {
        const res = await fetch(`${base}/js/${path}`, { headers: { 'accept-encoding': encoding } });
        parts.push([path, encoding, res.status, res.headers.get('content-encoding'), res.headers.get('content-type'), res.headers.get('vary'), normText(await res.text(), dirs)]);
      }
      for (const [who, token] of [['guest', undefined], ['user', ut], ['superuser', st]]) parts.push(['enrich', who, (await get(`/js/enrich/${alpha.id}`, { token })).body.body]);
      const session = await get('/js/session', { method: 'POST', token: ut });
      const { token, record, meta } = session.body.body;
      parts.push(['session', session.status, typeof token, (await get('/js/api/auth', { token })).status, record?.email, meta]);
      return { status: 200, body: parts };
    });
    // record request and model hooks on "jsrec"
    const recs = '/api/collections/jsrec/records';
    const send = (method, path, data, token = st) => get(path, { method, token, headers: { 'content-type': 'application/json' }, body: JSON.stringify(data) });
    const titleOf = (x) => ({ status: x.status, body: typeof x.body.body === 'object' && x.body.body?.title !== undefined ? { title: x.body.body.title, when: x.body.body.when } : x.body });
    let hooked = null;
    await step('hooks: create request changes the record', async () => { const x = await send('POST', recs, { title: 'hook-me' }); hooked = x.body.body; return titleOf(x); });
    await step('hooks: update request and the model hook', () => send('PATCH', `${recs}/${hooked.id}`, { title: 'stamp', base: 'ok' }).then(titleOf));
    await step('hooks: update request refused with 409 and data', () => send('PATCH', `${recs}/${hooked.id}`, { title: 'x', base: 'conflict' }));
    await step('hooks: view request', () => get(`${recs}/${hooked.id}`).then(titleOf));
    await step('hooks: list request', () => get(`${recs}?perPage=2&sort=title`).then((x) => ({ status: x.status, body: x.body.body.items.map((i) => i.title) })));
    const keep = (await send('POST', recs, { title: 'keep' })).body.body;
    await step('hooks: delete request refused', () => get(`${recs}/${keep.id}`, { method: 'DELETE', token: st }));
    await step('hooks: delete request', () => get(`${recs}/${hooked.id}`, { method: 'DELETE', token: st }));
    // OAuth2 sign-in with an app's rule: an existing account that isn't verified isn't linked
    await send('PATCH', '/api/collections/users', { oauth2: { enabled: true, mappedFields: { name: 'name' },
      providers: [{ name: 'github', clientId: 'cid-github', clientSecret: 'secret-github', ...fake.endpoints('github') }] } });
    const upw = 'p' + randomBytes(18).toString('base64url');
    await send('POST', '/api/collections/users/records', { email: 'unverified@example.test', password: upw, passwordConfirm: upw }, '');
    const github = (code, id, login, email) => fake.code(code, {
      userinfo: { body: { id, login, name: login + ' name', avatar_url: '' } },
      emails: { body: [{ email, verified: true, primary: true }] },
    });
    const oauth2 = (code) => send('POST', '/api/collections/users/auth-with-oauth2', { provider: 'github', code, codeVerifier: 'verifier-1', redirectURL: 'http://localhost:5173/callback' }, '')
      .then((x) => ({ status: x.status, body: x.status === 200 ? { email: x.body.body.record.email, name: x.body.body.record.name, verified: x.body.body.record.verified } : x.body }));
    await step('hooks: OAuth2 sign-up', () => oauth2(github('j-1', 701, 'octo', 'octo@example.test')));
    await step('hooks: OAuth2 sign-in again', () => oauth2(github('j-2', 701, 'octo', 'octo@example.test')));
    await step('hooks: OAuth2 for an existing account that isn\'t verified', () => oauth2(github('j-3', 702, 'other', 'unverified@example.test')));
    // last: it ends the user's sessions
    await step('api: refreshTokenKey() and save(e.auth)', () => get('/js/api/signout', { method: 'POST', token: ut }));
    await step('api: the old token no longer works', () => get('/js/api/auth', { token: ut }));

    // ---- request logs of the steps above ----
    await sleep(3500); // both servers write request logs in batches (every 3 s)
    // A recovered panic's details end with the stack: Go's goroutine dump there, the .NET stack trace here. A thrown
    // value that isn't an Error has no position in QuickJS-ng (goja records where it was thrown), so it is left out.
    await step('request logs (a panic\'s stack and a thrown string\'s position masked)', async () => {
      const filter = encodeURIComponent("data.url ~ '/js/' || data.url ~ '/api/collections/js'");
      const list = (await get(`/api/logs?perPage=500&sort=created&filter=${filter}`, { token: st })).body.body;
      const text = (v) => normText(JSON.stringify(typeof v === 'string'
        ? v.replace(/^(\[PANIC RECOVER\] [\s\S]*?) (?:goroutine \d+ \[|\s*at )[\s\S]*$/, '$1 <stack>').replace(/^(a string) at .*$/, '$1')
        : v ?? null), dirs);
      return {
        status: 200,
        body: list.items.map((l) => [l.data.method, l.data.url, l.data.status, `L${l.level}`, l.data.auth,
          'error' in l.data ? text(l.data.error) : '-', 'details' in l.data ? text(l.data.details) : '-'].join(' ')
          .replace(/\/[a-z0-9]{15}(?=$|[/? ])/g, '/<id>')).sort(),
      };
    });
    await step('logs: warnings and errors the hooks logged', async () => {
      const filter = encodeURIComponent("data.type != 'request'");
      const list = (await get(`/api/logs?perPage=100&sort=created&filter=${filter}`, { token: st })).body.body;
      return { status: 200, body: list.items.map((l) => [`L${l.level}`, l.message, normText(JSON.stringify(l.data), dirs)].join(' ')).sort() };
    });
    return { results: r, ms: Math.round(performance.now() - t0) };
  } finally {
    await server.stop();
    await fake.stop();
  }
}

// ---------- load cases: `superuser create` with a small hooks folder ----------
const loadCases = [
  ['a file throws while loading', { 'a.pb.js': 'console.log("a ran")\nthrow new Error("boom")\nconsole.log("not reached")\n' }],
  ['a syntax error (the parser\'s message is masked)', { 'a.pb.js': 'console.log("before")\nrouterAdd("GET", "/x", (e) => {\n' }],
  ['a hook without tags given tags', { 'a.pb.js': 'onBootstrap((e) => e.next(), "tag")\nconsole.log("not reached")\n' }],
  ['the same, in try/catch (a Go panic can\'t be caught)', { 'a.pb.js': 'try { onBootstrap((e) => e.next(), "tag") } catch (err) { console.log("caught", String(err)) }\nconsole.log("after")\n' }],
  ['a Go error can be caught', { 'a.pb.js': 'try { require("not-a-module") } catch (err) { console.log("caught:", String(err)) }\nconsole.log("after")\n' }],
  ['a bad cron expression', { 'a.pb.js': 'cronAdd("bad", "nope", () => {})\n' }],
  ['a duplicate cron job replaces the first', { 'a.pb.js': 'cronAdd("dup", "* * * * *", () => {})\ncronAdd("dup", "0 0 * * *", () => {})\nconsole.log("ok")\n' }],
  ['routerAdd with a number as handler', { 'a.pb.js': 'routerAdd("GET", "/x", 123)\n' }],
  ['routerAdd without a handler', { 'a.pb.js': 'routerAdd("GET", "/x")\n' }],
  ['routerUse with a number', { 'a.pb.js': 'routerUse(42)\n' }],
  ['an empty Middleware', { 'a.pb.js': 'routerUse(new Middleware(""))\n' }],
  ['a handler with a syntax error', { 'a.pb.js': 'routerAdd("GET", "/x", "(e) => {")\n' }],
  // Without --hooksWatch the first failure stops the loading, so whether b printed depends on PocketBase's random order:
  // stdout is left out there.
  ['two files, one fails (PocketBase loads them in random order, so the lines are sorted)', { 'a.pb.js': 'throw new Error("a fails")\n', 'b.pb.js': 'console.log("b loaded")\n' }, { randomOrder: true }],
  ['only *.pb.js and *.pb.ts files directly in the folder', { 'x.js': 'console.log("x.js")\n', 'y.pb.jsx': 'console.log("y")\n', 't.pb.ts': 'console.log("t.pb.ts loaded")\n', 'sub/z.pb.js': 'console.log("sub")\n' }],
  ['console.log at load goes to stdout, console.error to stderr', { 'a.pb.js': 'console.log("out %s", "line")\nconsole.error("err line")\n' }],
  // JS migrations: each file runs at registration, before the hooks, in a VM of its own without $app, $apis or the
  // API error classes. A failure stops the program whatever --hooksWatch says.
  ['migrations: the globals a migration file has', { 'a.pb.js': 'console.log("hooks after migrations")\n' }, { migrations: {
    '1_globals.js': 'console.log("migration:", typeof migrate, typeof $app, typeof $apis, typeof ApiError, typeof Record, typeof Collection, typeof unmarshal, typeof $os, typeof __hooks, typeof require)\nmigrate((app) => {}, null)\n',
    '2_second.js': 'migrate(null, null)\n', // silent: PocketBase runs the migration files in random order
    'not-a-migration.txt': 'console.log("never")\n',
  } }],
  ['migrations: a file throws while loading', {}, { migrations: { '1_a.js': 'console.log("m ran")\nthrow new Error("m fails")\n' } }],
  ['migrations: a syntax error (the parser\'s message is masked)', {}, { migrations: { '1_a.js': 'migrate((app) => {\n' } }],
  ['migrations: $app at load (not bound)', {}, { migrations: { '1_a.js': '$app.findCollectionByNameOrId("users")\n' } }],
  // Commands a hooks file adds to $app.rootCmd, run in place of `superuser create`.
  ['a console command with flags', { 'a.pb.js': 'const c = new Command({ use: "greet [name]", short: "Greets", run: (cmd, args) => { console.log("hi", args.join("+"), cmd.flags().getInt("times"), $app.isBootstrapped()) } })\nc.flags().intP("times", "n", 1, "how often")\n$app.rootCmd.addCommand(c)\n' }, { command: ['greet', 'ann', '-n', '3', 'bob'] }],
  ['a console command that throws', { 'a.pb.js': '$app.rootCmd.addCommand(new Command({ use: "greet", silenceUsage: true, runE: () => { throw new Error("no greeting") } }))\n' }, { command: ['greet'] }],
  // Windows only: the folder is given in lower case, then by its 8.3 short name. __hooks keeps it as given; a required
  // module's path is written as the disk writes it (Go's EvalSymlinks: FindFirstFile on each part, which also turns a
  // short name into the long one), the drive letter in upper case. GitHub's Windows runners have a short name in their
  // temp folder (C:\Users\RUNNER~1), so the first case meets short names there too.
  ['a hooks folder given in other letter case (Windows)', {
    'a.pb.js': 'console.log("hooks:", __hooks)\nconst m = require(`${__hooks}/Lib/Mod.js`)\nconsole.log("module:", m.file, m.dir)\n',
    'Lib/Mod.js': 'module.exports = { file: __filename, dir: __dirname }\n',
  }, { lowerCase: true }],
  ['a hooks folder given by its 8.3 short name (Windows)', {
    'a.pb.js': 'console.log("hooks:", __hooks)\nconst m = require(`${__hooks}/Lib/Mod.js`)\nconsole.log("module:", m.file, m.dir)\n',
    'Lib/Mod.js': 'module.exports = { file: __filename, dir: __dirname }\n',
  }, { shortName: true }],
];

// A path's 8.3 short form, as cmd's %~s gives it; the path itself on a volume that makes no short names.
function shortPath(path) {
  const res = spawnSync('cmd.exe', ['/d', '/s', '/c', `"for %I in ("${path}") do @echo %~sI"`], { encoding: 'utf8', windowsVerbatimArguments: true });
  return res.stdout.trim() || path;
}

function loadCase(kind, files, watch, { lowerCase = false, shortName = false, randomOrder = false, migrations = {}, command = null } = {}) {
  const dir = mkdtempSync(join(tmpdir(), `jshooks-${kind}-`));
  const real = join(dir, shortName ? 'Hooks Folder With A Long Name' : 'hooks');
  for (const [name, content] of Object.entries(files)) {
    mkdirSync(dirname(join(real, name)), { recursive: true });
    writeFileSync(join(real, name), content);
  }
  mkdirSync(real, { recursive: true });
  const hooks = shortName ? shortPath(real) : lowerCase ? real.toLowerCase() : real;
  for (const [name, content] of Object.entries(migrations)) {
    mkdirSync(join(dir, 'migrations'), { recursive: true });
    writeFileSync(join(dir, 'migrations', name), content);
  }
  try {
    const password = 'p' + randomBytes(18).toString('base64url');
    const res = spawnSync(exePath(kind), [...command ?? ['superuser', 'create', 'load@example.test', password], `--dir=${join(dir, 'data')}`,
      `--hooksDir=${hooks}`, `--hooksWatch=${watch}`, `--migrationsDir=${join(dir, 'migrations')}`], { encoding: 'utf8', timeout: 60_000 });
    // '<hooks on disk>' is the folder with long names and the disk's letter case, where that differs from the path made.
    const dirs = { '<hooks>': real, '<hooks on disk>': realpathSync.native(real), '<hooks as given>': hooks, '<migrations>': join(dir, 'migrations') };
    // A Go panic ends with its goroutine trace, which SmrutiBase doesn't print.
    const stderr = normText(res.stderr ?? '', dirs).split('\n\ngoroutine ')[0];
    const sorted = Object.keys(files).length > 1;
    const out = lines(res.stdout ?? '', dirs);
    const stdout = randomOrder && !watch ? '<depends on the load order>' : sorted ? out.sort() : out;
    return { status: res.status, body: { stdout, stderr: stderr.split('\n').filter((l) => l !== '') } };
  } finally {
    rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}

// ---------- the watcher: a hooks file changes under a running server ----------
async function watchCase(kind) {
  const dir = mkdtempSync(join(tmpdir(), `jshooks-watch-${kind}-`));
  const file = join(dir, 'w.pb.js');
  writeFileSync(file, 'routerAdd("GET", "/w", (e) => e.string(200, "v1"))\n');
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=true', '--hooksPool=0'] });
  try {
    const before = (await raw(server.url, '/w')).body.body;
    const mark = server.stdout().length;
    writeFileSync(file, 'routerAdd("GET", "/w", (e) => e.string(200, "v2"))\n');
    let after = '';
    for (const t = performance.now(); performance.now() - t < 10_000;) {
      await sleep(250);
      try { after = (await raw(server.url, '/w')).body.body; } catch { after = 'not answering'; }
      if (process.platform === 'win32' ? server.stdout().length > mark : after === 'v2') break;
    }
    await sleep(300);
    const printed = lines(server.stdout().slice(mark), { '<hooks>': dir }).filter((l) => !/^> /.test(l)).map((l) => l.replace(/^Server started at .*/, 'Server started at <url>'));
    return { status: 200, body: { before, after, printed } };
  } finally {
    await server.stop();
    rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}

// ---------- normalise and diff ----------
const ID = /^[a-z0-9]{15}$/, DATE = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z$/, COLID = /^pbc_\d+$/;
function norm(v, key) {
  if (key === '__execStart' && typeof v === 'string') return '<request start time>';
  if (typeof v === 'string') {
    if (ID.test(v)) return '<id>';
    if (DATE.test(v)) return '<date>';
    if (COLID.test(v)) return '<collectionId>';
    // ids and dates inside a longer text (a URL, a header, JSON written by a hook)
    return v.replace(/(?<![A-Za-z0-9_])[a-z0-9]{15}(?![A-Za-z0-9_])/g, '<id>')
      .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>');
  }
  if (Array.isArray(v)) return v.map((x) => norm(x));
  if (v && typeof v === 'object') return Object.fromEntries(Object.keys(v).sort().map((k) => [k, norm(v[k], k)]));
  return v;
}
function diff(a, b, path = '') {
  if (typeof a !== typeof b || Array.isArray(a) !== Array.isArray(b) || (a === null) !== (b === null)) return [`${path || '.'}: ${JSON.stringify(a)?.slice(0, 200)} vs ${JSON.stringify(b)?.slice(0, 200)}`];
  if (a && typeof a === 'object') {
    const out = [];
    for (const k of new Set([...Object.keys(a), ...Object.keys(b)])) {
      if (!(k in b)) out.push(`${path}.${k}: only in PocketBase`);
      else if (!(k in a)) out.push(`${path}.${k}: only in SmrutiBase`);
      else out.push(...diff(a[k], b[k], `${path}.${k}`));
    }
    return out;
  }
  return a === b ? [] : [`${path || '.'}: ${JSON.stringify(a)?.slice(0, 200)} vs ${JSON.stringify(b)?.slice(0, 200)}`];
}

// Differences known and explained (counted apart, never as identical).
const KNOWN = {
  'written() and status() after an answer, then a second answer': 'a second answer in one request: Go buffers a small '
    + 'answer and sets its length at the end, so it appends the second; SmrutiBase sends the first with its Content-Length '
    + 'and drops the rest',
};

const kindsArg = process.argv.find((a) => a.startsWith('--kinds='));
const scenarioOnly = process.argv.includes('--scenario-only');
const loadOnly = process.argv.includes('--load-only');
const runs = [];
for (const kind of kindsArg ? kindsArg.slice(8).split(',') : ['pb', 'sb']) {
  process.stdout.write(`Running the JavaScript hooks scenario on ${label(kind)}... `);
  const run = loadOnly ? { results: [], ms: 0 } : await scenario(kind);
  for (const [name, files, options] of scenarioOnly ? [] : loadCases) {
    if ((options?.lowerCase || options?.shortName) && process.platform !== 'win32') continue;
    for (const watch of [true, false]) run.results.push({ name: `load case (--hooksWatch=${watch}): ${name}`, ...loadCase(kind, files, watch, options) });
  }
  if (!scenarioOnly && !loadOnly) run.results.push({ name: `watcher: a hooks file changes (${process.platform === 'win32' ? 'Windows: a message' : 'a restart'})`, ...await watchCase(kind) });
  console.log(`${run.results.length} steps in ${run.ms} ms (scenario)`);
  runs.push(run);
}
const jsonArg0 = process.argv.find((a) => a.startsWith('--json='));
if (runs.length < 2) {
  if (jsonArg0) writeFileSync(jsonArg0.slice(7), JSON.stringify(runs[0].results, null, 2));
  process.exit(0);
}
const [pb, sb] = runs;
const rows = pb.results.map((p, i) => {
  const s = sb.results[i];
  const d = diff(norm(p.body), norm(s.body));
  return { step: p.name, pbStatus: p.status, sbStatus: s.status, same: p.status === s.status && d.length === 0, statusMatch: p.status === s.status, diffs: d };
});
const ok = rows.filter((x) => x.same).length;
const statusOk = rows.filter((x) => x.statusMatch).length;
const known = rows.filter((x) => !x.same && KNOWN[x.step]);
console.log('\n| # | Step | PocketBase | SmrutiBase | Result |\n|---|---|---|---|---|');
rows.forEach((x, i) => console.log(`| ${i + 1} | ${x.step.replaceAll('|', '\\|')} | ${x.pbStatus} | ${x.sbStatus} | ${x.same ? 'same' : KNOWN[x.step] ? 'known difference' : x.statusMatch ? 'body differs' : 'STATUS DIFFERS'} |`));
console.log(`\nIdentical: ${ok}/${rows.length}; known differences: ${known.length}; same status code: ${statusOk}/${rows.length}\n`);
for (const x of known) console.log(`Known: ${x.step}: ${KNOWN[x.step]}`);
for (const x of rows.filter((y) => !y.same && !KNOWN[y.step])) {
  console.log(`--- ${x.step} (${x.pbStatus} vs ${x.sbStatus})`);
  for (const d of x.diffs.slice(0, 12)) console.log('   ' + d);
  if (x.diffs.length > 12) console.log(`   ... ${x.diffs.length - 12} more`);
}
const jsonArg = process.argv.find((a) => a.startsWith('--json='));
if (jsonArg) writeFileSync(jsonArg.slice(7), JSON.stringify({ rows, pb: pb.results, sb: sb.results }, null, 2));
process.exitCode = ok + known.length === rows.length ? 0 : 1;
