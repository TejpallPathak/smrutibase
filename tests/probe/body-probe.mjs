// Probe: request bodies as PocketBase's BindBody reads them (Go's json v2): bodies that can't be read on every route
// that reads one, JSON edge cases (duplicate names, BOM, invalid UTF-8, a second value, huge numbers), the
// Content-Type checks, form values typed for rules and joined by the query string, @jsonPayload over form values,
// struct names matched case-insensitively (exactly in @jsonPayload and in a collection's own decode), and the
// realtime form checks. Then the body limit met while a chunked body is read (the batch route's own, and 32 MB on each
// kind of route) and form bodies Go's url.ParseQuery refuses. Prints one line per case; JSON answers are parsed and printed again with ids, dates and tokens
// masked, so only their content is compared.
// Usage: node tests/probe/body-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);

function mask(v) {
  if (Array.isArray(v)) return v.map(mask);
  if (v && typeof v === 'object') {
    const out = {};
    for (const [k, x] of Object.entries(v)) {
      if ((k === 'id' || k === 'collectionId') && typeof x === 'string') out[k] = '<id>';
      else if ((k === 'created' || k === 'updated') && typeof x === 'string') out[k] = '<date>';
      else if (k === 'token' && typeof x === 'string') out[k] = '<token>';
      else out[k] = mask(x);
    }
    return out;
  }
  return v;
}

const form = (entries) => {
  const f = new FormData();
  for (const [k, v] of entries) f.append(k, v);
  return f;
};

try {
  const su = new PocketBase(srv.url);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.settings.update({ batch: { enabled: true, maxRequests: 50, timeout: 30, maxBodySize: 0 } });
  const open = { listRule: '', viewRule: '', updateRule: '', deleteRule: '' };
  await su.collections.create({ name: 'items', type: 'base', ...open, createRule: '',
    fields: [{ name: 'title', type: 'text' }, { name: 'n', type: 'number' }, { name: 'data', type: 'json' }, { name: 'tags', type: 'json' }] });
  await su.collections.create({ name: 'flagged', type: 'base', ...open, createRule: '@request.body.flag = 1', fields: [{ name: 'title', type: 'text' }] });
  await su.collections.create({ name: 'locked', type: 'base', fields: [{ name: 'title', type: 'text' }] });
  await su.collection('users').create({ email: 'u@example.test', password: 'secret123', passwordConfirm: 'secret123' });
  const item = await su.collection('items').create({ title: 'x' });
  const st = su.authStore.token;

  const show = async (label, path, { method = 'POST', type = 'application/json', body, token } = {}) => {
    const headers = {};
    if (type) headers['content-type'] = type;
    if (token) headers.authorization = token;
    // a function makes a stream: a chunked body, whose length the server doesn't know up front
    const init = typeof body === 'function' ? { body: body(), duplex: 'half' } : { body: typeof body === 'string' ? Buffer.from(body) : body };
    const res = await fetch(srv.url + path, { method, headers, ...init });
    const text = await res.text();
    let out;
    try { out = JSON.stringify(mask(JSON.parse(text))); } catch { out = text.replace(/\s+/g, ' '); }
    out = out.replace(/b\w+_\w{10}\.zip/g, 'b_<random>.zip');
    console.log(`${label}: ${res.status} ${out.slice(0, 400)}`);
  };

  // 1. Bodies that can't be read, on every route that reads one.
  const routes = [
    ['records create', 'POST', '/api/collections/items/records', ''],
    ['records update', 'PATCH', `/api/collections/items/records/${item.id}`, ''],
    ['auth-with-password', 'POST', '/api/collections/users/auth-with-password', ''],
    ['request-password-reset', 'POST', '/api/collections/users/request-password-reset', ''],
    ['request-otp', 'POST', '/api/collections/users/request-otp', ''],
    ['auth-refresh', 'POST', '/api/collections/_superusers/auth-refresh', st],
    ['settings', 'PATCH', '/api/settings', st],
    ['collections create', 'POST', '/api/collections', st],
    ['batch', 'POST', '/api/batch', ''],
    ['realtime', 'POST', '/api/realtime', ''],
    ['backups create', 'POST', '/api/backups', st],
  ];
  for (const [name, method, path, token] of routes) {
    for (const [label, body] of [['invalid', '{"a":'], ['array', '[1]'], ['string', '"s"'], ['text after the value', '{"a":1} x']]) {
      await show(`${name}, ${label}`, path, { method, body, token });
    }
  }

  // 2. JSON edge cases and Content-Type checks, on a record create and a password sign-in.
  const cases = [
    ['repeated name', 'application/json', '{"title":"a","title":"b"}'],
    ['null', 'application/json', 'null'],
    ['empty object', 'application/json', '{}'],
    ['whitespace only', 'application/json', '   '],
    ['number', 'application/json', '1'],
    ['true', 'application/json', 'true'],
    ['text/plain', 'text/plain', '{"title":"t"}'],
    ['no Content-Type', null, '{"title":"t"}'],
    ['charset', 'application/json; charset=utf-8', '{"title":"t"}'],
    ['upper-case type', 'Application/JSON', '{"title":"t"}'],
    ['+json type', 'application/vnd.api+json', '{"title":"t"}'],
    ['invalid UTF-8', 'application/json', Buffer.concat([Buffer.from('{"title":"'), Buffer.from([0xff]), Buffer.from('"}')])],
    ['two objects', 'application/json', '{"title":"one"}{"title":"two"}'],
    ['trailing comma', 'application/json', '{"title":"t",}'],
    ['comment', 'application/json', '{"title":"t" /* c */}'],
    ['number too big', 'application/json', '{"n":1e400}'],
    ['BOM', 'application/json', Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from('{"title":"t"}')])],
    ['nested repeated name', 'application/json', '{"data":{"a":1,"a":2}}'],
    ['names differing in case', 'application/json', '{"Title":"x","title":"y"}'],
  ];
  for (const path of ['/api/collections/items/records', '/api/collections/users/auth-with-password']) {
    for (const [label, type, body] of cases) await show(`${path.split('/').pop()}, ${label}`, path, { type, body });
  }

  // 3. Struct binding (sign-in): names matched case-insensitively, ignoring _ and -.
  const pw = '/api/collections/users/auth-with-password';
  await show('sign-in, upper-case names', pw, { body: '{"IDENTITY":"u@example.test","PASSWORD":"secret123"}' });
  await show('sign-in, underscore in a name', pw, { body: '{"identity":"u@example.test","pass_word":"secret123"}' });
  await show('sign-in, dash in a name', pw, { body: '{"identity":"u@example.test","pass-word":"secret123"}' });
  await show('sign-in, two names for one field', pw, { body: '{"identity":"u@example.test","Identity":"x","password":"secret123"}' });
  await show('sign-in, form with upper-case names', pw, { type: 'application/x-www-form-urlencoded', body: 'IDENTITY=u%40example.test&PASSWORD=secret123' });
  await show('sign-in, identity a number', pw, { body: '{"identity":1,"password":"secret123"}' });

  // 4. Form values typed for rules, joined by the query string; @jsonPayload over form values.
  const flagged = '/api/collections/flagged/records';
  await show('form value typed for a rule', flagged, { type: 'application/x-www-form-urlencoded', body: 'title=f&flag=1' });
  await show('query joins a urlencoded body', flagged + '?flag=1', { type: 'application/x-www-form-urlencoded', body: 'title=q' });
  await show('query joins a multipart body', flagged + '?flag=1', { type: null, body: form([['title', 'm']]) });
  await show('JSON number for a rule', flagged, { body: '{"title":"j","flag":1}' });
  await show('JSON string is not a number', flagged, { body: '{"title":"j","flag":"1"}' });
  await show('@jsonPayload with text after it', flagged, { type: null, body: form([['@jsonPayload', '{"title":"p","flag":1} x']]) });
  await show('@jsonPayload over form values', '/api/collections/items/records', { type: null, body: form([['title', 'form'], ['n', '5'], ['@jsonPayload', '{"title":"json","n":7}']]) });
  await show('@jsonPayload string over a form number', '/api/collections/items/records', { type: null, body: form([['n', '5'], ['@jsonPayload', '{"n":"x"}']]) });
  await show('@jsonPayload null over a form value', '/api/collections/items/records', { type: null, body: form([['title', 'kept'], ['@jsonPayload', '{"title":null}']]) });
  await show('@jsonPayload list over a form list', '/api/collections/items/records', { type: null, body: form([['tags', 'a'], ['tags', 'b'], ['@jsonPayload', '{"tags":["j"]}']]) });

  // 5. Null rules, and each route's answer to an unsupported Content-Type.
  await show('null rule, unreadable body (guest)', '/api/collections/locked/records', { body: '{"a":' });
  await show('null rule, text/plain (guest)', '/api/collections/locked/records', { type: 'text/plain', body: '{}' });
  await show('update of a missing record, unreadable body', '/api/collections/locked/records/xxxxxxxxxxxxxxx', { method: 'PATCH', body: '{"a":' });
  for (const [label, path, token] of [
    ['records', '/api/collections/items/records', ''], ['password', pw, ''], ['collections', '/api/collections', st],
    ['settings', '/api/settings', st], ['batch', '/api/batch', ''], ['realtime', '/api/realtime', ''], ['backups', '/api/backups', st],
    ['reset', '/api/collections/users/request-password-reset', ''], ['refresh', '/api/collections/_superusers/auth-refresh', st],
    ['impersonate', '/api/collections/users/impersonate/xxxxxxxxxxxxxxx', st], ['test email', '/api/settings/test/email', st],
    ['file token', '/api/files/token', st], ['oauth2', '/api/collections/users/auth-with-oauth2', ''],
  ]) {
    await show(`${label}, text/plain`, path, { method: label === 'settings' ? 'PATCH' : 'POST', type: 'text/plain', body: '{}', token });
  }

  // 6. Realtime form checks (validated before the client lookup), and other routes' own messages.
  await show('realtime, clientId a number', '/api/realtime', { body: '{"clientId":1}' });
  await show('realtime, a topic a number', '/api/realtime', { body: '{"clientId":"nope","subscriptions":[1]}' });
  await show('realtime, subscriptions a string', '/api/realtime', { body: '{"clientId":"nope","subscriptions":"x"}' });
  await show('realtime, topic too long', '/api/realtime', { body: JSON.stringify({ clientId: 'nope', subscriptions: ['x'.repeat(2501)] }) });
  await show('realtime, too many topics', '/api/realtime', { body: JSON.stringify({ clientId: 'nope', subscriptions: Array.from({ length: 1001 }, (_, i) => 't' + i) }) });
  await show('realtime, clientId too long', '/api/realtime', { body: JSON.stringify({ clientId: 'x'.repeat(256) }) });
  await show('backups, name a number', '/api/backups', { body: '{"name":1}', token: st });
  await show('batch, text after the value', '/api/batch', { body: '{"requests":[]} x' });
  await show('batch, repeated name', '/api/batch', { body: '{"requests":[],"requests":[]}' });
  await show('collections, repeated name', '/api/collections', { body: '{"name":"a","name":"b"}', token: st });
  await show('collections, text after the value', '/api/collections', { body: '{"name":"trail1","type":"base"} x', token: st });
  await show('collections update, unreadable body', '/api/collections/items', { method: 'PATCH', body: '{"a":', token: st });
  await show('collections update of a missing one, unreadable body', '/api/collections/nope', { method: 'PATCH', body: '{"a":', token: st });
  await show('settings, text after the value', '/api/settings', { method: 'PATCH', body: '{"meta":{"appName":"T"}} x', token: st });

  // 7. Member names: a JSON body's match ignoring case, '_' and '-'; @jsonPayload's, and those inside a collection's
  // own decode (core.Collection and its field items), only exactly.
  const payload = (...jsons) => form(jsons.map((j) => ['@jsonPayload', j]));
  const uid = (await su.collection('users').getFirstListItem('email="u@example.test"')).id;
  await show('sign-in @jsonPayload, exact names', pw, { type: null, body: payload('{"identity":"u@example.test","password":"secret123"}') });
  await show('sign-in @jsonPayload, upper-case name', pw, { type: null, body: payload('{"IDENTITY":"u@example.test","password":"secret123"}') });
  await show('sign-in @jsonPayload, underscore in a name', pw, { type: null, body: payload('{"identity":"u@example.test","pass_word":"secret123"}') });
  await show('sign-in @jsonPayload, wrong type under another case', pw, { type: null, body: payload('{"IDENTITY":1}') });
  await show('sign-in, two @jsonPayload values', pw, { type: null, body: payload('{"identity":"u@example.test"}', '{"password":"secret123"}') });
  await show('sign-in, second @jsonPayload an array', pw, { type: null, body: payload('{"identity":"a","password":"b"}', '[1]') });
  await show('impersonate @jsonPayload, Duration ignored', `/api/collections/users/impersonate/${uid}`, { type: null, body: payload('{"Duration":1.5}'), token: st });
  await show('realtime @jsonPayload, Subscriptions ignored', '/api/realtime', { type: null, body: payload('{"clientId":"nope","Subscriptions":[1]}') });
  const batchItem = (title) => `{"METHOD":"POST","URL":"/api/collections/items/records","BODY":{"title":"${title}"}}`;
  await show('batch JSON, upper-case names', '/api/batch', { body: `{"Requests":[${batchItem('b1')}]}` });
  await show('batch @jsonPayload, upper-case names', '/api/batch', { type: null, body: payload(`{"requests":[${batchItem('b2')}]}`) });
  await show('batch @jsonPayload, exact names', '/api/batch', { type: null, body: payload('{"requests":[{"method":"POST","url":"/api/collections/items/records","body":{"title":"b3"}}]}') });
  await show('settings, APP_NAME', '/api/settings', { method: 'PATCH', body: '{"meta":{"APP_NAME":"Folded"}}', token: st });
  console.log(`  appName: ${(await su.settings.getAll()).meta.appName}`);
  await show('settings, META and app-name', '/api/settings', { method: 'PATCH', body: '{"META":{"app-name":"Folded 2"}}', token: st });
  console.log(`  appName: ${(await su.settings.getAll()).meta.appName}`);
  await show('settings, app_name a number', '/api/settings', { method: 'PATCH', body: '{"meta":{"app_name":1}}', token: st });
  await show('settings, MAX_REQUESTS', '/api/settings', { method: 'PATCH', body: '{"batch":{"MAX_REQUESTS":7}}', token: st });
  console.log(`  batch.maxRequests: ${(await su.settings.getAll()).batch.maxRequests}`);
  await su.settings.update({ batch: { maxRequests: 50 } });
  await show('collections, NAME and TYPE', '/api/collections', { body: '{"NAME":"names1","TYPE":"base"}', token: st });
  await show('collections, LISTRULE ignored', '/api/collections', { body: '{"name":"names2","type":"base","LISTRULE":""}', token: st });
  await show('collections, list_rule a number ignored', '/api/collections', { body: '{"name":"names3","type":"base","list_rule":1}', token: st });
  await show('collections, FIELDS ignored', '/api/collections', { body: '{"name":"names4","type":"base","FIELDS":[{"type":1}]}', token: st });
  await show('collections, a field with TYPE', '/api/collections', { body: '{"name":"names5","type":"base","fields":[{"TYPE":"text","name":"x"}]}', token: st });
  await show('collections, a field of an unknown type', '/api/collections', { body: '{"name":"names6","type":"base","fields":[{"type":"nope","name":"x"}]}', token: st });
  await show('collections, a field without a type', '/api/collections', { body: '{"name":"names7","type":"base","fields":[{"name":"x"}]}', token: st });
  await show('collections update, LISTRULE ignored', '/api/collections/items', { method: 'PATCH', body: '{"LISTRULE":"1=2"}', token: st });

  // 7. The body limit, met while a chunked body is read (a longer Content-Length is refused before the route runs):
  // the batch route's own limit, then the default 32 MB on each kind of route.
  const chunked = (...parts) => () => new ReadableStream({ start(c) { for (const p of parts) c.enqueue(typeof p === 'string' ? Buffer.from(p) : p); c.close(); } });
  const user = (await su.collection('users').getFullList())[0];
  await su.settings.update({ batch: { maxBodySize: 300 } });
  const batchBody = (size) => {
    const [head, end] = ['{"requests":[{"method":"POST","url":"/api/collections/items/records","body":{"title":"', '"}}]}'];
    return head + 'x'.repeat(size - head.length - end.length) + end;
  };
  for (const size of [300, 301]) {
    await show(`batch, chunked JSON of ${size} bytes`, '/api/batch', { body: chunked(...batchBody(size).split(/(?<=^(?:.{50})+)/)) });
    await show(`batch, JSON of ${size} bytes`, '/api/batch', { body: batchBody(size) });
    const part = (fill) => `--b\r\nContent-Disposition: form-data; name="@jsonPayload"\r\n\r\n${batchBody(150 + fill)}\r\n--b--\r\n`;
    await show(`batch, chunked multipart of ${size} bytes`, '/api/batch', { type: 'multipart/form-data; boundary=b', body: chunked(part(size - part(0).length)) });
  }
  await su.settings.update({ batch: { maxBodySize: 0 } });

  const block = Buffer.alloc(1 << 20, 'x');
  const big = (over, head, end) => chunked(head, ...Array(31).fill(block), Buffer.alloc((1 << 20) + over - head.length - end.length, 'x'), end);
  const json = (over) => big(over, '{"a":"', '"}');
  await show('32 MB chunked, sign-in', pw, { body: json(0) });
  await show('32 MB chunked, form sign-in', pw, { type: 'application/x-www-form-urlencoded', body: big(0, 'a=', '') });
  await show('over 32 MB, form sign-in', pw, { type: 'application/x-www-form-urlencoded', body: big(1, 'a=', '') });
  for (const [label, method, path, token] of [
    ['sign-in', 'POST', pw, ''], ['records create', 'POST', '/api/collections/items/records', ''],
    ['records update', 'PATCH', `/api/collections/items/records/${item.id}`, ''],
    ['settings', 'PATCH', '/api/settings', st], ['collections create', 'POST', '/api/collections', st],
    ['import', 'PUT', '/api/collections/import', st], ['realtime', 'POST', '/api/realtime', ''], ['backups create', 'POST', '/api/backups', st],
    ['impersonate', 'POST', `/api/collections/users/impersonate/${user.id}`, st], ['request-otp', 'POST', '/api/collections/users/request-otp', ''],
    ['request reset', 'POST', '/api/collections/users/request-password-reset', ''], ['confirm reset', 'POST', '/api/collections/users/confirm-password-reset', ''],
    ['confirm verification', 'POST', '/api/collections/users/confirm-verification', ''], ['test email', 'POST', '/api/settings/test/email', st],
  ]) await show(`over 32 MB, ${label}`, path, { method, body: json(1), token });
  await show('impersonate, existing user, text/plain', `/api/collections/users/impersonate/${user.id}`, { type: 'text/plain', body: '{}', token: st });
  await show('confirm reset, text/plain', '/api/collections/users/confirm-password-reset', { type: 'text/plain', body: '{}' });
  await show('confirm verification, text/plain', '/api/collections/users/confirm-verification', { type: 'text/plain', body: '{}' });
  // a backup may be larger than the limit
  await show('over 32 MB, backup upload', '/api/backups/upload', { type: 'multipart/form-data; boundary=b', token: st,
    body: big(1, '--b\r\nContent-Disposition: form-data; name="file"; filename="b.zip"\r\n\r\n', '\r\n--b--\r\n') });

  // 8. Form bodies Go's url.ParseQuery refuses in part.
  for (const [label, body] of [['bad escape', 'title=%zz&n=1'], ['bad escape in a name', '%zz=1&title=t'], ['semicolon', 'title=a;n=2'], ['short escape', 'title=t%4'], ['plus and escapes', 'title=a+b%20c%C3%A9'],
    ['10,000 values', 'n=1&'.repeat(9999) + 'title=t'], ['10,001 values', 'n=1&'.repeat(10000) + 'title=t'], ['bytes that are not UTF-8', Buffer.from('title=a\xff%ffb', 'latin1')],
    ['long key', `title=t&${'k'.repeat(3000)}=1`], ['empty pairs', '&&title=t&&=x&n']])
    await show(`form, ${label}`, '/api/collections/items/records', { type: 'application/x-www-form-urlencoded', body });
  await show('form, bad escape in the query', '/api/collections/items/records?n=%zz', { type: 'application/x-www-form-urlencoded', body: 'title=t' });
  await show('multipart, bad escape in the query', '/api/collections/items/records?n=%zz', { type: null, body: form([['title', 'm']]) });
  await show('JSON, bad escape in the query', '/api/collections/items/records?n=%zz', { body: '{"title":"j"}' });
  await show('form sign-in, bad escape', pw, { type: 'application/x-www-form-urlencoded', body: 'identity=%zz' });
  await show('batch form, bad escape', '/api/batch', { type: 'application/x-www-form-urlencoded', body: '@jsonPayload=%zz' });
  await show('batch form', '/api/batch', { type: 'application/x-www-form-urlencoded', body: '@jsonPayload=' + encodeURIComponent('{"requests":[]}') });
  await show('multipart without a boundary', '/api/collections/items/records', { type: 'multipart/form-data', body: 'x' });
  await show('multipart cut short', '/api/collections/items/records', { type: 'multipart/form-data; boundary=b', body: '--b\r\nContent-Disposition: form-data; name="title"\r\n\r\nhalf' });
  await show('sign-in, multipart cut short', pw, { type: 'multipart/form-data; boundary=b', body: '--b\r\nContent-Disposition: form-data; name="identity"\r\n\r\nhalf' });
} finally {
  await srv.stop();
}
