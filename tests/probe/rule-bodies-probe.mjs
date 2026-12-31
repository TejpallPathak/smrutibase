// What rules see in the body of a request (TASKS B93). A create and an update rule get the body after the fields have made
// their own values of it: a JSON field is JSON text then, a geo point its stored text, a number may be infinite.
//  1. Every type of field, sent with ten kinds of values, under twelve conditions: one digit for each, 1 when the rule lets
//     the request through, 0 when it doesn't, v when the field's own checks refuse the value after the rule.
//  2. Paths into JSON values of the body and of the signed-in user, :each and :length, and strftime() with odd arguments.
//  3. The ids of a batch's upserts in every kind of JSON.
// One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/rule-bodies-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', srv = await startServer(kind);
let su = '';
const call = async (method, path, body, token = su, headers = {}) => {
  const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }), ...headers }, body: body === undefined || typeof body === 'string' ? body : JSON.stringify(body) }), text = await res.text();
  let data = text; try { data = JSON.parse(text); } catch { /* text */ }
  return { status: res.status, data, text };
};
const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
try {
  su = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password }, '')).data.token;
  await call('POST', '/api/collections', { id: 'others000000000', name: 'others', type: 'base', ...open, fields: [{ name: 't', type: 'text' }] }); await call('POST', '/api/collections/others/records', { id: 'other0000000001' });

  console.log('=== every type of field');
  const select = { type: 'select', values: ['a', 'b', '5', 'true', 'text'] }, relation = { type: 'relation', collectionId: 'others000000000' };
  const types = { text: {}, number: {}, bool: {}, email: {}, url: {}, editor: {}, date: {}, json: {}, geoPoint: {}, password: {}, select: { ...select, maxSelect: 1 }, selects: { ...select, maxSelect: 3 }, relation: { ...relation, maxSelect: 1 }, relations: { ...relation, maxSelect: 3 }, file: { maxSelect: 1 }, files: { type: 'file', maxSelect: 3 } };
  const values = ['null', '""', '"text"', '"5"', '"Infinity"', '5', 'true', '[]', '["a","b"]', '{"a":1,"lon":1,"lat":2}'];
  const f = '@request.body.f', conditions = [`${f} = null`, `${f} = ""`, `${f} = "text"`, `${f} = "\\"text\\""`, `${f} = 5`, `${f} = "5"`, `${f} > 1`, `${f} = true`, `${f} = "null"`, `${f}:lower = "text"`, `${f} = f`, `${f}:changed = true`];
  const rule = conditions.map((c, i) => `(@request.query.c = "${i}" && ${c})`).join(' || '), out = {};
  console.log(`the conditions: ${conditions.join(' | ')}`);
  for (const [name, options] of Object.entries(types)) await call('POST', '/api/collections', { name: `f_${name}`, type: 'base', createRule: rule, updateRule: rule, fields: [{ name: 'f', type: name, ...options }] });
  const jobs = Object.keys(types).flatMap((name) => values.map((value) => async () => {
    const path = `/api/collections/f_${name}/records`, id = (await call('POST', path, {})).data.id; let made = '', changed = '';
    // the update sends what is stored already, so "= f" holds and ":changed" doesn't
    const same = (await call('PATCH', `${path}/${id}`, `{"f":${value}}`)).status === 200;
    for (let i = 0; i < conditions.length; i++) {
      const x = await call('POST', `${path}?c=${i}`, `{"f":${value}}`, ''), y = await call('PATCH', `${path}/${id}?c=${i}`, `{"f":${value}}`, '');
      made += x.status === 200 ? '1' : Object.keys(x.data.data ?? {}).length ? 'v' : '0'; changed += y.status === 200 ? '1' : y.status === 404 ? '0' : 'v';
    }
    out[`${name} ${value}`] = `create ${made}, update ${changed}${same ? '' : ' (not stored before)'}`;
  }));
  await Promise.all(Array.from({ length: 8 }, async () => { for (let job; (job = jobs.shift());) await job(); }));
  for (const name of Object.keys(types)) for (const value of values) console.log(`${name} ${value} -> ${out[`${name} ${value}`]}`);

  console.log('=== paths into values');
  await call('PATCH', '/api/collections/users', { fields: [...(await call('GET', '/api/collections/users')).data.fields, { name: 'j', type: 'json' }, { name: 'tags', type: 'select', values: ['a', 'b'], maxSelect: 2 }], authAlert: { enabled: false } });
  await call('POST', '/api/collections/users/records', { email: 'ann@example.test', password: 'long-enough-1', passwordConfirm: 'long-enough-1', j: { a: [1, { b: 'x' }, true], t: true, f: false, z: null, n: 5.5, s: '["q","r"]' }, tags: ['a', 'b'] });
  const ann = (await call('POST', '/api/collections/users/auth-with-password', { identity: 'ann@example.test', password: 'long-enough-1' }, '')).data.token;
  const bodies = [{ t: 'x', j: { list: [1, 'two', { k: true }], deep: { a: { b: null } }, yes: true, no: false, n: 1.5 }, l: ['a', 'b'] }, { t: '["a","b"]', j: [true, false, null, 5], l: 'a' }, { t: 'x', j: 'text', l: [] }, { t: 'x' }];
  await call('POST', '/api/collections', { name: 'paths', type: 'base', fields: [{ name: 't', type: 'text' }, { name: 'j', type: 'json' }, { name: 'l', type: 'select', values: ['a', 'b'], maxSelect: 4 }] });
  for (const rule of ['@request.body.j.list.0 = 1', '@request.body.j.list.1 = "two"', '@request.body.j.list.2.k = true', '@request.body.j.list.9 = null', '@request.body.j.list.-1 = null', '@request.body.j.list.x = null', '@request.body.j.list:isset = true', '@request.body.j.deep.a.b = null', '@request.body.j.deep.a = "{\\"b\\":null}"', '@request.body.j.yes = true', '@request.body.j.no = false', '@request.body.j.n > 1', '@request.body.j.0 = true', '@request.body.j.2 = null', '@request.body.j.3 = 5', '@request.body.j:length > 0',
    '@request.body.l:each ~ "a"', '@request.body.l:length = 2', '@request.body.l:length = 0', '@request.body.t:each = "a"', '@request.body.t:length = 1', '@request.body.nope.x = null', '@request.body.nope:isset = false',
    '@request.auth.j.a.0 = 1', '@request.auth.j.a.1.b = "x"', '@request.auth.j.a.2 = true', '@request.auth.j.t = true', '@request.auth.j.f = false', '@request.auth.j.z = null', '@request.auth.j.n = 5.5', '@request.auth.j.s:each = "q"', '@request.auth.tags:each = "a"', '@request.auth.tags:length = 2', '@request.auth.tags ?= "b"', '@request.query.a:lower = "1"', '@request.query.b.c = null', '@request.headers.x_a = "h"',
    'strftime("%Y", @request.body.t) = null', 'strftime("%Y", "2024-01-01", "+1 year") = "2025"', 'strftime(1, 2) = 3', 'strftime("%Y") != ""', 'strftime() = 1', 'strftime("%Y", true) = 1', 'strftime("%Y", "now", 5) = 1', 'strftime(@request.body.t, "2024-01-01") = "x"', 'strftime("%Y", geoDistance(1,2,3,4)) = 1', 'strftime("%Y", "2024-01-01", nope) = 1']) {
    const saved = await call('PATCH', '/api/collections/paths', { createRule: rule });
    if (saved.status !== 200) { console.log(`${rule} -> refused: ${saved.data.data?.createRule?.message}`); continue; }
    const got = []; for (const body of bodies) for (const token of [ann, '']) got.push((await call('POST', '/api/collections/paths/records?a=1&b=2', body, token, { 'x-a': 'h' })).status);
    console.log(`${rule} -> ${got.join(' ')}`);
  }

  console.log('=== ids of upserts');
  await call('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 5 } });
  for (const id of ['5', '123456789012345', 'true', 'null', '""', '"abc"', '{"a":1}', '["x"]', '1.5', '1e3', '"other0000000001"']) {
    const r = await call('POST', '/api/batch', `{"requests":[{"method":"PUT","url":"/api/collections/others/records","body":{"id":${id},"t":"up"}}]}`);
    console.log(`${id} -> ${r.text.trim().replace(/"id":"(?!other)[a-z0-9]{15}"/g, (m) => (m === `"id":"${id}"` ? m : '"id":"<made>"'))}`);
  }
} finally { await srv.stop(); }
