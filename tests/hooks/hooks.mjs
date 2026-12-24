// The hooks suite: custom routes, middlewares and request hooks, the same scenario on PocketBase and SmrutiBase.
// PocketBase loads tests/hooks/pb_hooks/main.pb.js; SmrutiBase runs as tests/hooks/host, a C# program on the library
// that binds the same hooks (built here first). Each step's status, chosen headers and body are compared field by
// field after masking ids and dates, as the compat suite does.
// Usage: node tests/hooks/hooks.mjs [--json=out.json]
import { spawnSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from 'pocketbase';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { logsStored, sortEntries } from '../lib/logs.mjs';
import { label, root, startServer } from '../lib/servers.mjs';
import { mailParts, mailToken, startSmtp } from '../lib/smtp.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const HEADERS = ['content-type', 'content-disposition', 'location', 'x-hooks', 'x-early', 'x-stop', 'x-auth-hook', 'x-req-hook', 'x-frame-options',
  'access-control-allow-origin', 'content-length'];

function client(url) {
  const pb = new PocketBase(url);
  pb.autoCancellation(false);
  return pb;
}

async function step(results, name, fn) {
  let out;
  try {
    const r = await fn();
    out = r && typeof r === 'object' && 'status' in r && 'body' in r ? r : { status: 200, body: r };
  } catch (err) {
    out = err?.status !== undefined && err.response !== undefined
      ? { status: err.status, body: err.response }
      : { status: 'EXCEPTION', body: String(err?.stack ?? err) };
  }
  results.push({ name, ...out });
}

// A raw request: the status, the headers in HEADERS and the body (parsed when it is JSON).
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

// Opens GET /api/realtime and collects its SSE messages ({id, event, data}) in the background until close().
async function sse(base) {
  const ac = new AbortController();
  const res = await fetch(base + '/api/realtime', { signal: ac.signal });
  const headers = Object.fromEntries(HEADERS.map((k) => [k, res.headers.get(k)]).filter(([, v]) => v !== null));
  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  const events = [];
  let buf = '';
  const pump = (async () => {
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        buf += decoder.decode(value, { stream: true });
        for (let i; (i = buf.indexOf('\n\n')) >= 0;) {
          const msg = {};
          for (const line of buf.slice(0, i).split('\n')) msg[line.slice(0, line.indexOf(':'))] = line.slice(line.indexOf(':') + 1);
          events.push(msg);
          buf = buf.slice(i + 2);
        }
      }
    } catch { /* closed */ }
  })();
  const wait = async (count, ms = 3000) => {
    for (const t = performance.now(); events.length < count && performance.now() - t < ms;) await sleep(20);
  };
  await wait(1);
  const clientId = events[0] ? JSON.parse(events[0].data).clientId : '';
  return { status: res.status, headers, events, clientId, wait, close: async () => { ac.abort(); await pump; } };
}

async function scenario(kind) {
  const extraArgs = [];
  if (kind === 'pb') extraArgs.push(`--hooksDir=${join(root, 'tests', 'hooks', 'pb_hooks')}`);
  // Each server gets its own fake SMTP server (email tokens are read from the emails) and fake OAuth2 provider.
  const smtp = await startSmtp();
  const fake = await startOAuth2();
  // The terminate hooks write their notes here once the server is stopped (with SIGTERM; not on Windows).
  const terminateFile = join(tmpdir(), `hooks-terminate-${kind}-${process.pid}.txt`);
  rmSync(terminateFile, { force: true });
  const server = await startServer(kind, { extraArgs, env: { HOOKS_TERMINATE_FILE: terminateFile } });
  const r = [];
  try {
    const t0 = performance.now();
    const base = server.url;
    const su = client(base), user = client(base), guest = client(base);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    await su.settings.update({ batch: { enabled: true, maxRequests: 50, timeout: 3, maxBodySize: 0 } });
    const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
    await su.collections.create({ name: 'hooked', type: 'base', ...open, fields: [{ name: 'title', type: 'text' }, { name: 'note', type: 'text' }] });
    await su.collections.create({ name: 'audit', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'action', type: 'text' }] });
    const password = 'p' + randomBytes(18).toString('base64url');
    await su.collection('users').create({ email: 'hooks-user@example.test', password, passwordConfirm: password });
    await user.collection('users').authWithPassword('hooks-user@example.test', password);
    const ut = user.authStore.token, st = su.authStore.token;
    const get = (path, opts) => raw(base, path, opts);

    // ---- app hooks ----
    await step(r, 'bootstrap hooks: what OnBootstrap saw before and after the default action', () => get('/x/bootstrap'));

    // ---- cron jobs ----
    // The program's own jobs are added before the bootstrap, so they come between the system jobs in the list; GET
    // /api/crons sorts the system jobs last and the others by id, with Go's stable sort (over 20 jobs: its merge steps).
    await step(r, 'cron: the jobs in the order they were added', () => get('/x/crons'));
    await step(r, 'cron: GET /api/crons sorts them', () => get('/api/crons', { token: st }));
    await step(r, 'cron: run a job', () => get('/api/crons/store_job', { method: 'POST', token: st }));
    // One request after a pause (the request logs are compared too, so both servers get the same requests).
    await step(r, 'cron: the job ran (in the background)', async () => {
      await sleep(500);
      return get('/x/cron-store');
    });
    await step(r, 'cron: run a removed job', () => get('/api/crons/removed', { method: 'POST', token: st }));

    // ---- routes and middlewares ----
    await step(r, 'route with a path value', () => get('/x/hello/world?q=1'));
    await step(r, 'route with a token (early middleware sees no auth yet)', () => get('/x/hello/world', { token: ut }));
    await step(r, 'HEAD on a GET route', () => get('/x/hello/world', { method: 'HEAD' }));
    await step(r, 'trailing slash is another path', () => get('/x/hello/world/'));
    await step(r, 'path case matters', () => get('/X/hello/world'));
    await step(r, 'bad token on an open route', () => get('/x/hello/world', { token: 'not-a-token' }));
    await step(r, 'bad token on requireAuth', () => get('/x/auth', { token: 'not-a-token' }));
    await step(r, 'requireAuth: guest', () => get('/x/auth'));
    await step(r, 'requireAuth: user', () => get('/x/auth', { token: ut }));
    await step(r, 'requireAuth: superuser', () => get('/x/auth', { token: st }));
    await step(r, 'requireAuth(users): superuser', () => get('/x/users-only', { token: st }));
    await step(r, 'requireAuth(users): user', () => get('/x/users-only', { token: ut }));
    await step(r, 'requireSuperuserAuth: guest', () => get('/x/superuser'));
    await step(r, 'requireSuperuserAuth: user', () => get('/x/superuser', { token: ut }));
    await step(r, 'requireSuperuserAuth: superuser', () => get('/x/superuser', { token: st }));
    const own = user.authStore.record.id, other = 'other0000000000';
    await step(r, 'requireSuperuserOrOwnerAuth: guest', () => get(`/x/owner/${other}`));
    await step(r, 'requireSuperuserOrOwnerAuth: another record', () => get(`/x/owner/${other}`, { token: ut }));
    await step(r, 'requireSuperuserOrOwnerAuth: the owner', () => get(`/x/owner/${own}?fields=ok`, { token: ut }));
    await step(r, 'requireSuperuserOrOwnerAuth: a superuser', () => get(`/x/owner/${other}`, { token: st }));
    await step(r, 'requireSuperuserOrOwnerAuth: a parameter of another name, another record', () => get(`/x/owner/${own}/${other}`, { token: ut }));
    await step(r, 'requireSuperuserOrOwnerAuth: a parameter of another name, the owner', () => get(`/x/owner/${other}/${own}`, { token: ut }));
    await step(r, 'requireGuestOnly: guest', () => get('/x/guest'));
    await step(r, 'requireGuestOnly: user', () => get('/x/guest', { token: ut }));
    await step(r, 'requestInfo: JSON body', () => get('/x/echo?q=z', {
      method: 'POST', token: ut, headers: { 'content-type': 'application/json', 'x-probe': 'yes' },
      body: JSON.stringify({ a: 1, b: 'x', n: null, list: [1, 'two'], obj: { k: true } }),
    }));
    await step(r, 'requestInfo: form body', () => get('/x/echo', {
      method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'a=1&b=x&b=y&c=true&d=',
    }));
    await step(r, 'requestInfo: multipart body', () => {
      const form = new FormData();
      form.append('a', '1');
      form.append('b', 'x');
      form.append('b', 'y');
      form.append('file', new Blob(['hello']), 'hello.txt');
      return get('/x/echo', { method: 'POST', token: st, body: form });
    });
    await step(r, 'requestInfo: multipart @jsonPayload', () => {
      const form = new FormData();
      form.append('@jsonPayload', JSON.stringify({ j: [1, 2], s: 'v' }));
      form.append('plain', 'p');
      return get('/x/echo', { method: 'POST', body: form });
    });
    await step(r, 'requestInfo: form body and the query string', () => get('/x/echo?a=2&q=z&n=007', {
      method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'a=1&f=1.50&g=-0&h=1e3&i=12345678901234567890',
    }));
    // @jsonPayload is decoded over the form values (the query string's included), into each value's inferred type.
    const multipart = (values, json) => {
      const form = new FormData();
      for (const [k, v] of values) form.append(k, v);
      form.append('@jsonPayload', JSON.stringify(json));
      return form;
    };
    await step(r, 'requestInfo: multipart, query string and @jsonPayload', () =>
      get('/x/echo?a=2&q=z', { method: 'POST', body: multipart([['b', '1'], ['s', 'x'], ['t', 'true'], ['l', '1'], ['l', '2']], { b: 5, s: 'json', t: false, l: ['j'], k: 2 }) }));
    await step(r, 'requestInfo: @jsonPayload string over a form list', () =>
      get('/x/echo?a=2', { method: 'POST', body: multipart([['a', '1']], { a: 'not a list' }) }));
    await step(r, 'requestInfo: @jsonPayload string over a form number', () =>
      get('/x/echo', { method: 'POST', body: multipart([['b', '1']], { b: 'text' }) }));
    await step(r, 'requestInfo: @jsonPayload null over a form value', () =>
      get('/x/echo', { method: 'POST', body: multipart([['b', 'x']], { b: null }) }));
    await step(r, 'requestInfo: empty body', () => get('/x/echo', { method: 'POST' }));
    await step(r, 'requestInfo: invalid JSON', () => get('/x/echo', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{"a":' }));
    await step(r, 'requestInfo: JSON with text after the value', () => get('/x/echo', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{"a":1} trailing' }));
    await step(r, 'requestInfo: JSON array', () => get('/x/echo', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '[1]' }));
    await step(r, 'requestInfo: unsupported type', () => get('/x/echo', { method: 'POST', headers: { 'content-type': 'text/plain' }, body: '{}' }));
    await step(r, 'error with field data', () => get('/x/err/bad'));
    await step(r, 'error with any status', () => get('/x/err/api'));
    await step(r, 'error with the default message', () => get('/x/err/forbidden'));
    await step(r, 'text answer', () => get('/x/text'));
    await step(r, 'HTML answer', () => get('/x/html'));
    await step(r, 'JSON answer with ?fields', () => get('/x/fields?fields=a,b.c,list.x'));
    await step(r, 'JSON answer without ?fields', () => get('/x/fields'));
    await step(r, 'wildcard: several segments', () => get('/x/wild/a/b/c.txt'));
    await step(r, 'wildcard: empty', () => get('/x/wild/'));
    await step(r, 'wildcard: no trailing slash redirects', () => get('/x/wild?k=v'));
    await step(r, '{$}: exact', () => get('/x/exact/'));
    await step(r, '{$}: more segments', () => get('/x/exact/more'));
    await step(r, '{$}: no trailing slash redirects', () => get('/x/exact'));
    await step(r, 'subtree route: root', () => get('/x/sub/'));
    await step(r, 'subtree route: deeper path', () => get('/x/sub/deeper/path'));
    await step(r, 'subtree route: no trailing slash redirects', () => get('/x/sub'));
    await step(r, 'middleware order by priority', () => get('/x/order'));
    await step(r, 'middleware without next()', () => get('/x/nonext'));
    await step(r, 'redirect', () => get('/x/redirect'));
    await step(r, 'redirect with a non-3xx status', () => get('/x/redirect-bad'));
    await step(r, 'unknown GET path', () => get('/x/nothing'));
    await step(r, 'unknown POST path', () => get('/x/nothing', { method: 'POST' }));
    await step(r, 'wrong method', () => get('/x/hello/world', { method: 'POST' }));
    await step(r, 'DELETE on an unknown API path', () => get('/api/nothing', { method: 'DELETE' }));
    await step(r, 'CORS preflight', () => get('/x/hello/world', {
      method: 'OPTIONS', headers: { origin: 'http://localhost:4200', 'access-control-request-method': 'GET' },
    }));
    await step(r, 'plain OPTIONS', () => get('/x/hello/world', { method: 'OPTIONS' }));
    await step(r, 'CORS on a custom route', () => get('/x/text', { headers: { origin: 'http://localhost:4200' } }));
    await step(r, 'route saving a record: guest', () => get('/x/audit', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{"action":"ping"}' }));
    await step(r, 'route saving a record: user', () => get('/x/audit', { method: 'POST', token: ut, headers: { 'content-type': 'application/json' }, body: '{"action":"ping"}' }));

    // ---- record request hooks ----
    const hooked = user.collection('hooked');
    let first;
    await step(r, 'create: hook changes the record, model hook fills note', async () => (first = await hooked.create({ title: 'first' })));
    await step(r, 'create: hook refuses', () => hooked.create({ title: 'block' }));
    await step(r, 'create: hook reads the request body', () => hooked.create({ title: 'tagged', tag: 't1' }));
    await step(r, 'create: multipart body with a tag', () => {
      const form = new FormData();
      form.append('title', 'multi');
      form.append('tag', 'm1');
      return hooked.create(form);
    });
    let keep;
    await step(r, 'create: a record to keep', async () => (keep = await hooked.create({ title: 'keep me', note: 'mine' })));
    await step(r, 'list: hook changes the answer', () => hooked.getList(1, 20, { sort: 'title' }));
    await step(r, 'view: hook changes the answer', () => hooked.getOne(first?.id ?? 'x'));
    await step(r, 'view: the change is not saved', () => hooked.getList(1, 1, { filter: 'note = "viewed"' }).then((l) => l.totalItems));
    await step(r, 'update: hook changes the record', () => hooked.update(first?.id ?? 'x', { title: 'first2' }));
    await step(r, 'update: the change is saved', () => hooked.getList(1, 1, { filter: 'note = "updated by hook"' }).then((l) => l.totalItems));
    await step(r, 'update: ?fields on the answer', () => hooked.update(keep?.id ?? 'x', { note: 'x' }, { fields: 'title,note' }));
    await step(r, 'delete: hook refuses', () => hooked.delete(keep?.id ?? 'x'));
    await step(r, 'delete: hook lets it through', () => hooked.delete(first?.id ?? 'x'));
    await step(r, 'batch: create two', async () => {
      const b = user.createBatch();
      b.collection('hooked').create({ title: 'b1' });
      b.collection('hooked').create({ title: 'b2', tag: 'bt' });
      return b.send();
    });
    await step(r, 'batch: hook refuses the second', async () => {
      const b = user.createBatch();
      b.collection('hooked').create({ title: 'b3' });
      b.collection('hooked').create({ title: 'block' });
      return b.send();
    });
    await step(r, 'records after the steps', async () => (await su.collection('hooked').getFullList({ sort: 'title', fields: 'title,note' })));
    await step(r, 'audit records saved by hooks and routes', async () => (await guest.collection('audit').getFullList({ sort: 'action', fields: 'action' })).map((x) => x.action));

    // ---- auth request hooks (the "members" auth collection; X-Auth-Hook lists the hooks that ran) ----
    await su.settings.update({
      meta: { appURL: 'http://localhost:5173', senderName: 'Hooks', senderAddress: 'noreply@example.test' },
      smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, tls: false },
    });
    await su.collections.create({
      name: 'members', type: 'auth', listRule: 'id = @request.auth.id', viewRule: 'id = @request.auth.id', createRule: '',
      fields: [{ name: 'name', type: 'text' }, { name: 'note', type: 'text' }],
      otp: { enabled: true },
      oauth2: {
        enabled: true, mappedFields: { name: 'name' },
        providers: [{ name: 'github', clientId: 'cid-github', clientSecret: 'secret-github', ...fake.endpoints('github') }],
      },
    });
    const mpw = 'm' + randomBytes(12).toString('base64url'), mpw2 = mpw + '-2';
    const members = su.collection('members');
    const m1 = await members.create({ email: 'm1@members.test', password: mpw, passwordConfirm: mpw, name: 'Member One' });
    for (const [email, name] of [['deny@members.test', 'deny'], ['otp@members.test', 'Otp Member'], ['noverify@members.test', 'noverify']]) {
      await members.create({ email, password: mpw, passwordConfirm: mpw, name });
    }
    const mpath = '/api/collections/members';
    const json = (path, body, opts = {}) => get(mpath + path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body), ...opts });
    // Tokens differ between the servers, so an answer's token is shown as <token>.
    const masked = (res) => {
      const b = res.body.body;
      if (b && typeof b === 'object' && typeof b.token === 'string') b.token = '<token>';
      return res;
    };
    const tokenOf = (res) => res.body.body?.token ?? '';
    // Verification and password reset emails go out in the background; wait until the SMTP session ends.
    let mailTok = null;
    const mailed = async (to) => {
      const m = await smtp.waitFor((x) => x.to.includes(to));
      mailTok = mailToken(m.raw);
      await smtp.idle();
      await sleep(200);
      return m;
    };
    let m1Token = '';
    await step(r, 'auth hooks: password sign-in', async () => {
      const res = await json('/auth-with-password', { identity: 'm1@members.test', password: mpw });
      m1Token = tokenOf(res);
      return masked(res);
    });
    await step(r, 'auth hooks: wrong password', () => json('/auth-with-password', { identity: 'm1@members.test', password: 'wrong-pass-1' }));
    await step(r, 'auth hooks: the hook finds the record for an unknown identity', () => json('/auth-with-password', { identity: 'alias', password: mpw }).then(masked));
    await step(r, 'auth hooks: unknown identity', () => json('/auth-with-password', { identity: 'nobody', password: mpw }));
    await step(r, 'auth hooks: the password hook refuses', () => json('/auth-with-password', { identity: 'm1@members.test', password: 'blocked-pass-1' }));
    await step(r, 'auth hooks: the auth hook refuses', () => json('/auth-with-password', { identity: 'deny@members.test', password: mpw }));
    await step(r, 'auth hooks: auth refresh', () => get(mpath + '/auth-refresh', { method: 'POST', token: m1Token }).then(masked));
    await step(r, 'auth hooks: impersonate, the auth hook answers first', () => get(`${mpath}/impersonate/${m1.id}?custom=1`, { method: 'POST', token: st }));
    await step(r, 'auth hooks: impersonate', () => json(`/impersonate/${m1.id}`, { duration: 60 }, { token: st }).then(masked));
    let otpId = '';
    await step(r, 'auth hooks: request OTP, the hook sets the code', async () => {
      smtp.clear();
      const res = await json('/request-otp', { email: 'otp@members.test' });
      otpId = res.body.body?.otpId ?? '';
      const m = await mailed('otp@members.test'); // the OTP's sentTo is saved once the email is sent
      res.body.mailHasCode = JSON.stringify(mailParts(m.raw)).includes('135790');
      return res;
    });
    await step(r, 'auth hooks: request OTP for an unknown email', () => json('/request-otp', { email: 'nobody@members.test' }));
    await step(r, 'auth hooks: OTP sign-in with a wrong code', () => json('/auth-with-otp', { otpId, password: '000000' }));
    await step(r, 'auth hooks: OTP sign-in', () => json('/auth-with-otp', { otpId, password: '135790' }).then(masked));
    const github = (code, id, login, email) => fake.code(code, {
      userinfo: { body: { id, login, name: login + ' name', avatar_url: '' } },
      emails: { body: [{ email, verified: true, primary: true }] },
    });
    const oauth2 = (code) => json('/auth-with-oauth2', { provider: 'github', code, codeVerifier: 'verifier-1', redirectURL: 'http://localhost:5173/callback' }).then(masked);
    await step(r, 'auth hooks: OAuth2 sign-up, the hook changes the user and createData', () => oauth2(github('h-1', 901, 'octo', 'octo@members.test')));
    await step(r, 'auth hooks: OAuth2 sign-in again', () => oauth2(github('h-2', 901, 'octo', 'octo@members.test')));
    await step(r, 'auth hooks: the OAuth2 record as stored', () => members.getFirstListItem('email = "octo@members.test"', { fields: 'name,note,verified' }));
    await step(r, 'auth hooks: request verification', async () => {
      smtp.clear();
      const res = await json('/request-verification', { email: 'm1@members.test' });
      res.body.mailed = !!(await mailed('m1@members.test')) && !!mailTok;
      return res;
    });
    await step(r, 'auth hooks: confirm verification', () => json('/confirm-verification', { token: mailTok }));
    await step(r, 'auth hooks: the verification hook refuses', async () => {
      smtp.clear();
      await json('/request-verification', { email: 'noverify@members.test' });
      await mailed('noverify@members.test');
      return json('/confirm-verification', { token: mailTok });
    });
    await step(r, 'auth hooks: request password reset', async () => {
      smtp.clear();
      const res = await json('/request-password-reset', { email: 'm1@members.test' });
      res.body.mailed = !!(await mailed('m1@members.test')) && !!mailTok;
      return res;
    });
    await step(r, 'auth hooks: confirm password reset', () => json('/confirm-password-reset', { token: mailTok, password: mpw2, passwordConfirm: mpw2 }));
    let m1Token2 = '';
    await step(r, 'auth hooks: sign in with the new password', async () => {
      const res = await json('/auth-with-password', { identity: 'm1@members.test', password: mpw2 });
      m1Token2 = tokenOf(res);
      return masked(res);
    });
    await step(r, 'auth hooks: the email change hook refuses', () => json('/request-email-change', { newEmail: 'blocked@members.test' }, { token: m1Token2 }));
    await step(r, 'auth hooks: request email change', async () => {
      smtp.clear();
      const res = await json('/request-email-change', { newEmail: 'm1new@members.test' }, { token: m1Token2 });
      res.body.mailed = !!(await mailed('m1new@members.test')) && !!mailTok;
      return res;
    });
    await step(r, 'auth hooks: confirm email change', () => json('/confirm-email-change', { token: mailTok, password: mpw2 }));
    await step(r, 'auth hooks: member one as stored', () => members.getOne(m1.id, { fields: 'email,name,note,verified' }));
    await step(r, 'auth hooks: MFA asks for a second sign-in', async () => {
      await su.collections.update('members', { mfa: { enabled: true } });
      return json('/auth-with-password', { identity: 'm1new@members.test', password: mpw2 });
    });

    // ---- collection, settings, file, realtime and batch request hooks (X-Req-Hook lists the hooks that ran) ----
    const sjson = (path, method, body) => get(path, { method, token: st, headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
    const fileField = { name: 'doc', type: 'file', maxSelect: 1, maxSize: 1000 };
    await step(r, 'collection hooks: create, the hook sets a rule', () => sjson('/api/collections', 'POST', { name: 'hooked_files', type: 'base', viewRule: '', fields: [fileField] }));
    await step(r, 'collection hooks: the hook refuses a create', () => sjson('/api/collections', 'POST', { name: 'hooked_blocked', type: 'base' }));
    await step(r, 'collection hooks: update, the hook sets a rule', () => sjson('/api/collections/hooked_files', 'PATCH', { updateRule: '' }));
    await step(r, 'collection hooks: view', () => get('/api/collections/hooked_files', { token: st }));
    const listPath = '/api/collections?filter=' + encodeURIComponent("name ~ 'hooked_'");
    await step(r, 'collection hooks: list, the hook renames the listed ones', () => get(listPath + '&hook=1', { token: st }));
    await step(r, 'collection hooks: the cached collection keeps its name', () => get(listPath, { token: st }));
    await step(r, 'collection hooks: the hook refuses a delete', async () => {
      await sjson('/api/collections', 'POST', { name: 'hooked_keep', type: 'base' });
      return get('/api/collections/hooked_keep', { method: 'DELETE', token: st });
    });
    await step(r, 'collection hooks: delete', async () => {
      await sjson('/api/collections', 'POST', { name: 'hooked_gone', type: 'base' });
      return get('/api/collections/hooked_gone', { method: 'DELETE', token: st });
    });
    await step(r, 'settings hooks: list, the hook changes the answer', () => get('/api/settings?hook=1&fields=meta.appName', { token: st }));
    await step(r, 'settings hooks: list', () => get('/api/settings?fields=meta.appName', { token: st }));
    await step(r, 'settings hooks: update, the hook changes the new settings', () => sjson('/api/settings?hook=1&fields=meta.appName', 'PATCH', { meta: { appName: 'Hooks App' } }));
    await step(r, 'settings hooks: the hook refuses an update', () => sjson('/api/settings', 'PATCH', { meta: { appName: 'Blocked' } }));
    await step(r, 'settings hooks: the stored settings', () => get('/api/settings?fields=meta.appName', { token: st }));

    const upload = new FormData();
    upload.append('doc', new Blob(['hello hooks'], { type: 'text/plain' }), 'note.txt');
    const stored = await su.collection('hooked_files').create(upload);
    const filePath = `/api/files/hooked_files/${stored.id}/${stored.doc}`;
    // The stored name ends with a random suffix, so it is shown as <file>.
    const download = async (query) => {
      const res = await get(filePath + query);
      if (res.body.headers['content-disposition']) res.body.headers['content-disposition'] = res.body.headers['content-disposition'].replace(stored.doc, '<file>');
      return res;
    };
    const tokenMasked = (res) => {
      if (res.body.body?.token && res.body.body.token !== 'hooked-token') res.body.body.token = '<token>';
      return res;
    };
    await step(r, 'file hooks: token', () => get('/api/files/token', { method: 'POST', token: ut }).then(tokenMasked));
    await step(r, 'file hooks: the hook changes the token', () => get('/api/files/token?hook=1', { method: 'POST', token: ut }).then(tokenMasked));
    await step(r, 'file hooks: token for a superuser (the hook is for users)', () => get('/api/files/token', { method: 'POST', token: st }).then(tokenMasked));
    await step(r, 'file hooks: download', () => download(''));
    await step(r, 'file hooks: download, a thumb of a text file', () => download('?thumb=100x100'));
    await step(r, 'file hooks: download, a thumb size that is not allowed', () => download('?thumb=50x50'));
    await step(r, 'file hooks: the hook renames the served file', () => download('?rename=1'));
    await step(r, 'file hooks: the hook refuses a download', () => download('?deny=1'));

    const rt = await sse(base);
    const rtSubscribe = (subscriptions) => get('/api/realtime', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ clientId: rt.clientId, subscriptions }) });
    try {
      await step(r, 'realtime hooks: connect', () => ({
        status: rt.status,
        body: { headers: rt.headers, events: rt.events.map((m) => ({ id: m.id === rt.clientId, event: m.event, data: m.data === JSON.stringify({ clientId: rt.clientId }) })) },
      }));
      await step(r, 'realtime hooks: subscribe, the hook drops a subscription', () => rtSubscribe(['hooked/*', 'audit/*']));
      await step(r, 'realtime hooks: the hook refuses a subscription', () => rtSubscribe(['refuse']));
      await step(r, 'realtime hooks: the messages, renamed or dropped by the hook', async () => {
        await guest.collection('hooked').create({ title: 'drop me' });
        await guest.collection('hooked').create({ title: 'rt one' });
        await rt.wait(2);
        await sleep(500); // nothing else may arrive (the audit records' events, the dropped message)
        return rt.events.slice(1).map((m) => ({ id: m.id === rt.clientId, event: m.event, data: JSON.parse(m.data) }));
      });
    } finally {
      await rt.close();
    }

    const batch = (requests) => get('/api/batch', { method: 'POST', token: ut, headers: { 'content-type': 'application/json' }, body: JSON.stringify({ requests }) });
    await step(r, 'batch hooks: the hook changes an item', () => batch([{ method: 'POST', url: '/api/collections/hooked/records', body: { title: 'bb' } }]));
    await step(r, 'batch hooks: the hook refuses', () => batch([{ method: 'POST', url: '/api/collections/hooked/records?refuse=1', body: { title: 'x' } }]));

    // ---- record enrich hooks (the "enriched" collection and the "enriched_users" auth collection) ----
    // The handlers add custom data (the request's context and viewer), hide "note" and show the hidden "secret". They
    // refuse the records titled "fail" (an API error) and "crash" (a plain error) unless the request asks with ?safe=1.
    const ec = await su.collections.create({
      name: 'enriched', type: 'base', ...open,
      fields: [{ name: 'title', type: 'text' }, { name: 'secret', type: 'text', hidden: true }, { name: 'note', type: 'text' }],
    });
    await su.collections.update('enriched', { fields: [...ec.fields, { name: 'parent', type: 'relation', collectionId: ec.id, maxSelect: 1 }] });
    const enriched = user.collection('enriched');
    const safe = { query: { safe: '1' } };
    let e1;
    await step(r, 'enrich hooks: create', async () => (e1 = await enriched.create({ title: 'one', secret: 's1', note: 'n1' })));
    await step(r, 'enrich hooks: create with ?expand (the related record is enriched too)', () => enriched.create({ title: 'two', parent: e1?.id }, { expand: 'parent' }));
    await step(r, 'enrich hooks: list with ?expand', () => enriched.getList(1, 20, { sort: 'title', expand: 'parent' }));
    await step(r, 'enrich hooks: view', () => enriched.getOne(e1?.id ?? 'x'));
    await step(r, 'enrich hooks: update', () => enriched.update(e1?.id ?? 'x', { note: 'n2' }));
    await step(r, 'enrich hooks: list as a superuser (every field shown)', () => su.collection('enriched').getList(1, 20, { sort: 'title', expand: 'parent' }));
    await step(r, 'enrich hooks: list as a guest, ?fields picks custom data', () =>
      guest.collection('enriched').getList(1, 20, { sort: 'title', expand: 'parent', fields: 'title,ctx,viewer,expand.parent.ctx' }));
    await step(r, 'enrich hooks: the hook refuses a created record (API error)', () => enriched.create({ title: 'fail' }));
    await step(r, 'enrich hooks: a hook error that is not an API error', () => enriched.create({ title: 'crash' }));
    await step(r, 'enrich hooks: the refused records were saved', () => su.collection('enriched').getFullList({ sort: 'title', fields: 'title', ...safe }));
    await step(r, 'enrich hooks: list, the hook refuses a record', () => enriched.getList(1, 20, { filter: 'title = "fail"' }));
    await step(r, 'enrich hooks: list, a hook error that is not an API error', () => enriched.getList(1, 20, { filter: 'title = "crash"' }));
    await step(r, 'enrich hooks: view, the hook refuses', async () => {
      const failed = await su.collection('enriched').getFirstListItem('title = "fail"', safe);
      return enriched.getOne(failed.id);
    });
    await step(r, 'enrich hooks: ?expand leaves out a related record the hook refuses', async () => {
      const failed = await su.collection('enriched').getFirstListItem('title = "fail"', safe);
      await enriched.create({ title: 'child', parent: failed.id });
      return enriched.getList(1, 20, { filter: 'title = "child"', expand: 'parent' });
    });

    const ert = await sse(base);
    try {
      const options = encodeURIComponent(JSON.stringify({ query: { expand: 'parent' } }));
      await step(r, 'enrich hooks: realtime subscribe', () => get('/api/realtime', {
        method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ clientId: ert.clientId, subscriptions: ['enriched/*?options=' + options] }),
      }));
      await step(r, 'enrich hooks: realtime messages (a refused record is not sent)', async () => {
        await enriched.create({ title: 'fail' }).catch(() => {});
        await enriched.create({ title: 'rt', parent: e1?.id });
        await ert.wait(2);
        await sleep(500); // nothing else may arrive (the refused record's event)
        return ert.events.slice(1).map((m) => ({ id: m.id === ert.clientId, event: m.event, data: JSON.parse(m.data) }));
      });
    } finally {
      await ert.close();
    }

    await su.collections.create({ name: 'enriched_users', type: 'auth', fields: [{ name: 'name', type: 'text' }] });
    const epw = 'e' + randomBytes(12).toString('base64url');
    for (const [email, name] of [['eu1@example.test', 'eu one'], ['eufail@example.test', 'fail']]) {
      await su.collection('enriched_users').create({ email, password: epw, passwordConfirm: epw, name }, safe);
    }
    const eauth = (identity, query = '') => get('/api/collections/enriched_users/auth-with-password' + query, {
      method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity, password: epw }),
    }).then((res) => {
      if (typeof res.body.body?.token === 'string') res.body.body.token = '<token>';
      return res;
    });
    await step(r, 'enrich hooks: auth answer (the signed-in record is the auth)', () => eauth('eu1@example.test'));
    await step(r, 'enrich hooks: auth answer, the hook refuses', () => eauth('eufail@example.test'));
    await step(r, 'enrich hooks: auth answer with a failing ?expand', () => eauth('eu1@example.test', '?expand=nope,name.x'));

    // ---- the app and record API (B9 step 8): record values, finders, DB(), settings, the logger, mail ----
    // "rv" has every field type and "rvu" is an auth collection; the routes answer [label, value] pairs.
    await su.collections.create({
      name: 'rv', type: 'base', listRule: '', viewRule: '',
      fields: [
        { name: 'title', type: 'text' }, { name: 'code', type: 'text', autogeneratePattern: '[a-z]{5}' },
        { name: 'count', type: 'number' }, { name: 'flag', type: 'bool' }, { name: 'when', type: 'date' },
        { name: 'tags', type: 'select', values: ['a', 'b', 'c', 'x'], maxSelect: 4 }, { name: 'one', type: 'select', values: ['a', 'b', 'c'], maxSelect: 1 },
        { name: 'data', type: 'json' }, { name: 'loc', type: 'geoPoint' }, { name: 'docs', type: 'file', maxSelect: 5, maxSize: 1000000 },
        { name: 'rel', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 5 },
        { name: 'note', type: 'editor' }, { name: 'site', type: 'url' }, { name: 'mail', type: 'email' },
      ],
    });
    await su.collections.create({ name: 'rvu', type: 'auth', fields: [{ name: 'name', type: 'text' }] });
    for (const [title, count, flag] of [['a', 1, false], ['b', 2, true], ['c', 3, false], ['it\'s "q"', 4, true]]) {
      await su.collection('rv').create({ title, count, flag });
    }
    // Stored file names end in 10 random characters.
    const files = (res) => JSON.parse(JSON.stringify(res).replace(/_[a-z0-9]{10}\.(txt|gif)/g, '_<random>.$1'));
    // ---- values nested as deep as Go reads them ----
    // The host's threads have .NET's default stack, as a developer's own server has (the smrutibase program's is bigger).
    {
      const nested = '{"a":'.repeat(9000) + '1' + '}'.repeat(9000), list = '['.repeat(9000) + '1' + ']'.repeat(9000);
      const rule = '@request.body.data = title || @request.body.data != title';
      await su.collections.create({ name: 'nested', type: 'base', listRule: '', viewRule: '', createRule: rule, fields: [{ name: 'title', type: 'text' }, { name: 'data', type: 'json', maxSize: 100000 }] });
      await su.collections.create({ name: 'nestedauth', type: 'auth' });
      // the answers are too deep to compare as values: their length and hash are
      const send = async (method, path, body, token) => {
        const res = await fetch(base + path, { method, body, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) } });
        let text = await res.text();
        // a list picked with ?fields= has its keys in random order (a Go map): only its items are compared
        const at = text.indexOf('"items":[') + 8;
        if (at > 8) for (let i = at, open = 0; i < text.length; i++) if ('[{'.includes(text[i])) open++; else if (']}'.includes(text[i]) && --open === 0) { text = text.slice(at, i + 1); break; }
        return { status: res.status, body: `${text.length} bytes, sha256 ${createHash('sha256').update(text).digest('hex')}` };
      };
      const records = '/api/collections/nested/records';
      await step(r, 'nested values: a rule on an object in the body', () => send('POST', `${records}?fields=data`, `{"title":"a","data":${nested}}`));
      await step(r, 'nested values: a rule on a list in the body', () => send('POST', `${records}?fields=data`, `{"title":"b","data":${list}}`));
      await step(r, 'nested values: a list with a filter on one', () => send('GET', `${records}?fields=data&filter=${encodeURIComponent('data.a.a != null')}`));
      await step(r, 'nested values: a path of 3,000 fields', () => send('GET', `${records}?filter=${encodeURIComponent('title="a"')}&fields=data${'.a'.repeat(3000)}`));
      await step(r, 'nested values: a batch', () => send('POST', '/api/batch', `{"requests":[{"method":"POST","url":"${records}?fields=data","body":{"title":"c","data":${nested}}}]}`));
      await step(r, 'nested values: a sign-in with an unknown member', () => send('POST', '/api/collections/users/auth-with-password', `{"identity":"a","password":"b","more":${nested}}`));
      await step(r, 'nested values: the settings with an unknown member', () => send('PATCH', '/api/settings?nested=1&fields=meta.appName', `{"more":${nested}}`, st));
      const provider = `{"oauth2":{"enabled":true,"providers":[{"name":"google","clientId":"a","clientSecret":"b","extra":{"more":${nested}}}]}}`;
      await step(r, 'nested values: a provider\'s extra data', () => send('PATCH', '/api/collections/nestedauth?fields=name', provider, st));
      await step(r, 'nested values: the same, merged into what is stored', () => send('PATCH', '/api/collections/nestedauth?fields=oauth2.providers.extra', provider, st));
      await step(r, 'nested values: an import with unknown members', () => send('PUT', '/api/collections/import', `{"collections":[{"name":"nested2","type":"base","fields":[{"name":"a","type":"text","more":${nested}}]}]}`, st));
      await step(r, 'nested values: a filter of 1,500 parentheses', () => send('GET', `${records}?filter=${'('.repeat(1500)}title=1${')'.repeat(1500)}`));
    }

    await step(r, 'record API: setters and getters on a new record', () => get('/x/rv/set', { token: st }));
    await step(r, 'record API: files set by a program, saved, then one removed', () => get('/x/rv/save', { method: 'POST', token: st }).then(files));
    await step(r, 'record API: auth helpers and passwords', () => get('/x/rv/auth', { method: 'POST', token: st }));
    await step(r, 'app API: finders', () => get('/x/rv/find', { token: st }));
    await step(r, 'app API: errors', () => get('/x/rv/errors', { token: st }));
    await step(r, 'app API: DB() queries', () => get('/x/rv/db', { token: st }));
    await step(r, 'app API: settings and the logger', () => get('/x/rv/settings', { token: st }));
    smtp.clear();
    await step(r, 'app API: a mail through NewMailClient (cc, bcc, a header, attachments)', async () => {
      const res = await get('/x/rv/mail', { method: 'POST', token: st });
      const m = await smtp.waitFor((x) => x.to.includes('to1@example.test'));
      return { res, envelope: { from: m.from, to: m.to }, mime: normMime(m.raw) };
    });

    // ---- request logs of the steps above ----
    await logsStored(base, st);
    await step(r, 'request logs', async () => {
      const urls = ['/x/', '/hooked/', '/members/', '/api/batch', '/api/nothing', 'hooked_', '/api/settings', '/api/files', '/api/realtime'];
      const list = await su.logs.getList(1, 500, { filter: urls.map((u) => `data.url ~ '${u}'`).join(' || ') });
      // A JSON syntax error's text is the parser's own (Go's jsontext or .NET's), so it is masked. Go's json v2 picks
      // "cannot" or "unable to" for its type errors once per process, at random (errorModalVerb), so PocketBase writes
      // either; SmrutiBase always writes "cannot".
      const text = (v) => (typeof v === 'string' && v.startsWith('jsontext:') ? '<jsontext error>'
        : JSON.stringify(norm(v ?? null)).replaceAll('json: unable to ', 'json: cannot '));
      return list.items.map((l) => [l.data.method, l.data.url, l.data.status, `L${l.level}`, l.data.auth, 'error' in l.data ? text(l.data.error) : '-',
        'details' in l.data ? text(l.data.details) : '-'].join(' '))
        .map((s) => s.replace(/\/[a-z0-9]{15}(?=$|[/? ])/g, '/<id>').replace(/\/note_[a-z0-9]{10}\.txt/g, '/<file>')).sort();
    });
    await step(r, 'enrich hooks: request logs (no details: a plain error\'s text differs between JavaScript and C#)', async () => {
      const list = await su.logs.getList(1, 200, { filter: "data.url ~ '/enriched'" });
      return list.items.map((l) => [l.data.method, l.data.url, l.data.status, `L${l.level}`, l.data.auth, JSON.stringify(l.data.error ?? '-')].join(' '))
        .map((s) => s.replace(/\/[a-z0-9]{15}(?=$|[/? ])/g, '/<id>')).sort();
    });
    await step(r, 'enrich hooks: the warnings logged for failed expands', async () => {
      const list = await su.logs.getList(1, 50, { filter: 'level = 4', sort: 'created' });
      return sortEntries(list.items.map((l) => [l.message, l.data]));
    });
    await step(r, 'app API: the logger\'s entries', async () => {
      const list = await su.logs.getList(1, 50, { filter: "message ~ 'hooks-logger'", sort: 'message' });
      return list.items.map((l) => [l.level, l.message, l.data]);
    });
    // Last: stop the server. On Linux and macOS that sends SIGTERM, so OnTerminate fires (after the server has stopped,
    // then OnBootstrapClear inside its default action). On Windows the test can only kill the process;
    // tests/probe/terminate-probe.mjs sends Ctrl+C there instead.
    await step(r, 'terminate hooks: the order on stop (SIGTERM)', async () => {
      if (process.platform === 'win32') return 'skipped on Windows: the test can only kill the server there (see tests/probe/terminate-probe.mjs)';
      await server.stop();
      return existsSync(terminateFile) ? readFileSync(terminateFile, 'utf8') : 'no file: OnTerminate did not run';
    });
    return { results: r, ms: Math.round(performance.now() - t0) };
  } finally {
    rmSync(terminateFile, { force: true });
    await server.stop();
    await smtp.stop();
    await fake.stop();
  }
}

// A raw mail as mailyak writes it, comparable: the boundaries, the date and the Message-ID's random part masked, and
// the top-level headers sorted (Go writes the custom headers in map order).
function normMime(raw) {
  const boundaries = [];
  let text = raw.replace(/[0-9a-f]{60}/g, (b) => {
    if (!boundaries.includes(b)) boundaries.push(b);
    return `<boundary${boundaries.indexOf(b) + 1}>`;
  });
  text = text.replace(/^Date: .*$/m, 'Date: <date>').replace(/^Message-ID: <[A-Za-z0-9]{15}@/m, 'Message-ID: <<random>@');
  const end = text.indexOf('\r\n\r\n');
  const headers = [];
  for (const line of text.slice(0, end).split('\r\n')) {
    if (/^[ \t]/.test(line) && headers.length > 0) headers[headers.length - 1] += '\r\n' + line;
    else headers.push(line);
  }
  return { headers: headers.sort(), body: text.slice(end + 4).split('\r\n') };
}

// ---------- normalise and diff ----------
const ID = /^[a-z0-9]{15}$/, DATE = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z$/, COLID = /^pbc_\d+$/;
function norm(v, key) {
  if (typeof v === 'string') {
    if (ID.test(v)) return '<id>';
    if (DATE.test(v)) return '<date>';
    if (COLID.test(v)) return '<collectionId>';
    return v;
  }
  if (Array.isArray(v)) return v.map((x) => norm(x, key));
  if (v && typeof v === 'object') return Object.fromEntries(Object.keys(v).sort().map((k) => [k, norm(v[k], k)]));
  return v;
}
function diff(a, b, path = '') {
  if (typeof a !== typeof b || Array.isArray(a) !== Array.isArray(b) || (a === null) !== (b === null)) return [`${path || '.'}: ${JSON.stringify(a)?.slice(0, 160)} vs ${JSON.stringify(b)?.slice(0, 160)}`];
  if (a && typeof a === 'object') {
    const out = [];
    for (const k of new Set([...Object.keys(a), ...Object.keys(b)])) {
      if (!(k in b)) out.push(`${path}.${k}: only in PocketBase`);
      else if (!(k in a)) out.push(`${path}.${k}: only in SmrutiBase`);
      else out.push(...diff(a[k], b[k], `${path}.${k}`));
    }
    return out;
  }
  return a === b ? [] : [`${path || '.'}: ${JSON.stringify(a)?.slice(0, 160)} vs ${JSON.stringify(b)?.slice(0, 160)}`];
}

// The SmrutiBase side is the C# host on the library.
const build = spawnSync('dotnet', ['build', join(root, 'tests', 'hooks', 'host'), '-c', 'Release', '-v', 'q', '-nologo'], { encoding: 'utf8' });
if (build.status !== 0) throw new Error(`building tests/hooks/host failed:\n${build.stdout}${build.stderr}`);
process.env.SMRUTIBASE_EXE = join(root, 'tests', 'hooks', 'host', 'bin', 'Release', 'net11.0', 'hookshost' + (process.platform === 'win32' ? '.exe' : ''));

const runs = [];
for (const kind of ['pb', 'sb']) {
  process.stdout.write(`Running the hooks scenario on ${label(kind)}... `);
  const run = await scenario(kind);
  console.log(`${run.results.length} steps in ${run.ms} ms`);
  runs.push(run);
}
const [pb, sb] = runs;
const rows = pb.results.map((p, i) => {
  const s = sb.results[i];
  const d = diff(norm(p.body), norm(s.body));
  return { step: p.name, pbStatus: p.status, sbStatus: s.status, same: p.status === s.status && d.length === 0, statusMatch: p.status === s.status, diffs: d };
});
const ok = rows.filter((x) => x.same).length;
const statusOk = rows.filter((x) => x.statusMatch).length;
console.log('\n| # | Step | PocketBase | SmrutiBase | Result |\n|---|---|---|---|---|');
rows.forEach((x, i) => console.log(`| ${i + 1} | ${x.step.replaceAll('|', '\\|')} | ${x.pbStatus} | ${x.sbStatus} | ${x.same ? 'same' : x.statusMatch ? 'body differs' : 'STATUS DIFFERS'} |`));
console.log(`\nIdentical: ${ok}/${rows.length}; same status code: ${statusOk}/${rows.length}\n`);
for (const x of rows.filter((y) => !y.same)) {
  console.log(`--- ${x.step} (${x.pbStatus} vs ${x.sbStatus})`);
  for (const d of x.diffs.slice(0, 12)) console.log('   ' + d);
  if (x.diffs.length > 12) console.log(`   ... ${x.diffs.length - 12} more`);
}
const jsonArg = process.argv.find((a) => a.startsWith('--json='));
if (jsonArg) writeFileSync(jsonArg.slice(7), JSON.stringify({ rows, pb: pb.results, sb: sb.results }, null, 2));
// The terminate step must show the hooks really ran (two servers that wrote nothing would also compare as the same).
const terminateIndex = pb.results.findIndex((x) => x.name.startsWith('terminate hooks'));
let terminateOk = true;
if (process.platform !== 'win32' && terminateIndex >= 0) {
  const expected = 'terminate(restart=false);bootstrap-clear(true);cleared(false);done';
  console.log(`Terminate hooks on SIGTERM: PocketBase ${JSON.stringify(pb.results[terminateIndex].body)}, SmrutiBase ${JSON.stringify(sb.results[terminateIndex].body)}`);
  terminateOk = pb.results[terminateIndex].body === expected && sb.results[terminateIndex].body === expected;
  if (!terminateOk) console.log(`--- the terminate step should read ${JSON.stringify(expected)} on both servers`);
}
process.exitCode = ok === rows.length && terminateOk ? 0 : 1;
