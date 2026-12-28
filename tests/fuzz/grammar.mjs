// Random filters, rules, sorts, expands and field lists for the app of lib.mjs, right and wrong ones. No passwords: their
// hashes are random, so a filter may find another record on each server. No distance from a point to itself: it is 0 or 0.1 mm, by the CPU's rounding.
import { dates, texts } from './lib.mjs';

const quote = (r, s) => { const q = r.pick(["'", '"']); return q + s.replaceAll('\\', '\\\\').replaceAll(q, '\\' + q) + q; };
const own = ['id', 't', 't2', 'ed', 'n', 'i', 'b', 'em', 'u', 'd', 's1', 's2', 'f1', 'f2', 'r1', 'r2', 'own', 'j', 'g', 'self', 'kids'];

export function field(r, { request = false } = {}) {
  return r.of(
    [30, () => r.pick(own)],
    [8, () => r.pick(['r1.name', 'r1.n', 'r1.pub', 'r2.name', 'r2.n', 'r2.id', 'own.name', 'own.id', 'own.verified', 'own.email', 'self.t', 'self.n', 'self.r1.name', 'self.r2.n', 'kids.t', 'kids.n', 'kids.r1.name', 'kids.r2.name', 'kids.s2', 'self.self.t', 'self.j.a'])],
    [6, () => r.pick(['j.a', 'j.a.b', 'j.a.b.0', 'j.0', 'j.0.a', 'j.é', 'j.x y', 'j[0]', 'g.lon', 'g.lat', 'g.x', 'j.a.b.1.c', 'j.length'])],
    [6, () => r.pick(['s2:each', 's2:length', 'r2:length', 'r2:each', 'f2:length', 't:lower', 's1:lower', 't:length', 'kids:length', 'j:length', 'j:each', 'n:lower', 'r1.name:lower', 'r2.name:lower', 's1:each', 'id:isset', 'r2:lower'])],
    [4, () => r.pick(['docs_via_self.t', 'docs_via_self.id', 'docs_via_kids.n', 'docs_via_self.r1.name', 'docs_via_self:length', 'docs_via_self.s2', 'docs_via_nope.t', 'tags_via_x.y', 'r1.docs_via_r1.t', 'r1.docs_via_r2.n', 'own.docs_via_own.t'])],
    [4, () => r.pick(['geoDistance(g.lon, g.lat, 10.4, 45.3)', 'geoDistance(1, 2, 3, 4)', 'geoDistance(g.lon, g.lat)', 'geoDistance(t, n, 1, 1)', "strftime('%Y', d)", "strftime('%s', '2024-01-01', '+1 day')", 'strftime(d)', 'nope(1)'])],
    [request ? 12 : 3, () => r.pick(['@request.auth.id', '@request.auth.name', '@request.auth.email', '@request.auth.verified', '@request.auth.collectionName', '@request.auth.nope', '@request.method', '@request.context', '@request.query.x', '@request.query.x:isset', '@request.headers.x_test', '@request.headers.nope', '@request.body.t', '@request.body.t:isset', '@request.body.n', '@request.body.s2:each', '@request.body.s2:length', '@request.body.r1.name', '@request.body.t:changed', '@request.body.nope', '@request.body.j.a', '@request.body.r2:length', '@request.auth.docs_via_own.t', '@request.data.t'])],
    [4, () => r.pick(['@collection.tags.name', '@collection.tags.n', '@collection.docs.t', '@collection.docs:o.n', '@collection.users.name', '@collection.nope.x', '@collection.tags.id', '@collection.docs:o.r1.name', '@collection.tags:x.name', '@collection._superusers.email'])],
    [2, () => r.pick(['nope', 'hid', 'r1.nope', 't.x', 'n.x', 'collectionId', 'collectionName', 'expand', '@nope', 'tokenKey', 'own.tokenKey', 'rowid', 'T'])],
  );
}

export const literal = (r) => r.of(
  [10, () => quote(r, r.pick(texts))], [8, () => r.pick(['0', '1', '-1', '1.5', '100', '1e3', '-0.25', '007', '1000000000000', '.5', '3', '2'])], [5, () => r.pick(['true', 'false', 'null', 'TRUE', 'Null'])],
  [4, () => quote(r, r.pick([...dates, '2024', '2024-02', '2024-02-29T12:30:45.123Z', '2024-02-29 12:30']))], [3, () => r.pick(['@now', '@todayStart', '@todayEnd', '@monthStart', '@yearEnd', '@hour', '@weekday', '@month', '@year', '@yesterday', '@tomorrow'])],
  [4, () => quote(r, r.pick(['a', 'b', 'c d', 'é', 'fuzztag00000000', 'fuzztag00000003', 'fuzzdoc00000001', 'fuzzuser0000000', '[]', '{}', '""', '%', '_', '%b%', 'a%', '%c', '\\%', '["a","b"]']))],
);

const operators = ['=', '!=', '>', '>=', '<', '<=', '~', '!~', '?=', '?!=', '?>', '?>=', '?<', '?<=', '?~', '?!~'];

export function filter(r, options = {}, depth = 0) {
  const compare = () => {
    const [a, b] = r.of([7, () => [field(r, options), literal(r)]], [1, () => [literal(r), field(r, options)]], [2, () => [field(r, options), field(r, options)]], [0.5, () => [literal(r), literal(r)]]);
    const space = r.pick([' ', ' ', ' ', '', '  ']);
    // a distance has digits that depend on the CPU's rounding, and these times have the milliseconds: no comparison of their text or for equality
    return a + space + r.pick(/geoDistance|@now|@yesterday|@tomorrow/.test(a + b) ? ['>', '<', '?>', '?<'] : operators) + space + b;
  };
  let text = depth > 2 || r.chance(0.45) ? compare() : Array.from({ length: 2 + r.int(2) }, () => (r.chance(0.3) ? `(${filter(r, options, depth + 1)})` : filter(r, options, depth + 2))).join(r.pick([' && ', ' || ', '&&', '||', ' && ']));
  if (depth === 0 && r.chance(0.04)) text += r.pick([' // a comment', '\n// x\n', ' ', ';', ')', ' &&']);
  if (depth === 0 && r.chance(0.08)) { const at = r.int(text.length); text = r.pick([text.slice(0, at) + text.slice(at + 1), text.slice(0, at) + r.pick(['(', ')', "'", '"', '@', '.', ':', '=', '&', '|', '%', '\\', ' ']) + text.slice(at)]); }
  return text;
}

export const sort = (r) => r.of([4, ''], [10, () => Array.from({ length: 1 + r.int(3) }, () => r.pick(['', '-', '+', '-']) + r.of([10, () => r.pick(['id', 't', 'n', 'i', 'b', 'd', 's1', 's2', 'j', 'r1', 'em', 'g.lon', 'self'])], [3, () => r.pick(['r1.name', 'self.n', 'own.name', 'j.a', 'r2.name', 'kids.n', '@rowid', '@random', 't:lower', 's2:length', 'docs_via_self.n'])], [1, () => r.pick(['nope', 'hid', '', ' t', 'T'])])).join(r.pick([',', ', ', ',']))]);
export const expand = (r) => r.of([5, ''], [5, () => Array.from({ length: 1 + r.int(3) }, () => r.pick(['r1', 'r2', 'own', 'self', 'kids', 'self.r1', 'self.r2', 'kids.self.r1', 'self.self.self', 'docs_via_self', 'docs_via_kids', 'docs_via_self.r1', 'r1.docs_via_r1', 'nope', 'r1.nope', 't', 'docs_via_r1', 'r1(name)', ' r1', 'own.docs_via_own', 'self.self.self.self.self.self.self'])).join(',')]);
export const fields = (r) => r.of([6, ''], [4, () => Array.from({ length: 1 + r.int(4) }, () => r.pick(['id', 't', '*', 'n', 'j', 'j.a', 'j.a.b', 'g.lon', 'expand.r1.name', 'expand.*', 'expand.self.expand.r1.id', 's2', 'ed:excerpt(5)', 'ed:excerpt(3,true)', 't:excerpt(2,true)', 'nope', 'items.id', 'collectionName', 't:nope(1)', 'expand', 'j.*', '*,expand.r2.name', 'created', 'n:excerpt(1)', ''])).join(',')]);
