// Probe: the ?fields= option (PocketBase's tools/picker) in every kind of answer: records, lists, expands, writes, sign-in,
// batch, realtime, collections and settings; nested paths, "*", the :excerpt modifier and the expressions it refuses.
// What a field may show doesn't change with what is asked: hidden fields stay out and a password field reads as "".
// Prints one line per case with sorted keys, so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/fields-probe.mjs [pb|sb]
import { EventSource } from 'eventsource';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

globalThis.EventSource = EventSource;
const srv = await startServer(process.argv[2] ?? 'pb');
const sorted = (v) => Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v;
const mask = (t) => t.replace(/20\d\d-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>').replace(/\$2[aby]\$\d\d\$[^"]*/g, '<hash>').replace(/pbc_\d+/g, '<col>');
const line = (label, v) => console.log(`${label}: ${mask(JSON.stringify(sorted(v)))}`);
const html = '<h1>Title &amp; more</h1><p>one <b>two</b>three</p>\n <script>var hidden = 1;</script><ul><li>é</li><li>日本語</li></ul>';
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const get = async (path, fields, token) => {
    const res = await fetch(`${srv.url}${path}${path.includes('?') ? '&' : '?'}fields=${encodeURIComponent(fields)}`, { headers: token ? { authorization: token } : {} });
    return [res.status, await res.json()];
  };
  const users = await su.collections.getOne('users');
  await su.collections.update('users', { viewRule: '', listRule: '', fields: [...users.fields, { name: 'pin', type: 'password' }, { name: 'note', type: 'text', hidden: true }] });
  const u = await su.collection('users').create({ id: 'fieldsuser00001', email: 'u@example.test', password: '12345678', passwordConfirm: '12345678', pin: 'abcdefgh', note: 'hidden note', name: 'A long name' });
  await su.collections.create({
    name: 'things', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '',
    fields: [
      { name: 'title', type: 'text' }, { name: 'html', type: 'editor' }, { name: 'n', type: 'number' }, { name: 'ok', type: 'bool' },
      { name: 'mail', type: 'email' }, { name: 'link', type: 'url' }, { name: 'day', type: 'date' }, { name: 'kind', type: 'select', values: ['alpha', 'beta'], maxSelect: 1 },
      { name: 'tags', type: 'select', values: ['alpha', 'beta'], maxSelect: 2 }, { name: 'data', type: 'json' }, { name: 'text', type: 'json' }, { name: 'list', type: 'json' },
      { name: 'place', type: 'geoPoint' }, { name: 'pass', type: 'password' }, { name: 'secret', type: 'text', hidden: true },
      { name: 'owner', type: 'relation', collectionId: users.id, maxSelect: 1 }, { name: 'team', type: 'relation', collectionId: users.id, maxSelect: 5 },
      { name: 'created', type: 'autodate', onCreate: true },
    ],
  });
  const body = {
    title: 'A title of some length', html, n: 5, ok: true, mail: 'mail@example.test', link: 'https://example.test/a', day: '2026-01-02 03:04:05.678Z', kind: 'alpha',
    tags: ['alpha', 'beta'], data: { a: 'text of a', b: { c: '<i>c</i> text', d: [1, 2] }, 'x.y': 1 }, text: '<p>json</p> text', list: [{ a: 'one', b: 1 }, { a: 'two', c: 2 }],
    place: { lon: 1.5, lat: -2 }, pass: 'password', secret: 'hidden', owner: u.id, team: [u.id],
  };
  await su.collection('things').create({ id: 'fieldsthing0001', ...body });
  const one = '/api/collections/things/records/fieldsthing0001', all = '/api/collections/things/records', expand = '?expand=owner,team';

  // ---- fields, paths and modifiers of a record
  for (const f of ['title', 'title,n', ' title , n ', 'missing', '*', 'title,title', ',', ' ', ',,title,', 'title.x', 'data', 'data.a', 'data.b.c', 'data.b.c,data.a', 'data.b,data.b.c', 'data.x.y',
    'data.missing', 'data.*', 'list.a', 'list.b,list.c', 'list.*', 'place.lon', 'place', 'tags', 'tags.a', 'n.x', 'collectionId', 'collectionName', 'Title', '"title"', 'title,(n)'])
    line(`fields ${f}`, await get(one, f));
  for (const f of ['title:excerpt(7)', 'title:excerpt(7,true)', 'title:excerpt( 7 , 1 )', 'title:excerpt(7 true)', 'title:excerpt(7,false)', 'title:excerpt(100,true)', 'html:excerpt(5)', 'html:excerpt(200)',
    'html:excerpt(28,true)', 'html:excerpt(27,true)', 'html:excerpt(26,true)', 'n:excerpt(1)', 'ok:excerpt(1)', 'mail:excerpt(4)', 'link:excerpt(8)', 'day:excerpt(10)', 'kind:excerpt(2)', 'tags:excerpt(2)', 'data:excerpt(2)',
    'data.a:excerpt(4)', 'data.b.c:excerpt(4)', 'data.*:excerpt(3)', 'text:excerpt(100)', 'list.a:excerpt(1)', 'place:excerpt(2)', 'owner:excerpt(3)', 'team:excerpt(3)', 'id:excerpt(6)',
    'collectionName:excerpt(3)', '*:excerpt(4)', '*:excerpt(4),title', 'title,*:excerpt(3,t)', 'title:excerpt(3),title', 'title,title:excerpt(3)', 'missing:excerpt(3)'])
    line(`excerpt ${f}`, await get(one, f));
  for (const f of ['title:', 'title:nope', 'title:nope(1)', 'title:excerpt', 'title:excerpt()', 'title:excerpt(0)', 'title:excerpt(-1)', 'title:excerpt(a)', 'title:excerpt(1,2,3)', 'title:excerpt(2.9)', 'title:excerpt(0x3)',
    'title:excerpt(3', 'title:Excerpt(3)', 'title:excerpt(3):excerpt(2)', 'title,(', "title,'n", 'title)', 'missing:nope'])
    line(`refused ${f}`, await get(one, f));

  // ---- what a field may show
  for (const [label, path, f] of [
    ['a password field', one, 'pass'], ['a password field', one, 'pass:excerpt(100)'], ['a hidden field', one, 'secret,secret:excerpt(10)'], ['a sign-in password', `/api/collections/users/records/${u.id}`, 'password,password:excerpt(100)'],
    ['a second password', `/api/collections/users/records/${u.id}`, 'pin:excerpt(100)'], ['a token key', `/api/collections/users/records/${u.id}`, 'tokenKey:excerpt(100)'], ['a private email', `/api/collections/users/records/${u.id}`, 'email:excerpt(100)'],
    ['everything', `/api/collections/users/records/${u.id}`, '*:excerpt(100)'], ['in an expand', one + expand, 'expand.owner.pin:excerpt(100),expand.team.pin:excerpt(100),expand.owner.password:excerpt(100)'],
  ]) for (const [who, token] of [['guest', null], ['superuser', su.authStore.token]]) line(`${label} (${who}) ${f}`, await get(path, f, token));

  // ---- expands, lists, other answers
  for (const f of ['expand', 'title,expand', 'expand.owner', 'expand.owner.name', 'expand.owner.name:excerpt(3,true)', 'expand.team.name', 'expand.*', 'expand.*.name', '*,expand.owner.name', 'expand:excerpt(2)', 'expand.missing', 'expand,expand.owner.name'])
    line(`expand ${f}`, await get(one + expand, f));
  for (const f of ['title', 'items.title', 'page', 'title:excerpt(2)', 'expand.owner.name', 'title:nope', ','])
    line(`list ${f}`, await get(all + expand, f));
  line('collections', await get('/api/collections?filter=' + encodeURIComponent('name="things"'), 'name,fields.name', su.authStore.token));
  line('collection', await get('/api/collections/things', 'name:excerpt(3),fields.type,indexes', su.authStore.token));
  line('settings', await get('/api/settings', 'meta.appName:excerpt(2),logs', su.authStore.token));
  line('health', await get('/api/health', 'code,data.nope', null));
  line('an error answer', await get('/api/collections/things/records/missing', 'status', null));
  line('an error answer with a bad expression', await get('/api/collections/things/records/missing', 'status:nope', null));
  const post = async (path, value, method = 'POST') => {
    const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json' }, body: JSON.stringify(value) });
    return [res.status, await res.json()];
  };
  line('create', await post(`${all}?fields=${encodeURIComponent('title:excerpt(3),pass:excerpt(9)')}`, { ...body, title: 'created' }));
  line('create with a bad expression', await post(`${all}?fields=title:nope`, { ...body, title: 'created and stored' }));
  line('it was stored', (await get(all + '?filter=' + encodeURIComponent('title="created and stored"'), 'title'))[1].totalItems);
  line('update', await post(`${one}?fields=${encodeURIComponent('data.a:excerpt(2),n')}`, { n: 6 }, 'PATCH'));
  line('sign-in', await post(`/api/collections/users/auth-with-password?fields=${encodeURIComponent('record.name:excerpt(3),record.pin:excerpt(99),token')}`, { identity: 'u@example.test', password: '12345678' }));
  await su.settings.update({ batch: { enabled: true, maxRequests: 10, timeout: 30 } });
  line('batch', await post('/api/batch', { requests: [{ method: 'POST', url: `${all}?fields=${encodeURIComponent('title:excerpt(2),place.lat')}`, body }] }));
  line('batch with a bad expression', await post('/api/batch', { requests: [{ method: 'POST', url: `${all}?fields=title:nope`, body }] }));

  // ---- realtime: a bad expression sends the whole record
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);
  for (const f of ['title:excerpt(2),data.a', 'pass:excerpt(99)', 'title:nope,n']) {
    const events = [];
    await guest.collection('things').subscribe('*', (e) => events.push(e), { fields: f });
    await su.collection('things').update('fieldsthing0001', { title: 'realtime title', n: 7 });
    for (let i = 0; i < 50 && !events.length; i++) await new Promise((r) => setTimeout(r, 50));
    line(`realtime ${f}`, events);
    await guest.collection('things').unsubscribe();
  }
} finally {
  await srv.stop();
}
process.exit(0);
