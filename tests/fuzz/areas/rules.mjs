// Random API rules, then the requests of guests and users under them; every tenth step new rules.
import { makeApp, texts } from '../lib.mjs';
import { filter } from '../grammar.mjs';

export async function prepare(p, r) { await makeApp(p, r); }
export async function step(p, r, i) {
  if (i % 6 === 0) {
    const rule = () => r.of([1, null], [1.5, ''], [10, () => filter(r, { request: true })]);
    const rules = Object.fromEntries(['listRule', 'viewRule', 'createRule', 'updateRule', 'deleteRule'].map((k) => [k, rule()]));
    const x = await p.send({ method: 'PATCH', path: '/api/collections/docs', as: 'su', body: rules });
    p.rules = x.pb.status < 300 && x.sb.status < 300 ? rules : p.rules;
    if (!x.same) await p.send({ method: 'PATCH', path: '/api/collections/docs', as: 'su', body: { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' } }, { check: false });
  }
  const as = r.pick(['ann', 'bob', 'cat', undefined, 'su']), headers = r.chance(0.3) ? { 'x-test': 'abc' } : {}, q = r.pick(['', '?x=1', '?x=abc&x=2', '?expand=r1,self,own']);
  const body = { t: r.pick(texts), n: r.pick([0, 1, 5]), s2: r.some(['a', 'b'], 2), ...(r.chance(0.5) && { r1: r.pick(p.tags) }), ...(r.chance(0.5) && { r2: r.some(p.tags, 3) }), ...(r.chance(0.5) && { own: r.pick(p.users).id }), ...(r.chance(0.3) && { j: { a: 1 } }) };
  const show = (x) => `${x} | rules ${JSON.stringify(p.rules)}`;
  const kind = r.pick(['list', 'list', 'view', 'create', 'update', 'delete']);
  const id = r.pick(p.docs), base = '/api/collections/docs/records';
  const request = { list: { path: `${base}${q}` }, view: { path: `${base}/${id}${q}` }, create: { method: 'POST', path: base + q, body: { ...body, id: r.id() } }, update: { method: 'PATCH', path: `${base}/${id}${q}`, body }, delete: { method: 'DELETE', path: `${base}/${r.pick(p.docs.slice(20))}${q}` } }[kind];
  await p.send({ ...request, as, headers }, { note: show(`${kind} ${request.path} as ${as} ${JSON.stringify(request.body ?? '')}`) });
}
