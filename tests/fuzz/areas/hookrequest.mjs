// What a hook sees of a request and what it can answer: raw requests with odd queries, headers, cookies and bodies of every
// kind to routes that a hooks file adds, which show all of it; bodies bound into models; answers of every kind; files.
import { mkdirSync, writeFileSync } from 'node:fs';
import { connect } from 'node:net';
import { join } from 'node:path';
import { gunzipSync } from 'node:zlib';
import { makeApp } from '../lib.mjs';
import { scripts } from '../scripts.mjs';

const hooks = String.raw`
const paths = ["/x/{a}/{b}", "/files/{path...}", "/end/{$}", "/tree/", "/Case/{Name}", "/a%20b/{x}", "/x/{a}/fixed"]
paths.forEach((path, i) => routerAdd("POST", path, (e) => {
  const lib = require(__hooks + "/lib.js")
  return e.string(200, lib.show(e, toString(e.request.header.get("x-ask") || "all")))
}))
routerAdd("GET", "/x/{a}/{b}", (e) => { const lib = require(__hooks + "/lib.js"); return e.string(200, lib.show(e, toString(e.request.header.get("x-ask") || "all"))) })
routerAdd("POST", "/run", (e) => new Function("e", "lib", e.request.url.query().get("code"))(e, require(__hooks + "/lib.js")))
routerAdd("GET", "/run", (e) => new Function("e", "lib", e.request.url.query().get("code"))(e, require(__hooks + "/lib.js")))
routerAdd("POST", "/small", (e) => { const lib = require(__hooks + "/lib.js"); return e.string(200, lib.show(e, "body")) }, $apis.bodyLimit(60))
routerAdd("GET", "/static/{path...}", $apis.static(__hooks + "/site", true))
routerAdd("GET", "/strict/{path...}", $apis.static(__hooks + "/site", false))
routerAdd("GET", "/zip", (e) => e.string(200, "0123456789".repeat(300)), $apis.gzip())
`;
const lib = String.raw`
const S = (v) => {
  if (v === undefined) return "undefined"
  if (v === null) return "null"
  if (typeof v === "function") return "function"
  if (typeof v !== "object") return typeof v + " " + (typeof v === "string" ? JSON.stringify(v) : String(v))
  const sorted = (x, d) => (d > 12 || x === null || typeof x !== "object" ? x : Array.isArray(x) ? Array.from(x, (y) => sorted(y, d + 1)) : Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k], d + 1)])))
  try { return JSON.stringify(sorted(JSON.parse(JSON.stringify(v)), 0)) } catch (err) { return "no JSON " + String(err) }
}
const T = (f) => { try { return S(f()) } catch (err) { return "throws " + String(err) + (err && err.value ? " value " + S(err.value) : "") } }
const parts = {
  url: (e) => { const u = e.request.url; return [T(() => u.path), T(() => u.rawPath), T(() => u.rawQuery), T(() => u.string()), T(() => u.query()), T(() => u.escapedPath()), T(() => u.requestURI()), T(() => u.fragment), T(() => u.hostname())] },
  path: (e) => ["a", "b", "path", "Name", "x", "first", "nope"].map((k) => T(() => e.request.pathValue(k))),
  head: (e) => [T(() => e.request.method), T(() => e.request.proto), T(() => e.request.contentLength), T(() => e.request.transferEncoding), T(() => e.request.requestURI), T(() => e.request.userAgent()), T(() => e.request.referer()), T(() => e.request.header.get("X-A")), T(() => (e.request.header.values("x-a") || []).length), T(() => Object.keys(e.request.header).filter((k) => !/^(X-Ask|Host)$/.test(k)).sort().map((k) => [k, e.request.header[k]])), T(() => e.isTLS()), T(() => e.hasSuperuserAuth())],
  cookies: (e) => [T(() => e.request.cookies().map((c) => [c.name, c.value, c.quoted])), T(() => e.request.cookie("a").value), T(() => e.request.cookie("nope")), T(() => e.request.cookiesNamed("a").length)],
  form: (e) => [T(() => e.request.formValue("a")), T(() => e.request.postFormValue("a")), T(() => e.request.formValue("q")), T(() => e.request.form), T(() => e.request.postForm), T(() => e.request.multipartForm && e.request.multipartForm.value)],
  files: (e) => [T(() => e.findUploadedFiles("f").map((f) => [f.originalName, f.size, f.name.replace(/_\w{10}(?=\.|$)/, "_<random>")])), T(() => e.findUploadedFiles("nope")), T(() => { const [file, head] = e.request.formFile("f"); return [head.filename, head.size, head.header, readerToString(file)] })],
  info: (e) => { const i = e.requestInfo(); return [T(() => i.query), T(() => i.headers && Object.fromEntries(Object.entries(i.headers).filter(([k]) => !/^(x_ask|host)$/.test(k)))), T(() => i.body), T(() => i.method), T(() => i.context), T(() => i.auth && i.auth.id), T(() => i.hasSuperuserAuth())] },
  body: (e) => [T(() => readerToString(e.request.body)), T(() => readerToString(e.request.body)), T(() => e.requestInfo().body)],
  bind: (e) => { const m = new DynamicModel({ a: "", b: 0, c: false, d: [], e: {}, f: -0 }); return [T(() => e.bindBody(m)), T(() => m), T(() => { const o = arrayOf(new DynamicModel({ a: "" })); if (!/xml/.test(e.request.header.get("Content-Type"))) e.bindBody(o); return o })] },
  ip: (e) => [T(() => e.realIP().length > 0), T(() => e.remoteIP())],
  basic: (e) => [T(() => e.request.basicAuth())],
  multi: (e) => [T(() => { const r = e.request.multipartReader(), out = []; for (let i = 0; i < 9; i++) { let p; try { p = r.nextPart() } catch (err) { out.push(String(err)); break } out.push([p.formName(), p.fileName(), p.header, readerToString(p)]) } return out })],
}
module.exports = { S, T, show: (e, what) => (what === "all" ? ["url", "path", "head", "cookies", "info", "form"] : what.split(",")).map((k) => k + ": " + parts[k](e).join("\n  ")).join("\n") }
`;
const { dir, options, cleanup } = scripts('hookrequest', hooks, { files: { 'lib.js': lib } });
export { cleanup, options };
mkdirSync(join(dir, 'site', 'sub'), { recursive: true });
for (const [name, text] of [['index.html', '<h1>home</h1>'], ['a b.txt', 'text'], ['sub/index.html', '<p>sub</p>'], ['sub/x.json', '{}'], ['.hidden', 'h'], ['ü.txt', 'ü'], ['big.txt', '0123456789'.repeat(500)]]) writeFileSync(join(dir, 'site', name), text);

export async function prepare(p, r) { await makeApp(p, r); }

/** A request byte for byte, on a connection of its own; the whole answer. */
const raw = (s, bytes) => new Promise((resolve) => {
  const c = connect(s.port, '127.0.0.1'), got = []; let timer;
  const done = () => { clearTimeout(timer); c.destroy(); resolve(Buffer.concat(got).toString('latin1')); };
  timer = setTimeout(done, 60_000);
  c.on('data', (d) => got.push(d)); c.on('end', done); c.on('error', done); c.on('close', done);
  c.write(bytes);
});
const view = (p, s, text) => {
  const at = text.indexOf('\r\n\r\n'); if (at < 0) return text ? `no headers: ${text.slice(0, 200)}` : 'no answer';
  const [first, ...head] = text.slice(0, at).split('\r\n'); let body = text.slice(at + 4);
  const chunked = head.some((h) => /^transfer-encoding: *chunked/i.test(h));
  if (chunked) { let out = '', rest = body; for (;;) { const m = /^([0-9a-f]+)[^\r]*\r\n/i.exec(rest); if (!m) break; const n = parseInt(m[1], 16); if (n === 0) break; out += rest.slice(m[0].length, m[0].length + n); rest = rest.slice(m[0].length + n + 2); } body = out; }
  if (head.some((h) => /^content-encoding: *gzip/i.test(h)) && body) try { body = gunzipSync(Buffer.from(body, 'latin1')).toString('latin1'); } catch { body = `not gzip: ${body}`; }
  // the server itself refused it, before any route: Go says why in a text, Kestrel says nothing
  if (/ 400 /.test(first) && !head.some((h) => /^cross-origin-opener-policy:/i.test(h))) return '400 refused';
  // how a body is cut into pieces and what every answer has isn't the hook's doing
  const shown = head.filter((h) => !/^(date|server|transfer-encoding|content-length|connection|keep-alive|last-modified):/i.test(h)).map((h) => h.replace(/^[^:]+/, (n) => n.toLowerCase())).sort();
  return p.mask(s, `${first.split(' ')[1]} ${shown.join(' | ')}\n${Buffer.from(body, 'latin1').toString('utf8')}`).replaceAll(`127.0.0.1:${s.port}`, '<host>').replace(/"[a-z0-9]{1,2}[a-z0-9]{10}_<random>/g, '"<random>').replace(/unable to (unmarshal|marshal)/g, 'cannot $1').replace(/multipart: NextPart: (?=Request entity)/g, '').replace(/(throws GoError.*?) value \{.*?\}+(?=\n|$)/g, '$1');
};
const texts = ['1', '', 'a b', 'é', '%', '%zz', '%20', '+', 'x=y', '"q"', '5.5', 'true', '😀', 'null', '[1]', '{"a":1}', '\t'];
// (a letter that isn't ASCII is escaped: .NET's server refuses such a request line, Go's takes it)
const enc = (r, t) => r.of([4, () => encodeURIComponent(t)], [1, () => encodeURIComponent(t).replace(/%20/g, '+')], [1, () => t.replace(/[^\x21-\x7e]|[ #]/g, '_')]);
const pairs = (r, n) => Array.from({ length: r.int(n) }, () => `${r.pick(['a', 'b', 'q', 'a[]', '%C3%A9', '', 'A', 'filter', 'x.y'])}${r.pick(['=', '=', '=', '', '=='])}${enc(r, r.pick(texts))}`).join(r.pick(['&', '&', '&', ';', '&&']));

function body(r) {
  const kind = r.pick(['json', 'json', 'form', 'form', 'multi', 'multi', 'xml', 'text', 'none', 'odd']);
  if (kind === 'json') return { type: r.pick(['application/json', 'application/json', 'application/json; charset=utf-8', 'APPLICATION/JSON', '']), data: r.pick(['{"a":"x","b":5,"c":true,"d":[1,2],"e":{"k":null},"f":1.5}', '{"a":5}', '{"b":"5"}', '{"b":1.5}', '{}', '[]', '[{"a":"x"},{"a":"y"}]', '5', '"x"', '', ' ', '{', '{"a":1}{"a":2}', '{"a":"x","a":"y"}', '{"A":"up"}', '{"a":"\\ud800"}', '{"d":null,"e":null}', '{"d":5}', '\ufeff{"a":"x"}', '{"a":"é😀"}', '{"b":1e400}', '{"b":9007199254740993}', '{"f":1e21}', '{"a": /*c*/ 1}']) };
  if (kind === 'form') return { type: r.pick(['application/x-www-form-urlencoded', 'application/x-www-form-urlencoded; charset=utf-8', 'application/x-www-form-urlencoded;;']), data: r.pick([() => pairs(r, 6), () => 'a=x&b=5&c=true&d=1&d=2&f=1.5', () => '@jsonPayload=' + encodeURIComponent('{"a":"j","b":7}') + '&a=x', () => 'a=%zz'])() };
  if (kind === 'xml') return { type: r.pick(['application/xml', 'text/xml']), data: r.pick(['<m><a>x</a><b>5</b><c>true</c></m>', '<DynamicModel><A>x</A><B>5</B></DynamicModel>', '<a/>', '<a', '', '<?xml version="1.0"?><m><b>x</b></m>']) };
  if (kind === 'text') return { type: r.pick(['text/plain', 'text/html', 'application/octet-stream', 'x', 'a/b; c=']), data: r.pick(['hello', '', 'é', '{"a":1}', '\0\x01']) };
  if (kind === 'none') return {};
  if (kind === 'odd') return { type: r.pick(['multipart/form-data', 'multipart/form-data; boundary=', 'multipart/mixed; boundary=B', 'multipart/form-data; boundary="a b"']), data: r.pick(['--B\r\nContent-Disposition: form-data; name="a"\r\n\r\nx\r\n--B--\r\n', 'x', '']) };
  const b = 'BoUnDaRy', nl = r.chance(0.92) ? '\r\n' : '\n';
  const part = () => { const name = r.pick(['a', 'b', 'f', 'f', 'd', 'é', '', 'a"b', '@jsonPayload']), file = name === 'f' ? r.pick(['a.txt', 'ü ß.txt', '', '../up.txt', 'a"b.txt', 'c:\\x\\y.txt', 'x.png']) : undefined; return `--${b}${nl}Content-Disposition: form-data${r.pick(['; ', ';'])}name="${name.replaceAll('"', '\\"')}"${file === undefined ? '' : `; filename="${file.replaceAll('"', '\\"')}"`}${nl}${r.of([4, ''], [2, `Content-Type: ${r.pick(['text/plain', 'image/png', 'x'])}${nl}`], [0.5, `X-Own: 1${nl}`], [0.5, `Content-Transfer-Encoding: ${r.pick(['quoted-printable', 'base64', 'binary'])}${nl}`])}${nl}${name === '@jsonPayload' ? r.pick(['{"a":"j"}', '{', '5']) : r.pick(['x', '', '5', 'line\r\nline', 'é', 'a=3Db', '--BoUnDaRx', 'x'.repeat(70)])}${nl}`; };
  return { type: `multipart/form-data; boundary=${r.pick([b, b, b, `"${b}"`, 'other'])}`, data: `${r.chance(0.1) ? 'preamble\r\n' : ''}${Array.from({ length: r.int(4) }, part).join('')}--${b}${r.pick(['--', '--', '--', ''])}${r.pick([nl, '', 'epilogue'])}` };
}
const answers = (r) => r.of(
  [3, () => `return e.json(${r.pick([200, 201, 400, 204, 304, 999])}, ${r.pick(['{ a: "<b>&\\u2028" }', '[1, null]', 'null', '"x"', '5', '{ d: new Date(0) }', '{}'])})`], [2, () => `return e.string(${r.pick([200, 404, 500])}, ${r.pick(['"text"', '""', '"é"', '5'])})`], [1, () => `return e.html(200, "<p>é</p>")`], [1, () => `return e.blob(200, ${r.pick(['"image/png"', '""', '"x"'])}, ${r.pick(['[1, 2, 255]', 'toBytes("abc")', '"text"'])})`], [1, () => `return e.xml(200, ${r.pick(['"a<b"', '5', '[1, 2]', 'true', 'null'])})`], [1.5, () => `return e.redirect(${r.pick([302, 301, 307, 200, 404])}, ${r.pick(['"/x"', '"https://example.test/é ü"', '""', '"x"', '"//a"', '"/a\\r\\nX-B: 1"'])})`], [1, () => `return e.noContent(${r.pick([204, 200, 404])})`], [1, () => `return e.stream(200, "text/plain", ${r.pick(['e.request.body', '$filesystem.fileFromBytes("abc", "a.txt").reader.open()'])})`],
  [2, () => `e.response.header().${r.pick(['set("X-B", "1")', 'add("X-B", "1"); e.response.header().add("x-b", "2")', 'set("content-type", "x/y")', 'set("X-É", "é")', 'set("X-B", "a\\r\\nX-C: 1")', 'del("X-Content-Type-Options")', 'set("X Y", "1")'])}; return e.string(200, "x")`], [1.5, () => `e.setCookie(new Cookie({ name: ${r.pick(['"a"', '"a b"', '""'])}, value: ${r.pick(['"x"', '"a b"', '"é"', '"a;b"', '"\\"q\\""'])}, path: "/", maxAge: ${r.pick(['0', '5', '-1'])}, secure: ${r.chance(0.5)}, httpOnly: ${r.chance(0.5)}, sameSite: ${r.int(5)}, domain: ${r.pick(['"example.test"', '""', '".x"', '"a b"'])} })); return e.noContent(204)`],
  [1, () => `return e.fileFS($os.dirFS(__hooks + "/site"), ${r.pick(['"index.html"', '"a b.txt"', '"nope"', '"sub"', '"../lib.js"', '""', '"ü.txt"', '"/index.html"'])})`], [1, () => r.pick(['throw new BadRequestError("no", { a: new ValidationError("c", "m {{.x}}") })', 'throw new Error("x")', 'return e.badRequestError("no", { a: 1 })', 'throw e.notFoundError("gone", null)', 'throw e.tooManyRequestsError("", null)', 'return e.error(418, "tea", null)', 'throw new ApiError(200, "x")', 'return e.internalServerError("", { x: 1 })', 'return e.unauthorizedError("a", {})', 'return e.forbiddenError("b.", {})'])], [1, () => `e.response.writeHeader(${r.pick([202, 404])}); return e.string(200, "x")`], [0.7, () => 'e.string(200, "a"); return e.written() + "" && null'], [0.7, () => 'return null'], [0.5, () => `return e.string(200, [e.status(), e.written(), e.request.pattern].join())`]);

export async function step(p, r) {
  let method = r.pick(['POST', 'POST', 'POST', 'GET', 'GET', 'PUT']), path, ask = r.pick(['all', 'url', 'path,head', 'cookies', 'form', 'files,form', 'info', 'body', 'bind', 'bind,body', 'info,form', 'form,info,body', 'basic,ip', 'multi', 'body,form']), sent = method === 'GET' ? {} : body(r);
  const seg = () => enc(r, r.pick(['a', 'b c', 'é', 'x%2Fy', 'A', '100%', 'x;y', '~', "it's", 'a+b'])).replace(/%25/g, r.pick(['%25', '%']));
  const act = r.pick(['echo', 'echo', 'echo', 'answer', 'answer', 'static', 'small', 'zip']);
  if (act === 'echo') path = r.pick([`/x/${seg()}/${seg()}`, `/x/${seg()}/${seg()}`, `/files/${seg()}/${seg()}`, '/files/', '/files', '/end/', '/end/x', '/end', '/tree/', '/tree', `/tree/${seg()}`, `/Case/${seg()}`, `/case/x`, '/a%20b/x', '/q/fixed', '/x/fixed', `/x/${seg()}/fixed`]);
  else if (act === 'answer') { path = '/run'; if (method === 'PUT') method = 'POST'; }
  else if (act === 'small') { path = '/small'; method = 'POST'; }
  else { method = r.pick(['GET', 'GET', 'HEAD']); sent = {}; path = act === 'zip' ? '/zip' : `/${r.pick(['static', 'strict'])}${r.pick(['', '/', '/index.html', '/a%20b.txt', '/sub', '/sub/', '/sub/x.json', '/.hidden', '/nope', '/nope/', '/%C3%BC.txt', '/..%2Flib.js', '/big.txt', '/sub%2Fx.json', '/SUB/x.json', '/a%zz'])}`; }
  const code = act === 'answer' ? `code=${encodeURIComponent(answers(r))}` : '', q = [code, r.chance(0.5) ? pairs(r, 4) : ''].filter(Boolean).join('&');
  const heads = [`Host: 127.0.0.1:<port>`, 'Connection: close', `X-Ask: ${ask}`], add = (chance, list) => { if (r.chance(chance)) heads.push(r.pick(list)); };
  if (sent.type !== undefined && r.chance(0.95)) heads.push(`Content-Type: ${sent.type}`);
  add(0.3, ['X-A: 1', 'x-a:  two  words ', 'X-A: é', 'X-A:', 'x-A: a, b']); add(0.1, ['X-A: again']); add(0.3, ['Cookie: a=1; b=2', 'Cookie: a="q v"; a=2', 'Cookie: a', 'Cookie: a=1;;b=;=c', 'Cookie: a=é', 'Cookie: a=x y,z', 'Cookie: ']); add(0.1, ['Cookie: a=second']); add(0.1, ['Authorization: Basic YTpiOmM=', 'Authorization: Basic x', 'Authorization: basic YTpi', 'Authorization: Bearer x']);
  add(0.1, ['Accept-Encoding: gzip', 'Accept-Encoding: gzip;q=0', 'Accept-Encoding: br, gzip']); add(0.1, ['User-Agent: x', 'Referer: http://a/b?c', 'X-Forwarded-For: 1.2.3.4', 'X-HTTP-Method-Override: PUT']); add(0.05, ['Range: bytes=0-4', 'Range: bytes=5-', 'If-Modified-Since: Mon, 01 Jan 2035 00:00:00 GMT']); add(0.03, ['Bad Header: 1', 'X-B : 1', ': x', 'X-Tab:\ta\tb']);
  let data = Buffer.from(sent.data ?? '', 'utf8'); const has = sent.data !== undefined;
  if (has && r.chance(0.15)) { heads.push('Transfer-Encoding: chunked'); const cut = r.int(data.length + 1); data = Buffer.concat([...[data.subarray(0, cut), data.subarray(cut)].filter((x) => x.length).flatMap((x) => [Buffer.from(`${x.length.toString(16)}\r\n`), x, Buffer.from('\r\n')]), Buffer.from('0\r\n\r\n')]); }
  else if (has || r.chance(0.3)) heads.push(`Content-Length: ${data.length}`);
  const target = `${path}${q || r.chance(0.05) ? `?${q}` : ''}`, build = (s) => Buffer.concat([Buffer.from(`${method} ${target} HTTP/1.1\r\n${heads.join('\r\n').replace('<port>', s.port)}\r\n\r\n`, 'utf8'), data]);
  p.count++;
  const [a, b] = await Promise.all([p.pb, p.sb].map(async (s) => view(p, s, await raw(s, build(s)))));
  if (a !== b) { const lines = a.split('\n'), other = b.split('\n'), i = lines.findIndex((l, k) => l !== other[k]); let part = ''; for (let k = i; k >= 0; k--) { const m = /^(\w+): /.exec(lines[k] ?? ''); if (m) { part = `${m[1]}+${i - k}`; break; } }
    p.differs(`${method} ${decode(target)} ${JSON.stringify(heads.slice(2))} ${JSON.stringify(sent.data)?.slice(0, 400)}`, a, b, {}, `${act} ${a.slice(0, 3)}/${b.slice(0, 3)} ${part || `line ${i}`} ${act === 'answer' ? decode(code).slice(5, 45) : ''}`); }
}
const decode = (t) => { try { return decodeURIComponent(t); } catch { return t; } };
