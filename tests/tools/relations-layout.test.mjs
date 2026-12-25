// The layout of the admin UI's relations diagram (src/admin-ui/src/app/relations-layout.ts): whatever the collections, no
// two tables overlap, everything is inside the picture, and each relation has a line from its field to the id it holds.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { HEAD_HEIGHT, relationsDiagram, ROW_HEIGHT, TABLE_WIDTH } from '../../src/admin-ui/src/app/relations-layout.ts';

/** `{ posts: 'title author>users tags>>tags' }`: `>` points to one record, `>>` to many. */
const make = (schema, system = []) => Object.entries(schema).map(([name, fields]) => ({
  id: `id_${name}`, name, type: 'base', system: system.includes(name),
  fields: [{ name: 'id', type: 'text' }, ...fields.split(' ').filter(Boolean).map((f) => {
    const [field, to] = f.split(/>+/);
    return to ? { name: field, type: 'relation', collectionId: `id_${to}`, maxSelect: f.includes('>>') ? 5 : 1 } : { name: field, type: 'text' };
  })],
}));
const all = { system: true, allFields: true };
const table = (d, name) => d.tables.find((t) => t.name === name);

/** What must hold for every picture. */
function check(collections, options = all) {
  const d = relationsDiagram(collections, options);
  for (const t of d.tables) {
    assert.ok(t.x >= 0 && t.y >= 0 && t.x + TABLE_WIDTH <= d.width && t.y + t.height <= d.height, `${t.name} is outside`);
    assert.equal(t.height, HEAD_HEIGHT + t.fields.length * ROW_HEIGHT);
  }
  for (const [i, a] of d.tables.entries()) {
    for (const b of d.tables.slice(i + 1)) {
      assert.ok(a.x + TABLE_WIDTH <= b.x || b.x + TABLE_WIDTH <= a.x || a.y + a.height <= b.y || b.y + b.height <= a.y, `${a.name} and ${b.name} overlap`);
    }
  }
  const shown = new Set(d.tables.map((t) => t.id));
  const relations = collections.flatMap((c) => c.fields.filter((f) => f.type === 'relation' && shown.has(c.id) && shown.has(f.collectionId)).map((f) => `${c.id}.${f.name} ${f.collectionId}`));
  assert.deepEqual(d.lines.map((l) => `${l.from}.${l.field} ${l.to}`).sort(), relations.sort());
  for (const l of d.lines) {
    const from = d.tables.find((t) => t.id === l.from), to = d.tables.find((t) => t.id === l.to);
    const [x1, y1, , , , , x2, y2] = l.path.match(/-?[\d.]+/g).map(Number);
    const row = (t, name) => t.y + HEAD_HEIGHT + (t.fields.findIndex((f) => f.name === name) + .5) * ROW_HEIGHT;
    assert.ok(x1 === from.x || x1 === from.x + TABLE_WIDTH, `${l.field} starts at the side of ${from.name}`);
    assert.ok(x2 === to.x || x2 === to.x + TABLE_WIDTH, `${l.field} ends at the side of ${to.name}`);
    assert.equal(y1, row(from, l.field));
    assert.equal(y2, row(to, 'id'));
    for (const v of l.path.match(/-?[\d.]+/g).map(Number)) assert.ok(v >= 0 && v <= Math.max(d.width, d.height), `${l.path} leaves the picture`);
  }
  return d;
}

test('no collections, one, and one that points to itself', () => {
  assert.deepEqual(check([]).tables, []);
  assert.equal(check(make({ notes: 'title' })).lines.length, 0);
  assert.equal(check(make({ pages: 'title parent>pages' })).lines.length, 1);
});

test('the arrows run to the right: a collection stands left of the ones it points to', () => {
  const d = check(make({ users: 'name', posts: 'title author>users', comments: 'text post>posts author>users', likes: 'post>posts user>users' }));
  const x = (name) => table(d, name).x;
  assert.ok(x('comments') < x('posts') && x('likes') < x('posts') && x('posts') < x('users'));
});

test('circles of relations end', () => {
  const d = check(make({ a: 'b>b', b: 'c>c', c: 'a>a b>b', users: 'team>teams', teams: 'owner>users members>>users' }));
  assert.equal(d.lines.length, 7);
});

test('tables without a relation stand below the ones that have one', () => {
  const d = check(make({ apart: 'x', beside: 'y', posts: 'author>users', users: 'name' }));
  assert.ok(Math.min(table(d, 'apart').y, table(d, 'beside').y) >= Math.max(...['posts', 'users'].map((n) => table(d, n).y + table(d, n).height)));
});

test('system collections and other fields can be left out; a relation still names a collection that is not shown', () => {
  const collections = make({ notes: 'title owner>_admins next>notes', _admins: 'email' }, ['_admins']);
  const d = check(collections, { system: false, allFields: false });
  assert.deepEqual(d.tables.map((t) => t.name), ['notes']);
  assert.deepEqual(d.tables[0].fields.map((f) => [f.name, f.to]), [['id', undefined], ['owner', '_admins'], ['next', 'notes']]);
  assert.equal(d.lines.length, 1);
  assert.equal(check(collections).tables.length, 2);
});

test('the order of the collections does not matter', () => {
  const collections = make({ d: 'a>a b>b', c: 'a>a', b: 'a>a', a: 'x', e: 'y' });
  const place = (d) => Object.fromEntries(d.tables.map((t) => [t.name, [t.x, t.y]]));
  assert.deepEqual(place(check(collections)), place(check([...collections].reverse())));
});

test('300 collections: nothing overlaps, no column is endless, and it is quick', () => {
  let seed = 7;
  const random = (n) => (seed = (seed * 48271) % 2147483647) % n;
  const schema = { users: 'name' };
  for (let i = 0; i < 299; i++) {
    const fields = Array.from({ length: random(15) }, (_, k) => `f${k}`);
    if (i % 4) fields.push(`owner>users`);
    for (let k = random(3); k > 0 && i; k--) fields.push(`r${k}>c${random(i)}`);
    schema[`c${i}`] = fields.join(' ');
  }
  const collections = make(schema), started = performance.now();
  relationsDiagram(collections, all);
  const took = performance.now() - started;
  const d = check(collections);
  assert.ok(d.height < 6 * d.width && d.width < 6 * d.height, `${d.width} x ${d.height}`);
  assert.ok(took < 2000, `it took ${Math.round(took)} ms`);
});
