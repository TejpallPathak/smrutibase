// Odd values in record requests (TASKS B73): passwords that are too long, empty or numbers, file fields given something that
// is no file, "[]" in fields with one value, which of two mistakes is named, keys only a superuser may set, and lists whose
// field was removed. One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/record-bodies-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';

const srv = await startServer(process.argv[2] ?? 'pb');
const mask = (t) => t.replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/(\w)_[a-z0-9]{10}\./g, '$1_<random>.').replace(/"id":"[a-z0-9]{15}"/g, (m) => (/item|user/.test(m) ? m : '"id":"<id>"'));
const tokens = {};
const call = async (method, path, body, as) => {
  const form = body instanceof FormData;
  const res = await fetch(srv.url + path, { method, headers: { ...(!form && { 'content-type': 'application/json' }), ...(tokens[as] && { authorization: tokens[as] }) }, body: body === undefined ? undefined : form ? body : JSON.stringify(body) });
  const text = await res.text(); try { return [res.status, JSON.parse(text)]; } catch { return [res.status, text]; }
};
// PocketBase writes what ?fields= picks in a random order
const sorted = (v) => (v && typeof v === 'object' && !Array.isArray(v) ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, v[k]])) : v);
const say = ([status, data]) => mask(status === 200 ? `200 ${JSON.stringify(sorted(data))}` : `${status} ${data.message ?? ''} ${JSON.stringify(data.data ?? data)}`);
const signIn = async (name, collection, identity, password) => { const [status, data] = await call('POST', `/api/collections/${collection}/auth-with-password`, { identity, password }); if (status === 200) tokens[name] = data.token; return status; };
const form = (...pairs) => { const f = new FormData(); for (const [k, v] of pairs) typeof v === 'string' ? f.append(k, v) : f.append(k, new File([v.data], v.name)); return f; };
try {
  await signIn('su', '_superusers', srv.email, srv.password);
  const items = '/api/collections/items/records', users = '/api/collections/users/records', open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await call('POST', '/api/collections', { id: 'bodiesitems0001', name: 'items', type: 'base', ...open, fields: [{ name: 'em', type: 'email' }, { name: 'u', type: 'url' }, { name: 'd', type: 'date' }, { name: 'ed', type: 'editor' }, { name: 'i', type: 'number', onlyInt: true, min: -5, max: 1000 }, { name: 'n', type: 'number' },
    { name: 's', type: 'select', values: ['a', 'b'], maxSelect: 1 }, { name: 'm', type: 'select', values: ['a', 'b'], maxSelect: 2 }, { name: 'f', type: 'file', maxSelect: 1 }, { name: 'g', type: 'file', maxSelect: 3 }, { name: 'pw', type: 'password' }, { name: 'must', type: 'password', required: false, min: 3 }, { name: 'j', type: 'json' }, { name: 'code', type: 'text', autogeneratePattern: 'x{3}' }] }, 'su');
  await call('PATCH', '/api/collections/users', { ...open }, 'su');
  const item = 'item00000000001', user = 'user00000000001';
  await call('POST', items, { id: item, em: 'a@example.test', pw: 'first-one' }, 'su');
  await call('POST', users, { id: user, email: 'ann@example.test', password: 'long-enough-1', passwordConfirm: 'long-enough-1' }, 'su');
  await signIn('ann', 'users', 'ann@example.test', 'long-enough-1');

  console.log('=== passwords');
  const long = { 71: 'x'.repeat(71), 72: 'x'.repeat(72), 73: 'x'.repeat(73), '36 é': 'é'.repeat(36), '37 é': 'é'.repeat(37), empty: '', number: 12345678, true: true, null: null, list: ['a'] };
  for (const [name, pw] of Object.entries(long)) {
    console.log(`field ${name}: ${say(await call('PATCH', items + `/${item}?fields=id`, { pw }, 'su'))} | as a guest ${say(await call('PATCH', items + `/${item}?fields=id`, { pw }))}`);
    console.log(`create ${name}: ${say(await call('POST', items + '?fields=pw,i', { pw, i: 1.5 }, 'su'))} | as a guest ${say(await call('POST', items + '?fields=pw,i', { pw, i: 1.5 }))}`);
    console.log(`user ${name}: ${say(await call('PATCH', users + `/${user}?fields=id`, { password: pw, passwordConfirm: pw }, 'su'))} | sign in ${await signIn('x', 'users', 'ann@example.test', String(pw ?? ''))}`);
  }
  console.log(`only the password, empty: ${say(await call('PATCH', users + `/${user}?fields=id`, { password: '' }, 'su'))}`);
  await call('PATCH', '/api/collections/items', { createRule: "@request.body.pw = 'first-one' && pw != '' && pw != 'first-one'" }, 'su');
  for (const pw of ['first-one', 'other', '']) console.log(`a rule about the password, ${pw}: ${say(await call('POST', items + '?fields=i', { pw }))}`);
  await call('PATCH', '/api/collections/items', { createRule: '' }, 'su');
  console.log('=== keys for a superuser only');
  for (const as of ['su', 'ann']) for (const tokenKey of ['x', 'k'.repeat(40), '', null, 5]) console.log(`tokenKey ${tokenKey} as ${as}: ${say(await call('PATCH', users + `/${user}?fields=id`, { tokenKey }, as))} | the token still works: ${(await call('POST', '/api/collections/users/auth-refresh', undefined, 'ann'))[0]}`), await call('PATCH', users + `/${user}`, { password: 'long-enough-1', passwordConfirm: 'long-enough-1' }, 'su'), await signIn('ann', 'users', 'ann@example.test', 'long-enough-1');
  console.log('=== files that are none');
  const odd = [true, 1, -1, 1e21, 1.5, 'nope.txt', '', null, [], [null], [[]], [['a', 'b']], [['a']], [{}], { a: 1 }, ['a', 'a', 5], '["a","b"]', '[{},{}]', '[', 'x[1].txt'];
  for (const key of ['f', 'g', 'g+', '+g', 'g-']) for (const v of odd) console.log(`${key} ${JSON.stringify(v)}: ${say(await call('PATCH', items + `/${item}?fields=f,g`, { [key]: v }, 'su'))}${typeof v === 'string' ? ` | form ${say(await call('PATCH', items + `/${item}?fields=f,g`, form([key, v]), 'su'))}` : ''}`);
  const a = { data: 'a', name: 'first.txt' }, b = { data: 'b', name: 'second.txt' };
  for (const pairs of [[['g', a]], [['g', b]], [['g+', a]], [['+g', a], ['g+', b]], [['g', ''], ['g', a]], [['g', 'nope'], ['g', a]], [['f', a], ['f', b]], [['f', a], ['f+', b]], [['g-', 'nope'], ['g+', a]]]) console.log(`uploads ${JSON.stringify(pairs.map(([k, v]) => [k, v.name ?? v]))}: ${say(await call('PATCH', items + `/${item}?fields=f,g`, form(...pairs), 'su'))}`);
  console.log('=== one value, and which mistake');
  for (const key of ['em', 'u', 'd', 'ed', 's', 'm', 'j', 'code', 'n']) for (const v of ['[]', '[1]', '{}', 'null', '""']) console.log(`${key} ${v}: ${say(await call('PATCH', items + `/${item}?fields=${key}`, { [key]: v }, 'su'))} | form ${say(await call('PATCH', items + `/${item}?fields=${key}`, form([key, v]), 'su'))}`);
  for (const i of [1.5, 1000.5, 5000, 1e21, -1e21, -6.5, 1e15]) console.log(`i ${i}: ${say(await call('PATCH', items + `/${item}?fields=i`, { i }, 'su'))}`);
  for (const m of [['a', 'b', 'x'], ['x', 'y', 'z'], ['x'], ['a', 'a', 'b']]) console.log(`m ${JSON.stringify(m)}: ${say(await call('PATCH', items + `/${item}?fields=m`, { m }, 'su'))}`);
  for (const form2 of [[['n', '5']], [['n', '1.50']], [['j', '1.50'], ['j', 'x']], [['j', 'true'], ['j', '7']], [['m', 'a'], ['m', 'b']]]) console.log(`form ${JSON.stringify(form2)}: ${say(await call('PATCH', items + `/${item}?fields=n,j,m`, form(...form2), 'su'))}`);
  for (const body of [{ 'code:autogenerate': 'p-' }, { 'id:autogenerate': '' }, { id: 5 }, { id: 'item00000000009', 'n+': 2, n: 5 }]) console.log(`create ${JSON.stringify(body)}: ${say(await call('POST', items + '?fields=code,n', body, 'su'))}`);

  console.log('=== limits with many digits');
  await call('POST', '/api/collections', { id: 'bodieslimits001', name: 'limits', type: 'base', ...open, fields: [{ name: 'low', type: 'number', min: 1000000 }, { name: 'high', type: 'number', max: 1e20 }, { name: 'tiny', type: 'number', min: 0.00001, max: 123456789 }] }, 'su');
  for (const body of [{ low: 5 }, { high: 1e21 }, { tiny: 0.0000001 }, { tiny: 1e9 }, { low: 1e16, high: 1e20, tiny: 0.00002 }]) console.log(`limits ${JSON.stringify(body)}: ${say(await call('POST', '/api/collections/limits/records?fields=low,high,tiny', body))}`);
  console.log('=== rules that read the body, asked after the write');
  const seen = { id: 'bodiesseen00001', name: 'seen', type: 'base', ...open, viewRule: "@request.body.t = 'x'", fields: [{ name: 'a', type: 'text' }] };
  await call('POST', '/api/collections', seen, 'su'); await call('POST', '/api/collections/seen/records', { id: 'seen00000000001', a: 'yes' }, 'su');
  await call('POST', '/api/collections', { id: 'bodiesowner0001', name: 'owner', type: 'base', ...open, fields: [{ name: 't', type: 'text' }, { name: 'r', type: 'relation', collectionId: seen.id, maxSelect: 1 }] }, 'su');
  const owner = '/api/collections/owner/records';
  for (const [i, t] of ['x', 'y'].entries()) {
    const id = `owner0000000000${i}`.slice(-15);
    console.log(`create with ${t}: ${say(await call('POST', `${owner}?expand=r&fields=expand.r.a,t`, { id, t, r: 'seen00000000001' }))}`);
    console.log(`update with ${t}: ${say(await call('PATCH', `${owner}/${id}?expand=r&fields=expand.r.a,t`, { t }))}`);
    console.log(`update without it: ${say(await call('PATCH', `${owner}/${id}?expand=r&fields=expand.r.a,t`, { r: 'seen00000000001' }))} | view ${say(await call('GET', `${owner}/${id}?expand=r&fields=expand.r.a,t`))}`);
  }
  await call('PATCH', '/api/collections/users', { manageRule: "@request.body.name = 'x'" }, 'su');
  await call('POST', users, { id: 'user00000000002', email: 'bob@example.test', password: 'long-enough-2', passwordConfirm: 'long-enough-2' }, 'su');
  for (const name of ['x', 'y']) console.log(`another user's email after an update with ${name}: ${say(await call('PATCH', `${users}/user00000000002?fields=email,name`, { name }, 'ann'))}`);
} finally { await srv.stop(); }
