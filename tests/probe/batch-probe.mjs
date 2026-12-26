// Probe: PocketBase's batch API (POST /api/batch) - settings, validation, rules, rollback, files, upsert.
// Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/batch-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { makePng, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
// Random ids, dates, collection ids and generated file names differ between runs; fixed ids start with "fixed".
const norm = (x) => JSON.stringify(x)
  ?.replace(/"(?!fixed)[a-z0-9]{15}"/g, '"<id>"')
  .replace(/pbc_\d+/g, '<colid>')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>')
  .replace(/_[a-zA-Z0-9]{10}\.(png|txt)/g, '_<rand>.$1');
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const text = (name, extra = {}) => ({ name, type: 'text', ...extra });
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  const parent = await su.collections.create({ name: 'bparent', type: 'base', ...open, fields: [text('name')] });
  await su.collections.create({
    name: 'bposts', type: 'base', ...open,
    fields: [text('title', { required: true }), { name: 'n', type: 'number' },
      { name: 'parent', type: 'relation', collectionId: parent.id, maxSelect: 1 },
      { name: 'files', type: 'file', maxSelect: 5, maxSize: 1048576 }],
  });
  await su.collections.create({ name: 'bblocked', type: 'base', fields: [text('title')] });
  await su.collections.create({ name: 'bctx', type: 'base', listRule: '', viewRule: '', createRule: '@request.context = "batch"', fields: [text('title')] });
  await su.collections.create({ name: 'bhead', type: 'base', listRule: '', createRule: '@request.headers.x_probe = "yes"', fields: [text('title')] });
  await su.collections.create({ name: 'bauth', type: 'base', listRule: '', viewRule: '', createRule: '@request.auth.id != ""', fields: [text('title')] });
  await su.collection('users').create({ email: 'probe@example.com', password: 'probe12345', passwordConfirm: 'probe12345' });
  await su.collection('bposts').create({ id: 'fixedexisting01', title: 'existing' });
  await su.collection('bposts').create({ id: 'fixeddelete0001', title: 'to delete' });

  const user = new PocketBase(srv.url);
  user.autoCancellation(false);
  await user.collection('users').authWithPassword('probe@example.com', 'probe12345');
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);

  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response)}`); }
  };
  const raw = async (label, body, { token = '', type = 'application/json' } = {}) => {
    const headers = { 'content-type': type };
    if (token) headers.authorization = token;
    let res;
    try { res = await fetch(srv.url + '/api/batch', { method: 'POST', headers, body: typeof body === 'string' ? body : JSON.stringify(body) }); }
    catch (e) { console.log(`${label}: no response (${e.cause?.code ?? e.message})`); return; }
    const t = await res.text();
    let parsed; try { parsed = JSON.parse(t); } catch { parsed = t; }
    console.log(`${label}: ${res.status} ${norm(parsed)}`);
  };
  const batch = (client, build) => { const b = client.createBatch(); build(b); return b.send(); };
  const count = async (name, filter) => (await su.collection(name).getList(1, 1, { filter })).totalItems;
  const R = (method, url, body, headers) => ({ method, url, ...(body ? { body } : {}), ...(headers ? { headers } : {}) });

  await show('disabled (guest)', () => batch(guest, (b) => b.collection('bposts').create({ title: 'x' })));
  await show('disabled (superuser)', () => batch(su, (b) => b.collection('bposts').create({ title: 'x' })));
  await show('settings batch', async () => (await su.settings.getAll()).batch);
  await show('enable with maxRequests 0', () => su.settings.update({ batch: { enabled: true, maxRequests: 0 } }).then(() => 'saved'));
  await su.settings.update({ batch: { enabled: true, maxRequests: 5, timeout: 30, maxBodySize: 0 } });

  await raw('empty object', {});
  await raw('requests null', { requests: null });
  await raw('requests empty', { requests: [] });
  await raw('requests not array', { requests: {} });
  await raw('invalid json', '{bad');
  await raw('empty body', '');
  await raw('too many', { requests: Array.from({ length: 6 }, () => R('POST', '/api/collections/bposts/records', { title: 'x' })) });
  await raw('item validation', { requests: [{}, R('GET', '/valid'), R('invalid', '/x'), R('POST', 'a'.repeat(2001)), R('post', '/api/collections/bposts/records')] });
  await raw('item body not object', { requests: [R('POST', '/api/collections/bposts/records', [1])] });
  await raw('item headers not strings', { requests: [R('POST', '/api/collections/bposts/records', { title: 'x' }, { a: 1 })] });
  await raw('key case: Requests/Method/URL', { Requests: [{ Method: 'GET', URL: '/api/health' }] });
  await raw('duplicate key', '{"requests":[],"requests":[{"method":"GET","url":"/x"}]}');
  await raw('duplicate key in item body', '{"requests":[{"method":"POST","url":"/api/collections/bposts/records","body":{"title":"a","title":"b"}}]}');
  await raw('item null', { requests: [null] });
  await raw('item method number', { requests: [{ method: 1, url: '/x' }] });
  await raw('unknown action (GET health)', { requests: [R('GET', '/api/health')] });
  await raw('unknown action (full URL)', { requests: [R('POST', srv.url + '/api/collections/bposts/records', { title: 'x' })] });
  await raw('unknown action (PUT with id)', { requests: [R('PUT', '/api/collections/bposts/records/fixedexisting01', { title: 'x' })] });
  await raw('unknown action second', { requests: [R('POST', '/api/collections/bposts/records', { title: 'ok' }), R('GET', '/api/health')] });

  await show('success: create, upsert create, upsert update, fields', () => batch(guest, (b) => {
    b.collection('bposts').create({ title: 'ok1', n: 1 });
    b.collection('bposts').create({ title: 'ok2' }, { query: { fields: 'id,title' } });
    b.collection('bposts').upsert({ title: 'upserted new' });
    b.collection('bposts').upsert({ id: 'fixedexisting01', title: 'upserted existing' }, { query: { fields: '*,id:excerpt(4,true)' } });
    b.collection('bposts').upsert({ id: 'fixednew0000001', title: 'upserted with new id' });
  }));
  await show('delete', () => batch(guest, (b) => b.collection('bposts').delete('fixeddelete0001')));
  await show('delete missing', () => batch(guest, (b) => b.collection('bposts').delete('fixeddelete0001')));
  await show('failure rolls back (index 2)', () => batch(guest, (b) => {
    b.collection('bposts').create({ title: 'rb_1' });
    b.collection('bposts').create({ title: 'rb_2' });
    b.collection('bposts').create({ title: '' });
  }));
  await show('failure rolls back: count', () => count('bposts', 'title ~ "rb_"'));
  await show('failure at index 0', () => batch(guest, (b) => {
    b.collection('bposts').create({ n: 3 });
    b.collection('bposts').create({ title: 'rb_3' });
  }));
  await show('failure: update then failing delete rolls back the update', async () => {
    const r = await batch(guest, (b) => {
      b.collection('bposts').update('fixedexisting01', { title: 'should roll back' });
      b.collection('bblocked').create({ title: 'x' });
    }).catch((e) => e.response);
    return { r, title: (await su.collection('bposts').getOne('fixedexisting01')).title };
  });
  await show('rule: null create rule (guest)', () => batch(guest, (b) => b.collection('bblocked').create({ title: 'x' })));
  await show('rule: null create rule (superuser)', () => batch(su, (b) => b.collection('bblocked').create({ title: 'x' })));
  await show('rule: update missing id', () => batch(guest, (b) => b.collection('bposts').update('nope00000000000', { title: 'x' })));
  await show('rule: missing collection', () => batch(guest, (b) => b.collection('nope').create({ title: 'x' })));
  await show('rule: auth required (guest)', () => batch(guest, (b) => b.collection('bauth').create({ title: 'x' })));
  await show('rule: auth required (user)', () => batch(user, (b) => b.collection('bauth').create({ title: 'x' })));
  await show('rule: item Authorization header is ignored', () => batch(guest, (b) => b.collection('bblocked').create({ title: 'x' }, { headers: { Authorization: su.authStore.token } })));
  await show('rule: @request.context (direct)', () => guest.collection('bctx').create({ title: 'direct' }).then(() => 'created', (e) => [e.status, e.response]));
  await show('rule: @request.context (batch)', () => batch(guest, (b) => b.collection('bctx').create({ title: 'batch' })));
  await show('rule: @request.headers from item', () => batch(guest, (b) => b.collection('bhead').create({ title: 'x' }, { headers: { 'X-Probe': 'yes' } })));
  await show('rule: @request.headers missing', () => batch(guest, (b) => b.collection('bhead').create({ title: 'x' })));
  await show('same batch: relation to and update of new records', () => batch(guest, (b) => {
    b.collection('bparent').create({ id: 'fixedparent0001', name: 'p1' });
    b.collection('bposts').create({ id: 'fixedpost000001', title: 'child', parent: 'fixedparent0001' }, { query: { expand: 'parent' } });
    b.collection('bposts').update('fixedpost000001', { title: 'child edited', 'n+': 2 });
    b.collection('bposts').delete('fixedpost000001');
  }));
  await show('expand on update', () => batch(guest, (b) => {
    b.collection('bposts').update('fixedexisting01', { parent: 'fixedparent0001' }, { query: { expand: 'parent', fields: 'id,title,expand.parent.name' } });
  }));
  await show('auth collection create', () => batch(guest, (b) => b.collection('users').create({ email: 'batch@example.com', password: 'batch12345', passwordConfirm: 'batch12345' })));
  const png = new Blob([await makePng(8, 8)], { type: 'image/png' });
  await show('files (multipart)', () => batch(guest, (b) => {
    b.collection('bposts').create({ title: 'with files', files: [new File([png], 'a.png'), new File(['hello'], 'b.txt')] });
    b.collection('bposts').create({ title: 'no files' });
    b.collection('bposts').upsert({ id: 'fixedexisting01', title: 'files added', 'files+': new File(['x'], 'c.txt') });
  }));
  await show('files: stored', async () => (await su.collection('bposts').getFullList({ filter: 'title = "with files" || id = "fixedexisting01"', sort: 'title' })).map((r) => r.files));
  await show('files: rolled back upload leaves no record', async () => {
    const r = await batch(guest, (b) => {
      b.collection('bposts').create({ title: 'files rb', files: [new File(['x'], 'd.txt')] });
      b.collection('bblocked').create({ title: 'x' });
    }).catch((e) => e.status);
    return { r, n: await count('bposts', 'title = "files rb"') };
  });
  await su.settings.update({ batch: { maxBodySize: 10 } });
  await show('body limit', () => batch(guest, (b) => b.collection('bposts').create({ title: 'too big' })));
  await su.settings.update({ batch: { maxBodySize: 0, maxRequests: 2 } });
  await show('maxRequests 2: 3 sent', () => batch(guest, (b) => { for (let i = 0; i < 3; i++) b.collection('bposts').create({ title: 'm' }); }));
  await show('records after', async () => (await su.collection('bposts').getFullList({ sort: 'title', fields: 'title,n' })));
} finally {
  await srv.stop();
}
