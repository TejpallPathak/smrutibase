// Smoke test against an already-running server (e.g. the binary inside a Linux distro container),
// through the official PocketBase JS SDK. Covers the paths that touch the OS: TLS-free crypto (JWT HMAC,
// bcrypt), SQLite, file storage + thumbnails, realtime (SSE), logs, backups (zip), S3 storage and SMTP: over plain TCP
// they need no TLS; over https or SMTP with TLS .NET loads TLS only then, so on an image without OpenSSL 3 they must fail
// with a 400, not a crash (D9). The fake S3 and SMTP servers run in this process on 127.0.0.1, so the server must share
// the network (docker --network host).
// Usage: SMOKE_EMAIL=... SMOKE_PASSWORD=... node tests/smoke/smoke.mjs --url=http://127.0.0.1:8090 [--label=debian-12]
import { EventSource } from 'eventsource';
import PocketBase from 'pocketbase';
import { startS3 } from '../lib/s3.mjs';
import { makePng, pngSize, setupSchema } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';

globalThis.EventSource = EventSource;
const arg = (name, fallback) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=').slice(1).join('=') ?? fallback;
const url = arg('url');
const name = arg('label', url);
const email = process.env.SMOKE_EMAIL, password = process.env.SMOKE_PASSWORD;
if (!url || !email || !password) throw new Error('need --url and SMOKE_EMAIL / SMOKE_PASSWORD');

const steps = [];
const step = async (title, fn) => {
  const t0 = performance.now();
  try { steps.push({ title, ok: true, detail: (await fn()) ?? '', ms: Math.round(performance.now() - t0) }); }
  catch (err) { steps.push({ title, ok: false, detail: String(err?.message ?? err).split('\n')[0], ms: Math.round(performance.now() - t0) }); }
};
const expect = (cond, msg) => { if (!cond) throw new Error(msg); };

let token, user, note;
const pb = new PocketBase(url);
await step('health', async () => { const r = await fetch(`${url}/api/health`); expect(r.ok, `status ${r.status}`); });
await step('superuser sign-in + create schema (JWT HMAC, bcrypt)', async () => { token = await setupSchema({ url, email, password }); });
await step('sign up + sign in', async () => {
  user = await pb.collection('users').create({ email: 'smoke@example.test', password: 'password123', passwordConfirm: 'password123' });
  const auth = await pb.collection('users').authWithPassword('smoke@example.test', 'password123');
  expect(auth.token && pb.authStore.isValid, 'no token');
});
let events = [];
await step('realtime subscribe (SSE)', async () => {
  await pb.collection('notes').subscribe('*', (e) => events.push(e.action));
});
await step('create with file upload (storage, MIME sniffing)', async () => {
  const form = new FormData();
  form.append('title', 'smoke');
  form.append('owner', user.id);
  form.append('attachment', new Blob([await makePng(64, 48)], { type: 'image/png' }), 'pic.png');
  note = await pb.collection('notes').create(form);
  expect(note.attachment, 'no stored file name');
});
await step('realtime event delivered', async () => {
  for (let i = 0; i < 50 && !events.includes('create'); i++) await new Promise((r) => setTimeout(r, 100));
  expect(events.includes('create'), `events: ${events.join(',') || 'none'}`);
});
await step('thumbnail 100x100 (image decode/encode)', async () => {
  const r = await fetch(pb.files.getURL(note, note.attachment, { thumb: '100x100' }));
  expect(r.ok, `status ${r.status}`);
  const size = pngSize(Buffer.from(await r.arrayBuffer()));
  expect(size === '100x100', `thumb is ${size}`);
  return size;
});
await step('list with filter + sort', async () => {
  const list = await pb.collection('notes').getList(1, 20, { filter: `title = "smoke"`, sort: '-created' });
  expect(list.totalItems === 1, `totalItems ${list.totalItems}`);
});
await step('unsubscribe + delete', async () => {
  await pb.collection('notes').unsubscribe();
  await pb.collection('notes').delete(note.id);
});
await step('logs recorded', async () => {
  for (let i = 0; i < 40; i++) {
    const r = await fetch(`${url}/api/logs?perPage=1`, { headers: { authorization: token } });
    const j = await r.json();
    if (j.totalItems > 0) return `${j.totalItems} entries`;
    await new Promise((r2) => setTimeout(r2, 250));
  }
  throw new Error('no log entries after 10 s');
});
await step('backup (zip)', async () => {
  const r = await fetch(`${url}/api/backups`, { method: 'POST', headers: { authorization: token, 'content-type': 'application/json' }, body: '{}' });
  expect(r.status === 204, `status ${r.status}`);
  const list = await (await fetch(`${url}/api/backups`, { headers: { authorization: token } })).json();
  expect(list.length === 1, `${list.length} backups`);
  return `${(list[0].size / 1024).toFixed(0)} KB`;
});

const s3 = await startS3({ buckets: ['files'] });
const settings = (body) => fetch(`${url}/api/settings`, { method: 'PATCH', headers: { authorization: token, 'content-type': 'application/json' }, body: JSON.stringify(body) });
const testS3 = () => fetch(`${url}/api/settings/test/s3`, { method: 'POST', headers: { authorization: token, 'content-type': 'application/json' }, body: '{"filesystem":"storage"}' });
const s3cfg = (endpoint) => ({ s3: { enabled: true, bucket: 'files', region: s3.region, endpoint, accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true } });
try {
  await step('S3 over http: test, upload, thumbnail (no TLS)', async () => {
    expect((await settings(s3cfg(s3.url))).ok, 'settings refused');
    const t = await testS3();
    expect(t.status === 204, `test/s3: ${t.status} ${await t.text()}`);
    const form = new FormData();
    form.append('title', 'smoke s3');
    form.append('owner', user.id);
    form.append('attachment', new Blob([await makePng(64, 48)], { type: 'image/png' }), 'pic.png');
    const rec = await pb.collection('notes').create(form);
    expect(s3.keys('files').some((k) => k.endsWith('/' + rec.attachment)), 'the file is not in the bucket');
    const r = await fetch(pb.files.getURL(rec, rec.attachment, { thumb: '100x100' }));
    expect(r.ok, `thumb status ${r.status}`);
    const size = pngSize(Buffer.from(await r.arrayBuffer()));
    expect(size === '100x100', `thumb is ${size}`);
    await pb.collection('notes').delete(rec.id);
    return `${s3.keys('files').length} objects before cleanup`;
  });
  await step('S3 over https: a 400, and the server keeps running', async () => {
    expect((await settings(s3cfg(s3.url.replace('http:', 'https:')))).ok, 'settings refused');
    const t = await testS3();
    const body = await t.text();
    expect(t.status === 400, `test/s3: ${t.status} ${body}`);
    const h = await fetch(`${url}/api/health`);
    expect(h.ok, `health afterwards: ${h.status}`);
    return JSON.parse(body).message.replace(/\s+/g, ' ').replace(/^.*?Put "[^"]*": /, '').slice(0, 160); // the cause, after the URL
  });
} finally {
  await settings({ s3: { enabled: false } }).catch(() => {});
  await s3.stop();
}

const smtp = await startSmtp({ username: 'smoke', password: 'smoke-pass' });
const testEmail = () => fetch(`${url}/api/settings/test/email`, { method: 'POST', headers: { authorization: token, 'content-type': 'application/json' }, body: '{"email":"smoke-to@example.test","template":"verification"}' });
try {
  await step('SMTP: a test email reaches the fake server (no TLS)', async () => {
    expect((await settings({ smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, username: 'smoke', password: 'smoke-pass', tls: false } })).ok, 'settings refused');
    const t = await testEmail();
    expect(t.status === 204, `test/email: ${t.status} ${await t.text()}`);
    const m = await smtp.waitFor((x) => x.to.includes('smoke-to@example.test'), 5000);
    return `${m.raw.length} bytes`;
  });
  await step('SMTP with TLS: a 400, and the server keeps running', async () => {
    expect((await settings({ smtp: { tls: true } })).ok, 'settings refused');
    const t = await testEmail();
    const body = await t.text();
    expect(t.status === 400, `test/email: ${t.status} ${body}`);
    const h = await fetch(`${url}/api/health`);
    expect(h.ok, `health afterwards: ${h.status}`);
    return JSON.parse(body).message.replace(/\s+/g, ' ').replace(/^Failed to send the test email\. Raw error: /, '').slice(0, 160);
  });
} finally {
  await settings({ smtp: { enabled: false, tls: false } }).catch(() => {});
  await smtp.stop();
}

const passed = steps.filter((s) => s.ok).length;
console.log(`${name}: ${passed}/${steps.length} smoke steps passed`);
for (const s of steps) console.log(`  ${s.ok ? 'pass' : 'FAIL'} ${s.title}${s.detail ? ` (${s.detail})` : ''}`);
process.exitCode = passed === steps.length ? 0 : 1;
