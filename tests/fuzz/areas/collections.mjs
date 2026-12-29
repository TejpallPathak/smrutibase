// Making, changing, importing and deleting collections with right and wrong fields, rules, indexes and view queries.
import { filter } from '../grammar.mjs';
import { makeApp, sorted } from '../lib.mjs';

export async function prepare(p, r) { await makeApp(p, r); p.own = []; }
const types = ['text', 'number', 'bool', 'email', 'url', 'editor', 'date', 'select', 'file', 'relation', 'json', 'geoPoint', 'password', 'autodate'];
const odd = [null, true, 0, -1, 1.5, '', 'x', [], {}, 1e20, '5', ['a'], [1]];
function oneField(r, p, i) {
  const type = r.of([20, () => r.pick(types)], [0.5, 'nope'], [0.3, null], [0.3, '']);
  const f = { name: r.of([15, `${r.pick(['a', 'b', 'c', 'title', 'count', 'x_y', 'Name', 'ä'])}${i}`], [1, () => r.pick(['id', '', ' ', 'expand', 'collectionId', '_x', '1a', 'a b', 'a-b', 'null', 'x'.repeat(260), '_rowid_', 'a_via_b', 'a:b', 'select']) ]), type };
  if (r.chance(0.3)) f.id = r.pick([`fid${i}`, 'fid0', '', 'x', 5]);
  const options = { text: ['min', 'max', 'pattern', 'autogeneratePattern', 'primaryKey'], number: ['min', 'max', 'onlyInt'], email: ['exceptDomains', 'onlyDomains'], url: ['exceptDomains', 'onlyDomains'], editor: ['maxSize', 'convertURLs'], date: ['min', 'max'], select: ['values', 'maxSelect'], file: ['maxSelect', 'maxSize', 'mimeTypes', 'thumbs', 'protected'], relation: ['collectionId', 'cascadeDelete', 'minSelect', 'maxSelect'], json: ['maxSize'], password: ['min', 'max', 'cost', 'pattern'], autodate: ['onCreate', 'onUpdate'] }[type] ?? [];
  const good = { min: [0, 1, 5], max: [10, 0, 3], pattern: ['^[a-z]+$', '', '(', '[a-z]{3}'], autogeneratePattern: ['[a-z]{5}', '', '[a', '\\d{4}'], primaryKey: [false, true], onlyInt: [true, false], exceptDomains: [['example.com'], [], null], onlyDomains: [['example.test'], ['x y'], null], maxSize: [0, 100, 5242880, -1], convertURLs: [true], values: [['a', 'b'], ['a', 'a'], [], ['a']], maxSelect: [1, 2, 0, 99], mimeTypes: [['image/png'], [], null], thumbs: [['100x100'], ['0x50t'], ['x'], ['0x0'], null], protected: [true], collectionId: [p.collections.tags.id, 'nope', '', p.collections.docs.id, 'self'], cascadeDelete: [true, false], minSelect: [0, 1, 5], cost: [10, 3, 40, 0], onCreate: [true, false], onUpdate: [true, false] };
  if (type === 'select' && r.chance(0.9)) f.values = ['a', 'b', 'c']; if (type === 'relation' && r.chance(0.9)) f.collectionId = p.collections.tags.id; if (type === 'autodate' && r.chance(0.9)) f.onCreate = true;
  for (const o of r.some(options, 3)) f[o] = r.chance(0.12) ? r.pick(odd) : type === 'date' ? r.pick(['2024-01-01', '', 'x', '2020-01-01 00:00:00.000Z']) : r.pick(good[o]);
  if (r.chance(0.3)) f[r.pick(['required', 'hidden', 'presentable', 'system', 'help'])] = r.pick([true, false, true, 'x', 1]);
  return f;
}
function collection(r, p, name) {
  const type = r.of([10, 'base'], [3, 'auth'], [4, 'view'], [0.3, 'nope'], [0.2, '']);
  const c = { name: r.of([12, name], [1, () => r.pick(['', 'a b', '_x', 'docs', 'DOCS', 'users', '1x', 'x'.repeat(300), 'ü', 'sqlite_x', 'a-b', 'tags'])]), type };
  if (type === 'view') { c.viewQuery = view(r); if (!/^[\w. -]+$/.test(c.name)) c.name = 'u'; } // (PocketBase makes the view before it checks the name)
  else c.fields = Array.from({ length: r.int(5) }, (_, i) => oneField(r, p, i));
  if (r.chance(0.3)) for (const k of r.some(['listRule', 'viewRule', 'createRule', 'updateRule', 'deleteRule'], 3)) c[k] = r.pick([null, '', 'id != ""', '@request.auth.id != ""', 'nope = 1', 'id', '(', () => filter(r)].map((x) => (typeof x === 'function' ? x() : x)));
  if (r.chance(0.35)) c.indexes = Array.from({ length: 1 + r.int(2) }, (_, i) => r.pick([`CREATE INDEX idx_${name}_${i} ON ${name} (id)`, `CREATE UNIQUE INDEX \`idx_${name}_${i}\` ON \`${name}\` (\`a0\`, \`b1\` DESC)`, `create index if not exists "i${name}${i}" on "${name}" ("title2" collate nocase) where title2 != ''`, 'x', '', `CREATE INDEX idx_same ON ${name} (nope)`, `CREATE INDEX i ON docs (t)`, `CREATE INDEX [idx_${name}_x] ON [${name}] (lower(a0))`, `DROP TABLE docs`]));
  if (r.chance(0.08)) c.id = r.pick(['customid0000001', 'x', p.collections.docs.id, 'a b', '']);
  if (r.chance(0.05)) c[r.pick(['system', 'created', 'nope', 'options', 'schema', 'fields', 'indexes', 'viewQuery'])] = r.pick(odd);
  return c;
}
export const view = (r) => {
  const cols = r.some(['id', 't', 'n', 'n as total', 'docs.t', 'j', 'r1', 'r2', 's2', 'f1', 'created', 'count(id) as cnt', 'max(n) as mx', 'sum(n)', "'x' as lit", '5 as num', 'cast(n as text) as ct', 'cast(t as int) as ci', 'cast(b as bool) as cb', '(n + 1) as plus', 'json_extract(j, "$.a") as ja', 'd as when_', 'g', 'own', 'coalesce(t, "") as co', 'case when n > 1 then t else null end as ca', '*', 'docs.*', 'nope', 'lower(t) as "Lower T"', 'avg(n) as `av`', 'total(n) as [tt]', 'pw', 'hid', 'rowid as rr'], 5);
  const id = r.of([10, 'id'], [2, '(row_number() over()) as id'], [1, "'a' || id as id"], [1, ''], [1, 'docs.id'], [1, 'max(id) as id'], [1, 'r1 as id'], [0.5, 'distinct id']);
  const from = r.of([10, 'docs'], [2, 'docs d'], [2, 'tags'], [2, 'docs left join tags on tags.id = docs.r1'], [1, 'docs, tags'], [1, '(select * from docs) as docs'], [0.5, 'nope'], [0.5, 'docs inner join tags t2 on t2.id = docs.r1']);
  return `${r.pick(['SELECT', 'select', ' Select', 'select\n'])} ${[id, ...cols].filter(Boolean).join(r.pick([', ', ',', ',\n']))} ${r.pick(['FROM', 'from'])} ${from}${r.pick(['', '', ' where n > 0', ' group by id', ' order by n', ' limit 5', ';', ' -- x', ' where t like "%a%"', ' union select id from tags'])}`;
};
export async function step(p, r, i) {
  const name = `c${i}`;
  const cut = (x) => x; // the whole collection as it is answered
  const act = r.of([10, 'create'], [6, p.own.length ? 'patch' : 'create'], [1.5, 'import'], [1, 'view'], [0.7, 'list'], [1.5, p.own.length ? 'records' : 'create'], [1, p.own.length ? 'delete' : 'create'], [0.4, 'truncate']);
  const forget = async (names) => { for (const n of names) { await p.send({ method: 'DELETE', path: `/api/collections/${n}`, as: 'su' }, { check: false }); p.own = p.own.filter((o) => o !== n); } };
  if (act === 'create') {
    const x = await p.send({ method: 'POST', path: '/api/collections', as: 'su', body: collection(r, p, name) }, { normal: cut });
    if (x.pb.status < 300 && x.sb.status < 300) p.own.push(name); else if (x.pb.status !== x.sb.status) await forget([name]);
    if (p.own.length > 12) await forget([r.pick(p.own)]);
  } else if (act === 'patch') {
    const n = r.pick(p.own), now = await p.send({ path: `/api/collections/${n}`, as: 'su' });
    let c; try { c = JSON.parse(now.pb.text); } catch { return forget([n]); }
    const body = {}, other = collection(r, p, n);
    for (const k of r.some(['fields', 'listRule', 'name', 'indexes', 'viewQuery', 'type', 'createRule'], 3)) if (other[k] !== undefined) body[k] = other[k];
    if (Array.isArray(body.fields) && c.fields) { const kept = c.fields.filter((f) => f.system || r.chance(0.8)); body.fields = [...kept.map((f) => (!f.system && r.chance(0.3) ? { ...f, name: r.chance(0.5) ? f.name + 'x' : f.name, ...(r.chance(0.3) && { type: r.pick(types) }), ...(f.type === 'select' && r.chance(0.5) && { maxSelect: r.pick([1, 2]) }) } : f)), ...body.fields.map((f, k) => ({ ...f, name: f.name ? `n${i}${k}` : '' }))]; }
    // a view's fields have random ids, others on each server
    const ids = new Map((JSON.parse(now.sb.text).fields ?? []).map((f, k) => [c.fields?.[k]?.id, f.id]).filter(([id]) => /^_clone_/.test(id)));
    const sent = (s) => (s.kind === 'pb' || !ids.size ? body : JSON.parse(JSON.stringify(body).replace(/_clone_\w{4}/g, (id) => ids.get(id) ?? id)));
    const sameIds = now.same; // made-up field ids are the same on both, because they come from the name and type
    const x = await p.send({ method: 'PATCH', path: `/api/collections/${n}`, as: 'su', body: sent }, { check: sameIds, note: `PATCH ${n} (${c.type}) ${JSON.stringify(body)}` });
    if (x.pb.status !== x.sb.status || !x.same) await forget([n, ...(typeof body.name === 'string' && body.name ? [body.name] : [])]); else if (x.pb.status < 300 && body.name) { p.own = p.own.map((o) => (o === n ? body.name : o)); }
  } else if (act === 'import') {
    const list = Array.from({ length: 1 + r.int(3) }, (_, k) => ({ id: `imported${String(i).padStart(5, '0')}${String(k).padStart(2, '0')}`, ...collection(r, p, `${name}i${k}`) }));
    const x = await p.send({ method: 'PUT', path: '/api/collections/import', as: 'su', body: { collections: r.chance(0.95) ? list : r.pick([null, [], 'x', {}]), deleteMissing: false } });
    // PocketBase goes on with the collections of an import that failed until the next save; SmrutiBase reads them again
    if (x.pb.status >= 400) await p.send({ method: 'PATCH', path: '/api/collections/users', as: 'su', body: {} }, { check: false });
    if (x.pb.status < 300 || x.sb.status < 300) await forget(list.map((c) => c.name));
  } else if (act === 'view') await p.send({ path: `/api/collections/${r.pick([...p.own, 'nope', 'docs', '_superusers', 'users'])}`, as: 'su' });
  else if (act === 'list') await p.send({ path: `/api/collections?${r.pick(['', "filter=type='base'", 'sort=-name', 'sort=type,name', 'filter=system=true', "filter=name~'c'%26%26type!='view'", 'filter=nope=1', 'fields=name', 'perPage=2&page=2', 'sort=nope', 'filter=created>1'])}`, as: 'su' }, { normal: sorted });
  else if (act === 'records') await p.send({ path: `/api/collections/${r.pick(p.own)}/records?perPage=5`, as: 'su' });
  else if (act === 'truncate') await p.send({ method: 'DELETE', path: `/api/collections/${r.pick([...p.own, 'nope'])}/truncate`, as: 'su' });
  else { const n = r.pick(p.own); await p.send({ method: 'DELETE', path: `/api/collections/${n}`, as: 'su' }); p.own = p.own.filter((o) => o !== n); }
}
