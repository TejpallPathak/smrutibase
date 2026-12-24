// Probe: prints PocketBase's settings API responses (GET, PATCH ok, PATCH invalid) so SmrutiBase can match them.
// Usage: node tests/probe/settings-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
try {
  const pb = new PocketBase(srv.url);
  await pb.collection('_superusers').authWithPassword(srv.email, srv.password);
  const show = async (label, fn) => {
    try { console.log(`--- ${label}\n` + JSON.stringify(await fn(), null, 2)); }
    catch (e) { console.log(`--- ${label} (error ${e.status})\n` + JSON.stringify(e.response, null, 2)); }
  };
  await show('GET /api/settings', () => pb.settings.getAll());
  await show('PATCH meta.appName + logs.maxDays', () => pb.settings.update({ meta: { appName: 'Probe' }, logs: { maxDays: 3 } }));
  await show('PATCH invalid values', () => pb.settings.update({ meta: { appName: '', appURL: 'not a url' }, logs: { maxDays: -1 }, batch: { maxRequests: -5 } }));
  await show('PATCH unknown key', () => pb.settings.update({ nope: 1 }));
  await show('PATCH more invalid values', () => pb.settings.update({
    meta: { appName: 'x'.repeat(300), senderName: '', senderAddress: 'bad', appURL: '' },
    smtp: { enabled: true, host: '', port: 0, authMethod: 'NOPE' },
    s3: { enabled: true },
    backups: { cron: 'not a cron', cronMaxKeep: 0, s3: { enabled: true, endpoint: 'bad' } },
    rateLimits: { enabled: true, rules: [{ label: '', audience: 'x', duration: 0, maxRequests: 0 }, { label: 'bad label!', duration: 1, maxRequests: 1 }], excludedIPs: ['nope'] },
    trustedProxy: { headers: [''] },
    superuserIPs: ['nope'],
    logs: { maxDataSize: -1, minLevel: 99 },
    batch: { timeout: -1, maxBodySize: -1 },
  }));
  await show('PATCH wrong type', () => pb.settings.update({ logs: { maxDays: 'abc' } }));
  await show('PATCH valid extras', () => pb.settings.update({
    backups: { cron: '0 0 * * *', cronMaxKeep: 2 }, batch: { enabled: true, maxRequests: 10 }, trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: true },
    superuserIPs: ['127.0.0.1', '10.0.0.0/8'], smtp: { password: 'secret1' }, s3: { secret: 'secret2' },
    rateLimits: { rules: [{ label: '/api/', audience: '@guest', duration: 10, maxRequests: 100 }] },
  }));
  await show('GET after a non-superuser sign-in attempt', async () => {
    await pb.collection('users').create({ email: 'probe@example.com', password: 'probe12345', passwordConfirm: 'probe12345' });
    const u = new PocketBase(srv.url);
    await u.collection('users').authWithPassword('probe@example.com', 'probe12345');
    return u.settings.getAll();
  });
  await show('GET as guest', () => new PocketBase(srv.url).settings.getAll());
} finally {
  await srv.stop();
}
