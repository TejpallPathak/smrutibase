// Emails: messages that hooks send, with random addresses, headers, texts, HTML and attachments; the auth emails from random
// templates; and their links and codes, used right, twice, late and in the wrong place. Each server has its own SMTP server.
import { mailParts, mailToken, startSmtp } from '../../lib/smtp.mjs';
import { makeApp, texts } from '../lib.mjs';
import { lines, scripts } from '../scripts.mjs';

const { options, cleanup: removeHooks } = scripts('mail');
export { options };
let smtp = {};
export const cleanup = async () => { removeHooks(); await Promise.all(Object.values(smtp).map((s) => s.stop())); };
export const share = 0.4;
export async function prepare(p, r) {
  await makeApp(p, r);
  for (const kind of ['pb', 'sb']) smtp[kind] = await startSmtp();
  await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: (s) => ({ smtp: { enabled: true, host: '127.0.0.1', port: smtp[s.kind].port, tls: false }, meta: { appName: 'App "Ü" <x>', appURL: 'https://app.example.test', senderName: 'Sender é', senderAddress: 'from@example.test' } }) }, { check: false });
  await p.send({ method: 'PATCH', path: '/api/collections/users', as: 'su', body: { otp: { enabled: true, duration: 180, length: 8 }, authAlert: { enabled: true } } });
}
const J = JSON.stringify;
const html = (r) => { let out = ''; for (let i = r.int(5) + 1; i > 0; i--) out += r.of([4, () => `<p>${r.pick(texts)}</p>`], [2, () => `<a href="${r.pick(['https://x.test/a?b=1&c=2', '', '#', "javascript:x('y')", 'mailto:a@b.test'])}">${r.pick(['link', '', '<b>bold</b>', 'https://x.test/a?b=1&amp;c=2'])}</a>`], [2, () => r.pick(['<br>', '<br/><br />', '<hr>', '<ul><li>a</li><li>b<ol><li>c</li></ol></li></ul>', '<table><tr><td>a</td><td>b</td></tr></table>', '<pre>a\n  b</pre>', '<script>x</script>', '<style>p{}</style>', '<!-- c -->', '<h1>T</h1>', '<img src=x alt="y">', '<div>a<div>b</div>c</div>', '<b>un<i>closed', '</p>', '&nbsp;&amp;&lt;&euro;&#x41;&nope;', '<td>', '<title>t</title>', '<svg><p>x</p></svg>', '<head><meta charset=x></head>', '  \n\t ', '<textarea><b></textarea>', '<x-y>z</x-y>', '<p', '<'])], [1, () => r.pick(texts)], [0.5, () => 'long '.repeat(40)], [0.3, () => 'x'.repeat(200)]); return out; };
const address = (r) => r.of([6, () => `{ address: ${J(r.pick(['a@example.test', 'b.c+d@example.test', 'ü@example.test', 'A@EXAMPLE.TEST']))}${r.chance(0.6) ? `, name: ${J(r.pick(['Ann', 'Ann "Q" Ü', 'a,b', '', 'x <y>', '=?x?=', 'line\nbreak', 'very ' + 'long '.repeat(20)]))}` : ''} }`], [0.5, '{ address: "x" }'], [0.3, '{ address: "" }'], [0.2, '{}']);
const list = (r, n) => `[${Array.from({ length: r.int(n + 1) }, () => address(r)).join(', ')}]`;
const message = (r) => { const o = [`from: ${address(r)}`, `to: ${r.chance(0.95) ? `[${address(r)}${r.chance(0.3) ? `, ${address(r)}` : ''}]` : '[]'}`, `subject: ${J(r.pick([...texts, 'x'.repeat(120), 'é'.repeat(60), 'a\r\nX-B: 1', '=?utf-8?q?x?='] ))}`]; if (r.chance(0.8)) o.push(`html: ${J(html(r))}`); if (r.chance(0.3)) o.push(`text: ${J(r.pick([...texts, 'a\n.\nb', '..x', 'x'.repeat(300), 'tab\there ', '=20']))}`); if (r.chance(0.2)) o.push(`cc: ${list(r, 2)}`); if (r.chance(0.2)) o.push(`bcc: ${list(r, 2)}`); if (r.chance(0.3)) o.push(`headers: { ${r.pick(['"X-Own": "1"', '"X-É": "é"', '"X-Own": "é ü"', '"Reply-To": "r@example.test"', '"Message-ID": "<m@x>"', '"x-own": "a\\r\\nb"', '"Subject": "other"', '"": "x"', '"X-Long": "' + 'w '.repeat(60) + '"'])} }`);
  if (r.chance(0.2)) o.push(`${r.pick(['attachments', 'inlineAttachments'])}: { ${r.pick(['"a.txt"', '"ü ß.txt"', '"a\\"b.png"', '""', '"x.html"'])}: $filesystem.fileFromBytes(${r.pick(['"abc"', '[1, 2, 255]', '"' + 'y'.repeat(200) + '"', '"<html>"', '""'])}, "f.txt").reader.open() }`);
  return `const m = new MailerMessage({ ${o.join(', ')} }); $app.newMailClient().send(m); return "sent"`; };

// the headers that a message adds come in any order (a Go map's), and those of one name with them
const inOrder = (raw) => { const text = raw.replace(/\r\n/g, '\n'), at = text.indexOf('\n\n'), head = text.slice(0, at).replace(/\n(?=[ \t])/g, '\\n').split('\n').sort().join('\n'); return head + text.slice(at).replace(/=\n(?=[^\n])/g, ''); };
const plain = (p, kind, raw) => p.mask(p[kind], inOrder(raw).replace(/^(Date|Message-ID): (?!<m@x>).*$/gim, '$1: <x>')).replace(/\b[0-9a-f]{60}\b/g, '<boundary>').replace(/\b\d{8}\b/g, '<code>').replace(/eyJ[\w.=-]+/g, '<token>');
/** What both SMTP servers got since the last look; the messages as they came. */
// a code remembers the address it went to, just after its email has left: signing in with it then confirms that address
async function noted(p, s, id) { for (let i = 0; id && i < 2000; i++) { const r = await p.ask(s, { path: `/api/collections/_otps/records/${id}`, as: 'su' }); if (r.status !== 200 || JSON.parse(r.text).sentTo) return; await new Promise((next) => setTimeout(next, 10)); } }
async function sent(p, note, wanted) {
  if (wanted) for (const kind of ['pb', 'sb']) { const end = Date.now() + 30_000; while (smtp[kind].messages.length < wanted && Date.now() < end) await new Promise((next) => setTimeout(next, 10)); }
  // some emails are sent after the answer: until both servers have sent as many
  for (let i = 0; i < 1500 && smtp.pb.messages.length !== smtp.sb.messages.length; i++) await new Promise((next) => setTimeout(next, 20));
  await Promise.all(Object.values(smtp).map((s) => s.idle()));
  const got = {}; for (const kind of ['pb', 'sb']) { got[kind] = smtp[kind].messages.splice(0); smtp[kind].log.length = 0; }
  p.count += got.pb.length;
  const [a, b] = ['pb', 'sb'].map((k) => `200 ${got[k].map((m) => `${m.from} -> ${m.to.join()} ${m.mailArgs}\n${plain(p, k, m.raw)}`).join('\n=====\n')}`);
  if (a !== b) { let i = 0; while (i < a.length && a[i] === b[i]) i++; p.differs(note, a, b, {}, `mail ${a.slice(Math.max(0, i - 14), i + 14)} | ${b.slice(Math.max(0, i - 14), i + 14)}`.replace(/\d+/g, '#')); }
  return got;
}
const template = (r) => ({ subject: r.pick(['Hi {APP_NAME}', '{RECORD:name} é', '{TOKEN}', '{RECORD:nope}', 'x "{APP_URL}"', '{OTP}']), body: r.pick(['<p>{APP_NAME} {APP_URL}</p><a href="{APP_URL}/_/#/auth/confirm/{TOKEN}">x</a>', '<p>{RECORD:name} {RECORD:email} {RECORD:id} {RECORD:nope} {RECORD:tokenKey}</p>{TOKEN}', '<p>{OTP} {OTP_ID} {ALERT_INFO}</p>{TOKEN}', '{TOKEN}{TOKEN} {ACTION_URL} <b>é</b>', html(r) + '{TOKEN}{OTP}']) });
const base = '/api/collections/users';
export async function step(p, r) {
  if (r.chance(0.55)) { const code = message(r); await lines(p, [['send', code]], { normal: (t) => t.replace(/0x[0-9a-f]+/g, '<pointer>') }); await sent(p, `sent by a hook: ${code}`); return; }
  if (r.chance(0.3)) await p.send({ method: 'PATCH', path: base, as: 'su', body: { [r.pick(['verificationTemplate', 'resetPasswordTemplate', 'confirmEmailChangeTemplate'])]: template(r), ...(r.chance(0.3) && { otp: { enabled: true, duration: 180, length: 8, emailTemplate: template(r) } }), ...(r.chance(0.3) && { authAlert: { enabled: true, emailTemplate: template(r) } }) } });
  // a user of its own: a second email within two minutes isn't sent
  const id = r.id(), user = { id, name: r.pick(['Ann', '<b>é</b>', '']), email: `${id}@example.test`, password: 'long-enough-1', passwordConfirm: 'long-enough-1' }; p.fixed.add(id);
  await p.send({ method: 'POST', path: `${base}/records`, as: 'su', body: user });
  const act = r.pick(['verification', 'password-reset', 'email-change', 'otp', 'alert']), sign = async () => { const x = await p.send({ method: 'POST', path: `${base}/auth-with-password`, body: { identity: user.email, password: user.password } }); for (const s of [p.pb, p.sb]) s.tokens.new = JSON.parse(x[s.kind].text).token; };
  if (act === 'alert') { await sign(); for (const agent of ['x', 'y', 'y']) await p.send({ method: 'POST', path: `${base}/auth-with-password`, headers: { 'user-agent': agent }, body: { identity: user.email, password: user.password } }); await new Promise((next) => setTimeout(next, 60)); await sent(p, `alerts of ${J(user)}`); }
  else {
    if (act === 'email-change') await sign();
    const newEmail = `new-${id}@example.test`, ask = act === 'email-change' ? { newEmail } : { email: user.email }, x = await p.send({ method: 'POST', path: `${base}/request-${act}`, as: act === 'email-change' ? 'new' : undefined, body: ask });
    const got = await sent(p, `${act} of ${J(user)}`, 1);
    if (r.chance(0.1)) { await smtp.sb.sent(); await p.send({ method: 'POST', path: `${base}/request-${act}`, as: act === 'email-change' ? 'new' : undefined, body: ask }); await smtp.sb.sent(); await sent(p, `${act} asked again`); }
    const token = (k) => got[k][0] && mailToken(got[k][0].raw), code = (k) => got[k][0] && /\b\d{8}\b/.exec(Object.values(mailParts(got[k][0].raw)).join(' '))?.[0];
    for (let i = r.int(4); i >= 0; i--) {
      const kind = r.pick([act, act, act, 'verification', 'password-reset', 'email-change']), password = r.pick(['long-enough-1', 'long-enough-1', 'wrong', '']), next = r.pick([['newpass-123', 'newpass-123'], ['newpass-123', 'other'], ['x', 'x']]), bad = r.chance(0.15);
      if (kind === 'otp') await Promise.all([p.pb, p.sb].map((s) => noted(p, s, JSON.parse(x[s.kind].text).otpId)));
      if (kind === 'otp') await p.send({ method: 'POST', path: `${base}/auth-with-otp`, body: (s) => ({ otpId: JSON.parse(x[s.kind].text).otpId ?? 'none', password: bad ? '00000000' : code(s.kind) ?? 'none' }) }, { note: `a code ${bad ? 'that is wrong' : ''}`, normal: (t) => t.replace(/"otpId":"[^"]*"/g, '#') });
      else if (code('pb') === undefined || act !== 'otp') await p.send({ method: 'POST', path: `${base}/confirm-${kind}`, body: (s) => ({ token: bad ? 'x' : token(s.kind) ?? 'none', ...(kind === 'password-reset' && { password: next[0], passwordConfirm: next[1] }), ...(kind === 'email-change' && { password }) }) }, { note: `confirm ${kind} after ${act} ${bad} ${next} ${password}` });
    }
    await p.send({ path: `${base}/records/${id}`, as: 'su' }, { note: `the user after ${act}` });
    await new Promise((next) => setTimeout(next, 40)); await sent(p, `after ${act} of ${J(user)}`);
  }
  await p.send({ method: 'DELETE', path: `${base}/records/${id}`, as: 'su' }, { check: false });
}
