// The request and response helpers in JS hooks (B9 phase 2 step 4, part 9): the Cookie constructor and e.setCookie,
// e.request's cookies, form values, multipart form, basic auth, protoAtLeast and body, e.bindBody, e.xml, e.stream,
// e.flush and e.fileFS, and $apis.bodyLimit met while a chunked body is read. Each case is a route; the probe sends it a request and prints the answer's status, chosen
// headers and body, one line per case. Run it with pb and sb and diff the two outputs:
//
//   node tests/probe/request-js-probe.mjs pb > pb.txt
//   node tests/probe/request-js-probe.mjs sb > sb.txt
//
// Masked: the work folder (<W>), and json v2's "unable to" read as "cannot". requestInfo().body is shown with its keys sorted (a Go map's order is random).
import { mkdtempSync, rmSync, writeFileSync, mkdirSync, utimesSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

// handlers run isolated, so each one requires the helpers
const lib = String.raw`
const W = __W__
const sorted = (v) => Object.keys(v).sort().reduce((o, key) => { o[key] = v[key]; return o }, {})
const show = (v) => {
  if (v === undefined) return "undefined"
  if (v === null) return "null"
  if (typeof v === "string") return "string " + JSON.stringify(v)
  if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
  if (typeof v === "function") return "function " + v.name
  try { return typeof v + " " + JSON.stringify(v) } catch (err) { return typeof v + " (json: " + err + ")" }
}
const fail = (fn) => { try { return show(fn()) } catch (err) { return "throws " + String(err) } }
const ck = (c) => c ? [c.name, c.value, c.quoted, c.path, c.domain, c.maxAge, c.secure, c.httpOnly, c.sameSite, c.raw, c.string()] : c
module.exports = { W, show, fail, ck, sorted }
`;

const hooks = String.raw`

routerAdd("GET", "/p/cookie-set", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const c = new Cookie({ name: "a", value: "b c", path: "/", maxAge: 60, httpOnly: true, secure: true, sameSite: 2, nope: 1 })
  e.setCookie(c)
  e.setCookie(new Cookie({ name: "plain", value: "1" }))
  e.setCookie(new Cookie({ name: "bad name", value: "1" }))
  e.setCookie(new Cookie({ name: "q", value: "has\"quote;semi", domain: "example.com", expires: new Date(Date.UTC(2030, 0, 2, 3, 4, 5)) }))
  const empty = new Cookie()
  e.setCookie(new Cookie({ name: "del", value: "", maxAge: -1, sameSite: 4, partitioned: true, secure: true }))
  return e.string(200, [typeof Cookie, show(ck(c)), show(ck(empty)), JSON.stringify(c), String(c.expires), c instanceof Cookie, fail(() => c.valid()), fail(() => new Cookie({ name: "x y" }).valid())].join("\n"))
})

routerAdd("GET", "/p/cookie-get", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => ck(e.request.cookie("a"))))
  out.push(fail(() => ck(e.request.cookie("q"))))
  out.push(fail(() => ck(e.request.cookie("missing"))))
  out.push(fail(() => e.request.cookies().map((c) => c.name + "=" + c.value + ":" + c.quoted)))
  out.push(fail(() => e.request.cookiesNamed("a").map((c) => c.value)))
  out.push(fail(() => e.request.cookiesNamed("none")))
  e.request.addCookie(new Cookie({ name: "z", value: "9" }))
  out.push(fail(() => e.request.header.get("Cookie")))
  out.push(fail(() => e.request.cookies().length))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/form", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => e.request.formValue("x")))
  out.push(fail(() => e.request.postFormValue("x")))
  out.push(fail(() => e.request.formValue("z")))
  out.push(fail(() => e.request.postFormValue("z")))
  out.push(fail(() => e.request.formValue("none")))
  out.push(fail(() => e.request.parseForm()))
  out.push(fail(() => e.request.form))
  out.push(fail(() => e.request.postForm))
  out.push(fail(() => e.request.multipartForm))
  out.push(fail(() => [e.request.form.get("x"), e.request.form.get("z"), e.request.form.has("y"), e.request.postForm.get("x"), e.request.postForm.get("z")]))
  out.push(fail(() => sorted(e.requestInfo().body)))
  out.push(fail(() => readerToString(e.request.body)))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/form-info-first", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => sorted(e.requestInfo().body)))
  out.push(fail(() => e.request.formValue("x")))
  out.push(fail(() => e.request.form))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/multipart", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => e.request.formValue("title")))
  out.push(fail(() => e.request.postFormValue("title")))
  out.push(fail(() => e.request.formValue("q")))
  const ff = (() => { try { return e.request.formFile("doc") } catch (err) { return "throws " + String(err) } })()
  if (typeof ff === "string") out.push(ff)
  else {
    out.push(show([Array.isArray(ff), ff.length, typeof ff[0], typeof ff[1]]))
    out.push(show([ff[1].filename, ff[1].size, ff[1].header]))
    out.push(fail(() => readerToString(ff[0])))
    out.push(fail(() => ff[0].close()))
  }
  out.push(fail(() => e.request.formFile("missing")))
  out.push(fail(() => e.request.formFile("title")))
  out.push(fail(() => Object.keys(e.request.multipartForm.value).sort()))
  out.push(fail(() => e.request.multipartForm.value.title))
  out.push(fail(() => Object.keys(e.request.multipartForm.file).sort()))
  out.push(fail(() => e.request.multipartForm.file.doc.map((h) => [h.filename, h.size])))
  out.push(fail(() => e.request.parseMultipartForm(1024)))
  out.push(fail(() => e.request.form))
  out.push(fail(() => e.request.postForm))
  out.push(fail(() => sorted(e.requestInfo().body)))
  out.push(fail(() => e.findUploadedFiles("doc").map((f) => [f.name.length > 0, f.originalName, f.size])))
  return e.string(200, out.join("\n"))
})

routerAdd("GET", "/p/multipart-errors", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => [e.request.form, e.request.postForm, e.request.multipartForm]))
  out.push(fail(() => e.request.formFile("doc")))
  out.push(fail(() => e.request.parseMultipartForm(1024)))
  out.push(fail(() => e.request.multipartForm))
  out.push(fail(() => e.request.formValue("q")))
  return e.string(200, out.join("\n"))
})

routerAdd("GET", "/p/basic", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => e.request.basicAuth()))
  e.request.setBasicAuth("x", "y:z")
  out.push(fail(() => e.request.header.get("Authorization")))
  out.push(fail(() => e.request.basicAuth()))
  out.push(fail(() => [e.request.protoAtLeast(1, 0), e.request.protoAtLeast(1, 1), e.request.protoAtLeast(1, 2), e.request.protoAtLeast(2, 0), e.request.protoAtLeast(0, 9)]))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/body", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => typeof e.request.body))
  out.push(fail(() => readerToString(e.request.body)))
  out.push(fail(() => readerToString(e.request.body)))
  out.push(fail(() => sorted(e.requestInfo().body)))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/body-after-info", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  out.push(fail(() => sorted(e.requestInfo().body)))
  out.push(fail(() => readerToString(e.request.body)))
  out.push(fail(() => toString(e.request.body)))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/bind", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  const m = new DynamicModel({ title: "", count: 0, tags: [], nested: {} })
  out.push(fail(() => e.bindBody(m)))
  out.push(show([m.title, m.count, m.tags, m.nested]))
  const m2 = new DynamicModel({ title: "" })
  out.push(fail(() => e.bindBody(m2)))
  out.push(show(m2.title))
  out.push(fail(() => sorted(e.requestInfo().body)))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/bind-plain", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const out = []
  const o = { a: 1 }
  out.push(fail(() => e.bindBody(o)))
  out.push(show(o))
  out.push(fail(() => e.bindBody(null)))
  out.push(fail(() => e.bindBody("x")))
  return e.string(200, out.join("\n"))
})

routerAdd("POST", "/p/bind-types", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const m = new DynamicModel({ title: "", count: 0, ok: false })
  let r
  try { e.bindBody(m); r = "ok" } catch (err) { r = "throws " + String(err) }
  return e.string(200, r + "\n" + show([m.title, m.count, m.ok]))
})

routerAdd("GET", "/p/xml/{kind}", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const k = e.request.pathValue("kind")
  const data = { str: "a<b>&\"c'", num: 5, float: 1.5, bool: true, arr: ["x", 1, true], nil: null, map: { a: 1 }, model: new DynamicModel({ title: "t", count: 2 }) }[k]
  try {
    return e.xml(201, data)
  } catch (err) {
    return e.string(500, "throws " + String(err) + " | written " + e.written())
  }
})

routerAdd("POST", "/p/stream", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  return e.stream(202, "text/x-echo", e.request.body)
})

routerAdd("GET", "/p/stream-file", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const f = $os.openInRoot(W, "a.txt")
  try {
    return e.stream(200, "", f)
  } catch (err) {
    return e.string(500, "throws " + String(err) + " | written " + e.written())
  } finally {
    f.close()
  }
})

routerAdd("GET", "/p/stream-bad", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  try {
    return e.stream(200, "text/plain", "not a reader")
  } catch (err) {
    return e.string(500, "throws " + String(err))
  }
})

routerAdd("GET", "/p/flush", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const before = fail(() => e.flush())
  e.response.header().set("X-Flushed", "1")
  e.response.writeHeader(203)
  e.response.write("part1;")
  const after = fail(() => e.flush())
  e.response.write(before + ";" + after)
  return null
})

routerAdd("GET", "/p/fs/{path...}", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  try {
    return e.fileFS($os.dirFS(W), e.request.pathValue("path"))
  } catch (err) {
    return e.string(599, "throws " + String(err) + " | " + show(err.value) + " | " + show(err.status))
  }
})

routerAdd("POST", "/p/limit/{kind}", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  const m = new DynamicModel({ a: "" })
  const read = {
    read: () => readerToString(e.request.body).length,
    bind: () => { e.bindBody(m); return m.a.length },
    info: () => sorted(e.requestInfo().body),
    form: () => [e.request.formValue("a").length, e.request.postFormValue("a").length],
    parse: () => e.request.parseForm(),
    free: () => "not read",
  }[e.request.pathValue("kind")]
  const first = fail(read)
  return e.string(200, first + "\n" + fail(read))
}, $apis.bodyLimit(20))

routerAdd("POST", "/p/limit-uncaught/{kind}", (e) => {
  const m = new DynamicModel({ a: "" })
  const read = {
    read: () => readerToString(e.request.body),
    bind: () => e.bindBody(m),
    info: () => e.requestInfo(),
    parse: () => e.request.parseForm(),
    multipart: () => e.request.parseMultipartForm(1000),
    files: () => e.findUploadedFiles("a"),
  }[e.request.pathValue("kind")]
  read()
  return e.string(200, "read")
}, $apis.bodyLimit(80))

routerAdd("GET", "/p/fs-bad", (e) => {
  const { W, show, fail, ck, sorted } = require(__hooks + "/lib.js")
  try {
    return e.fileFS(W, "a.txt")
  } catch (err) {
    return e.string(500, "throws " + String(err))
  }
})
`;

const work = mkdtempSync(join(tmpdir(), `request-js-work-${kind}-`));
writeFileSync(join(work, 'a.txt'), 'file a contents\n');
writeFileSync(join(work, 'page.html'), '<p>page</p>');
writeFileSync(join(work, 'data.json'), '{"a":1}');
writeFileSync(join(work, 'noext'), 'no extension');
mkdirSync(join(work, 'sub'));
writeFileSync(join(work, 'sub', 'index.html'), '<p>sub index</p>');
mkdirSync(join(work, 'empty'));
const fixed = new Date(Date.UTC(2026, 0, 2, 3, 4, 5));
for (const f of ['a.txt', 'page.html', 'data.json', 'noext', join('sub', 'index.html')]) utimesSync(join(work, f), fixed, fixed);
const dir = mkdtempSync(join(tmpdir(), `request-js-probe-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
writeFileSync(join(dir, 'lib.js'), lib.replace('__W__', JSON.stringify(work)));

const headers = ['content-type', 'content-length', 'set-cookie', 'location', 'x-flushed', 'last-modified', 'content-range', 'accept-ranges', 'etag', 'cache-control', 'content-disposition', 'x-content-type-options'];
// Go's json v2 words its errors "cannot" or "unable to", chosen at random once per process
const mask = (s) => s.replaceAll(work.replaceAll('\\', '\\\\'), '<W>').replaceAll(work, '<W>').replaceAll('json: unable to ', 'json: cannot ');

const chunked = (text) => () => new ReadableStream({ start(c) { c.enqueue(new TextEncoder().encode(text)); c.close(); } });
const cases = [
  ['cookie set', 'GET', '/p/cookie-set'],
  ['cookie get', 'GET', '/p/cookie-get', { headers: { cookie: 'a=1; q="q x"; a=2; bad name=3; e=; c=%41' } }],
  ['cookie get, none', 'GET', '/p/cookie-get'],
  ['form', 'POST', '/p/form?x=q&z=4', { headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'x=1&x=2&y=3&e=' }],
  ['form, json body', 'POST', '/p/form?x=q', { headers: { 'content-type': 'application/json' }, body: '{"x":"j"}' }],
  ['form, info first', 'POST', '/p/form-info-first?x=q', { headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'x=1&y=2' }],
  ['multipart', 'POST', '/p/multipart?q=query', { multipart: true }],
  ['multipart errors (no body)', 'GET', '/p/multipart-errors?q=1'],
  ['basic auth', 'GET', '/p/basic', { headers: { authorization: 'Basic ' + Buffer.from('user:pa:ss').toString('base64') } }],
  ['basic auth, none', 'GET', '/p/basic'],
  ['basic auth, bad', 'GET', '/p/basic', { headers: { authorization: 'Basic !!!' } }],
  ['basic auth, bearer', 'GET', '/p/basic', { headers: { authorization: 'Bearer x' } }],
  ['body', 'POST', '/p/body', { headers: { 'content-type': 'application/json' }, body: '{"a":1,"b":"x"}' }],
  ['body, text', 'POST', '/p/body', { headers: { 'content-type': 'text/plain' }, body: 'plain text' }],
  ['body after info', 'POST', '/p/body-after-info', { headers: { 'content-type': 'application/json' }, body: '{"a":1}' }],
  ['bind json', 'POST', '/p/bind', { headers: { 'content-type': 'application/json' }, body: '{"Title":"t","count":5,"tags":["a",1],"nested":{"k":[1]},"extra":1}' }],
  ['bind form', 'POST', '/p/bind', { headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'title=f&count=7&tags=a&tags=b' }],
  ['bind empty', 'POST', '/p/bind', { headers: { 'content-type': 'application/json' }, body: '' }],
  ['bind other type', 'POST', '/p/bind', { headers: { 'content-type': 'text/plain' }, body: 'x' }],
  ['bind bad json', 'POST', '/p/bind', { headers: { 'content-type': 'application/json' }, body: '{"title":' }],
  ['bind plain object', 'POST', '/p/bind-plain', { headers: { 'content-type': 'application/json' }, body: '{"a":2,"b":3}' }],
  ['bind wrong types', 'POST', '/p/bind-types', { headers: { 'content-type': 'application/json' }, body: '{"title":5,"count":"x","ok":"y"}' }],
  ['bind form wrong types', 'POST', '/p/bind-types', { headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'title=5&count=x&ok=y' }],
  ...['str', 'num', 'float', 'bool', 'arr', 'nil', 'map', 'model'].map((k) => [`xml ${k}`, 'GET', `/p/xml/${k}`]),
  // a chunked body has no length to refuse up front, so the limit of 20 bytes is met while it is read
  ...[12, 13, 5000].flatMap((n) => [
    ...['read', 'bind', 'info', 'free'].map((k) => [`limit ${k}, json of ${n + 8} bytes`, 'POST', `/p/limit/${k}`, { headers: { 'content-type': 'application/json' }, body: chunked(`{"a":"${'x'.repeat(n)}"}`) }]),
    ...['form', 'parse', 'bind', 'info'].map((k) => [`limit ${k}, form of ${n + 8} bytes`, 'POST', `/p/limit/${k}`, { headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: chunked(`a=${'x'.repeat(n + 6)}`) }]),
  ]),
  ...['read', 'bind', 'info'].map((k) => [`limit uncaught, json ${k}`, 'POST', `/p/limit-uncaught/${k}`, { headers: { 'content-type': 'application/json' }, body: chunked(`{"a":"${'x'.repeat(100)}"}`) }]),
  ...['bind', 'info', 'parse'].map((k) => [`limit uncaught, form ${k}`, 'POST', `/p/limit-uncaught/${k}`, { headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: chunked(`a=${'x'.repeat(100)}`) }]),
  ...['bind', 'info', 'multipart', 'files'].map((k) => [`limit uncaught, multipart ${k}`, 'POST', `/p/limit-uncaught/${k}`, { headers: { 'content-type': 'multipart/form-data; boundary=b' }, body: chunked(`--b\r\nContent-Disposition: form-data; name="a"; filename="a.txt"\r\n\r\n${'x'.repeat(100)}\r\n--b--\r\n`) }]),
  ['limit, known length', 'POST', '/p/limit/read', { headers: { 'content-type': 'application/json' }, body: `{"a":"${'x'.repeat(13)}"}` }],
  ['stream echo', 'POST', '/p/stream', { headers: { 'content-type': 'text/plain' }, body: 'echo me' }],
  ['stream file', 'GET', '/p/stream-file'],
  ['stream bad', 'GET', '/p/stream-bad'],
  ['flush', 'GET', '/p/flush'],
  ['fs file', 'GET', '/p/fs/a.txt'],
  ['fs html', 'GET', '/p/fs/page.html'],
  ['fs json', 'GET', '/p/fs/data.json'],
  ['fs no extension', 'GET', '/p/fs/noext'],
  ['fs folder with index', 'GET', '/p/fs/sub'],
  ['fs folder without index', 'GET', '/p/fs/empty'],
  ['fs missing', 'GET', '/p/fs/missing.txt'],
  ['fs escape', 'GET', '/p/fs/..%2Fx'],
  ['fs range', 'GET', '/p/fs/a.txt', { headers: { range: 'bytes=0-3' } }],
  ['fs if-modified-since', 'GET', '/p/fs/a.txt', { headers: { 'if-modified-since': 'Fri, 02 Jan 2026 03:04:05 GMT' } }],
  ['fs head', 'HEAD', '/p/fs/a.txt'],
  ['fs not a filesystem', 'GET', '/p/fs-bad'],
];

try {
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    for (const [label, method, path, opts = {}] of cases) {
      const init = { method, headers: { ...(opts.headers ?? {}) } };
      if (opts.multipart) {
        const fd = new FormData();
        fd.append('title', 'Hello');
        fd.append('title', 'Again');
        fd.append('doc', new Blob(['file body'], { type: 'text/plain' }), 'notes.txt');
        fd.append('doc', new Blob(['second'], { type: 'application/octet-stream' }), 'two.bin');
        init.body = fd;
      } else if (typeof opts.body === 'function') {
        init.body = opts.body();
        init.duplex = 'half';
      } else if (opts.body !== undefined) init.body = opts.body;
      const res = await fetch(server.url + path, init);
      const text = await res.text();
      // the content length as if the body said "cannot"
      const shorter = Buffer.byteLength(text) - Buffer.byteLength(text.replaceAll('json: unable to ', 'json: cannot '));
      const value = (h) => h === 'set-cookie' ? JSON.stringify(res.headers.getSetCookie()) : h === 'content-length' ? String(Number(res.headers.get(h)) - shorter) : res.headers.get(h);
      const shown = headers.filter((h) => res.headers.get(h) !== null).map((h) => `${h}=${value(h)}`);
      console.log(mask(`${label}: ${res.status} [${shown.join('; ')}] ${JSON.stringify(text)}`));
    }
  } finally {
    await server.stop();
  }
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
