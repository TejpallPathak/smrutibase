// $template with every template, value and format in the tests of Go's html/template, text/template and fmt
// (tests/lib/go-templates.json, copied by tools/gen-go-std-tests.mjs), rendered with the same data on both servers. Go's
// tests hold the cases that once went wrong there, also the ones a page could have been attacked with, so escaping has to
// be the same byte for byte. Three parts: each template; each value in 41 places of a page (text, attributes, addresses,
// scripts, styles); each format with values of every kind.
// One line for each case: node tests/probe/go-templates-js-probe.mjs [pb|sb]
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { root, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const go = JSON.parse(readFileSync(join(root, 'tests', 'lib', 'go-templates.json'), 'utf8'));

// The data has the names that Go's tests use, with the values that JavaScript can give.
const hooks = String.raw`
routerAdd("POST", "/render", (e) => {
  const body = e.requestInfo().body
  const data = {
    F: false, T: true, C: "<Cincinnati>", G: "<Goodbye>", H: "<Hello>", A: ["<a>", "<b>"], E: [], N: 42, U: null, Z: null, I: 17, W: "&iexcl;<b class=\"foo\">Hello</b>, <textarea>O'World</textarea>!",
    M: { "<foo>": "O'Reilly" }, X: "x", S: "xyz", Y: { a: 1 }, True: true, False: false, U16: 16, FloatZero: 0.5, V0: { j: 777 }, V1: null, SI: [3, 4, 5], SICap: [0, 0], SIEmpty: [], AI: [3, 4, 5], SB: [true, false], SMSI: [{ one: 1, two: 2 }, { eleven: 11, twelve: 12 }],
    MSI: { one: 1, two: 2, three: 3 }, MSIone: { one: 1 }, MSIEmpty: {}, MXI: { one: 1 }, MII: { 1: 1 }, Empty0: null, Empty1: 3, Empty2: "empty2", Empty3: [7, 8], Empty4: { V: "UinEmpty" }, NonEmptyInterface: { X: "x" }, Str: "foozle", PI: 23, PS: "a string", PSI: [21, 22, 23], NIL: null,
    Err: new Error("bad"), Name: "<n>", Foo: "foo", Items: [1, 2], Title: "<t>", span: new DateTime("2024-01-02 03:04:05Z").sub(new DateTime("2024-01-01 00:00:00Z")), big: 1e21, neg: -3, half: 1.5, long: "x".repeat(50), url: "javascript:alert(1)", ok: "https://example.com/?a=b&c=d", list: ["<", [1, "'"], { k: "\"" }], bytes: toBytes("<b>"),
  }
  const out = []
  const render = (text, x) => { try { return $template.loadString(text).render(x) } catch (err) { return "throws " + String(err) } }
  for (const [text, value] of body.cases) out.push(typeof text === "string" ? render(text, data) : text.map((t) => render(t, value)).join("\u241e"))
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

// a value in every place of a page
const places = {
  text: '{{.}}', html: '{{html .}}', attribute: '<a title="{{.}}">', 'attribute, single': "<a title='{{.}}'>", 'attribute, bare': '<a title={{.}}>', 'attribute name': '<a {{.}}="x">', 'a tag': '<{{.}}>', 'an address': '<a href="{{.}}">', 'an address, bare': '<a href={{.}}>', 'part of an address': '<a href="/a/{{.}}?q={{.}}#{{.}}">',
  srcset: '<img srcset="{{.}} 2x">', 'an event': '<a onclick="f({{.}})">', 'an event, text': `<a onclick="f('{{.}}')">`, 'an event, bare': '<a onclick=f({{.}})>', script: '<script>var x = {{.}};</script>', 'script, double': '<script>var x = "{{.}}";</script>', "script, single": "<script>var x = '{{.}}';</script>",
  'script, template': '<script>var x = `{{.}}`;</script>', 'script, in a template': '<script>var x = `a${ {{.}} }b`;</script>', 'script, pattern': '<script>var x = /a{{.}}b/;</script>', 'script, class': '<script>var x = /[{{.}}]/;</script>', 'script, comment': '<script>/* {{.}} */ // {{.}}\n</script>', 'script, module': '<script type="module">{{.}}</script>',
  'json': '<script type="application/ld+json">{"a": {{.}}, "b": "{{.}}"}</script>', 'no script': '<script type="text/template">{{.}}</script>', style: '<style>a { color: {{.}} }</style>', 'style, text': '<style>a { content: "{{.}}" }</style>', 'style, address': '<style>a { background: url({{.}}) }</style>', 'style, address text': `<style>a { background: url('{{.}}') }</style>`,
  'style, comment': '<style>/* {{.}} */</style>', 'style, name': '<style>{{.}} { a: b }</style>', 'a style': '<a style="color: {{.}}">', 'a style, address': '<a style="background: url(\'{{.}}\')">', title: '<title>{{.}}</title>', textarea: '<textarea>{{.}}</textarea>', comment: '<!-- {{.}} -->x', refresh: '<meta http-equiv="refresh" content="0; url={{.}}">',
  'content': '<meta name="description" content="{{.}}">', js: '{{js .}}', 'urlquery': '{{urlquery .}}', 'data': '<a data-href="{{.}}" xlink:href="{{.}}" my:x="{{.}}">',
};

// values of every kind for the formats
const kinds = { int: '7', neg: '-1234567', zero: '0', big: '9007199254740991', float: '3.14159', whole: '1e21', tiny: '-1e-7', text: '"he\\u00e9llo \\u65e5"', empty: '""', quote: '"a`b\\"\\n"', yes: 'true', none: 'null', list: '[1, "a", null, [2.5]]', map: '{ b: 1, a: [true] }', bytes: 'toBytes("a\\u0000\\u00ff")', time: 'new DateTime("2024-01-02 03:04:05Z")', span: 'new DateTime("2024-01-02 03:04:05Z").sub(new DateTime("2024-01-01 00:00:00Z"))' };
// Go shows a date's own fields to a verb for numbers, which nobody has a use for
const skipped = (name, format) => name === 'time' && !/^[^%]*(%([-+ 0]*[\\d.]*[vT%]|[-+# 0]*[\\d.]*[sqxX])[^%]*)*$/.test(format);
const kindHooks = String.raw`
routerAdd("POST", "/formats", (e) => {
  const skipped = ${skipped}
  const values = { ${Object.entries(kinds).map(([k, v]) => `${k}: ${v}`).join(', ')} }, out = []
  for (const format of e.requestInfo().body.formats) {
    const stars = (format.match(/\*/g) || []).length
    for (const name in values) {
      if (skipped(name, format)) continue
      const text = "{{printf .f" + " .n".repeat(stars) + " .v | raw}}"
      try { out.push([format, name, $template.loadString(text).render({ f: format, n: 5, v: values[name] })]) } catch (err) { out.push([format, name, "throws " + String(err)]) }
    }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

const dir = mkdtempSync(join(tmpdir(), `go-templates-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks + kindHooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = async (path, body, token) => {
    const res = await fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body), signal: AbortSignal.timeout(120_000) });
    return { status: res.status, body: await res.json() };
  };
  const token = (await post('/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).body.token;
  const show = (text) => JSON.stringify(String(text));
  // the verb p prints where a list, a map or bytes are in memory, which differs each time (without "0x" for %#p)
  const showFormat = (format, name, text) => show(/p/.test(format) && ['list', 'map', 'bytes'].includes(name) ? text.replace(/(0[xX])?[0-9a-fA-F]{8,}/g, 'ADDRESS') : text);
  const render = async (cases) => {
    const res = await post('/render', { cases }, token);
    if (Array.isArray(res.body)) return res.body;
    if (cases.length === 1) return [`ended with ${res.status} ${JSON.stringify(res.body)}`];
    // one of them ended the whole request: find it
    const half = cases.length >> 1;
    return [...await render(cases.slice(0, half)), ...await render(cases.slice(half))];
  };
  const parts = (list, n) => Array.from({ length: Math.ceil(list.length / n) }, (_, i) => list.slice(i * n, i * n + n));
  for (const group of ['html', 'text'])
    for (const some of parts(go[group], 100)) (await render(some.map((t) => [t]))).forEach((r, i) => console.log(`${group} ${JSON.stringify(some[i])}: ${show(r)}`));
  const names = Object.keys(places);
  for (const some of parts(go.values, 100))
    (await render(some.map((v) => [Object.values(places), v]))).forEach((r, i) => console.log(`value ${JSON.stringify(some[i])}: ${r.split('\u241e').map((x, n) => `${names[n]} ${show(x)}`).join(' | ')}`));
  for (const some of parts(go.formats, 60)) {
    const res = await post('/formats', { formats: some }, token);
    if (!Array.isArray(res.body)) console.log(`formats ${JSON.stringify(some)}: ${res.status} ${JSON.stringify(res.body)}`);
    else res.body.forEach(([format, name, r]) => console.log(`format ${JSON.stringify(format)} ${name}: ${showFormat(format, name, r)}`));
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
