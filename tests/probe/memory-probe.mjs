// The server's memory under steady work must level off: whatever a request makes has to go when it ends. Each kind of work
// runs on a server of its own, all at the same time: records, sign-ins, files and thumbs, realtime clients that come and
// go, batches and refused requests, JavaScript hooks, and what a superuser does (settings, collections, logs, backups).
// Everything made is deleted again. Prints the private memory after each round (the resident memory on Linux and macOS)
// and ends with exit code 1 when a server's memory still grows. vm-memory-probe.mjs is about the hooks pool alone.
// Usage: node tests/probe/memory-probe.mjs [pb|sb] [--only=files,realtime] [--seconds=8] [--rounds=5] [--most=25]
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { makePng, startServer } from '../lib/servers.mjs';

const arg = (name, fallback) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3) ?? fallback;
const kind = process.argv[2]?.startsWith('--') ? 'sb' : process.argv[2] ?? 'sb';
const seconds = Number(arg('seconds', 8)), rounds = Number(arg('rounds', 5)), most = Number(arg('most', 25)), only = arg('only')?.split(',');
const png = await makePng(320, 240);

const hooks = `
routerAdd("GET", "/work/{id}", (e) => {
  const record = $app.findRecordById("items", e.request.pathValue("id"))
  record.set("n", record.getInt("n") + 1)
  $app.save(record)
  const rows = arrayOf(new DynamicModel({ "id": "", "n": 0 }))
  $app.db().select("id", "n").from("items").limit(5).all(rows)
  const html = $template.loadString("<p>{{.n}}</p>").render({ "n": rows.length })
  return e.json(200, { "n": record.get("n"), "html": html, "hash": $security.sha256(html) })
})
routerAdd("GET", "/fails", () => { throw new BadRequestError("no", { "a": new ValidationError("b", "c") }) })
onRecordCreate((e) => { e.record.set("title", e.record.getString("title") + "!"); e.next() }, "items")
onRecordAfterUpdateSuccess((e) => { e.next(); $app.store().set("last", e.record.id) }, "items")
`;

// Each kind of work: one step, called again and again by a few clients at once.
const work = {
  records: async (c) => {
    const r = await c.json('POST', '/api/collections/items/records', { title: 'a title', n: 1, owner: c.user, data: { a: [1, 2, 3] } });
    await c.json('GET', `/api/collections/items/records/${r.id}?expand=owner`);
    await c.json('GET', `/api/collections/items/records?perPage=20&expand=owner&sort=-n&filter=${encodeURIComponent(`owner.name ~ 'user' && n >= ${Math.floor(Math.random() * 1000)}`)}`);
    await c.json('PATCH', `/api/collections/items/records/${r.id}?fields=title:excerpt(3)`, { 'n+': 2 });
    await c.send('DELETE', `/api/collections/items/records/${r.id}`);
  },
  auth: async (c) => {
    const { token } = await c.json('POST', '/api/collections/users/auth-with-password', { identity: 'user@example.test', password: 'pass123456' });
    await c.json('POST', '/api/collections/users/auth-refresh', undefined, token);
    await c.send('POST', '/api/collections/users/auth-with-password', { identity: 'user@example.test', password: 'wrong' });
    for (let i = 0; i < 5; i++) await c.send('GET', '/api/collections/users/records', undefined, token + 'x');
  },
  files: async (c) => {
    const form = new FormData();
    form.append('title', 'with a file');
    form.append('files', new Blob([png], { type: 'image/png' }), 'picture.png');
    form.append('files', new Blob(['x'.repeat(100_000)]), 'text.txt');
    const r = await c.json('POST', '/api/collections/items/records', form);
    for (const path of [`${r.files[0]}?thumb=100x100`, r.files[0], `${r.files[1]}?download=1`]) await c.send('GET', `/api/files/items/${r.id}/${path}`);
    await c.send('DELETE', `/api/collections/items/records/${r.id}`);
  },
  realtime: async (c) => {
    const stop = new AbortController();
    const res = await fetch(c.url + '/api/realtime', { signal: stop.signal });
    const reader = res.body.getReader();
    let text = '';
    const until = async (what) => { while (!text.includes(what)) { const { value, done } = await reader.read(); if (done) throw new Error('the stream ended'); text += Buffer.from(value).toString('utf8'); } };
    await until('\n\n');
    const clientId = /"clientId":"([^"]+)"/.exec(text)[1];
    await c.send('POST', '/api/realtime', { clientId, subscriptions: ['items/*', `items/x?options=${encodeURIComponent(JSON.stringify({ query: { expand: 'owner', fields: 'id' } }))}`] });
    const r = await c.json('POST', '/api/collections/items/records', { title: 'an event', owner: c.user });
    await until(r.id);
    stop.abort();
    await c.send('DELETE', `/api/collections/items/records/${r.id}`);
  },
  batch: async (c) => {
    const make = (n) => ({ method: 'POST', url: '/api/collections/items/records', body: { id: `batch${c.id()}`, title: 'item', n } });
    const ok = [make(1), make(2)];
    await c.json('POST', '/api/batch', { requests: [...ok, ...ok.map((r) => ({ method: 'DELETE', url: `${r.url}/${r.body.id}` }))] });
    await c.send('POST', '/api/batch', { requests: [make(3), { method: 'POST', url: '/api/collections/items/records', body: { n: 'not a number', owner: 'nobody' } }] });
    await c.send('POST', '/api/collections/items/records', '{"title": "broken');
    await c.send('GET', '/api/collections/items/records?filter=(((');
    await c.send('GET', '/api/collections/none/records');
  },
  hooks: async (c) => {
    const r = await c.json('POST', '/api/collections/items/records', { title: 'hooked' });
    await c.json('GET', '/work/' + r.id);
    await c.send('GET', '/fails');
    await c.send('DELETE', `/api/collections/items/records/${r.id}`);
  },
  superuser: async (c) => {
    const name = 'temp_' + c.id();
    await c.json('PATCH', '/api/settings', { meta: { appName: 'Memory' } }, c.token);
    await c.json('POST', '/api/collections', { name, type: 'base', fields: [{ name: 'a', type: 'text' }] }, c.token);
    await c.json('POST', `/api/collections/${name}/records`, { a: 'b' }, c.token);
    await c.json('GET', '/api/logs?perPage=30&sort=-created', undefined, c.token);
    await c.send('DELETE', '/api/collections/' + name, undefined, c.token);
    if (c.steps % 20 === 0) {
      await c.send('POST', '/api/backups', { name: `${name}.zip` }, c.token);
      await c.send('DELETE', `/api/backups/${name}.zip`, undefined, c.token);
    }
  },
};

function memoryMB(pids) {
  if (process.platform === 'win32') {
    const out = execFileSync('powershell', ['-NoProfile', '-Command', `Get-Process -Id ${pids.join(',')} | ForEach-Object { "$($_.Id) $($_.PrivateMemorySize64)" }`]).toString();
    return new Map(out.trim().split(/\r?\n/).map((l) => l.split(' ').map(Number)));
  }
  const out = execFileSync('ps', ['-o', 'pid=,rss=', '-p', pids.join(',')]).toString();
  return new Map(out.trim().split('\n').map((l) => l.trim().split(/\s+/).map(Number)).map(([pid, kb]) => [pid, kb * 1024]));
}

async function prepare(name) {
  const dir = mkdtempSync(join(tmpdir(), 'memory-'));
  if (name === 'hooks') writeFileSync(join(dir, 'main.pb.js'), hooks);
  const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] });
  const su = new PocketBase(srv.url);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.settings.update({ batch: { enabled: true, maxRequests: 10, timeout: 5 } });
  const user = await su.collection('users').create({ email: 'user@example.test', password: 'pass123456', passwordConfirm: 'pass123456', name: 'user' });
  await su.collections.create({
    name: 'items', type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '',
    fields: [{ name: 'title', type: 'text' }, { name: 'n', type: 'number' }, { name: 'data', type: 'json' }, { name: 'files', type: 'file', maxSelect: 5, thumbs: ['100x100'] }, { name: 'owner', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 1 }],
  });
  let ids = 0;
  const client = {
    url: srv.url, token: su.authStore.token, user: user.id, steps: 0, requests: 0,
    id: () => String(++ids).padStart(10, '0'),
    send: async (method, path, body, token) => {
      const form = body instanceof FormData, headers = {};
      if (token) headers.authorization = token;
      if (body !== undefined && !form) headers['content-type'] = 'application/json';
      const res = await fetch(srv.url + path, { method, headers, body: body === undefined ? undefined : form || typeof body === 'string' ? body : JSON.stringify(body) });
      client.requests++;
      return { status: res.status, text: Buffer.from(await res.arrayBuffer()).toString('utf8') };
    },
    json: async (...args) => {
      const r = await client.send(...args);
      if (r.status !== 200) throw new Error(`${name}: ${args[0]} ${args[1]}: ${r.status} ${r.text.slice(0, 300)}`);
      return JSON.parse(r.text);
    },
  };
  return { name, srv, dir, client, memory: [] };
}

const names = Object.keys(work).filter((n) => !only || only.includes(n));
const all = await Promise.all(names.map(prepare));
let failed = 0;
try {
  for (let round = 0; round <= rounds; round++) { // the first one warms up
    const end = Date.now() + (round === 0 ? seconds / 2 : seconds) * 1000;
    await Promise.all(all.flatMap((one) => Array.from({ length: one.name === 'superuser' ? 1 : 3 }, async () => {
      while (Date.now() < end) { one.client.steps++; await work[one.name](one.client); }
    })));
    await new Promise((r) => setTimeout(r, 1000));
    const used = memoryMB(all.map((one) => one.srv.proc.pid));
    for (const one of all) one.memory.push(used.get(one.srv.proc.pid) / 1048576);
  }
  for (const { name, client, memory } of all) {
    const [, ...m] = memory, grew = Math.min(...m.slice(-2)) - Math.min(...m.slice(0, 2));
    const bad = grew > most;
    if (bad) failed++;
    console.log(`${bad ? 'FAIL' : 'ok  '} ${name}: ${client.requests} requests, ${m.map((x) => x.toFixed(0)).join(', ')} MB after each round, ${grew.toFixed(1)} MB more at the end than at the start`);
  }
} finally {
  for (const one of all) { await one.srv.stop(); rmSync(one.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
}
console.log(failed ? `memory: ${failed} of ${all.length} servers still grow (at most ${most} MB is expected)` : `memory: levels off for all ${all.length} kinds of work`);
process.exit(failed ? 1 : 0);
