// Probe: editing collections through the collections API (B13): PATCH with the whole field list (renamed, removed
// and retyped fields), collection renames and the views that use them, and PocketBase's collection validator: the
// field checks (duplicates, names, each type's settings), the system field and index checks, id and system flag
// changes, and bodies Go can't decode. Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/collections-edit-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)?.replace(/"[a-z0-9]{15}"/g, '"<id>"').replace(/"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z"/g, '"<date>"').replace(/ex\.: \\"[^\\]*\\"/g, 'ex.: <value>');
let seq = 0;
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(e.status === undefined ? `${label}: throws ${e.message}` : `${label}: error ${e.status} ${norm(e.response?.message)} ${norm(e.response?.data)}`); }
  };
  const fieldsOf = async (name) => (await su.collections.getOne(name)).fields.map((f) => `${f.name}:${f.type}`).join(',');
  const raw = async (method, path, body) => {
    const r = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', authorization: su.authStore.token }, body: typeof body === 'string' ? body : JSON.stringify(body) });
    return { status: r.status, body: await r.json().catch(() => null) };
  };

  // ---- 1. PATCH with the whole field list ----
  console.log('== 1. fields list');
  const c = await su.collections.create({
    name: 'edit_posts', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'title', type: 'text' }, { name: 'body', type: 'editor' }, { name: 'score', type: 'number' }, { name: 'tags', type: 'select', values: ['a', 'b'], maxSelect: 2 }],
    indexes: ['CREATE INDEX idx_edit_title ON edit_posts (title)'],
  });
  await su.collection('edit_posts').create({ title: 'Hello', body: '<p>x</p>', score: 5, tags: ['a'] });
  const f = Object.fromEntries(c.fields.map((x) => [x.name, x]));
  await show('rename title, index unchanged', () => su.collections.update('edit_posts', { fields: [f.id, { ...f.title, name: 'heading' }, f.body, f.score, f.tags] }));
  await show('rename title with the index', async () => {
    const r = await su.collections.update('edit_posts', { fields: [f.id, { ...f.title, name: 'heading' }, f.body, f.score, f.tags], indexes: ['CREATE INDEX idx_edit_title ON edit_posts (heading)'] });
    return { fields: r.fields.map((x) => x.name), indexes: r.indexes, records: (await su.collection('edit_posts').getFullList()).map((x) => [x.heading, x.title]) };
  });
  await show('remove body', async () => {
    const r = await su.collections.update('edit_posts', { fields: (await su.collections.getOne('edit_posts')).fields.filter((x) => x.name !== 'body') });
    return { fields: r.fields.map((x) => x.name), record: Object.keys((await su.collection('edit_posts').getFullList())[0]).sort() };
  });
  await show('remove a field the index uses', () => su.collections.update('edit_posts', { fields: [{ name: 'score', type: 'number' }] }));
  await show('field list without ids', async () => (await su.collections.update('edit_posts', { fields: [{ name: 'heading', type: 'text' }, { name: 'score', type: 'number' }, { name: 'tags', type: 'select', values: ['a', 'b'], maxSelect: 2 }] })).fields.map((x) => `${x.name}:${x.system}:${x.id}`));
  await show('after it', async () => ({ fields: await fieldsOf('edit_posts'), records: (await su.collection('edit_posts').getFullList()).map((x) => [x.heading, x.score, x.tags]) }));
  await show('new field added', async () => (await su.collections.update('edit_posts', { fields: [...(await su.collections.getOne('edit_posts')).fields, { name: 'extra', type: 'bool' }] })).fields.map((x) => x.name));
  await show('retype extra', async () => {
    const cur = await su.collections.getOne('edit_posts');
    return su.collections.update('edit_posts', { fields: cur.fields.map((x) => (x.name === 'extra' ? { ...x, type: 'text' } : x)) });
  });
  await show('retype by name without id', async () => {
    const cur = await su.collections.getOne('edit_posts');
    return su.collections.update('edit_posts', { fields: cur.fields.map((x) => (x.name === 'extra' ? { name: 'extra', type: 'text' } : x)) });
  });
  await show('fields not sent keep', async () => (await su.collections.update('edit_posts', { listRule: null })).fields.map((x) => x.name));
  await show('single to multiple', async () => {
    const cur = await su.collections.getOne('edit_posts');
    await su.collections.update('edit_posts', { fields: [...cur.fields, { name: 'one', type: 'select', values: ['x', 'y'], maxSelect: 1 }] });
    const rec = (await su.collection('edit_posts').getFullList())[0];
    await su.collection('edit_posts').update(rec.id, { one: 'x' });
    const now = await su.collections.getOne('edit_posts');
    await su.collections.update('edit_posts', { fields: now.fields.map((x) => (x.name === 'one' ? { ...x, maxSelect: 2 } : x)) });
    const many = (await su.collection('edit_posts').getOne(rec.id)).one;
    const back = await su.collections.getOne('edit_posts');
    await su.collections.update('edit_posts', { fields: back.fields.map((x) => (x.name === 'one' ? { ...x, maxSelect: 1 } : x)) });
    return [many, (await su.collection('edit_posts').getOne(rec.id)).one];
  });

  // ---- 2. collection renames ----
  console.log('== 2. renames');
  await show('create view', async () => (await su.collections.create({ name: 'edit_view', type: 'view', listRule: '', viewQuery: 'SELECT id, heading FROM edit_posts' })).fields.map((x) => x.name));
  await show('rename collection', async () => {
    const r = await su.collections.update('edit_posts', { name: 'edit_articles' });
    return { name: r.name, indexes: r.indexes };
  });
  await show('old name', () => su.collections.getOne('edit_posts'));
  await show('records under the new name', async () => (await su.collection('edit_articles').getFullList()).map((x) => x.heading));
  await show('view after the rename', async () => ({ query: (await su.collections.getOne('edit_view')).viewQuery, rows: (await su.collection('edit_view').getFullList()).length }));
  await show('rename a field the view uses', async () => {
    const cur = await su.collections.getOne('edit_articles');
    return su.collections.update('edit_articles', { fields: cur.fields.map((x) => (x.name === 'heading' ? { ...x, name: 'headline' } : x)) });
  });
  await show('the view now', async () => ({ fields: (await su.collections.getOne('edit_view')).fields.map((x) => x.name) }));
  await show('rename to a taken name', () => su.collections.update('edit_articles', { name: 'users' }));
  await show('rename in letter case', async () => (await su.collections.update('edit_articles', { name: 'Edit_Articles' })).name);
  await show('view on score', async () => (await su.collections.create({ name: 'edit_view2', type: 'view', listRule: '', viewQuery: 'SELECT id, score FROM Edit_Articles' })).fields.map((x) => `${x.name}:${x.type}`));
  await show('rename score, which a view uses', async () => {
    const cur = await su.collections.getOne('Edit_Articles');
    return (await su.collections.update('Edit_Articles', { fields: cur.fields.map((x) => (x.name === 'score' ? { ...x, name: 'points' } : x)) })).fields.map((x) => x.name);
  });
  await show('the second view now', async () => ({ fields: (await su.collections.getOne('edit_view2')).fields.map((x) => x.name), rows: (await su.collection('edit_view2').getFullList()).length }));
  await show('remove tags, then the view on it', async () => {
    await su.collections.create({ name: 'edit_view3', type: 'view', listRule: '', viewQuery: 'SELECT id, tags FROM Edit_Articles' });
    const cur = await su.collections.getOne('Edit_Articles');
    return (await su.collections.update('Edit_Articles', { fields: cur.fields.filter((x) => x.name !== 'tags') })).fields.map((x) => x.name);
  });
  await show('the third view now', async () => (await su.collections.getOne('edit_view3')).fields.map((x) => x.name));
  await show('rename users', async () => (await su.collections.update('users', { name: 'members' })).name);
  await show('rename _superusers', () => su.collections.update('_superusers', { name: 'admins' }));
  await show('change id', () => su.collections.update('members', { id: 'otherid' }));
  await show('change system flag', () => su.collections.update('members', { system: true }));
  await show('change type', () => su.collections.update('members', { type: 'base' }));

  // ---- 3. field checks ----
  console.log('== 3. field checks');
  const tryFields = async (label, fields, type = 'base') => show(label, () => su.collections.create({ name: 'chk_' + ++seq, type, fields }));
  await tryFields('duplicate name in another case', [{ name: 'a', type: 'text' }, { name: 'A', type: 'text' }]);
  await tryFields('duplicate id', [{ id: 'same1', name: 'a', type: 'text' }, { id: 'same1', name: 'b', type: 'text' }]);
  await tryFields('field without a name', [{ type: 'text' }]);
  await tryFields('reserved names', [{ name: 'expand', type: 'text' }, { name: 'null', type: 'bool' }, { name: 'collectionId', type: 'text' }, { name: '_rowid_', type: 'text' }]);
  await tryFields('bad names', [{ name: 'a b', type: 'text' }, { name: 'x_via_y', type: 'text' }, { name: 'é', type: 'text' }, { name: 'n'.repeat(101), type: 'text' }]);
  await tryFields('help too long', [{ name: 'a', type: 'text', help: 'h'.repeat(301) }]);
  await tryFields('relation to a missing collection', [{ name: 'r', type: 'relation', collectionId: 'missing' }]);
  await tryFields('relation by name', [{ name: 'r', type: 'relation', collectionId: 'members' }]);
  await tryFields('relation without collection', [{ name: 'r', type: 'relation' }]);
  await tryFields('relation to a view', [{ name: 'r', type: 'relation', collectionId: (await su.collections.getOne('edit_view').catch(() => ({ id: 'none' }))).id }]);
  await tryFields('relation select limits', [{ name: 'r', type: 'relation', collectionId: '_pb_users_auth_', minSelect: 3, maxSelect: 2 }, { name: 'q', type: 'relation', collectionId: '_pb_users_auth_', minSelect: -1 }]);
  await tryFields('select without values', [{ name: 's', type: 'select' }]);
  await tryFields('select maxSelect above values', [{ name: 's', type: 'select', values: ['a', 'b'], maxSelect: 3 }]);
  await tryFields('select maxSelect 0', [{ name: 's', type: 'select', values: ['a'], maxSelect: 0 }]);
  await tryFields('number min above max', [{ name: 'n', type: 'number', min: 5, max: 2 }]);
  await tryFields('number onlyInt decimals', [{ name: 'n', type: 'number', onlyInt: true, min: 1.5, max: 2.5 }]);
  await tryFields('text max below min', [{ name: 't', type: 'text', min: 5, max: 2 }, { name: 'u', type: 'text', min: -1 }]);
  await tryFields('text bad pattern', [{ name: 't', type: 'text', pattern: '(' }]);
  await tryFields('text autogenerate too long', [{ name: 't', type: 'text', max: 3, autogeneratePattern: '[a-z]{5}' }]);
  await tryFields('second primary key', [{ name: 'k', type: 'text', primaryKey: true, required: true, pattern: '^.+$' }]);
  await tryFields('password limits', [{ name: 'p', type: 'password', min: 80, max: 90, cost: 40 }, { name: 'q', type: 'password', cost: 2 }]);
  await tryFields('autodate both off', [{ name: 'd', type: 'autodate', onCreate: false, onUpdate: false }]);
  await tryFields('file limits', [{ name: 'f', type: 'file', maxSelect: -1, maxSize: -1, thumbs: ['0x0', '100x', '20x20q', '10x10t'] }]);
  await tryFields('date range', [{ name: 'd', type: 'date', min: '2021-01-01 00:00:00.000Z', max: '2020-01-01 00:00:00.000Z' }]);
  await tryFields('json and editor sizes', [{ name: 'j', type: 'json', maxSize: -1 }, { name: 'e', type: 'editor', maxSize: -2 }]);
  await tryFields('email and url domains', [{ name: 'm', type: 'email', onlyDomains: ['a.com'], exceptDomains: ['b.com'] }, { name: 'u', type: 'url', onlyDomains: ['ok.com', 'not a domain', 'x.com:80'] }]);
  await tryFields('auth reserved names', [{ name: 'passwordConfirm', type: 'text' }, { name: 'oldPassword', type: 'text' }], 'auth');
  await tryFields('auth email as text', [{ name: 'email', type: 'text' }], 'auth');
  await tryFields('auth password not hidden', [{ name: 'password', type: 'password', hidden: false }], 'auth');
  await tryFields('id field options', [{ name: 'id', type: 'text', primaryKey: true, hidden: true, required: false, pattern: '' }]);
  await tryFields('id field of another type', [{ name: 'id', type: 'number' }]);

  // ---- 4. system fields, indexes ----
  console.log('== 4. system fields and indexes');
  const members = await su.collections.getOne('members').catch(() => su.collections.getOne('users'));
  await show('remove a system field', () => su.collections.update('members', { fields: members.fields.filter((x) => x.name !== 'verified') }));
  await show('rename a system field', () => su.collections.update('members', { fields: members.fields.map((x) => (x.name === 'verified' ? { ...x, name: 'checked' } : x)) }));
  await show('remove the email index', () => su.collections.update('members', { indexes: members.indexes.filter((x) => !x.includes('email')) }));
  await show('email index changed', () => su.collections.update('members', { indexes: members.indexes.map((x) => (x.includes('email') ? 'CREATE UNIQUE INDEX idx_mail ON members (email COLLATE NOCASE)' : x)) }));
  const tryIndexes = async (label, indexes) => show(label, () => su.collections.create({ name: 'idx_' + ++seq, type: 'base', fields: [{ name: 'a', type: 'text' }, { name: 'b', type: 'text' }], indexes }));
  await tryIndexes('invalid index', ['CREATE INDEX nope']);
  await tryIndexes('duplicate index name', ['CREATE INDEX idx_same ON x (a)', 'CREATE INDEX IDX_SAME ON x (b)']);
  await tryIndexes('duplicate definition', ['CREATE INDEX idx_one ON x (a)', 'CREATE INDEX idx_two ON x (a)']);
  await tryIndexes('index name of another collection', ['CREATE INDEX idx_edit_title ON x (a)']);
  await tryIndexes('index on a missing column', ['CREATE INDEX idx_missing ON x (nope)']);

  // ---- 5. bodies Go can't decode ----
  console.log('== 5. decoding');
  for (const [label, body] of [
    ['date min number', { name: 'dec1', type: 'base', fields: [{ name: 'd', type: 'date', min: 5 }] }],
    ['editor convertURLs text', { name: 'dec2', type: 'base', fields: [{ name: 'e', type: 'editor', convertURLs: 'yes' }] }],
    ['text min decimal', { name: 'dec3', type: 'base', fields: [{ name: 't', type: 'text', min: 1.5 }] }],
    ['select values text', { name: 'dec4', type: 'base', fields: [{ name: 's', type: 'select', values: 'a' }] }],
    ['field without type', { name: 'dec5', type: 'base', fields: [{ name: 'x' }] }],
    ['number min text', { name: 'dec6', type: 'base', fields: [{ name: 'n', type: 'number', min: '5' }] }],
  ]) {
    await show(label, async () => {
      const r = await raw('POST', '/api/collections', body);
      return { status: r.status, message: r.body?.message, data: r.body?.data };
    });
  }
  await show('patch fields not a list', async () => {
    const r = await raw('PATCH', '/api/collections/members', { fields: { name: 'x', type: 'text' } });
    return { status: r.status, message: r.body?.message };
  });
} finally {
  await srv.stop();
}
