// Probe: auth collection options (B6). The collection JSON and its defaults, option validation, merging on update,
// auth-methods, identity fields, passwordAuth.enabled, authRule, manageRule, token durations and secrets, and the
// superuser CLI. Prints one line per case; run it with pb and sb and diff the two outputs.
// Usage: node tests/probe/auth-options-probe.mjs [pb|sb]
// Expected differences: none. Token lifetimes are rounded to 5 s, so a slow run can show one 5 s apart.
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { exePath, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const brief = (x) => JSON.stringify(x);
const line = (label, value) => console.log(`${label}: ${typeof value === 'string' ? value : brief(value)}`);

const api = async (method, path, body, token) => {
  const headers = {};
  if (token) headers.authorization = token;
  if (body !== undefined) headers['content-type'] = 'application/json';
  const res = await fetch(srv.url + path, { method, headers, body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
};
const show = async (label, method, path, body, token, pick = (j) => j) => {
  const r = await api(method, path, body, token);
  line(label, r.status >= 400 ? `${r.status} ${brief(r.json)}` : `${r.status} ${brief(pick(r.json))}`);
  return r;
};
const claims = (token) => JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString());
// Seconds left on a token, rounded to 5 s so a second boundary doesn't show up as a difference.
const ttl = (token) => Math.round((claims(token).exp - Date.now() / 1000) / 5) * 5;
// The collection JSON without the values that change every run.
const norm = (c) => (c && typeof c === 'object' ? { ...c, created: '*', updated: '*' } : c);

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const suTtl = ttl(su); // now: on a slow machine the end of the probe is several seconds away
  const S = (label, method, path, body, pick) => show(label, method, path, body, su, pick);

  // --- 1. The collection JSON and its defaults -------------------------------------------------------------------
  await S('users collection', 'GET', '/api/collections/users', undefined, norm);
  await S('_superusers collection', 'GET', '/api/collections/_superusers', undefined, norm);
  await S('new auth collection', 'POST', '/api/collections', { name: 'members', type: 'auth' }, norm);
  await S('new base collection has no auth options', 'POST', '/api/collections', { name: 'plain', type: 'base' }, (j) => Object.keys(j));
  await S('options on a base collection are ignored', 'POST', '/api/collections', { name: 'plain2', type: 'base', authRule: 'x', passwordAuth: { enabled: false } }, (j) => Object.keys(j));
  await S('all options set', 'POST', '/api/collections', {
    name: 'full', type: 'auth', authRule: 'verified = true', manageRule: '@request.auth.id != ""',
    authAlert: { enabled: false, emailTemplate: { subject: 'Alert', body: 'Alert body' } },
    oauth2: { enabled: false, mappedFields: { id: 'id', name: 'nick', username: '', avatarURL: 'pic' } },
    fields: [{ name: 'nick', type: 'text' }, { name: 'pic', type: 'url' }, { name: 'username', type: 'text' }],
    indexes: ['CREATE UNIQUE INDEX idx_full_username ON full (username)'],
    passwordAuth: { enabled: true, identityFields: ['username', 'email'] },
    mfa: { enabled: false, duration: 900, rule: '' },
    otp: { enabled: true, duration: 300, length: 6, emailTemplate: { subject: 'Code', body: 'Code {OTP}' } },
    authToken: { duration: 1000 }, passwordResetToken: { duration: 1100 }, emailChangeToken: { duration: 1200 },
    verificationToken: { duration: 1300 }, fileToken: { duration: 1400 },
    verificationTemplate: { subject: 'V', body: 'VB' }, resetPasswordTemplate: { subject: 'R', body: 'RB' },
    confirmEmailChangeTemplate: { subject: 'C', body: 'CB' },
  }, norm);
  await S('mappedFields to missing fields are cleared', 'POST', '/api/collections', { name: 'mapped', type: 'auth', oauth2: { mappedFields: { id: 'nope', name: 'nope', username: 'nope', avatarURL: 'nope' } } }, (j) => j.oauth2);
  await S('secrets sent on create are not returned', 'POST', '/api/collections', { name: 'secrets', type: 'auth', authToken: { secret: 'x'.repeat(40), duration: 100 } }, (j) => j.authToken);

  // --- 2. Validation ------------------------------------------------------------------------------------------------
  // On success only the auth options are printed (everything after "system").
  const optionsOf = (j) => Object.fromEntries(Object.entries(j).slice(Object.keys(j).indexOf('system') + 1));
  let n = 0;
  const bad = async (label, options) => S(`invalid: ${label}`, 'POST', '/api/collections', { name: `v${++n}`, type: 'auth', ...options }, optionsOf);
  for (const d of [0, 5, 9, 10, 94670856, 94670857, -1, 3.5, '100', null, true])
    await bad(`authToken.duration ${brief(d)}`, { authToken: { duration: d } });
  await bad('fileToken.duration 5', { fileToken: { duration: 5 } });
  await bad('every token duration 1', { authToken: { duration: 1 }, passwordResetToken: { duration: 1 }, emailChangeToken: { duration: 1 }, verificationToken: { duration: 1 }, fileToken: { duration: 1 } });
  await bad('authToken.secret short', { authToken: { secret: 'short' } });
  await bad('authToken.secret empty', { authToken: { secret: '' } });
  await bad('authToken.secret 256', { authToken: { secret: 'x'.repeat(256) } });
  await bad('authToken null', { authToken: null });
  await bad('authToken string', { authToken: 'x' });
  await bad('otp enabled short', { otp: { enabled: true, duration: 5, length: 2 } });
  await bad('otp enabled zero', { otp: { enabled: true, duration: 0, length: 0 } });
  await bad('otp enabled long', { otp: { enabled: true, duration: 86401, length: 100 } });
  await bad('otp disabled zero', { otp: { enabled: false, duration: 0, length: 0 } });
  await bad('mfa with password only', { mfa: { enabled: true } });
  await bad('mfa + otp', { mfa: { enabled: true }, otp: { enabled: true } });
  await bad('mfa + otp short', { mfa: { enabled: true, duration: 5 }, otp: { enabled: true } });
  await bad('mfa + otp bad rule', { mfa: { enabled: true, rule: 'nope = 1' }, otp: { enabled: true } });
  await bad('mfa + otp good rule', { mfa: { enabled: true, rule: 'verified = true' }, otp: { enabled: true } });
  await bad('mfa disabled zero', { mfa: { enabled: false, duration: 0, rule: 'nope = 1' } });
  await bad('mfa only, password off', { mfa: { enabled: true }, passwordAuth: { enabled: false } });
  await bad('templates empty', { verificationTemplate: { subject: '', body: '' }, resetPasswordTemplate: { subject: '' }, confirmEmailChangeTemplate: { body: '' } });
  await bad('template null', { verificationTemplate: null });
  await bad('authAlert template empty', { authAlert: { enabled: false, emailTemplate: { subject: '', body: '' } } });
  await bad('otp template empty', { otp: { enabled: false, emailTemplate: { subject: '' } } });
  await bad('identityFields empty', { passwordAuth: { enabled: true, identityFields: [] } });
  await bad('identityFields null', { passwordAuth: { enabled: true, identityFields: null } });
  await bad('identityFields missing field', { passwordAuth: { enabled: true, identityFields: ['username'] } });
  await bad('identityFields field without unique index', { fields: [{ name: 'username', type: 'text' }], passwordAuth: { identityFields: ['email', 'username'] } });
  await bad('identityFields non-unique index', { fields: [{ name: 'username', type: 'text' }], indexes: ['CREATE INDEX idx_x ON v (username)'], passwordAuth: { identityFields: ['username'] } });
  await bad('identityFields composite unique', { fields: [{ name: 'username', type: 'text' }, { name: 'org', type: 'text' }], indexes: ['CREATE UNIQUE INDEX idx_x2 ON v (username, org)'], passwordAuth: { identityFields: ['username'] } });
  await bad('identityFields duplicates', { passwordAuth: { identityFields: ['email', 'email'] } });
  await bad('identityFields id', { passwordAuth: { identityFields: ['id'] } });
  await bad('identityFields disabled + missing', { passwordAuth: { enabled: false, identityFields: ['nope'] } });
  await bad('identityFields disabled + empty', { passwordAuth: { enabled: false, identityFields: [] } });
  await bad('manageRule empty', { manageRule: '' });
  await bad('manageRule invalid', { manageRule: 'nope = 1' });
  await bad('authRule invalid', { authRule: 'nope = 1' });
  await bad('authRule null', { authRule: null });
  await bad('authRule and listRule invalid', { authRule: 'a = 1', listRule: 'b = 2' });
  await bad('oauth2 duplicates', { oauth2: { enabled: true, providers: [{ name: 'google', clientId: 'a', clientSecret: 'b' }, { name: 'google', clientId: 'a', clientSecret: 'b' }] } });
  await bad('oauth2 provider empty', { oauth2: { enabled: true, providers: [{}] } });
  await bad('oauth2 unknown provider', { oauth2: { enabled: true, providers: [{ name: 'nope', clientId: 'a', clientSecret: 'b' }] } });
  await bad('oauth2 disabled unknown provider', { oauth2: { enabled: false, providers: [{ name: 'nope' }] } });
  await bad('options and base errors together', { name: '', authToken: { duration: 1 } });
  await bad('unknown option keys', { somethingElse: 1, passwordAuth: { enabled: true, extra: 1 } });

  // --- 3. Updates merge onto the existing options ---------------------------------------------------------------------
  await api('POST', '/api/collections/users/records', { email: 'u1@example.test', password: 'password123', passwordConfirm: 'password123' }, su);
  const signIn = async (collection, identity, password = 'password123', extra = {}, token) =>
    api('POST', `/api/collections/${collection}/auth-with-password`, { identity, password, ...extra }, token);
  const u1 = (await signIn('users', 'u1@example.test')).json.token;
  await S('update authToken.duration only', 'PATCH', '/api/collections/users', { authToken: { duration: 1000 } }, (j) => j.authToken);
  await show('old token still works (secret kept)', 'POST', '/api/collections/users/auth-refresh', undefined, u1, (j) => typeof j.token);
  await S('update otp.length only', 'PATCH', '/api/collections/users', { otp: { length: 6 } }, (j) => j.otp);
  await S('update template subject only', 'PATCH', '/api/collections/users', { verificationTemplate: { subject: 'S' } }, (j) => [j.verificationTemplate.subject, j.verificationTemplate.body.length]);
  await S('update identityFields only', 'PATCH', '/api/collections/users', { passwordAuth: { identityFields: ['email'] } }, (j) => j.passwordAuth);
  await S('update mappedFields.name only', 'PATCH', '/api/collections/users', { oauth2: { mappedFields: { name: '' } } }, (j) => j.oauth2);
  await S('update manageRule', 'PATCH', '/api/collections/users', { manageRule: 'id = @request.auth.id' }, (j) => j.manageRule);
  await S('update manageRule null', 'PATCH', '/api/collections/users', { manageRule: null }, (j) => j.manageRule);
  await S('update authRule same value', 'PATCH', '/api/collections/users', { authRule: '' }, (j) => j.authRule);
  await show('token after same authRule', 'POST', '/api/collections/users/auth-refresh', undefined, u1, (j) => typeof j.token);
  await S('update authRule changed', 'PATCH', '/api/collections/users', { authRule: 'id != ""' }, (j) => j.authRule);
  await show('token after authRule change', 'POST', '/api/collections/users/auth-refresh', undefined, u1, (j) => typeof j.token);
  await S('update authRule back', 'PATCH', '/api/collections/users', { authRule: '' }, (j) => j.authRule);
  await S('update secret directly', 'PATCH', '/api/collections/users', { authToken: { secret: 'y'.repeat(40) } }, (j) => j.authToken);
  await S('update secret too short', 'PATCH', '/api/collections/users', { authToken: { secret: 'short' } });
  await S('update _superusers authRule', 'PATCH', '/api/collections/_superusers', { authRule: 'id != ""' });
  await S('update _superusers manageRule', 'PATCH', '/api/collections/_superusers', { manageRule: 'id != ""' });
  await S('update _superusers listRule', 'PATCH', '/api/collections/_superusers', { listRule: '' });
  await S('update _superusers same rules', 'PATCH', '/api/collections/_superusers', { authRule: '', manageRule: null, listRule: null }, (j) => [j.authRule, j.manageRule]);
  await S('update _superusers authToken', 'PATCH', '/api/collections/_superusers', { authToken: { duration: 7200 } }, (j) => j.authToken);
  await S('update _superusers passwordAuth off', 'PATCH', '/api/collections/_superusers', { passwordAuth: { enabled: false } }, (j) => j.passwordAuth);
  await S('update _superusers oauth2 on', 'PATCH', '/api/collections/_superusers', { oauth2: { enabled: true } }, (j) => j.oauth2);
  await S('update _superusers otp on', 'PATCH', '/api/collections/_superusers', { otp: { enabled: true } }, (j) => [j.otp.enabled, j.mfa.enabled]);
  await S('update _superusers otp off', 'PATCH', '/api/collections/_superusers', { otp: { enabled: false }, mfa: { enabled: false } }, (j) => [j.otp.enabled, j.mfa.enabled]);
  await S('update with wrong option type', 'PATCH', '/api/collections/users', { otp: 'x' });
  await S('users after the updates', 'GET', '/api/collections/users', undefined, norm);

  // --- 4. auth-methods ----------------------------------------------------------------------------------------------
  await show('auth-methods users (guest)', 'GET', '/api/collections/users/auth-methods');
  await show('auth-methods _superusers', 'GET', '/api/collections/_superusers/auth-methods');
  await show('auth-methods base collection', 'GET', '/api/collections/plain/auth-methods');
  await show('auth-methods missing', 'GET', '/api/collections/nope/auth-methods');
  await show('auth-methods full', 'GET', '/api/collections/full/auth-methods');
  await show('auth-with-password missing collection', 'POST', '/api/collections/nope/auth-with-password', { identity: 'a', password: 'b' });
  await show('auth-with-password base collection', 'POST', '/api/collections/plain/auth-with-password', { identity: 'a', password: 'b' });
  await show('records list missing collection', 'GET', '/api/collections/nope/records');
  await S('impersonate missing collection', 'POST', '/api/collections/nope/impersonate/abc', {});
  await S('impersonate missing record', 'POST', '/api/collections/users/impersonate/abc', { duration: -1 });
  await S('auth-refresh as superuser on users', 'POST', '/api/collections/users/auth-refresh');
  await S('members: password off', 'PATCH', '/api/collections/members', { passwordAuth: { enabled: false } }, (j) => j.passwordAuth);
  await show('auth-methods password off', 'GET', '/api/collections/members/auth-methods');
  await S('members: otp + mfa on', 'PATCH', '/api/collections/members', { passwordAuth: { enabled: true }, otp: { enabled: true, duration: 120 }, mfa: { enabled: true, duration: 300 } }, (j) => [j.otp, j.mfa]);
  await show('auth-methods otp + mfa', 'GET', '/api/collections/members/auth-methods');
  await show('auth-methods with fields', 'GET', '/api/collections/members/auth-methods?fields=password,mfa.enabled');
  await S('members: otp + mfa off', 'PATCH', '/api/collections/members', { otp: { enabled: false }, mfa: { enabled: false } }, (j) => [j.otp.enabled, j.mfa.enabled]);

  // --- 5. Identity fields and password sign-in -----------------------------------------------------------------------
  await S('people collection', 'POST', '/api/collections', {
    name: 'people', type: 'auth', listRule: '', viewRule: '', createRule: '', updateRule: '',
    fields: [{ name: 'username', type: 'text' }, { name: 'code', type: 'text' }],
    indexes: ['CREATE UNIQUE INDEX idx_people_username ON people (username COLLATE NOCASE)', 'CREATE UNIQUE INDEX idx_people_code ON people (code)'],
    passwordAuth: { enabled: true, identityFields: ['username', 'email', 'code'] },
  }, (j) => j.passwordAuth);
  for (const [email, username, code] of [['alice@example.test', 'Alice', 'A1'], ['bob@example.test', 'bob', 'B1'], ['carol@example.test', 'carol@example.test', 'C1']])
    await api('POST', '/api/collections/people/records', { email, username, code, password: 'password123', passwordConfirm: 'password123' }, su);
  const who = (j) => j.record?.email ?? j;
  for (const [label, identity, extra] of [
    ['by email', 'alice@example.test', {}], ['by email upper case', 'ALICE@example.test', {}], ['by username', 'Alice', {}],
    ['by username other case (NOCASE index)', 'alice', {}], ['by code', 'B1', {}], ['by code other case', 'b1', {}],
    ['username that looks like an email', 'carol@example.test', {}],
    ['identityField=username', 'bob', { identityField: 'username' }], ['identityField=username with an email', 'bob@example.test', { identityField: 'username' }],
    ['identityField=email', 'bob@example.test', { identityField: 'email' }], ['identityField not listed', 'bob', { identityField: 'name' }],
    ['identityField empty', 'bob', { identityField: '' }], ['identityField too long', 'bob', { identityField: 'x'.repeat(256) }],
    ['identity empty', '', {}], ['identity 256 chars', 'x'.repeat(256), {}], ['unknown identity', 'nobody', {}],
  ]) {
    const r = await signIn('people', identity, 'password123', extra);
    line(`sign in ${label}`, r.status >= 400 ? `${r.status} ${brief(r.json)}` : `${r.status} ${who(r.json)}`);
  }
  for (const [label, body] of [['password empty', { identity: 'bob', password: '' }], ['password 256', { identity: 'bob', password: 'x'.repeat(256) }],
    ['wrong password', { identity: 'bob', password: 'wrong-password' }], ['identity number', { identity: 5, password: 'password123' }], ['no body', undefined]])
    await show(`sign in ${label}`, 'POST', '/api/collections/people/auth-with-password', body);
  await show('sign in invalid json body', 'POST', '/api/collections/people/auth-with-password', 'identity=bob&password=password123', undefined, who);
  await S('people: email only', 'PATCH', '/api/collections/people', { passwordAuth: { identityFields: ['email'] } }, (j) => j.passwordAuth);
  line('sign in by username, email only', (await signIn('people', 'bob')).status);
  await S('people: password off', 'PATCH', '/api/collections/people', { passwordAuth: { enabled: false } }, (j) => j.passwordAuth);
  const off = await signIn('people', 'bob@example.test');
  line('sign in with password off', `${off.status} ${brief(off.json)}`);
  const offBad = await signIn('people', '', '');
  line('sign in with password off, empty body', `${offBad.status} ${brief(offBad.json)}`);
  await S('people: password on again', 'PATCH', '/api/collections/people', { passwordAuth: { enabled: true, identityFields: ['email', 'username'] } }, (j) => j.passwordAuth);

  // --- 6. authRule --------------------------------------------------------------------------------------------------
  const bobToken = (await signIn('people', 'bob')).json.token;
  for (const rule of [null, 'verified = true', 'id = @request.auth.id', '@request.context = "password"', 'username = "bob"', '@request.body.identity = "bob"', '@request.headers.x_test = "1"']) {
    await api('PATCH', '/api/collections/people', { authRule: rule }, su);
    const fresh = (await signIn('people', 'bob')).json;
    const pw = await signIn('people', 'bob');
    const withHeader = await fetch(`${srv.url}/api/collections/people/auth-with-password`, {
      method: 'POST', headers: { 'content-type': 'application/json', 'x-test': '1' }, body: JSON.stringify({ identity: 'bob', password: 'password123' }) });
    const asSuperuser = await signIn('people', 'bob', 'password123', {}, su);
    const refresh = await api('POST', '/api/collections/people/auth-refresh', undefined, fresh?.token ?? bobToken);
    const imp = await api('POST', `/api/collections/people/impersonate/${(await api('GET', '/api/collections/people/records?filter=username="bob"', undefined, su)).json.items[0].id}`, {}, su);
    line(`authRule ${brief(rule)}`, `password ${pw.status} ${pw.status >= 400 ? brief(pw.json) : ''}| header ${withHeader.status} | with superuser token ${asSuperuser.status} | refresh ${refresh.status} ${refresh.status >= 400 ? brief(refresh.json) : ''}| impersonate ${imp.status}`);
  }
  await api('PATCH', '/api/collections/people', { authRule: '' }, su);
  await api('PATCH', '/api/collections/people/records/' + (await api('GET', '/api/collections/people/records?filter=username="bob"', undefined, su)).json.items[0].id, { verified: true }, su);
  await api('PATCH', '/api/collections/people', { authRule: 'verified = true' }, su);
  line('authRule verified, verified user', (await signIn('people', 'bob')).status);
  line('authRule verified, unverified user', (await signIn('people', 'carol@example.test')).status);
  await api('PATCH', '/api/collections/people', { authRule: '' }, su);

  // --- 7. Token durations -------------------------------------------------------------------------------------------
  await api('PATCH', '/api/collections/people', { authToken: { duration: 1000 }, fileToken: { duration: 300 } }, su);
  const pt = (await signIn('people', 'bob')).json.token;
  line('auth token ttl', ttl(pt));
  line('auth token claims', Object.keys(claims(pt)).sort());
  const ft = (await api('POST', '/api/files/token', undefined, pt)).json.token;
  line('file token ttl', ttl(ft));
  line('file token claims', Object.keys(claims(ft)).sort());
  line('superuser token ttl', suTtl);
  const bobId = claims(pt).id;
  for (const d of [0, 50, -1, 3.5, '20', null]) {
    const r = await api('POST', `/api/collections/people/impersonate/${bobId}`, { duration: d }, su);
    line(`impersonate duration ${brief(d)}`, r.status >= 400 ? `${r.status} ${brief(r.json)}` : `${r.status} ttl ${ttl(r.json.token)} refreshable ${claims(r.json.token).refreshable}`);
  }
  const imp = (await api('POST', `/api/collections/people/impersonate/${bobId}`, { duration: 50 }, su)).json.token;
  const impRefresh = await api('POST', '/api/collections/people/auth-refresh', undefined, imp);
  line('refresh of an impersonate token', `${impRefresh.status} same token ${impRefresh.json?.token === imp}`);
  const normalRefresh = await api('POST', '/api/collections/people/auth-refresh', undefined, pt);
  line('refresh of a normal token', `${normalRefresh.status} ttl ${ttl(normalRefresh.json.token)}`);
  // A file token is signed with the fileToken secret: it is not accepted as an auth token, and vice versa.
  line('file token as auth', (await api('POST', '/api/collections/people/auth-refresh', undefined, ft)).status);
  await api('PATCH', '/api/collections/people', { fileToken: { duration: 200 } }, su);
  line('file token after fileToken change still valid', ttl(ft) > 0);
  await api('PATCH', '/api/collections/people', { authToken: { duration: 432000 }, fileToken: { duration: 180 } }, su);

  // --- 8. manageRule ------------------------------------------------------------------------------------------------
  await S('staff collection', 'POST', '/api/collections', {
    name: 'staff', type: 'auth', listRule: '', viewRule: '', createRule: '', updateRule: '@request.auth.id != ""',
    fields: [{ name: 'boss', type: 'bool' }], manageRule: '@request.auth.boss = true',
  }, (j) => j.manageRule);
  const mk = async (email, extra = {}) => (await api('POST', '/api/collections/staff/records', { email, password: 'password123', passwordConfirm: 'password123', ...extra }, su)).json.id;
  const bossId = await mk('boss@example.test', { boss: true });
  const s1Id = await mk('s1@example.test');
  const s2Id = await mk('s2@example.test');
  const boss = (await signIn('staff', 'boss@example.test')).json.token;
  const s1 = (await signIn('staff', 's1@example.test')).json.token;
  const upd = (label, id, body, token, pick = (j) => [j.email, j.verified]) => show(`manage: ${label}`, 'PATCH', `/api/collections/staff/records/${id}`, body, token, pick);
  await upd('boss sets password without oldPassword', s2Id, { password: 'newpassword1', passwordConfirm: 'newpassword1' }, boss);
  line('manage: s2 signs in with the new password', (await signIn('staff', 's2@example.test', 'newpassword1')).status);
  await upd('s1 sets own password without oldPassword', s1Id, { password: 'newpassword1', passwordConfirm: 'newpassword1' }, s1);
  await upd('s1 sets own password with wrong oldPassword', s1Id, { password: 'newpassword1', passwordConfirm: 'newpassword1', oldPassword: 'nope-nope' }, s1);
  await upd('s1 sends only oldPassword', s1Id, { oldPassword: 'password123' }, s1);
  await upd('s1 sends only passwordConfirm', s1Id, { passwordConfirm: 'password123' }, s1);
  await upd('boss sets s2 email', s2Id, { email: 's2new@example.test' }, boss);
  await upd('s1 sets own email', s1Id, { email: 's1new@example.test' }, s1);
  await upd('s1 sends own email unchanged', s1Id, { email: 's1@example.test' }, s1);
  await upd('boss sets s2 verified', s2Id, { verified: true }, boss);
  await upd('s1 sets own verified', s1Id, { verified: true }, s1);
  await upd('s1 sends verified false (unchanged)', s1Id, { verified: false }, s1);
  await upd('s1 sets boss on itself', s1Id, { boss: true }, s1, (j) => j.boss);
  await upd('s1 unsets boss again', s1Id, { boss: false }, s1, (j) => j.boss);
  await show('manage: guest creates verified', 'POST', '/api/collections/staff/records', { email: 'g1@example.test', password: 'password123', passwordConfirm: 'password123', verified: true }, undefined, (j) => j.verified);
  await show('manage: boss creates verified', 'POST', '/api/collections/staff/records', { email: 'g2@example.test', password: 'password123', passwordConfirm: 'password123', verified: true }, boss, (j) => [j.email, j.verified]);
  await show('manage: s1 creates verified', 'POST', '/api/collections/staff/records', { email: 'g3@example.test', password: 'password123', passwordConfirm: 'password123', verified: true }, s1, (j) => j.verified);
  await show('manage: guest creates unverified', 'POST', '/api/collections/staff/records', { email: 'g4@example.test', password: 'password123', passwordConfirm: 'password123', verified: false }, undefined, (j) => j.verified);
  const emails = (j) => j.items.map((r) => `${r.id === bossId ? 'boss' : r.id === s1Id ? 's1' : r.id === s2Id ? 's2' : 'other'}:${r.email ?? '-'}`).sort();
  await show('manage: list as boss', 'GET', '/api/collections/staff/records', undefined, boss, emails);
  await show('manage: list as s1', 'GET', '/api/collections/staff/records', undefined, s1, emails);
  await show('manage: list as guest', 'GET', '/api/collections/staff/records', undefined, undefined, emails);
  await show('manage: view s2 as boss', 'GET', `/api/collections/staff/records/${s2Id}`, undefined, boss, (j) => j.email ?? '-');
  await S('notes collection', 'POST', '/api/collections', { name: 'notes', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'owner', type: 'relation', collectionId: (await api('GET', '/api/collections/staff', undefined, su)).json.id, maxSelect: 1 }] }, (j) => j.name);
  await api('POST', '/api/collections/notes/records', { owner: s2Id }, su);
  await show('manage: expand as boss', 'GET', '/api/collections/notes/records?expand=owner', undefined, boss, (j) => j.items.map((n) => n.expand?.owner?.email ?? '-'));
  await show('manage: expand as s1', 'GET', '/api/collections/notes/records?expand=owner', undefined, s1, (j) => j.items.map((n) => n.expand?.owner?.email ?? '-'));
  await S('staff: manageRule null', 'PATCH', '/api/collections/staff', { manageRule: null }, (j) => j.manageRule);
  await upd('boss without manageRule sets s2 verified', s2Id, { verified: false }, boss);
  await show('manage: list as boss without manageRule', 'GET', '/api/collections/staff/records', undefined, boss, emails);
  await S('staff: manageRule on record field', 'PATCH', '/api/collections/staff', { manageRule: 'boss = false && @request.auth.boss = true' }, (j) => j.manageRule);
  await upd('boss sets s2 verified (record matches)', s2Id, { verified: false }, boss);
  await upd('boss sets boss verified (record fails)', bossId, { verified: true }, boss);
} finally {
  await srv.stop();
}

// --- 9. The superuser CLI (a fresh data folder, no server running) ----------------------------------------------------
const dir = mkdtempSync(join(tmpdir(), `${kind}-cli-`));
const exe = exePath(kind);
// Colour codes, Go's log timestamp and line breaks are removed.
const strip = (s) => s.replace(/\x1b\[[0-9;]*m/g, '').replace(/\r/g, '').replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /gm, '').trim().replace(/\n/g, ' / ');
const cli = (label, ...args) => {
  const r = spawnSync(exe, [...args, `--dir=${dir}`], { encoding: 'utf8', timeout: 60_000 });
  line(`cli ${label}`, `exit ${r.status} | out ${brief(strip(r.stdout))} | err ${brief(strip(r.stderr))}`);
};
try {
  cli('create', 'superuser', 'create', 'cli@example.test', 'password123');
  cli('create again', 'superuser', 'create', 'cli@example.test', 'password123');
  cli('create short password', 'superuser', 'create', 'cli2@example.test', 'short');
  cli('update', 'superuser', 'update', 'cli@example.test', 'password456');
  cli('update missing', 'superuser', 'update', 'nobody@example.test', 'password456');
  cli('update short password', 'superuser', 'update', 'cli@example.test', 'short');
  cli('update one argument', 'superuser', 'update', 'cli@example.test');
  cli('update bad email', 'superuser', 'update', 'not-an-email', 'password456');
  cli('upsert new', 'superuser', 'upsert', 'cli3@example.test', 'password123');
  cli('upsert existing', 'superuser', 'upsert', 'cli3@example.test', 'password789');
  cli('delete', 'superuser', 'delete', 'cli3@example.test');
  cli('delete again', 'superuser', 'delete', 'cli3@example.test');
  cli('delete no argument', 'superuser', 'delete');
  cli('delete bad email', 'superuser', 'delete', 'nope');
  cli('otp', 'superuser', 'otp', 'cli@example.test');
  cli('otp missing', 'superuser', 'otp', 'nobody@example.test');
  cli('otp no argument', 'superuser', 'otp');
  cli('ips set', 'superuser', 'ips', '127.0.0.1', '10.0.0.0/24');
  cli('ips invalid', 'superuser', 'ips', 'nope');
  cli('ips clear', 'superuser', 'ips');
  // Only the exit code and first line of the help text: the rest is cobra's flag list.
  const help = spawnSync(exe, ['superuser', 'nope', `--dir=${dir}`], { encoding: 'utf8', timeout: 60_000 });
  line('cli unknown subcommand', `exit ${help.status} | first line ${brief(strip(help.stdout).split(' / ')[0])}`);
  cli('delete the last superuser', 'superuser', 'delete', 'cli@example.test');
} finally {
  for (let i = 0; i < 20; i++) {
    try { rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; }
    catch { await new Promise((r) => setTimeout(r, 100)); }
  }
}
