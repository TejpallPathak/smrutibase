// The forms in JS hooks (B9 phase 2 step 4, part 8): PocketBase's BindForms, that is RecordUpsertForm,
// TestEmailSendForm, TestS3FilesystemForm and AppleClientSecretCreateForm, made by their factories
// (registerFactoryAsConstructor). Their fields, validate() and its errors (ozzo's Length counts bytes), submit() to a
// fake SMTP server and a fake S3 server, the Apple client secret (checked with the public key here), the record
// form's load (hidden fields, modifiers, access levels) and its auth checks (email, verified, password,
// passwordConfirm, oldPassword), and the panics of a form made without an app or a record. Then the routes that use
// the same forms: a test email, the S3 test and the Apple secret, and the identity length of auth-with-password.
// One line per case; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/forms-js-probe.mjs pb > pb.txt
//   node tests/probe/forms-js-probe.mjs sb > sb.txt
//
// Masked: the S3 test's random prefix (<prefix>) and the Apple secret's times (the lines show exp - iat and whether
// the signature checks out).
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { generateKeyPairSync, verify } from 'node:crypto';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';
import { startS3 } from '../lib/s3.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/forms", (e) => {
  const info = e.requestInfo().body
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
    if (typeof v === "function") return "function " + v.name + "/" + v.length
    try { return typeof v + " " + JSON.stringify(v) } catch (err) { return typeof v + " (json: " + err + ")" }
  }
  const fail = (err) => "throws " + String(err)
  let out
  try {
    const fn = new Function("show", "fail", "X", "return (" + info.code + ")(show, fail, X)")
    const v = fn(show, fail, info.x)
    out = { value: show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

const p256 = generateKeyPairSync('ec', { namedCurve: 'P-256' });
const p384 = generateKeyPairSync('ec', { namedCurve: 'P-384' });
const rsa = generateKeyPairSync('rsa', { modulusLength: 2048 });
const pem = (k) => k.privateKey.export({ type: 'pkcs8', format: 'pem' });
const X = { p256: pem(p256), p384: pem(p384), rsa: pem(rsa), sec1: p256.privateKey.export({ type: 'sec1', format: 'pem' }) };

const cases = [
  ['types', (show) => [typeof RecordUpsertForm, typeof TestEmailSendForm, typeof TestS3FilesystemForm, typeof AppleClientSecretCreateForm,
    JSON.stringify(new TestEmailSendForm($app)), JSON.stringify(new TestS3FilesystemForm($app)), JSON.stringify(new AppleClientSecretCreateForm($app)),
    JSON.stringify(new RecordUpsertForm($app, null)), new TestEmailSendForm($app) instanceof TestEmailSendForm, new RecordUpsertForm() instanceof RecordUpsertForm,
    typeof new RecordUpsertForm($app).load, typeof new RecordUpsertForm($app).submit, typeof new TestEmailSendForm($app).validate,
    typeof new AppleClientSecretCreateForm($app).submit, typeof new TestS3FilesystemForm($app).submit]],
  ['fields', (show) => {
    const f = new AppleClientSecretCreateForm($app)
    f.clientId = 'c'; f.teamId = 't'; f.keyId = 'k'; f.privateKey = 'p'; f.duration = 5
    const t = new TestEmailSendForm($app)
    t.email = 'a@b.c'; t.template = 'otp'; t.collection = 'users'
    const s = new TestS3FilesystemForm($app)
    s.filesystem = 'storage'
    return [JSON.stringify(f), typeof f.duration, f.duration, JSON.stringify(t), t.email, JSON.stringify(s), s.filesystem]
  }],
  ['email validate', (show, fail, X) => {
    const v = (data) => {
      const f = new TestEmailSendForm($app)
      for (const k in data) f[k] = data[k]
      try { f.validate(); return 'ok' } catch (err) { return fail(err) }
    }
    return [v({}), v({ email: 'bad' }), v({ email: 'a@b.c', template: 'x' }), v({ email: 'a@b.c', template: 'verification', collection: 'nope' }),
      v({ email: 'a@b.c', template: 'otp', collection: 'fx' }), v({ email: 'é'.repeat(130) + '@x.com', template: 'otp' }),
      v({ email: 'a@b.c', template: 'login-alert', collection: 'users' }), v({ email: 'a@b.c', template: 'email-change', collection: '_superusers' }),
      v({ collection: 'x'.repeat(256), email: 'a@b.c', template: 'otp' }), v({ email: 'a@b.c', template: 'password-reset', collection: X.usersId }),
      v({ email: 'a@b.c', template: 'otp', collection: 'USERS' }), v({ email: ' a@b.c', template: 'Otp' })]
  }],
  ['email submit', (show, fail) => {
    const send = (data) => {
      const f = new TestEmailSendForm($app)
      for (const k in data) f[k] = data[k]
      try { return show(f.submit()) } catch (err) { return fail(err) }
    }
    return ['verification', 'password-reset', 'email-change', 'otp', 'login-alert'].map((t) => send({ email: 'to@x.com', template: t, collection: 'users' }))
      .concat([send({ email: 'su@x.com', template: 'otp' }), send({}), send({ email: 'to@x.com', template: 'otp', collection: 'fx' })])
  }],
  ['s3 disabled', (show, fail) => {
    const t = (fs, submit) => {
      const f = new TestS3FilesystemForm($app)
      if (fs !== undefined) f.filesystem = fs
      try { return show(submit ? f.submit() : f.validate()) } catch (err) { return fail(err) }
    }
    return [t(undefined), t('x'), t('storage'), t('backups'), t('Storage'), t('storage', true), t('backups', true), t('', true)]
  }],
  ['@s3'],
  ['s3 enabled', (show, fail) => {
    const t = (fs) => {
      const f = new TestS3FilesystemForm($app)
      f.filesystem = fs
      try { return show(f.submit()) } catch (err) { return fail(err) }
    }
    return [t('storage'), t('backups')]
  }],
  ['apple', (show, fail, X) => {
    const v = (data, submit) => {
      const f = new AppleClientSecretCreateForm($app)
      for (const k in data) f[k] = data[k]
      try { return show(submit ? f.submit() : f.validate()) } catch (err) { return fail(err) }
    }
    const ok = { clientId: 'com.x.app', teamId: 'ABCDEFGHIJ', keyId: 'KEY0123456', privateKey: X.p256, duration: 3600 }
    return [v({}), v({ ...ok, teamId: 'abc' }), v({ ...ok, keyId: 'é'.repeat(10) }), v({ ...ok, teamId: 'é'.repeat(5) }), v({ ...ok, privateKey: 'nope' }),
      v({ ...ok, duration: 0 }), v({ ...ok, duration: 15777001 }), v({ ...ok, duration: -5 }), v({ ...ok, clientId: '' }), v(ok), v(ok, true),
      v({ ...ok, duration: 15777000 }, true), v({ ...ok, privateKey: '  \n' + X.p256 + '\n\n' }, true), v({ ...ok, privateKey: X.p384 }, true),
      v({ ...ok, privateKey: X.rsa }, true), v({ ...ok, privateKey: X.sec1 }, true),
      v({ ...ok, privateKey: '-----BEGIN PRIVATE KEY-----\nbad\n-----END PRIVATE KEY-----' }, true), v({}, true)]
  }],
  ['upsert base', (show, fail) => {
    const c = $app.findCollectionByNameOrId('fx')
    const out = []
    const r = new Record(c)
    const f = new RecordUpsertForm($app, r)
    out.push(f.hasManageAccess())
    f.load({ title: 't1', secret: 's1', note: 'n1', expand: { a: 1 }, nope: 1, id: 'fxrec0000000001', count: 5 })
    out.push(r.get('title'), r.get('secret'), r.get('note'), r.id, r.get('nope'), r.get('count'), r.get('expand'))
    f.load({ 'count+': 2 })
    out.push(r.get('count'))
    f.grantManagerAccess()
    out.push(f.hasManageAccess())
    f.load({ secret: 's2' })
    out.push(r.get('secret'))
    f.grantSuperuserAccess()
    out.push(f.hasManageAccess())
    f.load({ secret: 's3' })
    out.push(r.get('secret'))
    f.resetAccess()
    out.push(f.hasManageAccess())
    out.push(show(f.submit()), r.isNew(), r.id)
    const r2 = $app.findRecordById('fx', r.id)
    out.push(r2.get('secret'))
    const f2 = new RecordUpsertForm($app, r2)
    f2.load({ secret: 'changed', title: 't2' })
    out.push(r2.get('secret'), r2.get('title'))
    f2.submit()
    out.push($app.findRecordById('fx', r.id).get('secret'), $app.findRecordById('fx', r.id).get('title'))
    const f3 = new RecordUpsertForm($app, new Record(c))
    try { f3.submit() } catch (err) { out.push(fail(err)) }
    f3.load({ title: 'x'.repeat(11) })
    try { f3.submit() } catch (err) { out.push(fail(err)) }
    f3.load({ title: 'ok', id: 'fxrec0000000001' })
    try { f3.submit() } catch (err) { out.push(fail(err)) }
    return out
  }],
  ['upsert auth', (show, fail) => {
    const users = $app.findCollectionByNameOrId('users')
    const out = []
    const sub = (f) => { try { f.submit(); return 'ok' } catch (err) { return fail(err) } }
    const r = new Record(users)
    const f = new RecordUpsertForm($app, r)
    out.push(sub(f))
    f.load({ email: 'up1@x.com', password: 'pass12345678' })
    out.push(sub(f))
    f.load({ passwordConfirm: 'other' })
    out.push(sub(f))
    f.load({ passwordConfirm: 'pass12345678', verified: true })
    out.push(sub(f))
    f.grantManagerAccess()
    out.push(sub(f), r.isNew(), r.get('verified'), r.validatePassword('pass12345678'))
    const e = $app.findAuthRecordByEmail('users', 'up1@x.com')
    const g = new RecordUpsertForm($app, e)
    g.load({ password: 'newpass12345', passwordConfirm: 'newpass12345' })
    out.push(sub(g))
    g.load({ oldPassword: 'wrong' })
    out.push(sub(g))
    g.load({ oldPassword: 'pass12345678' })
    out.push(sub(g), e.validatePassword('newpass12345'))
    const e2 = $app.findAuthRecordByEmail('users', 'up1@x.com')
    const h = new RecordUpsertForm($app, e2)
    h.load({ email: 'up2@x.com' })
    out.push(sub(h))
    h.grantManagerAccess()
    out.push(sub(h), e2.email())
    const e3 = $app.findAuthRecordByEmail('users', 'up2@x.com')
    e3.setPassword('direct123456')
    const k = new RecordUpsertForm($app, e3)
    out.push(sub(k), $app.findAuthRecordByEmail('users', 'up2@x.com').validatePassword('direct123456'))
    const e4 = $app.findAuthRecordByEmail('users', 'up2@x.com')
    const m = new RecordUpsertForm($app, e4)
    m.load({ passwordConfirm: 'x' })
    out.push(sub(m))
    m.load({ oldPassword: 'direct123456' })
    out.push(sub(m))
    const e5 = $app.findAuthRecordByEmail('users', 'up2@x.com')
    const q = new RecordUpsertForm($app, e5)
    q.load({ verified: true })
    out.push(sub(q))
    q.grantSuperuserAccess()
    q.load({ password: 'super1234567', passwordConfirm: 'super1234567' })
    out.push(sub(q), $app.findAuthRecordByEmail('users', 'up2@x.com').verified())
    const n = new Record(users)
    n.setEmail('up3@x.com')
    n.setRandomPassword()
    out.push(sub(new RecordUpsertForm($app, n)), n.isNew())
    const s = new Record($app.findCollectionByNameOrId('_superusers'))
    const sf = new RecordUpsertForm($app, s)
    sf.load({ email: 'bad', password: 'short', passwordConfirm: 'short' })
    out.push(sub(sf))
    return out
  }],
  ['upsert misc', (show, fail) => {
    const out = []
    const f = new RecordUpsertForm(null, null)
    try { f.load('x') } catch (err) { out.push(fail(err)) }
    try { f.setRecord('x') } catch (err) { out.push(fail(err)) }
    try { f.setApp(5) } catch (err) { out.push(fail(err)) }
    const r = new Record($app.findCollectionByNameOrId('fx'))
    f.setRecord(r)
    f.load({ title: 'setRecord' })
    out.push(r.get('title'))
    f.setApp($app)
    out.push(show(f.submit()), r.isNew())
    f.setRecord(null)
    f.setApp(null)
    out.push(show(f.hasManageAccess()))
    return out
  }],
  ['panic: load without a record', () => new RecordUpsertForm($app).load({})],
  ['panic: submit without an app', () => { const f = new RecordUpsertForm(null, new Record($app.findCollectionByNameOrId('fx'))); f.load({ title: 'x' }); return f.submit() }],
  ['panic: a string as the record', () => new RecordUpsertForm($app, 'x')],
  ['panic: a number as the app', () => new TestEmailSendForm(5)],
  ['panic: an email form without an app', () => { const f = new TestEmailSendForm(); f.email = 'a@b.c'; f.template = 'otp'; f.collection = 'users'; return f.validate() }],
];

const dir = mkdtempSync(join(tmpdir(), `forms-js-probe-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const smtp = await startSmtp();
const s3 = await startS3({ buckets: ['files'] });
const subject = (raw) => (/^Subject: (.*)$/m.exec(raw)?.[1] ?? '?');
const b64 = (s) => Buffer.from(s.replace(/-/g, '+').replace(/_/g, '/'), 'base64');
const jwt = (token) => {
  const [h, p, s] = token.split('.');
  const header = JSON.parse(b64(h).toString());
  const payload = JSON.parse(b64(p).toString());
  const ok = verify('sha256', Buffer.from(`${h}.${p}`), { key: p256.publicKey, dsaEncoding: 'ieee-p1363' }, b64(s));
  const { iat, exp, ...rest } = payload;
  return `<jwt header=${JSON.stringify(header)} claims=${JSON.stringify(rest)} exp-iat=${exp - iat} iat~now=${Math.abs(iat - Date.now() / 1000) < 60} signature=${ok}>`;
};
let ids = [];
const mask = (s) => {
  let out = s.replace(/(pb|sb)_settings_test_[A-Za-z0-9]{5}/g, '<prefix>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, jwt);
  for (const [id, name] of ids) out = out.replaceAll(id, name);
  return out;
};
try {
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    const su = new PocketBase(server.url);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    await su.settings.update({ smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, tls: false } });
    await su.collections.create({
      name: 'fx', type: 'base',
      fields: [
        { name: 'title', type: 'text', required: true, max: 10 },
        { name: 'secret', type: 'text', hidden: true },
        { name: 'note', type: 'text' },
        { name: 'count', type: 'number' },
      ],
    });
    const users = await su.collections.getOne('users');
    ids = [[users.id, '<users id>']];
    const x = { ...X, usersId: users.id };
    for (const [label, fn] of cases) {
      if (label === '@s3') {
        const s3settings = { enabled: true, bucket: 'files', region: s3.region, endpoint: s3.url, accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true };
        await su.settings.update({ s3: s3settings, backups: { s3: { ...s3settings, endpoint: 'http://127.0.0.1:9' } } });
        continue;
      }
      const before = smtp.messages.length;
      const s3before = s3.log.length;
      const res = await fetch(server.url + '/forms', {
        method: 'POST',
        headers: { 'content-type': 'application/json', authorization: su.authStore.token },
        body: JSON.stringify({ code: String(fn), x }),
      });
      const text = await res.text();
      let line;
      try {
        const j = JSON.parse(text);
        line = res.status !== 200 ? `${res.status} ${text}` : 'error' in j ? `error ${j.error}` : j.value;
      } catch {
        line = `${res.status} ${text}`;
      }
      console.log(mask(`${label}: ${line}`).replaceAll(server.url, '<url>'));
      for (const m of smtp.messages.slice(before)) console.log(`  mail to ${m.to.join(',')}: ${subject(m.raw)} | test values: ${/__pb_test_name__/.test(m.raw)} | otp: ${/123456/.test(m.raw)}`);
      for (const l of s3.log.slice(s3before)) console.log(mask(`  s3 ${l.method} ${l.url} ${l.status}`));
    }

    // the routes that use the same forms
    const raw = async (label, path, body, init = {}) => {
      const res = await fetch(server.url + path, { method: 'POST', headers: { 'content-type': 'application/json', authorization: su.authStore.token, ...(init.headers ?? {}) }, body: JSON.stringify(body) });
      const before = smtp.messages.length;
      console.log(mask(`route ${label}: ${res.status} ${await res.text()}`));
      for (const m of smtp.messages.slice(before)) console.log(`  mail to ${m.to.join(',')}: ${subject(m.raw)}`);
    };
    await raw('test email, empty', '/api/settings/test/email', {});
    await raw('test email, long', '/api/settings/test/email', { email: 'é'.repeat(130) + '@x.com', template: 'otp' });
    await raw('test email, base collection', '/api/settings/test/email', { email: 'a@b.c', template: 'otp', collection: 'fx' });
    await raw('test email, ok', '/api/settings/test/email', { email: 'route@x.com', template: 'verification', collection: 'users' });
    await raw('test s3, empty', '/api/settings/test/s3', {});
    await raw('test s3, storage', '/api/settings/test/s3', { filesystem: 'storage' });
    await raw('test s3, backups', '/api/settings/test/s3', { filesystem: 'backups' });
    await raw('apple, empty', '/api/settings/apple/generate-client-secret', {});
    await raw('apple, team in runes', '/api/settings/apple/generate-client-secret', { clientId: 'c', teamId: 'é'.repeat(5), keyId: 'KEY0123456', privateKey: X.p256, duration: 60 });
    await raw('apple, p384', '/api/settings/apple/generate-client-secret', { clientId: 'c', teamId: 'ABCDEFGHIJ', keyId: 'KEY0123456', privateKey: X.p384, duration: 60 });
    await raw('apple, ok', '/api/settings/apple/generate-client-secret', { clientId: 'c', teamId: 'ABCDEFGHIJ', keyId: 'KEY0123456', privateKey: X.p256, duration: 60 });
    await raw('auth-with-password, identity 200 runes (400 bytes)', '/api/collections/users/auth-with-password', { identity: 'é'.repeat(200), password: 'x' });
    await raw('auth-with-password, identity 255 bytes', '/api/collections/users/auth-with-password', { identity: 'a'.repeat(255), password: 'x' });
    await raw('auth-with-password, identity 128 runes (256 bytes)', '/api/collections/users/auth-with-password', { identity: 'é'.repeat(128), password: 'x' });
  } finally {
    await server.stop();
  }
} finally {
  await smtp.stop();
  await s3.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
