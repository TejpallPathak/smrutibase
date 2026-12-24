// Probe: the auth-support system collections (_mfas, _otps, _externalAuths, _authOrigins), one-time passwords, MFA,
// sign-in origins (new-device alerts) and `superuser otp` (B7 part 1). Prints one line per case; run it with pb and sb
// and diff the two outputs.
// Neither server has an email transport here (no SMTP, no sendmail), so OTP and new-device emails fail in the
// background, as they do on any server without one.
// Usage: node tests/probe/otp-mfa-probe.mjs [pb|sb]
// Expected differences: none known.
import { spawnSync } from 'node:child_process';
import { exePath, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// Random ids, tokens and dates are replaced; everything else is printed as it is.
const ID = /^[a-z0-9]{15}$/, JWT = /^eyJ[\w-]+\.[\w-]+\.[\w-]+$/, DATE = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z$/;
const norm = (v) => JSON.parse(JSON.stringify(v ?? null), (k, x) => {
  if (typeof x !== 'string') return x;
  if (ID.test(x)) return '<id>';
  if (JWT.test(x)) return '<jwt>';
  if (DATE.test(x)) return '<date>';
  return x;
});
const brief = (x) => JSON.stringify(norm(x));
const line = (label, value) => console.log(`${label}: ${typeof value === 'string' ? value : brief(value)}`);

const api = async (method, path, body, token, headers = {}) => {
  const h = { ...headers };
  if (token) h.authorization = token;
  if (body !== undefined) h['content-type'] = 'application/json';
  const res = await fetch(srv.url + path, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
};
const show = async (label, method, path, body, token, pick = (j) => j, headers) => {
  const r = await api(method, path, body, token, headers);
  line(label, r.status >= 400 ? `${r.status} ${brief(r.json)}` : `${r.status} ${brief(pick(r.json))}`);
  return r;
};
const collectionJson = (c) => (c && typeof c === 'object' ? { ...c, created: '*', updated: '*' } : c);

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const S = (label, method, path, body, pick, headers) => show(label, method, path, body, su, pick, headers);
  const count = async (name, filter) => (await api('GET', `/api/collections/${name}/records?perPage=1&filter=${encodeURIComponent(filter)}`, undefined, su)).json?.totalItems;
  const rels = async (id) => ({
    mfas: await count('_mfas', `recordRef = "${id}"`), otps: await count('_otps', `recordRef = "${id}"`),
    externalAuths: await count('_externalAuths', `recordRef = "${id}"`), authOrigins: await count('_authOrigins', `recordRef = "${id}"`),
  });
  const users = (await api('GET', '/api/collections/users', undefined, su)).json;
  const signUp = async (email, extra = {}) => (await api('POST', '/api/collections/users/records', { email, password: 'Password-123', passwordConfirm: 'Password-123', ...extra }, su)).json;
  const otpFor = async (record, password = '123456', extra = {}) =>
    (await api('POST', '/api/collections/_otps/records', { collectionRef: record.collectionId, recordRef: record.id, password, ...extra }, su)).json;
  const login = (email, password = 'Password-123', extra = {}, headers) => api('POST', '/api/collections/users/auth-with-password', { identity: email, password, ...extra }, undefined, headers);

  // --- 1. The system collections ---------------------------------------------------------------------------------
  for (const n of ['_mfas', '_otps', '_externalAuths', '_authOrigins']) await S(`collection ${n}`, 'GET', `/api/collections/${n}`, undefined, collectionJson);
  await S('collections list names', 'GET', '/api/collections?perPage=100&sort=created', undefined, (j) => j.items.map((c) => c.name));
  await S('change a system collection rule', 'PATCH', '/api/collections/_otps', { listRule: '' });
  await S('change a system collection field list', 'PATCH', '/api/collections/_mfas', { name: 'mfas2' });
  await S('delete a system collection', 'DELETE', '/api/collections/_authOrigins');
  await S('users authAlert default', 'GET', '/api/collections/users', undefined, (j) => j.authAlert.enabled);

  // --- 2. Records API on the system collections ------------------------------------------------------------------
  const u1 = await signUp('u1@probe.test');
  const posts = (await api('POST', '/api/collections', { name: 'posts', type: 'base', fields: [{ name: 'title', type: 'text' }] }, su)).json;
  await show('guest lists _otps', 'GET', '/api/collections/_otps/records');
  await S('create _otps empty', 'POST', '/api/collections/_otps/records', {});
  await S('create _otps unknown collection', 'POST', '/api/collections/_otps/records', { collectionRef: 'nope', recordRef: u1.id, password: '123456' });
  await S('create _otps base collection', 'POST', '/api/collections/_otps/records', { collectionRef: posts.id, recordRef: u1.id, password: '123456' });
  await S('create _otps unknown record', 'POST', '/api/collections/_otps/records', { collectionRef: users.id, recordRef: 'nope', password: '123456' });
  await S('create _otps by name', 'POST', '/api/collections/_otps/records', { collectionRef: 'users', recordRef: u1.id, password: '123456' });
  await S('create _otps valid', 'POST', '/api/collections/_otps/records', { collectionRef: users.id, recordRef: u1.id, password: '123456', sentTo: 'x@probe.test' });
  await S('list _otps (password and sentTo hidden)', 'GET', '/api/collections/_otps/records', undefined, (j) => j.items);
  await S('create _externalAuths unknown provider', 'POST', '/api/collections/_externalAuths/records', { collectionRef: users.id, recordRef: u1.id, provider: 'nope', providerId: '1' });
  await S('create _externalAuths valid', 'POST', '/api/collections/_externalAuths/records', { collectionRef: users.id, recordRef: u1.id, provider: 'google', providerId: '1' });
  await S('create _externalAuths duplicate provider', 'POST', '/api/collections/_externalAuths/records', { collectionRef: users.id, recordRef: u1.id, provider: 'google', providerId: '2' });
  await S('create _mfas valid', 'POST', '/api/collections/_mfas/records', { collectionRef: users.id, recordRef: u1.id, method: 'password' });
  await S('create _authOrigins valid', 'POST', '/api/collections/_authOrigins/records', { collectionRef: users.id, recordRef: u1.id, fingerprint: 'abc' });
  const u1Token = (await login('u1@probe.test')).json?.token;
  await show('user lists own _externalAuths', 'GET', '/api/collections/_externalAuths/records', undefined, u1Token, (j) => j.items.map((x) => x.provider));
  await show('user lists own _mfas', 'GET', '/api/collections/_mfas/records', undefined, u1Token, (j) => j.items.map((x) => x.method));
  await show('user creates _mfas', 'POST', '/api/collections/_mfas/records', { collectionRef: users.id, recordRef: u1.id, method: 'x' }, u1Token);
  const own = (await api('GET', '/api/collections/_externalAuths/records', undefined, u1Token)).json?.items?.[0];
  await show('user deletes own _externalAuths', 'DELETE', `/api/collections/_externalAuths/records/${own?.id}`, undefined, u1Token);

  // --- 3. One-time passwords ------------------------------------------------------------------------------------
  await show('request-otp, OTP off', 'POST', '/api/collections/users/request-otp', { email: 'u1@probe.test' });
  await show('auth-with-otp, OTP off', 'POST', '/api/collections/users/auth-with-otp', { otpId: 'x', password: 'y' });
  await S('enable OTP', 'PATCH', '/api/collections/users', { otp: { enabled: true } }, (j) => j.otp);
  await show('request-otp empty', 'POST', '/api/collections/users/request-otp', {});
  await show('request-otp bad email', 'POST', '/api/collections/users/request-otp', { email: 'nope' });
  await show('request-otp wrong type', 'POST', '/api/collections/users/request-otp', { email: 1 });
  await show('request-otp unknown email', 'POST', '/api/collections/users/request-otp', { email: 'nobody@probe.test' });
  const u2 = await signUp('u2@probe.test');
  await show('request-otp known email', 'POST', '/api/collections/users/request-otp', { email: 'u2@probe.test' });
  await show('request-otp missing collection', 'POST', '/api/collections/nope/request-otp', { email: 'u2@probe.test' });
  await show('request-otp base collection', 'POST', '/api/collections/posts/request-otp', { email: 'u2@probe.test' });
  await sleep(1000);
  line('OTPs left after the email failed', await count('_otps', `recordRef = "${u2.id}"`));
  await show('auth-with-otp empty', 'POST', '/api/collections/users/auth-with-otp', {});
  await show('auth-with-otp long password', 'POST', '/api/collections/users/auth-with-otp', { otpId: 'x', password: 'p'.repeat(72) });
  await show('auth-with-otp unknown id', 'POST', '/api/collections/users/auth-with-otp', { otpId: 'nope', password: '123456' });
  let otp = await otpFor(u2);
  await show('auth-with-otp wrong password', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '000000' });
  await show('auth-with-otp', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });
  await show('auth-with-otp used again', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });
  const staff = (await api('POST', '/api/collections', { name: 'staff', type: 'auth', otp: { enabled: true } }, su)).json;
  const s1 = (await api('POST', '/api/collections/staff/records', { email: 's1@probe.test', password: 'Password-123', passwordConfirm: 'Password-123' }, su)).json;
  otp = await otpFor(s1);
  await show('auth-with-otp, OTP of another collection', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });
  const u3 = await signUp('u3@probe.test');
  otp = await otpFor(u3, '123456', { sentTo: 'u3@probe.test' });
  await show('auth-with-otp sent to the email verifies', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' }, undefined, (j) => ({ verified: j.record.verified, token: j.token }));
  await show('old password after the verified upgrade', 'POST', '/api/collections/users/auth-with-password', { identity: 'u3@probe.test', password: 'Password-123' });
  const u4 = await signUp('u4@probe.test');
  otp = await otpFor(u4, '123456', { sentTo: 'other@probe.test' });
  await show('auth-with-otp sent elsewhere', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' }, undefined, (j) => j.record.verified);
  const u5 = await signUp('u5@probe.test');
  otp = await otpFor(u5);
  const attempts = [];
  for (let i = 0; i < 7; i++) attempts.push((await api('POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '000000' })).status);
  line('wrong OTP 7 times', attempts.join(','));
  await show('the right OTP after the limit', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });

  // --- 4. MFA ---------------------------------------------------------------------------------------------------
  await S('enable MFA', 'PATCH', '/api/collections/users', { mfa: { enabled: true } }, (j) => j.mfa);
  const u6 = await signUp('u6@probe.test');
  const first = await show('password sign-in asks for MFA', 'POST', '/api/collections/users/auth-with-password', { identity: 'u6@probe.test', password: 'Password-123' });
  const mfaId = first.json?.mfaId;
  await S('the MFA record', 'GET', `/api/collections/_mfas/records?filter=${encodeURIComponent(`recordRef = "${u6.id}"`)}`, undefined, (j) => j.items);
  await show('same method again', 'POST', '/api/collections/users/auth-with-password', { identity: 'u6@probe.test', password: 'Password-123', mfaId });
  await show('bad mfaId', 'POST', '/api/collections/users/auth-with-password', { identity: 'u6@probe.test', password: 'Password-123', mfaId: 'nope' });
  otp = await otpFor(u6);
  await show('OTP without mfaId', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });
  otp = await otpFor(u6);
  await show('OTP with the mfaId', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456', mfaId }, undefined, (j) => Object.keys(j));
  line('MFA records after success', await count('_mfas', `recordRef = "${u6.id}"`));
  const second = (await login('u6@probe.test')).json?.mfaId;
  otp = await otpFor(u6);
  await show('mfaId in the query', 'POST', `/api/collections/users/auth-with-otp?mfaId=${second}`, { otpId: otp.id, password: '123456' }, undefined, (j) => Object.keys(j));
  const u7 = await signUp('u7@probe.test');
  const other = (await login('u7@probe.test')).json?.mfaId;
  otp = await otpFor(u6);
  await show('mfaId of another user', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456', mfaId: other });
  await show('mfaId wrong type', 'POST', '/api/collections/users/auth-with-password', { identity: 'u6@probe.test', password: 'Password-123', mfaId: 1 });
  await show('impersonate skips MFA', 'POST', `/api/collections/users/impersonate/${u6.id}`, {}, su, (j) => Object.keys(j));
  const imp = (await api('POST', `/api/collections/users/impersonate/${u6.id}`, {}, su)).json?.token;
  await show('auth-refresh skips MFA', 'POST', '/api/collections/users/auth-refresh', undefined, imp, (j) => Object.keys(j));
  await S('MFA rule that does not match', 'PATCH', '/api/collections/users', { mfa: { rule: 'email = "nobody@probe.test"' } }, (j) => j.mfa);
  await show('password sign-in without MFA', 'POST', '/api/collections/users/auth-with-password', { identity: 'u6@probe.test', password: 'Password-123' }, undefined, (j) => Object.keys(j));
  await S('MFA rule that matches', 'PATCH', '/api/collections/users', { mfa: { rule: 'email = "u6@probe.test"' } }, (j) => j.mfa.rule);
  await show('password sign-in with MFA by rule', 'POST', '/api/collections/users/auth-with-password', { identity: 'u6@probe.test', password: 'Password-123' }, undefined, (j) => Object.keys(j));
  await show('another user is not asked', 'POST', '/api/collections/users/auth-with-password', { identity: 'u7@probe.test', password: 'Password-123' }, undefined, (j) => Object.keys(j));
  await S('MFA rule on @request', 'PATCH', '/api/collections/users', { mfa: { rule: '@request.body.code = "1"' } }, (j) => j.mfa.rule);
  await show('rule on the body, matching', 'POST', '/api/collections/users/auth-with-password', { identity: 'u7@probe.test', password: 'Password-123', code: '1' }, undefined, (j) => Object.keys(j));
  await show('rule on the body, not matching', 'POST', '/api/collections/users/auth-with-password', { identity: 'u7@probe.test', password: 'Password-123', code: '2' }, undefined, (j) => Object.keys(j));
  await S('MFA rule cleared', 'PATCH', '/api/collections/users', { mfa: { rule: '' } }, (j) => j.mfa.rule);

  // --- 5. Clean-up on changes and deletes ---------------------------------------------------------------------------
  await login('u6@probe.test');
  line('before a password change', await rels(u6.id));
  await S('superuser changes the password', 'PATCH', `/api/collections/users/records/${u6.id}`, { password: 'Password-456', passwordConfirm: 'Password-456' }, (j) => j.email);
  line('after a password change', await rels(u6.id));
  await otpFor(u6);
  await api('POST', '/api/collections/_externalAuths/records', { collectionRef: users.id, recordRef: u6.id, provider: 'github', providerId: '6' }, su);
  await S('superuser sets emailVisibility (no password change)', 'PATCH', `/api/collections/users/records/${u6.id}`, { emailVisibility: true }, (j) => j.emailVisibility);
  line('after an unrelated change', await rels(u6.id));
  const u6Token = (await api('POST', `/api/collections/users/impersonate/${u6.id}`, { duration: 1000 }, su)).json?.token;
  await S('superuser sets verified', 'PATCH', `/api/collections/users/records/${u6.id}`, { verified: true }, (j) => j.verified);
  line('after the verified upgrade', await rels(u6.id));
  await show('token from before the verified upgrade', 'POST', '/api/collections/users/auth-refresh', undefined, u6Token, (j) => Object.keys(j));
  await api('POST', '/api/collections/_externalAuths/records', { collectionRef: users.id, recordRef: u6.id, provider: 'github', providerId: '6' }, su);
  await otpFor(u6);
  await login('u6@probe.test', 'Password-456');
  line('before the record is deleted', await rels(u6.id));
  await S('delete the record', 'DELETE', `/api/collections/users/records/${u6.id}`);
  line('after the record is deleted', await rels(u6.id));
  await api('POST', '/api/collections/_mfas/records', { collectionRef: staff.id, recordRef: s1.id, method: 'password' }, su);
  await api('POST', '/api/collections/_externalAuths/records', { collectionRef: staff.id, recordRef: s1.id, provider: 'github', providerId: '1' }, su);
  line('staff before the collection is deleted', await rels(s1.id));
  await S('delete the staff collection', 'DELETE', '/api/collections/staff');
  line('staff after the collection is deleted', await rels(s1.id));

  // --- 6. Sign-in origins (new-device alerts) ------------------------------------------------------------------------
  await S('MFA off', 'PATCH', '/api/collections/users', { mfa: { enabled: false } }, (j) => j.mfa.enabled);
  const u8 = await signUp('u8@probe.test');
  const t8 = (await login('u8@probe.test')).json?.token;
  await show('origins after the first sign-in', 'GET', '/api/collections/_authOrigins/records', undefined, t8, (j) => j.items);
  await login('u8@probe.test');
  line('origins after the same device again', await count('_authOrigins', `recordRef = "${u8.id}"`));
  await show('sign-in from another device', 'POST', '/api/collections/users/auth-with-password', { identity: 'u8@probe.test', password: 'Password-123' }, undefined, (j) => Object.keys(j), { 'user-agent': 'probe-device-2' });
  line('origins after another device (the alert email failed)', await count('_authOrigins', `recordRef = "${u8.id}"`));
  otp = await otpFor(u8);
  await show('OTP sign-in from the same device', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' }, undefined, (j) => Object.keys(j));
  line('origins after an OTP sign-in', await count('_authOrigins', `recordRef = "${u8.id}"`));
  await api('POST', `/api/collections/users/impersonate/${u8.id}`, {}, su);
  await api('POST', '/api/collections/users/auth-refresh', undefined, t8);
  line('origins after impersonate and refresh', await count('_authOrigins', `recordRef = "${u8.id}"`));
  const origin = (await api('GET', '/api/collections/_authOrigins/records', undefined, t8)).json?.items?.[0];
  await show('user deletes own origin', 'DELETE', `/api/collections/_authOrigins/records/${origin?.id}`, undefined, t8);
  await S('authAlert off', 'PATCH', '/api/collections/users', { authAlert: { enabled: false } }, (j) => j.authAlert.enabled);
  const u9 = await signUp('u9@probe.test');
  await login('u9@probe.test');
  line('origins with authAlert off', await count('_authOrigins', `recordRef = "${u9.id}"`));
  const t9 = await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password });
  line('superuser sign-in origins', await count('_authOrigins', `collectionRef = "pbc_3142635823"`) + (t9.status === 200 ? '' : ` (${t9.status})`));

  // --- 7. Expired OTP and MFA ---------------------------------------------------------------------------------------
  await S('short OTP and MFA durations', 'PATCH', '/api/collections/users', { otp: { duration: 10 }, mfa: { enabled: true, duration: 10 } }, (j) => [j.otp.duration, j.mfa.duration]);
  const u10 = await signUp('u10@probe.test');
  const oldOtp = await otpFor(u10);
  const oldMfa = (await login('u10@probe.test')).json?.mfaId;
  await sleep(11_500);
  await show('expired OTP', 'POST', '/api/collections/users/auth-with-otp', { otpId: oldOtp.id, password: '123456' });
  otp = await otpFor(u10);
  await show('expired MFA', 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456', mfaId: oldMfa });
  line('expired MFA record left', await count('_mfas', `id = "${oldMfa}"`));
  await S('MFA off again', 'PATCH', '/api/collections/users', { mfa: { enabled: false } }, (j) => j.mfa.enabled);

  // --- 8. superuser otp (run against the live data folder) ----------------------------------------------------------
  const strip = (s) => s.replace(/\x1b\[[0-9;]*m/g, '').replace(/\r/g, '').replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /gm, '').trim();
  const cli = (...args) => spawnSync(exePath(kind), [...args, `--dir=${srv.dataDir}`], { encoding: 'utf8', timeout: 60_000 });
  let r = cli('superuser', 'otp', srv.email);
  line('cli otp, OTP off', `exit ${r.status} | ${brief(strip(r.stderr) || strip(r.stdout))}`);
  await S('enable superuser OTP', 'PATCH', '/api/collections/_superusers', { otp: { enabled: true } }, (j) => [j.otp.enabled, j.mfa.enabled]);
  r = cli('superuser', 'otp', srv.email);
  const out = strip(r.stdout);
  const otpId = out.match(/Id:\s+(\S+)/)?.[1], pass = out.match(/Pass:\s+(\S+)/)?.[1];
  line('cli otp', `exit ${r.status} | ${brief(out.replace(otpId ?? '-', '<id>').replace(pass ?? '-', '<pass>'))} | pass length ${pass?.length}`);
  r = cli('superuser', 'otp', 'nobody@probe.test');
  line('cli otp, unknown email', `exit ${r.status} | ${brief(strip(r.stderr))}`);
  const suFirst = await show('superuser password sign-in now asks for MFA', 'POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password }, undefined, (j) => Object.keys(j));
  await show('superuser OTP sign-in with the mfaId', 'POST', '/api/collections/_superusers/auth-with-otp', { otpId, password: pass, mfaId: suFirst.json?.mfaId }, undefined, (j) => Object.keys(j));
} finally {
  await srv.stop();
}
