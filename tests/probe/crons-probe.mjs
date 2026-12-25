// Probe: the cron scheduler and its jobs (PocketBase's tools/cron and app.Cron()), through the crons API (GET /api/crons,
// POST /api/crons/{id}): who may call it, the system jobs and their order, `?fields=`, an unknown job, the backup job
// that follows backups.cron (a macro, a change, removal), scheduled backups run by hand (names, cronMaxKeep, a long app
// name), a backup that fails (S3 down: the error log and the alert email to every superuser), the expired OTP and MFA
// clean-ups (realtime delete events, as they delete through the model layer), the logs clean-up and the database
// optimize job, the warnings and errors they log, and the request log of the crons routes. With --tick it also waits
// for a minute tick of "* * * * *" (up to about 70 s) to see when a scheduled backup starts.
// Usage: node tests/probe/crons-probe.mjs [pb|sb] [--tick]
// Expected differences: the backup prefix (pb_ against sb_, D6) is masked.
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { EventSource } from 'eventsource';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';
import { startS3 } from '../lib/s3.mjs';

globalThis.EventSource ??= EventSource;
const kind = process.argv[2] ?? 'pb';
const tick = process.argv.includes('--tick');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const smtp = await startSmtp();
const s3 = await startS3({ buckets: ['backups'] });
const srv = await startServer(kind);
const ids = new Map();
const mask = (s) => String(s)
  .replace(/[ps]b_backup_/g, 'xb_backup_')
  .replace(/\d{14}\.zip/g, '<stamp>.zip')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d(\.\d+)?Z/g, '<date>')
  .replace(/127\.0\.0\.1:\d+/g, '127.0.0.1:<port>')
  .replace(/pbc_\d+/g, '<colid>')
  .replaceAll(srv.email, '<superuser>')
  .replace(/(?<![A-Za-z0-9_])[a-z0-9]{15}(?![A-Za-z0-9_])/g, (m) => {
    if (!ids.has(m)) ids.set(m, `<id${ids.size + 1}>`);
    return ids.get(m);
  });

async function api(method, path, body, token) {
  const res = await fetch(srv.url + path, {
    method,
    headers: { ...(body !== undefined ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await res.text();
  let json;
  try { json = text ? JSON.parse(text) : undefined; } catch { json = text; }
  // Log times have millisecond resolution and ties sort by random id: keep the next request's entry a few ms later.
  await sleep(5);
  return { status: res.status, json };
}
const show = async (label, method, path, body, token, pick = (j) => j) => {
  const r = await api(method, path, body, token);
  console.log(`${label}: ${r.status} ${mask(JSON.stringify(r.status < 300 && r.json !== undefined ? pick(r.json) : r.json))}`);
  return r;
};
// Polls until check() returns something truthy (or the time runs out) and returns it.
const until = async (check, ms = 10_000) => {
  const t0 = Date.now();
  for (;;) {
    const v = await check();
    if (v || Date.now() - t0 > ms) return v;
    await sleep(100);
  }
};

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const sdk = new PocketBase(srv.url);
  sdk.authStore.save(su);
  const appLogs = async () => (await api('GET', '/api/logs?perPage=50&sort=created,id&filter=' + encodeURIComponent("data.type != 'request'"), undefined, su))
    .json.items.map((l) => `L${l.level} ${l.message} ${JSON.stringify(l.data)}`);
  const seenLogs = new Set();
  // Logs are written in batches, so this waits until `expect` new entries are there (or 6 s when none are expected).
  const newLogs = async (label, expect = 0) => {
    const fresh = async () => (await appLogs()).filter((l) => !seenLogs.has(l));
    if (expect === 0) await sleep(6000);
    else await until(async () => (await fresh()).length >= expect, 15_000);
    const lines = await fresh();
    lines.forEach((l) => seenLogs.add(l));
    console.log(`${label} app logs: ${lines.length ? '\n  ' + lines.map(mask).join('\n  ') : 'none'}`);
  };
  const backups = async () => (await api('GET', '/api/backups', undefined, su)).json.map((b) => b.key).sort();
  // The job answers at once, makes its backup in the background and then deletes the oldest ones: wait for both.
  const backedUp = (before) => until(async () => {
    const now = await backups();
    return now.some((k) => !before.includes(k)) && now.filter((k) => k.startsWith('@auto_')).length <= 2; // cronMaxKeep
  });
  const settings = (patch) => api('PATCH', '/api/settings', patch, su);

  // 1. Access.
  console.log('--- access');
  await show('guest lists', 'GET', '/api/crons');
  await show('guest runs', 'POST', '/api/crons/__pbDBOptimize__');
  const user = (await api('POST', '/api/collections/users/records', { email: 'u1@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }, su)).json;
  const userToken = (await api('POST', '/api/collections/users/auth-with-password', { identity: 'u1@example.test', password: 'Password-123' })).json.token;
  await show('user lists', 'GET', '/api/crons', undefined, userToken);
  await show('user runs', 'POST', '/api/crons/__pbDBOptimize__', undefined, userToken);

  // 2. The system jobs.
  console.log('--- jobs');
  await show('list', 'GET', '/api/crons', undefined, su);
  await show('list ?fields=id', 'GET', '/api/crons?fields=id', undefined, su);
  await show('list ?fields=expression,nope', 'GET', '/api/crons?fields=expression,nope', undefined, su);
  await show('run an unknown job', 'POST', '/api/crons/nope', undefined, su);
  await show('run with an empty id', 'POST', '/api/crons/', undefined, su);
  await show('GET a job', 'GET', '/api/crons/__pbDBOptimize__', undefined, su);
  await show('run the database optimize job', 'POST', '/api/crons/__pbDBOptimize__', undefined, su);
  await show('run the logs clean-up', 'POST', '/api/crons/__pbLogsCleanup__', undefined, su);
  await newLogs('after the optimize and logs jobs');

  // 3. The backup job follows backups.cron.
  console.log('--- backup job');
  await show('backups.cron @daily', 'PATCH', '/api/settings', { backups: { cron: '@daily', cronMaxKeep: 2 } }, su, (j) => j.backups);
  await show('list', 'GET', '/api/crons', undefined, su);
  await show('backups.cron changed', 'PATCH', '/api/settings', { backups: { cron: '5 4 * * 1' } }, su, (j) => j.backups);
  await show('list', 'GET', '/api/crons', undefined, su);
  await show('another settings save', 'PATCH', '/api/settings', { meta: { appName: 'Cron probe' } }, su, (j) => j.meta.appName);
  await show('list', 'GET', '/api/crons', undefined, su);

  // 4. Scheduled backups run by hand: names, cronMaxKeep 2, manual backups never pruned.
  console.log('--- backups run by hand');
  await show('manual backup', 'POST', '/api/backups', { name: 'manual.zip' }, su);
  for (let i = 1; i <= 3; i++) {
    const before = await backups();
    await show(`run the backup job (${i})`, 'POST', '/api/crons/__pbAutoBackup__', undefined, su);
    await backedUp(before);
    await sleep(1100); // each run needs its own second for its name
    console.log(`  backups: ${mask(JSON.stringify(await backups()))}`);
  }
  await show('a 70-character app name', 'PATCH', '/api/settings', { meta: { appName: 'A Very Long Application Name ' + 'x'.repeat(41) } }, su, (j) => j.meta.appName.length);
  const beforeLong = await backups();
  await show('run the backup job', 'POST', '/api/crons/__pbAutoBackup__', undefined, su);
  await backedUp(beforeLong);
  console.log(`  backups: ${mask(JSON.stringify(await backups()))}`);
  await show('manual backup with the default name', 'POST', '/api/backups', {}, su);
  await sleep(500);
  console.log(`  backups: ${mask(JSON.stringify(await backups()))}`);
  await newLogs('after the backups');

  // 5. A backup that fails: S3 down. The error is logged and every superuser gets an alert email.
  console.log('--- failed backup');
  await api('POST', '/api/collections/_superusers/records', { email: 'second@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }, su);
  await show('SMTP and S3 for backups', 'PATCH', '/api/settings', {
    meta: { appName: 'Cron <probe> & "alerts" +1', senderName: 'Probe', senderAddress: 'probe@example.test' },
    smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, tls: false },
    backups: { s3: { enabled: true, bucket: 'backups', endpoint: s3.url, region: s3.region, accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true } },
  }, su, (j) => [j.meta.appName, j.smtp.enabled, j.backups.s3.enabled]);
  s3.state.down = true;
  smtp.clear();
  await show('run the backup job with S3 down', 'POST', '/api/crons/__pbAutoBackup__', undefined, su);
  await until(() => smtp.messages.length >= 2, 15_000);
  await smtp.idle();
  await sleep(1000);
  const mails = [...smtp.messages].sort((a, b) => a.to.join().localeCompare(b.to.join()));
  console.log(`  emails: ${mails.length}`);
  for (const m of mails) {
    const raw = m.raw.replace(/=\r\n/g, '');
    const header = (name) => raw.match(new RegExp(`^${name}: (.*)$`, 'mi'))?.[1];
    const html = raw.match(/<body>([\s\S]*?)<\/body>/)?.[1].replace(/=3D/g, '=').replace(/\s+/g, ' ').trim();
    console.log(`  to=${mask(m.to.join(','))} from=${header('From')} subject=${mask(header('Subject'))}`);
    console.log(`  body: ${mask(html)}`);
  }
  s3.state.down = false;
  await newLogs('after the failed backup', 2);
  await show('S3 off again', 'PATCH', '/api/settings', { backups: { s3: { enabled: false } }, smtp: { enabled: false } }, su, (j) => j.backups.s3.enabled);

  // 6. Expired OTPs and MFA sessions: the hourly clean-ups delete them through the model layer (realtime events).
  console.log('--- OTP and MFA clean-ups');
  await show('short OTP and MFA durations', 'PATCH', '/api/collections/users', { otp: { enabled: true, duration: 10 }, mfa: { enabled: true, duration: 10 } }, su, (j) => [j.otp.duration, j.mfa.duration]);
  await show('an OTP', 'POST', '/api/collections/_otps/records', { collectionRef: user.collectionId, recordRef: user.id, password: '123456' }, su, (j) => j.id);
  await show('an MFA session', 'POST', '/api/collections/_mfas/records', { collectionRef: user.collectionId, recordRef: user.id, method: 'password' }, su, (j) => j.id);
  const events = [];
  await sdk.collection('_otps').subscribe('*', (e) => events.push(`_otps ${e.action} ${e.record.id}`));
  await sdk.collection('_mfas').subscribe('*', (e) => events.push(`_mfas ${e.action} ${e.record.id}`));
  await show('run the OTP clean-up before expiry', 'POST', '/api/crons/__pbOTPCleanup__', undefined, su);
  await show('run the MFA clean-up before expiry', 'POST', '/api/crons/__pbMFACleanup__', undefined, su);
  await sleep(1000);
  const count = async (c) => (await api('GET', `/api/collections/${c}/records?perPage=1`, undefined, su)).json.totalItems;
  console.log(`  otps ${await count('_otps')}, mfas ${await count('_mfas')}, events ${JSON.stringify(events)}`);
  await sleep(10_500);
  await show('run the OTP clean-up after expiry', 'POST', '/api/crons/__pbOTPCleanup__', undefined, su);
  await until(async () => (await count('_otps')) === 0, 5000);
  await show('run the MFA clean-up after expiry', 'POST', '/api/crons/__pbMFACleanup__', undefined, su);
  await until(async () => (await count('_mfas')) === 0, 5000);
  await sleep(500);
  console.log(`  otps ${await count('_otps')}, mfas ${await count('_mfas')}, events ${mask(JSON.stringify(events.sort()))}`);
  sdk.realtime.unsubscribe();
  await newLogs('after the clean-ups');

  // 7. Removing backups.cron removes its job.
  console.log('--- backup job removed');
  await show('backups.cron empty', 'PATCH', '/api/settings', { backups: { cron: '' } }, su, (j) => j.backups);
  await show('list', 'GET', '/api/crons', undefined, su);
  await show('run the removed job', 'POST', '/api/crons/__pbAutoBackup__', undefined, su);

  // 8. The request log of the crons routes.
  console.log('--- request log');
  await logsStored(srv.url, su);
  const reqLogs = await api('GET', '/api/logs?perPage=100&sort=created,id&filter=' + encodeURIComponent("data.url ~ '/api/crons'"), undefined, su);
  for (const l of reqLogs.json.items) {
    const d = l.data;
    console.log(mask(`L${l.level} ${d.method} ${d.url} ${d.status} auth=${d.auth} ${l.message} ${d.error ?? ''} ${d.details ? JSON.stringify(d.details) : ''}`.trimEnd()));
  }

  // 9. A minute tick (optional): a "* * * * *" backup starts within the first seconds of the minute.
  if (tick) {
    console.log('--- tick');
    const before = await backups();
    await settings({ backups: { cron: '* * * * *', cronMaxKeep: 20 } });
    const started = Date.now();
    const fresh = await until(async () => (await backups()).find((k) => !before.includes(k)), 75_000);
    console.log(`  new backup after a tick: ${!!fresh}, its name's seconds: ${fresh?.match(/(\d\d)\.zip$/)?.[1]}, waited under 75 s: ${Date.now() - started < 75_000}`);
    await settings({ backups: { cron: '' } });
  }
} finally {
  await srv.stop();
  await smtp.stop();
  await s3.stop();
}
