// Probe: collection names in another letter case (B21). PocketBase finds a collection by its id, or by its name ignoring
// case (FindCollectionByNameOrId, FindCachedCollectionByNameOrId), so "POSTS" reaches "posts" on every route that
// takes a collection, in @collection filters and rules, and in "_via_" expands. Prints one line per case; run it with
// pb and sb and diff the outputs.
// Usage: node tests/probe/collection-case-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const conns = [];
let ids = {};
const mask = (s) => {
  for (const [k, v] of Object.entries(ids)) s = s.split(v).join(`<${k}>`);
  return s.replace(/"(created|updated)":"[^"]*"/g, '"$1":"<date>"').replace(/"token":"[^"]*"/g, '"token":"<token>"')
    .replace(/[a-z0-9_]+_[a-z0-9]{10}\.txt/g, '<file>.txt').replace(/pbc_\d+/g, '<pbc>');
};
const line = (label, value) => console.log(`${mask(label)}: ${mask(typeof value === 'string' ? value : JSON.stringify(value))}`);

const api = async (method, path, body, token) => {
  const h = {};
  if (token) h.authorization = token;
  let payload;
  if (body instanceof FormData) payload = body;
  else if (body !== undefined) { h['content-type'] = 'application/json'; payload = JSON.stringify(body); }
  const res = await fetch(srv.url + path, { method, headers: h, body: payload });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text.length > 80 ? `${text.length} bytes` : text; }
  return { status: res.status, json };
};
const show = async (label, method, path, body, token, pick = (j) => j) => {
  const r = await api(method, path, body, token);
  line(label, `${r.status} ${JSON.stringify(r.status < 300 ? pick(r.json) : r.json)}`);
  return r;
};

// A realtime connection: its client id and a function that collects the messages that arrive within a time.
const connect = async () => {
  const ac = new AbortController();
  const res = await fetch(srv.url + '/api/realtime', { signal: ac.signal });
  const reader = res.body.getReader();
  conns.push(ac);
  let text = '';
  const pump = (async () => {
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        text += new TextDecoder().decode(value);
      }
    } catch { /* aborted */ }
  })();
  while (!text.includes('\n\n')) await new Promise((r) => setTimeout(r, 20));
  const clientId = JSON.parse(/data:(.*)/.exec(text)[1]).clientId;
  text = '';
  return {
    clientId,
    pump,
    take: async (ms) => {
      await new Promise((r) => setTimeout(r, ms));
      const events = [...text.matchAll(/event:(.*)\n/g)].map((m) => m[1]);
      text = '';
      return events;
    },
  };
};

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const posts = await api('POST', '/api/collections', {
    name: 'posts', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '',
    fields: [{ name: 'title', type: 'text' }, { name: 'f', type: 'file', maxSelect: 1, maxSize: 1000, protected: false }],
  }, su);
  ids.posts = posts.json.id;
  const comments = await api('POST', '/api/collections', {
    name: 'comments', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'post', type: 'relation', collectionId: ids.posts, maxSelect: 1 }, { name: 'body', type: 'text' }],
  }, su);
  ids.comments = comments.json.id;
  const form = new FormData();
  form.append('title', 'hello');
  form.append('f', new Blob(['data']), 'file1.txt');
  const p1 = await api('POST', '/api/collections/posts/records', form, su);
  ids.p1 = p1.json.id;
  const c1 = await api('POST', '/api/collections/comments/records', { post: ids.p1, body: 'nice' }, su);
  ids.c1 = c1.json.id;

  console.log('== 1. collections API');
  for (const name of ['posts', 'POSTS', 'Posts', 'pOsTs', 'post', 'USERS', '_SUPERUSERS', ids.posts.toUpperCase()])
    await show(`view collection ${name === ids.posts.toUpperCase() ? '<POSTS ID>' : name}`, 'GET', `/api/collections/${name}`, undefined, su, (j) => j.name);
  await show('update collection POSTS (rule)', 'PATCH', '/api/collections/POSTS', { viewRule: '' }, su, (j) => [j.name, j.viewRule]);

  console.log('== 2. records API');
  await show('list POSTS', 'GET', '/api/collections/POSTS/records', undefined, undefined, (j) => j.items.map((r) => [r.collectionName, r.title]));
  await show('view Posts/p1', 'GET', `/api/collections/Posts/records/${ids.p1}`, undefined, undefined, (j) => [j.collectionName, j.title]);
  const created = await show('create POSTS', 'POST', '/api/collections/POSTS/records', { title: 'second' }, undefined, (j) => [j.collectionName, j.title]);
  ids.p2 = created.json?.id ?? 'none';
  await show('update pOsTs/p2', 'PATCH', `/api/collections/pOsTs/records/${ids.p2}`, { title: 'second!' }, undefined, (j) => j.title);
  await show('delete POSTS/p2', 'DELETE', `/api/collections/POSTS/records/${ids.p2}`, undefined, undefined);
  await show('list posts by its id in capitals', 'GET', `/api/collections/${ids.posts.toUpperCase()}/records`, undefined, undefined, (j) => j.totalItems);
  await show('list COMMENTS expand post', 'GET', '/api/collections/COMMENTS/records?expand=post', undefined, undefined, (j) => j.items.map((r) => r.expand?.post?.title));

  console.log('== 3. auth');
  await show('create USERS', 'POST', '/api/collections/USERS/records', { email: 'u1@example.test', password: 'pass123456', passwordConfirm: 'pass123456' }, undefined, (j) => j.collectionName);
  const auth = await show('auth-with-password USERS', 'POST', '/api/collections/USERS/auth-with-password', { identity: 'u1@example.test', password: 'pass123456' }, undefined, (j) => j.record.collectionName);
  ids.u1 = auth.json?.record?.id ?? 'none';
  const userToken = auth.json?.token;
  await show('auth-methods Users', 'GET', '/api/collections/Users/auth-methods', undefined, undefined, (j) => j.password);
  await show('auth-refresh users token on USERS', 'POST', '/api/collections/USERS/auth-refresh', undefined, userToken, (j) => j.record.email);
  await show('auth-refresh users token on _superusers', 'POST', '/api/collections/_superusers/auth-refresh', undefined, userToken);
  await show('_SUPERUSERS auth-with-password', 'POST', '/api/collections/_SUPERUSERS/auth-with-password', { identity: srv.email, password: srv.password }, undefined, (j) => j.record.collectionName);
  await show('request-password-reset USERS', 'POST', '/api/collections/USERS/request-password-reset', { email: 'u1@example.test' }, undefined);

  console.log('== 4. files');
  const file = p1.json.f;
  for (const name of ['posts', 'POSTS', ids.posts.toUpperCase()]) {
    const res = await fetch(`${srv.url}/api/files/${name}/${ids.p1}/${file}`);
    line(`file via ${name === ids.posts.toUpperCase() ? '<POSTS ID>' : name}`, `${res.status} ${res.status === 200 ? await res.text() : (await res.text()).slice(0, 80)}`);
  }

  console.log('== 5. filters, rules and expand');
  for (const filter of ['@collection.POSTS.title = "hello"', '@collection.Posts.title ?= "hello"', '@collection.posts.title = "nope"', '@collection.POSTS:p.title = "hello"', '@collection.nope.title = "x"'])
    await show(`filter ${filter}`, 'GET', `/api/collections/comments/records?filter=${encodeURIComponent(filter)}`, undefined, su, (j) => j.items.length);
  for (const expand of ['comments_via_post', 'COMMENTS_via_post', 'Comments_via_post', 'comments_via_POST'])
    await show(`expand ${expand}`, 'GET', `/api/collections/posts/records/${ids.p1}?expand=${expand}`, undefined, undefined, (j) => j.expand ? Object.entries(j.expand).map(([k, v]) => [k, v.map((x) => x.body)]) : null);
  await show('rule with @collection.COMMENTS', 'PATCH', '/api/collections/posts', { listRule: '@collection.COMMENTS.post ?= id' }, su, (j) => j.listRule);
  await show('list posts with that rule', 'GET', '/api/collections/posts/records', undefined, undefined, (j) => j.items.map((r) => r.title));
  await show('rule with @collection.nope', 'PATCH', '/api/collections/posts', { listRule: '@collection.nope.id ?= id' }, su);
  await api('PATCH', '/api/collections/posts', { listRule: '' }, su);
  await show('view on POSTS', 'POST', '/api/collections', { name: 'postview', type: 'view', listRule: '', viewQuery: 'SELECT id, title FROM POSTS' }, su, (j) => j.fields.map((f) => f.name));
  await show('list postview', 'GET', '/api/collections/postview/records', undefined, undefined, (j) => j.items.map((r) => r.title));

  console.log('== 6. batch and realtime');
  await api('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 10 } }, su);
  await show('batch on POSTS', 'POST', '/api/batch', { requests: [{ method: 'POST', url: '/api/collections/POSTS/records', body: { title: 'batched' } }] }, undefined, (j) => j.map((x) => [x.status, x.body.collectionName, x.body.title]));
  for (const topic of ['posts/*', 'POSTS/*', `POSTS/${ids.p1}`, `posts/${ids.p1}`]) {
    const conn = await connect();
    const r = await api('POST', '/api/realtime', { clientId: conn.clientId, subscriptions: [topic] });
    await api('PATCH', `/api/collections/posts/records/${ids.p1}`, { title: 'hello' });
    line(`realtime ${topic}`, `${r.status} events: ${JSON.stringify(await conn.take(400))}`);
  }

  console.log('== 7. names that clash in another case');
  await show('collection with id zzcase', 'POST', '/api/collections', { id: 'zzcase', name: 'first_one', type: 'base' }, su, (j) => [j.id, j.name]);
  await show('collection named ZZCASE', 'POST', '/api/collections', { name: 'ZZCASE', type: 'base' }, su, (j) => [j.name]);
  await show('collection named Second_One', 'POST', '/api/collections', { name: 'Second_One', type: 'base' }, su, (j) => [j.name]);
  await show('collection named FIRST_ONE', 'POST', '/api/collections', { name: 'FIRST_ONE', type: 'base' }, su);
  await show('view zzcase', 'GET', '/api/collections/zzcase', undefined, su, (j) => j.name);
  await show('view ZZCASE', 'GET', '/api/collections/ZZCASE', undefined, su, (j) => j.name);
  await show('records of ZZCASE', 'GET', '/api/collections/ZZCASE/records', undefined, su, (j) => j.totalItems);
  await show('view second_one', 'GET', '/api/collections/second_one', undefined, su, (j) => j.name);
  await show('rename Second_One to SECOND_ONE', 'PATCH', '/api/collections/second_one', { name: 'SECOND_ONE' }, su, (j) => j.name);
  await show('view second_one after it', 'GET', '/api/collections/second_one', undefined, su, (j) => j.name);
  await show('delete SECOND_ONE as second_ONE', 'DELETE', '/api/collections/second_ONE', undefined, su);
  await show('delete POSTVIEW', 'DELETE', '/api/collections/POSTVIEW', undefined, su);
  await show('postview after it', 'GET', '/api/collections/postview', undefined, su);
} finally {
  for (const ac of conns) ac.abort();
  await srv.stop();
}
