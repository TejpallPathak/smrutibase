// Collections and SQL off the usual path (TASKS B75): texts in double quotes in views, indexes and the SQL console, a changed
// or unknown type, names and tables that SQLite refuses, imports that fail at each step, and a realtime client that stays
// connected while its collection changes. One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/collections-odd-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';

const srv = await startServer(process.argv[2] ?? 'pb');
const mask = (t) => t.replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/_clone_\w{4}/g, '_clone_<id>').replace(/"execTime":\d+/, '"execTime":0').replace(/idx_(tokenKey|email)_\w+/g, 'idx_$1_<id>');
let su = '';
const call = async (method, path, body, token = su) => {
  const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text(); return { status: res.status, text, line: mask(`${res.status} ${text}`).slice(0, 900) };
};
const show = async (what, ...args) => console.log(`${what}: ${(await call(...args)).line}`);
try {
  su = JSON.parse((await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text).token;
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await call('POST', '/api/collections', { id: 'oddnotes0000001', name: 'notes', type: 'base', ...open, fields: [{ name: 't', type: 'text' }, { name: 'n', type: 'number' }, { name: 'j', type: 'json' }] });
  for (let i = 0; i < 3; i++) await call('POST', '/api/collections/notes/records', { id: `note0000000000${i}`, t: ['', 'abc', 'xbx'][i], n: i, j: { a: i } });

  console.log('=== texts in double quotes');
  const views = ['SELECT id, coalesce(t, "") as co FROM notes', 'SELECT id, json_extract(j, "$.a") as a FROM notes', 'SELECT id, t FROM notes WHERE t like "%b%"', 'SELECT id, ("a" || t) as x FROM notes', 'SELECT id, "t" as x, "nope" as y FROM notes', 'SELECT id, nope FROM notes', 'SELECT id, [nope] as x FROM notes', 'SELECT id, `nope` as x FROM notes', 'SELECT id, iif(n > 1, "big", "small") as size FROM notes'];
  for (const [i, viewQuery] of views.entries()) { await show(viewQuery, 'POST', '/api/collections', { id: `oddview00000000`, name: 'odd', type: 'view', listRule: '', viewQuery }); await show(' its records', 'GET', '/api/collections/odd/records?sort=id', undefined, ''); await call('DELETE', '/api/collections/odd'); }
  for (const query of ['select "x" as a', 'select * from notes where t = "abc"', 'select "t" from notes', 'update notes set n = 7 where t = "abc"', 'select count(*) from notes where "nope" = "nope"', 'select `x`']) await show(query, 'POST', '/api/sql', { query });
  await show('an index with one', 'PATCH', '/api/collections/notes', { indexes: ['CREATE INDEX idx_odd ON notes (t) WHERE t != "abc"'] });
  await show('a rule after it', 'PATCH', '/api/collections/notes', { indexes: [], listRule: 't != "abc"' }); await call('PATCH', '/api/collections/notes', { listRule: '' });
  await show('a view whose ids come twice after its tenth record', 'POST', '/api/collections', { id: 'oddtwice0000001', name: 'twice', type: 'view', listRule: '', viewQuery: `SELECT (('id' || (value % 12))) as id, (value) as n FROM (SELECT value FROM json_each('[${Array.from({ length: 30 }, (_, i) => i)}]')) as numbers` });
  for (const q of ['perPage=2', 'perPage=2&filter=n>3', 'perPage=2&skipTotal=1', 'filter=id=%27id1%27&fields=n']) await show(` its records, ${q}`, 'GET', `/api/collections/twice/records?${q}`);
  await call('DELETE', '/api/collections/twice');
  for (const [id, name, rows] of [['oddmany00000001', 'many', 20], ['oddfew000000001', 'few', 8]]) { await call('POST', '/api/collections', { id, name, type: 'base', fields: [{ name: 't', type: 'text' }] }); await call('POST', '/api/sql', { query: `INSERT INTO ${name} (id, t) WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < ${rows}) SELECT printf('row%012d', x), 'x' FROM c` }); }
  for (const viewQuery of ['SELECT many.id, many.t FROM many, few', 'SELECT many.id, few.t FROM few, many', 'SELECT few.id FROM few, many']) { await show(viewQuery, 'POST', '/api/collections', { id: 'oddjoin00000001', name: 'joined', type: 'view', viewQuery }); await call('DELETE', '/api/collections/joined'); }
  for (const name of ['many', 'few']) await call('DELETE', `/api/collections/${name}`);
  console.log('=== types');
  for (const type of ['auth', 'view', 'nope', '', null, 5]) await show(`notes becomes ${JSON.stringify(type)}`, 'PATCH', '/api/collections/notes', { type, viewQuery: 'SELECT id FROM notes' });
  for (const type of ['base', 'nope']) await show(`users becomes ${type}`, 'PATCH', '/api/collections/users', { type });
  for (const body of [{ type: 'nope' }, { type: 'nope', fields: [{ name: 'a', type: 'text' }, { name: 'ä', type: 'text' }] }, { type: 'nope', listRule: 'id != ""', deleteRule: 'a = 1', indexes: ['CREATE INDEX i1 ON x (id)', 'DROP TABLE notes'] }, { type: 'nope', fields: [{ name: 'id', type: 'text', primaryKey: true }], listRule: 'id != ""' }]) await show(JSON.stringify(body), 'POST', '/api/collections', { name: 'x', ...body });
  console.log('=== what SQLite refuses');
  await show('a name of its own', 'POST', '/api/collections', { name: 'sqlite_x', type: 'base' }); await show('a renamed one', 'PATCH', '/api/collections/notes', { name: 'sqlite_y' });
  await show('a whole number past 64 bits', 'POST', '/api/collections', { name: 'big', type: 'base', fields: [{ name: 'a', type: 'number', onlyInt: true, min: -1e20, max: 1e20 }, { name: 'b', type: 'number', onlyInt: true, max: 9e15 }] });
  for (const [min, max] of [[1e20, 0], [1000000, 5], [0.00001, 0.000001]]) await show(`a smallest number of ${min} and a largest of ${max}`, 'POST', '/api/collections', { name: 'big', type: 'base', fields: [{ name: 'a', type: 'number', min, max }] });
  await show('limits of many digits', 'POST', '/api/collections', { id: 'oddlimits000001', name: 'limits', type: 'base', fields: [{ id: 'f_a', name: 'a', type: 'number', min: 0.00001, max: 1e16 }] });
  await show('a view with two mistakes', 'POST', '/api/collections', { name: 'v', type: 'view', viewQuery: 'SELECT id, sum(n), lower(t) as "Lower T" FROM notes', createRule: '' });
  console.log('=== imports');
  const text = (name, more) => ({ name, type: 'text', ...more });
  for (const [what, collections] of Object.entries({
    'two primary keys': [{ id: 'imported0000001', name: 'i1', type: 'base', fields: [text('a', { primaryKey: true })] }], 'an unknown type': [{ name: 'i2', type: 'nope', fields: [] }], 'an unknown type with a field': [{ name: 'i3', type: 'nope', fields: [text('a')], indexes: ['CREATE INDEX i3a ON i3 (id)'] }],
    'a name twice': [{ name: 'i4', type: 'auth', fields: [{ name: 'id', type: 'autodate', onCreate: true }, text('a')] }], 'a view with *': [{ name: 'i5', type: 'view', viewQuery: 'SELECT id, * FROM notes' }], 'a view with a wrong name': [{ name: 'i6', type: 'view', viewQuery: 'SELECT id, sum(n) FROM notes' }],
    'a view with a made-up id and a wrong name': [{ name: 'i9', type: 'view', viewQuery: 'SELECT max(id) as id, sum(n) FROM notes' }], 'a view that fails': [{ name: 'i7', type: 'view', viewQuery: 'SELECT id, nope FROM notes' }], 'a rule that fails': [{ name: 'i8', type: 'base', fields: [], listRule: 'nope = 1' }], 'a table of SQLite': [{ name: 'sqlite_z', type: 'base', fields: [] }],
  })) await show(what, 'PUT', '/api/collections/import', { collections });
  await show('left behind', 'GET', "/api/collections?filter=name~'i%25'||name~'sqlite'");
  console.log('=== a client that stays connected');
  await call('PATCH', '/api/collections/users', { ...open });
  await call('POST', '/api/collections/users/records', { id: 'user00000000001', email: 'ann@example.test', password: 'long-enough-1', passwordConfirm: 'long-enough-1' });
  await call('PATCH', '/api/collections/notes', { fields: [...JSON.parse((await call('GET', '/api/collections/notes')).text).fields, { name: 'own', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 1 }] });
  const ann = JSON.parse((await call('POST', '/api/collections/users/auth-with-password', { identity: 'ann@example.test', password: 'long-enough-1' }, '')).text).token;
  const stop = new AbortController(), res = await fetch(srv.url + '/api/realtime', { signal: stop.signal }), reader = res.body.getReader(), decoder = new TextDecoder();
  let seen = '';
  const event = async (name) => { for (;;) { const block = seen.split('\n\n').slice(0, -1).find((b) => b.includes(`event:${name}`)); if (block) { seen = seen.replace(block + '\n\n', ''); return block.split('\n').find((l) => l.startsWith('data:')).slice(5); } seen += decoder.decode((await reader.read()).value, { stream: true }); } };
  const clientId = JSON.parse(await event('PB_CONNECT')).clientId, expand = 'notes/*?options=' + encodeURIComponent('{"query":{"expand":"own"}}');
  await call('POST', '/api/realtime', { clientId, subscriptions: ['users/*', expand] }, ann);
  for (const change of [undefined, { listRule: "id != ''" }, { fields: [...JSON.parse((await call('GET', '/api/collections/users')).text).fields, text('nick')] }]) {
    if (change) await call('PATCH', '/api/collections/users', change);
    // first the record that points to her: saving her own gives the client her record as it is now, which hides the mistake
    await call('PATCH', '/api/collections/notes/records/note00000000001', { own: 'user00000000001' }); const expanded = JSON.parse(await event('notes/*')).record.expand.own;
    await call('PATCH', '/api/collections/users/records/user00000000001', { name: 'x' }); const own = JSON.parse(await event('users/*')).record;
    console.log(`after ${JSON.stringify(change)?.slice(0, 40)}: her own email ${own.email}, expanded ${expanded.email}`);
  }
  stop.abort();
} finally { await srv.stop(); }
