// The four superuser routes the admin UI's tools use (TASKS B36): POST /api/sql (pb.sql.run), DELETE /api/logs
// (pb.logs.truncate), GET /api/collections/meta/oauth2-providers (pb.collections.getAllOAuth2Providers) and
// POST /api/collections/meta/dry-run-view (pb.collections.dryRunViewQuery).
//
//   node tests/probe/superuser-tools-probe.mjs pb|sb
//
// One line per case: status, then the body. execTime (milliseconds), times and random ids are masked. The order of a JSON
// object's keys is kept. Known difference: a transaction the console leaves open ("begin" alone, the last lines). SmrutiBase
// rolls it back; PocketBase keeps it on a pooled connection, which goes on reading the old data.
import { createHash } from 'node:crypto';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const srv = await startServer(process.argv[2] ?? 'pb');
const out = (label, text) => console.log(`${label}: ${text}`);
const mask = (t) => t.replace(/"execTime":\d+/g, '"execTime":N').replace(/temp_view_\w{5}/g, 'temp_view_X').replace(/^(?=.*temp_view_X).*$/gm, (l) => l.replace(/"collectionId":"pbc_\d+"/g, '"collectionId":"pbc_N"')).replace(/20\d\d-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, (d) => d.startsWith('2026-01-02') ? d : 'TIME').replace(/_clone_\w{4,}/g, '_clone_X')
  .replace(/_v_id_\w+|_v_\w{4}\b/g, '_v_X');
const short = (t) => t.length > 1500 ? t.slice(0, 700) + `...(${t.length} chars, sha ${createHash('sha256').update(t).digest('hex').slice(0, 12)})` : t;

try {
  const pb = new PocketBase(srv.url);
  pb.autoCancellation(false);
  await pb.collection('_superusers').authWithPassword(srv.email, srv.password);
  const token = pb.authStore.token;
  await pb.collection('users').create({ id: 'user00000000001', email: 'u@example.com', password: '1234567890', passwordConfirm: '1234567890', name: 'U' });
  const upb = new PocketBase(srv.url);
  await upb.collection('users').authWithPassword('u@example.com', '1234567890');
  await pb.collections.create({
    name: 'items', type: 'base', listRule: '', fields: [
      { name: 'title', type: 'text' }, { name: 'n', type: 'number' }, { name: 'ok', type: 'bool' }, { name: 'data', type: 'json' },
      { name: 'day', type: 'date' }, { name: 'tags', type: 'select', maxSelect: 3, values: ['a', 'b', 'c'] },
      { name: 'owner', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 1 },
      { name: 'geo', type: 'geoPoint' }, { name: 'secret', type: 'text', hidden: true },
      { name: 'created', type: 'autodate', onCreate: true },
    ],
  });
  for (let i = 1; i <= 12; i++) {
    await pb.collection('items').create({
      id: `item0000000000${String(i).padStart(2, '0')}`.slice(-15), title: `t${i} <é>`, n: i / 2, ok: i % 2 === 0, data: { i, a: [1, null] },
      day: '2026-01-02 03:04:05.678Z', tags: ['a', 'c'], owner: 'user00000000001', geo: { lon: 1.5, lat: 2 }, secret: 's' + i,
    });
  }

  const call = async (method, path, body, { auth = token, type = 'application/json' } = {}) => {
    const headers = {};
    if (auth) headers.Authorization = auth;
    if (body !== undefined) headers['Content-Type'] = type;
    const r = await fetch(srv.url + path, { method, headers, body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body) });
    return `${r.status} ${short(mask(await r.text()))}`;
  };
  const SQL = '/api/sql', DRY = '/api/collections/meta/dry-run-view', PROVIDERS = '/api/collections/meta/oauth2-providers';

  for (const [m, p, b] of [['POST', SQL, { query: 'select 1' }], ['DELETE', '/api/logs'], ['GET', PROVIDERS], ['POST', DRY, { query: 'select 1' }]]) {
    out(`${m} ${p} as guest`, await call(m, p, b, { auth: '' }));
    out(`${m} ${p} as a user`, await call(m, p, b, { auth: upb.authStore.token }));
  }

  // ---- bodies and checks (both forms are {query} with Required and Length(0, 5000)) ----
  for (const p of [SQL, DRY]) {
    for (const [label, body, opt] of [
      ['no body', undefined], ['empty object', {}], ['empty query', { query: '' }], ['spaces', { query: '   ' }], ['null query', { query: null }],
      ['number', { query: 5 }], ['broken JSON', '{"query":'], ['upper-case key', { QUERY: 'select 1 as id' }],
      ['form body', 'query=select+1+as+id', { type: 'application/x-www-form-urlencoded' }], ['text body', 'select 1', { type: 'text/plain' }],
      ['5001 bytes', { query: 'a'.repeat(5001) }], ['5000 bytes', { query: `select '${'a'.repeat(4985)}' as id` }],
      ['1700 three-byte letters', { query: `select '${'अ'.repeat(1700)}' as id` }],
    ]) out(`${p} ${label}`, await call('POST', p, body, opt));
  }

  // ---- POST /api/sql ----
  const sql = async (query, label = query) => out(`sql ${label}`, await call('POST', SQL, { query }));
  await sql('select 1');
  await sql('  \n select 1 as a, 2 as a, null as b;  ');
  await sql("select 1.5, 2.0, 1e30, -0.0, 9007199254740993, 'x', '', x'00ff41', x'', null, 1=1");
  await sql('select * from items order by id limit 2');
  await sql('select id, n, ok, tags, day, created is not null as c from items order by n desc limit 3');
  await sql('SELECT count(*) FROM items');
  await sql('with recursive c(x) as (select 1 union all select x+1 from c where x < 1005) select x from c', 'over 1000 rows');
  await sql('select 1; select 2 as two');
  await sql('select 1; select');
  await sql('-- a comment only');
  await sql(';');
  await sql('/* c */ select 3 as three');
  await sql('values (1, 2), (3, 4)');
  await sql('explain query plan select * from items where id = 1');
  await sql('pragma user_version');
  await sql('pragma table_info(items)');
  await sql('pragma foreign_keys');
  await sql('select id from missing');
  await sql('select nope from items');
  await sql('invalid');
  await sql('select ?');
  await sql('select ?1, :a, @b, $c');
  await sql('select {:a} as x');
  await sql('select [[id]] from {{items}} limit 1');
  await sql("select abs(-9223372036854775808)");
  await sql('select json_extract(data, \'$.i\') as i, typeof(n) as t from items order by n limit 2');
  await sql('select name, type from sqlite_master where name like \'item%\' order by name');
  // writes
  await sql('create table probe_t (id int primary key, d datetime, b boolean, t text not null default \'z\')');
  await sql("insert into probe_t (id, d, b) values (1, '2026-01-02 03:04:05.678Z', 1), (2, 'not a date', 0), (3, null, null), (4, 1767323045, 2)");
  await sql('select * from probe_t');
  await sql('select d, b, t from probe_t where id = 1');
  await sql('update probe_t set t = \'q\' where id < 3');
  await sql('update probe_t set t = null where id = 1');
  await sql('insert into probe_t (id) values (1)');
  await sql('  delete from probe_t where id = 4');
  await sql('replace into probe_t (id, t) values (3, \'r\')');
  await sql('insert into probe_t (id) values (10); insert into probe_t (id) values (11); update probe_t set b = 1 where id > 9');
  await sql('insert into probe_t (id) values (20); invalid');
  await sql('select count(*) from probe_t where id = 20');
  await sql('insert into probe_t (id) values (30) returning id, t');
  await sql('select count(*) from probe_t where id = 30');
  await sql('select count(*) from probe_t; insert into probe_t (id) values (40)', 'a select, then an insert');
  await sql('select count(*) from probe_t where id = 40');
  await sql('with x as (select 50 as v) insert into probe_t (id) select v from x', 'with ... insert');
  await sql('select count(*) from probe_t where id = 50');
  await sql('-- c\ninsert into probe_t (id) values (60)', 'a comment, then an insert');
  await sql('select count(*) from probe_t where id = 60');
  await sql('begin; insert into probe_t (id) values (70); commit', 'begin and commit');
  await sql('insert into probe_t (id) values (80); commit', 'a commit inside');
  await sql('select id from probe_t where id >= 70 order by id');
  await sql('alter table probe_t add column extra text');
  await sql('select 1 as a; insert into probe_t (id) values (90); ', 'a select, an insert and a space');
  await sql('select 1 as a; select id from probe_t where 1=0', 'a row, then an empty result');
  await sql('select 1 as a; select id from probe_t where 1=0; -- end', 'a row, an empty result and a comment');
  // defensive mode
  await sql('pragma writable_schema=on; pragma writable_schema', 'writable_schema');
  await sql("update sqlite_master set sql = 'x' where name = 'probe_t'");
  await sql("pragma writable_schema=on; update sqlite_master set sql = 'x' where name = 'probe_t'", 'writable_schema, then an update');
  await sql('pragma journal_mode=off');
  await sql('drop table probe_t');
  await sql('drop table probe_t');
  await sql('detach database nope');
  await sql('vacuum');
  await sql("attach database ':memory:' as aux2");
  await sql('update users set name = \'N2\'');
  out('users name after sql', JSON.stringify((await pb.collection('users').getOne('user00000000001')).name));
  out('sql with ?fields', await call('POST', SQL + '?fields=rows', { query: 'select 1' }));

  // ---- dry-run-view ----
  const dry = async (query, label = query) => out(`dry ${label}`, await call('POST', DRY, { query }));
  await dry('select id from items');
  await dry('select id, title, n, ok, data, day, tags, owner, geo, secret from items');
  await dry('SELECT i.id, i.title, count(*) as total, (n * 2) as twice, cast(n as int) as ni from items i group by i.id;');
  await dry('select (row_number() over()) as id, title from items');
  await dry('select 1 as id');
  await dry("select '' as id");
  await dry("select 'x' as id from items");
  await dry('select title from items');
  await dry('select * from items');
  await dry('select id, title as "a b" from items');
  await dry('select id from missing');
  await dry('select id, nope from items');
  await dry('delete from items');
  await dry('select id from items; select 2');
  await dry('select id from items where 1=0');
  await dry('select id, email, password, tokenKey, verified from users');
  await dry('select id, title as collectionName from items');
  await dry('invalid');
  out('dry with ?fields', await call('POST', DRY + '?fields=sample', { query: 'select id, n from items limit 2' }));

  // ---- the provider list ----
  const providers = await (await fetch(srv.url + PROVIDERS, { headers: { Authorization: token } })).json();
  for (const p of providers) out('provider', `${Object.keys(p)} ${p.name} ${p.displayName} logo ${p.logo.length} ${createHash('sha256').update(p.logo).digest('hex').slice(0, 12)}`);
  out('providers with ?fields', await call('GET', PROVIDERS + '?fields=name'));
  out('POST providers', await call('POST', PROVIDERS, {}));

  // ---- DELETE /api/logs: wait until the entries are stored (every 3 seconds) ----
  const until = async (test) => { for (let i = 0; i < 40; i++) { if (await test()) return true; await new Promise((r) => setTimeout(r, 250)); } return false; };
  const total = async () => (await pb.logs.getList(1, 1)).totalItems;
  out('logs before', String(await until(async () => (await total()) > 0)));
  await logsStored(srv.url, token);
  out('truncate', await call('DELETE', '/api/logs'));
  out('logs after', String(await total()));
  out('truncate again', await call('DELETE', '/api/logs'));
  out('sdk truncate', JSON.stringify(await pb.logs.truncate()));
  await call('GET', '/api/nope');
  out('an entry after it', String(await until(async () => (await total()) > 0)));
  await sql('begin');
  await pb.collection('items').create({ title: 'after begin' });
  await sql('select count(*) from items', 'the count after it');
  out('its message', JSON.stringify((await pb.logs.getList(1, 5)).items.map((i) => i.message)));
} finally {
  await srv.stop();
}
