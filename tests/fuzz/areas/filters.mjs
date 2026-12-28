// Lists, views and their query: filter, sort, expand, fields and pages, as superuser, user and guest.
import { makeApp, sorted } from '../lib.mjs';
import { expand, fields, filter, sort } from '../grammar.mjs';

export async function prepare(p, r) { await makeApp(p, r); }
export async function step(p, r) {
  const q = new URLSearchParams();
  const add = (k, v) => { if (v !== '') q.append(k, v); };
  if (r.chance(0.9)) add('filter', filter(r));
  add('sort', sort(r)); add('expand', expand(r)); add('fields', fields(r));
  add('page', r.of([8, ''], [1, () => r.pick(['1', '2', '3'])], [p.quiet ? 0 : 0.4, () => r.pick(['0', '-1', 'x', '1.5', '999'])])); add('perPage', r.of([6, ''], [3, () => r.pick(['1', '3', '7', '100'])], [p.quiet ? 0 : 0.4, () => r.pick(['0', '-1', 'x', '5000'])]));
  if (r.chance(0.2)) add('skipTotal', r.pick(p.quiet ? ['1', 'true', '0', 'false'] : ['1', 'true', '0', 'false', 'x', 't']));
  if (r.chance(0.2)) add('x', r.pick(['1', 'abc']));
  const random = /@random|@rowid|pw/.test(q.get('sort') ?? '');
  const one = r.chance(0.12);
  if (one) { q.delete('sort'); q.delete('filter'); }
  await p.send({ path: `/api/collections/docs/records${one ? '/' + r.pick([...p.docs.slice(0, 5), 'nope', p.tags[0]]) : ''}?${q}`, as: r.pick(['su', 'su', 'ann', 'cat', undefined]), headers: r.chance(0.2) ? { 'x-test': 'abc' } : {} }, { check: !random, normal: q.get('fields') ? sorted : undefined });
}
