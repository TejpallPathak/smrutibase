// Probe: the rate limits (B10), PocketBase's apis/middlewares_rate_limit.go: the global rule match on every route
// (method and path labels, path prefixes), the collection tags of the record, auth and file routes (users:auth,
// *:create, ...), audiences, the superuser and excludedIPs skips (with a trusted proxy header), the disabled switch, the
// fixed window, the 429 answer and its request log entry, the limiters store (its clean-up cron job appears with the
// first limiter and goes with every settings save), batch items, the OTP attempt limit and the list timing check (both
// use the store even when the rate limits are off), and rule labels following a collection rename.
// Prints one line per case; run it with pb and sb and diff the two outputs.
// Usage: node tests/probe/ratelimit-probe.mjs [pb|sb]
// Expected differences: none.
import { sortEntries } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const ids = new Map();
const mask = (s) => String(s)
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d(\.\d+)?Z/g, '<date>')
  .replace(/127\.0\.0\.1:\d+/g, '127.0.0.1:<port>')
  .replace(/pbc_\d+/g, '<colid>')
  .replaceAll(srv.email, '<superuser>')
  .replace(/(?<![A-Za-z0-9_])[a-z0-9]{15}(?![A-Za-z0-9_])/g, (m) => {
    if (!ids.has(m)) ids.set(m, `<id${ids.size + 1}>`);
    return ids.get(m);
  });
const line = (label, value) => console.log(`${label}: ${mask(typeof value === 'string' ? value : JSON.stringify(value))}`);

async function api(method, path, body, token, headers = {}) {
  const h = { ...headers };
  if (token) h.authorization = token;
  let payload;
  if (body instanceof FormData) payload = body;
  else if (body !== undefined) { h['content-type'] = 'application/json'; payload = JSON.stringify(body); }
  const res = await fetch(srv.url + path, { method, headers: h, body: payload });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
}
// Sends the same request n times and prints the statuses, then the first refused answer.
async function ask(n, method, path, body, token, headers) {
  const statuses = [];
  let refused;
  for (let i = 0; i < n; i++) {
    const r = await api(method, path, typeof body === 'function' ? body(i) : body, token, headers);
    statuses.push(r.status);
    if (r.status === 429 && !refused) refused = r.json;
  }
  return statuses.join(' ') + (refused ? ' ' + JSON.stringify(refused) : '');
}
const seq = async (label, ...request) => line(label, await ask(...request));
// A window is counted in whole clock seconds, so one of a second ends when the clock's second does, however quick the requests
// are: they are sent again, in a window of their own, until all of them fell into one second.
async function inOneSecond(label, ...request) {
  for (let i = 0; ; i++) {
    const second = Math.floor(Date.now() / 1000), answers = await ask(...request);
    if (Math.floor(Date.now() / 1000) === second || i === 30) return line(label, answers);
    await sleep(1100);
  }
}

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const settings = async (patch) => {
    const r = await api('PATCH', '/api/settings', patch, su);
    if (r.status !== 200) line('settings save failed', r);
    return r;
  };
  const rules = (list, extra = {}) => settings({ rateLimits: { enabled: true, excludedIPs: [], rules: list.map((x) => ({ audience: '', duration: 60, ...x })), ...extra } });
  const crons = async (label) => line(label, (await api('GET', '/api/crons', undefined, su)).json.map((j) => `${j.id} ${j.expression}`).filter((x) => x.includes('RateLimit')));
  // Logs are written in batches: polls until `min` entries match (or 12 s pass).
  const logs = async (filter, min) => {
    const t0 = Date.now();
    for (;;) {
      const items = (await api('GET', '/api/logs?perPage=50&sort=created&filter=' + encodeURIComponent(filter), undefined, su)).json.items;
      if (items.length >= min || Date.now() - t0 > 12_000) return items;
      await sleep(200);
    }
  };
  const reqLogs = async (label, filter, min) => line(label, sortEntries((await logs(filter, min)).map((l) => {
    const d = l.data;
    return { level: l.level, message: l.message, method: d.method, url: d.url, status: d.status, auth: d.auth, details: d.details, userIP: d.userIP };
  })));

  // --- setup: collections, a user, a record with a file -------------------------------------------------------------
  const pub = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await api('POST', '/api/collections', { name: 'posts', type: 'base', ...pub, fields: [{ name: 'title', type: 'text' }, { name: 'doc', type: 'file', maxSelect: 1, maxSize: 1000 }] }, su);
  await api('POST', '/api/collections', { name: 'notes', type: 'base', ...pub, fields: [{ name: 'title', type: 'text' }] }, su);
  await api('POST', '/api/collections', { name: 'secrets', type: 'base', listRule: '@request.auth.id != ""', fields: [{ name: 'title', type: 'text' }] }, su);
  await api('POST', '/api/collections/users/records', { email: 'u1@probe.test', password: 'Password-123', passwordConfirm: 'Password-123' }, su);
  const user = (await api('POST', '/api/collections/users/auth-with-password', { identity: 'u1@probe.test', password: 'Password-123' })).json.token;
  const fd = new FormData();
  fd.append('title', 'with file');
  fd.append('doc', new Blob(['hello'], { type: 'text/plain' }), 'hello.txt');
  const post = (await api('POST', '/api/collections/posts/records', fd, su)).json;
  const fileUrl = `/api/files/posts/${post.id}/${post.doc}`;

  // --- 1. defaults, a method and path label, the answer, the store's cron job, the request log ----------------------
  line('default rateLimits', (await api('GET', '/api/settings', undefined, su)).json.rateLimits);
  await crons('crons at start');
  await rules([{ label: 'GET /api/health', maxRequests: 2 }]);
  await crons('crons after enabling (no limiter yet)');
  await seq('GET /api/health x3', 3, 'GET', '/api/health');
  await crons('crons after the first limited request');
  await seq('HEAD /api/health x2 (other method)', 2, 'HEAD', '/api/health');
  await seq('superuser GET /api/health x3', 3, 'GET', '/api/health', undefined, su);
  await seq('user GET /api/health x1', 1, 'GET', '/api/health', undefined, user);
  await reqLogs('request log of the refused requests', 'data.status = 429', 2);

  // --- 2. a settings save throws the limiters away -----------------------------------------------------------------
  await rules([{ label: 'GET /api/health', maxRequests: 2 }]);
  await crons('crons after a settings save');
  await seq('GET /api/health x3 after the save', 3, 'GET', '/api/health');
  await settings({ meta: { appName: 'Probe' } });
  await seq('GET /api/health x1 after an unrelated settings save', 1, 'GET', '/api/health');

  // --- 3. path prefixes and the per-route counters of the record routes ----------------------------------------------
  await rules([{ label: '/api/', maxRequests: 2 }]);
  await seq('prefix /api/: GET /api/health x3', 3, 'GET', '/api/health');
  await seq('prefix /api/: GET /api/settings (same counter)', 1, 'GET', '/api/settings');
  await seq('prefix /api/: list posts x3 (own counter)', 3, 'GET', '/api/collections/posts/records');
  await seq('prefix /api/: list notes x3 (own counter)', 3, 'GET', '/api/collections/notes/records');
  await seq('prefix /api/: view post x3', 3, 'GET', `/api/collections/posts/records/${post.id}`);
  await seq('prefix /api/: list unknown collection x3', 3, 'GET', '/api/collections/nope/records');
  await seq('prefix /api/: auth-methods unknown collection x3', 3, 'GET', '/api/collections/nope/auth-methods');
  await seq('prefix /api/: /foo x2 (no rule)', 2, 'GET', '/foo');
  await seq('prefix /api/: /api (no trailing slash)', 1, 'GET', '/api');
  await rules([{ label: '/api/health/', maxRequests: 1 }]);
  await seq('prefix /api/health/: GET /api/health x2', 2, 'GET', '/api/health');
  await rules([{ label: '/foo', maxRequests: 1 }]);
  await seq('label /foo: GET /foo x2 (public files route)', 2, 'GET', '/foo');
  await seq('label /foo: GET /foo/ x2', 2, 'GET', '/foo/');

  // --- 4. which rule wins --------------------------------------------------------------------------------------------
  await rules([{ label: 'POST /api/collections/', maxRequests: 1 }, { label: '/api/collections/posts/records', maxRequests: 3 }]);
  await seq('method prefix beats a later exact path: create post x2', 2, 'POST', '/api/collections/posts/records', { title: 'a' });
  await seq('exact path: list posts x4', 4, 'GET', '/api/collections/posts/records');
  await rules([{ label: '/api/collections/posts/records', maxRequests: 3 }, { label: 'posts:list', maxRequests: 1 }, { label: '*:list', maxRequests: 2 }]);
  await seq('collection tag first: list posts x2', 2, 'GET', '/api/collections/posts/records');
  await seq('wildcard tag next: list notes x3', 3, 'GET', '/api/collections/notes/records');
  await rules([{ label: '/', maxRequests: 1 }, { label: 'GET /api/health', maxRequests: 3 }]);
  await seq('prefix / against a direct match: GET /api/health x2', 2, 'GET', '/api/health');

  // --- 5. the tags of the record, auth and file routes ---------------------------------------------------------------
  await rules([
    { label: 'posts:create', maxRequests: 1 }, { label: '*:create', maxRequests: 2 }, { label: '*:auth', maxRequests: 1 },
    { label: 'users:listAuthMethods', maxRequests: 1 }, { label: '*:file', maxRequests: 1 }, { label: 'posts:view', maxRequests: 1 },
    { label: '*:update', maxRequests: 1 }, { label: '*:delete', maxRequests: 1 }, { label: '*:authRefresh', maxRequests: 1 },
    { label: '*:requestPasswordReset', maxRequests: 1 }, { label: '*:requestOTP', maxRequests: 1 },
  ]);
  await seq('posts:create: create post x2', 2, 'POST', '/api/collections/posts/records', { title: 'b' });
  await seq('*:create: create note x3', 3, 'POST', '/api/collections/notes/records', { title: 'c' });
  await seq('*:create: create note as user x3 (same counter as guests)', 3, 'POST', '/api/collections/notes/records', { title: 'c' }, user);
  await seq('superuser: create post x2', 2, 'POST', '/api/collections/posts/records', { title: 'd' }, su);
  await seq('*:auth: users auth-with-password x2', 2, 'POST', '/api/collections/users/auth-with-password', { identity: 'u1@probe.test', password: 'wrong' });
  await seq('*:auth: _superusers auth-with-password x2', 2, 'POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: 'wrong' });
  await seq('*:auth: users auth-with-otp x2', 2, 'POST', '/api/collections/users/auth-with-otp', { otpId: 'x', password: 'y' });
  await seq('*:auth: users auth-with-oauth2 x2', 2, 'POST', '/api/collections/users/auth-with-oauth2', { provider: 'x', code: 'y', codeVerifier: 'z', redirectURL: 'http://a' });
  await seq('users:listAuthMethods x2', 2, 'GET', '/api/collections/users/auth-methods');
  await seq('_superusers auth-methods x2 (no rule)', 2, 'GET', '/api/collections/_superusers/auth-methods');
  await seq('*:authRefresh as user x2', 2, 'POST', '/api/collections/users/auth-refresh', undefined, user);
  await seq('*:requestPasswordReset x2', 2, 'POST', '/api/collections/users/request-password-reset', { email: 'nobody@probe.test' });
  await seq('*:requestOTP x2', 2, 'POST', '/api/collections/users/request-otp', { email: 'nobody@probe.test' });
  await seq('*:file x2', 2, 'GET', fileUrl);
  await seq('*:file: missing file x2', 2, 'GET', `/api/files/posts/${post.id}/nope.txt`);
  await seq('*:file: unknown collection x2', 2, 'GET', `/api/files/nope/${post.id}/nope.txt`);
  await seq('posts:view x2', 2, 'GET', `/api/collections/posts/records/${post.id}`);
  await seq('*:update x2', 2, 'PATCH', `/api/collections/posts/records/${post.id}`, { title: 'e' });
  await seq('*:delete x2 (missing record)', 2, 'DELETE', '/api/collections/notes/records/nope');
  await seq('*:delete on a view-less unknown collection x2', 2, 'DELETE', '/api/collections/nope/records/nope');

  // --- 6. audiences --------------------------------------------------------------------------------------------------
  await rules([{ label: 'posts:list', audience: '@guest', maxRequests: 1 }, { label: 'posts:list', audience: '@auth', maxRequests: 2 }]);
  await seq('@guest rule: guest list posts x2', 2, 'GET', '/api/collections/posts/records');
  await seq('@auth rule: user list posts x3', 3, 'GET', '/api/collections/posts/records', undefined, user);
  await rules([{ label: '/api/health', audience: '@auth', maxRequests: 1 }]);
  await seq('only an @auth rule: guest GET /api/health x3', 3, 'GET', '/api/health');
  await seq('only an @auth rule: user GET /api/health x2', 2, 'GET', '/api/health', undefined, user);
  await seq('only an @auth rule: bad token GET /api/health x2', 2, 'GET', '/api/health', undefined, 'nope');
  await rules([{ label: '/api/health', audience: '@guest', maxRequests: 1 }]);
  await seq('only a @guest rule: user GET /api/health x2', 2, 'GET', '/api/health', undefined, user);
  await seq('only a @guest rule: guest GET /api/health x2', 2, 'GET', '/api/health');

  // --- 7. excluded IPs, the trusted proxy header, one counter per client IP ------------------------------------------
  await rules([{ label: '/api/health', maxRequests: 1 }], { excludedIPs: ['127.0.0.1'] });
  await seq('excluded 127.0.0.1: GET /api/health x3', 3, 'GET', '/api/health');
  await rules([{ label: '/api/health', maxRequests: 1 }], { excludedIPs: ['127.0.0.0/8'] });
  await seq('excluded 127.0.0.0/8: GET /api/health x3', 3, 'GET', '/api/health');
  await settings({ trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: false } });
  await rules([{ label: '/api/health', maxRequests: 1 }], { excludedIPs: ['10.0.0.0/8', '2001:db8::/32', '192.168.1.1'] });
  await seq('proxy 10.1.2.3 (excluded subnet) x2', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '10.1.2.3' });
  await seq('proxy 192.168.1.1 (excluded address) x2', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '192.168.1.1' });
  await seq('proxy 2001:db8::5 (excluded subnet) x2', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '2001:db8::5' });
  await seq('proxy 11.0.0.1 x2', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '11.0.0.1' });
  await seq('proxy 11.0.0.2 x2 (own counter)', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '11.0.0.2' });
  await seq('proxy 2001:db9::1 x2', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '2001:db9::1' });
  await seq('proxy 2001:DB9:0::1 x1 (same address, other spelling)', 1, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': '2001:DB9:0::1' });
  await seq('proxy not an IP x2', 2, 'GET', '/api/health', undefined, undefined, { 'X-Real-IP': 'nope' });
  await seq('no proxy header x2 (127.0.0.1)', 2, 'GET', '/api/health');
  await reqLogs('request log of the proxied refusals', 'data.status = 429 && data.userIP != "127.0.0.1"', 4);
  await settings({ trustedProxy: { headers: [], useLeftmostIP: false } });

  // --- 8. off, and the fixed window ----------------------------------------------------------------------------------
  await settings({ rateLimits: { enabled: false, rules: [{ label: '/api/health', audience: '', duration: 60, maxRequests: 1 }] } });
  await seq('disabled: GET /api/health x3', 3, 'GET', '/api/health');
  await crons('crons while disabled');
  await rules([{ label: '/api/health', maxRequests: 1, duration: 1 }]);
  await inOneSecond('window 1 s: GET /api/health x2', 2, 'GET', '/api/health');
  await sleep(1100);
  await inOneSecond('window 1 s: after 1.1 s x2', 2, 'GET', '/api/health');

  // --- 9. batch items ------------------------------------------------------------------------------------------------
  await settings({ batch: { enabled: true, maxRequests: 50, timeout: 30, maxBodySize: 0 } });
  await rules([{ label: '*:create', maxRequests: 1 }, { label: '/api/batch', maxRequests: 5 }]);
  const item = { method: 'POST', url: '/api/collections/notes/records', body: { title: 'batch' } };
  const b1 = await api('POST', '/api/batch', { requests: [item, item] });
  line('batch with two creates', `${b1.status} ${JSON.stringify(b1.json)}`);
  const b2 = await api('POST', '/api/batch', { requests: [item] });
  line('batch with one create after it', `${b2.status} ${JSON.stringify(b2.json)}`);
  await seq('create note after the batches x2', 2, 'POST', '/api/collections/notes/records', { title: 'f' });
  await rules([{ label: '/api/collections/notes/records', maxRequests: 1 }]);
  const b3 = await api('POST', '/api/batch', { requests: [item, item] });
  line('batch: path rule on its items', `${b3.status} ${JSON.stringify(b3.json)}`);
  await settings({ batch: { enabled: false } });

  // --- 10. the OTP attempt limit and the list timing check use the store when the rate limits are off ---------------
  await settings({ rateLimits: { enabled: false, rules: [] } });
  await crons('crons after turning them off');
  await api('PATCH', '/api/collections/users', { otp: { enabled: true } }, su);
  const users = (await api('GET', '/api/collections/users', undefined, su)).json;
  const uid = (await api('GET', '/api/collections/users/records?filter=' + encodeURIComponent('email="u1@probe.test"'), undefined, su)).json.items[0].id;
  const otp = (await api('POST', '/api/collections/_otps/records', { collectionRef: users.id, recordRef: uid, password: '123456' }, su)).json;
  await seq('auth-with-otp wrong password x1', 1, 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '000000' });
  await crons('crons after an OTP attempt (limits off)');
  await seq('auth-with-otp wrong password x6', 6, 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '000000' });
  await seq('auth-with-otp right password (still limited)', 1, 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });
  await settings({ meta: { appName: 'Probe 2' } });
  await seq('auth-with-otp right password after a settings save', 1, 'POST', '/api/collections/users/auth-with-otp', { otpId: otp.id, password: '123456' });
  await settings({ logs: { minLevel: -4 } });
  await crons('crons after the logs save');
  await seq('superuser filtered list of secrets x4', 4, 'GET', '/api/collections/secrets/records?filter=' + encodeURIComponent('title="x"'), undefined, su);
  await crons('crons after superuser searches');
  await seq('guest unfiltered list of secrets x4', 4, 'GET', '/api/collections/secrets/records');
  await crons('crons after unfiltered searches');
  await seq('guest list of posts (empty rule) with a filter x4', 4, 'GET', '/api/collections/posts/records?filter=' + encodeURIComponent('title="none"'));
  await crons('crons after searches on a public collection');
  await seq('guest filtered list of secrets x5', 5, 'GET', '/api/collections/secrets/records?filter=' + encodeURIComponent('title="x"'));
  await crons('crons after failed searches');
  line('throttle debug logs', sortEntries((await logs('message ~ "throttle"', 2)).map((l) => ({ level: l.level, message: l.message, data: l.data }))));
  await settings({ logs: { minLevel: 0 } });

  // --- 11. a collection rename moves its rule labels -----------------------------------------------------------------
  await rules([{ label: 'notes:create', maxRequests: 1 }, { label: 'notes:list', audience: '@guest', maxRequests: 1 }, { label: 'notesx:list', maxRequests: 1 }]);
  await seq('notes:create x2 before the rename', 2, 'POST', '/api/collections/notes/records', { title: 'g' });
  await api('PATCH', '/api/collections/notes', { name: 'memos' }, su);
  line('rules after renaming notes to memos', (await api('GET', '/api/settings', undefined, su)).json.rateLimits.rules.map((r) => r.label + r.audience));
  await crons('crons after the rename (a settings save)');
  await seq('memos:create x2 after the rename', 2, 'POST', '/api/collections/memos/records', { title: 'h' });
} finally {
  await srv.stop();
}
