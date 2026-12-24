// Probe: DELETE /api/collections/{collection}/truncate and GET /api/collections/meta/scaffolds (B23). Truncate deletes
// every record of a collection through the model layer in one transaction (PocketBase's TruncateCollection): cascades,
// file clean-ups, realtime delete events, and a rollback when one delete fails. Scaffolds are the new collection of each
// type, as PocketBase's admin UI starts them. Prints one line per case; run it with pb and sb and diff the outputs.
// Usage: node tests/probe/truncate-scaffolds-probe.mjs [pb|sb]
import { logsStored, sortEntries } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const conns = [];
const ids = {};
const mask = (s) => {
  for (const [k, v] of Object.entries(ids)) s = s.split(v).join(`<${k}>`);
  return s.replace(/"(created|updated)":"[^"]+"/g, '"$1":"<date>"').replace(/"token":"[^"]*"/g, '"token":"<token>"')
    .replace(/"secret":"[^"]*"/g, '"secret":"<secret>"').replace(/[a-z0-9_]+_[a-z0-9]{10}\.txt/g, '<file>.txt')
    .replace(/pbc_\d+/g, '<pbc>');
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
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// A realtime connection subscribed to topics: the events that arrive within a time.
const listen = async (topics, token) => {
  const ac = new AbortController();
  const res = await fetch(srv.url + '/api/realtime', { signal: ac.signal });
  const reader = res.body.getReader();
  conns.push(ac);
  let text = '';
  (async () => {
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        text += new TextDecoder().decode(value);
      }
    } catch { /* aborted */ }
  })();
  while (!text.includes('\n\n')) await sleep(20);
  const clientId = JSON.parse(/data:(.*)/.exec(text)[1]).clientId;
  text = '';
  await api('POST', '/api/realtime', { clientId, subscriptions: topics }, token);
  return async (ms) => {
    await sleep(ms);
    const events = [...text.matchAll(/event:(.*)\ndata:(.*)\n/g)].map((m) => {
      const d = JSON.parse(m[2]);
      return `${m[1]} ${d.action} ${d.record?.id ?? ''}`;
    });
    text = '';
    return events.map(mask).sort();
  };
};

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  await api('POST', '/api/collections/users/records', { email: 'u1@example.test', password: 'pass123456', passwordConfirm: 'pass123456' });
  const user = (await api('POST', '/api/collections/users/auth-with-password', { identity: 'u1@example.test', password: 'pass123456' })).json.token;

  console.log('== 1. scaffolds');
  const sc = await api('GET', '/api/collections/meta/scaffolds', undefined, su);
  // The random id in the default index names: one per answer.
  const rid = /idx_tokenKey_([a-z0-9]+)/.exec(JSON.stringify(sc.json))?.[1];
  if (rid) ids.random = rid;
  // PocketBase writes the three in Go's random map order: the keys are compared sorted.
  const sorted = (o) => Object.fromEntries(Object.keys(o ?? {}).sort().map((k) => [k, o[k]]));
  line('scaffolds: status and keys', `${sc.status} ${JSON.stringify(Object.keys(sc.json ?? {}).sort())}`);
  for (const type of Object.keys(sc.json ?? {}).sort()) line(`scaffolds: ${type}`, sc.json[type]);
  const sc2 = await api('GET', '/api/collections/meta/scaffolds', undefined, su);
  line('scaffolds: a new random id each time', /idx_tokenKey_([a-z0-9]+)/.exec(JSON.stringify(sc2.json))?.[1] !== rid);
  line('scaffolds: random id length', rid?.length ?? 0);
  await show('scaffolds: guest', 'GET', '/api/collections/meta/scaffolds');
  await show('scaffolds: user', 'GET', '/api/collections/meta/scaffolds', undefined, user);
  await show('scaffolds: ?fields=base.type,view.viewQuery', 'GET', '/api/collections/meta/scaffolds?fields=base.type,view.viewQuery', undefined, su, sorted);
  await show('scaffolds: POST', 'POST', '/api/collections/meta/scaffolds', {}, su);
  await show('scaffolds: a collection named meta', 'POST', '/api/collections', { name: 'meta', type: 'base' }, su, (j) => j.name);
  await show('scaffolds: still the scaffolds', 'GET', '/api/collections/meta/scaffolds', undefined, su, (j) => Object.keys(j).sort());
  await show('scaffolds: the meta collection', 'GET', '/api/collections/meta', undefined, su, (j) => j.name);

  console.log('== 2. truncate: access and errors');
  const posts = await api('POST', '/api/collections', {
    name: 'posts', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'title', type: 'text' }, { name: 'f', type: 'file', maxSelect: 1, maxSize: 1000 }],
  }, su);
  ids.posts = posts.json.id;
  const comments = await api('POST', '/api/collections', {
    name: 'comments', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'post', type: 'relation', collectionId: ids.posts, maxSelect: 1, cascadeDelete: true }, { name: 'body', type: 'text' }],
  }, su);
  ids.comments = comments.json.id;
  const tags = await api('POST', '/api/collections', {
    name: 'tags', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'post', type: 'relation', collectionId: ids.posts, maxSelect: 1, required: true }, { name: 'name', type: 'text' }],
  }, su);
  ids.tags = tags.json.id;
  await api('POST', '/api/collections', { name: 'posts_view', type: 'view', listRule: '', viewQuery: 'select id, title from posts' }, su);
  await show('truncate: guest', 'DELETE', '/api/collections/posts/truncate');
  await show('truncate: user', 'DELETE', '/api/collections/posts/truncate', undefined, user);
  await show('truncate: missing collection', 'DELETE', '/api/collections/nope/truncate', undefined, su);
  await show('truncate: a view', 'DELETE', '/api/collections/posts_view/truncate', undefined, su);
  await show('truncate: GET', 'GET', '/api/collections/posts/truncate', undefined, su);
  await show('truncate: an empty collection', 'DELETE', '/api/collections/posts/truncate', undefined, su);

  console.log('== 3. truncate: records, cascades, files, realtime');
  const made = [];
  for (let i = 1; i <= 3; i++) {
    const form = new FormData();
    form.append('title', `p${i}`);
    form.append('f', new Blob([`data${i}`]), `file${i}.txt`);
    const r = await api('POST', '/api/collections/posts/records', form, su);
    ids[`p${i}`] = r.json.id;
    made.push(r.json);
  }
  const c1 = await api('POST', '/api/collections/comments/records', { post: ids.p1, body: 'nice' }, su);
  ids.c1 = c1.json.id;
  const fileUrl = `/api/files/posts/${ids.p1}/${made[0].f}`;
  line('before: a file answers', (await fetch(srv.url + fileUrl)).status);
  const events = await listen(['posts', 'comments'], su);
  await show('truncate posts (comments cascade)', 'DELETE', '/api/collections/posts/truncate', undefined, su);
  line('realtime events', await events(700));
  await show('posts afterwards', 'GET', '/api/collections/posts/records', undefined, su, (j) => j.totalItems);
  await show('comments afterwards', 'GET', '/api/collections/comments/records', undefined, su, (j) => j.totalItems);
  await sleep(300);
  line('after: the file', (await fetch(srv.url + fileUrl)).status);

  console.log('== 4. truncate: a failed delete rolls back');
  const p4 = await api('POST', '/api/collections/posts/records', { title: 'p4' }, su);
  ids.p4 = p4.json.id;
  const p5 = await api('POST', '/api/collections/posts/records', { title: 'p5' }, su);
  ids.p5 = p5.json.id;
  const t1 = await api('POST', '/api/collections/tags/records', { post: ids.p5, name: 't' }, su);
  ids.t1 = t1.json.id;
  await show('truncate posts (a required reference)', 'DELETE', '/api/collections/posts/truncate', undefined, su);
  await show('posts afterwards', 'GET', '/api/collections/posts/records?sort=title', undefined, su, (j) => j.items.map((r) => r.title));
  await show('truncate POSTS (other letter case), after removing the reference', 'DELETE', `/api/collections/tags/records/${ids.t1}`, undefined, su);
  await show('truncate POSTS', 'DELETE', '/api/collections/POSTS/truncate', undefined, su);
  await show('posts afterwards', 'GET', '/api/collections/posts/records', undefined, su, (j) => j.totalItems);
  await show('truncate by id', 'DELETE', `/api/collections/${ids.posts}/truncate`, undefined, su);

  console.log('== 5. truncate: system collections');
  await show('truncate _superusers', 'DELETE', '/api/collections/_superusers/truncate', undefined, su);
  await show('superusers afterwards', 'GET', '/api/collections/_superusers/records', undefined, su, (j) => j.totalItems);
  await show('truncate users', 'DELETE', '/api/collections/users/truncate', undefined, su);
  await show('users afterwards', 'GET', '/api/collections/users/records', undefined, su, (j) => j.totalItems);
  await show('the user token afterwards', 'POST', '/api/collections/users/auth-refresh', undefined, user);
  await show('truncate _otps', 'DELETE', '/api/collections/_otps/truncate', undefined, su);

  console.log('== 6. request log');
  await logsStored(srv.url, su);
  const logs = await api('GET', `/api/logs?perPage=50&sort=created&filter=${encodeURIComponent("data.url ~ '/truncate' || data.url ~ '/scaffolds'")}`, undefined, su);
  line('request log', sortEntries(logs.json.items.map((l) => `${l.level} ${l.data.method} ${l.data.url} ${l.data.status} ${JSON.stringify(l.data.error ?? '')} ${JSON.stringify(l.data.details ?? '')}`)));
} finally {
  for (const c of conns) c.abort();
  await srv.stop();
}
