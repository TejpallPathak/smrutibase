// What a sign-in leaves behind (TASKS B93): tokens, also ones whose content nobody expects, on the routes that read them,
// and the devices of a user, of which the five last ones are kept. The tokens' signatures are made up, so every one is
// refused; what is compared is how, and that nothing is written to the console.
// One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/tokens-devices-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';

const kind = process.argv[2] ?? 'pb', srv = await startServer(kind), smtp = await startSmtp();
const call = async (method, path, body, headers = {}) => { const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...headers }, body: body && JSON.stringify(body) }), text = await res.text(); let data = text; try { data = JSON.parse(text); } catch { /* text */ } return { status: res.status, data, text: text.trim() }; };
try {
  console.log('=== odd tokens');
  const b64 = (x) => Buffer.from(x).toString('base64url'), user = '"id":"x","collectionId":"_pb_users_auth_","type":"auth"';
  for (const content of ['[1]', '5', '"x"', 'null', 'true', '', '{', '{}', '{"id":5}', '{"id":"x","collectionId":["a"],"type":"auth"}', `{${user},"exp":1e300}`, `{${user},"exp":"5"}`, `{${user},"exp":5}`, `{${user},"refreshable":"x"}`, '{"id":null,"collectionId":null,"type":null}', '{"email":5,"newEmail":true,"collectionId":true}', '{"email":["a"],"newEmail":"x@example.test"}', '[[[[', '{"a":1}{"b":2}'])
    for (const head of ['{"alg":"HS256","typ":"JWT"}', '[1]']) {
      const token = `${b64(head)}.${b64(content)}.AAAA`, got = [];
      got.push(await call('GET', '/api/collections/users/records', undefined, { authorization: token }), await call('GET', `/api/files/users/x/y.txt?token=${token}`), await call('POST', '/api/collections/users/auth-refresh', undefined, { authorization: token }));
      for (const route of ['confirm-verification', 'confirm-password-reset', 'confirm-email-change']) got.push(await call('POST', `/api/collections/users/${route}`, { token, password: 'long-enough-1', passwordConfirm: 'long-enough-1' }));
      console.log(`${content} ${head} -> ${got.map((r) => `${r.status} ${r.data.message}${r.data.data?.token ? ` (${r.data.data.token.message})` : ''}`).join(' | ')}`);
    }
  console.log(`errors in the console: ${srv.log().split('\n').filter((l) => /error|exception/i.test(l)).length}`);

  console.log('=== the devices of a user');
  const su = { authorization: (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).data.token };
  await call('PATCH', '/api/settings', { smtp: { enabled: true, host: '127.0.0.1', port: smtp.port }, meta: { senderAddress: 'app@example.test', senderName: 'app' } }, su);
  const id = (await call('POST', '/api/collections/users/records', { email: 'ann@example.test', password: 'long-enough-1', passwordConfirm: 'long-enough-1', verified: true }, su)).data.id, names = new Map();
  // of a long name only the first 200 letters count
  const long = 'x'.repeat(200), agent = { L: long, M: `${long}a`, N: `${long}b` };
  for (const device of [0, 1, 2, 3, 4, 5, 6, 5, 0, 0, 'L', 'M', 'N']) {
    const r = await call('POST', '/api/collections/users/auth-with-password', { identity: 'ann@example.test', password: 'long-enough-1' }, { 'user-agent': agent[device] ?? `device ${device}` });
    const kept = (await call('GET', `/api/collections/_authOrigins/records?perPage=50&filter=${encodeURIComponent(`recordRef = "${id}"`)}`, undefined, su)).data.items.map((x) => x.fingerprint);
    for (const k of kept) if (!names.has(k)) names.set(k, device);
    console.log(`device ${device} -> ${r.status}, kept: ${kept.map((k) => names.get(k)).sort().join(' ')}, emails so far: ${smtp.messages.length}`);
  }
} finally { await srv.stop(); await smtp.stop(); }
