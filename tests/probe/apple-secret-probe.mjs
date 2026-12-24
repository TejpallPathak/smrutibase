// POST /api/settings/apple/generate-client-secret: PocketBase's answers, one line per case.
// Usage: node tests/probe/apple-secret-probe.mjs pb|sb > out.txt   (diff the two outputs)
// The secret is an ES256 JWT with a random signature, so it is shown decoded: header, claims (iat as <now>, exp as
// iat + n) and whether the signature verifies with the key's public half.
import { createPublicKey, generateKeyPairSync, verify } from 'node:crypto';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const pem = (k, type = 'pkcs8') => k.privateKey.export({ type, format: 'pem' });
const p256 = generateKeyPairSync('ec', { namedCurve: 'P-256' });
const p384 = generateKeyPairSync('ec', { namedCurve: 'P-384' });
const rsa = generateKeyPairSync('rsa', { modulusLength: 2048 });
const ed = generateKeyPairSync('ed25519');
const NOW = Math.floor(Date.now() / 1000);

const decode = (secret, publicKey) => {
  const parts = secret.split('.');
  if (parts.length !== 3) return `not a JWT: ${secret}`;
  const header = Buffer.from(parts[0], 'base64url').toString();
  const claims = JSON.parse(Buffer.from(parts[1], 'base64url').toString(), (k, v) => (k === 'iat' && Math.abs(v - NOW) < 600 ? '<now>' : v));
  const raw = JSON.parse(Buffer.from(parts[1], 'base64url').toString());
  if (claims.exp !== undefined) claims.exp = `iat+${raw.exp - raw.iat}`;
  const sig = Buffer.from(parts[2], 'base64url');
  const ok = verify('sha256', Buffer.from(parts[0] + '.' + parts[1]), { key: publicKey, dsaEncoding: 'ieee-p1363' }, sig);
  return `header=${header} claims=${JSON.stringify(claims)} claimsRaw=${Buffer.from(parts[1], 'base64url').toString().replace(/\d{10}/g, 'N')} sig=${sig.length} bytes verifies=${ok}`;
};

try {
  const su = (await (await fetch(`${srv.url}/api/collections/_superusers/auth-with-password`, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }),
  })).json()).token;
  await fetch(`${srv.url}/api/collections/users/records`, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ email: 'u@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }),
  });
  const user = (await (await fetch(`${srv.url}/api/collections/users/auth-with-password`, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: 'u@example.test', password: 'Password-123' }),
  })).json()).token;

  const post = async (label, body, { token = su, type = 'application/json', publicKey = p256.publicKey, method = 'POST' } = {}) => {
    const headers = { ...(type ? { 'content-type': type } : {}), ...(token ? { authorization: token } : {}) };
    const res = await fetch(`${srv.url}/api/settings/apple/generate-client-secret`, {
      method, headers,
      body: method === 'GET' ? undefined : body instanceof FormData ? body : typeof body === 'string' || body instanceof URLSearchParams ? body.toString() : JSON.stringify(body),
    });
    const text = await res.text();
    let out = text;
    try {
      const j = JSON.parse(text);
      out = res.status === 200 && typeof j.secret === 'string' ? `keys=${Object.keys(j)} ${decode(j.secret, publicKey)}` : JSON.stringify(j);
    } catch { /* not JSON */ }
    console.log(`${label}: ${res.status} ${out}`);
  };
  const good = { clientId: 'com.example.app', teamId: 'ABCDE12345', keyId: 'KEY1234567', privateKey: pem(p256), duration: 3600 };

  await post('guest', good, { token: null });
  await post('user', good, { token: user });
  await post('GET', undefined, { method: 'GET' });
  await post('valid', good);
  await post('valid, max duration', { ...good, duration: 15777000 });
  await post('valid, key with spaces around', { ...good, privateKey: `\n  ${good.privateKey}  \n` });
  await post('valid, text before the key', { ...good, privateKey: 'my key:\n' + good.privateKey });
  await post('valid, unicode client id', { ...good, clientId: 'app.é"<x>' });
  await post('empty body', {});
  await post('empty JSON text', '', {});
  await post('null values', { clientId: null, teamId: null, keyId: null, privateKey: null, duration: null });
  await post('array body', [], {});
  await post('string body', '"x"');
  await post('bad JSON', '{');
  await post('clientId number', { ...good, clientId: 5 });
  await post('duration string', { ...good, duration: '100' });
  await post('duration float', { ...good, duration: 1.5 });
  await post('duration 1e3', '{"clientId":"a","teamId":"ABCDE12345","keyId":"KEY1234567","privateKey":' + JSON.stringify(good.privateKey) + ',"duration":1e3}');
  await post('duration 0', { ...good, duration: 0 });
  await post('duration -1', { ...good, duration: -1 });
  await post('duration too long', { ...good, duration: 15777001 });
  await post('duration huge', '{"duration":99999999999999999999}');
  await post('team and key 9 chars', { ...good, teamId: 'ABCDE1234', keyId: 'KEY123456' });
  await post('team and key 11 chars', { ...good, teamId: 'ABCDE123456', keyId: 'KEY12345678' });
  await post('team 10 runes, 11 bytes', { ...good, teamId: 'ÄBCDE12345' });
  await post('key not PEM', { ...good, privateKey: 'nope' });
  await post('key SEC1 (EC PRIVATE KEY)', { ...good, privateKey: pem(p256, 'sec1') });
  await post('key garbage inside PEM', { ...good, privateKey: '-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----' });
  await post('key not base64 inside PEM', { ...good, privateKey: '-----BEGIN PRIVATE KEY-----\n!!!!\n-----END PRIVATE KEY-----' });
  await post('key RSA', { ...good, privateKey: pem(rsa) });
  await post('key Ed25519', { ...good, privateKey: pem(ed) });
  await post('key P-384', { ...good, privateKey: pem(p384) }, { publicKey: p384.publicKey });
  await post('key P-521', { ...good, privateKey: pem(generateKeyPairSync('ec', { namedCurve: 'P-521' })) });
  await post('key P-224', { ...good, privateKey: pem(generateKeyPairSync('ec', { namedCurve: 'secp224r1' })) });
  await post('key P-384 SEC1', { ...good, privateKey: pem(p384, 'sec1') });
  await post('key secp256k1', { ...good, privateKey: pem(generateKeyPairSync('ec', { namedCurve: 'secp256k1' })) });
  await post('key with 4 dashes at the start', { ...good, privateKey: good.privateKey.replace('-----BEGIN', '----BEGIN') });
  await post('two keys', { ...good, privateKey: good.privateKey + good.privateKey });
  await post('form body', new URLSearchParams({ ...good, duration: '60' }), { type: 'application/x-www-form-urlencoded' });
  await post('form body, bad duration', new URLSearchParams({ ...good, duration: 'x' }), { type: 'application/x-www-form-urlencoded' });
  await post('no content type', JSON.stringify(good), { type: null });
  const json = (o) => JSON.stringify(o).slice(1, -1);
  await post('key case ClientId', { ...good, clientId: undefined, ClientId: 'x' });
  await post('null body', 'null');
  await post('clientId and ClientId', `{${json(good)},"ClientId":"second"}`);
  await post('JSON content type in capitals', JSON.stringify(good), { type: 'Application/JSON' });
  await post('JSON with charset', JSON.stringify(good), { type: 'application/json; charset=utf-8' });
  await post('duplicate duration',`{${json({ ...good, duration: undefined })},"duration":5,"duration":3600}`);
  await post('duration true', { ...good, duration: true });
  await post('duration 1.0', `{${json({ ...good, duration: undefined })},"duration":1.0}`);
  await post('duration max int64', `{${json({ ...good, duration: undefined })},"duration":9223372036854775807}`);
  await post('duration over int64', `{${json({ ...good, duration: undefined })},"duration":9223372036854775808}`);
  await post('unknown field', { ...good, extra: 1 });
  await post('trailing data after the object', JSON.stringify(good) + ' x');
  await post('second object after the first', JSON.stringify(good) + '{}');
  await post('trailing spaces', JSON.stringify(good) + '  \n');
  await post('whitespace-only body', '   ');
  await post('form body with JSON content type', new URLSearchParams({ ...good, duration: '60' }));
  await post('key with CRLF', { ...good, privateKey: good.privateKey.replaceAll('\n', '\r\n') });
  await post('key with PEM headers', { ...good, privateKey: good.privateKey.replace('-----\n', '-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: x\n\n') });
  await post('key whitespace only', { ...good, privateKey: '   ' });
  await post('kid with unicode and <', { ...good, keyId: 'K<ÿ>234567' });
  await post('kid with < > &', { ...good, keyId: 'K<>&234567', teamId: 'T"\\ 2345' });
  await post('client id with control chars', { ...good, clientId: 'a\b\f\n\u0001 ' });
  const form = new FormData();
  for (const [k, v] of Object.entries({ ...good, duration: '120' })) form.append(k, v);
  await post('multipart form', form, { type: null });
  const formEmpty = new FormData();
  for (const [k, v] of Object.entries({ ...good, duration: '' })) formEmpty.append(k, v);
  await post('multipart form, empty duration', formEmpty, { type: null });
  void createPublicKey;
} finally {
  await srv.stop();
}
