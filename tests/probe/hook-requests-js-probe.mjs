// What a hook sees of a request, and what it can answer (TASKS B80): the query as it was sent (letter case, a semicolon, a
// broken escape), bodies bound into lists, values, settings and collections, routes whose pattern has an escape, answers
// without a body (204, 304), headers with a line break, letters that aren't ASCII or a bad name, HEAD with gzip, and
// redirects. The requests are sent byte for byte, because fetch would tidy them. One line per case; the same on both.
// Usage: node tests/probe/hook-requests-js-probe.mjs [pb|sb]
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { connect } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', dir = mkdtempSync(join(tmpdir(), `hook-requests-${kind}-`));
mkdirSync(join(dir, 'site')); writeFileSync(join(dir, 'site', 'index.html'), 'home');
writeFileSync(join(dir, 'main.pb.js'), String.raw`
const show = (v) => { try { return JSON.stringify(v, (k, x) => (x && typeof x === "object" && !Array.isArray(x) ? Object.fromEntries(Object.keys(x).sort().map((n) => [n, x[n]])) : x)) } catch (err) { return "no JSON: " + err } }
routerAdd("GET", "/query", (e) => {
  const show = (v) => JSON.stringify(Object.fromEntries(Object.keys(v).sort().map((n) => [n, v[n]]))), u = e.request.url
  return e.string(200, [show(e.requestInfo().query), u.rawQuery, u.query().get("a"), String(u)].join(" | "))
})
for (const path of ["/a%20b/{x}", "/case/{Name}", "/tree/", "/end/{$}", "/x/fixed", "/x/{any}"]) routerAdd("GET", path, (e) => e.string(200, e.request.pattern + " | " + ["x", "Name", "any"].map((n) => e.request.pathValue(n)).join(",")))
routerAdd("POST", "/run", (e) => {
  const code = e.request.url.query().get("code")
  try { return new Function("e", code)(e) } catch (err) { return e.string(200, "throws " + String(err)) }
})
routerAdd("GET", "/run", (e) => new Function("e", e.request.url.query().get("code"))(e))
routerAdd("GET", "/static/{path...}", $apis.static(__hooks + "/site", false))
routerAdd("GET", "/zip", (e) => e.string(200, "0123456789".repeat(300)), $apis.gzip())
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });

/** Sends the request as it stands and gives the status, the headers that a hook can set, and the body. */
const send = (method, target, { headers = [], body } = {}) => new Promise((resolve) => {
  const c = connect(srv.port, '127.0.0.1'), got = []; let timer;
  const done = () => {
    clearTimeout(timer); c.destroy(); const text = Buffer.concat(got).toString('latin1'), at = text.indexOf('\r\n\r\n');
    if (at < 0) return resolve(text ? `cut off: ${text.slice(0, 80)}` : 'no answer');
    const [first, ...head] = text.slice(0, at).split('\r\n'); let rest = text.slice(at + 4);
    if (head.some((h) => /^transfer-encoding: *chunked/i.test(h))) { let out = ''; for (;;) { const m = /^([0-9a-f]+)\r\n/i.exec(rest); const n = m ? parseInt(m[1], 16) : 0; if (!n) break; out += rest.slice(m[0].length, m[0].length + n); rest = rest.slice(m[0].length + n + 2); } rest = out; }
    const zipped = head.some((h) => /^content-encoding: *gzip/i.test(h));
    const shown = head.map((h) => h.replace(/^[^:]+/, (n) => n.toLowerCase())).filter((h) => /^(content-type|content-encoding|location|vary|x-b:|x-c:|set-cookie|content-length|x y)/.test(h) && !(zipped && /^content-length/.test(h))).sort();
    resolve(`${first.split(' ')[1]} ${shown.join(' | ')} ${zipped && rest ? '<gzip>' : JSON.stringify(Buffer.from(rest, 'latin1').toString('utf8'))}`.replace(/\0/g, '<nul>'));
  };
  timer = setTimeout(done, 5000); c.on('data', (d) => got.push(d)); c.on('end', done); c.on('error', done);
  const data = Buffer.from(body ?? '');
  c.write(Buffer.concat([Buffer.from([`${method} ${target} HTTP/1.1`, 'Host: example.test', 'Connection: close', ...headers, ...(body === undefined ? [] : [`Content-Length: ${data.length}`]), '', ''].join('\r\n')), data]));
});
// Go says "cannot" or "unable to", chosen once for each process, so such an answer's length says nothing either
const mask = (t) => (/(cannot|unable to) (un)?marshal/.test(t) ? t.replace(/content-length: \d+/, 'content-length: <n>') : t).replace(/unable to (unmarshal|marshal)/g, 'cannot $1');
const say = async (what, answer) => console.log(mask(`${what} -> ${await answer}`).slice(0, 900));
const run = (code, more) => say(code + (more?.body === undefined ? '' : ` with ${more.headers[0].slice(14)} ${more.body}`), send(more?.method ?? 'POST', `/run?code=${encodeURIComponent(code)}`, more));
try {
  console.log('=== the query as it was sent');
  for (const q of ['?a=1&A=2&a=3', '?a=1;b=2&c=3', '?a=%zz&b=%20', '?a=%C3%A9&%C3%A9=1', '?=x&&a', '?a==b', '?a=b+c%2Bd', '?', '?a[]=1&a[]=2', '?a=%00', '?filter=x;y']) await say(q, send('GET', `/query${q}`));
  console.log('=== patterns and paths');
  for (const p of ['/a%20b/1', '/a%20b/c%20d', '/a+b/1', '/case/X', '/CASE/x', '/tree/', '/tree', '/tree?', '/tree?a=1', '/tree/deep/er', '/end/', '/end/x', '/x/fixed', '/x/%66ixed', '/x/a%2Fb', '/x//fixed', '/x/./fixed?a=%zz', '/static/', '/static/index.html', '/static/index.html?']) await say(p, send('GET', p));
  console.log('=== answers without a body');
  for (const code of ['return e.json(204, { a: 1 })', 'return e.json(304, { a: 1 })', 'return e.json(205, { a: 1 })', 'return e.string(204, "x")', 'return e.html(304, "x")', 'return e.blob(204, "x/y", [1])', 'return e.noContent(204)', 'return e.noContent(200)', 'e.response.writeHeader(204); return e.json(200, 1)', 'return e.json(200, null)', 'return e.string(200, "")']) await run(code);
  for (const code of ['return e.json(200, { a: 1 })', 'return e.string(200, "abc")', 'return e.json(204, 1)']) await run(code, { method: 'HEAD' });
  for (const [method, header] of [['GET', 'gzip'], ['HEAD', 'gzip'], ['HEAD', 'br']]) await say(`${method} /zip ${header}`, send(method, '/zip', { headers: [`Accept-Encoding: ${header}`] }));
  console.log('=== headers');
  for (const [name, value] of [['X-B', 'a\r\nX-C: 1'], ['X-B', 'é ü'], ['X-B', '  a  '], ['X-B', 'a\tb'], ['X-B', 'a\u0000b'], ['X-B', ''], ['X Y', '1'], ['', '1'], ['X-É', '1'], ['content-type', 'x/y'], ['Content-Type', 'text/plain; é']]) await run(`e.response.header().set(${JSON.stringify(name)}, ${JSON.stringify(value)}); return e.string(200, "x")`);
  for (const code of ['e.response.header().add("X-B", "1"); e.response.header().add("x-b", "2"); return e.string(200, "x")', 'e.setCookie(new Cookie({ name: "a", value: "é;b" })); return e.noContent(204)', 'return e.redirect(302, "/é?a=b c")', 'return e.redirect(307, "x\\r\\ny")', 'return e.redirect(200, "/")', 'return e.json(99, 1)', 'return e.json(1000, 1)']) await run(code);
  console.log('=== bodies bound into other things than a model');
  const json = (body) => ({ headers: ['Content-Type: application/json'], body }), form = (body) => ({ headers: ['Content-Type: application/x-www-form-urlencoded'], body });
  for (const [make, bodies] of [
    ['arrayOf(new DynamicModel({ a: "", b: 0 }))', [json('[{"a":"x"},{"b":2}]'), json('{"a":"x"}'), json('[]'), json('null'), json('[{"a":5}]'), form('a=x')]],
    ['arrayOf("")', [json('["a","b"]'), json('[1]')]], ['nullString()', [json('"x"'), json('null'), json('5')]], ['nullInt()', [json('5'), json('5.5')]],
    ['new DynamicModel({ a: "", b: 0, c: false, d: [], f: -0 })', [json('{"A":"up","b":5}'), json('{"b":"5"}'), form('a=x&b=5&c=true&d=1&d=2&f=1.5'), form('b=x'), json(''), json('{')]],
    ['$app.settings()', [json('{"meta":{"appName":"bound"}}'), json('{"meta":5}')]], ['new Collection({ name: "x", type: "base" })', [json('{"name":"bound","fields":[{"name":"t","type":"text"}]}'), json('{"name":5}')]], ['{}', [json('{"a":1}')]],
  ]) for (const b of bodies) await run(`const to = ${make}; e.bindBody(to); const t = JSON.parse(JSON.stringify(to)); return e.string(200, JSON.stringify(t && t.meta ? t.meta.appName : t && t.fields ? [t.name, t.fields.map((f) => f.name)] : t))`, b);
  await run('e.bindBody(new DynamicModel({ a: "" })); return e.json(200, e.requestInfo().body)', json('{"a":"again"}'));
  await run('return e.json(200, Object.keys(e.requestInfo().headers).sort())', json('{}'));
} finally { await srv.stop(); rmSync(dir, { recursive: true, force: true }); }
