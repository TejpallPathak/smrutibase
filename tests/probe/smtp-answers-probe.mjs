// Mail servers that answer oddly: each case gives one step of the exchange another answer (a wrong code, several lines, a
// line that is cut or isn't an answer at all) or ends the connection there. Printed: what the test email route says,
// which holds the error in the words of Go's net/smtp and net/textproto, and every line the server got.
// The second part sends messages from a hook: line breaks in addresses, lines that begin with a dot, bare line feeds.
// Usage: node tests/probe/smtp-answers-probe.mjs pb|sb
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { TLSSocket, createSecureContext } from 'node:tls';
import { anyDnsServer } from '../lib/dns.mjs';
import { startServer } from '../lib/servers.mjs';
import { makeCertificate } from '../lib/x509.mjs';

const FIN = Symbol('ends the connection'), RST = Symbol('breaks the connection'), TLS = Symbol('starts TLS');
const NORMAL = {
  GREETING: '220 mail.test ready\r\n', EHLO: '250-mail.test\r\n250-8BITMIME\r\n250 AUTH PLAIN LOGIN\r\n', HELO: '250 mail.test\r\n', STARTTLS: '220 go ahead\r\n',
  AUTH: '235 welcome\r\n', MAIL: '250 ok\r\n', RCPT: '250 ok\r\n', DATA: '354 send it\r\n', MESSAGE: '250 queued\r\n', QUIT: '221 bye\r\n',
};
const certificate = makeCertificate('127.0.0.1');
let script = {}, got = [], open = 0, idle = () => {};

const server = createServer((raw) => {
  open++;
  raw.on('close', () => { if (--open === 0) idle(); }).on('error', () => {});
  let socket = raw, data = '', message = false, challenge = 0, rcpt = 0, over = false;
  const answer = (step) => {
    const said = script[step] ?? NORMAL[step] ?? '500 what?\r\n';
    for (const part of Array.isArray(said) ? said : [said]) {
      if (part === FIN || part === RST) over = true;
      if (part === FIN) socket.end();
      else if (part === RST) raw.resetAndDestroy();
      else if (part === TLS) {
        socket.removeAllListeners('data');
        socket = new TLSSocket(raw, { isServer: true, secureContext: createSecureContext(certificate) });
        socket.on('error', () => {}).on('data', read);
      } else socket.write(Buffer.from(part, 'utf8'));
    }
    return typeof said === 'string' ? said : '';
  };
  const read = (chunk) => {
    if (over) return; // what still arrives after the end depends on who is faster
    data += chunk.toString('latin1');
    for (let at; (at = data.indexOf('\n')) >= 0;) {
      const line = data.slice(0, at).replace(/\r$/, '<CR>') + '<LF>';
      data = data.slice(at + 1);
      if (message) {
        if (line !== '.<CR><LF>') { if (script.show) got.push(line.replace(/[0-9a-f]{60}/g, 'BOUNDARY').replace(/^Date: .*?(?=<)/, 'Date: DATE')); continue; }
        message = false;
        got.push('(the message)');
        answer('MESSAGE');
        continue;
      }
      if (/^\x16\x03/.test(line)) { got.push('(TLS)'); socket.removeAllListeners('data'); return; } // the first message of a handshake is random
      got.push(line.replace(/<CR><LF>$/, ''));
      if (challenge) { challenge = answer(`AUTH${challenge + 1}`).startsWith('334') ? challenge + 1 : 0; continue; }
      const verb = line.split(/[ <]/)[0].toUpperCase();
      if (verb === 'AUTH') challenge = answer('AUTH').startsWith('334') ? 1 : 0;
      else if (verb === 'DATA') message = answer('DATA').startsWith('354');
      else if (verb === 'RCPT') answer(++rcpt === 2 && script.RCPT2 ? 'RCPT2' : 'RCPT');
      else answer(verb);
    }
  };
  socket.on('data', read);
  answer('GREETING');
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port;

const hooks = mkdtempSync(join(tmpdir(), 'probe-hooks-'));
writeFileSync(join(hooks, 'mail.pb.js'), `routerAdd('POST', '/send', (e) => {
  const m = e.requestInfo().body
  try {
    $app.newMailClient().send(new MailerMessage({ from: { address: m.from || 'from@example.test' }, to: (m.to || ['to@example.test']).map((address) => ({ address })), subject: m.subject || 'S', html: m.html || '<p>x</p>', text: m.text || 'x', headers: { 'Message-ID': '<1@example.test>' } }))
    return e.string(200, 'sent')
  } catch (err) { return e.string(200, String(err)) }
})`);
const srv = await startServer(process.argv[2] ?? 'pb', { extraArgs: [`--hooksDir=${hooks}`] });

const api = async (method, path, body, token) => {
  const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body) });
  const text = await res.text();
  try { return { status: res.status, json: JSON.parse(text) }; } catch { return { status: res.status, text }; }
};
const quiet = (text) => anyDnsServer(text).replaceAll(`:${port}`, ':PORT').replace(/127\.0\.0\.1:\d+->/g, '127.0.0.1:N->');
async function play(name, steps, send) {
  script = steps;
  got = [];
  const r = await send();
  // both sides are done when no connection is open
  if (open) await Promise.race([new Promise((r2) => { idle = r2; }), new Promise((r2) => setTimeout(r2, 3000))]);
  if (steps.hide) got = []; // a handshake's first message: random, and it may arrive after the answer
  const said = r.text ?? (r.status === 204 ? 'sent' : (r.json.message ?? JSON.stringify(r.json)));
  console.log(`${name}: ${r.status} ${JSON.stringify(quiet(said))}\n${got.map((l) => `    ${JSON.stringify(l)}`).join('\n')}`);
}

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const change = async (patch) => { const r = await api('PATCH', '/api/settings', patch, su); if (r.status !== 200) throw new Error(`the settings were refused: ${JSON.stringify(r.json)}`); };
  const settings = (smtp) => change({ smtp });
  const test = () => api('POST', '/api/settings/test/email', { email: 'to@example.test', template: 'otp' }, su);
  await change({ meta: { senderName: 'Probe', senderAddress: 'from@example.test' }, smtp: { enabled: true, host: '127.0.0.1', port, username: 'user', password: 'pass', tls: false } });
  const kinds = {
    'refused': '554 5.0.0 no\r\n', 'try later': '421 4.3.2 later\r\n', 'refused in three lines': '554-one\r\n554-two\r\n554 three\r\n', 'a wrong good code': '299 fine\r\n',
    'another code in the second line': '554-one\r\n250 two\r\n554 three\r\n', 'no text': '554 \r\n', 'only the code': '554\r\n', 'two characters': '55\r\n', 'an empty line': '\r\n', 'words': 'hello there\r\n',
    'a tab after the code': '554\tno\r\n', 'a small code': '099 x\r\n', 'a negative code': '-20 x\r\n', 'a code with a plus': '+20 x\r\n', 'a code with a space': '5 4 x\r\n', 'letters and quotes': '554 "café" \\ \u0001\u007f 日本\r\n',
    'only a line feed': '554 no\n', 'a long line': `554 ${'x'.repeat(9000)}y\r\n`, 'cut in the middle': ['554 half', FIN], 'cut between two lines': ['554-one\r\n', FIN], 'the end': FIN, 'broken': RST,
  };
  for (const step of ['GREETING', 'EHLO', 'HELO', 'AUTH', 'MAIL', 'RCPT', 'DATA', 'MESSAGE', 'QUIT']) {
    for (const [kind, said] of Object.entries(kinds)) {
      if (step === 'GREETING' && said === RST) continue; // it may come before the connection is made
      if (step === 'HELO' && !['refused', 'words', 'the end', 'only the code'].includes(kind)) continue;
      await play(`${step}, ${kind}`, { [step]: said, ...(step === 'HELO' && { EHLO: '502 no\r\n' }) }, test);
    }
  }
  const b64 = (text) => Buffer.from(text).toString('base64');
  await play('a greeting in three lines', { GREETING: '220-one\r\n220-two\r\n220 three\r\n' }, test);
  await play('extensions in small letters and with odd spaces', { EHLO: '250-mail.test\r\n250-8bitmime \r\n250-smtputf8  x\r\n250 \r\n' }, test);
  await play('only the name', { EHLO: '250 mail.test\r\n' }, test);
  await play('EHLO refused, HELO accepted', { EHLO: '502 no\r\n' }, test);
  for (const code of [251, 252, 259]) await play(`a recipient with ${code}`, { RCPT: `${code} ok\r\n` }, test);

  await play('PLAIN: a challenge', { AUTH: `334 ${b64('more?')}\r\n` }, test);
  await play('PLAIN: an empty challenge, and the end', { AUTH: '334 \r\n', AUTH2: FIN }, test);
  await play('PLAIN: a challenge that is not base64', { AUTH: '334 a!b\r\n' }, test);
  await play('PLAIN: welcome in two lines', { AUTH: '235-one\r\n235 two\r\n' }, test);
  await settings({ authMethod: 'LOGIN' });
  const login = { AUTH: `334 ${b64('Username:')}\r\n`, AUTH2: `334 ${b64('Password:')}\r\n`, AUTH3: '235 welcome\r\n' };
  await play('LOGIN', login, test);
  await play('LOGIN: capitals', { ...login, AUTH: `334 ${b64('USERNAME:')}\r\n`, AUTH2: `334 ${b64('password:')}\r\n` }, test);
  await play('LOGIN: the password first', { ...login, AUTH: login.AUTH2, AUTH2: login.AUTH }, test);
  await play('LOGIN: another question', { ...login, AUTH: `334 ${b64('User Name\0')}\r\n` }, test);
  await play('LOGIN: no question', { ...login, AUTH: '334 \r\n' }, test);
  await play('LOGIN: a question without base64', { ...login, AUTH: '334 Username:\r\n' }, test);
  for (const text of ['VXNl', 'VXNlcg', 'VXNlcg=', 'VXNlcg==x', '=', 'VXN lcm5hbWU6', 'VXNlcm5hbWU6====', 'é'])
    await play(`LOGIN: the question ${JSON.stringify(text)}`, { ...login, AUTH: `334 ${text}\r\n` }, test);
  await play('LOGIN: wrong user', { ...login, AUTH2: '535 5.7.8 no\r\n' }, test);
  await play('LOGIN: wrong password', { ...login, AUTH3: '535 5.7.8 no\r\n' }, test);
  await play('LOGIN: welcome after the user', { ...login, AUTH2: '235 welcome\r\n' }, test);
  await play('LOGIN: asked four times', { ...login, AUTH3: login.AUTH, AUTH4: login.AUTH2, AUTH5: '235 welcome\r\n' }, test);
  await play('LOGIN: the end after the user', { ...login, AUTH2: FIN }, test);
  await play('LOGIN: broken after the password', { ...login, AUTH3: RST }, test);

  // TLS: this authority is unknown to both
  await settings({ authMethod: 'PLAIN' });
  const offered = { EHLO: '250-mail.test\r\n250 STARTTLS\r\n' };
  await play('STARTTLS: an unknown authority', { ...offered, STARTTLS: ['220 go ahead\r\n', TLS] }, test);
  await play('STARTTLS: refused', { ...offered, STARTTLS: '454 not now\r\n' }, test);
  await play('STARTTLS: accepted, then the end', { ...offered, STARTTLS: ['220 go ahead\r\n', FIN] }, test);
  await settings({ tls: true });
  for (const [kind, said] of [['a plain greeting', '220 mail.test ready\r\n'], ['a web server', 'HTTP/1.1 400 Bad Request\r\n\r\n'], ['the end', FIN], ['an old protocol', '\x80\x2e\x01\x00\x02\x00\x15'], ['two characters', ['22', FIN]]])
    await play(`TLS from the start: ${kind}`, { GREETING: said, hide: true }, test);
  await settings({ tls: false });

  // no mail server
  for (const [name, smtp] of [['an unknown host', { host: 'no-such-host.invalid' }], ['port 1', { host: '127.0.0.1', port: 1 }]]) {
    await settings(smtp);
    await play(name, {}, test);
  }
  await settings({ host: 'localhost', port });
  await play('localhost', {}, test);
  await settings({ host: '127.0.0.1', username: '', password: '' });
  await play('without a user', {}, test);

  // the message itself
  const send = (message) => () => api('POST', '/send', message);
  await play('a line break in a recipient', {}, send({ to: ['a@example.test\r\nRCPT TO:<b@example.test>'] }));
  await play('a carriage return in a recipient', {}, send({ to: ['a@example.test\rx'] }));
  await play('a carriage return in the sender', {}, send({ from: 'a@example.test\rx' }));
  await play('three recipients, the second refused', { RCPT2: '550 nobody\r\n' }, send({ to: ['a@example.test', 'b@example.test', 'c@example.test'] }));
  await play('letters outside ASCII in an address', {}, send({ to: ['jörg@example.test'] }));
  await play('lines that begin with a dot', { show: true }, send({ text: '.\n..\n.x\r\n\r\n.', html: '<p>.</p>\n.\n' }));
  await play('bare line feeds and carriage returns', { show: true }, send({ text: 'a\nb\rc\r\nd\n\n', html: 'a\nb\rc\r\n' }));
} finally {
  await srv.stop();
  server.close();
  rmSync(hooks, { recursive: true, force: true });
}
