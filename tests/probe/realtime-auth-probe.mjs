// Probe: the realtime client's auth state and IP between subscription requests (PocketBase's realtimeSetSubscriptions
// and the hooks that unset a client's auth). Prints one line per case; run it with pb and sb and diff the outputs.
// Usage: node tests/probe/realtime-auth-probe.mjs [pb|sb]
// Expected differences: none known.
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const conns = [];

const line = (label, value) => console.log(`${label}: ${typeof value === 'string' ? value : JSON.stringify(value)}`);

const api = async (method, path, body, token, headers = {}) => {
  const h = { ...headers };
  if (token) h.authorization = token;
  if (body !== undefined) h['content-type'] = 'application/json';
  const res = await fetch(srv.url + path, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
};

// Opens GET /api/realtime and reads the PB_CONNECT message; returns the client id.
const connect = async (headers = {}) => {
  const ac = new AbortController();
  const res = await fetch(srv.url + '/api/realtime', { headers, signal: ac.signal });
  const reader = res.body.getReader();
  conns.push(ac);
  let text = '';
  while (!text.includes('\n\n')) {
    const { value, done } = await reader.read();
    if (done) break;
    text += new TextDecoder().decode(value);
  }
  const data = /data:(.*)/.exec(text)?.[1];
  return JSON.parse(data).clientId;
};

const subscribe = async (label, clientId, token, headers = {}) => {
  const r = await api('POST', '/api/realtime', { clientId, subscriptions: ['users/*'] }, token, headers);
  line(label, `${r.status} ${JSON.stringify(r.json)}`);
};

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const mk = async (email) => {
    await api('POST', '/api/collections/users/records', { email, password: 'pass123456', passwordConfirm: 'pass123456' }, su);
    const r = await api('POST', '/api/collections/users/auth-with-password', { identity: email, password: 'pass123456' });
    return { id: r.json.record.id, token: r.json.token };
  };
  const u1 = await mk('u1@example.test');
  const u2 = await mk('u2@example.test');

  let id = await connect();
  await subscribe('guest, then guest', id);
  await subscribe('guest, then guest again', id);
  await subscribe('guest, then u1', id, u1.token);
  await subscribe('u1 (after the guest), then u2', id, u2.token);
  await subscribe('u1 (after the guest), then guest', id);
  await subscribe('u1 (after the guest), then u1', id, u1.token);

  id = await connect();
  await subscribe('u1 first', id, u1.token);
  await subscribe('u1 first, then guest', id);
  await subscribe('u1 first, then superuser', id, su);

  await subscribe('unknown client', 'nope', u1.token);

  // the users collection changes: its clients lose their auth state
  id = await connect();
  await subscribe('u1 before the collection update', id, u1.token);
  await api('PATCH', '/api/collections/users', { listRule: 'id != ""' }, su);
  await subscribe('u2 after the users collection update', id, u2.token);

  // a new auth token secret for the users collection: its clients lose their auth state
  await subscribe('u1 before the token secret changes', id, u1.token);
  const secret = await api('PATCH', '/api/collections/users', { authToken: { secret: 'x'.repeat(40) } }, su);
  line('new users token secret', secret.status);
  await subscribe('u1 (old token) after the token secret changed', id, u1.token);
  const relogin = async (email) => (await api('POST', '/api/collections/users/auth-with-password', { identity: email, password: 'pass123456' })).json.token;
  u1.token = await relogin('u1@example.test');
  u2.token = await relogin('u2@example.test');
  await subscribe('u2 (new token) after the token secret changed', id, u2.token);

  // another collection changes: nothing happens
  const other = await connect();
  await subscribe('u1 before another collection changes', other, u1.token);
  await api('POST', '/api/collections', { name: 'probe_notes', type: 'base', fields: [{ name: 'title', type: 'text' }] }, su);
  await api('PATCH', '/api/collections/probe_notes', { listRule: '' }, su);
  await api('DELETE', '/api/collections/probe_notes', undefined, su);
  await subscribe('u2 after another collection changed', other, u2.token);

  // an auth collection is deleted: its clients lose their auth state
  await api('POST', '/api/collections', { name: 'probe_members', type: 'auth', fields: [] }, su);
  await api('POST', '/api/collections/probe_members/records', { email: 'm@example.test', password: 'pass123456', passwordConfirm: 'pass123456' }, su);
  const m = (await api('POST', '/api/collections/probe_members/auth-with-password', { identity: 'm@example.test', password: 'pass123456' })).json.token;
  id = await connect();
  await subscribe('member before its collection is deleted', id, m);
  await api('DELETE', '/api/collections/probe_members', undefined, su);
  await subscribe('u1 after the member collection was deleted', id, u1.token);

  // the client's IP, behind a trusted proxy header
  const proxy = await api('PATCH', '/api/settings', { trustedProxy: { headers: ['X-Real-IP'] } }, su);
  line('trusted proxy', `${proxy.status} ${JSON.stringify(proxy.json?.trustedProxy)}`);
  id = await connect();
  await subscribe('connected directly, subscribing via 203.0.113.9', id, undefined, { 'x-real-ip': '203.0.113.9' });
  await subscribe('connected directly, subscribing directly', id);
  await subscribe('connected directly, subscribing via 127.0.0.1', id, undefined, { 'x-real-ip': '127.0.0.1' });
  id = await connect({ 'x-real-ip': '203.0.113.9' });
  await subscribe('connected via 203.0.113.9, subscribing directly', id);
  await subscribe('connected via 203.0.113.9, subscribing via 203.0.113.9', id, undefined, { 'x-real-ip': '203.0.113.9' });
  await subscribe('connected via 203.0.113.9, subscribing via 198.51.100.7', id, undefined, { 'x-real-ip': '198.51.100.7' });

  // the request log's details for the refused cases (the log is written in batches)
  await logsStored(srv.url, su);
  const logs = await api('GET', '/api/logs?perPage=100&sort=-created,-id&filter=' + encodeURIComponent("data.url = '/api/realtime' && data.method = 'POST' && data.status >= 400"), undefined, su);
  // requests of the same moment are logged in any order
  const refused = (logs.json?.items ?? []).map((item) => `${item.data.status} ${item.message} ${JSON.stringify(item.data.error ?? '')} ${JSON.stringify(item.data.details ?? '')}`);
  for (const entry of refused.sort()) line('log', entry);
  const ips = await api('GET', '/api/logs?perPage=6&sort=-created,-id&filter=' + encodeURIComponent("data.url = '/api/realtime' && data.method = 'POST'"), undefined, su);
  // (sorted: entries written in the same millisecond come back in either order)
  line('log ips', (ips.json?.items ?? []).map((item) => `${item.data.status} ${item.data.userIP}`).sort().join(', '));
} finally {
  for (const ac of conns) ac.abort();
  await srv.stop();
}
