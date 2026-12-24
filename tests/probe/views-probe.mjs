// Probe: view collections (B4) - field inference from the query, validation errors, records list/view with rules,
// filters, sort, expand and fields, read-only records, files served through a view, dependencies between views and
// their source collections. Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/views-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)
  ?.replace(/"(?!fixed)[a-z0-9]{15}"/g, '"<id>"')
  .replace(/pbc_\d+/g, '<colid>')
  .replace(/_clone_[A-Za-z0-9]{4}/g, '_clone_<r>')
  .replace(/_temp_[A-Za-z0-9]{6}/g, '_temp_<r>')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>')
  .replace(/_[a-zA-Z0-9]{10}\.(txt)/g, '_<rand>.$1');
const fid = (s) => ('fixed' + s).padEnd(15, '0').slice(0, 15);
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response)}`); }
  };
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  const text = (name, extra = {}) => ({ name, type: 'text', ...extra });

  const authors = await su.collections.create({ name: 'vauthors', type: 'base', ...open, fields: [text('name', { max: 50 })] });
  const posts = await su.collections.create({
    name: 'vposts', type: 'base', ...open,
    fields: [text('title', { required: true }), { name: 'author', type: 'relation', collectionId: authors.id, maxSelect: 1 },
      { name: 'n', type: 'number', min: 0 }, { name: 'published', type: 'bool' }, text('secret', { hidden: true }),
      { name: 'doc', type: 'file', maxSelect: 1, maxSize: 1000 }, { name: 'tags', type: 'select', maxSelect: 2, values: ['x', 'y'] },
      { name: 'created', type: 'autodate', onCreate: true }],
  });
  await su.collection('vauthors').create({ id: fid('ann'), name: 'Ann' });
  await su.collection('vauthors').create({ id: fid('ben'), name: 'Ben' });
  await su.collection('vposts').create({ id: fid('p1'), title: 'first', author: fid('ann'), n: 1, published: true, secret: 's1', tags: ['x'] });
  await su.collection('vposts').create({ id: fid('p2'), title: 'second', author: fid('ann'), n: 2, published: false, secret: 's2' });
  await su.collection('vposts').create({ id: fid('p3'), title: 'third', author: fid('ben'), n: 5, published: true, secret: 's3', tags: ['x', 'y'] });
  const fd = new FormData();
  fd.append('doc', new Blob(['hello view'], { type: 'text/plain' }), 'note.txt');
  await su.collection('vposts').update(fid('p1'), fd);

  const fieldsOf = (c) => c.fields.map((f) => { const { id, ...rest } = f; return { id, ...rest }; });
  const view = (label, name, viewQuery, extra = {}) =>
    show(label, async () => { const c = await su.collections.create({ name, type: 'view', viewQuery, ...extra }); return { ...c, fields: fieldsOf(c) }; });

  // ---- field inference ----
  await view('simple', 'vsimple', 'SELECT id, title, n, published, author, doc, tags, created FROM vposts', { listRule: '', viewRule: '' });
  await view('aliases and join', 'vjoin', 'SELECT p.id, p.title AS t, a.name AS author_name, a.id AS author_ref FROM vposts p LEFT JOIN vauthors a ON a.id = p.author', { listRule: '' });
  await view('aggregates', 'vagg', 'SELECT a.id, a.name, COUNT(p.id) AS total, TOTAL(p.n) AS sum_n, SUM(p.n) as s, MAX(p.n) max_n FROM vauthors a LEFT JOIN vposts p ON p.author = a.id GROUP BY a.id', { listRule: 'total > 1', viewRule: '' });
  await view('casts', 'vcasts', 'SELECT id, CAST(n AS INTEGER) AS ni, CAST(n AS REAL) AS nr, CAST(title AS TEXT) AS tt, cast(published as boolean) as pb, CAST( n as Numeric ) as nn, CAST(n AS BLOB) AS nb FROM vposts');
  await view('expressions (spaces)', 'verr', "SELECT id, title || '!' AS shout FROM vposts");
  await view('expressions', 'vexpr', "SELECT id, (title || '!') AS shout, (n * 2) AS dbl, 'const' AS c, NULL AS nothing, '[1,2]' AS arr, 'x1' AS word, 1.5e6 AS big, 0.00001 AS small FROM vposts");
  await view('row_number id', 'vrownum', 'SELECT (ROW_NUMBER() OVER()) AS id, title FROM vposts');
  await view('number id', 'vnumid', 'SELECT n AS id, title FROM vposts');
  await view('quoted and comments', 'vquoted', 'SELECT `id`, /* comment */ "title", [n] FROM `vposts` -- trailing comment');
  await view('where order limit', 'vwhere', 'SELECT id, title FROM vposts WHERE n > 1 ORDER BY n DESC LIMIT 2;');
  await view('distinct and case', 'vdistinct', 'select distinct ID, Title from VPOSTS');
  await view('hidden source field', 'vhidden', 'SELECT id, secret, title FROM vposts', { listRule: '', viewRule: '' });
  await view('subquery', 'vsub', 'SELECT id, (SELECT COUNT(*) FROM vposts p WHERE p.author = vauthors.id) AS cnt FROM vauthors');
  await view('view on view', 'vview2', 'SELECT id, t, author_ref FROM vjoin', { listRule: '' });
  await view('with cte', 'vcte', 'WITH x AS (SELECT id, title FROM vposts) SELECT id, title FROM x');
  await view('union', 'vunion', 'SELECT id, name AS label FROM vauthors UNION ALL SELECT id, title FROM vposts');

  // ---- validation errors ----
  await view('missing id', 'verr', 'SELECT title FROM vposts');
  await view('wildcard', 'verr', 'SELECT * FROM vposts');
  await view('table wildcard', 'verr', 'SELECT p.* FROM vposts p');
  await view('multiple statements', 'verr', 'SELECT id FROM vposts; SELECT id FROM vauthors');
  await view('syntax error', 'verr', 'SELEC id FROM vposts');
  await view('unknown table', 'verr', 'SELECT id FROM nope');
  await view('unknown column', 'verr', 'SELECT id, nope FROM vposts');
  await view('non-unique ids', 'verr', 'SELECT a.id FROM vposts p, vauthors a');
  await view('empty ids', 'verr', "SELECT '' AS id FROM vposts");
  await view('empty query', 'verr', '');
  await view('no query', 'verr', undefined);
  await view('delete statement', 'verr', 'DELETE FROM vposts');
  await view('unbalanced', 'verr', 'SELECT id, (title FROM vposts');
  await view('rules on view', 'verr', 'SELECT id FROM vposts', { createRule: '', updateRule: '', deleteRule: '' });
  await view('indexes on view', 'verr', 'SELECT id FROM vposts', { indexes: ['CREATE INDEX idx_x ON verr (id)'] });
  await view('bad list rule', 'verr', 'SELECT id, title FROM vposts', { listRule: 'nope = 1' });
  await view('duplicate column', 'verr', 'SELECT id, title, title FROM vposts');
  await view('very long error', 'verr', 'SELECT id, ' + Array.from({ length: 80 }, (_, i) => `nope${i}`).join(', ') + ' FROM vposts');
  await view('explicit fields ignored', 'vfields', 'SELECT id, title FROM vposts', { fields: [{ name: 'extra', type: 'text' }] });
  await show('list collections (views)', async () => (await su.collections.getFullList({ filter: 'type = "view"', sort: 'name' })).map((c) => c.name));

  // ---- records ----
  const ids = (l) => l.items.map((x) => x.id.replace(/^fixed/, '').replace(/0+$/, '')).join(',') + ` (${l.totalItems})`;
  await show('list simple', () => su.collection('vsimple').getList(1, 50, { sort: 'id' }));
  await show('list join filter+sort', () => su.collection('vjoin').getList(1, 50, { filter: 'author_name = "Ann"', sort: '-t' }).then(ids));
  await show('list join expand', () => su.collection('vjoin').getList(1, 50, { sort: 'id', expand: 'author_ref', fields: 'id,t,expand.author_ref.name' }));
  await show('list agg (rule total > 1, guest)', () => guest.collection('vagg').getList(1, 50, { sort: 'id' }));
  await show('list agg skipTotal', () => su.collection('vagg').getList(1, 1, { sort: 'id', skipTotal: true }).then((l) => [l.totalItems, l.totalPages, l.items.length]));
  await show('view agg one', () => guest.collection('vagg').getOne(fid('ben')));
  await show('list casts', () => su.collection('vcasts').getList(1, 1, { sort: 'id' }).then((l) => l.items[0]));
  await show('list expr', () => su.collection('vexpr').getList(1, 1, { sort: 'id' }).then((l) => l.items[0]));
  await show('list rownum', () => su.collection('vrownum').getList(1, 50, { sort: 'id' }).then((l) => l.items.map((x) => [x.id, x.title])));
  await show('list numid', () => su.collection('vnumid').getList(1, 50, { sort: 'id' }).then((l) => l.items.map((x) => [x.id, x.title])));
  await show('view numid one', () => su.collection('vnumid').getOne('5'));
  await show('list hidden (guest)', () => guest.collection('vhidden').getList(1, 50, { sort: 'id' }).then((l) => l.items));
  await show('list hidden (superuser)', () => su.collection('vhidden').getList(1, 50, { sort: 'id' }).then((l) => l.items.map((x) => x.secret)));
  await show('guest filter hidden', () => guest.collection('vhidden').getList(1, 50, { filter: 'secret = "s1"' }));
  await show('list view on view', () => su.collection('vview2').getList(1, 50, { sort: 'id', expand: 'author_ref' }).then((l) => l.items.map((x) => [x.t, x.expand?.author_ref?.name])));
  await show('list null rule (guest)', () => guest.collection('vcasts').getList(1, 50));
  await show('sort @rowid on view', () => su.collection('vsimple').getList(1, 50, { sort: '@rowid' }).then(ids));
  await show('sort @random on view', () => su.collection('vsimple').getList(1, 50, { sort: '@random' }).then((l) => l.totalItems));
  await show('filter on view json field', () => su.collection('vexpr').getList(1, 50, { filter: 'dbl > 3', sort: 'id' }).then(ids));
  await show('back-relation to view', () => su.collection('vauthors').getList(1, 50, { filter: 'vjoin_via_author_ref.t ?~ "fir"', sort: 'id' }).then(ids));
  await show('@collection view', () => su.collection('vposts').getList(1, 50, { filter: '@collection.vagg.total ?> 1 && @collection.vagg.id ?= author', sort: 'id' }).then(ids));
  await show('expand to view (base relation)', () => su.collection('vposts').getOne(fid('p1'), { expand: 'author' }).then((r) => r.expand.author.name));
  await show('create on view', () => su.collection('vsimple').create({ title: 'x' }));
  await show('update on view', () => su.collection('vsimple').update(fid('p1'), { title: 'x' }));
  await show('delete on view', () => su.collection('vsimple').delete(fid('p1')));
  await show('batch on view', async () => { await su.settings.update({ batch: { enabled: true } }); const b = su.createBatch(); b.collection('vsimple').create({ title: 'x' }); return b.send(); });
  await show('auth-with-password on view', () => su.collection('vsimple').authWithPassword('a', 'b'));
  await show('file through view', async () => {
    const r = await su.collection('vsimple').getOne(fid('p1'));
    const res = await fetch(su.files.getURL(r, r.doc));
    return [res.status, res.headers.get('content-type'), await res.text()];
  });
  await show('missing file through view', async () => (await fetch(srv.url + `/api/files/vsimple/${fid('p1')}/nope.txt`)).status);

  // ---- updates and dependencies ----
  await show('update view query', async () => { const c = await su.collections.update('vexpr', { viewQuery: 'SELECT id, n FROM vposts' }); return fieldsOf(c).map((f) => f.name); });
  await show('update view rules', async () => (await su.collections.update('vexpr', { listRule: 'n > 1' })).listRule);
  await show('list updated view', () => guest.collection('vexpr').getList(1, 50, { sort: 'id' }).then(ids));
  await show('update view bad query', () => su.collections.update('vexpr', { viewQuery: 'SELECT title FROM vposts' }));
  await show('update view create rule', () => su.collections.update('vexpr', { createRule: '' }));
  await show('view type change', () => su.collections.update('vexpr', { type: 'base' }));
  await show('base to view change', () => su.collections.update('vauthors', { type: 'view' }));
  await show('add field to base used by view', async () => {
    await su.collections.update('vposts', { fields: [...(await su.collections.getOne('vposts')).fields, text('extra')] });
    return fieldsOf(await su.collections.getOne('vsimple')).map((f) => f.name);
  });
  await show('change field option used by view', async () => {
    const c = await su.collections.getOne('vauthors');
    c.fields.find((x) => x.name === 'name').max = 80;
    await su.collections.update('vauthors', { fields: c.fields });
    return fieldsOf(await su.collections.getOne('vjoin')).find((f) => f.name === 'author_name').max;
  });
  await show('delete base used by view', () => su.collections.delete('vposts'));
  await show('delete view', () => su.collections.delete('vsimple'));
  await show('delete view used by view', () => su.collections.delete('vjoin'));
  await show('get view', async () => { const c = await su.collections.getOne('vagg'); return { ...c, fields: fieldsOf(c) }; });
} finally {
  await srv.stop();
}
