// Probe: settings edge cases (secret retention, array merging, null and wrong types, duplicate rules,
// cron macros, log effects, superuserIPs). Prints compact one-line results.
// Usage: node tests/probe/settings-edge-probe.mjs [pb|sb]
// Expected differences in the diff (last checked 2026-12-22): a body of null (PocketBase's handler panics and answers
// 500, SmrutiBase changes nothing), and execTime, which Go's clock on Windows often gives as 0.
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const brief = (x) => JSON.stringify(x);
try {
  const pb = new PocketBase(srv.url);
  await pb.collection('_superusers').authWithPassword(srv.email, srv.password);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${brief(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${brief(e.response)}`); }
  };
  const patch = (body) => pb.send('/api/settings', { method: 'PATCH', body: JSON.stringify(body), headers: { 'content-type': 'application/json' } });
  const s3 = { enabled: true, bucket: 'b', region: 'r', endpoint: 'https://s3.example.com', accessKey: 'k', secret: 'sec' };

  await show('s3 enable with secret', async () => (await patch({ s3 })).s3);
  await show('later patch keeps the secret', async () => (await patch({ meta: { appName: 'A' } })).meta.appName);
  await show('s3.secret empty string', async () => (await patch({ s3: { secret: '' } })).s3);
  await show('rules element merge', async () => (await patch({ rateLimits: { rules: [{ label: '/api/x' }] } })).rateLimits.rules);
  await show('rules shorter list', async () => (await patch({ rateLimits: { rules: [{ label: '/api/', audience: '', duration: 10, maxRequests: 300 }, { label: '/api/y', duration: 1, maxRequests: 1 }] } })).rateLimits.rules);
  await show('rules duplicate', async () => (await patch({ rateLimits: { rules: [{ label: '/api/', duration: 1, maxRequests: 1 }, { label: '/api/', duration: 2, maxRequests: 2 }] } })).rateLimits.rules);
  await show('rules labels', async () => (await patch({ rateLimits: { rules: [
    { label: 'GET /api/a', duration: 1, maxRequests: 1 }, { label: 'users:auth', duration: 1, maxRequests: 1 },
    { label: '*:listAuthMethods', duration: 1, maxRequests: 1 }, { label: 'x', duration: 1, maxRequests: 1 }, { label: '/api/a/', audience: '@auth', duration: 1, maxRequests: 1 }] } })).rateLimits.rules);
  await show('superuserIPs null', async () => (await patch({ superuserIPs: null })).superuserIPs);
  await show('rules null', async () => (await patch({ rateLimits: { rules: null } })).rateLimits);
  await show('rules empty', async () => (await patch({ rateLimits: { rules: [] } })).rateLimits);
  await show('rules empty + enabled', async () => (await patch({ rateLimits: { rules: [], enabled: true } })).rateLimits);
  await show('meta.appName null', async () => (await patch({ meta: { appName: null } })).meta.appName);
  await show('meta null', async () => (await patch({ meta: null })).meta.appName);
  await show('float into int', async () => (await patch({ logs: { maxDays: 3.5 } })).logs);
  await show('string number into int', async () => (await patch({ logs: { maxDays: '4' } })).logs);
  await show('bool into string', async () => (await patch({ meta: { appName: true } })).meta);
  await show('uppercase keys', async () => (await patch({ META: { APPNAME: 'Upper' } })).meta.appName);
  await show('top-level array', async () => await patch([1, 2]));
  await show('invalid json', async () => await pb.send('/api/settings', { method: 'PATCH', body: '{bad', headers: { 'content-type': 'application/json' } }));
  await show('empty body', async () => (await pb.send('/api/settings', { method: 'PATCH' })).meta.appName);
  await show('cron @daily', async () => (await patch({ backups: { cron: '@daily' } })).backups.cron);
  await show('cron ranges', async () => (await patch({ backups: { cron: '*/5 1-3 1,15 * 0-6' } })).backups.cron);
  await show('cron bad range', async () => (await patch({ backups: { cron: '61 * * * *' } })).backups.cron);
  await show('cron 6 fields', async () => (await patch({ backups: { cron: '0 0 0 * * *' } })).backups.cron);
  await show('cronMaxKeep 0 with empty cron', async () => (await patch({ backups: { cron: '', cronMaxKeep: 0 } })).backups);
  await show('appURL variants', async () => (await patch({ meta: { appURL: 'localhost:8090' } })).meta.appURL);
  await show('appURL ftp', async () => (await patch({ meta: { appURL: 'ftp://x.example.com' } })).meta.appURL);
  await show('senderAddress with name', async () => (await patch({ meta: { senderAddress: 'Joe <joe@example.com>' } })).meta.senderAddress);
  await show('smtp port huge', async () => (await patch({ smtp: { enabled: true, host: 'h', port: 70000 } })).smtp);
  await show('smtp authMethods', async () => [(await patch({ smtp: { enabled: false, authMethod: 'PLAIN' } })).smtp.authMethod, (await patch({ smtp: { authMethod: 'LOGIN' } })).smtp.authMethod]);
  await show('smtp disabled bad authMethod', async () => (await patch({ smtp: { enabled: false, authMethod: 'NOPE' } })).smtp.authMethod);
  await show('logs.minLevel negative', async () => (await patch({ logs: { minLevel: -100 } })).logs);
  await show('accentColor', async () => (await patch({ meta: { accentColor: 'not-a-color' } })).meta.accentColor);
  await show('smtp host not a host', async () => (await patch({ smtp: { enabled: true, host: 'bad host!', port: 25 } })).smtp);
  await show('accentColor 7 non-hex', async () => (await patch({ meta: { accentColor: '#zzzzzz' } })).meta.accentColor);
  await show('logs big numbers', async () => (await pb.send('/api/settings', { method: 'PATCH', body: '{"logs":{"maxDays":9007199254740993,"maxDataSize":9007199254740993,"minLevel":9007199254740993}}', headers: { 'content-type': 'application/json' } })).logs);
  await show('trustedProxy header value', async () => (await patch({ trustedProxy: { headers: ['X Bad Header', 'x-forwarded-for'] } })).trustedProxy);

  for (const cron of ['abc * * * *', '*/0 * * * *', '*/60 * * * *', '5/2 * * * *', '1-2-3 * * * *', '5-3 * * * *', '70-80 * * * *', '1/2/3 * * * *', '* 24 * * *', '* * 0 * *', '* * * 13 *', '* * * * 7', '0  0 * * *', ' 0 0 * * *', '1-x * * * *', '@every 5m', '@DAILY'])
    await show(`cron ${JSON.stringify(cron)}`, async () => (await patch({ backups: { cron, cronMaxKeep: 1 } })).backups.cron);
  await patch({ backups: { cron: '' } });
  for (const [a, b] of [['', '@guest'], ['@guest', '@auth'], ['@auth', '@auth'], ['', '']])
    await show(`rules same label audiences ${JSON.stringify([a, b])}`, async () => (await patch({ rateLimits: { rules: [{ label: '/api/', audience: a, duration: 1, maxRequests: 1 }, { label: '/api/', audience: b, duration: 1, maxRequests: 1 }] } })).rateLimits.rules.length);
  await show('rules three dupes', async () => (await patch({ rateLimits: { rules: [{ label: 'a', duration: 1, maxRequests: 1 }, { label: 'a', duration: 1, maxRequests: 1 }, { label: 'a', duration: 1, maxRequests: 1 }] } })).rateLimits.rules.length);
  await show('rules negative', async () => (await patch({ rateLimits: { rules: [{ label: 'a', duration: -1, maxRequests: -1 }] } })).rateLimits.rules);
  await show('rules bad label and dupe', async () => (await patch({ rateLimits: { rules: [{ label: 'a!', duration: 1, maxRequests: 1 }, { label: 'a!', duration: 1, maxRequests: 1 }] } })).rateLimits.rules);
  await patch({ rateLimits: { rules: [{ label: '/api/', duration: 10, maxRequests: 300 }] } });
  await show('batch enabled with zeros', async () => (await patch({ batch: { enabled: true, maxRequests: 0, timeout: 0, maxBodySize: 0 } })).batch);
  await show('batch disabled negative', async () => (await patch({ batch: { enabled: false, maxRequests: -1 } })).batch);
  await patch({ batch: { enabled: false, maxRequests: 50, timeout: 3 } });
  await show('s3 disabled bad endpoint', async () => (await patch({ s3: { enabled: false, endpoint: 'bad' } })).s3);
  await show('s3 disabled empty endpoint', async () => (await patch({ s3: { enabled: false, endpoint: '' } })).s3);
  await show('smtp localName', async () => (await patch({ smtp: { enabled: true, host: 'h', port: 25, localName: 'bad name!' } })).smtp);
  await show('smtp negative port', async () => (await patch({ smtp: { enabled: true, host: 'h', port: -1 } })).smtp);
  await show('smtp disabled empty host', async () => (await patch({ smtp: { enabled: false, host: '', port: 0 } })).smtp);
  await show('senderName 300', async () => (await patch({ meta: { senderName: 'x'.repeat(300) } })).meta.senderName.length);
  await show('appName 255', async () => (await patch({ meta: { appName: 'x'.repeat(255) } })).meta.appName.length);
  await show('appURL list', async () => {
    const out = {};
    for (const u of ['http://localhost', 'https://a.b', 'a.b', 'localhost', 'http://', 'http://x', 'http://1.2.3.4:80/p?q#h', 'mailto:a@b.c', '.a.com', 'http://a b.com', 'http://[::1]:8090', 'javascript:alert(1)', 'http://café.example', 'xx', 'a.b/c d']) {
      try { await patch({ meta: { appURL: u } }); out[u] = 'ok'; } catch (e) { out[u] = e.response.data.meta?.appURL?.code ?? e.status; }
    }
    await patch({ meta: { appURL: 'http://localhost:8090' } });
    return out;
  });
  await show('email list', async () => {
    const out = {};
    for (const a of ['a@b', 'a@b.c', 'a.b@c.d', 'a+b@c.io', 'a@-b.c', 'a b@c.d', '"a b"@c.d', 'a@b..c', 'ä@b.de', 'a@[1.2.3.4]', 'A@B.CO']) {
      try { await patch({ meta: { senderAddress: a } }); out[a] = 'ok'; } catch (e) { out[a] = e.response.data.meta?.senderAddress?.code ?? e.status; }
    }
    await patch({ meta: { senderAddress: 'support@example.com' } });
    return out;
  });
  await show('ip list', async () => {
    const out = {};
    for (const ip of ['1.2.3.4', '1.2.3.4/32', '::1', '2001:db8::/32', '1.2.3.4/33', '1.2.3', ' 1.2.3.4', '01.2.3.4', '10.0.0.1/8', 'fe80::1%eth0']) {
      try { await patch({ rateLimits: { excludedIPs: [ip] } }); out[ip] = 'ok'; } catch (e) { out[ip] = e.response.data.rateLimits?.excludedIPs?.[0]?.code ?? e.status; }
    }
    await patch({ rateLimits: { excludedIPs: [] } });
    return out;
  });
  await show('maxDays null', async () => (await patch({ logs: { maxDays: null } })).logs);
  await patch({ logs: { maxDays: 5 } });
  await show('numbers: big, negative zero, exponent', async () => {
    const out = {};
    for (const raw of ['{"logs":{"maxDays":9223372036854775807}}', '{"logs":{"maxDays":9223372036854775808}}', '{"logs":{"maxDays":-0}}', '{"logs":{"maxDays":1e1}}', '{"logs":{"maxDays":2.0}}', 'null', '{}', '[]', '"x"']) {
      try { const r = await pb.send('/api/settings', { method: 'PATCH', body: raw, headers: { 'content-type': 'application/json' } }); out[raw] = r.logs.maxDays; }
      catch (e) { out[raw] = `${e.status} ${e.response.message}`; }
    }
    await patch({ logs: { maxDays: 5 } });
    return out;
  });
  await show('duplicate keys', async () => (await pb.send('/api/settings', { method: 'PATCH', body: '{"meta":{"appName":"one","appName":"two"}}', headers: { 'content-type': 'application/json' } })).meta.appName);
  await show('form body', async () => (await pb.send('/api/settings', { method: 'PATCH', body: new URLSearchParams({ 'meta.appName': 'Form' }) })).meta.appName);

  // log effects: send one request per setting and read the newest log entry
  const lastLog = async (marker) => {
    await new Promise((r) => setTimeout(r, 6000)); // stored every 3 s; some of these settings keep a marked request out of the log
    const list = await pb.logs.getList(1, 5, { filter: `data.url ~ '${marker}'`, sort: '-created' });
    // requests of the same moment are logged in any order
    list.items.sort((a, b) => (a.data.url < b.data.url ? -1 : 1));
    return list.items.map((i) => ({ level: i.level, message: i.message, data: i.data.authId ? { ...i.data, authId: '<id>' } : i.data }));
  };
  await patch({ logs: { maxDays: 5, logIP: true, logAuthId: true }, trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: false } });
  await fetch(srv.url + '/api/health?m=one', { headers: { 'X-Real-IP': '203.0.113.7' } });
  await fetch(srv.url + '/api/health?m=one-auth', { headers: { Authorization: pb.authStore.token } });
  await patch({ trustedProxy: { headers: ['X-Forwarded-For'], useLeftmostIP: false } });
  await fetch(srv.url + '/api/health?m=xff-right', { headers: { 'X-Forwarded-For': '198.51.100.1, bad, 198.51.100.2' } });
  await patch({ trustedProxy: { headers: ['X-Forwarded-For'], useLeftmostIP: true } });
  await fetch(srv.url + '/api/health?m=xff-left', { headers: { 'X-Forwarded-For': 'bad, 198.51.100.1, 198.51.100.2' } });
  await fetch(srv.url + '/api/health?m=xff-v6', { headers: { 'X-Forwarded-For': '2001:db8::1' } });
  await show('logs with logIP, logAuthId, proxy headers', () => lastLog('m='));
  await patch({ logs: { logIP: false, logAuthId: false } });
  await fetch(srv.url + '/api/health?m=two');
  await show('logs with logIP=false', () => lastLog('m=two'));
  await patch({ logs: { maxDays: 0 } });
  await fetch(srv.url + '/api/health?m=three');
  await show('logs with maxDays=0', () => lastLog('m=three'));
  await patch({ logs: { maxDays: 5 } });
  await show('logs after maxDays back to 5', () => lastLog('m='));
  await show('superuserIPs loopback CIDR', async () => (await patch({ superuserIPs: ['127.0.0.0/8'] })).superuserIPs);
  await show('superuserIPs other ip', async () => { await patch({ superuserIPs: ['10.9.9.9'] }); return pb.settings.getAll(); });
  await show('superuserIPs: wrong password sign-in', async () => new PocketBase(srv.url).collection('_superusers').authWithPassword(srv.email, 'wrong-password-1'));
  await show('superuserIPs: new superuser sign-in', async () => (await new PocketBase(srv.url).collection('_superusers').authWithPassword(srv.email, srv.password)).record.email === srv.email);
  await show('superuserIPs: user request', async () => pb.collection('_superusers').getList(1, 1));
  await show('superuserIPs: auth-refresh', async () => pb.collection('_superusers').authRefresh());
  await show('superuserIPs: guest health', async () => new PocketBase(srv.url).health.check());
} finally {
  await srv.stop();
}
