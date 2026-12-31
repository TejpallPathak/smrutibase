// The values of a record in an email template (TASKS B94): {RECORD:<field>} for every type of field, with nothing in it and
// with odd values, and for names that aren't fields. A value that looks like a placeholder itself is left out here, because
// PocketBase's result depends on chance then (tests/unit/Mail/MailerFillTests.cs has it).
// One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/mail-values-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';
import { mailParts, startSmtp } from '../lib/smtp.mjs';

const kind = process.argv[2] ?? 'pb', srv = await startServer(kind), smtp = await startSmtp();
const call = async (method, path, body, token) => { const r = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: body && JSON.stringify(body) }), text = await r.text(); let data = text; try { data = JSON.parse(text); } catch { /* text */ } if (r.status >= 400) throw new Error(`${method} ${path}: ${r.status} ${text}`); return data; };
try {
  const su = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).token;
  await call('PATCH', '/api/settings', { smtp: { enabled: true, host: '127.0.0.1', port: smtp.port }, meta: { appName: 'App & <Co>', appURL: 'https://app.example.test/', senderAddress: 'app@example.test', senderName: 'app' } }, su);
  const others = await call('POST', '/api/collections', { name: 'others', type: 'base', fields: [{ name: 't', type: 'text' }] }, su); await call('POST', '/api/collections/others/records', { id: 'other0000000001' }, su);
  const select = { type: 'select', values: ['a', 'b'] }, relation = { type: 'relation', collectionId: others.id };
  const types = { text: {}, number: {}, bool: {}, url: {}, editor: {}, date: {}, json: {}, geoPoint: {}, file: { maxSelect: 1 }, select: { ...select, maxSelect: 1 }, selects: { ...select, maxSelect: 2 }, relation: { ...relation, maxSelect: 1 }, relations: { ...relation, maxSelect: 3 }, hidden: { type: 'text', hidden: true } };
  const names = [...Object.keys(types).map((t) => `f_${t}`), 'id', 'email', 'name', 'verified', 'emailVisibility', 'created', 'collectionId', 'collectionName', 'nope', 'password', 'tokenKey', 'f_text:excerpt(2)', 'f_json.a', 'expand', ''];
  const users = await call('GET', '/api/collections/users', undefined, su);
  await call('PATCH', '/api/collections/users', { fields: [...users.fields, ...Object.entries(types).map(([t, o]) => ({ name: `f_${t}`, type: t, ...o }))], verificationTemplate: { subject: 'S {RECORD:f_text} {RECORD:f_number} {APP_NAME}', body: `${names.map((n) => `<b>${n}=</b>{RECORD:${n}}<br>`).join('\n')}\n<b>others=</b>{APP_NAME} {APP_URL} {TOKEN} {NOPE} { RECORD:f_text } {RECORD:f_text }<br>` } }, su);
  const records = [{}, { f_text: 'a & <b> "q" \'s\'', f_number: 5, f_bool: true, f_url: 'https://example.test/?a=1&b=2', f_editor: '<p>x &amp; y</p>', f_date: '2024-01-02 03:04:05.678Z', f_select: 'a', f_selects: ['b', 'a'], f_json: { a: [1, 'x<y'], b: null }, f_geoPoint: { lon: 1.5, lat: -2 }, f_relation: 'other0000000001', f_relations: ['other0000000001'], f_hidden: 'secret' },
    { f_number: 1234567.891, f_json: 'text', name: 'Ünï' }, { f_number: 1e21, f_json: [1, 2] }, { f_number: -0.5, f_json: 5 }, { f_json: null, f_number: 0.1 }, { f_json: true, f_number: 1e20 }, { f_json: '', f_number: 1e-7 }];
  for (const [i, record] of records.entries()) {
    const email = `u${i}@example.test`, user = await call('POST', '/api/collections/users/records', { email, password: 'long-enough-1', passwordConfirm: 'long-enough-1', ...record }, su);
    await call('POST', '/api/collections/users/request-verification', { email });
    const { raw } = await smtp.waitFor((m) => m.to.some((t) => t.includes(email)));
    const clean = (t) => t.replaceAll(user.id, '<id>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>').replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, (d) => (d.startsWith('2024') ? d : '<now>'));
    console.log(`=== ${JSON.stringify(record)}\nsubject: ${clean(/^Subject: (.*(?:\r\n .*)*)/m.exec(raw)?.[1] ?? '')}`);
    for (const [, name, value] of clean(mailParts(raw)['text/html']).matchAll(/<b>([^\n]*)=<\/b>([^\n]*)<br>/g)) console.log(`${name}: ${value}`);
  }
} finally { await srv.stop(); await smtp.stop(); }
