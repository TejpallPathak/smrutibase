// Realtime: clients with random subscriptions (topics, filters, expand, fields), as guests and users, while records change
// under random rules. After each change a mark goes to every client; what came until then is compared, in any order.
import { expand, fields, filter } from '../grammar.mjs';
import { makeApp, record, sorted } from '../lib.mjs';


class Client {
  constructor(s) { this.s = s; this.events = []; this.waiting = []; }
  async connect() {
    this.stop = new AbortController();
    const res = await fetch(this.s.url + '/api/realtime', { signal: this.stop.signal }), reader = res.body.getReader(), decoder = new TextDecoder();
    let text = '';
    (async () => { try { for (;;) { const { value, done } = await reader.read(); if (done) break; text += decoder.decode(value, { stream: true }); for (let i; (i = text.indexOf('\n\n')) >= 0; text = text.slice(i + 2)) this.take(text.slice(0, i)); } } catch { /* stopped */ } })();
    this.id = JSON.parse((await this.until((e) => e.name === 'PB_CONNECT')).data).clientId; this.events = [];
  }
  take(block) { const line = (k) => block.split('\n').find((l) => l.startsWith(k + ':'))?.slice(k.length + 1) ?? ''; this.events.push({ name: line('event'), data: line('data') }); for (const w of this.waiting.splice(0)) w(); }
  async until(test) { const end = Date.now() + 30_000; for (;;) { const e = this.events.find(test); if (e) return e; if (Date.now() > end) return { data: '{}', late: true }; await new Promise((r) => { this.waiting.push(r); setTimeout(r, 200); }); } }
}

export async function prepare(p, r) {
  await makeApp(p, r);
  await p.send({ method: 'POST', path: '/api/collections', as: 'su', body: { id: 'fuzzmarks000001', name: 'marks', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'n', type: 'number' }] } });
  p.clients = [];
  for (let i = 0; i < 5; i++) { const c = { pb: new Client(p.pb), sb: new Client(p.sb), as: [undefined, 'ann', 'bob', 'su', 'cat'][i] }; await Promise.all([c.pb.connect(), c.sb.connect()]); p.clients.push(c); await subscribe(p, r, c); }
}
const topic = (p, r) => {
  const name = r.of([6, () => r.pick(['docs/*', 'docs', `docs/${r.pick(p.docs)}`, `docs/${r.pick(p.docs)}`, 'tags/*', `tags/${r.pick(p.tags)}`, 'users/*', `users/${r.pick(p.users).id}`])], [1, () => r.pick(['DOCS/*', 'nope/*', 'custom', 'fuzzdocs0000001/*', 'fuzzdocs0000001', 'docs/nope'])]);
  if (r.chance(0.5)) return name;
  const query = {}; if (r.chance(0.6)) query.filter = filter(r); if (r.chance(0.4)) query.expand = expand(r); if (r.chance(0.3)) query.fields = fields(r); if (r.chance(0.1)) query.x = 1;
  return `${name}?options=${encodeURIComponent(JSON.stringify(r.of([10, { query }], [1, { query, headers: { x_a: 'b' } }], [0.3, 'x'], [0.3, { query: 5 }])))}`;
};
async function subscribe(p, r, c) {
  c.topics = Array.from({ length: 1 + r.int(4) }, () => topic(p, r));
  await p.send({ method: 'POST', path: '/api/realtime', as: c.as, body: (s) => ({ clientId: c[s.kind].id, subscriptions: [...c.topics, 'marks/*'] }) }, { note: `subscribe as ${c.as} to ${JSON.stringify(c.topics)}` });
}
export async function step(p, r, i) {
  if (r.chance(0.15)) return subscribe(p, r, r.pick(p.clients));
  if (r.chance(0.12)) {
    const rule = () => r.of([2, null], [4, ''], [5, () => filter(r)], [2, "own = @request.auth.id"], [1, "@request.context = 'realtime'"], [1, "@request.query.x = 1"], [1, "@request.headers.x_a = 'b'"], [1, '@request.auth.verified = true']);
    p.rules = { listRule: rule(), viewRule: rule() };
    await p.send({ method: 'PATCH', path: `/api/collections/${r.pick(['docs', 'docs', 'tags'])}`, as: 'su', body: p.rules });
    return;
  }
  const id = r.id(), known = r.pick(p.docs);
  const request = r.of([5, { method: 'PATCH', path: `/api/collections/docs/records/${known}`, body: r.chance(0.5) ? record(p, r, 5) : { 'n+': 1 } }], [2, { method: 'POST', path: '/api/collections/docs/records', body: { id, ...record(p, r, 5) } }], [1, { method: 'PATCH', path: `/api/collections/tags/records/${r.pick(p.tags)}`, body: { 'n+': 1 } }],
    [1, { method: 'PATCH', path: `/api/collections/users/records/${r.pick(p.users).id}`, body: { name: r.pick(['x', 'y']) } }], [2, { method: 'POST', path: '/api/batch', body: { requests: [{ method: 'POST', url: '/api/collections/docs/records', body: { id, n: 1 } }, { method: 'PATCH', url: `/api/collections/docs/records/${id}`, body: { n: 2 } }, { method: 'DELETE', url: `/api/collections/docs/records/${r.pick([id, 'nope'])}` }] } }]);
  await p.send({ ...request, as: 'su' }, { check: false });
  if (request.method === 'POST' && request.path.startsWith('/api/coll') && r.chance(0.7)) await p.send({ method: 'DELETE', path: `/api/collections/docs/records/${id}`, as: 'su' }, { check: false });
  const mark = `mark${String(i).padStart(11, '0')}`;
  await p.send({ method: 'POST', path: '/api/collections/marks/records', as: 'su', body: { id: mark } }, { check: false });
  await Promise.all(p.clients.flatMap((c) => [c.pb, c.sb]).map((c) => c.until((e) => e.name === 'marks/*' && e.data.includes(mark))));
  for (const c of p.clients) {
    const got = (k) => { const e = c[k].events; return `200 ${JSON.stringify(e.filter((x) => x.name !== 'marks/*').map((x) => `${x.name} ${p.mask(p[k], sorted(x.data))}`).sort())}`; };
    // PocketBase sends each event on its own, so one may come after the mark
    let [a, b] = [got('pb'), got('sb')];
    for (let wait = 0; a !== b && wait < 600; wait++) { await new Promise((next) => setTimeout(next, 50)); [a, b] = [got('pb'), got('sb')]; }
    p.seen = (p.seen ?? 0) + c.pb.events.length - 1; // without the mark
    c.pb.events = []; c.sb.events = [];
    if (a !== b) p.differs(`events for ${c.as} with ${JSON.stringify(c.topics.map(decodeURIComponent))} under ${JSON.stringify(p.rules)} after ${JSON.stringify(request)}`, a, b, request);
  }
}
export const finish = (p) => { for (const c of p.clients ?? []) { c.pb.stop?.abort(); c.sb.stop?.abort(); } };
