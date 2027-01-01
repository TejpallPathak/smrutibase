// Runs one scenario through the official PocketBase JS SDK against PocketBase and the .NET prototype,
// normalises ids/dates/tokens and reports every difference in status code or JSON shape.
// Usage: node tests/compat/compat.mjs [--json=out.json] [--show=<text>]
// --show prints PocketBase's answer for each step whose name contains the text (to check what a step compares).
import { createHash, generateKeyPairSync, randomBytes, verify } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { EventSource } from 'eventsource';
import PocketBase from 'pocketbase';
import { decodePng } from '../lib/png.mjs';
import { logsStored, sortEntries } from '../lib/logs.mjs';
import { makePng, pngSize, root, setupSchema, startServer, label } from '../lib/servers.mjs';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { startS3 } from '../lib/s3.mjs';
import { sdkRefresh } from '../lib/sdk-refresh.mjs';
import { mailParts, mailToken, startSmtp } from '../lib/smtp.mjs';

globalThis.EventSource = EventSource;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function client(url) {
  const pb = new PocketBase(url);
  pb.autoCancellation(false);
  pb.afterSend = (response, data) => { pb.__last = { status: response.status, body: data }; return data; };
  return pb;
}

async function step(results, name, fn) {
  let out;
  try {
    const r = await fn();
    out = r && typeof r === 'object' && 'status' in r && 'body' in r ? r : { status: 200, body: r };
  } catch (err) {
    out = err?.status !== undefined && err.response !== undefined
      ? { status: err.status, body: err.response }
      : { status: 'EXCEPTION', body: String(err?.stack ?? err) };
  }
  results.push({ name, ...out });
  return out;
}

async function scenario(kind) {
  const publicDir = mkdtempSync(join(tmpdir(), `compat-public-${kind}-`));
  writeFileSync(join(publicDir, 'index.html'), '<p>public</p>');
  writeFileSync(join(publicDir, 'noext'), 'no extension');
  // both servers keep their settings encrypted (--encryptionEnv, TASKS B11), so every settings step goes through it
  const server = await startServer(kind, { publicDir, extraArgs: ['--encryptionEnv=COMPAT_SETTINGS_KEY'], env: { COMPAT_SETTINGS_KEY: randomBytes(16).toString('hex') } });
  const r = [];
  try {
    const t0 = performance.now();
    await setupSchema(server);
    const base = server.url;
    const su = client(base), a = client(base), b = client(base), guest = client(base);
    const png = await makePng(64, 48);

    await step(r, 'health', () => guest.health.check());
    await step(r, 'health headers', async () => {
      const res = await fetch(base + '/api/health');
      const h = (n) => res.headers.get(n);
      return { status: res.status, body: { coop: h('cross-origin-opener-policy'), nosniff: h('x-content-type-options'), frame: h('x-frame-options'), xss: h('x-xss-protection'), vary: h('vary') } };
    });
    await step(r, 'CORS preflight', async () => {
      const res = await fetch(base + '/api/collections/notes/records', {
        method: 'OPTIONS', headers: { origin: 'http://localhost:4200', 'access-control-request-method': 'POST', 'access-control-request-headers': 'authorization,content-type' },
      });
      return { status: res.status, body: { allowOrigin: res.headers.get('access-control-allow-origin'), allowMethods: res.headers.get('access-control-allow-methods')?.split(',').sort().join(','), allowHeaders: res.headers.get('access-control-allow-headers')?.toLowerCase() } };
    });
    await step(r, 'CORS simple request', async () => {
      const res = await fetch(base + '/api/collections/posts/records', { headers: { origin: 'http://localhost:5173' } });
      return { status: res.status, body: { allowOrigin: res.headers.get('access-control-allow-origin') } };
    });

    await step(r, 'superuser login', () => su.collection('_superusers').authWithPassword(server.email, server.password));
    await step(r, 'superuser bad password', () => guest.collection('_superusers').authWithPassword(server.email, 'wrong-password-1'));
    await step(r, 'collections list (superuser)', async () => {
      const list = await su.collections.getList(1, 50);
      return { status: 200, body: { totalItems: list.totalItems, names: list.items.map((c) => c.name).sort() } };
    });
    await step(r, 'collections list (guest)', () => guest.collections.getList(1, 50));
    await step(r, 'collection view notes', async () => {
      const c = await su.collections.getOne('notes');
      return { status: 200, body: { name: c.name, type: c.type, rules: [c.listRule, c.viewRule, c.createRule, c.updateRule, c.deleteRule], fields: c.fields.map((f) => `${f.name}:${f.type}`) } };
    });

    // Sign-up and sign-in
    await step(r, 'signup A', () => guest.collection('users').create({ email: 'a@example.test', password: 'Password-123', passwordConfirm: 'Password-123', name: 'Alice' }));
    await step(r, 'signup mismatched confirm', () => guest.collection('users').create({ email: 'x@example.test', password: 'Password-123', passwordConfirm: 'nope-nope-1' }));
    await step(r, 'signup duplicate email', () => guest.collection('users').create({ email: 'a@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }));
    await step(r, 'signup short password', () => guest.collection('users').create({ email: 'y@example.test', password: 'short', passwordConfirm: 'short' }));
    const longPw = 'Long-pw-'.repeat(9); // 72 characters, one over the password field's default limit of 71
    await step(r, 'signup password too long', () => guest.collection('users').create({ email: 'y@example.test', password: longPw, passwordConfirm: longPw }));
    await step(r, 'signup B', () => guest.collection('users').create({ email: 'b@example.test', password: 'Password-456', passwordConfirm: 'Password-456', name: 'Bob' }));
    await step(r, 'login A', () => a.collection('users').authWithPassword('a@example.test', 'Password-123'));
    await step(r, 'login B', () => b.collection('users').authWithPassword('b@example.test', 'Password-456'));
    await step(r, 'login wrong password', () => guest.collection('users').authWithPassword('a@example.test', 'bad-password'));
    await step(r, 'auth refresh A', () => a.collection('users').authRefresh());
    const aId = a.authStore.record.id, bId = b.authStore.record.id;
    await step(r, 'A views self', () => a.collection('users').getOne(aId));
    await step(r, 'B views A (users viewRule)', () => b.collection('users').getOne(aId));
    await step(r, 'guest lists users', () => guest.collection('users').getList(1, 10));
    await step(r, 'invalid token', async () => {
      const res = await fetch(base + '/api/collections/notes/records', { headers: { authorization: 'eyJhbGciOiJIUzI1NiJ9.eyJpZCI6IngifQ.bad' } });
      return { status: res.status, body: await res.json() };
    });

    // Realtime: A and B subscribe to notes/*, the superuser to everything in notes.
    const events = { a: [], b: [], su: [], guest: [] };
    await step(r, 'realtime subscribe A', async () => { await a.collection('notes').subscribe('*', (e) => events.a.push(e)); return { status: 204, body: 'ok' }; });
    await step(r, 'realtime subscribe B', async () => { await b.collection('notes').subscribe('*', (e) => events.b.push(e)); return { status: 204, body: 'ok' }; });
    await step(r, 'realtime subscribe superuser', async () => { await su.collection('notes').subscribe('*', (e) => events.su.push(e)); return { status: 204, body: 'ok' }; });
    await step(r, 'realtime subscribe guest posts', async () => { await guest.collection('posts').subscribe('*', (e) => events.guest.push(e)); return { status: 204, body: 'ok' }; });

    // Records with rules, files (SDK converts the object to multipart with @jsonPayload)
    const n1 = await step(r, 'A creates note with file', () => a.collection('notes').create({
      title: 'First', body: 'hello', owner: aId, tags: ['work', 'urgent'], done: false, priority: 3, meta: { color: 'red', size: 2 },
      attachment: new File([png], 'Photo One.png', { type: 'image/png' }),
    }));
    const note1 = n1.body;
    const fd = new FormData();
    fd.append('title', 'Second'); fd.append('owner', aId); fd.append('priority', '1'); fd.append('done', 'true'); fd.append('tags', 'home');
    await step(r, 'A creates note via FormData', () => a.collection('notes').create(fd));
    for (let i = 0; i < 5; i++) await a.collection('notes').create({ title: `Bulk ${i}`, owner: aId, priority: i % 5, done: i % 2 === 0 });
    await step(r, 'A creates note missing title', () => a.collection('notes').create({ owner: aId }));
    await step(r, 'A creates note bad select value', () => a.collection('notes').create({ title: 'x', owner: aId, tags: ['nope'] }));
    await step(r, 'A creates note priority > max', () => a.collection('notes').create({ title: 'x', owner: aId, priority: 9 }));
    await step(r, 'A creates note with disallowed mime', () => a.collection('notes').create({ title: 'x', owner: aId, attachment: new File(['<svg/>'], 'x.svg', { type: 'image/svg+xml' }) }));
    await step(r, 'A creates note with real SVG (not allowed)', () => a.collection('notes').create({ title: 'x', owner: aId, attachment: new File(['<svg xmlns="http://www.w3.org/2000/svg"><rect/></svg>'], 'x.svg', { type: 'image/svg+xml' }) }));
    await step(r, 'A creates note, PNG bytes named .txt', () => a.collection('notes').create({ title: 'png-as-txt', owner: aId, attachment: new File([png], 'notes.txt', { type: 'text/plain' }) }));
    await step(r, 'A creates note, number as text', async () => (await a.collection('notes').create({ title: 'numtext', owner: aId, priority: 'abc' })).priority);
    await step(r, 'B creates note owned by A without title', () => b.collection('notes').create({ owner: aId }));
    await step(r, 'A creates note, short custom id', () => a.collection('notes').create({ id: 'short', title: 'x', owner: aId }));
    await step(r, 'signup invalid email', () => guest.collection('users').create({ email: 'not-an-email', password: 'Password-123', passwordConfirm: 'Password-123' }));
    await step(r, 'B creates note owned by A', () => b.collection('notes').create({ title: 'spoof', owner: aId }));
    await step(r, 'guest creates note', () => guest.collection('notes').create({ title: 'anon', owner: aId }));
    await step(r, 'A list filter+sort', async () => {
      const l = await a.collection('notes').getList(1, 4, { filter: 'done = false && priority >= 1', sort: '-priority,title' });
      return { status: 200, body: { page: l.page, perPage: l.perPage, totalItems: l.totalItems, totalPages: l.totalPages, titles: l.items.map((x) => x.title), first: l.items[0] } };
    });
    await step(r, 'A list filter any-of tags', async () => {
      const l = await a.collection('notes').getList(1, 50, { filter: "tags ?= 'urgent'" });
      return { status: 200, body: l.items.map((x) => x.title) };
    });
    for (const f of ["tags:each ?= 'urgent'", "tags:each = 'urgent'", "tags:length = 2", "tags ~ 'urgent'", "tags = '[]'", "owner.name = 'Alice'", "owner.email = 'a@example.test'", "meta.color = 'red'", "meta.size > 1", "title:lower = 'first'", "created >= @todayStart"]) {
      await step(r, `filter ${f}`, async () => (await a.collection('notes').getList(1, 50, { filter: f, sort: 'title' })).items.map((x) => x.title));
    }
    await step(r, 'sort by relation field', async () => (await a.collection('notes').getList(1, 3, { sort: '-owner.name,title' })).items.map((x) => x.title));
    await step(r, 'A list filter ~ like', async () => {
      const l = await a.collection('notes').getList(1, 50, { filter: "title ~ 'bulk' && body = ''", sort: 'title' });
      return { status: 200, body: l.items.map((x) => x.title) };
    });
    await step(r, 'A list skipTotal', async () => {
      const l = await a.collection('notes').getList(1, 3, { skipTotal: true, sort: 'title' });
      return { status: 200, body: { totalItems: l.totalItems, totalPages: l.totalPages, n: l.items.length } };
    });
    await step(r, 'A getFullList', async () => (await a.collection('notes').getFullList({ sort: 'created' })).length);
    await step(r, 'A getFirstListItem', async () => (await a.collection('notes').getFirstListItem('title = "Second"')).title);
    await step(r, 'A invalid filter', () => a.collection('notes').getList(1, 5, { filter: 'title = ' }));
    await step(r, 'A filter unknown field', () => a.collection('notes').getList(1, 5, { filter: 'nope = 1' }));
    await step(r, 'A list with expand', async () => {
      const l = await a.collection('notes').getList(1, 1, { expand: 'owner', sort: 'created' });
      return { status: 200, body: { expandedOwner: l.items[0]?.expand?.owner?.name ?? null } };
    });
    await step(r, 'A list expand + fields', async () => {
      const l = await a.collection('notes').getList(1, 1, { expand: 'owner', fields: 'id,title:excerpt(3,true),expand.owner.name', sort: 'created' });
      return { status: 200, body: l.items[0] };
    });
    await step(r, 'A list expand unknown path', async () => Object.keys((await a.collection('notes').getList(1, 1, { expand: 'nope,owner', sort: 'created' })).items[0].expand ?? {}));
    await step(r, 'A list with fields=', async () => {
      const l = await a.collection('notes').getList(1, 1, { fields: 'id,title', sort: 'created' });
      return { status: 200, body: Object.keys(l.items[0] ?? {}).sort() };
    });
    await step(r, 'B lists notes (rule filter)', async () => (await b.collection('notes').getList(1, 50)).totalItems);
    await step(r, 'guest lists notes', async () => (await guest.collection('notes').getList(1, 50)).totalItems);
    await step(r, 'B views A note', () => b.collection('notes').getOne(note1.id));
    await step(r, 'B updates A note', () => b.collection('notes').update(note1.id, { title: 'hacked' }));
    await step(r, 'B deletes A note', () => b.collection('notes').delete(note1.id));
    await step(r, 'A changes owner to B', () => a.collection('notes').update(note1.id, { owner: bId }));
    await step(r, 'unknown collection', () => a.collection('nope').getList(1, 5));
    await step(r, 'unknown record', () => a.collection('notes').getOne('aaaaaaaaaaaaaaa'));

    // Files and thumbnails
    await step(r, 'file URL fetch', async () => {
      const res = await fetch(a.files.getURL(note1, note1.attachment));
      return { status: res.status, body: { type: res.headers.get('content-type'), size: pngSize(Buffer.from(await res.arrayBuffer())) } };
    });
    await step(r, 'file thumb 100x100', async () => {
      const res = await fetch(a.files.getURL(note1, note1.attachment, { thumb: '100x100' }));
      return { status: res.status, body: { type: res.headers.get('content-type'), size: pngSize(Buffer.from(await res.arrayBuffer())) } };
    });
    await step(r, 'file thumb 0x50', async () => {
      const res = await fetch(a.files.getURL(note1, note1.attachment, { thumb: '0x50' }));
      return { status: res.status, body: { type: res.headers.get('content-type'), size: pngSize(Buffer.from(await res.arrayBuffer())) } };
    });
    await step(r, 'file thumb not configured', async () => {
      const res = await fetch(a.files.getURL(note1, note1.attachment, { thumb: '33x33' }));
      return { status: res.status, body: { size: pngSize(Buffer.from(await res.arrayBuffer())) } };
    });
    await step(r, 'file download=1', async () => {
      const res = await fetch(a.files.getURL(note1, note1.attachment, { download: true }));
      return { status: res.status, body: { disposition: (res.headers.get('content-disposition') ?? '').split(';')[0] } };
    });
    await step(r, 'missing file', async () => {
      const res = await fetch(`${base}/api/files/notes/${note1.id}/nope.png`);
      return { status: res.status, body: await res.json() };
    });

    await step(r, 'A updates note (remove file, change title)', () => a.collection('notes').update(note1.id, { title: 'First (edited)', 'attachment': null }));
    await step(r, 'A appends tag with +', () => a.collection('notes').update(note1.id, { 'tags+': 'home' }));
    await step(r, 'A removes tag with -', () => a.collection('notes').update(note1.id, { 'tags-': 'work' }));
    await step(r, 'A increments priority +', () => a.collection('notes').update(note1.id, { 'priority+': 1 }));

    // Public collection + null rule
    const p1 = await step(r, 'A creates post', () => a.collection('posts').create({ title: 'Hello world', author: aId }));
    await step(r, 'guest lists posts', async () => { const l = await guest.collection('posts').getList(1, 10); return { status: 200, body: { n: l.totalItems, item: l.items[0] } }; });
    await step(r, 'guest views post', () => guest.collection('posts').getOne(p1.body.id));
    await step(r, 'B views post with expand (author hidden by users viewRule)', () => b.collection('posts').getOne(p1.body.id, { expand: 'author' }));
    await step(r, 'A views post with expand', () => a.collection('posts').getOne(p1.body.id, { expand: 'author' }));
    await step(r, 'A deletes post (null rule)', () => a.collection('posts').delete(p1.body.id));
    await step(r, 'superuser deletes post', async () => { await su.collection('posts').delete(p1.body.id); return { status: 204, body: true }; });

    // Password change rotates tokenKey (old token rejected)
    const oldToken = a.authStore.token;
    await step(r, 'A changes password without old', () => a.collection('users').update(aId, { password: 'Password-789', passwordConfirm: 'Password-789' }));
    await step(r, 'A changes password', () => a.collection('users').update(aId, { oldPassword: 'Password-123', password: 'Password-789', passwordConfirm: 'Password-789' }));
    await step(r, 'old token after password change', async () => {
      const res = await fetch(base + '/api/collections/users/auth-refresh', { method: 'POST', headers: { authorization: oldToken } });
      return { status: res.status, body: await res.json() };
    });
    a.authStore.clear();
    await step(r, 'A logs in with new password', () => a.collection('users').authWithPassword('a@example.test', 'Password-789'));

    await sleep(400);
    await step(r, 'realtime events received', async () => {
      const brief = (list) => list.map((e) => `${e.action}:${e.record.title}`).sort();
      return { status: 200, body: { a: brief(events.a), b: brief(events.b), su: brief(events.su), guestPosts: brief(events.guest) } };
    });
    await step(r, 'realtime event shape', async () => ({ status: 200, body: events.a.find((e) => e.action === 'create') ?? null }));

    await step(r, 'A deletes note', async () => { await a.collection('notes').delete(note1.id); return { status: 204, body: true }; });
    // PocketBase writes each request log from a goroutine (logRequest's routine.FireAndForget), so without a pause the
    // next request's log can be written first, and 'logs sort -@rowid' below would compare a race.
    await sleep(100);
    await step(r, 'deleted note is gone', () => a.collection('notes').getOne(note1.id));

    // Admin features: logs and backups
    await logsStored(base, su.authStore.token);
    await step(r, 'logs list', async () => {
      const l = await su.logs.getList(1, 5);
      return { status: 200, body: { hasItems: l.totalItems > 20, item: l.items[0] ? { ...l.items[0], data: Object.keys(l.items[0].data).sort() } : null } };
    });
    await step(r, 'logs filter status >= 400', async () => {
      const l = await su.logs.getList(1, 200, { filter: 'data.status >= 400' });
      return { status: 200, body: { allErrors: l.items.every((x) => x.data.status >= 400 && x.level === 8), some: l.totalItems > 5 } };
    });
    await step(r, 'logs sort -@rowid', async () => {
      // Leave out the log API's own requests: whether the previous one is already flushed depends on timing.
      const l = await su.logs.getList(1, 2, { sort: '-@rowid', filter: "data.url !~ '/api/logs'" });
      return { status: 200, body: l.items.map((x) => x.message.split('?')[0]) };
    });
    await step(r, 'logs stats', async () => {
      const st = await su.logs.getStats();
      // Each hour as a DateTime writes it, in order.
      const hoursOk = st.every((x, i) => /^\d{4}-\d\d-\d\d \d\d:00:00\.000Z$/.test(x.date) && (i === 0 || st[i - 1].date < x.date));
      // How many hours there are depends on the clock: a run can pass a full hour on one server and not on the other.
      return { status: 200, body: { keys: Object.keys(st[0] ?? {}).sort(), some: st.length > 0 && st.every((x) => x.total > 0), hoursOk } };
    });
    await step(r, 'logs view one', async () => {
      const l = await su.logs.getList(1, 1);
      return { status: 200, body: Object.keys(await su.logs.getOne(l.items[0].id)).sort() };
    });
    await step(r, 'logs as normal user', () => a.logs.getList(1, 5));
    await step(r, 'logs as guest', () => guest.logs.getList(1, 5));
    // the superuser tools the admin UI uses (B36): the SQL console, the provider list and a view query's dry run
    await step(r, 'sql: a select', () => su.sql.run('SELECT name, type, system FROM _collections WHERE system = 1 ORDER BY name LIMIT 3'));
    await step(r, 'sql: writes in one transaction', async () => {
      const made = await su.sql.run('CREATE TABLE compat_sql (id INTEGER PRIMARY KEY, t TEXT NOT NULL); INSERT INTO compat_sql (t) VALUES (\'a\'), (\'b\')');
      const failed = await su.sql.run('INSERT INTO compat_sql (t) VALUES (\'c\'); INSERT INTO compat_sql (t) VALUES (NULL)').catch((e) => e.response);
      const rows = await su.sql.run('SELECT * FROM compat_sql');
      await su.sql.run('DROP TABLE compat_sql');
      return [made, failed, rows];
    });
    await step(r, 'sql: an empty query', () => su.sql.run(''));
    await step(r, 'sql as normal user', () => a.sql.run('SELECT 1'));
    await step(r, 'oauth2 providers', () => su.collections.getAllOAuth2Providers());
    await step(r, 'view query dry run', async () => {
      const ok = await su.collections.dryRunViewQuery('SELECT id, name, count(*) AS total FROM users GROUP BY id');
      const bad = await su.collections.dryRunViewQuery('SELECT name FROM users').catch((e) => [e.status, e.response]);
      return { fields: ok.fields, sample: ok.sample.map((x) => Object.keys(x)), bad };
    });
    // ?fields= on answers that aren't records: PocketBase's e.JSON picks from every 2xx answer, and from the items of a list
    await step(r, 'fields: health', () => guest.health.check({ fields: 'code,data' }));
    await step(r, 'fields: logs list picks within the items', async () => {
      const l = await su.logs.getList(1, 2, { fields: 'id,level', filter: "data.url !~ '/api/logs'" });
      return { status: 200, body: { keys: Object.keys(l).sort(), itemKeys: Object.keys(l.items[0] ?? {}).sort(), page: l.page, perPage: l.perPage } };
    });
    await step(r, 'fields: logs stats', async () => ({ status: 200, body: Object.keys((await su.logs.getStats({ fields: 'total' }))[0] ?? {}) }));
    await step(r, 'fields: collections list picks within the items', () => su.collections.getList(1, 3, { fields: 'name,type', sort: 'name' }));
    await step(r, 'fields: collection view', () => su.collections.getOne('users', { fields: 'name,type,authToken.duration' }));
    await step(r, 'fields: settings', () => su.settings.getAll({ fields: 'meta.appName,logs.maxDays,batch' }));
    await step(r, 'fields: settings update', () => su.settings.update({}, { fields: 'meta.appName' }));
    await step(r, 'backup create', async () => { await su.backups.create(''); return { status: 204, body: true }; });
    await step(r, 'backup list', async () => { const l = await su.backups.getFullList(); return { status: 200, body: { n: l.length, keys: Object.keys(l[0] ?? {}).sort() } }; });
    await step(r, 'fields: backup list', async () => { const l = await su.backups.getFullList({ fields: 'size' }); return { status: 200, body: l.map((x) => Object.keys(x)) }; });
    await step(r, 'backup create (user)', () => a.backups.create(''));
    await step(r, 'backup create named, list sorted by name', async () => {
      await su.backups.create('zz_compat-1.zip');
      return (await su.backups.getFullList()).map((x) => x.key);
    });
    await step(r, 'backup create name errors', async () => {
      const out = {};
      for (const name of ['zz_compat-1.zip', 'Bad Name.zip', 'x.tar', '../x.zip', 'a'.repeat(151) + '.zip'])
        out[name.slice(0, 20)] = await su.backups.create(name).then(() => 'created', (e) => [e.status, e.response.message, e.response.data]);
      return out;
    });
    // Crons: the system jobs (and the backup job, if backups.cron is set), superusers only.
    await step(r, 'crons list (guest)', () => guest.crons.getFullList());
    await step(r, 'crons list (user)', () => a.crons.getFullList());
    await step(r, 'crons list', () => su.crons.getFullList());
    await step(r, 'fields: crons list', () => su.crons.getFullList({ fields: 'id' }));
    await step(r, 'crons run (user)', () => a.crons.run('__pbLogsCleanup__'));
    await step(r, 'crons run an unknown job', () => su.crons.run('nope'));
    await step(r, 'crons run', () => su.crons.run('__pbLogsCleanup__'));
    await step(r, 'file token (guest)', () => guest.files.getToken());
    await step(r, 'file token (user)', () => a.files.getToken());
    const backupBytes = { value: null };
    await step(r, 'backup download', async () => {
      const token = await su.files.getToken();
      const get = (q) => fetch(`${base}/api/backups/zz_compat-1.zip${q}`);
      const ok = await get(`?token=${token}`);
      backupBytes.value = new Uint8Array(await ok.arrayBuffer());
      const h = (n) => ok.headers.get(n);
      return {
        ok: { status: ok.status, type: h('content-type'), disposition: h('content-disposition'), cache: h('cache-control'), csp: h('content-security-policy'), zip: [...backupBytes.value.slice(0, 4)] },
        noToken: [(await get('')).status],
        userToken: [(await get(`?token=${await a.files.getToken()}`)).status],
        authTokenAsFileToken: [(await get(`?token=${su.authStore.token}`)).status],
        missing: [(await fetch(`${base}/api/backups/nope.zip?token=${token}`)).status],
        head: [(await fetch(`${base}/api/backups/zz_compat-1.zip?token=${token}`, { method: 'HEAD' })).status],
      };
    });
    const uploadForm = (name, bytes, type = 'application/zip') => { const fd = new FormData(); fd.append('file', new File([bytes], name, { type })); return fd; };
    await step(r, 'backup upload', async () => {
      await su.backups.upload(uploadForm('zz_uploaded.zip', backupBytes.value));
      return (await su.backups.getFullList()).map((x) => x.key);
    });
    await step(r, 'backup upload (user)', () => a.backups.upload(uploadForm('zz_user.zip', backupBytes.value)));
    await step(r, 'backup upload errors', async () => ({
      sameName: await su.backups.upload(uploadForm('zz_uploaded.zip', backupBytes.value)).then(() => 'ok', (e) => [e.status, e.response]),
      notZip: await su.backups.upload(uploadForm('notzip.zip', new TextEncoder().encode('hello'))).then(() => 'ok', (e) => [e.status, e.response]),
      noFile: await su.backups.upload(new FormData()).then(() => 'ok', (e) => [e.status, e.response]),
    }));
    await step(r, 'backup delete (user)', () => a.backups.delete('zz_uploaded.zip'));
    await step(r, 'backup delete', async () => {
      await su.backups.delete('zz_uploaded.zip');
      return (await su.backups.getFullList()).map((x) => x.key);
    });
    // PocketBase appends its OS error text to this message; compare up to it.
    await step(r, 'backup delete missing', () => su.backups.delete('nope.zip').then(() => 'deleted', (e) => ({ status: e.status, body: e.response.message.split('Raw error')[0] })));
    await step(r, 'backup restore (user)', () => a.backups.restore('zz_compat-1.zip'));
    await step(r, 'backup restore missing', () => su.backups.restore('nope.zip'));

    // Settings (GET/PATCH /api/settings)
    await step(r, 'settings get (superuser)', () => su.settings.getAll());
    await step(r, 'settings get (user)', () => a.settings.getAll());
    await step(r, 'settings get (guest)', () => guest.settings.getAll());
    await step(r, 'settings update (user)', () => a.settings.update({ meta: { appName: 'Nope' } }));
    await step(r, 'settings update meta and logs', () => su.settings.update({ meta: { appName: 'Compat', senderName: 'Team' }, logs: { maxDays: 3, logAuthId: true } }));
    await step(r, 'settings secrets never returned', () => su.settings.update({ smtp: { password: 'p4ss' }, s3: { secret: 's3cret' }, backups: { s3: { secret: 'b4ck' } } }));
    await step(r, 'settings secret kept on later update', async () => {
      await su.settings.update({ s3: { enabled: true, bucket: 'b', region: 'r', endpoint: 'https://s3.example.com', accessKey: 'k' } });
      return (await su.settings.update({ s3: { enabled: false } })).s3;
    });
    await step(r, 'settings validation errors', () => su.settings.update({
      meta: { appName: '', appURL: 'not a url', senderAddress: 'bad', accentColor: '#zzzzzz' },
      smtp: { enabled: true, host: '', port: -1, authMethod: 'NOPE', localName: 'bad name!' },
      s3: { enabled: true, endpoint: '' },
      backups: { cron: '61 * * * *', cronMaxKeep: 0 },
      rateLimits: { rules: [{ label: 'bad label!', audience: 'x', duration: 0, maxRequests: -1 }], excludedIPs: ['1.2.3.4/33'] },
      superuserIPs: ['nope'],
      batch: { enabled: true, maxRequests: 0, timeout: -1 },
      logs: { maxDays: -1, maxDataSize: 9007199254740993 },
    }));
    await step(r, 'settings conflicting rate limit rules', () => su.settings.update({ rateLimits: { rules: [
      { label: '/api/', audience: '@guest', duration: 10, maxRequests: 100 }, { label: '/api/', audience: '@auth', duration: 10, maxRequests: 100 },
      { label: '/api/', duration: 10, maxRequests: 100 }] } }));
    await step(r, 'settings cron messages', async () => {
      const out = {};
      for (const cron of ['@daily', '*/15 1-3 * * 0-6', '0 0 * *', 'x * * * *', '*/0 * * * *', '5/2 * * * *', '5-3 * * * *'])
        out[cron] = await su.settings.update({ backups: { cron, cronMaxKeep: 2 } }).then((x) => x.backups.cron, (e) => e.response.data.backups.cron.message);
      return out;
    });
    await step(r, 'settings wrong type', () => su.settings.update({ logs: { maxDays: 'abc' } }));
    // Apple's client secret: an ES256 JWT with a random signature, so it is compared decoded and verified here.
    const appleKey = generateKeyPairSync('ec', { namedCurve: 'P-256' });
    const applePem = appleKey.privateKey.export({ type: 'pkcs8', format: 'pem' });
    await step(r, 'apple client secret (user)', () => a.settings.generateAppleClientSecret('com.example.app', 'ABCDE12345', 'KEY1234567', applePem, 3600));
    await step(r, 'apple client secret validation errors', () => su.settings.generateAppleClientSecret('', 'ABCDE1234', 'KEY1234567', 'nope', 15777001));
    await step(r, 'apple client secret with an RSA key', () => su.settings.generateAppleClientSecret('com.example.app', 'ABCDE12345', 'KEY1234567',
      generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey.export({ type: 'pkcs8', format: 'pem' }), 3600));
    await step(r, 'apple client secret signed', async () => {
      const { secret, ...rest } = await su.settings.generateAppleClientSecret('com.example.app', 'ABCDE12345', 'KEY1234567', applePem, 3600);
      const [h, c, s] = secret.split('.');
      const claims = JSON.parse(Buffer.from(c, 'base64url').toString());
      const verifies = verify('sha256', Buffer.from(h + '.' + c), { key: appleKey.publicKey, dsaEncoding: 'ieee-p1363' }, Buffer.from(s, 'base64url'));
      return { rest, header: Buffer.from(h, 'base64url').toString(), claims: { ...claims, iat: Math.abs(claims.iat - Date.now() / 1000) < 600, exp: claims.exp - claims.iat }, verifies };
    });
    await step(r, 'settings null resets a section, arrays replace', () => su.settings.update({
      trustedProxy: null, rateLimits: { rules: [{ label: 'users:auth', audience: '@guest', duration: 5, maxRequests: 3 }] } }));
    await step(r, 'settings keeps earlier changes', async () => {
      const x = await su.settings.getAll();
      return { meta: x.meta, logs: x.logs, rules: x.rateLimits.rules, backups: x.backups };
    });
    await step(r, 'settings applied to request logs', async () => {
      await su.settings.update({ logs: { logIP: true, logAuthId: true }, trustedProxy: { headers: ['X-Forwarded-For'], useLeftmostIP: false } });
      await fetch(base + '/api/health?compat=proxy', { headers: { 'X-Forwarded-For': '198.51.100.1, 203.0.113.9', Authorization: a.authStore.token } });
      await su.settings.update({ logs: { logIP: false, logAuthId: false } });
      await fetch(base + '/api/health?compat=noip');
      await logsStored(base, su.authStore.token);
      const l = await su.logs.getList(1, 10, { filter: "data.url ~ 'compat='", sort: 'data.url' });
      return l.items.map((i) => ({ url: i.data.url, keys: Object.keys(i.data).sort(), ip: i.data.userIP ?? null, authId: i.data.authId === aId }));
    });
    await step(r, 'settings logs off (maxDays 0) clears logs', async () => {
      await su.settings.update({ logs: { maxDays: 0 } });
      await fetch(base + '/api/health?compat=off');
      await sleep(3500);
      const total = (await su.logs.getList(1, 1)).totalItems;
      await su.settings.update({ logs: { maxDays: 5, logIP: true } });
      return { total };
    });

    // Rate limits (B10): each settings save throws the limiters away, so every step starts with fresh counters.
    const statuses = async (n, fn) => {
      const out = [];
      for (let i = 0; i < n; i++) out.push(await fn().then(() => 200, (e) => e.status));
      return out.join(' ');
    };
    const limitRules = (rules, extra = {}) => su.settings.update({ rateLimits: { enabled: true, excludedIPs: [], rules: rules.map((x) => ({ audience: '', duration: 60, ...x })), ...extra } });
    const limiterJobs = async () => (await su.crons.getFullList()).filter((j) => j.id.includes('RateLimit')).map((j) => `${j.id} ${j.expression}`);
    await step(r, 'rate limits: a path rule, the 429 and its log entry', async () => {
      await limitRules([{ label: 'GET /api/health', maxRequests: 2 }]);
      const out = { jobsBefore: await limiterJobs(), guest: await statuses(3, () => guest.health.check()) };
      out.refused = await guest.health.check().catch((e) => e.response);
      out.superuser = await statuses(3, () => su.health.check());
      out.jobsAfter = await limiterJobs();
      await logsStored(base, su.authStore.token);
      out.logs = sortEntries((await su.logs.getList(1, 5, { filter: 'data.status = 429', sort: 'created' })).items.map((l) => ({ url: l.data.url, details: l.data.details })));
      return out;
    });
    await step(r, 'rate limits: a settings save resets them', async () => {
      await limitRules([{ label: '/api/', maxRequests: 1 }]);
      return { jobs: await limiterJobs(), health: await statuses(2, () => guest.health.check()) };
    });
    await step(r, 'rate limits: prefixes and the record routes', async () => {
      await limitRules([{ label: '/api/', maxRequests: 2 }]);
      return {
        health: await statuses(3, () => guest.health.check()),
        posts: await statuses(3, () => guest.collection('posts').getList(1, 1)),
        notes: await statuses(3, () => guest.collection('notes').getList(1, 1)),
        unknown: await statuses(3, () => guest.collection('nope').getList(1, 1)),
      };
    });
    await step(r, 'rate limits: collection tags, wildcards and the order of labels', async () => {
      await limitRules([
        { label: '/api/collections/posts/records', maxRequests: 5 }, { label: 'posts:list', maxRequests: 1 }, { label: '*:list', maxRequests: 2 },
        { label: '*:auth', maxRequests: 1 }, { label: 'users:listAuthMethods', maxRequests: 1 }, { label: '*:create', maxRequests: 1 },
      ]);
      return {
        posts: await statuses(2, () => guest.collection('posts').getList(1, 1)),
        notes: await statuses(3, () => guest.collection('notes').getList(1, 1)),
        usersAuth: await statuses(2, () => guest.collection('users').authWithPassword('a@example.test', 'wrong')),
        superusersAuth: await statuses(2, () => guest.collection('_superusers').authWithPassword('nobody@example.test', 'wrong')),
        authMethods: await statuses(2, () => guest.collection('users').listAuthMethods()),
        create: await statuses(2, () => a.collection('posts').create({ title: 'limited', author: aId })),
      };
    });
    await step(r, 'rate limits: audiences', async () => {
      await limitRules([{ label: 'posts:list', audience: '@guest', maxRequests: 1 }, { label: 'posts:list', audience: '@auth', maxRequests: 2 }]);
      const out = { guest: await statuses(2, () => guest.collection('posts').getList(1, 1)), user: await statuses(3, () => a.collection('posts').getList(1, 1)) };
      await limitRules([{ label: '/api/health', audience: '@auth', maxRequests: 1 }]);
      out.authOnlyGuest = await statuses(2, () => guest.health.check());
      out.authOnlyUser = await statuses(2, () => a.health.check());
      return out;
    });
    await step(r, 'rate limits: excluded IPs and one counter per client', async () => {
      await limitRules([{ label: '/api/health', maxRequests: 1 }], { excludedIPs: ['127.0.0.0/8'] });
      const out = { excluded: await statuses(3, () => guest.health.check()) };
      await su.settings.update({ trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: false } });
      await limitRules([{ label: '/api/health', maxRequests: 1 }], { excludedIPs: ['10.0.0.0/8'] });
      const from = (ip) => () => guest.health.check({ headers: { 'X-Real-IP': ip } });
      out.excludedProxy = await statuses(2, from('10.1.2.3'));
      out.client1 = await statuses(2, from('203.0.113.1'));
      out.client2 = await statuses(2, from('203.0.113.2'));
      await su.settings.update({ trustedProxy: { headers: [], useLeftmostIP: false } });
      return out;
    });
    await step(r, 'rate limits: off', async () => {
      await su.settings.update({ rateLimits: { enabled: false, excludedIPs: [], rules: [{ label: '/api/health', audience: '', duration: 60, maxRequests: 1 }] } });
      return { health: await statuses(3, () => guest.health.check()), jobs: await limiterJobs() };
    });

    // Record field checks (B12): PocketBase's own URL and email validators with their domain lists, the text field's
    // default 5,000-character limit, the editor's and JSON field's maxSize, the date field's min and max, and the
    // primary key checks (a changed id, a custom id pattern's case-insensitive duplicates, characters and reserved names).
    const fieldTry = async (field, values) => {
      const out = [];
      for (const v of values) {
        try {
          const rec = await su.collection('fchk').create({ [field]: v });
          await su.collection('fchk').delete(rec.id);
          out.push({ v, stored: rec[field] });
        } catch (e) { out.push({ v, status: e.status, error: e.response?.data?.[field] }); }
      }
      return out;
    };
    await step(r, 'field checks: options', async () => {
      const c = await su.collections.create({
        name: 'fchk', type: 'base', listRule: null,
        fields: [
          { name: 'url', type: 'url' }, { name: 'urlOnly', type: 'url', onlyDomains: ['example.com'] },
          { name: 'email', type: 'email' }, { name: 'emailExcept', type: 'email', exceptDomains: ['bad.com'] },
          { name: 'text', type: 'text' }, { name: 'editor', type: 'editor', maxSize: 10, convertURLs: true },
          { name: 'date', type: 'date', min: '2020-01-01 00:00:00.000Z', max: '2020-12-31T12:00:00Z' },
          { name: 'json', type: 'json', maxSize: 10 },
        ],
      });
      return c.fields.filter((f) => f.name !== 'id').map(({ id, ...rest }) => rest);
    });
    await step(r, 'field checks: url', () => fieldTry('url', ['ftp://example.com/x', 'example.com', 'HTTPS://EXAMPLE.COM', 'http://-a.com', 'https://example.com/a b', 'https://example.com:99999', 'mailto:a@b.com']));
    await step(r, 'field checks: url domains', () => fieldTry('urlOnly', ['https://example.com/x', 'https://EXAMPLE.com', 'https://example.com:443', 'https://user@example.com', 'example.com']));
    await step(r, 'field checks: email', () => fieldTry('email', ['"a"@x.com', '"a b"@x.com', '"a"."b"@x.com', 'a.@x.com', 'a@[1.2.3.4]', 'a@x.co1', 'a@-x.com']));
    await step(r, 'field checks: email domains', () => fieldTry('emailExcept', ['a@bad.com', 'a@BAD.COM', 'a@good.com']));
    await step(r, 'field checks: text and editor sizes', async () => ({
      text: (await fieldTry('text', ['x'.repeat(5000), 'x'.repeat(5001)])).map((x) => ({ ...x, v: x.v.length, stored: x.stored?.length })),
      editor: await fieldTry('editor', ['0123456789', '01234567890', 'éééééé']),
    }));
    await step(r, 'field checks: date limits', () => fieldTry('date', ['2019-12-31 23:59:59.999Z', '2020-01-01 00:00:00.000Z', '2020-12-31 12:00:00.001Z', '']));
    // SQLite keeps a json field's 5 as the integer 5, not as the text that was sent
    await step(r, 'json fields: every kind of value is read back', async () => {
      await su.collections.create({ name: 'jsons', type: 'base', fields: [{ name: 'data', type: 'json' }, { name: 'title', type: 'text' }] });
      const jsons = su.collection('jsons'), seen = [];
      for (const data of [5, -1.5, 0, 1e21, true, false, null, 'text', '', '7', [1, 'a', null], [], { a: { b: 1 } }, {}]) {
        const made = await jsons.create({ data }), one = await jsons.getOne(made.id), list = await jsons.getFullList({ filter: `id='${made.id}'` });
        seen.push([made.data, one.data, list[0].data, (await jsons.update(made.id, { title: 'x' })).data]);
      }
      return seen;
    });
    await step(r, 'field checks: json size', () => fieldTry('json', [{ a: 1 }, { a: 12345 }, 'abcdefgh', 'abcdefghi', 1234567890]));
    await step(r, 'field checks: id change', async () => {
      const rec = await su.collection('fchk').create({ id: 'fchkrecord00001' });
      const out = {};
      try { await su.collection('fchk').update(rec.id, { id: 'fchkrecord00002' }); } catch (e) { out.changed = { status: e.status, data: e.response?.data }; }
      out.same = (await su.collection('fchk').update(rec.id, { id: rec.id, text: 'kept' })).text;
      await su.collection('fchk').delete(rec.id);
      return out;
    });
    await step(r, 'field checks: custom ids', async () => {
      await su.collections.create({
        name: 'fchk_ids', type: 'base',
        fields: [{ name: 'id', type: 'text', primaryKey: true, system: true, required: true, pattern: '^.+$', min: 1, max: 40, autogeneratePattern: '[a-z0-9]{15}' }],
      });
      const out = [];
      for (const id of ['MixedCase1', 'mixedcase1', 'a/b', 'a b', 'con', 'COM1', 'aux1', 'ok-id_1']) {
        try { out.push({ id, created: (await su.collection('fchk_ids').create({ id })).id }); }
        catch (e) { out.push({ id, status: e.status, data: e.response?.data }); }
      }
      return out;
    });

    // Collection editing (B13): PATCH takes the whole field list (a field keeps its id when renamed, one left out is
    // removed with its column), collections rename with their views, and PocketBase's collection validator checks the
    // fields, their settings and the indexes. Text patterns are Go regexps: Go's syntax errors and Go's matching.
    const editErr = async (fn) => {
      try { return { ok: await fn() }; } catch (e) { return { status: e.status, message: e.response?.message, data: e.response?.data }; }
    };
    await step(r, 'collection edit: rename and remove fields, data kept', async () => {
      const c = await su.collections.create({
        name: 'cedit', type: 'base', listRule: '', viewRule: '',
        fields: [{ name: 'title', type: 'text' }, { name: 'body', type: 'editor' }, { name: 'score', type: 'number' }],
        indexes: ['CREATE INDEX idx_cedit_title ON cedit (title)'],
      });
      await su.collection('cedit').create({ title: 'Hello', body: '<p>x</p>', score: 5 });
      const [id, title, , score] = c.fields;
      const out = { indexUnchanged: await editErr(() => su.collections.update('cedit', { fields: [id, { ...title, name: 'heading' }, score] })) };
      const updated = await su.collections.update('cedit', {
        fields: [id, { ...title, name: 'heading' }, score, { name: 'extra', type: 'bool' }],
        indexes: ['CREATE INDEX idx_cedit_title ON cedit (heading)'],
      });
      out.fields = updated.fields.map((f) => [f.name, f.type, f.id]);
      out.indexes = updated.indexes;
      out.records = (await su.collection('cedit').getFullList()).map(({ id: _, created, updated: u, ...rest }) => rest);
      out.withoutIds = (await su.collections.update('cedit', { fields: [{ name: 'heading', type: 'text' }, { name: 'score', type: 'number' }] })).fields.map((f) => [f.name, f.id]);
      out.after = (await su.collection('cedit').getFullList()).map(({ id: _, created, updated: u, ...rest }) => rest);
      return out;
    });
    await step(r, 'collection edit: refused changes', async () => {
      const c = await su.collections.getOne('cedit');
      const users = await su.collections.getOne('users');
      return {
        type: await editErr(() => su.collections.update('cedit', { fields: c.fields.map((f) => (f.name === 'score' ? { ...f, type: 'text' } : f)) })),
        systemRemoved: await editErr(() => su.collections.update('users', { fields: users.fields.filter((f) => f.name !== 'verified') })),
        systemRenamed: await editErr(() => su.collections.update('users', { fields: users.fields.map((f) => (f.name === 'verified' ? { ...f, name: 'checked' } : f)) })),
        emailIndex: await editErr(() => su.collections.update('users', { indexes: users.indexes.filter((i) => !i.includes('email')) })),
        id: await editErr(() => su.collections.update('cedit', { id: 'otherid' })),
        system: await editErr(() => su.collections.update('cedit', { system: true })),
        fieldsNotAList: await editErr(() => su.collections.update('cedit', { fields: { name: 'x', type: 'text' } })),
      };
    });
    await step(r, 'collection edit: rename a collection, its views follow', async () => {
      await su.collections.create({ name: 'cedit_view', type: 'view', listRule: '', viewQuery: 'SELECT id, score FROM cedit' });
      const out = { renamed: (await su.collections.update('cedit', { name: 'cedit2' })).indexes };
      out.old = await editErr(() => su.collections.getOne('cedit'));
      out.view = (await su.collection('cedit_view').getFullList()).map(({ id: _, ...rest }) => rest);
      const c = await su.collections.getOne('cedit2');
      out.fieldRenamed = (await su.collections.update('cedit2', { fields: c.fields.map((f) => (f.name === 'score' ? { ...f, name: 'points' } : f)) })).fields.map((f) => f.name);
      out.viewAfter = { fields: (await su.collections.getOne('cedit_view')).fields.map((f) => f.name), rows: (await su.collection('cedit_view').getFullList()).map(({ id: _, ...rest }) => rest) };
      out.taken = await editErr(() => su.collections.update('cedit2', { name: 'USERS' }));
      await su.collections.delete('cedit_view');
      await su.collections.delete('cedit2');
      return out;
    });
    await step(r, 'collection edit: duplicate field names', () => editErr(() => su.collections.create({
      name: 'cedit_bad', type: 'base', fields: [{ name: 'a', type: 'text' }, { name: 'A', type: 'text' }, { name: 'n', type: 'number', min: 5, max: 2 }],
    })));
    await step(r, 'collection edit: field settings checks', () => editErr(() => su.collections.create({
      name: 'cedit_bad', type: 'base',
      fields: [
        { name: 'a', type: 'text' }, { name: 'expand', type: 'text' }, { name: 'x_via_y', type: 'text' },
        { name: 's', type: 'select', values: ['a', 'b'], maxSelect: 3 }, { name: 'n', type: 'number', min: 5, max: 2 },
        { name: 'r', type: 'relation', collectionId: 'missing' }, { name: 'p', type: 'password', min: 80, cost: 40 },
        { name: 'f', type: 'file', maxSelect: -1, thumbs: ['0x0', '100x', '10x10q'] }, { name: 'd', type: 'autodate', onCreate: false, onUpdate: false },
        { name: 'm', type: 'email', onlyDomains: ['a.com'], exceptDomains: ['b.com'] }, { name: 'u', type: 'url', onlyDomains: ['not a domain'] },
        { name: 'j', type: 'json', maxSize: -1 }, { name: 't', type: 'text', min: 5, max: 2, autogeneratePattern: 'abcdefghi' },
      ],
    })));
    await step(r, 'collection edit: index checks', async () => {
      const make = (indexes) => editErr(() => su.collections.create({ name: 'cedit_idx', type: 'base', fields: [{ name: 'a', type: 'text' }, { name: 'b', type: 'text' }], indexes }));
      return {
        invalid: await make(['CREATE INDEX nope']),
        duplicateName: await make(['CREATE INDEX idx_same ON x (a)', 'CREATE INDEX IDX_SAME ON x (b)']),
        duplicate: await make(['CREATE INDEX idx_one ON x (a)', 'CREATE INDEX idx_two ON x (a)']),
        missingColumn: await make(['CREATE INDEX idx_missing ON x (nope)']),
      };
    });
    await step(r, 'field patterns: Go regexp syntax', async () => {
      const out = {};
      for (const pattern of ['(', '[z-a]', 'a**', '\\1', '\\p{Foo}', '(?=a)', '(?P<>a)', 'a{1001}', '(?i)^\\p{Greek}+$', '\\Qa.b\\E']) {
        out[pattern] = await editErr(async () => (await su.collections.create({ name: 'cedit_rx', type: 'base', fields: [{ name: 't', type: 'text', pattern }] })).fields[1].pattern);
        await su.collections.delete('cedit_rx').catch(() => {});
      }
      return out;
    });
    await step(r, 'field patterns: Go matching', async () => {
      const patterns = { lower: '^[a-z]+$', digits: '^\\d+$', word: '\\bfoo\\b', fold: '(?i)^k$', two: '^.{2}$', greek: '^\\p{Greek}+$', space: '^\\s+$' };
      await su.collections.create({ name: 'cedit_rx', type: 'base', fields: Object.entries(patterns).map(([name, pattern]) => ({ name, type: 'text', pattern })) });
      const values = { lower: ['abc', 'abc\n'], digits: ['123', '١٢٣'], word: ['a foo', 'éfooé', '_foo'], fold: ['K', 'K'], two: ['😀😀', '😀'], greek: ['αβγ', 'µ'], space: [' \t', ' '] };
      const out = {};
      for (const [field, list] of Object.entries(values)) {
        out[field] = [];
        for (const v of list) out[field].push(await editErr(async () => (await su.collection('cedit_rx').create({ [field]: v }))[field]));
      }
      await su.collections.delete('cedit_rx');
      return out;
    });

    // Collection names in another letter case (B21): PocketBase finds a collection by its id, or by its name ignoring
    // case, on every route that takes one, in @collection filters and in "_via_" expands.
    await step(r, 'collection names: another letter case', async () => {
      const parent = await su.collections.create({ name: 'ccase', type: 'base', listRule: '', viewRule: '', createRule: '', fields: [{ name: 'title', type: 'text' }] });
      await su.collections.create({ name: 'ccase_c', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'parent', type: 'relation', collectionId: parent.id, maxSelect: 1 }] });
      const rec = await guest.collection('CCASE').create({ title: 'one' });
      await su.collection('ccase_c').create({ parent: rec.id });
      const out = {
        collection: await editErr(async () => (await su.collections.getOne('CCase')).name),
        list: await editErr(async () => (await guest.collection('CCASE').getList()).items.map((x) => [x.collectionName, x.title])),
        view: await editErr(async () => (await guest.collection('cCase').getOne(rec.id)).title),
        update: await editErr(async () => (await su.collection('CCASE').update(rec.id, { title: 'two' })).title),
        filter: await editErr(async () => (await su.collection('ccase_c').getList(1, 10, { filter: '@collection.CCASE.title = "two"' })).totalItems),
        viaExpand: await editErr(async () => Object.keys((await guest.collection('ccase').getOne(rec.id, { expand: 'CCASE_C_via_parent' })).expand ?? {})),
        authMethods: await editErr(async () => (await guest.collection('USERS').listAuthMethods()).password.enabled),
        rename: await editErr(async () => (await su.collections.update('ccase', { name: 'CCASE' })).name),
        afterRename: await editErr(async () => (await guest.collection('ccase').getList()).totalItems),
      };
      await su.collections.delete('ccase_c');
      await su.collections.delete('CCASE');
      return out;
    });

    // Collections scaffolds and truncate (B23): the new collection of each type, as PocketBase's admin UI starts one (the
    // auth indexes are named with a random id, and Go writes the three in random order), and every record of a
    // collection deleted through the model layer, with cascades; a view, a user and a missing collection refused.
    await step(r, 'scaffolds', async () => {
      const sc = await su.collections.getScaffolds();
      const random = /idx_tokenKey_([a-z0-9]{10})/.exec(JSON.stringify(sc))?.[1] ?? 'none';
      return Object.fromEntries(Object.keys(sc).sort().map((k) => {
        const { created, updated, ...rest } = sc[k];
        return [k, JSON.parse(JSON.stringify(rest).split(random).join('<random>'))];
      }));
    });
    await step(r, 'scaffolds: user', () => a.collections.getScaffolds());
    await step(r, 'truncate: records and cascades', async () => {
      const p = await su.collections.create({ name: 'trunc_p', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'title', type: 'text' }] });
      await su.collections.create({ name: 'trunc_c', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'p', type: 'relation', collectionId: p.id, maxSelect: 1, cascadeDelete: true }] });
      await su.collections.create({ name: 'trunc_v', type: 'view', listRule: '', viewRule: '', viewQuery: 'SELECT id, title FROM trunc_p' });
      for (const t of ['a', 'b', 'c']) {
        const x = await su.collection('trunc_p').create({ title: t });
        await su.collection('trunc_c').create({ p: x.id });
      }
      const out = {
        view: await editErr(() => su.collections.truncate('trunc_v')),
        user: await editErr(() => a.collections.truncate('trunc_p')),
        missing: await editErr(() => su.collections.truncate('trunc_nope')),
        truncate: await editErr(() => su.collections.truncate('TRUNC_P')),
        parents: (await su.collection('trunc_p').getList()).totalItems,
        children: (await su.collection('trunc_c').getList()).totalItems,
        again: await editErr(() => su.collections.truncate('trunc_p')),
      };
      await su.collections.delete('trunc_v');
      await su.collections.delete('trunc_c');
      await su.collections.delete('trunc_p');
      return out;
    });

    // Collections import (PUT /api/collections/import, B10): new collections that refer to each other, a view saved
    // after its source, a failed check that keeps nothing, an update by name, and deleteMissing given every other
    // collection as the export lists it (so only the two left out are deleted).
    const imported = async () => (await su.collections.getFullList({ filter: 'name ~ "imp_"', sort: 'name' })).map((c) => ({
      name: c.name, type: c.type, listRule: c.listRule, viewRule: c.viewRule, indexes: c.indexes, viewQuery: c.viewQuery,
      fields: c.fields.map((f) => ({ name: f.name, type: f.type, required: f.required, max: f.max, maxSelect: f.maxSelect, collectionId: f.collectionId })),
    }));
    await step(r, 'import: guest', () => guest.collections.import([{ name: 'imp_x' }]));
    await step(r, 'import: user', () => a.collections.import([{ name: 'imp_x' }]));
    await step(r, 'import: no collections', () => su.collections.import([]));
    await step(r, 'import: new collections', async () => {
      await su.collections.import([
        { name: 'imp_view', type: 'view', listRule: '', viewRule: '', viewQuery: 'SELECT id, title, author FROM imp_posts' },
        { name: 'imp_posts', type: 'base', listRule: '', viewRule: '', indexes: ['CREATE INDEX idx_imp_posts_title ON imp_posts (title)'],
          fields: [{ name: 'title', type: 'text', required: true, max: 80 }, { name: 'author', type: 'relation', collectionId: 'impauthors00001', maxSelect: 1 }] },
        { id: 'impauthors00001', name: 'imp_authors', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'name', type: 'text' }] },
      ]);
      return imported();
    });
    await step(r, 'import: records in imported collections', async () => {
      const au = await su.collection('imp_authors').create({ name: 'Ann' });
      await su.collection('imp_posts').create({ title: 'Hello', author: au.id });
      return guest.collection('imp_view').getList(1, 10, { expand: 'author', fields: 'title,expand.author.name' });
    });
    await step(r, 'import: a failed check keeps nothing', () => su.collections.import([
      { name: 'imp_more', type: 'base' },
      { name: 'imp_posts', listRule: 'nope = 1' },
    ]));
    await step(r, 'import: after the failed check', imported);
    await step(r, 'import: an update by name', async () => {
      await su.collections.import([{ name: 'imp_posts', listRule: null, fields: [{ name: 'title', type: 'text', required: true, max: 120 }, { name: 'rating', type: 'number' }] }]);
      return { collections: await imported(), records: (await su.collection('imp_posts').getFullList()).map((x) => ({ title: x.title, rating: x.rating, author: !!x.author })) };
    });
    await step(r, 'import: deleteMissing', async () => {
      const keep = (await su.collections.getFullList()).filter((c) => c.name !== 'imp_view' && c.name !== 'imp_posts');
      await su.collections.import(keep, true);
      const after = await su.collections.getFullList();
      return { gone: ['imp_view', 'imp_posts'].filter((n) => !after.some((c) => c.name === n)), count: after.length === keep.length, collections: await imported() };
    });

    // Batch API (POST /api/batch). The SDK sends it as multipart with @jsonPayload; raw JSON is used for the
    // validation cases. Ids are fixed so later items can refer to records created earlier in the same batch.
    const rawBatch = async (body, token = '') => {
      const res = await fetch(base + '/api/batch', { method: 'POST', headers: { 'content-type': 'application/json', ...(token ? { authorization: token } : {}) }, body: JSON.stringify(body) });
      return { status: res.status, body: await res.json() };
    };
    const send = (pb, build) => { const batch = pb.createBatch(); build(batch); return batch.send(); };
    await step(r, 'batch disabled by default', () => send(a, (x) => x.collection('posts').create({ title: 'x', author: aId })));
    await step(r, 'batch enable', async () => (await su.settings.update({ batch: { enabled: true, maxRequests: 4, timeout: 30, maxBodySize: 0 } })).batch);
    await step(r, 'batch validation errors', async () => ({
      empty: await rawBatch({}),
      notArray: await rawBatch({ requests: {} }),
      tooMany: await rawBatch({ requests: Array.from({ length: 5 }, () => ({ method: 'POST', url: '/api/collections/posts/records' })) }),
      items: await rawBatch({ requests: [{}, { method: 'post', url: '/x' }, { method: 'POST', url: 'a'.repeat(2001) }, { method: 'GET', url: '/x' }] }),
      bodyNotObject: await rawBatch({ requests: [{ method: 'POST', url: '/api/collections/posts/records', body: [1] }] }),
    }));
    await step(r, 'batch unknown action (first and later item)', async () => ({
      first: await rawBatch({ requests: [{ method: 'GET', url: '/api/health' }] }, a.authStore.token),
      later: await rawBatch({ requests: [{ method: 'POST', url: '/api/collections/posts/records', body: { title: 'x', author: aId } }, { method: 'GET', url: '/api/health' }] }, a.authStore.token),
    }));
    await step(r, 'batch create, upsert, update, fields and expand', () => send(a, (x) => {
      x.collection('posts').create({ id: 'batchpost000001', title: 'Batch one', author: aId });
      x.collection('posts').upsert({ id: 'batchpost000002', title: 'Batch two', author: aId }, { query: { fields: 'id,title' } });
      x.collection('posts').upsert({ id: 'batchpost000001', title: 'Batch one upserted' }, { query: { expand: 'author' } });
      x.collection('posts').update('batchpost000002', { 'views+': 5 }, { query: { fields: '*,title:excerpt(5,true)' } });
    }));
    await step(r, 'batch delete (superuser) and delete rule (user)', async () => ({
      superuser: await send(su, (x) => x.collection('posts').delete('batchpost000002')),
      user: await send(a, (x) => x.collection('posts').delete('batchpost000001')).catch((e) => ({ status: e.status, body: e.response })),
    }));
    await step(r, 'batch failure rolls back every item', async () => {
      const res = await send(a, (x) => {
        x.collection('posts').create({ title: 'Rolled back', author: aId });
        x.collection('posts').update('batchpost000001', { title: 'Rolled back too' });
        x.collection('notes').create({ title: 'not mine', owner: bId });
      }).catch((e) => ({ status: e.status, body: e.response }));
      const left = await su.collection('posts').getList(1, 10, { filter: 'title ~ "Rolled back"' });
      return { res, left: left.totalItems, kept: (await su.collection('posts').getOne('batchpost000001')).title };
    });
    await step(r, 'batch rules use the caller (guest)', () => send(guest, (x) => x.collection('posts').create({ title: 'anon', author: aId })));
    await step(r, 'batch @request.context and item headers', async () => {
      await su.collections.create({ name: 'batch_only', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'title', type: 'text' }],
        createRule: '@request.context = "batch" && @request.headers.x_compat = "yes"' });
      return {
        direct: await a.collection('batch_only').create({ title: 'direct' }, { headers: { 'X-Compat': 'yes' } }).catch((e) => [e.status, e.response]),
        batchWithHeader: await send(a, (x) => x.collection('batch_only').create({ title: 'batch' }, { headers: { 'X-Compat': 'yes' } })),
        batchWithout: await send(a, (x) => x.collection('batch_only').create({ title: 'batch' })).catch((e) => [e.status, e.response]),
      };
    });
    await step(r, 'batch files (multipart)', () => send(a, (x) => {
      x.collection('notes').create({ title: 'Batch file', owner: aId, attachment: new File([png], 'batch.png', { type: 'image/png' }) });
      x.collection('notes').create({ title: 'Batch no file', owner: aId });
    }));
    await step(r, 'batch realtime events only after commit', async () => {
      // Counts only this step's titles: PocketBase can deliver the previous step's events late.
      const mine = (list) => list.filter((e) => /^Batch (event|no event)/.test(e.record.title));
      await send(a, (x) => {
        x.collection('notes').create({ title: 'Batch event note', owner: aId });
        x.collection('posts').create({ title: 'Batch event post', author: aId });
      });
      await send(a, (x) => {
        x.collection('notes').create({ title: 'Batch no event', owner: aId });
        x.collection('notes').create({ title: 'not mine', owner: bId });
      }).catch(() => null);
      await sleep(400);
      const brief = (list) => list.map((e) => `${e.action}:${e.record.title}`).sort();
      return { su: brief(mine(events.su)), guestPosts: brief(mine(events.guest)) };
    });
    await step(r, 'batch body limit (batch.maxBodySize)', async () => {
      await su.settings.update({ batch: { maxBodySize: 10 } });
      const res = await send(a, (x) => x.collection('posts').create({ title: 'too big', author: aId })).catch((e) => ({ status: e.status, body: e.response }));
      await su.settings.update({ batch: { maxBodySize: 0 } });
      return res;
    });
    await step(r, 'batch timeout (batch.timeout) rolls back', async () => {
      // 100 sign-ups hash 100 passwords with bcrypt (tens of ms each), so 1 s always runs out.
      await su.settings.update({ batch: { maxRequests: 100, timeout: 1 } });
      const res = await send(guest, (x) => {
        for (let i = 0; i < 100; i++) x.collection('users').create({ email: `timeout${i}@example.test`, password: 'Password-123', passwordConfirm: 'Password-123' });
      }).catch((e) => ({ status: e.status, body: e.response }));
      await su.settings.update({ batch: { maxRequests: 4, timeout: 30 } });
      return { res, created: (await su.collection('users').getList(1, 1, { filter: 'email ~ "timeout"' })).totalItems };
    });

    // Collection schema change at runtime
    await step(r, 'add field to notes', async () => {
      const c = await su.collections.getOne('notes');
      const u = await su.collections.update('notes', { fields: [...c.fields, { name: 'color', type: 'text' }] });
      return { status: 200, body: u.fields.map((f) => f.name) };
    });
    await step(r, 'create with new field', async () => (await a.collection('notes').create({ title: 'colored', owner: aId, color: 'red' })).color);
    await step(r, 'collection with bad rule', () => su.collections.create({ name: 'bad', type: 'base', fields: [{ name: 't', type: 'text' }], listRule: 'nope = 1' }));
    // B9 step 4: collections are saved through the model layer, with PocketBase's defaults and id checks.
    await step(r, 'collection with an empty type is a base one', async () => {
      const c = await su.collections.create({ name: 'm_emptytype', type: '' });
      await su.collections.delete(c.id);
      return { status: 200, body: { id: c.id, type: c.type, fields: c.fields.map((f) => f.name) } };
    });
    await step(r, 'collection with a taken id', () => su.collections.create({ id: '_pb_users_auth_', name: 'm_takenid', type: 'base' }));
    await step(r, 'the collection whose id was asked for is unchanged', async () => (await su.collections.getOne('_pb_users_auth_')).name);

    // B4: filter and rule parity (@collection, _via_, multi-relations, strftime, geoPoint, :changed, body modifiers,
    // superuser-only filter fields, realtime subscription options) and view collections
    const b4 = {};
    const titles = (l) => l.items.map((x) => x.title);
    await step(r, 'b4 schema (relations, geoPoint, date)', async () => {
      const au = await su.collections.create({ name: 'b4authors', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'name', type: 'text' }] });
      const po = await su.collections.create({
        name: 'b4posts', type: 'base', listRule: '', viewRule: '',
        createRule: '@request.auth.id != "" && @request.body.title:lower != "forbidden" && @request.body.editors:length <= 2',
        updateRule: '@request.auth.id != "" && @request.body.n:changed = false',
        fields: [{ name: 'title', type: 'text' }, { name: 'author', type: 'relation', collectionId: au.id, maxSelect: 1 },
          { name: 'editors', type: 'relation', collectionId: au.id, maxSelect: 5 }, { name: 'n', type: 'number' },
          { name: 'd', type: 'date' }, { name: 'loc', type: 'geoPoint' }],
      });
      return po.fields.map((f) => [f.name, f.type]);
    });
    await step(r, 'b4 records with geoPoint', async () => {
      for (const name of ['Ann', 'Ben', 'Cid']) b4[name] = (await su.collection('b4authors').create({ name })).id;
      const mk = (title, author, editors, n, d, loc) => a.collection('b4posts').create({ title, author: b4[author], editors: editors.map((e) => b4[e]), n, d, loc });
      return [
        (await mk('sofia', 'Ann', ['Ben'], 1, '2024-03-05 10:00:00.000Z', { lon: 23.3219, lat: 42.6977 })).loc,
        (await mk('plovdiv', 'Ann', ['Ben', 'Cid'], 5, '2024-07-01 00:00:00.000Z', { lon: 24.7453, lat: 42.1354 })).loc,
        (await mk('london', 'Ben', [], 9, '2025-03-20 12:30:00.000Z', { lon: -0.1276, lat: 51.5072 })).loc,
      ];
    });
    for (const [name, filter, sort] of [
      ['@collection join', '@collection.b4authors.name ?= "Ben" && @collection.b4authors.id ?= author', 'title'],
      ['multi-relation any-of', 'editors.name ?= "Cid"', 'title'],
      ['multi-relation all-of', 'editors.name = "Ben"', 'title'],
      ['strftime', "strftime('%Y-%m', d) = '2024-03' || strftime('%w', d) = '4'", 'title'],
      ['geoDistance', 'geoDistance(loc.lon, loc.lat, 23.3219, 42.6977) < 200', 'title'],
      ['sort by geoDistance (400: sort is split on commas)', 'loc.lat > 0', 'geoDistance(loc.lon, loc.lat, -0.1276, 51.5072)'],
      ['sort by geoPoint path', 'loc.lat > 0', '-loc.lat'],
      ['geoPoint path', 'loc.lat > 45 || loc.lon < 0', 'title'],
    ]) await step(r, `b4 filter ${name}`, async () => titles(await su.collection('b4posts').getList(1, 50, { filter, sort })));
    await step(r, 'b4 filter _via_ back-relation', async () => (await su.collection('b4authors').getList(1, 50, { filter: 'b4posts_via_author.n ?> 3', sort: 'name' })).items.map((x) => x.name));
    await step(r, 'b4 expand _via_ back-relation', async () => (await su.collection('b4authors').getList(1, 50, { sort: 'name', expand: 'b4posts_via_editors' }))
      .items.map((x) => [x.name, (x.expand?.b4posts_via_editors ?? []).map((p) => p.title).sort()]));
    // PocketBase 0.43.1: only superusers can expand a hidden relation field, or a back-relation whose field is hidden
    // (the path is left out and logged); the visible relation beside it still expands.
    const hxNames = (l, key) => l.items.map((x) => [x.name, key in x, Object.keys(x.expand ?? {}).sort()]);
    await step(r, 'hidden relation schema', async () => {
      const t = await su.collections.create({ name: 'hx_tags', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'name', type: 'text' }] });
      const it = await su.collections.create({
        name: 'hx_items', type: 'base', listRule: '', viewRule: '',
        fields: [{ name: 'name', type: 'text' }, { name: 'tag', type: 'relation', collectionId: t.id, maxSelect: 1, hidden: true },
          { name: 'open', type: 'relation', collectionId: t.id, maxSelect: 1 }],
      });
      const t1 = await su.collection('hx_tags').create({ name: 't1' });
      await su.collection('hx_items').create({ name: 'i1', tag: t1.id, open: t1.id });
      return it.fields.map((f) => [f.name, f.hidden]);
    });
    await step(r, 'hidden relation expand (user)', async () => hxNames(await a.collection('hx_items').getList(1, 50, { expand: 'tag,open', sort: 'name' }), 'tag'));
    await step(r, 'hidden relation expand (superuser)', async () => hxNames(await su.collection('hx_items').getList(1, 50, { expand: 'tag,open', sort: 'name' }), 'tag'));
    await step(r, 'hidden back-relation expand (guest)', async () =>
      hxNames(await guest.collection('hx_tags').getList(1, 50, { expand: 'hx_items_via_tag,hx_items_via_open', sort: 'name' }), 'name'));
    await step(r, 'hidden back-relation expand (superuser)', async () =>
      hxNames(await su.collection('hx_tags').getList(1, 50, { expand: 'hx_items_via_tag,hx_items_via_open', sort: 'name' }), 'name'));
    await step(r, 'b4 user filter by @collection (403)', () => a.collection('b4posts').getList(1, 50, { filter: '@collection.b4authors.name = "Ann"' }));
    await step(r, 'b4 user sort by @request (403)', () => a.collection('b4posts').getList(1, 50, { sort: '@request.auth.id' }));
    await step(r, 'b4 create rule :lower blocks', () => a.collection('b4posts').create({ title: 'ForBidden' }));
    await step(r, 'b4 create rule :length blocks', () => a.collection('b4posts').create({ title: 'x', editors: [b4.Ann, b4.Ben, b4.Cid] }));
    await step(r, 'b4 update rule :changed blocks', async () => {
      const p = await su.collection('b4posts').getFirstListItem('title = "sofia"');
      return a.collection('b4posts').update(p.id, { n: 2 });
    });
    await step(r, 'b4 update rule :changed allows same value', async () => {
      const p = await su.collection('b4posts').getFirstListItem('title = "sofia"');
      return (await a.collection('b4posts').update(p.id, { n: 1, title: 'sofia' })).n;
    });
    await step(r, 'b4 geoPoint out of range', () => a.collection('b4posts').create({ title: 'bad', loc: { lon: 0, lat: 91 } }));
    await step(r, 'b4 realtime subscription filter and fields', async () => {
      const rt = client(base);
      const got = [];
      await rt.collection('b4posts').subscribe('*', (e) => got.push([e.action, e.record.title, Object.keys(e.record).sort().join(',')]), { filter: 'n > 3', fields: 'id,title' });
      await a.collection('b4posts').create({ title: 'rt-low', n: 1 });
      await a.collection('b4posts').create({ title: 'rt-high', n: 7 });
      for (let i = 0; i < 30 && got.length < 1; i++) await sleep(100);
      await sleep(300);
      await rt.realtime.unsubscribe();
      return got;
    });
    await step(r, 'b4 realtime filter on a hidden field: superusers only', async () => {
      const hid = await su.collections.create({ name: 'b4hidden', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'title', type: 'text' }, { name: 'code', type: 'text', hidden: true }] });
      const got = [], clients = [client(base), client(base)];
      clients[0].authStore.save(su.authStore.token, su.authStore.record);
      for (const [i, c] of clients.entries()) await c.collection('b4hidden').subscribe('*', (e) => got.push([i ? 'guest' : 'superuser', e.record.title]), { filter: 'code = "x"' });
      await su.collection('b4hidden').create({ title: 'other', code: 'y' });
      await su.collection('b4hidden').create({ title: 'match', code: 'x' });
      for (let i = 0; i < 30 && got.length < 1; i++) await sleep(100);
      await sleep(300);
      for (const c of clients) await c.realtime.unsubscribe();
      await su.collections.delete(hid.id);
      return got;
    });
    await step(r, 'b4 view create (fields from query)', () => su.collections.create({
      name: 'b4stats', type: 'view', listRule: '', viewRule: '',
      viewQuery: 'SELECT a.id, a.name, COUNT(p.id) AS posts, TOTAL(p.n) AS total_n, MAX(p.d) AS last_d FROM b4authors a LEFT JOIN b4posts p ON p.author = a.id GROUP BY a.id',
    }));
    await step(r, 'b4 view list (filter, sort)', async () => (await guest.collection('b4stats').getList(1, 50, { filter: 'posts > 0', sort: '-total_n' })).items);
    await step(r, 'b4 view one record', () => guest.collection('b4stats').getOne(b4.Ben));
    await step(r, 'b4 view create record (400)', () => su.collection('b4stats').create({ name: 'x' }));
    await step(r, 'b4 view query without id', () => su.collections.create({ name: 'b4bad', type: 'view', viewQuery: 'SELECT name FROM b4authors' }));
    await step(r, 'b4 view with a create rule', () => su.collections.create({ name: 'b4bad', type: 'view', viewQuery: 'SELECT id FROM b4authors', createRule: '' }));
    await step(r, 'b4 file through a view', async () => {
      const note = await a.collection('notes').create({ title: 'view file', owner: aId, attachment: new File([png], 'View.png', { type: 'image/png' }) });
      await su.collections.create({ name: 'b4files', type: 'view', listRule: '', viewRule: '', viewQuery: 'SELECT id, title, attachment FROM notes' });
      const rec = await guest.collection('b4files').getOne(note.id);
      const res = await fetch(guest.files.getURL(rec, rec.attachment));
      return [res.status, res.headers.get('content-type'), (await res.arrayBuffer()).byteLength];
    });
    await step(r, 'b4 delete collection used by a view (400)', () => su.collections.delete('b4authors'));
    await step(r, 'b4 collections list filter + sort', async () => (await su.collections.getList(1, 50, { filter: 'type = "view" || name ~ "b4"', sort: '-type,name' })).items.map((c) => [c.name, c.type]));

    // B5: stored upload names, upload validation, served headers, Range and conditional requests, thumbnails,
    // protected files with file tokens. tests/probe/files-probe.mjs covers many more cases.
    await su.collections.create({
      name: 'b5files', type: 'base',
      listRule: 'owner = @request.auth.id', viewRule: 'owner = @request.auth.id', createRule: '@request.auth.id != ""', updateRule: 'owner = @request.auth.id',
      fields: [
        { name: 'owner', type: 'relation', collectionId: (await su.collections.getOne('users')).id, maxSelect: 1 },
        { name: 'docs', type: 'file', maxSelect: 2, maxSize: 100_000, thumbs: ['20x0', '30x30f', '30x30t'] },
        { name: 'one', type: 'file', maxSelect: 1, maxSize: 100_000 },
        { name: 'small', type: 'file', maxSelect: 1, maxSize: 10 },
        { name: 'typed', type: 'file', maxSelect: 1, mimeTypes: ['image/png', 'application/x-gzip', 'text/plain'] },
        { name: 'sec', type: 'file', maxSelect: 1, protected: true },
      ],
    });
    const masked = (n) => n.replace(/_[a-z0-9]{10}(?=\.|$)/, '_<r>');
    const b5form = (parts, extra = {}) => {
      const fd = new FormData();
      for (const [field, bytes, name] of parts) fd.append(field, new Blob([bytes]), name);
      for (const [k, v] of Object.entries(extra)) fd.append(k, v);
      return fd;
    };
    const gz = Buffer.from('1f8b0800000000000003cb48cdc9c95728cf2fca49e10200d9c3ea0e0c000000', 'hex');
    const b5 = await step(r, 'b5 upload names', async () => {
      const rec = await a.collection('b5files').create(b5form([
        ['docs', png, 'My Photo.PNG'], ['docs', gz, 'archive.tar.gz'], ['one', png, 'noext'], ['sec', Buffer.from('secret text\n'), 'Secret Notes.txt'],
      ], { owner: aId }));
      return { docs: rec.docs.map(masked), one: masked(rec.one), sec: masked(rec.sec), id: rec.id };
    });
    const b5rec = await su.collection('b5files').getOne(b5.body.id);
    await step(r, 'b5 file too big', () => a.collection('b5files').create(b5form([['small', Buffer.from('more than ten bytes'), 'Big File.txt']], { owner: aId })));
    await step(r, 'b5 file type not allowed', () => a.collection('b5files').create(b5form([['typed', Buffer.from('<html><body>x</body></html>'), 'page.png']], { owner: aId })));
    await step(r, 'b5 file type via alias', async () => masked((await a.collection('b5files').create(b5form([['typed', gz, 'data.gz']], { owner: aId }))).typed));
    await step(r, 'b5 too many files', () => a.collection('b5files').create(b5form([['docs', 'x', 'a.txt'], ['docs', 'y', 'b.txt'], ['docs', 'z', 'c.txt']], { owner: aId })));
    await step(r, 'b5 single field keeps the last upload', async () => masked((await a.collection('b5files').create(b5form([['one', 'x', 'first.txt'], ['one', 'y', 'second.txt']], { owner: aId }))).one));
    await step(r, 'b5 unknown file name', () => a.collection('b5files').update(b5rec.id, { docs: ['nope.txt'] }));
    await step(r, 'b5 update: upload by name replaces, field+ appends', async () => {
      const tmp = await a.collection('b5files').create(b5form([['docs', 'x', 'old.txt']], { owner: aId }));
      const replaced = await a.collection('b5files').update(tmp.id, b5form([['docs', 'y', 'new.txt']]));
      const appended = await a.collection('b5files').update(tmp.id, b5form([['docs+', 'z', 'more.txt']]));
      return [replaced.docs.map(masked), appended.docs.map(masked)];
    });

    const b5url = (name, query = {}) => a.files.getURL(b5rec, name, query);
    const served = async (url, init) => {
      const res = await fetch(url, init);
      const buf = Buffer.from(await res.arrayBuffer());
      const h = Object.fromEntries(['content-type', 'content-disposition', 'content-security-policy', 'cache-control', 'accept-ranges', 'content-range', 'x-frame-options']
        .map((k) => [k, res.headers.get(k)]).filter(([, v]) => v !== null).map(([k, v]) => [k, k === 'content-disposition' ? masked(v) : v]));
      const body = h['content-type']?.startsWith('image/png') ? pngSize(buf) : h['content-type']?.startsWith('application/json') ? JSON.parse(buf.toString()) : buf.length;
      return { status: res.status, body: { headers: h, lastModified: res.headers.has('last-modified'), body } };
    };
    await step(r, 'b5 serve png (inline, headers)', () => served(b5url(b5rec.docs[0])));
    await step(r, 'b5 serve gzip (attachment)', () => served(b5url(b5rec.docs[1])));
    await step(r, 'b5 serve png ?download=1', () => served(b5url(b5rec.docs[0], { download: 1 })));
    await step(r, 'b5 HEAD', () => served(b5url(b5rec.docs[0]), { method: 'HEAD' }));
    await step(r, 'b5 range', () => served(b5url(b5rec.docs[1]), { headers: { Range: 'bytes=2-5' } }));
    await step(r, 'b5 range not satisfiable', () => served(b5url(b5rec.docs[1]), { headers: { Range: 'bytes=500-' } }));
    await step(r, 'b5 if-modified-since (304)', async () => {
      const lastModified = (await fetch(b5url(b5rec.docs[0]))).headers.get('last-modified');
      return served(b5url(b5rec.docs[0]), { headers: { 'If-Modified-Since': lastModified } });
    });
    for (const thumb of ['20x0', '30x30f', '30x30t', '100x100', '33x33']) await step(r, `b5 thumb ${thumb}`, () => served(b5url(b5rec.docs[0], { thumb })));
    await step(r, 'b5 thumb of a non-image', () => served(b5url(b5rec.docs[1], { thumb: '20x0' })));
    await step(r, 'b5 file of an unknown collection', () => served(`${base}/api/files/nope/${b5rec.id}/${b5rec.docs[0]}`));
    await step(r, 'b5 POST to a file URL', () => served(b5url(b5rec.docs[0]), { method: 'POST' }));
    await step(r, 'b5 GET an unknown API route', () => served(`${base}/api/no-such-route`));
    // PocketBase 0.43.2's security fix: a refused create whose id names another record's file deleted that file
    // (tests/probe/file-ids-probe.mjs has every case)
    await step(r, 'b5 a refused create leaves another record\'s files alone', async () => {
      const file = b5rec.docs[1], ids = [`${b5rec.id}/${file}`, `./${b5rec.id}/${file}`, b5rec.id];
      const answers = [];
      for (const id of ids) answers.push(await a.collection('b5files').create(b5form([['one', 'x', 'new.txt']], { id, owner: aId })).then(() => 'created', (e) => [e.status, e.response.data]));
      await sleep(100);
      return { status: 200, body: [answers, (await served(b5url(file))).status, (await served(b5url(b5rec.docs[0]))).status] };
    });

    // the public folder (tests/probe/public-files-probe.mjs has every case)
    await step(r, 'public file: index.html, and a type read from the content', async () => {
      const [page, noext] = [await served(`${base}/`), await served(`${base}/noext`)];
      return { status: page.status, body: [page, noext] };
    });
    await step(r, 'public file: range', () => served(`${base}/noext`, { headers: { Range: 'bytes=2-5' } }));
    await step(r, 'public file: if-modified-since (304)', async () => {
      const lastModified = (await fetch(`${base}/`)).headers.get('last-modified');
      return served(`${base}/`, { headers: { 'If-Modified-Since': lastModified } });
    });
    await step(r, 'public file: if-match fails (412)', () => served(`${base}/`, { headers: { 'If-Match': '"x"' } }));

    await step(r, 'b5 protected file, no token', () => served(b5url(b5rec.sec)));
    await step(r, 'b5 protected file, owner token', async () => served(b5url(b5rec.sec, { token: await a.files.getToken() })));
    await step(r, 'b5 protected file, other user token', async () => served(b5url(b5rec.sec, { token: await b.files.getToken() })));
    await step(r, 'b5 protected file, superuser token', async () => served(b5url(b5rec.sec, { token: await su.files.getToken() })));
    await step(r, 'b5 protected file, auth header only', () => served(b5url(b5rec.sec), { headers: { Authorization: a.authStore.token } }));
    await step(r, 'b5 protected file, auth token as ?token', () => served(b5url(b5rec.sec, { token: a.authStore.token })));

    // S3 storage for record files and backups. Each server gets its own fake S3 (tests/lib/s3.mjs, signatures checked,
    // list pages of 2 so paging is used). Its port and the random test prefix are masked; the bucket's contents are compared too.
    const s3 = await startS3({ buckets: ['files', 'backups'], pageCap: 2 });
    try {
      const s3cfg = (extra = {}) => ({ enabled: true, bucket: 'files', region: s3.region, endpoint: s3.url, accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true, ...extra });
      const unport = (v) => (v === undefined ? v : JSON.parse(JSON.stringify(v).replaceAll(s3.url, 'http://<s3>').replace(/[ps]b_settings_test_[A-Za-z0-9]{5}/g, '<test>')));
      const s3step = (name, fn) => step(r, name, async () => {
        try { return unport(await fn()); } catch (e) { if (e?.response) e.response = unport(e.response); throw e; }
      });
      const objects = (bucket = 'files') => s3.keys(bucket).map((k) => {
        const o = s3.object(bucket, k);
        // Thumbs by their dimensions: the PNG encoders compress differently (tests/probe/png-thumbs-probe.mjs compares pixels).
        const size = k.includes('/thumbs_') ? pngSize(o.body) : o.body.length;
        return { key: k.replace(/^pbc_\d+\/[a-z0-9]{15}\//, '<col>/<rec>/').replace(/_[a-z0-9]{10}(?=\.)/g, '_<r>'), type: o.type, meta: o.meta, size };
      }).sort((x, y) => (x.key < y.key ? -1 : 1));
      const settle = async (done) => { for (let i = 0; i < 50 && !done(); i++) await sleep(100); }; // background cleanup
      const down = async (fn) => { s3.state.down = true; try { return await fn(); } finally { s3.state.down = false; } };

      await s3step('s3 test, not enabled', () => su.settings.testS3('storage'));
      await s3step('s3 test, no filesystem', () => su.send('/api/settings/test/s3', { method: 'POST', body: {} }));
      await s3step('s3 enable for files', async () => (await su.settings.update({ s3: s3cfg() })).s3);
      await s3step('s3 test storage', () => su.settings.testS3('storage'));
      await su.settings.update({ s3: s3cfg({ secret: 'wrong-secret' }) });
      await s3step('s3 test, wrong secret', () => su.settings.testS3('storage'));
      await su.settings.update({ s3: s3cfg({ bucket: 'missing' }) });
      await s3step('s3 test, missing bucket', () => su.settings.testS3('storage'));
      await su.settings.update({ s3: s3cfg({ endpoint: 'http://127.0.0.1:9' }) });
      await s3step('s3 test, closed port', () => su.settings.testS3('storage'));
      await su.settings.update({ s3: s3cfg() });
      await s3step('s3 test, server error', () => down(() => su.settings.testS3('storage')));
      await s3step('s3 test leaves nothing behind', () => objects());

      await s3step('s3 collection with a file field', async () => (await su.collections.create({
        name: 's3files', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '',
        fields: [{ name: 'title', type: 'text' }, { name: 'docs', type: 'file', maxSelect: 5, maxSize: 10 << 20, thumbs: ['20x20'] }],
      })).name);
      const big = Buffer.alloc(7 << 20, 7); // over PocketBase's 6 MB multipart threshold
      const s3rec = (await s3step('s3 create with files (one multipart)', () => su.collection('s3files').create(
        b5form([['docs', png, 'photo.png'], ['docs', Buffer.from('some notes\n'), 'notes.txt'], ['docs', big, 'big.bin']], { title: 'first' })))).body;
      await s3step('s3 objects after create', () => objects());
      const s3url = (name, query = {}) => su.files.getURL(s3rec, name, query);
      const s3file = (prefix) => s3rec.docs.find((n) => n.startsWith(prefix));
      await s3step('s3 serve png', () => served(s3url(s3file('photo'))));
      await s3step('s3 serve text, range', () => served(s3url(s3file('notes')), { headers: { Range: 'bytes=2-5' } }));
      await s3step('s3 serve if-modified-since (304)', async () => {
        const lastModified = (await fetch(s3url(s3file('notes')))).headers.get('last-modified');
        return served(s3url(s3file('notes')), { headers: { 'If-Modified-Since': lastModified } });
      });
      await s3step('s3 serve big file', () => served(s3url(s3file('big'))));
      await s3step('s3 thumb 20x20', () => served(s3url(s3file('photo'), { thumb: '20x20' })));
      await s3step('s3 thumb 100x100 (default size)', () => served(s3url(s3file('photo'), { thumb: '100x100' })));
      await s3step('s3 thumb of a non-image', () => served(s3url(s3file('notes'), { thumb: '20x20' })));
      await s3step('s3 objects after thumbs', () => objects());
      await s3step('s3 update: remove the png, add a file', async () => (await su.collection('s3files').update(s3rec.id,
        b5form([['docs+', Buffer.from('added\n'), 'added.txt']], { 'docs-': s3file('photo') }))).docs);
      await s3step('s3 objects after update (old file and thumbs gone)', () => objects());
      await s3step('s3 serve while S3 is down', () => down(() => served(s3url(s3file('notes')))));
      await s3step('s3 create while S3 is down', () => down(() => su.collection('s3files').create(b5form([['docs', Buffer.from('y\n'), 'y.txt']]))));
      await s3step('s3 objects after a failed create', () => objects());
      await s3step('s3 delete record', () => su.collection('s3files').delete(s3rec.id));
      await s3step('s3 objects after record delete', async () => { await settle(() => objects().length === 0); return objects(); });
      await s3step('s3 create, then delete the collection', async () => {
        await su.collection('s3files').create(b5form([['docs', Buffer.from('x\n'), 'keep.txt']]));
        const before = objects().length;
        await su.collections.delete('s3files');
        await settle(() => objects().length === 0);
        return { before, after: objects() };
      });

      await s3step('s3 enable for backups', async () => (await su.settings.update({ backups: { s3: s3cfg({ bucket: 'backups' }) } })).backups);
      await s3step('s3 test backups', () => su.settings.testS3('backups'));
      await s3step('s3 backup create', () => su.backups.create('zz_s3.zip'));
      await s3step('s3 backup create, name taken', () => su.backups.create('zz_s3.zip'));
      await s3step('s3 backup list', async () => (await su.backups.getFullList()).map((x) => ({ key: x.key, size: typeof x.size, modified: typeof x.modified })));
      await s3step('s3 backup object', () => objects('backups').map((o) => ({ ...o, size: o.size > 0 })));
      await s3step('s3 backup download', async () => {
        const res = await fetch(su.backups.getDownloadURL(await su.files.getToken(), 'zz_s3.zip'));
        const buf = Buffer.from(await res.arrayBuffer());
        return { status: res.status, body: { type: res.headers.get('content-type'), disposition: res.headers.get('content-disposition'), zip: buf.subarray(0, 2).toString() === 'PK' } };
      });
      await s3step('s3 backup download, missing', async () => {
        const res = await fetch(su.backups.getDownloadURL(await su.files.getToken(), 'nope.zip'));
        return { status: res.status, body: await res.json() };
      });
      await s3step('s3 backup list while S3 is down', () => down(() => su.backups.getFullList()));
      await s3step('s3 backup delete', () => su.backups.delete('zz_s3.zip'));
      await s3step('s3 backup list after delete', () => su.backups.getFullList());
      await s3step('s3 disable', async () => {
        const saved = await su.settings.update({ s3: { enabled: false }, backups: { s3: { enabled: false } } });
        return { s3: saved.s3.enabled, backups: saved.backups.s3.enabled };
      });
    } finally {
      await s3.stop();
    }

    // Auth collection options: identity fields, token durations, authRule, manageRule, passwordAuth (B6)
    const claims = (t) => JSON.parse(Buffer.from(t.split('.')[1], 'base64url').toString());
    const ttl = (t) => Math.round((claims(t).exp - Date.now() / 1000) / 5) * 5; // seconds left, to 5 s
    const staffPw = 'Staff-pass-123';
    await step(r, 'auth options: create collection', () => su.collections.create({
      name: 'staff', type: 'auth',
      listRule: '@request.auth.id != ""', viewRule: '@request.auth.id != ""', createRule: '',
      updateRule: 'id = @request.auth.id || @request.auth.boss = true',
      fields: [{ name: 'username', type: 'text', required: true }, { name: 'boss', type: 'bool' }],
      indexes: ['CREATE UNIQUE INDEX `idx_staff_username` ON `staff` (`username` COLLATE NOCASE)'],
      passwordAuth: { identityFields: ['email', 'username'] },
      authRule: 'verified = true', manageRule: '@request.auth.boss = true',
      authToken: { duration: 600 },
    }));
    await step(r, 'auth options: invalid values', () => su.collections.create({
      name: 'badauth', type: 'auth', authToken: { duration: 5 }, otp: { enabled: true, length: 2 }, manageRule: '',
    }));
    await step(r, 'auth options: identity field without a unique index', () => su.collections.create({
      name: 'badauth', type: 'auth', fields: [{ name: 'nick', type: 'text' }], passwordAuth: { identityFields: ['email', 'nick'] },
    }));
    await step(r, 'auth options: wrong type', () => su.collections.create({ name: 'badauth', type: 'auth', authToken: 'x' }));
    await step(r, 'auth options: update merges', async () => {
      const c = await su.collections.update('staff', { fileToken: { duration: 120 }, passwordAuth: { enabled: true } });
      return { passwordAuth: c.passwordAuth, authToken: c.authToken, fileToken: c.fileToken, authRule: c.authRule, manageRule: c.manageRule };
    });
    await step(r, 'auth options: system collection rule', () => su.collections.update('_superusers', { authRule: 'id != ""' }));
    await step(r, 'auth methods (users)', () => guest.collection('users').listAuthMethods());
    await step(r, 'auth methods (staff)', () => guest.collection('staff').listAuthMethods());
    await step(r, 'auth methods (base collection)', () => guest.collection('notes').listAuthMethods());
    const staff = {};
    for (const [u, boss, verified] of [['Boss', true, true], ['s1', false, true], ['s2', false, false]]) {
      const res = await step(r, `staff: superuser creates ${u}`, () => su.collection('staff').create({ username: u, email: `${u.toLowerCase()}@staff.test`, password: staffPw, passwordConfirm: staffPw, boss, verified }));
      staff[u] = res.body?.id;
    }
    const bossC = client(base), s1C = client(base);
    await step(r, 'staff: sign in by username, any case', async () => (await bossC.collection('staff').authWithPassword('BOSS', staffPw)).record.username);
    await step(r, 'staff: sign in by email', async () => (await s1C.collection('staff').authWithPassword('s1@staff.test', staffPw)).record.username);
    await step(r, 'staff: sign in with identityField', async () => (await client(base).collection('staff').authWithPassword('', '', { body: { identity: 's1', password: staffPw, identityField: 'username' } })).record.username);
    await step(r, 'staff: identityField not allowed', () => client(base).collection('staff').authWithPassword('', '', { body: { identity: 's1', password: staffPw, identityField: 'boss' } }));
    await step(r, 'staff: authRule blocks the unverified', () => client(base).collection('staff').authWithPassword('s2', staffPw));
    await step(r, 'staff: token lasts authToken.duration', () => ttl(bossC.authStore.token));
    await step(r, 'staff: file token lasts fileToken.duration', async () => ttl(await bossC.files.getToken()));
    await step(r, 'staff: s1 lists staff (emails hidden)', async () => (await s1C.collection('staff').getFullList({ sort: 'username' })).map((x) => [x.username, x.email ?? null]));
    await step(r, 'staff: boss lists staff (manageRule shows emails)', async () => (await bossC.collection('staff').getFullList({ sort: 'username' })).map((x) => [x.username, x.email ?? null]));
    await step(r, 'staff: guest signs up as verified (not a manager)', () => guest.collection('staff').create({ username: 'g1', email: 'g1@staff.test', password: staffPw, passwordConfirm: staffPw, verified: true }));
    await step(r, 'staff: boss creates a verified record (manageRule)', () => bossC.collection('staff').create({ username: 'm1', email: 'm1@staff.test', password: staffPw, passwordConfirm: staffPw, verified: true }));
    await step(r, 'staff: s1 changes own verified (not a manager)', () => s1C.collection('staff').update(staff.s1, { verified: false }));
    await step(r, 'staff: s1 changes own email (not a manager)', () => s1C.collection('staff').update(staff.s1, { email: 's1-x@staff.test' }));
    await step(r, 'staff: s1 changes password without oldPassword', () => s1C.collection('staff').update(staff.s1, { password: 'New-pass-456', passwordConfirm: 'New-pass-456' }));
    await step(r, 'staff: boss changes s1 email and verified (manageRule)', () => bossC.collection('staff').update(staff.s1, { email: 's1-new@staff.test', verified: false }));
    await step(r, 'staff: boss sets s1 password without oldPassword', async () => {
      await bossC.collection('staff').update(staff.s1, { password: 'New-pass-456', passwordConfirm: 'New-pass-456', verified: true });
      return (await client(base).collection('staff').authWithPassword('s1', 'New-pass-456')).record.email;
    });
    await step(r, 'staff: impersonate with a duration', async () => {
      const c = await su.collection('staff').impersonate(staff.s2, 300);
      return { ttl: ttl(c.authStore.token), refreshable: claims(c.authStore.token).refreshable, username: c.authStore.record?.username };
    });
    await step(r, 'staff: refresh keeps an impersonate token', async () => {
      const c = await su.collection('staff').impersonate(staff.Boss, 0);
      const before = c.authStore.token;
      await c.collection('staff').authRefresh();
      return { ttl: ttl(c.authStore.token), same: c.authStore.token === before };
    });
    await step(r, 'staff: refresh with a users token', () => a.collection('staff').authRefresh());
    await step(r, 'staff: passwordAuth disabled', async () => {
      await su.collections.update('staff', { passwordAuth: { enabled: false } });
      return client(base).collection('staff').authWithPassword('boss@staff.test', staffPw);
    });
    await step(r, 'staff: auth methods with password disabled', () => guest.collection('staff').listAuthMethods());
    await step(r, 'staff: authRule change signs everyone out', async () => {
      await su.collections.update('staff', { authRule: '' });
      return bossC.collection('staff').authRefresh();
    });

    // One-time passwords, MFA, external auths and sign-in origins (B7). Neither server can send email here, so OTPs
    // are created through the _otps collection with a known password, as an email would deliver them.
    const memberPw = 'Member-pass-123';
    await step(r, 'otp: create collection', async () => {
      const c = await su.collections.create({ name: 'members', type: 'auth', listRule: 'id = @request.auth.id', viewRule: 'id = @request.auth.id', otp: { enabled: true, length: 6 } });
      return { otp: c.otp, mfa: c.mfa, authAlert: c.authAlert.enabled };
    });
    const member = (await step(r, 'otp: superuser creates a member', () => su.collection('members').create({ email: 'm1@members.test', password: memberPw, passwordConfirm: memberPw }))).body;
    const otpFor = (password, extra = {}) => su.collection('_otps').create({ collectionRef: member?.collectionId, recordRef: member?.id, password, ...extra });
    await step(r, 'otp: requestOTP', () => guest.collection('members').requestOTP('m1@members.test'));
    await step(r, 'otp: requestOTP unknown email', () => guest.collection('members').requestOTP('nobody@members.test'));
    await step(r, 'otp: requestOTP invalid email', () => guest.collection('members').requestOTP('not-an-email'));
    await step(r, 'otp: requestOTP with OTP disabled', () => guest.collection('users').requestOTP('a@example.test'));
    await step(r, 'otp: superuser creates an OTP record', () => otpFor('123456'));
    let otpRec = await otpFor('123456');
    await step(r, 'otp: authWithOTP wrong password', () => client(base).collection('members').authWithOTP(otpRec.id, '000000'));
    const memberC = client(base);
    await step(r, 'otp: authWithOTP', async () => {
      const res = await memberC.collection('members').authWithOTP(otpRec.id, '123456');
      return { ...res, valid: memberC.authStore.isValid, stored: memberC.authStore.record?.email };
    });
    await step(r, 'otp: an OTP works once', () => client(base).collection('members').authWithOTP(otpRec.id, '123456'));
    otpRec = await otpFor('654321', { sentTo: 'm1@members.test' });
    await step(r, 'otp: OTP sent to the email verifies the member', async () => (await client(base).collection('members').authWithOTP(otpRec.id, '654321')).record.verified);
    await step(r, 'otp: old password after the verified upgrade', () => client(base).collection('members').authWithPassword('m1@members.test', memberPw));
    await step(r, 'otp: guest lists _otps', () => guest.collection('_otps').getList(1, 10));
    await step(r, 'mfa: enable', async () => (await su.collections.update('members', { mfa: { enabled: true }, otp: { duration: 300 } })).mfa);
    await step(r, 'mfa: superuser resets the member password', async () => (await su.collection('members').update(member?.id, { password: memberPw, passwordConfirm: memberPw })).email);
    const mfaC = client(base);
    const first = await step(r, 'mfa: password sign-in asks for a second method', () => mfaC.collection('members').authWithPassword('m1@members.test', memberPw));
    const mfaId = first.body?.mfaId;
    await step(r, 'mfa: the same method again', () => client(base).collection('members').authWithPassword('m1@members.test', memberPw, { mfaId }));
    otpRec = await otpFor('111222');
    await step(r, 'mfa: OTP with the mfaId completes the sign-in', async () => {
      const res = await mfaC.collection('members').authWithOTP(otpRec.id, '111222', { mfaId });
      return { keys: Object.keys(res), valid: mfaC.authStore.isValid };
    });
    await step(r, 'mfa: the MFA session is used up', async () => {
      otpRec = await otpFor('333444');
      return client(base).collection('members').authWithOTP(otpRec.id, '333444', { mfaId });
    });
    await step(r, 'mfa: impersonate skips MFA', async () => Object.keys(await su.collection('members').impersonate(member?.id, 60).then((c) => c.authStore.record)));
    await step(r, 'mfa: auth methods', () => guest.collection('members').listAuthMethods());
    await step(r, 'external auths: superuser links a provider', () => su.collection('_externalAuths').create({ collectionRef: member?.collectionId, recordRef: member?.id, provider: 'github', providerId: '42' }));
    await step(r, 'external auths: unknown provider', () => su.collection('_externalAuths').create({ collectionRef: member?.collectionId, recordRef: member?.id, provider: 'nope', providerId: '1' }));
    await step(r, 'external auths: listExternalAuths', async () => (await mfaC.collection('members').listExternalAuths(member?.id)).map((x) => [x.provider, x.providerId]));
    await step(r, 'external auths: unlinkExternalAuth', () => mfaC.collection('members').unlinkExternalAuth(member?.id, 'github'));
    await step(r, 'external auths: list after unlink', async () => (await mfaC.collection('members').listExternalAuths(member?.id)).length);
    await step(r, 'auth origins: the member lists own origins', async () => (await mfaC.collection('_authOrigins').getFullList()).map((x) => ({ ...x, fingerprint: x.fingerprint.length })));
    await step(r, 'auth origins: another user sees none', async () => (await a.collection('_authOrigins').getFullList({ filter: `recordRef = "${member?.id}"` })).length);

    // OAuth2 against a fake provider (tests/lib/oauth2.mjs) on users (members has MFA on by now). Its address
    // differs between runs, so it is shown as <fake>; random states and PKCE values are compared by length.
    const fake = await startOAuth2();
    try {
      const unfake = (x) => JSON.parse(JSON.stringify(x ?? null).replaceAll(fake.url, '<fake>').replaceAll(encodeURIComponent(fake.url), '<fake>'));
      // GitHub's provider takes the email only from <userinfo>/emails: the primary, verified one
      const github = (code, id, login, email) => fake.code(code, {
        userinfo: { body: { id, login, name: login + ' name', avatar_url: '' } },
        emails: { body: [{ email: 'other@users.test', verified: true, primary: false }, { email, verified: true, primary: true }] },
      });
      const callback = 'http://localhost:5173/callback';
      await step(r, 'oauth2: enable providers on users', async () => unfake((await su.collections.update('users', {
        oauth2: {
          enabled: true,
          providers: [
            { name: 'github', clientId: 'cid-github', clientSecret: 'secret-github', ...fake.endpoints('github') },
            { name: 'google', clientId: 'cid-google', clientSecret: 'secret-google', displayName: 'Google Workspace', ...fake.endpoints('google') },
          ],
        },
      })).oauth2));
      await step(r, 'oauth2: a new provider without a secret', () => su.collections.update('users', { oauth2: { providers: [{ name: 'gitlab', clientId: 'cid-gitlab' }] } }));
      await step(r, 'oauth2: listAuthMethods', async () => {
        const methods = await guest.collection('users').listAuthMethods();
        for (const p of methods.oauth2?.providers ?? []) {
          const url = new URL(p.authURL);
          p.stateInUrl = url.searchParams.get('state') === p.state;
          p.challengeOk = createHash('sha256').update(p.codeVerifier).digest('base64url') === p.codeChallenge;
          p.authURL = p.authUrl = `${url.origin}${url.pathname}?` + [...url.searchParams].map(([k, v]) => `${k}=${k === 'state' || k === 'code_challenge' ? `<${v.length}>` : v}`).join('&');
          p.state = p.state.length; p.codeVerifier = p.codeVerifier.length; p.codeChallenge = p.codeChallenge.length; p.logo = p.logo.length;
        }
        return unfake(methods);
      });
      const oauthUser = client(base);
      await step(r, 'oauth2: authWithOAuth2Code signs up', async () =>
        unfake(await oauthUser.collection('users').authWithOAuth2Code('github', github('cmp-1', 801, 'octo', 'octo@users.test'), 'verifier-1', callback, { emailVisibility: true })));
      await step(r, 'oauth2: the same identity signs in again', async () =>
        unfake(await client(base).collection('users').authWithOAuth2Code('github', github('cmp-2', 801, 'octo', 'octo@users.test'), 'verifier-2', callback)));
      await step(r, 'oauth2: listExternalAuths', async () => (await su.collection('users').listExternalAuths(oauthUser.authStore.record?.id)).map((x) => [x.provider, x.providerId]));
      await step(r, 'oauth2: the provider refuses the code', () =>
        client(base).collection('users').authWithOAuth2Code('github', fake.code('cmp-3', { token: { status: 400, body: { error: 'invalid_grant' } } }), 'verifier-3', callback));
      await step(r, 'oauth2: a provider that is not set up', () => client(base).collection('users').authWithOAuth2Code('gitlab', 'cmp-4', 'verifier-4', callback));
      await step(r, 'oauth2: authWithOAuth2 popup flow over realtime', async () => {
        const popup = client(base);
        fake.nextCode = fake.code('cmp-5', { userinfo: { body: { sub: 'g-1', email: 'g1@users.test', email_verified: true, name: 'Gee One', picture: '' } } });
        try {
          const auth = await popup.collection('users').authWithOAuth2({ provider: 'google', urlCallback: async (url) => { await (await fetch(url)).text(); } });
          return unfake({ record: auth.record, meta: auth.meta });
        } finally {
          popup.realtime.unsubscribe();
        }
      });
    } finally {
      await fake.stop();
    }

    // Emails (B8). Each server sends through its own fake SMTP server (tests/lib/smtp.mjs), and the tokens are read
    // from the emails, as a user would follow the link. tests/probe/mail-probe.mjs compares the emails themselves.
    const smtp = await startSmtp({ username: 'mailer', password: 'mail-pass' });
    try {
      const subjectOf = (m) => /^Subject: (.*)$/m.exec(m.raw)?.[1];
      const mailTo = (to) => smtp.waitFor((m) => m.to.includes(to));
      // verification and password reset emails go out in the background; the 2-minute resend guard is set once the
      // SMTP session ends, so wait for that too
      const settled = () => smtp.sent();
      const noMail = async (fn) => { smtp.clear(); const ok = await fn(); await sleep(300); await smtp.idle(); return { ok, emails: smtp.messages.length }; };
      await step(r, 'email: enable SMTP', async () => {
        const s = await su.settings.update({
          meta: { appName: 'Compat App', appURL: 'http://localhost:5173', senderName: 'Compat Team', senderAddress: 'noreply@example.test' },
          smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, username: 'mailer', password: 'mail-pass', authMethod: 'PLAIN', tls: false, localName: '' },
        });
        return { smtp: { ...s.smtp, port: s.smtp.port === smtp.port }, sender: [s.meta.senderName, s.meta.senderAddress] };
      });
      await step(r, 'email: test email', async () => {
        smtp.clear();
        const ok = await su.settings.testEmail('users', 'to@example.test', 'verification');
        const m = await mailTo('to@example.test');
        return { ok, from: m.from, to: m.to, subject: subjectOf(m), token: !!mailToken(m.raw) };
      });
      await step(r, 'email: test email with an unknown template', () => su.settings.testEmail('users', 'to@example.test', 'nope'));
      await step(r, 'email: test email to a bad address', () => su.settings.testEmail('nope', 'not-an-email', 'otp'));
      await step(r, 'email: test email as a guest', () => guest.settings.testEmail('users', 'to@example.test', 'otp'));
      await step(r, 'email: test email the SMTP server refuses', async () => {
        smtp.state.reject = { rcpt: '550 5.1.1 Mailbox unavailable' };
        try { return await su.settings.testEmail('users', 'to@example.test', 'password-reset'); } finally { smtp.state.reject = {}; await smtp.idle(); }
      });

      const mailPw = 'Password-789', mailC = client(base);
      await step(r, 'email: sign up a user', async () => (await guest.collection('users').create({ email: 'mail@example.test', password: mailPw, passwordConfirm: mailPw })).verified);
      let token = null;
      await step(r, 'email: requestVerification', async () => {
        smtp.clear();
        const ok = await guest.collection('users').requestVerification('mail@example.test');
        const m = await mailTo('mail@example.test');
        token = mailToken(m.raw);
        await settled();
        return { ok, to: m.to, subject: subjectOf(m), token: !!token };
      });
      await step(r, 'email: requestVerification again within 2 minutes', () => noMail(() => guest.collection('users').requestVerification('mail@example.test')));
      await step(r, 'email: requestVerification for an unknown email', () => noMail(() => guest.collection('users').requestVerification('nobody@example.test')));
      await step(r, 'email: requestVerification with an invalid email', () => guest.collection('users').requestVerification('not-an-email'));
      await step(r, 'email: confirmVerification with a bad token', () => guest.collection('users').confirmVerification('not-a-token'));
      await step(r, 'email: confirmVerification with a token of another type', () => guest.collection('users').confirmVerification(a.authStore.token));
      await step(r, 'email: confirmVerification', async () => {
        const ok = await guest.collection('users').confirmVerification(token);
        return { ok, verified: (await su.collection('users').getFirstListItem('email = "mail@example.test"')).verified };
      });
      await step(r, 'email: requestVerification for a verified user', () => noMail(() => guest.collection('users').requestVerification('mail@example.test')));

      await step(r, 'email: requestPasswordReset', async () => {
        smtp.clear();
        const ok = await guest.collection('users').requestPasswordReset('mail@example.test');
        const m = await mailTo('mail@example.test');
        token = mailToken(m.raw);
        await settled();
        return { ok, to: m.to, subject: subjectOf(m), token: !!token };
      });
      await step(r, 'email: requestPasswordReset again within 2 minutes', () => noMail(() => guest.collection('users').requestPasswordReset('mail@example.test')));
      await step(r, 'email: requestPasswordReset with password sign-in off', () => guest.collection('staff').requestPasswordReset('boss@staff.test'));
      await step(r, 'email: confirmPasswordReset with a mismatched confirm', () => guest.collection('users').confirmPasswordReset(token, 'New-password-1', 'New-password-2'));
      await step(r, 'email: confirmPasswordReset with a short password', () => guest.collection('users').confirmPasswordReset(token, 'short', 'short'));
      const newPw = 'New-password-1';
      await step(r, 'email: confirmPasswordReset', async () => {
        const ok = await guest.collection('users').confirmPasswordReset(token, newPw, newPw);
        return { ok, signedIn: (await mailC.collection('users').authWithPassword('mail@example.test', newPw)).record.email };
      });
      await step(r, 'email: the reset token works once', () => guest.collection('users').confirmPasswordReset(token, newPw, newPw));
      await step(r, 'email: the old password after the reset', () => client(base).collection('users').authWithPassword('mail@example.test', mailPw));

      await step(r, 'email: requestEmailChange as a guest', () => guest.collection('users').requestEmailChange('mail2@example.test'));
      await step(r, 'email: requestEmailChange to a taken email', () => mailC.collection('users').requestEmailChange('a@example.test'));
      await step(r, 'email: requestEmailChange with an invalid email', () => mailC.collection('users').requestEmailChange('not-an-email'));
      await step(r, 'email: requestEmailChange', async () => {
        smtp.clear();
        const ok = await mailC.collection('users').requestEmailChange('mail2@example.test');
        const m = await mailTo('mail2@example.test');
        token = mailToken(m.raw);
        await smtp.idle();
        return { ok, to: m.to, subject: subjectOf(m), token: !!token };
      });
      await step(r, 'email: confirmEmailChange with a wrong password', () => guest.collection('users').confirmEmailChange(token, 'wrong-password-1'));
      const oldSession = { token: mailC.authStore.token, record: mailC.authStore.record };
      await step(r, 'email: confirmEmailChange', async () => {
        const ok = await mailC.collection('users').confirmEmailChange(token, newPw);
        return { ok, storeCleared: !mailC.authStore.isValid, signedIn: (await client(base).collection('users').authWithPassword('mail2@example.test', newPw)).record.email };
      });
      await step(r, 'email: the old session ends after the email change', () => {
        const c = client(base);
        c.authStore.save(oldSession.token, oldSession.record);
        return c.collection('users').authRefresh();
      });

      await step(r, 'email: requestOTP emails the code', async () => {
        smtp.clear();
        const res = await guest.collection('members').requestOTP('m1@members.test');
        const m = await mailTo('m1@members.test');
        const code = /\b(\d{6})\b/.exec(mailParts(m.raw)['text/plain'] ?? '')?.[1];
        let sentTo = '';
        for (let i = 0; i < 50 && !sentTo; i++) { sentTo = (await su.collection('_otps').getOne(res.otpId)).sentTo; if (!sentTo) await sleep(50); }
        await smtp.idle();
        let signIn;
        try { signIn = await client(base).collection('members').authWithOTP(res.otpId, code); } catch (e) { signIn = { status: e.status, mfa: !!e.response?.mfaId }; }
        return { otpId: !!res.otpId, subject: subjectOf(m), code: code?.length, sentTo, signIn };
      });
      // PocketBase allows 5 OTP checks per record and client IP in 180 s, and forgets them on every settings save
      const wrongOtp = async () => { try { await client(base).collection('members').authWithOTP(otpRec.id, '000000'); return 200; } catch (e) { return e.status; } };
      otpRec = await otpFor('121212');
      await step(r, 'otp: five more checks within 3 minutes', async () => [await wrongOtp(), await wrongOtp(), await wrongOtp(), await wrongOtp(), await wrongOtp()]);
      await step(r, 'otp: a settings save resets the attempt limit', async () => { await su.settings.update({}); return wrongOtp(); });
    } finally {
      await su.settings.update({ smtp: { enabled: false } }).catch(() => {});
      await smtp.stop();
    }

    // The model layer (B9 step 3): what a delete does to the records that refer to it (cascade, unset, a required
    // reference blocks it), superusers always verified, the last superuser kept, auth ids unique across auth
    // collections, and autodates still empty when a create rule runs.
    {
      const parent = await su.collections.create({ name: 'm_parent', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'name', type: 'text' }] });
      const relTo = (extra) => ({ name: 'parent', type: 'relation', collectionId: parent.id, ...extra });
      const open = { listRule: '', viewRule: '' };
      await su.collections.create({ name: 'm_cascade', type: 'base', ...open, fields: [{ name: 'title', type: 'text' }, relTo({ maxSelect: 1, cascadeDelete: true })] });
      await su.collections.create({ name: 'm_multi', type: 'base', ...open, fields: [{ name: 'title', type: 'text' }, relTo({ maxSelect: 5 })] });
      await su.collections.create({ name: 'm_multicascade', type: 'base', ...open, fields: [{ name: 'title', type: 'text' }, relTo({ maxSelect: 5, cascadeDelete: true })] });
      await su.collections.create({ name: 'm_required', type: 'base', ...open, fields: [{ name: 'title', type: 'text' }, relTo({ maxSelect: 1, required: true })] });
      await su.collections.create({
        name: 'm_autodate', type: 'base', listRule: '', viewRule: '', createRule: 'created = "" && updated = ""',
        fields: [{ name: 'title', type: 'text' }, { name: 'created', type: 'autodate', onCreate: true }, { name: 'updated', type: 'autodate', onCreate: true, onUpdate: true }],
      });
      const [p1, p2, p3] = [await su.collection('m_parent').create({ name: 'p1' }), await su.collection('m_parent').create({ name: 'p2' }), await su.collection('m_parent').create({ name: 'p3' })];
      const c1 = await su.collection('m_cascade').create({ title: 'c1', parent: p1.id });
      const m1 = await su.collection('m_multi').create({ title: 'm1', parent: [p1.id, p2.id] });
      const mc = await su.collection('m_multicascade').create({ title: 'mc', parent: [p1.id, p2.id] });
      const rq = await su.collection('m_required').create({ title: 'rq', parent: p3.id });
      await step(r, 'model: delete a referenced record', async () => { await su.collection('m_parent').delete(p1.id); return { status: 204, body: true }; });
      await step(r, 'model: a single cascade relation deletes the record', () => su.collection('m_cascade').getOne(c1.id));
      await step(r, 'model: a multi relation loses the id', () => su.collection('m_multi').getOne(m1.id));
      await step(r, 'model: a multi cascade relation keeps the record while ids remain', () => su.collection('m_multicascade').getOne(mc.id));
      await step(r, 'model: a multi cascade relation deletes the record with its last id', async () => {
        await su.collection('m_parent').delete(p2.id);
        return su.collection('m_multicascade').getOne(mc.id);
      });
      await step(r, 'model: a required reference blocks the delete', () => su.collection('m_parent').delete(p3.id));
      await step(r, 'model: the blocked delete changed nothing', async () => ({
        status: 200, body: [(await su.collection('m_parent').getOne(p3.id)).name, (await su.collection('m_required').getOne(rq.id)).parent === p3.id],
      }));

      await step(r, 'model: a new superuser is always verified', () => su.collection('_superusers').create({ email: 'm-su@example.test', password: 'Password-123', passwordConfirm: 'Password-123', verified: false }));
      await step(r, 'model: an auth id must be unique across auth collections', () => su.collection('_superusers').create({ id: bId, email: 'm-su2@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }));
      await step(r, 'model: delete the second superuser', async () => {
        const second = await su.collection('_superusers').getFirstListItem('email = "m-su@example.test"');
        await su.collection('_superusers').delete(second.id);
        return { status: 204, body: true };
      });
      await step(r, 'model: the only superuser cannot be deleted', () => su.collection('_superusers').delete(su.authStore.record.id));

      await step(r, 'model: autodates are empty when the create rule runs', async () => {
        const rec = await guest.collection('m_autodate').create({ title: 'x' });
        return { status: 200, body: { title: rec.title, dated: rec.created.length > 0 && rec.updated.length > 0 } };
      });
    }

    // Request bodies as PocketBase's BindBody reads them (json v2): the first JSON value only, an exact Content-Type,
    // form values typed for rules and joined by the query string, struct names matched case-insensitively, and each
    // route's own message for a body it can't read.
    {
      const send = async (path, { method = 'POST', type = 'application/json', body, token } = {}) => {
        const headers = {};
        if (type) headers['content-type'] = type;
        if (token) headers.authorization = token;
        const res = await fetch(base + path, { method, headers, body });
        const text = await res.text();
        let parsed = text;
        try { parsed = JSON.parse(text); } catch { /* not JSON */ }
        return { status: res.status, body: parsed };
      };
      const open = { listRule: '', viewRule: '', updateRule: '', deleteRule: '' };
      await su.collections.create({ name: 'bodies', type: 'base', ...open, createRule: '@request.body.flag:isset = false || @request.body.flag = 1', fields: [{ name: 'title', type: 'text' }] });
      await su.collections.create({ name: 'bodies_locked', type: 'base', fields: [{ name: 'title', type: 'text' }] });
      const records = '/api/collections/bodies/records';
      const st = su.authStore.token;
      await step(r, 'body: invalid JSON', () => send(records, { body: '{"title":' }));
      await step(r, 'body: a JSON array', () => send(records, { body: '[1]' }));
      await step(r, 'body: text after the JSON value is ignored', async () => (await send(records, { body: '{"title":"one"} x' })).body.title);
      await step(r, 'body: a repeated name', () => send(records, { body: '{"title":"a","title":"b"}' }));
      await step(r, 'body: unsupported Content-Type', () => send(records, { type: 'text/plain', body: '{"title":"t"}' }));
      await step(r, 'body: a form value is typed for rules', async () => (await send(records, { type: 'application/x-www-form-urlencoded', body: 'title=f&flag=1' })).body.title);
      await step(r, 'body: the query string joins a form body', async () => (await send(records + '?flag=1', { type: 'application/x-www-form-urlencoded', body: 'title=q' })).body.title);
      await step(r, 'body: a form with a bad escape or a semicolon', async () => {
        const form = (body, query = '') => send(records + query, { type: 'application/x-www-form-urlencoded', body });
        const all = [await form('title=%zz'), await form('title=a;b=1'), await form('title=q', '?x=%zz'), await form('title=a+b%20c%C3%A9')];
        return { status: all[0].status, body: all.map((x) => [x.status, x.body.message ?? x.body.title]) };
      });
      // A chunked body has no length to refuse up front: the limit counts the body's own bytes while it is read.
      await step(r, 'body: a chunked body at the limit and one byte over', async () => {
        await su.settings.update({ batch: { maxBodySize: 200 } });
        const chunked = async (size) => {
          const json = `{"requests":[],"x":"${'x'.repeat(size - 22)}"}`;
          const body = new ReadableStream({ start(c) { for (const ch of json.match(/.{1,40}/g)) c.enqueue(new TextEncoder().encode(ch)); c.close(); } });
          const res = await fetch(base + '/api/batch', { method: 'POST', headers: { 'content-type': 'application/json' }, body, duplex: 'half' });
          return [json.length, res.status, await res.json()];
        };
        const all = [await chunked(200), await chunked(201)];
        await su.settings.update({ batch: { maxBodySize: 0 } });
        return { status: all[0][1], body: all };
      });
      await step(r, 'body: a JSON string is not a number for rules', () => send(records, { body: '{"title":"j","flag":"1"}' }));
      await step(r, 'body: read before the null-rule check', () => send('/api/collections/bodies_locked/records', { body: '{"title":' }));
      await step(r, 'body: sign-in names match case-insensitively', async () => (await send('/api/collections/users/auth-with-password', { body: '{"IDENTITY":"a@example.test","pass_word":"Password-789"}' })).body.record?.email);
      await step(r, 'body: two names for one sign-in field', () => send('/api/collections/users/auth-with-password', { body: '{"identity":"a@example.test","Identity":"x","password":"Password-789"}' }));
      await step(r, 'body: sign-in with a non-string identity', () => send('/api/collections/users/auth-with-password', { body: '{"identity":1,"password":"x"}' }));
      await step(r, 'body: settings ignore text after the value', async () => (await send('/api/settings', { method: 'PATCH', body: '{} x', token: st })).status);
      await step(r, 'body: collections refuse invalid JSON', () => send('/api/collections', { body: '{"name":', token: st }));
      await step(r, 'body: batch refuses an unsupported type', () => send('/api/batch', { type: 'text/plain', body: '{}' }));
      await step(r, 'body: realtime without a clientId', () => send('/api/realtime', { body: '{}' }));
      await step(r, 'body: realtime topic too long', () => send('/api/realtime', { body: JSON.stringify({ clientId: 'nope', subscriptions: ['x'.repeat(2501)] }) }));
      await step(r, 'body: backup name not a string', () => send('/api/backups', { body: '{"name":1}', token: st }));
    }

    // Hidden fields: a non-superuser's values for them (and their modifiers) are dropped, as PocketBase's
    // recordDataFromRequest does; a superuser's are kept.
    {
      await su.collections.create({
        name: 'hiddens', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '',
        fields: [{ name: 'title', type: 'text' }, { name: 'secret', type: 'text', hidden: true }, { name: 'n', type: 'number', hidden: true }],
      });
      const h1 = await step(r, 'hidden fields: a user creates with hidden values', () => a.collection('hiddens').create({ title: 'h1', secret: 'x', n: 5 }));
      await step(r, 'hidden fields: the user updates hidden values and modifiers', () => a.collection('hiddens').update(h1.body?.id ?? 'x', { title: 'h1b', secret: 'y', 'n+': 2 }));
      await step(r, 'hidden fields: a superuser creates with hidden values', () => su.collection('hiddens').create({ title: 'h2', secret: 's', n: 7 }));
      await step(r, 'hidden fields: as stored', () => su.collection('hiddens').getFullList({ sort: 'title', fields: 'title,secret,n' }));
    }

    // Field setters on the request path (B9 step 8): PocketBase's recordDataFromRequest runs every body key that is a
    // field or one of its modifiers through the field's setter, shortest key first (ReplaceModifiers' stable sort by
    // length), so a value the setter can't read becomes the field's zero value, and "count" is set before "count+" adds to it.
    {
      await su.collections.create({
        name: 'setters', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '',
        fields: [
          { name: 'text', type: 'text' }, { name: 'editor', type: 'editor' }, { name: 'count', type: 'number' },
          { name: 'flag', type: 'bool' }, { name: 'when', type: 'date' },
          { name: 'one', type: 'select', values: ['a', 'b', 'c', '5'], maxSelect: 1 },
          { name: 'tags', type: 'select', values: ['a', 'b', 'c', '5'], maxSelect: 4 },
        ],
      });
      await su.collections.create({ name: 'setters_req', type: 'base', fields: [{ name: 'when', type: 'date', required: true }] });
      const s1 = await step(r, 'setters: values a field setter reads its own way', () => a.collection('setters').create({ text: { a: 1 }, editor: ['x', 'y'], count: '1_000', flag: 't', when: 'not a date', one: ['a', 'b'], tags: 5 }));
      await step(r, 'setters: a plain value, then its modifiers (shortest key first)', () => a.collection('setters').create({ count: 5, 'count+': 1, 'count-': 3, tags: ['a'], 'tags+': 'b', '+tags': 'c', one: 'a', 'one+': 'b' }));
      await step(r, 'setters: an update with a date that cannot be read', () => a.collection('setters').update(s1.body?.id ?? 'x', { when: 'nope', flag: 'TRUE', 'count+': 2 }));
      await step(r, 'setters: a required date that cannot be read', () => su.collection('setters_req').create({ when: 'nope' }));
      await step(r, 'setters: a number that is not finite', () => a.collection('setters').create({ count: 'Inf' }));
      await step(r, 'setters: an unknown select value in the message', () => a.collection('setters').create({ tags: [' 5 ', 'a'] }));
    }

    // Restore. PocketBase answers 204 and then restarts its process (Linux, macOS) or logs that restore isn't
    // supported (Windows); SmrutiBase restores in-process. Only the answer is compared here; tests/admin checks
    // that SmrutiBase's restore really brings the old data back.
    a.realtime.unsubscribe(); b.realtime.unsubscribe(); su.realtime.unsubscribe(); guest.realtime.unsubscribe();
    await step(r, 'WebP thumbs: lossy, lossy with alpha, lossless (the same pixels)', async () => {
      await su.collections.create({ name: 'webps', type: 'base', viewRule: '', fields: [{ name: 'img', type: 'file', maxSelect: 1, thumbs: ['50x40'] }] });
      const out = {};
      for (const name of ['yellow_rose.lossy', 'yellow_rose.lossy-with-alpha', 'gopher-doc.8bpp.lossless']) {
        const body = new FormData();
        body.append('img', new Blob([readFileSync(join(root, 'tests', 'lib', 'webp', `${name}.webp`))]), 'pic.webp');
        const rec = await su.collection('webps').create(body);
        const res = await fetch(guest.files.getURL(rec, rec.img, { thumb: '50x40' }));
        const d = decodePng(Buffer.from(await res.arrayBuffer()));
        out[name] = [res.status, res.headers.get('content-type'), d.w, d.h, createHash('sha256').update(d.pixels).digest('hex')];
      }
      return { status: 200, body: out };
    });
    await step(r, 'settings stored encrypted (--encryptionEnv)', async () => {
      await su.settings.update({ meta: { appName: 'Encrypted' } });
      const db = new DatabaseSync(join(server.dataDir, 'data.db'), { readOnly: true });
      try {
        const { type, value } = db.prepare("SELECT typeof(value) AS type, value FROM _params WHERE id = 'settings'").get();
        return { type, base64: /^[A-Za-z0-9+/]+=*$/.test(value), appName: (await su.settings.getAll()).meta.appName };
      } finally { db.close(); }
    });
    await step(r, 'JSON text is sent as UTF-8 with only quotes, backslashes and controls escaped', async () => {
      const title = 'it\'s <b>याद</b> & 1+1=2 "q" \\ \t\u0001 é 😀 \u2028';
      const post = await su.collection('posts').create({ title });
      const res = await fetch(`${base}/api/collections/posts/records/${post.id}?fields=title`);
      const text = await res.text();
      return { status: res.status, body: { text, length: res.headers.get('content-length') } };
    });
    await step(r, 'JSON field: a value nested 500 levels, read back, listed and filtered', async () => {
      await su.collections.create({ name: 'nested', type: 'base', listRule: '', viewRule: '', createRule: '', fields: [{ name: 'data', type: 'json' }] });
      let data = 1;
      for (let i = 0; i < 500; i++) data = i % 2 ? [data] : { a: data };
      const rec = await guest.collection('nested').create({ data });
      const same = (v) => JSON.stringify(v) === JSON.stringify(data);
      const list = await guest.collection('nested').getList(1, 5, { filter: 'data != null' });
      return { status: 200, body: { created: same(rec.data), read: same((await guest.collection('nested').getOne(rec.id)).data), listed: list.items.map((x) => same(x.data)) } };
    });
    await step(r, 'half of an emoji in a JSON body is refused', () => guest.collection('nested').create({ data: 'a\ud83d' }));
    await step(r, 'settings from form data', async () => {
      const body = new FormData();
      for (const [k, v] of [['meta.appName', 'From a form'], ['logs.maxDays', '7'], ['trustedProxy.headers', 'X-A'], ['trustedProxy.headers', 'X-B'], ['@jsonPayload', '{"batch":{"maxRequests":9}}']]) body.append(k, v);
      const res = await fetch(`${base}/api/settings`, { method: 'PATCH', headers: { authorization: su.authStore.token }, body });
      const s = await res.json();
      return { status: res.status, body: [s.meta?.appName, s.logs?.maxDays, s.trustedProxy?.headers, s.batch?.maxRequests] };
    });
    await step(r, 'backup restore', async () => {
      await su.backups.restore('zz_compat-1.zip');
      await sleep(3000); // PocketBase waits 1 s before restoring and restarting
      for (let i = 0; i < 100; i++) { try { if ((await fetch(base + '/api/health')).ok) break; } catch { /* restarting */ } await sleep(100); }
      return { status: 204, body: true };
    });

    // the SDK's own care for a sign-in (since 0.30): it refreshes one before its token ends, and forgets one whose token no longer works
    await step(r, 'session: create collection', async () => (await su.collections.create({ name: 'sessions', type: 'auth', updateRule: 'id = @request.auth.id', viewRule: 'id = @request.auth.id', authToken: { duration: 10 } })).authToken);
    const visitor = client(base), visit = { email: 'visitor@example.test', password: 'Password-123', passwordConfirm: 'Password-123' };
    const visitorId = (await su.collection('sessions').create(visit)).id;
    await step(r, 'session: the SDK refreshes it before its token ends', async () => {
      sdkRefresh(true);
      try {
        const first = (await visitor.collection('sessions').authWithPassword(visit.email, visit.password)).token;
        await new Promise((done) => { const stop = visitor.authStore.onChange(() => { stop(); done(); }); });
        return { another: visitor.authStore.token !== first, valid: visitor.authStore.isValid, same: visitor.authStore.record.id === visitorId };
      } finally { sdkRefresh(false); }
    });
    await step(r, 'session: another field keeps it', async () => ({ changed: (await visitor.collection('sessions').update(visitorId, { emailVisibility: true })).tokenKeyChanged, valid: visitor.authStore.isValid }));
    await step(r, 'session: the SDK forgets it after a new password', async () => {
      const record = await visitor.collection('sessions').update(visitorId, { oldPassword: visit.password, password: 'Password-456', passwordConfirm: 'Password-456' });
      return { changed: record.tokenKeyChanged, valid: visitor.authStore.isValid, token: visitor.authStore.token };
    });
    await step(r, 'session: the new password signs in', async () => (await visitor.collection('sessions').authWithPassword(visit.email, 'Password-456')).record.emailVisibility);

    // the log emptied (B36): entries that wait to be stored may still come after it
    await step(r, 'logs truncate', async () => {
      const before = (await su.logs.getList(1, 1)).totalItems;
      const answer = await su.logs.truncate();
      const after = (await su.logs.getList(1, 1)).totalItems;
      return { status: su.__last.status, body: { answer, fewer: after < before && after < 50 } };
    });
    await step(r, 'logs truncate as normal user', () => a.logs.truncate());

    // Last, because it locks the superuser out: superuserIPs
    await step(r, 'settings superuserIPs allows a matching subnet', async () => (await su.settings.update({ superuserIPs: ['127.0.0.0/8', '::1'] })).superuserIPs);
    await step(r, 'settings superuserIPs blocks other addresses', async () => { await su.settings.update({ superuserIPs: ['10.9.9.9'] }); return su.settings.getAll(); });
    await step(r, 'superuser sign-in from a blocked address', () => client(base).collection('_superusers').authWithPassword(server.email, server.password));
    await step(r, 'users unaffected by superuserIPs', async () => (await a.collection('users').getOne(aId)).email);

    return { kind, results: r, ms: Math.round(performance.now() - t0) };
  } finally {
    await server.stop();
    rmSync(publicDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}

// Steps whose difference is a feature the prototype does not implement (reported, not hidden).
// Steps whose difference is expected, with the reason (none at the moment).
const knownGaps = {};

// ---------- normalise and diff ----------
const ID = /^[a-z0-9]{15}$/, DATE = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z$/, JWT = /^eyJ[\w-]+\.[\w-]+\.[\w-]+$/;
const FILE = /^[a-z0-9_]+_[a-z0-9]{10}\.\w+$/, COLID = /^pbc_\d+$/, CLONE = /^_clone_[A-Za-z0-9]{4}$/,BACKUP = /^(@auto_)?(pb|sb)_backup_([a-z0-9_]*_)?\d{14}\.zip$/;
function norm(v, key) {
  if (typeof v === 'string') {
    if (ID.test(v) && v !== 'aaaaaaaaaaaaaaa') return '<id>';
    if (DATE.test(v)) return '<date>';
    if (JWT.test(v)) return '<jwt>';
    if (FILE.test(v)) return '<file>';
    if (COLID.test(v)) return '<collectionId>';
    if (CLONE.test(v)) return '<cloneId>';
    if (BACKUP.test(v)) return '<backup>';
    if (key === 'execTime' || key === 'remoteIP' || key === 'userIP' || key === 'userAgent') return `<${key}>`;
    // ids and generated file names embedded in longer strings (log messages, error messages)
    return v.replace(/[a-z0-9_]+_[a-z0-9]{10}\.\w+/g, '<file>').replace(/\/[a-z0-9]{15}(?=$|[/?])/g, '/<id>');
  }
  if (typeof v === 'number' && key === 'execTime') return '<n>';
  if (Array.isArray(v)) return v.map((x) => norm(x, key));
  if (v && typeof v === 'object') return Object.fromEntries(Object.keys(v).sort().map((k) => [k, norm(v[k], k)]));
  return v;
}
function diff(a, b, path = '') {
  const out = [];
  if (typeof a !== typeof b || Array.isArray(a) !== Array.isArray(b) || (a === null) !== (b === null)) return [`${path || '.'}: ${JSON.stringify(a)?.slice(0, 120)} vs ${JSON.stringify(b)?.slice(0, 120)}`];
  if (a && typeof a === 'object') {
    for (const k of new Set([...Object.keys(a), ...Object.keys(b)])) {
      if (!(k in b)) out.push(`${path}.${k}: only in PocketBase`);
      else if (!(k in a)) out.push(`${path}.${k}: only in .NET`);
      else out.push(...diff(a[k], b[k], `${path}.${k}`));
    }
    return out;
  }
  return a === b ? [] : [`${path || '.'}: ${JSON.stringify(a)?.slice(0, 120)} vs ${JSON.stringify(b)?.slice(0, 120)}`];
}

const runs = [];
for (const kind of ['pb', 'sb']) {
  process.stdout.write(`Running scenario on ${label(kind)}... `);
  const run = await scenario(kind);
  console.log(`${run.results.length} steps in ${run.ms} ms`);
  runs.push(run);
}
const [pb, sb] = runs;
const rows = pb.results.map((p, i) => {
  const m = sb.results[i];
  const d = diff(norm(p.body), norm(m.body));
  return { step: p.name, pbStatus: p.status, mbStatus: m.status, same: p.status === m.status && d.length === 0, statusMatch: p.status === m.status, diffs: d, gap: knownGaps[p.name] };
});
const showArg = process.argv.find((a) => a.startsWith('--show='))?.slice(7);
if (showArg) for (const p of pb.results) if (p.name.includes(showArg)) console.log(`--- ${p.name}: ${p.status} ${JSON.stringify(norm(p.body))}`);
const ok = rows.filter((r) => r.same).length;
const statusOk = rows.filter((r) => r.statusMatch).length;
console.log('\n| # | Step | PocketBase | .NET | Result |\n|---|---|---|---|---|');
rows.forEach((r, i) => console.log(`| ${i + 1} | ${r.step.replaceAll('|', '\\|')} | ${r.pbStatus} | ${r.mbStatus} | ${r.same ? 'same' : r.gap ? 'known gap' : r.statusMatch ? 'body differs' : 'STATUS DIFFERS'} |`));
const gaps = rows.filter((r) => !r.same && r.gap).length;
console.log(`\nIdentical: ${ok}/${rows.length}; known gaps: ${gaps}; same status code: ${statusOk}/${rows.length}\n`);
for (const r of rows.filter((x) => !x.same)) {
  console.log(`--- ${r.step} (${r.pbStatus} vs ${r.mbStatus})${r.gap ? ' KNOWN GAP: ' + r.gap : ''}`);
  for (const d of r.diffs.slice(0, 12)) console.log('   ' + d);
  if (r.diffs.length > 12) console.log(`   ... ${r.diffs.length - 12} more`);
}
const jsonArg = process.argv.find((a) => a.startsWith('--json='));
if (jsonArg) writeFileSync(jsonArg.slice(7), JSON.stringify({ rows, pb: pb.results, sb: sb.results }, null, 2));
// Fail on any status difference, and on any body difference that is not a listed known gap.
process.exitCode = statusOk === rows.length && rows.every((r) => r.same || r.gap) ? 0 : 1;
