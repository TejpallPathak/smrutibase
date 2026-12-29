// The core of the random tests (tests/fuzz/fuzz.mjs): numbers from a seed, an app that is the same on both servers, requests
// sent to both, and the list of what differs. Everything follows from the seed, so a difference can be had again.
import { createHash } from 'node:crypto';
import { startServer } from '../lib/servers.mjs';

/** A generator of random choices from a seed (mulberry32). */
export function random(seed) {
  let a = createHash('sha256').update(String(seed)).digest().readUInt32LE(0);
  const next = () => { a = (a + 0x6d2b79f5) | 0; let t = Math.imul(a ^ (a >>> 15), 1 | a); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32; };
  const r = {
    next, int: (n) => Math.floor(next() * n), chance: (p) => next() < p, pick: (list) => list[Math.floor(next() * list.length)],
    some: (list, most) => { const n = r.int(Math.min(most, list.length) + 1), l = [...list], out = []; for (let i = 0; i < n; i++) out.push(l.splice(r.int(l.length), 1)[0]); return out; },
    // a weighted choice: [weight, value or function]
    of: (...pairs) => { let x = next() * pairs.reduce((s, [w]) => s + w, 0); for (const [w, v] of pairs) if ((x -= w) < 0) return typeof v === 'function' ? v() : v; return undefined; },
    id: () => Array.from({ length: 15 }, () => 'abcdefghijklmnopqrstuvwxyz0123456789'[r.int(36)]).join(''),
  };
  return r;
}

const json = { 'content-type': 'application/json' };

/** Both servers with the same app; `send` asks both the same and notes a difference. */
export class Pair {
  constructor(area, seed) { this.area = area; this.seed = seed; this.count = 0; this.found = new Map(); this.known = []; }

  static async start(area, seed, options = {}) {
    const p = new Pair(area, seed);
    const started = await Promise.allSettled(['pb', 'sb'].map(async (kind) => {
      const s = await startServer(kind, typeof options === 'function' ? options(kind) : options);
      s.tokens = {};
      return s;
    }));
    const failed = started.find((x) => x.reason);
    if (failed) { await Promise.all(started.map((x) => x.value?.stop())); throw failed.reason; }
    [p.pb, p.sb] = started.map((x) => x.value);
    await p.signIn('su', '_superusers', p.pb.email, null);
    // the superuser has the same id on both: a filter may compare it
    await p.send({ method: 'POST', path: '/api/sql', as: 'su', body: { query: "UPDATE _superusers SET id = 'fuzzsuperuser00'; DELETE FROM _authOrigins" } }, { check: false });
    await p.signIn('su', '_superusers', p.pb.email, null);
    return p;
  }

  async stop() { await Promise.all([this.pb.stop(), this.sb.stop()]); }

  async signIn(name, collection, identity, password) {
    for (const s of [this.pb, this.sb]) {
      const res = await fetch(`${s.url}/api/collections/${collection}/auth-with-password`, { method: 'POST', headers: json, body: JSON.stringify({ identity, password: password ?? s.password }) });
      const data = await res.json();
      if (!data.token) throw new Error(`${s.kind}: ${name} can't sign in: ${JSON.stringify(data)}`);
      s.tokens[name] = data.token;
    }
  }

  /** What differs by nature between two servers: made-up ids (numbered in the order they come in this text), tokens, times of now. */
  mask(s, text) {
    const ids = new Map();
    return text.replaceAll(s.url, '<url>').replaceAll(encodeURIComponent(s.url), '<url>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>')
      .replace(/\b(20\d\d-\d\d-\d\d)([ T])\d\d:\d\d:\d\d\.\d{3}Z/g, (m, day) => (Math.abs(Date.now() - Date.parse(m.replace(' ', 'T'))) < 600_000 ? '<now>' : m))
      .replace(/\b(pbc_\d+|(?:text|number|bool|email|url|editor|date|select|file|relation|json|geoPoint|password|autodate)\d{5,})\b/g, '$1')
      .replace(/\b([a-z0-9_]{1,120})_[a-z0-9]{10}(?=\.[\w.]{1,30}(?:["\\]|$)|["\\])/gm, (name, base) => (/^(validation|idx)/.test(name) ? name : `${base.replace(/^(\d+x\d+[tbf]?_)?[a-z0-9]{10,13}$/, '$1<random>')}_<random>`)).replace(/boundary=\w{60}/, 'boundary=<random>') // a stored file's name
      .replace(/"(state|codeVerifier|codeChallenge)":"[^"]*"/g, '"$1":"<random>"').replace(/(state|code_challenge)=[\w-]+/g, '$1=<random>')
      .replace(/(Raw error:\\njson: )(?:cannot|unable to) unmarshal.*?(?="\}\})/g, '$1#') // the first wrong member of a map, in Go's random order
      .replace(/(missing or unknown field type in )(\{.*?\})(?=\.?")/g, (m, a, b) => a + [...b].sort().join('')) // in Go's random order
      .replace(/_clone_\w{4}\b/g, '_clone_<id>').replace(/(idx_(?:tokenKey|email)_)\w{10}/g, '$1<random>').replace(/\$2a\$10\$[\w./]{53}/g, '<bcrypt>').replace(/ex\.: (\\+)"[^"\\]*\1"/g, 'ex.: <random>').replace(/[A-Z]:(?:\\\\|\\)(?:[^\\"\s]+(?:\\\\|\\))*[ps]b-test-\w+/g, '<data>')
      .replace(/(?<![\w-])a?[a-z0-9]{15}(?![\w-])/g, (id) => { // (a view of the tests puts an "a" before it)
        if (this.fixed?.has(id)) return id; if (!ids.has(id)) ids.set(id, `<id ${ids.size + 1}>`); return ids.get(id); });
  }

  async ask(s, { method = 'GET', path, body, headers = {}, as, raw, timeout = 120_000 }) {
    const token = as && s.tokens[as];
    const own = (v) => (typeof v === 'function' ? v(s) : v);
    try {
      const res = await fetch(s.url + own(path), {
        method, redirect: 'manual', signal: AbortSignal.timeout(timeout),
        headers: { ...(body !== undefined && raw === undefined && !(body instanceof FormData) && json), ...(token && { authorization: token }), ...own(headers) },
        body: body === undefined ? undefined : body instanceof FormData || raw !== undefined ? body : JSON.stringify(own(body)),
      });
      const buffer = Buffer.from(await res.arrayBuffer());
      return { status: res.status, headers: res.headers, buffer, text: buffer.toString('utf8') };
    } catch (e) { return { status: 0, headers: new Headers(), buffer: Buffer.alloc(0), text: `no answer: ${e.cause?.code ?? e.name}` }; }
  }

  /** Sends one request to both servers; the answers, and whether they are the same. */
  async send(request, { check = true, shownHeaders = [], normal = (t) => t, note = '', group } = {}) {
    this.count++;
    const [pb, sb] = await Promise.all([this.ask(this.pb, request), this.ask(this.sb, request)]);
    // (sorted first where that is asked for: the mask numbers ids in the order they come)
    const view = (s, r) => `${r.status} ${shownHeaders.map((h) => `${h}=${this.mask(s, r.headers.get(h) ?? 'null')} `).join('')}${normal(this.mask(s, normal === sorted ? sorted(r.text) : r.text)).replace(/unable to (unmarshal|marshal)/g, 'cannot $1')}`;
    const [a, b] = [view(this.pb, pb), view(this.sb, sb)];
    if (check && a !== b) this.differs(note || describe(request), a, b, request, group?.(a, b));
    return { pb, sb, same: a === b, a, b };
  }

  differs(what, a, b, request, group) {
    // where the two part, so that one mistake is one entry however often it shows
    const parts = group ?? jsonParts(a, b);
    let i = 0; while (i < a.length && a[i] === b[i]) i++;
    const shape = (t) => t.slice(Math.max(0, i - 18), i + 40).replace(/\d+/g, '#').replace(/"[^"]{12,}"/g, '"…"');
    const key = parts ?? `${a.slice(0, 3)}/${b.slice(0, 3)} ${shape(a)} | ${shape(b)}`;
    const seen = this.found.get(key);
    if (seen) seen.times++;
    else this.found.set(key, { what, a, b, at: i, times: 1, request, key: parts, step: this.step });
  }

  report(most = 40) {
    const list = [...this.found.values()]; // in the order they came: the first one may be the cause of those after it
    console.log(`\n### ${this.area}, seed ${this.seed}: ${this.count} requests${this.seen === undefined ? '' : `, ${this.seen} events`}, ${list.length} kinds of differences`);
    for (const d of list.slice(0, most)) {
      const cut = (t) => (d.at > 160 ? `${t.slice(0, 4)}…` : '') + t.slice(d.at > 160 ? d.at - 110 : 0, d.at + 210).replace(/\n/g, '\\n');
      console.log(`\n(step ${d.step}, ${d.times}x) ${d.key ? `[${d.key}] ` : ''}${process.argv.includes('--full') ? d.what : d.what.slice(0, 600)}\n   P ${cut(d.a)}\n   S ${cut(d.b)}`);
    }
    return list.length;
  }
}

/** Which members of two JSON answers differ, without list positions: "200/200 items.d, items.ed". */
function jsonParts(a, b) {
  try {
    const [x, y] = [a, b].map((t) => JSON.parse(t.slice(t.indexOf('{')))), out = new Set();
    const walk = (u, v, path) => {
      if (JSON.stringify(u) === JSON.stringify(v)) return;
      if (u && v && typeof u === 'object' && typeof v === 'object' && Array.isArray(u) === Array.isArray(v) && (!Array.isArray(u) || u.length === v.length)) { for (const k of new Set([...Object.keys(u), ...Object.keys(v)])) walk(u[k], v[k], Array.isArray(u) ? path : path ? `${path}.${k}` : k); if (!out.size) out.add(`${path} (order)`); } else out.add(path + (typeof u === 'string' && typeof v === 'string' && /message|code/.test(path) ? `: ${u.slice(0, 50)} | ${v.slice(0, 50)}`.replace(/\d+/g, '#') : u === undefined ? ' (only ours)' : v === undefined ? ' (missing)' : ''));
    };
    walk(x, y, '');
    return `${a.slice(0, 3)}/${b.slice(0, 3)} ${[...out].slice(0, 5).join(', ')}`;
  } catch { return undefined; }
}

/** JSON with its keys sorted: PocketBase writes what ?fields= picks in Go's random map order. */
export const sorted = (text) => { try { const walk = (v) => (Array.isArray(v) ? v.map(walk) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, walk(v[k])])) : v); return JSON.stringify(walk(JSON.parse(text))); } catch { return text; } };

/** An answer's rows in one order, without row numbers: SQL that names no order may take them from another index, and ids that
 *  each server made itself sort differently. */
export const unordered = (text) => { try { const v = JSON.parse(text.replace(/<id \d+>/g, '<id>')), k = v.rows ? 'rows' : 'items'; for (const x of v.items ?? []) delete x.rr; v[k] = v[k].map((x) => JSON.stringify(x)).sort(); return JSON.stringify(v); } catch { return text; } };

export const describe = (r) => {
  const path = typeof r.path === 'function' ? String(r.path) : (() => { try { return decodeURIComponent(r.path); } catch { return r.path; } })();
  const body = r.body instanceof FormData ? 'form ' + JSON.stringify([...r.body].map(([k, v]) => [k, typeof v === 'string' ? v : `<file ${v.name} ${v.size}>`])) : r.body === undefined ? '' : typeof r.body === 'string' ? r.body : Buffer.isBuffer(r.body) ? r.body.toString('latin1') : JSON.stringify(r.body);
  return `${r.method ?? 'GET'} ${path} ${r.as ? `as ${r.as}` : ''} ${body ?? ''}`.trim();
};

/** An app with every kind of field, relations both ways, users and 40 records, made with the ids given here. */
export async function makeApp(p, r) {
  const f = (name, type, more = {}) => ({ id: `f_${name}`, name, type, ...more });
  const col = (id, name, fields, more = {}) => ({ id, name, type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '', fields, ...more });
  const must = async (request) => { const x = await p.send({ as: 'su', ...request }); if (x.pb.status >= 300) throw new Error(`${describe(request)}: ${x.pb.text}`); return x; };
  p.collections = {
    tags: col('fuzztags0000001', 'tags', [f('name', 'text', { presentable: true }), f('n', 'number'), f('pub', 'bool')]),
    docs: col('fuzzdocs0000001', 'docs', [
      f('t', 'text'), f('t2', 'text', { max: 20, min: 0, pattern: '^[a-z ]*$' }), f('ed', 'editor'), f('n', 'number'), f('i', 'number', { onlyInt: true, min: -100, max: 1000 }), f('b', 'bool'), f('em', 'email'), f('u', 'url'), f('d', 'date'),
      f('s1', 'select', { values: ['a', 'b', 'c d', 'é'], maxSelect: 1 }), f('s2', 'select', { values: ['a', 'b', 'c d', 'é'], maxSelect: 3 }), f('f1', 'file', { maxSelect: 1, maxSize: 5000, mimeTypes: ['text/plain', 'image/png'] }), f('f2', 'file', { maxSelect: 3 }),
      f('r1', 'relation', { collectionId: 'fuzztags0000001', maxSelect: 1 }), f('r2', 'relation', { collectionId: 'fuzztags0000001', maxSelect: 5 }), f('own', 'relation', { collectionId: '_pb_users_auth_', maxSelect: 1 }), f('j', 'json', { maxSize: 2000 }), f('g', 'geoPoint'), f('hid', 'text', { hidden: true }), f('pw', 'password', { min: 5 }),
      f('created', 'autodate', { onCreate: true }), f('updated', 'autodate', { onCreate: true, onUpdate: true }),
    ]),
  };
  for (const c of Object.values(p.collections)) await must({ method: 'POST', path: '/api/collections', body: c });
  const docs = p.collections.docs;
  docs.fields.push(f('self', 'relation', { collectionId: docs.id, maxSelect: 1 }), f('kids', 'relation', { collectionId: docs.id, maxSelect: 9 }));
  await must({ method: 'PATCH', path: '/api/collections/docs', body: { fields: docs.fields } });
  await must({ method: 'PATCH', path: '/api/collections/users', body: { listRule: '', viewRule: '', createRule: '', updateRule: 'id = @request.auth.id', manageRule: null } });
  // the token keys are the same on both servers too: a filter or a rule may compare them
  p.users = ['ann', 'bob', 'cat'].map((name, i) => ({ tokenKey: `${name}-key-`.repeat(6), id: `fuzzuser000000${i}`, name, email: `${name}@example.test`, password: `pass-${name}-123`, verified: i < 2, emailVisibility: i === 0 }));
  for (const u of p.users) await must({ method: 'POST', path: '/api/collections/users/records', body: { ...u, passwordConfirm: u.password } });
  p.tags = Array.from({ length: 8 }, (_, i) => `fuzztag${String(i).padStart(8, '0')}`);
  p.docs = Array.from({ length: 40 }, (_, i) => `fuzzdoc${String(i).padStart(8, '0')}`);
  p.fixed = new Set([...p.tags, ...p.docs, ...p.users.map((u) => u.id), ...Object.values(p.collections).map((c) => c.id), '_pb_users_auth_', 'fuzzsuperuser00']);
  for (const [i, id] of p.tags.entries()) await must({ method: 'POST', path: '/api/collections/tags/records', body: { id, name: ['red', 'Red', 'grün', 'blue 😀', '', 'a%b_c', "o'x\"y", 'null'][i], n: [0, 1, -1, 2.5, 1e9, 0, 7, 3][i], pub: i % 2 === 0 } });
  for (const [i, id] of p.docs.entries()) await must({ method: 'POST', path: '/api/collections/docs/records', body: { id, ...record(p, r, i) } });
  for (const u of p.users) await p.signIn(u.name, 'users', u.email, u.password);
}

const texts = ['', 'abc', 'ABC', 'abc def', ' x ', 'ünï', '😀 smile', "it's", 'say "hi"', 'a%b', 'a_b', '100', '1.5', 'true', 'null', '2024-02-29', '<b>x</b>', 'back\\slash', 'line\nbreak', 'ß', 'İ'];
export const jsons = [null, 5, -1.5, 0, '', 'text', true, false, [], {}, [1, 2, 3], ['a', 'b'], { a: 1 }, { a: { b: [1, { c: 'x' }] } }, [{ a: 1 }, { a: 2 }], '5', 'null', { 'é': 1, 'x y': 2 }, 1e21, [[1], [2]], [null]];
const dates = ['', '2024-02-29 12:30:45.123Z', '2023-12-31 23:59:59.999Z', '2024-01-01 00:00:00.000Z', '1969-07-20 20:17:40.000Z', '2030-06-15 08:00:00.000Z'];

/** The values of one record of docs. */
export const record = (p, r, i) => ({
  t: r.pick(texts), t2: r.pick(['', 'abc', 'some words']), ed: r.pick(['', '<p>Hi <b>you</b></p>', '<p>é &amp; ü</p>']), n: r.pick([0, 1, -1, 1.5, 100, 1e12, -0.25, 3]), i: r.pick([0, 1, -100, 7, 1000]), b: r.chance(0.5), em: r.pick(['', 'a@example.test', 'B@example.test']), u: r.pick(['', 'https://example.test/x?a=1']), d: r.pick(dates),
  s1: r.pick(['', 'a', 'b', 'c d', 'é']), s2: r.some(['a', 'b', 'c d', 'é'], 3), r1: r.chance(0.7) ? r.pick(p.tags) : '', r2: r.some(p.tags, 5), own: r.chance(0.6) ? r.pick(p.users).id : '', j: r.pick(jsons), g: { lon: r.pick([0, 10.5, -170, 180]), lat: r.pick([0, 45.25, -90]) }, hid: r.pick(['', 'secret']), pw: 'pass-12345',
  self: i > 0 && r.chance(0.5) ? p.docs[r.int(i)] : '', kids: i > 3 ? r.some(p.docs.slice(0, i), 3) : [],
});
export { texts, dates };
