// Probe: form bodies on the routes that bind the whole body into settings, a collection or a batch (TASKS B19):
// multipart and URL-encoded values ("smtp.host", "logs.maxDays", a repeated name), @jsonPayload over them, several
// @jsonPayload values, values of the wrong type, and the details in the request log.
//
//   node tests/probe/form-body-probe.mjs pb > pb.txt
//   node tests/probe/form-body-probe.mjs sb > sb.txt
//
// Known differences, all on purpose:
//  - collections: PocketBase's form decoder turns every rule that is null (superusers only) into "" (everyone), sent or
//    not, so renaming a locked collection with a form opens it to guests. SmrutiBase changes only the rules that are
//    sent. (That is also why PocketBase can't create an auth or a view collection from a form.) It panics, and answers
//    500, when "fields" is a plain value; SmrutiBase ignores it.
//  - settings: a @jsonPayload of null makes PocketBase panic (500); SmrutiBase changes nothing.
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { LOG_MARK, logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const srv = await startServer(process.argv[2] ?? 'pb');
try {
  const su = new PocketBase(srv.url); su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const token = su.authStore.token;
  const send = async (method, path, entries, type) => {
    let body; const headers = { authorization: token };
    if (type === 'url') { body = new URLSearchParams(entries).toString(); headers['content-type'] = 'application/x-www-form-urlencoded'; }
    else { body = new FormData(); for (const [k, v] of entries) body.append(k, v); }
    const res = await fetch(srv.url + path, { method, headers, body });
    let j; try { j = await res.json(); } catch { j = null; }
    return [res.status, j];
  };
  const pick = (s) => s && s.meta ? { app: s.meta.appName, url: s.meta.appURL, hide: s.meta.hideControls, smtp: s.smtp, logs: s.logs, batch: s.batch, ips: s.superuserIPs, proxy: s.trustedProxy, rate: s.rateLimits?.enabled, rules: s.rateLimits?.rules?.length, bk: { cron: s.backups.cron, keep: s.backups.cronMaxKeep, b: s.backups.s3.bucket }, s3: s.s3.bucket } : s;
  const settings = [
    [['logs.maxDays', '']], // first: it deletes the log entries that are stored by then, and speed decides which are
    [['meta.appName', 'Form app'], ['meta.hideControls', 'true']], [['meta.appName', 'a'], ['meta.appName', 'b']], [['appName', 'x']], [['logs.maxDays', '7'], ['logs.minLevel', '-4'], ['logs.logIP', 'false']], [['logs.maxDays', 'x']],
    [['smtp.enabled', 'maybe']], [['smtp.enabled', 'true'], ['smtp.host', 'h.example.com'], ['smtp.port', '2525'], ['smtp.password', 'secret']], [['smtp.enabled', '']], [['smtp.host', '']],
    [['superuserIPs', '127.0.0.1'], ['superuserIPs', '::1']], [['superuserIPs', '']], [['backups.cron', '0 0 * * *'], ['backups.cronMaxKeep', '4']], [['backups.s3.bucket', 'one']], [['s3.bucket', 'two']],
    [['trustedProxy.headers', 'X-A'], ['trustedProxy.headers', 'X-B'], ['trustedProxy.useLeftmostIP', '1']], [['trustedProxy.headers', '']], [['rateLimits.enabled', 'true']], [['rateLimits.rules', '[]']], [['rateLimits.rules', '{"label":"/x"}']], [['batch.enabled', 'true'], ['batch.maxRequests', '5'], ['batch.timeout', '0x10']],
    [['@jsonPayload', '{"meta":{"appName":"Payload"}}']], [['meta.appName', 'form'], ['@jsonPayload', '{"meta":{"appName":"payload wins"}}']], [['@jsonPayload', '{"META":{"appName":"exact?"}}']], [['@jsonPayload', '{"logs":{"maxDays":1}}'], ['@jsonPayload', '{"logs":{"minLevel":2}}']], [['@jsonPayload', '{x']], [['@jsonPayload', '{"meta":1}']], [['@jsonPayload', 'null']],
    [['meta.appURL', 'not a url']], [],
  ];
  for (const e of settings) for (const type of ['form', 'url']) { const [s, j] = await send('PATCH', '/api/settings', e, type); console.log(`settings ${type} ${JSON.stringify(e)}: ${s} ${JSON.stringify(pick(j))}`); await su.settings.update({ superuserIPs: [] }); }
  const col = (c) => c && c.name ? { name: c.name, type: c.type, id: /^pbc_\d+$/.test(c.id) ? '<gen>' : c.id, list: c.listRule, view: c.viewRule, create: c.createRule, update: c.updateRule, del: c.deleteRule, fields: c.fields.map((f) => f.name), idx: c.indexes, auth: c.authRule, manage: c.manageRule, mfa: c.mfa, otp: c.otp && [c.otp.enabled, c.otp.duration, c.otp.length], pw: c.passwordAuth, tok: c.authToken, q: c.viewQuery, sys: c.system } : c;
  const cols = [
    [['name', 'f1']], [['name', 'f2'], ['type', 'auth']], [['name', 'f3'], ['type', 'view'], ['viewQuery', 'select id from users']], [['name', 'f4'], ['listRule', '@request.auth.id != ""'], ['fields', '[{"name":"a","type":"text"}]']], [['name', 'f5'], ['id', 'myid'], ['system', 'true']], [['name', 'f6'], ['indexes', 'create index x on f6 (id)']],
    [['@jsonPayload', '{"name":"f7","fields":[{"name":"t","type":"text"}]}']], [['name', 'f8'], ['@jsonPayload', '{"fields":[{"name":"t","type":"text"}],"listRule":null,"viewRule":"id != \\"\\""}']], [['name', 'f9'], ['@jsonPayload', '{"NAME":"x"}']], [['name', 'g1'], ['system', 'x']], [['name', 'g2'], ['type', 'auth'], ['otp.enabled', 'true'], ['otp.length', '7'], ['authToken.duration', '99999'], ['passwordAuth.enabled', 'false'], ['authRule', 'id != ""']], [['type', 'auth']], [], [['name', 'g3'], ['created', '2020-01-01 00:00:00.000Z']], [['name', 'g4'], ['@jsonPayload', '[1]']],
  ];
  for (const e of cols) for (const type of e === cols[1] ? ['form'] : ['form', 'url']) { const e2 = type === 'url' ? e.map(([k, v]) => [k, v.replace(/\b([fg]\d)\b/g, '$1u').replace('myid', 'myidu')]) : e; const [s, j] = await send('POST', '/api/collections', e2, type); console.log(`create ${type} ${JSON.stringify(e2)}: ${s} ${JSON.stringify(col(j))}`); }
  await su.collections.create({ name: 'locked', type: 'base', viewRule: '', fields: [{ name: 't', type: 'text' }] });
  for (const e of [[['name', 'locked2']], [['listRule', 'id = "x"']], [['@jsonPayload', '{"name":"locked3"}']], [['fields', '[]']], []]) { const [s, j] = await send('PATCH', '/api/collections/' + (await su.collections.getFullList()).find((c) => c.name.startsWith('locked')).id, e, 'form'); console.log(`update form ${JSON.stringify(e)}: ${s} ${JSON.stringify(col(j))}`); await su.collections.update((await su.collections.getFullList()).find((c) => c.name.startsWith('locked')).id, { listRule: null, createRule: null, updateRule: null, deleteRule: null }); }
  await su.settings.update({ batch: { enabled: true, maxRequests: 10, timeout: 30 } });
  const item = (n) => ({ method: 'POST', url: '/api/collections/locked3/records', body: { t: n } });
  for (const e of [[['@jsonPayload', JSON.stringify({ requests: [item('a')] })], ['@jsonPayload', JSON.stringify({ requests: [item('b')] })]], [['@jsonPayload', JSON.stringify({ requests: [item('a'), item('c')] })], ['@jsonPayload', '{}']], [['@jsonPayload', '{x'], ['@jsonPayload', JSON.stringify({ requests: [item('d')] })]], [['@jsonPayload', JSON.stringify({ requests: [item('a')] })], ['@jsonPayload', '{"requests":null}']], [['@jsonPayload', JSON.stringify({ requests: [item('a')] })], ['@jsonPayload', '{"requests":[{"method":"POST"}]}']], [['requests', 'x']], [['x', 'y']]]) for (const type of ['form', 'url']) {
    const [s, j] = await send('POST', '/api/batch', e, type); console.log(`batch ${type} ${JSON.stringify(e).slice(0, 200)}: ${s} ${JSON.stringify(Array.isArray(j) ? j.map((x) => [x.status, x.body.t]) : j)}`);
  }
  await logsStored(srv.url, token, { failing: true }); // the forms above changed the log's settings
  const logs = (await su.logs.getList(1, 200, { filter: `data.status >= 400 && data.url !~ '${LOG_MARK}'`, sort: '@rowid' })).items;
  // sorted: PocketBase logs requests that follow each other closely in either order
  for (const l of logs.map((l) => `log ${l.message}: ${l.data.error} | ${JSON.stringify(l.data.details)}`.replaceAll('unable to', 'cannot')).sort()) console.log(l);
} finally { await srv.stop(); }
