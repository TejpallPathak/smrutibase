// What PocketBase's $http.send and FormData give a JS hook (B9 phase 2 step 4), one line per case, so the outputs of
// PocketBase and SmrutiBase can be compared with diff. Each case is a function body run inside one route (new
// Function), in order, against a local HTTP server that logs every request it receives; the requests of each case are
// printed after it, with the request headers in the order they arrived (Go writes Host, User-Agent and Content-Length
// first, then the rest sorted by name, then Accept-Encoding). Masked or sorted, because they differ from run to run:
// ports, Date headers, multipart boundaries, and Go's map order (response headers, cookies, a JSON object's keys,
// FormData keys: `canon` sorts them). A failing case prints the error and, for most, JSON.stringify of it (goja's view of
// the Go error value). The cases flagged `proxy` run on a second server started with HTTP_PROXY, HTTPS_PROXY and NO_PROXY
// pointing at the logging server.
// Known difference (2026-12-19, PocketBase 0.43.1): in strict-mode code, `delete` of a result's field throws QuickJS-ng's
// "could not delete property" where goja writes "Cannot delete property raw from a Go type" (both keep the field).
// Not covered here, and different by design or for now: HTTPS goes over HTTP/1.1 (Go asks for HTTP/2 when the server
// offers it), a socks5 proxy is refused, and a TLS error's value is {} where goja shows Go's x509 error fields.
// Usage: node tests/probe/http-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import zlib from 'node:zlib';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { anyDnsServer } from '../lib/dns.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/http", (e) => {
  const info = e.requestInfo().body
  const canon = (v) => {
    const walk = (x, depth) => {
      if (depth > 20) return "<deep>"
      if (x === undefined) return "<undefined>"
      if (x === null || typeof x !== "object") return x
      if (Array.isArray(x)) return Array.from(x, (y) => walk(y, depth + 1))
      const out = {}
      for (const k of Object.keys(x).sort()) out[k] = walk(x[k], depth + 1)
      return out
    }
    try { return JSON.stringify(walk(v, 0)) } catch (err) { return "(canon: " + err + ")" }
  }
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
    if (typeof v === "function") return "function " + v.name + "/" + v.length
    return typeof v + (Array.isArray(v) ? " array" : "") + " " + canon(v)
  }
  const desc = (res) => {
    const h = {}
    for (const k of Object.keys(res.headers).sort()) h[k] = k === "Date" ? ["<date>"] : Array.from(res.headers[k])
    const c = []
    for (const k of Object.keys(res.cookies).sort()) c.push(k + "=" + JSON.stringify(res.cookies[k]))
    return "status " + res.statusCode + " headers " + JSON.stringify(h) + " cookies [" + c.join(", ") + "] raw " + JSON.stringify(res.raw) +
      " json " + show(res.json) + " body " + JSON.stringify(Array.from(res.body))
  }
  const fail = (err) => "throws " + String(err)
  let out
  try {
    const fn = new Function("e", "show", "canon", "desc", "fail", "T", info.code)
    const v = fn(e, show, canon, desc, fail, info.t)
    out = { value: typeof v === "string" && v.startsWith("=") ? v.slice(1) : show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

// The logging server: every request (and CONNECT) is kept; the answer is chosen by the path.
const log = [];
const gzipped = zlib.gzipSync(Buffer.from('{"zipped":true,"n":[1,2]}'));
const deflated = zlib.deflateSync(Buffer.from('deflated text'));
function answer(req, res) {
  const u = new URL(req.url, 'http://placeholder');
  const q = Object.fromEntries(u.searchParams);
  const send = (status, headers, body = '') => {
    const buf = Buffer.isBuffer(body) ? body : Buffer.from(body, 'latin1');
    res.writeHead(status, [...headers, ['Content-Length', String(buf.length)]]);
    res.end(buf);
  };
  const json = (text) => send(200, [['Content-Type', 'application/json']], Buffer.from(text, 'utf8'));
  switch (u.pathname) {
    case '/plain': return send(200, [['Content-Type', 'text/plain; charset=utf-8']], 'hello');
    case '/json-object': return json('{"b":1,"a":[1,"x",null,true,{"c":2.5}],"s":"\\u00e9<&>"}');
    case '/json-array': return json('[1,{"a":"b"},[2]]');
    case '/json-number': return json('5');
    case '/json-string': return json('"str"');
    case '/json-null': return json('null');
    case '/json-true': return json('true');
    case '/json-dup': return json('{"a":1,"a":2}');
    case '/json-dup-nested': return json('[{"a":1,"a":2}]');
    case '/json-trailing': return json('{"a":1} x');
    case '/json-space': return json(' \n {"a":1} \n ');
    case '/json-two': return json('{"a":1}{"b":2}');
    case '/json-big': return json('{"a":1e400}');
    case '/json-int': return json('{"a":12345678901234567890,"b":-0,"c":1.0e2}');
    case '/json-invalid-utf8': return send(200, [['Content-Type', 'application/json']], Buffer.from([0x7b, 0x22, 0x61, 0x22, 0x3a, 0x22, 0xff, 0x22, 0x7d]));
    case '/json-deep': return json('{"a":{"b":{"c":[{"d":[]}]}}}');
    case '/binary': return send(200, [['Content-Type', 'application/octet-stream']], Buffer.from([0, 1, 255, 200, 65]));
    case '/utf8-bad': return send(200, [], Buffer.from([0x61, 0xff, 0x62, 0xe2, 0x82]));
    case '/empty': res.writeHead(204); return res.end();
    case '/empty200': return send(200, [], '');
    case '/headers':
      return send(200, [['X-Multi', 'a'], ['X-Multi', 'b'], ['x-lower', 'v'], ['x_under', 'u'], ['X-UTF8', Buffer.from('é ✓').toString('latin1')],
        ['X-Empty', ''], ['WWW-Authenticate', 'Basic'], ['x-ALL-caps', 'c'], ['Content-Type', 'text/plain']], 'h');
    case '/cookies':
      return send(200, [
        ['Set-Cookie', 'a=1; Path=/; HttpOnly'],
        ['Set-Cookie', 'b="quoted v"; Domain=.example.test; Secure'],
        ['Set-Cookie', 'c=2; Expires=Wed, 21 Oct 2015 07:28:00 GMT; Max-Age=0; SameSite=Lax; Partitioned; Foo=bar; Max-Age=05'],
        ['Set-Cookie', 'd=x; expires=garbage; max-age=60; samesite=Strict; path=/p; unknown'],
        ['Set-Cookie', 'e=1; SameSite=weird; Max-Age=-5; Expires=Sun, 06-Nov-1994 08:49:37 GMT'],
        ['Set-Cookie', 'f=1; SameSite=None; =v; Domain="x"; path="/q"'],
        ['Set-Cookie', 'bad name=1'],
        ['Set-Cookie', '=novalue'],
        ['Set-Cookie', 'noequals'],
        ['Set-Cookie', 'g=bad;value'],
        ['Set-Cookie', 'h=a"b'],
        ['Set-Cookie', '  i = spaced ; Path = /x '],
        ['Set-Cookie', 'a=dup'],
        ['Set-Cookie', ''],
      ], 'c');
    case '/gzip': return send(200, [['Content-Type', 'application/json'], ['Content-Encoding', 'gzip']], gzipped);
    case '/gzip-upper': return send(200, [['Content-Encoding', 'GZIP']], gzipped);
    case '/gzip-bad': return send(200, [['Content-Encoding', 'gzip']], 'not gzip');
    case '/gzip-cut': return send(200, [['Content-Encoding', 'gzip']], gzipped.subarray(0, gzipped.length - 6));
    case '/deflate': return send(200, [['Content-Encoding', 'deflate']], deflated);
    case '/chunked':
      res.writeHead(200, [['Content-Type', 'text/plain']]);
      res.write('ab');
      return setTimeout(() => res.end('cd'), 20);
    case '/redirect': return send(Number(q.code), q.to === undefined ? [] : [['Location', q.to]], 'moved');
    case '/loop': return send(302, [['Location', '/loop']], '');
    case '/badlocation': return send(302, [['Location', 'http://[::1']], '');
    case '/status': return send(Number(q.code), [['Content-Type', 'text/plain']], 'status ' + q.code);
    case '/slow-headers': return setTimeout(() => send(200, [], 'late'), 2500);
    case '/slow-body':
      res.writeHead(200, [['Content-Type', 'text/plain']]);
      res.write('part1');
      return setTimeout(() => res.end('part2'), 2500);
    case '/close': return req.socket.destroy();
    default: return send(200, [['Content-Type', 'text/plain']], 'ok');
  }
}
const target = http.createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    log.push({ method: req.method, url: req.url, raw: req.rawHeaders, body: Buffer.concat(chunks) });
    answer(req, res);
  });
});
target.on('connect', (req, socket) => {
  log.push({ method: req.method, url: req.url, raw: req.rawHeaders, body: Buffer.alloc(0) });
  socket.end('HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n');
});
target.keepAliveTimeout = 30000;
await new Promise((r) => target.listen(0, '127.0.0.1', r));
const tport = target.address().port;
const T = `http://127.0.0.1:${tport}`;

const q = (s) => JSON.stringify(s);
const send = (opts) => `return desc($http.send(${opts}))`;
const tryCase = (body) => `try { ${body} } catch (err) { return "=" + fail(err) }`;
const sendTry = (opts) => tryCase(`return "=" + desc($http.send(${opts}))`);
const errJson = (opts) => tryCase(`$http.send(${opts}); return "no error"`).replace('return "=" + fail(err)', 'return "=" + fail(err) + " json " + JSON.stringify(err)');

const cases = [
  // FormData
  ['FormData basics', 'const fd = new FormData(); fd.append("a", "1"); fd.append("a", "2"); fd.set("b", "x"); return [typeof fd, fd instanceof FormData, fd.has("a"), fd.has("z"), show(fd.get("a")), show(fd.get("z")), show(fd.getAll("a")), show(fd.getAll("z")), show(fd.keys().sort()), show(fd.values().sort()), show(fd.entries().sort()), canon(fd)]'],
  ['FormData set, delete and other values', 'const fd = new FormData(); fd.append("a", "1"); fd.delete("a"); fd.delete("nope"); fd.set("c", 5); fd.set("d", { x: 1 }); fd.append("e", null); fd.append("f", 1.5); fd.append("g", true); fd.append("h", [1, "x"]); return [show(fd.get("c")), show(fd.get("d")), show(fd.get("e")), fd.has("e"), show(fd.getAll("e")), show(fd.get("f")), show(fd.get("g")), show(fd.get("h")), fd.has("a"), canon(fd)]'],
  ['FormData as an object', 'const fd = new FormData(); fd.append("a", "1"); return [show(fd.a), show(fd.zz), Object.keys(fd).sort().join(","), "append" in fd, typeof fd.append, typeof FormData, FormData.name, FormData.length, JSON.stringify(Object.keys(new FormData())), String(new FormData()).slice(0, 15)]'],
  ['FormData method arguments', 'const fd = new FormData(); fd.append(); fd.append(5, 6); fd.set(null, undefined); return [canon(fd), show(fd.get()), show(fd.get(5)), fd.has(null), show(fd.getAll(undefined))]'],
  ['FormData without new', tryCase('const fd = FormData(); return "=" + typeof fd + " " + canon(fd)')],
  ['FormData with arguments and subclass', 'class F extends FormData {}; const f = new F(); f.append("k", "v"); return [canon(new FormData({ a: 1 })), f instanceof F, f instanceof FormData, canon(f)]'],
  ['FormData property writes', 'const fd = new FormData(); fd.x = ["a"]; fd.y = "s"; fd.z = 5; return [canon(fd), show(fd.get("x")), show(fd.get("y")), show(fd.get("z"))]'],
  // the $http object
  ['the $http object', 'return [typeof $http, Object.keys($http).join(","), typeof $http.send, $http.send.length, $http.send.name]'],
  ['send arguments', 'const r = []; for (const a of [[], [null], [undefined], ["x"], [5], [true], [[]], [{}]]) { try { $http.send(...a); r.push("ok") } catch (err) { r.push(String(err)) } } return r'],
  // responses
  ['plain text', send(`{ url: T + "/plain" }`)],
  ['json object', send(`{ url: T + "/json-object" }`)],
  ['json array', send(`{ url: T + "/json-array" }`)],
  ['json number', send(`{ url: T + "/json-number" }`)],
  ['json string', send(`{ url: T + "/json-string" }`)],
  ['json null', send(`{ url: T + "/json-null" }`)],
  ['json true', send(`{ url: T + "/json-true" }`)],
  ['json duplicate names', send(`{ url: T + "/json-dup" }`)],
  ['json duplicate names in an array', send(`{ url: T + "/json-dup-nested" }`)],
  ['json trailing data', send(`{ url: T + "/json-trailing" }`)],
  ['json with spaces', send(`{ url: T + "/json-space" }`)],
  ['json two values', send(`{ url: T + "/json-two" }`)],
  ['json number out of range', send(`{ url: T + "/json-big" }`)],
  ['json large integer', send(`{ url: T + "/json-int" }`)],
  ['json invalid utf-8', send(`{ url: T + "/json-invalid-utf8" }`)],
  ['json deep', send(`{ url: T + "/json-deep" }`)],
  ['binary', send(`{ url: T + "/binary" }`)],
  ['invalid utf-8 text', send(`{ url: T + "/utf8-bad" }`)],
  ['204 no content', send(`{ url: T + "/empty" }`)],
  ['200 empty', send(`{ url: T + "/empty200" }`)],
  ['response headers', send(`{ url: T + "/headers" }`)],
  ['cookies', send(`{ url: T + "/cookies" }`)],
  ['gzip', send(`{ url: T + "/gzip" }`)],
  ['gzip in capitals', send(`{ url: T + "/gzip-upper" }`)],
  ['gzip that is not gzip', send(`{ url: T + "/gzip-bad" }`)],
  ['gzip cut short', send(`{ url: T + "/gzip-cut" }`)],
  ['deflate is not decoded', send(`{ url: T + "/deflate" }`)],
  ['chunked', send(`{ url: T + "/chunked" }`)],
  ['status 418', send(`{ url: T + "/status?code=418" }`)],
  ['status 500', send(`{ url: T + "/status?code=500" }`)],
  ['status 299', send(`{ url: T + "/status?code=299" }`)],
  ['HEAD', send(`{ url: T + "/plain", method: "HEAD" }`)],
  ['connection closed', errJson(`{ url: T + "/close" }`)],
  ['result shape', 'const r = $http.send({ url: T + "/cookies" }); const j = $http.send({ url: T + "/json-object" }); const a = $http.send({ url: T + "/json-array" }); const c = r.cookies.a; return [typeof r, JSON.stringify(Object.keys(r)), Array.isArray(r.body), typeof r.body, r.body.length, typeof r.headers, Array.isArray(r.headers), Array.isArray(r.headers["Content-Length"]), typeof r.cookies, typeof c, JSON.stringify(Object.keys(c)), typeof c.expires, String(r.cookies.c.expires), JSON.stringify(r.cookies.c.expires), typeof c.expires.unix, Array.isArray(r.cookies.c.unparsed), show(c.unparsed), Array.isArray(j.json), typeof j.json, Array.isArray(a.json), typeof a.json, typeof a.json[1], typeof r.raw, typeof r.statusCode, r.json === null, JSON.stringify(Object.keys(j.json).sort())]'],
  ['result writes', 'const r = $http.send({ url: T + "/plain" }); const out = []; for (const f of [() => { r.statusCode = 201 }, () => { r.statusCode = "x" }, () => { r.raw = 5 }, () => { r.extra = 1 }, () => { r.json = { a: 1 } }, () => { r.headers.X = ["y"] }, () => { r.body = [65] }, () => { delete r.raw }]) { try { f(); out.push("ok") } catch (err) { out.push(String(err)) } } out.push(r.statusCode, show(r.raw), show(r.extra), show(r.json), show(r.headers.X), show(r.body)); return out'],
  ['result writes in strict mode', '"use strict"; const r = $http.send({ url: T + "/plain" }); const out = []; for (const f of [() => { r.statusCode = 201 }, () => { r.statusCode = "x" }, () => { r.raw = 5 }, () => { r.extra = 1 }, () => { delete r.raw }]) { try { f(); out.push("ok") } catch (err) { out.push(String(err)) } } out.push(r.statusCode, show(r.raw), show(r.extra)); return out'],
  ['cookie writes', 'const r = $http.send({ url: T + "/cookies" }); const c = r.cookies.a; const out = []; for (const f of [() => { c.value = "z" }, () => { c.maxAge = "x" }, () => { c.secure = 1 }, () => { c.nope = 1 }]) { try { f(); out.push("ok") } catch (err) { out.push(String(err)) } } out.push(JSON.stringify(c)); return out'],
  // requests: methods and bodies
  ['default GET', send(`{ url: T + "/req" }`)],
  ['lower-case post with a string body', send(`{ url: T + "/req", method: "post", body: "text body" }`)],
  ['PUT with an empty body', send(`{ url: T + "/req", method: "PUT" }`)],
  ['PATCH', send(`{ url: T + "/req", method: "PATCH", body: "p" }`)],
  ['DELETE without a body', send(`{ url: T + "/req", method: "delete" }`)],
  ['OPTIONS without a body', send(`{ url: T + "/req", method: "OPTIONS" }`)],
  ['GET with a body', send(`{ url: T + "/req", body: "g" }`)],
  ['PURGE (another method) without a body', send(`{ url: T + "/req", method: "purge" }`)],
  ['empty method', send(`{ url: T + "/req", method: "" }`)],
  ['null method', send(`{ url: T + "/req", method: null }`)],
  ['invalid method', errJson(`{ url: T + "/req", method: "bad method" }`)],
  ['invalid method characters', errJson(`{ url: T + "/req", method: "GET\\n" }`)],
  ['body of other values', 'const r = []; for (const b of [123, 1.5, 1e21, -0, true, { a: 1 }, [1, 2], null, NaN]) r.push(desc($http.send({ url: T + "/req", method: "POST", body: b }))); return r'],
  ['legacy data', send(`{ url: T + "/req", method: "POST", data: { n: { b: [1, "x", null, true, 1.5, { c: -0 }] } } }`)],
  ['legacy data with one string', send(`{ url: T + "/req", method: "POST", data: { s: "é<&>\\u2028\\"" } }`)],
  ['legacy data wins over body', send(`{ url: T + "/req", method: "POST", data: { a: 1 }, body: "ignored" }`)],
  ['empty legacy data uses body', send(`{ url: T + "/req", method: "POST", data: {}, body: "used" }`)],
  ['legacy data as a JSON string', send(`{ url: T + "/req", method: "POST", data: '{"x":2}' }`)],
  ['legacy data of other values', 'const r = []; for (const d of [5, "nope", [1], null, true]) r.push(desc($http.send({ url: T + "/req", method: "POST", data: d, body: "b" }))); return r'],
  ['legacy data that cannot be marshaled', sendTry(`{ url: T + "/req", method: "POST", data: { a: NaN } }`)],
  ['legacy data with a date', send(`{ url: T + "/req", method: "POST", data: { d: new Date(Date.UTC(2024, 0, 2, 3, 4, 5, 6)) } }`)],
  ['FormData body', 'const fd = new FormData(); fd.append("a", "1"); fd.append("a", "two\\nlines"); return desc($http.send({ url: T + "/req", method: "POST", body: fd }))'],
  ['FormData of other values', 'const fd = new FormData(); fd.append("k", 5); fd.append("k", { x: 1 }); fd.append("k", null); fd.append("k", 1.5); fd.append("k", true); return desc($http.send({ url: T + "/req", method: "POST", body: fd }))'],
  ['FormData with quotes in the name', 'const fd = new FormData(); fd.append("a\\"b\\\\c\\r\\nd", "v"); return desc($http.send({ url: T + "/req", method: "POST", body: fd }))'],
  ['empty FormData', 'return desc($http.send({ url: T + "/req", method: "POST", body: new FormData() }))'],
  ['FormData overrides the content type', 'const fd = new FormData(); fd.append("a", "1"); return desc($http.send({ url: T + "/req", method: "PUT", body: fd, headers: { "content-type": "text/plain", "X-Keep": "1" } }))'],
  // requests: headers
  ['header names and values', send(`{ url: T + "/req", headers: { "x-custom": "v", "X-UPPER": "V2", "content-type": "application/json", "x_under": "u", "x-utf8": "é ✓", "X-Num": 5, "x-float": 1.5, "x-obj": { a: 1 }, "x-null": null, "x-bool": true, "x-empty": "" } }`)],
  ['invalid header name', errJson(`{ url: T + "/req", headers: { "a b": "x" } }`)],
  ['invalid header value', errJson(`{ url: T + "/req", headers: { "x-bad": "a\\nb" } }`)],
  ['header value with a tab and DEL', sendTry(`{ url: T + "/req", headers: { "x-tab": "a\\tb", "x-del": "a\\u007fb" } }`)],
  ['Host header is ignored', send(`{ url: T + "/req", headers: { host: "other.test" } }`)],
  ['custom User-Agent', send(`{ url: T + "/req", headers: { "user-agent": "custom/1" } }`)],
  ['empty User-Agent', send(`{ url: T + "/req", headers: { "User-Agent": "" } }`)],
  ['Content-Length and Transfer-Encoding headers are ignored', send(`{ url: T + "/req", method: "POST", body: "abc", headers: { "content-length": "99", "transfer-encoding": "chunked" } }`)],
  ['own Accept-Encoding keeps gzip', send(`{ url: T + "/gzip", headers: { "accept-encoding": "gzip" } }`)],
  ['Range turns off gzip', send(`{ url: T + "/gzip", headers: { range: "bytes=0-" } }`)],
  ['Connection close', send(`{ url: T + "/req", headers: { connection: "close" } }`)],
  ['headers as a JSON string', send(`{ url: T + "/req", headers: '{"x-json":"1","x-n":2}' }`)],
  ['headers of other values', 'const r = []; for (const h of ["nope", 5, ["a"], null]) r.push(desc($http.send({ url: T + "/req", headers: h }))); return r'],
  ['Authorization and Cookie headers', send(`{ url: T + "/req", headers: { authorization: "Bearer t", cookie: "a=1" } }`)],
  // requests: URLs
  ['query and path escapes', send(`{ url: T + "/a%20b/%7e/x%2Fy?q=a+b&x=%7E&e=%C3%A9" }`)],
  ['path with a space', send(`{ url: T + "/a b" }`)],
  ['path with non-ASCII', send(`{ url: T + "/é/ü" }`)],
  ['path with dots', send(`{ url: T + "/../a/./b" }`)],
  ['fragment and empty query', send(`{ url: T + "/req?#frag" }`)],
  ['empty path', send(`{ url: T }`)],
  ['upper-case scheme and host', send(`{ url: "HTTP://127.0.0.1:" + T.split(":")[2] + "/Req" }`)],
  ['user and password', send(`{ url: "http://user:p%40ss@127.0.0.1:" + T.split(":")[2] + "/auth" }`)],
  ['user only', send(`{ url: "http://user@127.0.0.1:" + T.split(":")[2] + "/auth" }`)],
  ['user info with an own Authorization header', send(`{ url: "http://user:pw@127.0.0.1:" + T.split(":")[2] + "/auth", headers: { authorization: "Own" } }`)],
  ['invalid escape', errJson(`{ url: T + "/%zz" }`)],
  ['host and port without a scheme', errJson(`{ url: "127.0.0.1:" + T.split(":")[2] + "/x" }`)],
  ['unsupported scheme', errJson(`{ url: "ftp://example.test/" }`)],
  ['empty url', sendTry(`{ url: "" }`)],
  ['no url', sendTry(`{}`)],
  ['url of a number', sendTry(`{ url: 5 }`)],
  ['url without a host', errJson(`{ url: "http://" }`)],
  ['url without a host but a path', sendTry(`{ url: "http:///path" }`)],
  ['scheme-relative url', sendTry(`{ url: "//127.0.0.1:" + T.split(":")[2] + "/x" }`)],
  ['missing bracket', errJson(`{ url: "http://[::1" }`)],
  ['space in the host', errJson(`{ url: "http://a b/" }`)],
  ['control character', errJson(`{ url: "http://example.test/\\n" }`)],
  ['two ports', errJson(`{ url: T + ":80/" }`)],
  ['invalid port number', errJson(`{ url: "http://127.0.0.1:99999/" }`)],
  ['IPv4 in brackets', errJson(`{ url: "http://[127.0.0.1]/" }`)],
  ['invalid IPv6', errJson(`{ url: "http://[::g]/" }`)],
  ['connection refused', errJson(`{ url: "http://127.0.0.1:1/" }`)],
  ['connection refused on IPv6', errJson(`{ url: "http://[::1]:1/" }`)],
  ['unknown host', errJson(`{ url: "http://nonexistent.invalid/" }`)],
  ['https to a plain server', errJson(`{ url: "https://127.0.0.1:" + T.split(":")[2] + "/plain" }`)],
  ['localhost', send(`{ url: "http://localhost:" + T.split(":")[2] + "/plain" }`)],
  // timeouts
  ['timeout while waiting for headers', errJson(`{ url: T + "/slow-headers", timeout: 1 }`)],
  ['timeout while reading the body', send(`{ url: T + "/slow-body", timeout: 1 }`)],
  ['timeout of other values', 'const r = []; for (const t of ["1", 1.9, true]) { try { $http.send({ url: T + "/slow-headers", timeout: t }); r.push("no error") } catch (err) { r.push(String(err)) } } return r'],
  // redirects
  ['301 turns POST into GET', send(`{ url: T + "/redirect?code=301&to=/plain", method: "POST", body: "b", headers: { "content-type": "text/plain", "content-language": "en", "x-keep": "k" } }`)],
  ['302 keeps GET', send(`{ url: T + "/redirect?code=302&to=" + encodeURIComponent(T + "/plain?x=1"), headers: { "x-keep": "k" } }`)],
  ['303 turns PUT into GET', send(`{ url: T + "/redirect?code=303&to=plain", method: "PUT", body: "b" }`)],
  ['307 keeps POST and its body', send(`{ url: T + "/redirect?code=307&to=/req", method: "POST", body: "again", headers: { "content-type": "text/plain" } }`)],
  ['308 keeps PATCH and FormData', 'const fd = new FormData(); fd.append("a", "1"); return desc($http.send({ url: T + "/redirect?code=308&to=/req", method: "PATCH", body: fd }))'],
  ['307 with legacy data', send(`{ url: T + "/redirect?code=307&to=/req", method: "POST", data: { a: 1 } }`)],
  ['301 keeps HEAD', send(`{ url: T + "/redirect?code=301&to=/plain", method: "HEAD" }`)],
  ['redirect loop', errJson(`{ url: T + "/loop" }`)],
  ['redirect without a Location', send(`{ url: T + "/redirect?code=302" }`)],
  ['redirect with a bad Location', errJson(`{ url: T + "/badlocation" }`)],
  ['redirect 300 and 304 are not followed', 'return [desc($http.send({ url: T + "/redirect?code=300&to=/plain" })), desc($http.send({ url: T + "/redirect?code=304&to=/plain" }))]'],
  ['redirect to another host strips credentials', send(`{ url: T + "/redirect?code=302&to=" + encodeURIComponent("http://localhost:" + T.split(":")[2] + "/req"), headers: { authorization: "Bearer t", cookie: "a=1", "www-authenticate": "w", "x-keep": "k", referer: "http://own.test/" } }`)],
  ['relative redirect keeps the user info', send(`{ url: "http://user:pw@127.0.0.1:" + T.split(":")[2] + "/redirect?code=302&to=/auth" }`)],
  ['redirect to a URL with user info', send(`{ url: T + "/redirect?code=302&to=" + encodeURIComponent("http://u2:p2@127.0.0.1:" + T.split(":")[2] + "/auth") }`)],
  ['redirect error shows the Location', sendTry(`{ url: T + "/redirect?code=302&to=" + encodeURIComponent("ftp://user:secret@example.test/x") }`)],
  ['redirect to a refused port', errJson(`{ url: T + "/redirect?code=302&to=" + encodeURIComponent("http://user:secret@127.0.0.1:1/x") }`)],
  // proxies (second server)
  ['http through the proxy', send(`{ url: "http://example.test/via-proxy?q=1", headers: { "x-p": "1" } }`), { proxy: true }],
  ['https through the proxy', errJson(`{ url: "https://example.test/secure" }`), { proxy: true }],
  ['NO_PROXY host', errJson(`{ url: "http://skip.test/" }`), { proxy: true }],
  ['NO_PROXY domain', sendTry(`{ url: "http://a.skipdomain.test/" }`), { proxy: true }],
  ['loopback is never proxied', send(`{ url: T + "/plain" }`), { proxy: true }],
  ['localhost is never proxied', send(`{ url: "http://localhost:" + T.split(":")[2] + "/plain" }`), { proxy: true }],
];

const dir = mkdtempSync(join(tmpdir(), `http-probe-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const noProxy = { HTTP_PROXY: '', HTTPS_PROXY: '', NO_PROXY: '', REQUEST_METHOD: '' };
const withProxy = {
  ...noProxy,
  HTTP_PROXY: `http://puser:ppass@127.0.0.1:${tport}`,
  HTTPS_PROXY: `http://suser:spass@127.0.0.1:${tport}`,
  NO_PROXY: 'skip.test,.skipdomain.test',
};

const maskText = (s, port) => anyDnsServer(s).replaceAll(String(tport), '<tport>').replaceAll(String(port), '<port>').replace(/[0-9a-f]{60}/g, '<boundary>');
function printRequests(port) {
  for (const r of log.splice(0)) {
    console.log(`  > ${r.method} ${maskText(r.url, port)}`);
    for (let i = 0; i < r.raw.length; i += 2) console.log(`  >   ${r.raw[i]}: ${maskText(Buffer.from(r.raw[i + 1], 'latin1').toString('utf8'), port)}`);
    if (r.body.length) console.log(`  >   body ${maskText(JSON.stringify(r.body.toString('utf8')), port)}`);
  }
}

try {
  for (const proxy of [false, true]) {
    const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`], env: proxy ? withProxy : noProxy });
    const port = new URL(server.url).port;
    try {
      const su = new PocketBase(server.url);
      await su.collection('_superusers').authWithPassword(server.email, server.password);
      for (const [label, code, options = {}] of cases) {
        if (Boolean(options.proxy) !== proxy) continue;
        log.length = 0;
        const res = await fetch(server.url + '/http', {
          method: 'POST',
          headers: { 'content-type': 'application/json', authorization: su.authStore.token },
          body: JSON.stringify({ code, t: T }),
        });
        const text = await res.text();
        let line;
        try {
          const j = JSON.parse(text);
          line = 'error' in j ? `error ${j.error}` : j.value;
        } catch {
          line = `${res.status} ${text}`;
        }
        console.log(maskText(`${label}: ${res.status === 200 ? line : `${res.status} ${text}`}`, port));
        await new Promise((r) => setTimeout(r, 50));
        printRequests(port);
      }
    } finally {
      await server.stop();
    }
  }
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  target.closeAllConnections();
  target.close();
}
