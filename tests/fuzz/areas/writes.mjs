// Creating, changing and deleting records with values of every kind, modifiers and files, as JSON and as both kinds of forms.
import { dates, jsons, makeApp, sorted, texts } from '../lib.mjs';

export async function prepare(p, r) { await makeApp(p, r); p.live = [...p.docs]; }

const odd = [null, true, false, 0, 1, -1, 1.5, 1e21, '', ' ', 'a', '5', '-7', '1e3', 'true', [], ['a'], ['a', 'a', 'b'], ['x'], {}, { a: 1 }, [null], [1, 2], 'null', '[]', '["a","b"]', '{"a":1}', 'é', '2024-02-29', 1700000000, 'a,b', [[]]];
function value(r, p, f) {
  if (r.chance(0.25)) return r.pick(odd);
  const file = () => new File([r.pick(['hello', '', 'x'.repeat(6000), '\x89PNG\r\n\x1a\n'])], r.pick(['a.txt', 'ü ß.TXT', 'no-ending', '.hidden', 'x.png', 'a b (1).tar.gz', 'very-' + 'long'.repeat(40) + '.txt']), { type: r.pick(['', 'text/plain', 'image/png']) });
  return ({
    text: () => r.pick(texts), editor: () => r.pick(['', '<p>x</p>', '<script>1</script>']), number: () => r.pick([0, 1, -1, 1.5, 1e12, '3', '1.50', -100, 1001, 0.1 + 0.2]), bool: () => r.chance(0.5),
    email: () => r.pick(['', 'a@example.test', 'A@EXAMPLE.TEST', 'no', 'a@b', '"a b"@example.test', 'ü@example.test']), url: () => r.pick(['', 'https://example.test', 'http://x', 'x', 'ftp://a.b/c', 'https://ü.test/ä?b=1#c', '//a.b', 'https://example.test:99999']), date: () => r.pick([...dates, '2024-02-30', 'x', '2024-01-01T10:00:00+02:00', 1700000000]),
    select: () => r.of([3, () => r.pick(['a', 'b', 'c d', 'é', 'x', ''])], [3, () => r.some(['a', 'b', 'c d', 'é', 'x'], 5)]), relation: () => r.of([3, () => r.pick([...p.tags.slice(0, 3), p.docs[0], p.docs[3], p.users[0].id, 'missing00000000', ''])], [3, () => r.some([...p.tags, p.docs[1], p.docs[2], 'missing00000000'], 7)]),
    json: () => r.pick(jsons), geoPoint: () => r.pick([{ lon: 1, lat: 2 }, { lon: 181, lat: 0 }, { lon: 0, lat: -91 }, {}, { lon: '5', lat: '6' }, '{"lon":1,"lat":2}', { lat: 1 }, [1, 2]]), password: () => r.pick(['', 'abc', 'long-enough', 'x'.repeat(80)]), autodate: () => r.pick([...dates]), file: () => r.of([4, file], [2, () => [file(), file()]], [1, ''], [1, () => 'nope.txt']),
  })[f.type]();
}

export async function step(p, r, i) {
  const names = p.collections.docs.fields, body = {};
  const create = r.chance(0.5), id = create ? undefined : r.pick(p.live);
  for (const f of r.some(names, r.pick([1, 2, 4, 8]))) {
    const key = r.of([8, f.name], [1, `${f.name}+`], [1, `${f.name}-`], [0.6, `+${f.name}`], [0.2, `${f.name}:x`], [0.2, f.name.toUpperCase()]);
    body[key] = value(r, p, f);
  }
  if (create && r.chance(0.85)) body.id = r.pick([r.id(), r.id(), r.id(), r.id(), 'short', 'UPPER0000000000', p.docs[0], '', null, 5, 'with space 1234', '../../../../etc1']);
  if (!create && r.chance(0.05)) body.id = r.pick([r.id(), id]);
  if (r.chance(0.05)) body[r.pick(['nope', 'collectionId', 'collectionName', 'expand', '@x', '', 'tokenKey'])] = r.pick(odd);
  const hasFile = Object.values(body).some((v) => [v].flat().some((x) => x instanceof File));
  const type = hasFile ? 'form' : r.pick(['json', 'json', 'json', 'form', 'url']);
  let request = { method: create ? 'POST' : 'PATCH', path: `/api/collections/docs/records${create ? '' : '/' + id}${r.chance(0.15) ? '?expand=r1,r2,own' : ''}`, as: r.pick(['su', 'su', 'su', 'ann', undefined]) };
  const flat = Object.entries(body).flatMap(([k, v]) => (v instanceof File ? [[k, v]] : Array.isArray(v) && r.chance(0.8) ? v.map((x) => [k, x]) : [[k, v]])).map(([k, v]) => [k, v instanceof File ? v : typeof v === 'string' ? v : JSON.stringify(v)]);
  if (type === 'json') request.body = body;
  else if (type === 'url') request = { ...request, raw: true, body: new URLSearchParams(flat).toString(), headers: { 'content-type': 'application/x-www-form-urlencoded' } };
  else { const form = new FormData(); for (const [k, v] of flat) form.append(k, v); if (r.chance(0.1)) form.append('@jsonPayload', JSON.stringify({ t: 'from json', n: 5 })); request.body = form; }
  const x = await p.send(request);
  const made = create ? [x.pb, x.sb].map((a) => { try { return JSON.parse(a.text).id; } catch { return undefined; } }) : [id, id];
  // what is stored, as a superuser sees it; a record that differs goes, so that it doesn't show again
  if (x.pb.status < 300 && x.sb.status < 300 && made[0]) {
    const same = made[0] === made[1];
    const stored = await p.send({ path: (s) => `/api/collections/docs/records/${s.kind === 'pb' ? made[0] : made[1]}`, as: 'su' }, { note: `stored after ${request.method} ${type} ${JSON.stringify(flat.map(([k, v]) => [k, v instanceof File ? `<file ${v.name}>` : v]))}` });
    if (!stored.same || !x.same || r.chance(create ? 0.4 : 0.05) || !same) { await p.send({ method: 'DELETE', path: (s) => `/api/collections/docs/records/${s.kind === 'pb' ? made[0] : made[1]}`, as: 'su' }); p.live = p.live.filter((l) => l !== made[0]); if (p.live.length < 5) p.live.push(p.docs[0]); } else if (create) { p.live.push(made[0]); p.fixed.add(made[0]); }
  } else if (!create && x.pb.status !== x.sb.status) { await p.send({ method: 'DELETE', path: `/api/collections/docs/records/${id}`, as: 'su' }, { check: false }); p.live = p.live.filter((l) => l !== id); if (p.live.length < 5) p.live.push(...p.docs.slice(0, 3)); } else if (x.pb.status !== x.sb.status && made[0] !== made[1]) for (const s of [p.pb, p.sb]) { const own = s.kind === 'pb' ? made[0] : made[1]; if (own && create) await p.ask(s, { method: 'DELETE', path: `/api/collections/docs/records/${own}`, as: 'su' }); }
}
