// Probe: which relations ?expand= fills when a path fails (unknown field, a collection only superusers may view, a
// path that is normalized away, a hidden relation field or back-relation, which only superusers may expand since
// PocketBase 0.43.1), and the warnings PocketBase logs for a failed expand and for the deprecated "collection(field)"
// format. Prints one line per case; run it with pb and sb and diff the outputs.
// Usage: node tests/probe/expand-probe.mjs [pb|sb]
// Expected differences: none known. The paths that fail in one request are logged in Go's map order, which is random,
// so the probe sorts the lines of each logged error.
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);

const line = (label, value) => console.log(`${label}: ${typeof value === 'string' ? value : JSON.stringify(value)}`);

const api = async (method, path, body, token) => {
  const h = {};
  if (token) h.authorization = token;
  if (body !== undefined) h['content-type'] = 'application/json';
  const res = await fetch(srv.url + path, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
};

// The expand tree of a record, as names only: { b: [name, tree] } or arrays of them; "-" when the record has no
// "expand" key at all (PocketBase adds an empty one only to records an expand path reached).
const tree = (rec) => {
  if (!rec || !('expand' in rec)) return '-';
  const out = {};
  for (const k of Object.keys(rec.expand).sort()) {
    const v = rec.expand[k];
    out[k] = Array.isArray(v) ? v.map((x) => [x.name, tree(x)]) : [v.name, tree(v)];
  }
  return out;
};

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const mkCol = async (body) => {
    const r = await api('POST', '/api/collections', body, su);
    if (r.status !== 200) throw new Error(`collection ${body.name}: ${r.status} ${JSON.stringify(r.json)}`);
    return r.json;
  };
  const c = await mkCol({ name: 'ex_c', type: 'base', listRule: null, viewRule: null, fields: [{ name: 'name', type: 'text' }] });
  const d = await mkCol({ name: 'ex_d', type: 'base', listRule: '', viewRule: 'name = "visible"', fields: [{ name: 'name', type: 'text' }] });
  const b = await mkCol({
    name: 'ex_b', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'name', type: 'text' }, { name: 'c', type: 'relation', collectionId: c.id, maxSelect: 1 }],
  });
  await mkCol({
    name: 'ex_a', type: 'base', listRule: '', viewRule: '',
    fields: [
      { name: 'name', type: 'text' },
      { name: 'b', type: 'relation', collectionId: b.id, maxSelect: 1 },
      { name: 'bs', type: 'relation', collectionId: b.id, maxSelect: 5 },
      { name: 'd', type: 'relation', collectionId: d.id, maxSelect: 1 },
    ],
  });
  const rec = async (col, body) => (await api('POST', `/api/collections/${col}/records`, body, su)).json.id;
  const c1 = await rec('ex_c', { name: 'c1' });
  const dh = await rec('ex_d', { name: 'hidden' });
  const b1 = await rec('ex_b', { name: 'b1', c: c1 });
  const b2 = await rec('ex_b', { name: 'b2' });
  await rec('ex_a', { name: 'a1', b: b1, bs: [b1, b2], d: dh });

  const cases = [
    'b', 'b.nope', 'b,b.nope', 'b.c', 'b.c,b', 'bs.c,b', 'b.c,bs', 'b.', '.b', ' b ', 'b..c', 'b.nope,b.c', 'b.c.nope',
    'nope', 'nope,b', 'd', 'd.nope', 'ex_b_via_c', 'nope_via_b', 'ex_a_via_b', 'b.ex_a_via_b', 'b.ex_a_via_b.bs',
    'b.ex_a_via_b.b.ex_a_via_b.b.ex_a_via_b.b', 'b.c,b.ex_a_via_b', 'bs.c,bs.ex_a_via_bs', 'b.ex_a_via_b,b.c',
    'bs.ex_a_via_b.bs', 'b(x)', 'ex_a(x', 'b.ex_a(b)', 'b.ex_a(b).bs', 'b.ex_a(nope)',
  ];
  for (const who of ['guest', 'superuser']) {
    for (const ex of cases) {
      const r = await api('GET', `/api/collections/ex_a/records?expand=${encodeURIComponent(ex)}`, undefined, who === 'superuser' ? su : undefined);
      line(`${who} list expand=${JSON.stringify(ex)}`, r.status === 200 ? tree(r.json.items[0]) : `${r.status} ${JSON.stringify(r.json)}`);
    }
  }
  // Hidden relations: ex_h.hb and ex_h.hbs are hidden relations to ex_b, ex_hback.h a hidden relation to ex_h.
  const h = await mkCol({
    name: 'ex_h', type: 'base', listRule: '', viewRule: '',
    fields: [
      { name: 'name', type: 'text' },
      { name: 'hb', type: 'relation', collectionId: b.id, maxSelect: 1, hidden: true },
      { name: 'hbs', type: 'relation', collectionId: b.id, maxSelect: 5, hidden: true },
      { name: 'vb', type: 'relation', collectionId: b.id, maxSelect: 1 },
    ],
  });
  await mkCol({
    name: 'ex_hback', type: 'base', listRule: '', viewRule: '',
    fields: [{ name: 'name', type: 'text' }, { name: 'h', type: 'relation', collectionId: h.id, maxSelect: 1, hidden: true }],
  });
  const h1 = await rec('ex_h', { name: 'h1', hb: b1, hbs: [b1, b2], vb: b1 });
  await rec('ex_hback', { name: 'hb1', h: h1 });
  const hidden = [
    ['ex_h', 'hb'], ['ex_h', 'hb.c'], ['ex_h', 'hbs'], ['ex_h', 'vb'], ['ex_h', 'hb,vb'], ['ex_h', 'vb.ex_h_via_hb'],
    ['ex_h', 'ex_hback_via_h'], ['ex_h', 'ex_hback(h)'], ['ex_h', 'ex_hback_via_h,vb.c'], ['ex_h', 'nope_via_h'],
    ['ex_b', 'ex_h_via_hb'], ['ex_b', 'ex_h_via_hbs'], ['ex_b', 'ex_h_via_vb'], ['ex_b', 'ex_h_via_vb.hb'],
    ['ex_a', 'b.ex_h_via_hb'], ['ex_a', 'b.ex_h_via_vb.ex_hback_via_h'],
  ];
  for (const who of ['guest', 'superuser']) {
    for (const [col, ex] of hidden) {
      const r = await api('GET', `/api/collections/${col}/records?sort=name&expand=${encodeURIComponent(ex)}`, undefined, who === 'superuser' ? su : undefined);
      line(`${who} ${col} list expand=${JSON.stringify(ex)}`, r.status === 200 ? r.json.items.map((x) => [x.name, tree(x)]) : `${r.status} ${JSON.stringify(r.json)}`);
    }
  }
  const hv = await api('GET', `/api/collections/ex_h/records/${h1}?expand=hb,vb`);
  line('guest view h1 expand="hb,vb"', `${hv.status} ${JSON.stringify(tree(hv.json))}`);

  const one = await api('GET', `/api/collections/ex_b/records/${b1}?expand=c,ex_a_via_b.nope`);
  line('guest view b1 expand="c,ex_a_via_b.nope"', `${one.status} ${JSON.stringify(tree(one.json))}`);

  // A repeated query key: PocketBase reads the first value of expand and of fields.
  const rep = await api('GET', '/api/collections/ex_a/records?expand=b&expand=bs&fields=name,expand&fields=id', undefined, su);
  line('repeated expand and fields keys', `${rep.status} ${JSON.stringify(Object.keys(rep.json.items[0]).sort())} ${JSON.stringify(tree(rep.json.items[0]))}`);
  const rep2 = await api('GET', '/api/collections/ex_b/records?page=1&page=2&perPage=1&perPage=2&sort=name&sort=-name&filter=' +
    encodeURIComponent('name != "x"') + '&filter=' + encodeURIComponent('name = "b2"') + '&skipTotal=0&skipTotal=1');
  line('repeated page, perPage, sort, filter and skipTotal keys', `${rep2.status} ${JSON.stringify({ ...rep2.json, items: rep2.json.items?.map((x) => x.name) })}`);

  // The auth answer expands the signed-in record with that record as the request's auth.
  await mkCol({
    name: 'ex_users', type: 'auth', fields: [{ name: 'ref', type: 'relation', collectionId: b.id, maxSelect: 1 },
      { name: 'href', type: 'relation', collectionId: b.id, maxSelect: 1, hidden: true }],
  });
  await rec('ex_users', { email: 'u1@example.test', password: 'pass123456', passwordConfirm: 'pass123456', ref: b1, href: b1 });
  for (const ex of ['ref', 'ref.c', 'nope,ref.nope', 'ref.c,ref', 'href', 'href,ref']) {
    const r = await api('POST', `/api/collections/ex_users/auth-with-password?expand=${encodeURIComponent(ex)}`, { identity: 'u1@example.test', password: 'pass123456' });
    line(`auth answer expand=${JSON.stringify(ex)}`, `${r.status} ${JSON.stringify(tree(r.json.record))}`);
  }

  // A realtime event: the subscription's own expand, for a guest and a superuser.
  const events = [];
  const connect = async (token) => {
    const ac = new AbortController();
    const res = await fetch(srv.url + '/api/realtime', { signal: ac.signal });
    const reader = res.body.getReader();
    let text = '';
    const read = async () => {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) return;
        text += new TextDecoder().decode(value);
        let i;
        while ((i = text.indexOf('\n\n')) >= 0) {
          const chunk = text.slice(0, i);
          text = text.slice(i + 2);
          const ev = /event:(.*)/.exec(chunk)?.[1];
          const data = /data:(.*)/.exec(chunk)?.[1];
          if (ev && data) events.push({ ev, data: JSON.parse(data), token: !!token });
        }
      }
    };
    read().catch(() => {});
    while (!events.some((x) => x.ev === 'PB_CONNECT' && x.token === !!token)) await new Promise((r) => setTimeout(r, 20));
    const id = events.find((x) => x.ev === 'PB_CONNECT' && x.token === !!token).data.clientId;
    const h = { 'content-type': 'application/json' };
    if (token) h.authorization = token;
    const subs = ['ex_a/*?options=' + encodeURIComponent(JSON.stringify({ query: { expand: 'b.c,bs,nope' } })),
      'ex_h/*?options=' + encodeURIComponent(JSON.stringify({ query: { expand: 'hb,vb,ex_hback_via_h' } }))];
    await fetch(srv.url + '/api/realtime', { method: 'POST', headers: h, body: JSON.stringify({ clientId: id, subscriptions: subs }) });
    return ac;
  };
  const conns = [await connect(), await connect(su)];
  const a1 = (await api('GET', '/api/collections/ex_a/records', undefined, su)).json.items[0].id;
  await api('PATCH', `/api/collections/ex_a/records/${a1}`, { name: 'a1 updated' }, su);
  await api('PATCH', `/api/collections/ex_h/records/${h1}`, { name: 'h1 updated' }, su);
  const rtEvents = () => events.filter((x) => x.ev.startsWith('ex_a') || x.ev.startsWith('ex_h'));
  for (let i = 0; i < 100 && rtEvents().length < 4; i++) await new Promise((r) => setTimeout(r, 20));
  for (const x of rtEvents().sort((p, q) => p.ev.localeCompare(q.ev) || Number(p.token) - Number(q.token)))
    line(`realtime ${x.token ? 'superuser' : 'guest'} ${x.ev.startsWith('ex_a') ? 'expand="b.c,bs,nope"' : 'expand="hb,vb,ex_hback_via_h"'}`, tree(x.data.record));
  for (const ac of conns) ac.abort();

  // ---- paths that meet in the same records, up to four relations deep
  const deep = {}, deepRel = (name, to, maxSelect = 1) => ({ name, type: 'relation', collectionId: deep[to].id, maxSelect });
  for (const [name, fields] of [['leafs', () => []], ['mids', () => [deepRel('x', 'leafs'), deepRel('y', 'leafs'), deepRel('many', 'leafs', 5)]], ['tops', () => [deepRel('m', 'mids'), deepRel('ms', 'mids', 5)]], ['roots', () => [deepRel('top', 'tops'), deepRel('tops', 'tops', 5)]]])
    deep[name] = await mkCol({ name, type: 'base', listRule: '', viewRule: '', fields: [{ name: 'name', type: 'text' }, ...fields()] });
  const id = (n) => n.padEnd(15, '0'), put = (c2, name, data = {}) => api('POST', `/api/collections/${c2}/records`, { id: id(name), name, ...data }, su);
  for (const n of ['leaf1', 'leaf2', 'leaf3']) await put('leafs', n);
  for (const n of ['mid1', 'mid2']) await put('mids', n, { x: id('leaf1'), y: id('leaf2'), many: [id('leaf3'), id('leaf1')] });
  for (const n of ['top1', 'top2']) await put('tops', n, { m: id('mid1'), ms: [id('mid2'), id('mid1')] });
  await put('roots', 'root1', { top: id('top1'), tops: [id('top2'), id('top1')] });
  for (const [from, name, paths] of [['roots', 'root1', ['top.m.x,top.m.y', 'top.m.x,top.m.many', 'top.ms.x,top.ms.y', 'tops.m.x,tops.m.y', 'tops.ms.x,tops.ms.many,tops.m.y', 'top.m,top.m.x,top.m.y', 'top.m.x,top.m', 'top.m.x,top.ms.y,top.m.y,tops.m.many', 'top.m.x,top.m.nope.x']], ['leafs', 'leaf1', ['mids_via_x.y,mids_via_x.many', 'mids_via_x.tops_via_m.ms,mids_via_x.tops_via_m.m.y', 'mids_via_x.tops_via_m.ms.x,mids_via_x.tops_via_m.ms.y']]])
    for (const path of paths) line(`${from} ${path}`, tree((await api('GET', `/api/collections/${from}/records/${id(name)}?expand=${encodeURIComponent(path)}`)).json));

  await logsStored(srv.url, su);
  const logs = await api('GET', '/api/logs?perPage=200&sort=created&filter=' + encodeURIComponent('level != 0'), undefined, su);
  line('warning logs', logs.json.items.length);
  // Go joins the failed paths of one request in map order (random), so the lines of one error are sorted here.
  const prefix = 'failed to expand records: ';
  const sorted = (e) => (typeof e === 'string' && e.startsWith(prefix) ? prefix + e.slice(prefix.length).split('\n').sort().join('\n') : e);
  for (const l of logs.json.items) line(`log level ${l.level}`, `${l.message} | ${JSON.stringify({ ...l.data, error: sorted(l.data.error) })}`);
} finally {
  await srv.stop();
}
