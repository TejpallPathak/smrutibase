// Emails: what PocketBase sends and answers, one block per case, for diffing against SmrutiBase.
// Usage: node tests/probe/mail-probe.mjs pb|sb > out.txt   (diff the two outputs)
// Each server gets its own fake SMTP server (tests/lib/smtp.mjs). Every email is printed as received (headers, MIME
// structure, quoted-printable lines) with the random parts masked at the same length, so line breaks still compare:
// tokens, OTP codes and ids, Date, Message-ID, MIME boundaries and the time in a sign-in alert. The SMTP exchange
// (EHLO, AUTH, MAIL, RCPT and the replies) is printed too.
import { startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const smtp = await startSmtp({ username: 'mailer', password: 'mail-pass' });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// Same-length masks that keep quoted-printable soft line breaks ("=\r\n") where they are.
const SOFT = '\u0001';
const softRe = (s) => s.split('').map((c) => c.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join(`${SOFT}?`);
const maskRuns = (text, re, ch = 'x') => text.replace(re, (m) => m.replace(/[^\u0001]/g, ch));
const literals = [];
function mask(raw) {
  let t = raw.replace(/=\r\n/g, SOFT);
  t = maskRuns(t, new RegExp(`e${SOFT}?y${SOFT}?J[A-Za-z0-9_\\-${SOFT}]+\\.[A-Za-z0-9_\\-${SOFT}]+\\.[A-Za-z0-9_\\-${SOFT}]+`, 'g'), 'T');
  for (const [lit, ch] of literals) t = maskRuns(t, new RegExp(softRe(lit), 'g'), ch);
  t = t.replace(/\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(\.\d+)?Z/g, '<datetime>');
  t = t.replace(/^Date: .*$/m, 'Date: <date>').replace(/^(Message-ID: <)[^@]+@/m, '$1<random>@');
  const boundaries = [...new Set([...t.matchAll(/boundary="([0-9a-f]+)"/g)].map((m) => m[1]))];
  boundaries.forEach((b, i) => { t = t.split(b).join(`<boundary${i + 1}>`); });
  return t.replaceAll(SOFT, '=\r\n');
}
const show = (m) => [
  `  envelope: helo=${m.helo} mail=${m.mailArgs} rcpt=${m.to.join(',')}`,
  ...mask(m.raw).split('\r\n').map((l) => '  | ' + l),
].join('\n');
const exchange = () => smtp.log.map((e) => `  ${e.dir}: ${e.line.replace(/^(AUTH PLAIN )\S+/, '$1<creds>')}`).join('\n');

async function api(method, path, body, token) {
  const res = await fetch(srv.url + path, {
    method, headers: { ...(body !== undefined ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) },
    body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body),
  });
  const text = await res.text();
  let out = text;
  try { out = JSON.stringify(JSON.parse(text)); } catch { /* not JSON */ }
  return { status: res.status, text: out, json: (() => { try { return JSON.parse(text); } catch { return null; } })() };
}

/** Runs one case: prints the answer, then (after waiting for background sends) every email and the SMTP exchange. */
async function run(label, fn, { expectMail = 0, quiet = false } = {}) {
  smtp.clear();
  const r = await fn();
  if (expectMail) {
    const deadline = Date.now() + 10_000;
    while (smtp.messages.length < expectMail && Date.now() < deadline) await sleep(50);
    await smtp.sent();
  } else {
    await sleep(300);
    await smtp.idle();
  }
  console.log(`## ${label}: ${r.status} ${r.text.replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>').replace(/\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(\.\d+)?Z/g, '<datetime>').replace(/"otpId":"\w+"/g, '"otpId":"<id>"')}`);
  console.log(`  emails: ${smtp.messages.length}`);
  if (!quiet) for (const m of smtp.messages) console.log(show(m));
  if (smtp.log.length && !quiet) console.log(exchange());
  return r;
}

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const settings = (patch) => api('PATCH', '/api/settings', patch, su);
  await settings({
    meta: { appName: 'Mail Probe', appURL: 'https://app.example.test', senderName: 'Probe Team', senderAddress: 'noreply@example.test' },
    smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, username: 'mailer', password: 'mail-pass', tls: false },
  });
  await api('POST', '/api/collections/users/records', { id: 'probeuser000001', email: 'user1@example.test', password: 'Password-123', passwordConfirm: 'Password-123', name: 'Ann <A&B>' }, su);
  await api('POST', '/api/collections/users/records', { id: 'probeuser000002', email: 'user2@example.test', password: 'Password-123', passwordConfirm: 'Password-123', verified: true }, su);
  await api('POST', '/api/collections', { name: 'plain', type: 'base', fields: [{ name: 'title', type: 'text' }] }, su);
  const signIn = async (email, password = 'Password-123', ua = 'probe-agent') => (await fetch(srv.url + '/api/collections/users/auth-with-password', {
    method: 'POST', headers: { 'content-type': 'application/json', 'user-agent': ua }, body: JSON.stringify({ identity: email, password }),
  }).then((r) => r.json())).token;
  const user1 = await signIn('user1@example.test');

  // ---- POST /api/settings/test/email ----
  for (const template of ['verification', 'password-reset', 'email-change', 'otp', 'login-alert'])
    await run(`test email ${template}`, () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template }, su), { expectMail: 1 });
  await run('test email to users', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'verification', collection: 'users' }, su), { expectMail: 1 });
  await run('test email guest', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }));
  await run('test email user', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, user1));
  await run('test email empty body', () => api('POST', '/api/settings/test/email', {}, su));
  await run('test email bad values', () => api('POST', '/api/settings/test/email', { email: 'nope', template: 'welcome', collection: 'plain' }, su));
  await run('test email unknown collection', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp', collection: 'missing' }, su));
  await run('test email wrong types', () => api('POST', '/api/settings/test/email', { email: 5, template: 'otp' }, su));
  await run('test email bad JSON', () => api('POST', '/api/settings/test/email', '{', su));

  // SMTP settings and failures
  await settings({ smtp: { authMethod: 'LOGIN', localName: 'mail.probe.test' } });
  await run('AUTH LOGIN and a local name', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su), { expectMail: 1 });
  await settings({ smtp: { authMethod: 'PLAIN', localName: '', password: 'wrong' } });
  await run('wrong SMTP password', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su));
  await settings({ smtp: { username: '', password: '' } });
  await run('no SMTP credentials (server wants auth)', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su));
  await settings({ smtp: { username: 'mailer', password: 'mail-pass' } });
  smtp.state.reject = { rcpt: '550 5.1.1 <to@example.test>: Recipient address rejected' };
  await run('recipient rejected', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su));
  smtp.state.reject = { ehlo: '502 5.5.2 Error: command not recognized' };
  await run('EHLO refused, HELO used', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su), { expectMail: 1 });
  smtp.state.reject = {};
  smtp.state.extensions = ['AUTH PLAIN LOGIN'];
  await run('no 8BITMIME', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su), { expectMail: 1 });
  smtp.state.extensions = ['8BITMIME', 'SMTPUTF8', 'AUTH PLAIN LOGIN'];
  await run('SMTPUTF8 offered', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su), { expectMail: 1 });
  smtp.state.extensions = ['8BITMIME', 'AUTH PLAIN LOGIN', 'SIZE 10240000'];
  await settings({ smtp: { port: 1 } });
  const down = await api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su);
  console.log(`## SMTP port closed: ${down.status} ${JSON.stringify(down.json)}`);
  await settings({ smtp: { enabled: false, port: smtp.port } });
  await run('SMTP off: sendmail', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su));
  await settings({ smtp: { enabled: true } });
  // TLS against a server that answers in plain text; quiet, because the TLS ClientHello is random bytes to the fake server
  await settings({ smtp: { tls: true } });
  await run('TLS to a server without TLS', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su), { quiet: true });
  await settings({ smtp: { tls: false } });
  smtp.state.extensions = ['8BITMIME', 'STARTTLS', 'AUTH PLAIN LOGIN'];
  await run('STARTTLS offered, then refused', () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su));
  smtp.state.extensions = ['8BITMIME', 'AUTH PLAIN LOGIN', 'SIZE 10240000'];

  // Unicode and HTML in names and templates
  await settings({ meta: { appName: 'Ünïcode & <Co>', senderName: 'Équipe "Probe"' } });
  await api('PATCH', '/api/collections/users', {
    verificationTemplate: {
      subject: 'Vérifiez {APP_NAME} — {RECORD:name}',
      body: '<!-- c --><H1>Hi {RECORD:name}</H1>\n<p>Line   one\n\tindented &amp; &nbsp;x &copy; &#169; &#x263A; &notanentity;</p>' +
        '<ul><li>one</li><li><b>two</b> <i>three</i></li></ul><p>a<br>b<br/><br />c</p>' +
        "<p><a href='{APP_URL}/v/{TOKEN}'>Verify <strong>now</strong></a> <a href=\"\">empty</a> <a>no href</a> <a href=\"x\"></a></p>" +
        '<style>p{color:red}</style><script>alert(1)</script><img src="x" alt="img"><table><tr><td>cell1</td><td>cell2</td></tr></table>' +
        '<div>div <span>span</span></div>tail text with a very long line that goes past seventy six characters so quoted printable must wrap it somewhere ' +
        'and contains = signs and trailing spaces   \n<p>Ąčęėįšųūž 日本語 😀</p>',
    },
  }, su);
  await run('custom template with unicode and markup', () => api('POST', '/api/collections/users/request-verification', { email: 'user1@example.test' }), { expectMail: 1 });
  await settings({ meta: { appName: 'Mail Probe', senderName: 'Probe Team' } });
  await api('PATCH', '/api/collections/users', { verificationTemplate: { subject: 'Verify your {APP_NAME} email', body: '<p>Hello,</p>\n<p>Thank you for joining us at {APP_NAME}.</p>\n<p>Click on the button below to verify your email address.</p>\n<p>\n  <a class="btn" href="{APP_URL}/_/#/auth/confirm-verification/{TOKEN}" target="_blank" rel="noopener">Verify</a>\n</p>\n<p>\n  Thanks,<br/>\n  {APP_NAME} team\n</p>' } }, su);

  // ---- verification ----
  await run('request-verification again within 2 minutes', () => api('POST', '/api/collections/users/request-verification', { email: 'user1@example.test' }));
  await run('request-verification unknown email', () => api('POST', '/api/collections/users/request-verification', { email: 'nobody@example.test' }));
  await run('request-verification verified user', () => api('POST', '/api/collections/users/request-verification', { email: 'user2@example.test' }));
  await run('request-verification bad email', () => api('POST', '/api/collections/users/request-verification', { email: 'nope' }));
  await run('request-verification empty', () => api('POST', '/api/collections/users/request-verification', {}));
  await run('request-verification superusers', () => api('POST', '/api/collections/_superusers/request-verification', { email: srv.email }));
  await run('request-verification base collection', () => api('POST', '/api/collections/plain/request-verification', { email: 'user1@example.test' }));
  await run('request-verification missing collection', () => api('POST', '/api/collections/missing/request-verification', { email: 'user1@example.test' }));
  await api('POST', '/api/collections/users/records', { id: 'probeuser000003', email: 'user3@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }, su);
  const v = await run('request-verification user3', () => api('POST', '/api/collections/users/request-verification', { email: 'user3@example.test' }), { expectMail: 1 });
  const vToken = /eyJ[\w-]+\.[\w-]+\.[\w-]+/.exec(smtp.messages[0]?.raw.replace(/=\r\n/g, '') ?? '')?.[0];
  void v;
  if (vToken) console.log(`  token claims: ${Object.keys(JSON.parse(Buffer.from(vToken.split('.')[1], 'base64url'))).join(',')} type=${JSON.parse(Buffer.from(vToken.split('.')[1], 'base64url')).type}`);
  await run('confirm-verification empty', () => api('POST', '/api/collections/users/confirm-verification', {}));
  await run('confirm-verification garbage', () => api('POST', '/api/collections/users/confirm-verification', { token: 'abc' }));
  await run('confirm-verification auth token', () => api('POST', '/api/collections/users/confirm-verification', { token: user1 }));
  await run('confirm-verification superusers', () => api('POST', '/api/collections/_superusers/confirm-verification', { token: vToken }));
  await run('confirm-verification', () => api('POST', '/api/collections/users/confirm-verification', { token: vToken }));
  console.log(`  user3 verified: ${(await api('GET', '/api/collections/users/records/probeuser000003', undefined, su)).json?.verified}`);
  await run('confirm-verification same token again', () => api('POST', '/api/collections/users/confirm-verification', { token: vToken }));

  // ---- password reset ----
  await run('request-password-reset unknown', () => api('POST', '/api/collections/users/request-password-reset', { email: 'nobody@example.test' }));
  await run('request-password-reset bad email', () => api('POST', '/api/collections/users/request-password-reset', { email: '' }));
  const pr = await run('request-password-reset user1', () => api('POST', '/api/collections/users/request-password-reset', { email: 'user1@example.test' }), { expectMail: 1 });
  void pr;
  const pToken = /eyJ[\w-]+\.[\w-]+\.[\w-]+/.exec(smtp.messages[0]?.raw.replace(/=\r\n/g, '') ?? '')?.[0];
  if (pToken) console.log(`  token claims: ${Object.keys(JSON.parse(Buffer.from(pToken.split('.')[1], 'base64url'))).join(',')}`);
  await run('request-password-reset again', () => api('POST', '/api/collections/users/request-password-reset', { email: 'user1@example.test' }));
  await run('confirm-password-reset empty', () => api('POST', '/api/collections/users/confirm-password-reset', {}));
  await run('confirm-password-reset mismatch', () => api('POST', '/api/collections/users/confirm-password-reset', { token: pToken, password: 'New-Password-1', passwordConfirm: 'other' }));
  await run('confirm-password-reset too short', () => api('POST', '/api/collections/users/confirm-password-reset', { token: pToken, password: 'short', passwordConfirm: 'short' }));
  await run('confirm-password-reset verification token', () => api('POST', '/api/collections/users/confirm-password-reset', { token: vToken, password: 'New-Password-1', passwordConfirm: 'New-Password-1' }));
  await run('confirm-password-reset', () => api('POST', '/api/collections/users/confirm-password-reset', { token: pToken, password: 'New-Password-1', passwordConfirm: 'New-Password-1' }));
  const u1 = (await api('GET', '/api/collections/users/records/probeuser000001', undefined, su)).json;
  console.log(`  user1 verified after reset: ${u1?.verified}; new password signs in: ${!!(await signIn('user1@example.test', 'New-Password-1'))}`);
  await run('confirm-password-reset token reused', () => api('POST', '/api/collections/users/confirm-password-reset', { token: pToken, password: 'New-Password-2', passwordConfirm: 'New-Password-2' }));
  await api('PATCH', '/api/collections/users', { passwordAuth: { enabled: false } }, su);
  await run('request-password-reset with password auth off', () => api('POST', '/api/collections/users/request-password-reset', { email: 'user1@example.test' }));
  await api('PATCH', '/api/collections/users', { passwordAuth: { enabled: true } }, su);

  // ---- email change ----
  const user1b = await signIn('user1@example.test', 'New-Password-1');
  await run('request-email-change guest', () => api('POST', '/api/collections/users/request-email-change', { newEmail: 'new1@example.test' }));
  await run('request-email-change same email', () => api('POST', '/api/collections/users/request-email-change', { newEmail: 'user1@example.test' }, user1b));
  await run('request-email-change taken email', () => api('POST', '/api/collections/users/request-email-change', { newEmail: 'user2@example.test' }, user1b));
  await run('request-email-change bad email', () => api('POST', '/api/collections/users/request-email-change', { newEmail: 'x' }, user1b));
  await run('request-email-change superuser', () => api('POST', '/api/collections/_superusers/request-email-change', { newEmail: 'new@example.test' }, su));
  await run('request-email-change other collection token', () => api('POST', '/api/collections/_superusers/request-email-change', { newEmail: 'new@example.test' }, user1b));
  await run('request-email-change', () => api('POST', '/api/collections/users/request-email-change', { newEmail: 'new1@example.test' }, user1b), { expectMail: 1 });
  const eToken = /eyJ[\w-]+\.[\w-]+\.[\w-]+/.exec(smtp.messages[0]?.raw.replace(/=\r\n/g, '') ?? '')?.[0];
  if (eToken) console.log(`  token claims: ${Object.keys(JSON.parse(Buffer.from(eToken.split('.')[1], 'base64url'))).join(',')}`);
  await run('confirm-email-change empty', () => api('POST', '/api/collections/users/confirm-email-change', {}));
  await run('confirm-email-change wrong password', () => api('POST', '/api/collections/users/confirm-email-change', { token: eToken, password: 'nope' }));
  await run('confirm-email-change reset token', () => api('POST', '/api/collections/users/confirm-email-change', { token: pToken, password: 'New-Password-1' }));
  await run('confirm-email-change', () => api('POST', '/api/collections/users/confirm-email-change', { token: eToken, password: 'New-Password-1' }));
  const u1c = (await api('GET', '/api/collections/users/records/probeuser000001', undefined, su)).json;
  console.log(`  user1 email: ${u1c?.email}, verified: ${u1c?.verified}; old token still works: ${(await api('GET', '/api/collections/users/records/probeuser000001', undefined, user1b)).status}`);

  // ---- OTP and new-device alert ----
  await api('PATCH', '/api/collections/users', { otp: { enabled: true, length: 6 } }, su);
  const otp = await run('request-otp', () => api('POST', '/api/collections/users/request-otp', { email: 'user2@example.test' }), { expectMail: 1, quiet: true });
  const otpId = otp.json?.otpId;
  const otpMail = smtp.messages[0];
  const code = otpMail ? /\b(\d{6})\b/.exec(otpMail.raw.replace(/=\r\n/g, ''))?.[1] : null;
  if (otpId) literals.push([otpId, 'i']);
  if (code) literals.push([code, '9']);
  if (otpMail) console.log(show(otpMail));
  const sentTo = (await api('GET', `/api/collections/_otps/records/${otpId}`, undefined, su)).json?.sentTo;
  console.log(`  _otps sentTo: ${sentTo}`);
  await run('auth-with-otp using the emailed code', () => api('POST', '/api/collections/users/auth-with-otp', { otpId, password: code }));
  await signIn('user2@example.test', 'Password-123', 'first-device');
  await run('sign-in from a second device (alert)', () => signIn('user2@example.test', 'Password-123', 'second-device').then((t) => ({ status: t ? 200 : 400, text: t ? 'signed in' : 'failed' })), { expectMail: 1 });
} finally {
  await srv.stop();
  await smtp.stop();
}
