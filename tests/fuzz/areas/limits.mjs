// Rate limits: random rules for paths, methods, collections and kinds of visitors, then requests from a few client addresses
// (through a proxy's header) until they are refused, also inside batches and with one-time codes. The windows are an hour
// long, so nothing depends on how fast a server answers.
import { makeApp, sorted } from '../lib.mjs';

export async function prepare(p, r) { await makeApp(p, r); await rules(p, r); }
const labels = ['/api/', '/api', '/', '/api/collections/', '/api/collections/docs/records', '/api/collections/docs/records/', 'GET /api/collections/docs/records', 'POST /api/collections/docs/records', 'get /api/health', 'GET /api/health', '/api/health', 'GET /api/', 'POST /api/', '/api/batch', 'POST /api/batch', '*:list', '*:view', '*:create', '*:update', '*:delete', '*:auth', '*:authWithPassword', '*:listAuthMethods', '*:requestOTP', '*:file', '*:nope', 'docs:list', 'docs:view', 'docs:create', 'docs:update', 'DOCS:list', 'tags:list', 'tags:update', 'users:auth', 'users:authWithPassword', 'users:requestOTP', 'users:authWithOTP', 'users:create', 'fuzzdocs0000001:list', '/api/collections/{collection}/records', '/api/collections/users/auth-with-password', 'HEAD /api/health', '/API/health'];
const ips = ['10.0.0.1', '10.0.0.2', '10.0.1.7', '2001:db8::1', '2001:db8::2', '2001:db8:0:1::9'];
async function rules(p, r) {
  const list = new Map(); // a label may come once for each audience
  for (let i = 1 + r.int(5); i > 0; i--) { const x = { label: r.pick(labels), audience: r.pick(['', '', '', '@guest', '@auth']), duration: 3600, maxRequests: 1 + r.int(6) }; list.set(x.label + x.audience, x); }
  p.limits = { enabled: true, rules: [...list.values()], excludedIPs: r.chance(0.25) ? r.some(['10.0.0.1', '10.0.0.0/24', '2001:db8::/64', '10.0.1.7/32'], 2) : [] };
  const x = await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: { trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: false }, batch: { enabled: true, maxRequests: 20, timeout: 30 }, rateLimits: p.limits } }, { note: `rules ${JSON.stringify(p.limits)}` });
  if (x.pb.status !== 200) await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: { trustedProxy: { headers: ['X-Real-IP'] }, batch: { enabled: true, maxRequests: 20, timeout: 30 }, rateLimits: { ...p.limits, rules: [{ label: '/api/', duration: 3600, maxRequests: 5 }] } } });
}
export async function step(p, r) {
  if (r.chance(0.06)) return rules(p, r);
  const id = r.id(), tag = r.pick(p.tags), docs = '/api/collections/docs/records', item = () => r.pick([{ method: 'POST', url: docs, body: { id: r.id(), t: 'x' } }, { method: 'PATCH', url: `/api/collections/tags/records/${r.pick(p.tags)}`, body: { 'n+': 1 } }, { method: 'DELETE', url: `${docs}/nope` }, { method: 'PUT', url: docs, body: { id: r.pick(p.docs), t: 'put' } }]);
  const [method, path, body] = r.of([4, ['GET', `${docs}?perPage=1&fields=id`]], [2, ['GET', `${docs}/${r.pick(p.docs)}?fields=id`]], [2, ['GET', '/api/collections/tags/records?perPage=1&fields=id']], [2, ['POST', docs, { id, t: 'x' }]], [2, ['PATCH', `/api/collections/tags/records/${tag}`, { 'n+': 1 }]], [1, ['DELETE', `${docs}/nope`]], [2, ['GET', '/api/health']], [1, ['HEAD', '/api/health']], [2, ['POST', '/api/collections/users/auth-with-password', { identity: 'ann@example.test', password: r.pick(['pass-ann-123', 'wrong']) }]],
    [1, ['GET', '/api/collections/users/auth-methods?fields=password.enabled']], [1, ['POST', '/api/collections/users/auth-with-otp', { otpId: 'nope00000000000', password: '12345678' }]], [2, ['POST', '/api/batch', { requests: Array.from({ length: 1 + r.int(5) }, item) }]], [0.7, ['GET', '/nope']], [0.7, ['GET', '/api/nope']], [0.7, ['GET', `/api/collections/${r.pick(['DOCS', 'fuzzdocs0000001', 'nope'])}/records?perPage=1&fields=id`]], [0.5, ['GET', `/api/files/docs/${p.docs[0]}/nope.txt`]], [0.5, ['POST', '/api/collections/users/auth-refresh?fields=record.id', {}]]);
  const ip = r.chance(0.92) ? r.pick(ips) : r.pick(['', 'x', '10.0.0.1, 10.0.0.2', '10.0.0.01']), as = r.pick([undefined, undefined, 'ann', 'ann', 'bob', 'su']);
  await p.send({ method, path, body, as, headers: ip ? { 'x-real-ip': ip } : {} }, { note: `${method} ${path} ${JSON.stringify(body)?.slice(0, 200) ?? ''} from ${ip} as ${as} with ${JSON.stringify(p.limits)}`, normal: sorted });
}
