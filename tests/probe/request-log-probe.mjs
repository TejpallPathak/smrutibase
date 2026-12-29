// Probe: the request log entries (level, status, error, details) PocketBase writes when:
//   1. a body can't be bound into a route's form (Go's json v2 errors with the member's JSON pointer and Go type),
//   2. a form value can't be bound (a repeated key, strconv.ParseInt for an int field) and a few JSON edge cases,
//   3. a collection body has a member of the wrong type or an unknown field type (create and update; a collection's own
//      decode matches only exact names),
//   4. a route answers first and fails after (the 204 and the dummy 200 against email enumeration), and answers
//      written without a body (204, 304, 412, HEAD),
//   5. checks fail (records, collections, settings, sign-in, emails, backups): the answer makes each message a
//      sentence, the log keeps the validator's own text ("cannot be blank", "Must be at least 8 character(s)").
// Each section runs on its own server and prints its answers, then its log entries, with ids, tokens, ports, dates and
// random file names masked. Go's json v2 writes "cannot" or "unable to" in its type errors, chosen once per process
// at random (errorModalVerb), so "unable to" is printed as "cannot" (SmrutiBase always writes "cannot").
// Usage: node tests/probe/request-log-probe.mjs [pb|sb]
// Expected differences: none.
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { EventSource } from 'eventsource';
import { LOG_MARK, logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';
import { startSmtp, mailToken } from '../lib/smtp.mjs';
import { startS3 } from '../lib/s3.mjs';

globalThis.EventSource ??= EventSource;
const kind = process.argv[2] ?? 'pb';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function masker() {
  const ids = new Map();
  return (s) => String(s)
    .replaceAll('json: unable to ', 'json: cannot ')
    .replace(/[a-z0-9]+_[a-z0-9]{10}\.txt/g, '<file>.txt')
    .replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>')
    .replace(/127\.0\.0\.1:\d+/g, '<host>')
    .replace(/\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}Z/g, '<date>')
    .replace(/[a-z0-9]{15}/g, (m) => {
      if (!ids.has(m)) ids.set(m, `<id${ids.size + 1}>`);
      return ids.get(m);
    });
}

async function section(title, run, filter) {
  console.log(`## ${title}`);
  const srv = await startServer(kind);
  try {
    const su = new PocketBase(srv.url);
    await su.collection('_superusers').authWithPassword(srv.email, srv.password);
    const mask = masker();
    await run({ srv, su, st: su.authStore.token, mask });
    await logsStored(srv.url, su.authStore.token);
    const list = [];
    for (let page = 1; ; page++) {
      const res = await su.logs.getList(page, 500, { filter: `data.url !~ '/api/logs' && data.url !~ '${LOG_MARK}' && (${filter})`, sort: 'created' });
      list.push(...res.items);
      if (page >= res.totalPages) break;
    }
    for (const l of list) {
      const { error, details } = l.data;
      console.log(`L${l.level}`, l.data.method, mask(l.data.url), l.data.status, mask(JSON.stringify({ error, details })));
    }
  } finally {
    await srv.stop();
  }
}

// One raw request; prints the status and the start of the answer.
async function send(ctx, method, path, contentType, body, token) {
  const headers = {};
  if (contentType) headers['content-type'] = contentType;
  if (token) headers.authorization = token;
  const res = await fetch(ctx.srv.url + path, { method, headers, body });
  const text = await res.text();
  console.log(`${method} ${ctx.mask(path)} ${body === undefined ? '' : ctx.mask(body)}: ${res.status} ${ctx.mask(text).slice(0, 200)}`);
  await sleep(15);
  return text;
}

await section('1. bodies that can\'t be bound, on every route that binds one', async (ctx) => {
  const { srv, su, st } = ctx;
  await su.settings.update({ batch: { enabled: true, maxRequests: 50, timeout: 30, maxBodySize: 0 } });
  await su.collections.update('users', { otp: { enabled: true }, oauth2: { enabled: true, providers: [{ name: 'google', clientId: 'x', clientSecret: 'y' }] } });
  const u = await su.collection('users').create({ email: 'u@example.test', password: 'secret123', passwordConfirm: 'secret123' });
  const user = new PocketBase(srv.url);
  await user.collection('users').authWithPassword('u@example.test', 'secret123');
  const ut = user.authStore.token;
  const routes = [
    ['POST', '/api/collections/users/auth-with-password', '', 'identity'],
    ['POST', '/api/collections/users/request-otp', '', 'email'],
    ['POST', '/api/collections/users/auth-with-otp', '', 'otpId'],
    ['POST', '/api/collections/users/request-password-reset', '', 'email'],
    ['POST', '/api/collections/users/confirm-password-reset', '', 'token'],
    ['POST', '/api/collections/users/request-verification', '', 'email'],
    ['POST', '/api/collections/users/confirm-verification', '', 'token'],
    ['POST', '/api/collections/users/request-email-change', ut, 'newEmail'],
    ['POST', '/api/collections/users/confirm-email-change', '', 'token'],
    ['POST', `/api/collections/users/impersonate/${u.id}`, st, 'duration'],
    ['POST', '/api/collections/users/auth-with-oauth2', '', 'provider'],
    ['POST', '/api/collections/users/auth-refresh', ut, 'x'],
    ['POST', '/api/realtime', '', 'clientId'],
    ['POST', '/api/backups', st, 'name'],
    ['POST', '/api/settings/test/s3', st, 'filesystem'],
    ['POST', '/api/settings/test/email', st, 'email'],
    ['POST', '/api/settings/apple/generate-client-secret', st, 'clientId'],
    ['PATCH', '/api/settings', st, 'meta'],
    ['POST', '/api/collections', st, 'name'],
    ['PATCH', '/api/collections/users', st, 'name'],
    ['POST', '/api/batch', '', 'requests'],
    ['POST', '/api/files/token', ut, 'x'],
  ];
  for (const [method, path, token, field] of routes)
    for (const body of ['[1]', '"s"', `{"${field}":true}`, `{"${field}":{"a":1}}`])
      await send(ctx, method, path, 'application/json', body, token);
  const json = 'application/json';
  for (const [path, body, token] of [
    ['/api/realtime', '{"clientId":1}'],
    ['/api/realtime', '{"clientId":"nope","subscriptions":[1]}'],
    ['/api/realtime', '{"clientId":"nope","subscriptions":"x"}'],
    ['/api/realtime', '{"clientId":"nope","subscriptions":{"a":1}}'],
    ['/api/collections/users/auth-with-password', '{"identity":1,"password":"x"}'],
    ['/api/collections/users/auth-with-password', '{"identity":"a","Identity":"b","password":"x"}'],
    ['/api/collections/users/request-otp', '{"email":true}'],
    ['/api/backups', '{"name":1}', st],
    ['/api/collections/users/auth-with-oauth2', '{"provider":1}'],
    ['/api/collections/users/auth-with-oauth2', '{"provider":"x","createData":"s"}'],
    ['/api/batch', '{"requests":1}'],
    ['/api/batch', '{"requests":[{"method":1}]}'],
    ['/api/collections/users/records', '{"a":1e400}'],
  ]) await send(ctx, 'POST', path, json, body, token);
}, "data.method != 'GET'");

await section('2. form values and JSON edge cases', async (ctx) => {
  const { su, st } = ctx;
  await su.settings.update({ batch: { enabled: true, maxRequests: 50, timeout: 30, maxBodySize: 0 } });
  const u = await su.collection('users').create({ email: 'u@example.test', password: 'secret123', passwordConfirm: 'secret123' });
  const form = 'application/x-www-form-urlencoded';
  const json = 'application/json';
  for (const [method, path, type, body, token] of [
    ['POST', '/api/collections/users/request-password-reset', form, 'email=a%40x.test&email=u%40example.test'],
    ['POST', '/api/collections/users/auth-with-password', form, 'identity=x&identity=u%40example.test&password=secret123'],
    ['POST', `/api/collections/users/impersonate/${u.id}`, form, 'duration=abc', st],
    ['POST', `/api/collections/users/impersonate/${u.id}`, form, 'duration=1.5', st],
    ['POST', `/api/collections/users/impersonate/${u.id}`, form, 'duration=0x_1F', st],
    ['POST', `/api/collections/users/impersonate/${u.id}`, form, 'duration=99999999999999999999', st],
    ['POST', `/api/collections/users/impersonate/${u.id}`, json, '{"duration":1.5}', st],
    ['POST', `/api/collections/users/impersonate/${u.id}`, json, '{"duration":"10"}', st],
    ['POST', `/api/collections/users/impersonate/${u.id}`, json, '{"duration":1e30}', st],
    ['POST', '/api/realtime', form, 'clientId=a&clientId=b'],
    ['POST', '/api/realtime', json, '{"clientId":"nope","subscriptions":[1]}'],
    ['POST', '/api/realtime', json, '{"CLIENT_ID":true}'],
    ['POST', '/api/collections', json, '{"NAME":true}', st],
    ['POST', '/api/collections', json, '{"type":1,"name":"x"}', st],
    ['POST', '/api/collections', json, '{"name":"x","type":"base","listRule":1}', st],
    ['PATCH', '/api/collections/users', json, '{"type":1}', st],
    ['PATCH', '/api/collections/users', json, '{"listRule":1}', st],
    ['PATCH', '/api/collections/users', json, '{"fields":1}', st],
    ['PATCH', '/api/settings', json, '{"logs":{"maxDays":"x"}}', st],
    ['PATCH', '/api/settings', json, '{"superuserIPs":"x"}', st],
    ['PATCH', '/api/settings', json, '{"meta":{"appName":1}}', st],
    ['POST', '/api/batch', json, '{"requests":[{"method":1}]}'],
    ['POST', '/api/batch', json, '{"requests":[1]}'],
    ['POST', '/api/batch', json, '{"requests":[{"url":"/x","body":1}]}'],
    ['POST', '/api/collections/users/records', json, '{"a":[1,{"b":1e400}]}'],
    ['POST', '/api/collections/users/records', json, '{"a/b~c":1e400}'],
  ]) await send(ctx, method, path, type, body, token);
}, 'data.status != 200 && data.status != 204');

await section('3. collection members of the wrong type', async (ctx) => {
  const members = [
    ['id', 1], ['system', 'x'], ['listRule', true], ['fields', {}], ['fields', [1]], ['fields', [{ name: 1, type: 'text' }]], ['fields', [{ type: 1 }]],
    ['indexes', 'x'], ['indexes', [1]], ['created', 1], ['updated', true], ['viewQuery', 1],
    ['authRule', 1], ['manageRule', 1], ['authAlert', 1], ['authAlert', { enabled: 'x' }], ['authAlert', { emailTemplate: 1 }],
    ['oauth2', 1], ['oauth2', { providers: 1 }], ['oauth2', { providers: [1] }], ['oauth2', { mappedFields: 1 }], ['oauth2', { enabled: 1 }],
    ['passwordAuth', 1], ['passwordAuth', { identityFields: 'x' }], ['mfa', 1], ['mfa', { duration: 'x' }], ['mfa', { rule: 1 }],
    ['otp', 1], ['otp', { length: 'x' }], ['authToken', 1], ['authToken', { duration: 1.5 }], ['passwordResetToken', 1], ['emailChangeToken', 1],
    ['verificationToken', 1], ['fileToken', 1], ['verificationTemplate', 1], ['resetPasswordTemplate', 1], ['confirmEmailChangeTemplate', 1],
    ['unknownThing', 1], ['LISTRULE', 1], ['list_rule', 1], ['FIELDS', 1],
    ['fields', [{ TYPE: 'text', name: 'x' }]], ['fields', [{ type: 'nope', name: 'x' }]], ['fields', [{ name: 'x' }]],
  ];
  let n = 0;
  for (const [k, v] of members) {
    await send(ctx, 'POST', '/api/collections', 'application/json', JSON.stringify({ name: `c${n++}`, type: 'auth', [k]: v }), ctx.st);
    await send(ctx, 'PATCH', '/api/collections/users', 'application/json', JSON.stringify({ [k]: v }), ctx.st);
  }
}, "data.url ~ '/api/collections' && data.status = 400");

await section('4. answers before errors, and answers without a body', async (ctx) => {
  const { srv, su, st } = ctx;
  const smtp = await startSmtp({ username: 'mailer', password: 'mail-pass' });
  const s3 = await startS3({ buckets: ['files'] });
  try {
    await su.settings.update({ smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, username: 'mailer', password: 'mail-pass', tls: false } });
    await su.collections.update('users', { otp: { enabled: true } });
    const u = await su.collection('users').create({ email: 'u@example.test', password: 'secret123', passwordConfirm: 'secret123' });
    await su.collection('users').create({ email: 'v@example.test', password: 'secret123', passwordConfirm: 'secret123', verified: true });
    const user = new PocketBase(srv.url);
    await user.collection('users').authWithPassword('u@example.test', 'secret123');
    const json = 'application/json';
    const post = (path, body, token) => send(ctx, 'POST', path, json, JSON.stringify(body), token);
    const mailTo = async (to, subject) => {
      const m = await smtp.waitFor((x) => x.to.includes(to) && x.raw.includes(subject));
      smtp.messages.splice(smtp.messages.indexOf(m), 1);
      await smtp.sent(); // a second request right after it must meet the resend guard
      return mailToken(m.raw);
    };

    await post('/api/collections/users/request-password-reset', { email: 'nobody@example.test' });
    await post('/api/collections/users/request-password-reset', { email: 'u@example.test' });
    const resetToken = await mailTo('u@example.test', 'Reset');
    await post('/api/collections/users/request-password-reset', { email: 'u@example.test' });
    await post('/api/collections/users/request-verification', { email: 'nobody@example.test' });
    await post('/api/collections/users/request-verification', { email: 'v@example.test' });
    await post('/api/collections/users/request-verification', { email: 'u@example.test' });
    const verifyToken = await mailTo('u@example.test', 'Verify');
    await post('/api/collections/users/request-verification', { email: 'u@example.test' });
    await post('/api/collections/users/confirm-verification', { token: verifyToken });
    await post('/api/collections/users/confirm-verification', { token: verifyToken });
    await post('/api/collections/users/request-otp', { email: 'nobody@example.test' });
    await post('/api/collections/users/confirm-password-reset', { token: resetToken, password: 'secret456', passwordConfirm: 'secret456' });
    user.authStore.clear(); // the new password revoked the old token, and a request carrying it gets 401
    await user.collection('users').authWithPassword('u@example.test', 'secret456');
    await post('/api/collections/users/request-email-change', { newEmail: 'w@example.test' }, user.authStore.token);
    const changeToken = await mailTo('w@example.test', 'email');
    await post('/api/collections/users/confirm-email-change', { token: changeToken, password: 'secret456' });

    const rt = new PocketBase(srv.url);
    await rt.collection('users').subscribe('*', () => {});
    await rt.realtime.unsubscribe();

    await post('/api/collections', { name: 'tmp1', type: 'base' }, st);
    await send(ctx, 'DELETE', '/api/collections/tmp1', undefined, undefined, st);
    await send(ctx, 'DELETE', `/api/collections/users/records/${u.id}`, undefined, undefined, st);
    await post('/api/backups', { name: 'probe_one.zip' }, st);
    await send(ctx, 'DELETE', '/api/backups/probe_one.zip', undefined, undefined, st);
    await post('/api/settings/test/email', { email: 'to@example.test', template: 'verification' }, st);
    await post('/api/settings/test/s3', { filesystem: 'backups' }, st);
    await su.settings.update({ backups: { s3: { enabled: true, bucket: 'files', region: 'us-east-1', endpoint: s3.url, accessKey: 'sbtestkey', secret: 'sbtestsecret', forcePathStyle: true } } });
    await post('/api/settings/test/s3', { filesystem: 'backups' }, st);

    await su.collections.create({ name: 'docs', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'f', type: 'file', maxSelect: 1, maxSize: 1000000 }] });
    const fd = new FormData();
    fd.append('f', new Blob(['hello world']), 'a.txt');
    const rec = await su.collection('docs').create(fd);
    const fileUrl = `/api/files/docs/${rec.id}/${rec.f}`;
    const file = async (label, method, headers) => {
      const res = await fetch(srv.url + fileUrl, { method, headers });
      await res.arrayBuffer();
      console.log(`file ${label}: ${res.status}`);
      await sleep(15);
      return res;
    };
    const first = await file('GET', 'GET', {});
    await file('If-Modified-Since', 'GET', { 'if-modified-since': first.headers.get('last-modified') });
    await file('If-Unmodified-Since', 'GET', { 'if-unmodified-since': 'Mon, 01 Jan 2001 00:00:00 GMT' });
    await file('Range', 'GET', { range: 'bytes=0-1' });
    await file('Range outside', 'GET', { range: 'bytes=100-200' });
    await file('HEAD', 'HEAD', {});
  } finally {
    await smtp.stop();
    await s3.stop();
  }
}, "data.method != 'GET' || data.url ~ '/api/files/'");

await section('5. failed checks: the log keeps the validator\'s own text', async (ctx) => {
  const { su, st } = ctx;
  const json = 'application/json';
  const post = (path, body, token = st) => send(ctx, 'POST', path, json, JSON.stringify(body), token);
  const patch = (path, body) => send(ctx, 'PATCH', path, json, JSON.stringify(body), st);
  await su.collections.create({
    name: 'v', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '',
    fields: [
      { name: 'e', type: 'email' }, { name: 't', type: 'text', required: true, min: 3, max: 5, pattern: '^[a-z]+$' },
      { name: 'n', type: 'number', min: 5, max: 10, onlyInt: true }, { name: 's', type: 'select', values: ['a', 'b'], maxSelect: 1 },
      { name: 'u', type: 'url', onlyDomains: ['example.test'] }, { name: 'b', type: 'bool', required: true },
      { name: 'j', type: 'json', maxSize: 10 }, { name: 'd', type: 'date', min: '2020-01-01 00:00:00.000Z' },
    ],
  });
  await post('/api/collections/v/records', { e: 'x', n: 1, s: 'z', u: 'nope' });
  await post('/api/collections/v/records', { e: 'a@b.c', t: 'ab', n: 11, s: 'a', u: 'https://other.test', j: { long: 'value here' }, d: '2019-01-01' });
  await post('/api/collections/v/records', { t: 'ABCD', n: 5.5, b: true });
  await post('/api/collections/v/records', { t: 'abcdefg', n: 7, b: true, u: 'https://example.test' });
  await post('/api/collections/users/records', { email: 'bad', password: 'short', passwordConfirm: 'other' });
  await post('/api/collections/users/records', { email: 'ok@example.test', password: 'longenough', passwordConfirm: 'different' });
  const long = 'Long-pw-'.repeat(9); // 72 characters, one more than bcrypt takes
  await post('/api/collections/users/records', { email: 'long@example.test', password: long, passwordConfirm: long });
  await post('/api/collections', {
    name: 'pw', type: 'auth', createRule: '',
    fields: [{ name: 'password', type: 'password', system: true, hidden: true, required: true, min: 3, max: 10, pattern: '^[a-z]+$' }],
  });
  for (const password of ['ab', 'abcdefghijk', 'ABCD']) await post('/api/collections/pw/records', { email: 'a@example.test', password, passwordConfirm: password });
  await post('/api/collections', { name: '', type: 'base' });
  await post('/api/collections', { name: 'a b', type: 'nope' });
  await post('/api/collections', { name: 'r', type: 'base', listRule: 'nope = 1' });
  await post('/api/collections', { name: 'vw', type: 'view', viewQuery: 'select nope' });
  await post('/api/collections', { name: 'x'.repeat(256), type: 'base' });
  await patch('/api/settings', { meta: { appName: '', appURL: 'nope' }, smtp: { enabled: true, host: '', port: 0 } });
  await patch('/api/settings', { rateLimits: { rules: [{ label: '', maxRequests: 0, duration: 0 }] } });
  await patch('/api/settings', { logs: { maxDays: -1 }, batch: { maxRequests: -1 } });
  await post('/api/collections/users/auth-with-password', { identity: '', password: '' }, undefined);
  await post('/api/collections/users/request-otp', { email: 'not-an-email' }, undefined);
  await post('/api/collections/users/request-password-reset', { email: '' }, undefined);
  await post('/api/collections/users/request-verification', { email: 'x' }, undefined);
  await post('/api/backups', { name: 'bad name.zip' });
  await post('/api/settings/test/email', { email: 'x', template: 'nope' });
}, "data.status = 400");

await section('6. records and files that aren\'t there, a value that is taken, and answers without an error', async (ctx) => {
  const { su, st } = ctx;
  const ask = (method, path, token, body) => send(ctx, method, path, body && 'application/json', body && JSON.stringify(body), token);
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  const fields = [{ name: 't', type: 'text' }], indexes = (name) => [`CREATE UNIQUE INDEX idx_${name} ON ${name} (t)`];
  await su.collections.create({ name: 'plain', type: 'base', ...open, fields, indexes: indexes('plain') });
  await su.collections.create({ name: 'files', type: 'base', ...open, fields: [...fields, { name: 'f', type: 'file', maxSelect: 1 }, { name: 'p', type: 'file', maxSelect: 1, protected: true }], indexes: indexes('files'), viewRule: 'id = "x"' });
  const form = new FormData(); form.append('id', 'logrecord000001'); form.append('t', 'a'); form.append('p', new File(['a'], 'a.txt')); const one = await su.collection('files').create(form);
  for (const c of ['plain', 'files']) {
    if (c === 'plain') await su.collection(c).create({ id: 'logrecord000001', t: 'a' });
    for (const [method, id] of [['GET', '/nope'], ['PATCH', '/nope'], ['DELETE', '/nope'], ['GET', '/logrecord000001']]) for (const token of [undefined, st]) if (method !== 'DELETE' || id === '/nope') await ask(method, `/api/collections/${c}/records${id}`, token, method === 'PATCH' ? { t: 'x' } : undefined);
    // the same error is logged with its text beside it where the collection has a file field
    await ask('POST', `/api/collections/${c}/records`, undefined, { t: 'a' }); await ask('POST', `/api/collections/${c}/records`, undefined, { id: 'logrecord000001', t: 'b' });
  }
  for (const path of ['/api/files/files/nope/a.txt', '/api/files/files/logrecord000001/nope.txt', `/api/files/files/logrecord000001/${one.p}`, `/api/files/files/logrecord000001/${one.p}?token=x`, '/api/files/nope/nope/a.txt']) await ask('GET', path);
  for (const token of ['', 'x', 'a.b.c', st, await su.files.getToken()]) await ask('GET', `/api/backups/nope.zip${token && `?token=${token}`}`);
  await ask('GET', '/api/oauth2-redirect'); await ask('POST', '/api/oauth2-redirect?state=x&code=y');
}, "data.status >= 400");
