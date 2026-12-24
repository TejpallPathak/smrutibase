// $template in JS hooks (B9 phase 2 step 4, part 7): PocketBase's template registry (loadString, loadFiles, loadFS,
// addFuncs and the "raw" func) on Go's html/template, with its escaping in each context (text, attributes, URLs,
// srcset, JS values, strings, template literals and regexps, CSS values, strings and URLs, comments, RCDATA, meta
// refresh), text/template's actions, builtins and printing, and the parse, escape and execution errors.
// One line per case; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/template-js-probe.mjs pb > pb.txt
//   node tests/probe/template-js-probe.mjs sb > sb.txt
//
// Each case is a function run in a hooks route as (show, fail, W): W is a work folder holding template files. The
// cases share one registry, so the ones that add funcs come last. Masked: the work folder (<W>) and a func's address
// (fmt's %v of a JS function).
//
// Known difference (TASKS B31, D23): goja's === compares the Go values two wrappers hold, so a cached renderer loaded
// twice is === in PocketBase and not in SmrutiBase ("render reuse", the 9th value).
import { mkdtempSync, rmSync, writeFileSync, mkdirSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/tpl", (e) => {
  const info = e.requestInfo().body
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
    if (typeof v === "function") return "function " + v.name + "/" + v.length
    try { return typeof v + " " + JSON.stringify(v) } catch (err) { return typeof v + " (json: " + err + ")" }
  }
  const fail = (err) => "throws " + String(err)
  let out
  try {
    const fn = new Function("show", "fail", "W", "return (" + info.code + ")(show, fail, W)")
    const v = fn(show, fail, info.w)
    out = { value: typeof v === "string" && v.startsWith("=") ? v.slice(1) : show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

// render each template with the data, a line per template: the output or the error
const R = (show, fail, list, data) => list.map((t) => {
  try {
    return $template.loadString(t).render(data)
  } catch (err) {
    return fail(err)
  }
});

const cases = [
  ['types', (show) => [typeof $template, typeof $template.loadString, typeof $template.loadFiles, typeof $template.loadFS, typeof $template.addFuncs, typeof $template.loadString('x').render]],
  ['loadFiles none (uncached)', (show, fail) => { try { return $template.loadFiles() } catch (err) { return fail(err) } }],
  ['text', (show, fail) => R(show, fail, ['Hello {{.name}}!', '{{.name}}{{.name}}', 'a < b > c & {{.amp}}', '<p>{{.name}}</p>', '<!DOCTYPE html><p>{{.name}}</p>', '<!doctype html>{{.amp}}'], { name: `<b>x</b> & 'y' "z" +`, amp: 'a&b' })],
  ['values', (show, fail) => R(show, fail, ['{{.n}}|{{.f}}|{{.big}}|{{.neg}}|{{.b}}|{{.nil}}|{{.missing}}|{{.arr}}|{{.obj}}|{{.nested}}', '{{.}}', '{{.e}}|{{.zero}}|{{.tiny}}|{{.huge}}'], { n: 5, f: 1.5, big: 1e21, neg: -0, b: true, nil: null, arr: [1, 'a', true, null, 2.5], obj: { k: 'v', a: 1 }, nested: { x: [{ y: 1 }] }, e: '', zero: 0, tiny: 1e-7, huge: 123456789012345680000 })],
  ['nil data', (show, fail) => [$template.loadString('[{{.}}][{{.x}}]').render(), $template.loadString('[{{.}}][{{.x}}]').render(null), $template.loadString('[{{.}}]').render(0), $template.loadString('[{{.}}]').render('')]],
  ['attrs', (show, fail) => R(show, fail, ['<a href="{{.u}}" title="{{.t}}">x</a>', "<a href='{{.u}}' title='{{.t}}'>", '<input value={{.t}} name={{.e}}>', '<a href="/p/{{.p}}?q={{.q}}&r={{.q}}#{{.q}}">', '<a href="{{.u2}}">', '<a href="{{.u3}}">', '<a HREF="{{.u3}}" data-src="{{.u}}" xlink:href="{{.u}}">', '<img src="{{.u4}}">'], { u: 'javascript:alert(1)', t: `a "b" 'c' <d> & =e`, e: '', p: 'a b/c?d', q: 'x y&z=1/é#', u2: 'http://x.com/a b?c=d', u3: 'HTTPS://ok/%41%zz', u4: 'mailto:a@b.c' })],
  ['attr names', (show, fail) => R(show, fail, ['<a {{.a}}="x">', '<a {{.b}}="x">', '<a {{.c}}>', '<a {{.d}}="x">', '<a x{{.a}}="1">'], { a: 'title', b: 'onclick', c: 'Href', d: 'data-x' })],
  ['script values', (show, fail) => R(show, fail, ['<script>var x = {{.obj}};</script>', '<script>var a = {{.s}}, b = {{.n}}, c = {{.b}}, d = {{.nil}}, e = {{.arr}};</script>', '<script>f({{.f}}, {{.big}})</script>', '<a onclick="go({{.s}})">', '<script>var x = {{.s}} / 2</script>', '<script type="text/template">{{.s}}</script>', '<script type="application/ld+json">{{.obj}}</script>'], { obj: { a: 1, b: '</script><!-- & \u2028', c: [1, 2.5, true, null], d: { e: 'f' } }, s: 'it\'s "q" <x>', n: 5, b: false, nil: null, arr: ['a', 1], f: 1.5, big: 1e21 })],
  ['script strings', (show, fail) => R(show, fail, ['<script>var s = "{{.s}}";</script>', "<script>var s = '{{.s}}';</script>", '<script>var t = `a{{.s}}b`;</script>', '<script>var t = `a${ {{.n}} }b${ {x: {{.s}} }.x }`;</script>', '<script>var r = /{{.s}}/g;</script>', '<script>var r = /{{.e}}/;</script>', '<a onclick="alert(\'{{.s}}\')">'], { s: 'a"b\'c\n\t</script>\\/$`{}+&<>\u2028 é', n: 3, e: '' })],
  ['script comments', (show, fail) => R(show, fail, ['<script>/* c {{.s}} */ var a = 1; // line {{.s}}\nvar b = {{.s}};</script>', '<script>var a = 1; /* multi\nline */ b()</script>', '<!-- comment {{.s}} --><p>{{.s}}</p>', '<script><!-- x\nvar a = 1 --></script>', '<style>/* c */ p { color: red } // x\n</style>'], { s: 'S' })],
  ['css', (show, fail) => R(show, fail, ['<style>p { color: {{.c}} }</style>', '<p style="color: {{.c}}; width: {{.w}}">', '<style>p { color: {{.bad}} }</style>', '<style>p { color: {{.bad2}} }</style>', '<style>p { font-family: "{{.f}}" }</style>', "<style>p { font-family: '{{.f}}' }</style>", '<style>p { background: url({{.u}}) }</style>', '<style>p { background: url("{{.u}}?x={{.q}}") }</style>', '<style>p { color: {{.esc}} }</style>'], { c: 'red', w: '10px', bad: 'expression(alert(1))', bad2: 'a;b', f: 'Ari"al\n</style>', u: 'javascript:x', q: 'a b', esc: '\\72 ed' })],
  ['srcset meta', (show, fail) => R(show, fail, ['<img srcset="{{.s}}">', '<img srcset="{{.s2}}">', '<img srcset={{.s3}}>', '<meta http-equiv="refresh" content="0; url={{.u}}">', '<meta http-equiv="refresh" content="{{.n}}; URL={{.ok}}">', '<meta name="x" content="{{.u}}">'], { s: 'a.png 1x, javascript:x 2x,  b c.png 3x', s2: '/img?a=b&c=d 100w', s3: 'x.png', u: 'javascript:alert(1)', n: 5, ok: '/next page' })],
  ['rcdata', (show, fail) => R(show, fail, ['<textarea>{{.s}}</textarea>', '<title>{{.s}} {{.h}}</title>', '<TEXTAREA>{{.s}}</TEXTAREA>{{.s}}'], { s: '<b>a</b> & "q"', h: 'x' })],
  ['raw content', (show, fail) => R(show, fail, ['{{raw .h}}|{{.h}}', '<a title="{{raw .h}}">', '<a title={{raw .h}}>', '<textarea>{{raw .h}}</textarea>', '<script>var x = {{raw .h}}</script>', '<a href="{{raw .u}}">', '{{raw 5}}', '{{raw}}'], { h: '<b class="x">bold</b> &amp; <!-- c -->text', u: 'javascript:x' })],
  ['predefined', (show, fail) => R(show, fail, ['{{.s | html}}', '{{html .s}}', '{{.s | urlquery}}', '{{urlquery .s .s}}', '{{.s | html | print}}', '<a title={{.s | html}}>', '<a href="?q={{.s | urlquery}}">', '{{html .s 5}}', '{{js .s}}|{{print .s 5}}|{{println .s}}'], { s: 'a <b> & c?d=e f' })],
  ['printf', (show, fail) => R(show, fail, ['{{printf "%05.2f|%x|%X|%q|%v|%d" .f .n .n .s .arr .n}}', '{{printf "%T %T %T %T %T %T" .n .f .s .arr .obj .b}}', '{{printf "%s %d" .s}}', '{{printf "%z" .n}}', '{{printf "%v %+v %#v" .obj .obj .obj}}', '{{printf "%8.3e|%g|%G|%-5d|%+d" .f .f .tiny .n .n}}', '{{printf "%c %U %o %b" .n .n .n .n}}'], { f: 3.14159, n: 255, s: 'hi"x', arr: [1, 'a'], obj: { b: 2, a: [1] }, b: true, tiny: 1e-9 })],
  ['builtins', (show, fail) => R(show, fail, ['{{len .arr}} {{len .s}} {{len .obj}} {{index .arr 1}} {{index .obj "k"}} {{index .nested "a" 0}} {{slice .s 1 3}} {{slice .arr 1}}', '{{eq .n 5}} {{eq .n 5.0}} {{eq .s "x" "é"}} {{ne .n 4}} {{lt 1 2}} {{le 2 2}} {{gt "b" "a"}} {{ge 1.5 2}}', '{{and 1 0}} {{and 1 2}} {{or 0 ""}} {{or 0 "x"}} {{not true}} {{not 0}} {{and}}', '{{len 5}}', '{{index .arr 10}}', '{{index .n 1}}', '{{slice .s 3 1}}', '{{eq .arr .arr}}', '{{lt .s 1}}', '{{eq .n .f}}'], { arr: [1, 'b', 3], s: 'héllo', obj: { k: 'v', j: 2 }, nested: { a: ['z'] }, n: 5, f: 5.5 })],
  ['control', (show, fail) => R(show, fail, ['{{if .t}}yes{{else if .f}}elif{{else}}no{{end}}', '{{if .f}}yes{{else}}no{{end}}', '{{range .arr}}[{{.}}]{{else}}empty{{end}}', '{{range $i, $v := .arr}}{{$i}}={{$v}};{{end}}', '{{range $k, $v := .obj}}{{$k}}:{{$v}},{{end}}', '{{range .none}}x{{else}}none{{end}}', '{{range 3}}{{.}}{{end}}', '{{range .arr}}{{if eq . 2}}{{break}}{{end}}{{.}}{{end}}', '{{range .arr}}{{if eq . 2}}{{continue}}{{end}}{{.}}{{end}}', '{{with .obj}}{{.a}}{{end}}{{with .none}}x{{else}}w{{end}}', '{{$x := 1}}{{$x = 2}}{{$x}}{{with $y := .obj.a}}{{$y}}{{end}}', '{{define "t"}}<b>{{.}}</b>{{end}}{{template "t" .obj.a}}|{{block "b" .}}{{.obj.a}}{{end}}', '{{- " trim " -}} x {{- 1}}', '{{/* comment */}}a{{- /* c */ -}} b'], { t: 1, f: 0, arr: [1, 2, 3], obj: { b: 2, a: 1 }, none: [] })],
  ['template contexts', (show, fail) => R(show, fail, ['{{define "x"}}<b>{{.}}</b>{{end}}<a title="{{template "x" .v}}">{{template "x" .v}}</a>', '{{define "u"}}{{.}}{{end}}<a href="{{template "u" .v}}">', '{{define "j"}}{{.}}{{end}}<script>var a = {{template "j" .v}};</script>', '{{define "r"}}{{if .}}<a href="{{.}}">{{template "r" false}}</a>{{end}}{{end}}{{template "r" .v}}'], { v: 'a"b<c>' })],
  ['field errors', (show, fail) => R(show, fail, ['{{.n.x}}', '{{.a.b}}', '{{.arr.x}}', '{{.s.x}}', '{{$.n.x}}', '{{.obj.x.y}}', '{{.n 1}}', '{{nil}}', '{{.Missing}}'], { n: 5, arr: [1], s: 'x', obj: {} })],
  ['parse errors', (show, fail) => R(show, fail, ['{{.x', '{{if}}', '{{end}}', '{{foo}}', '{{range}}', '{{if .x}}', 'a\n{{.x | }}', '{{template}}', '{{define "a"}}', '{{$x}}', '{{break}}', '{{else}}', '{{"unterminated}}', '{{3x}}', '{{.x.}}', '{{(1}}'], {})],
  ['escape errors', (show, fail) => R(show, fail, ['<a href="{{.x}}', '<a href="{{.x}}">', '{{if .c}}<a href="{{else}}<b>{{end}}">', '<script>{{if .c}}x{{end}}/foo/</script>', '<script>var a = "{{.x}}</script>', '<a title=x{{.x}}"y">', '<a b"c="d">', "<a b='c>", '<script>var r = /[{{.x}}/</script>', '{{template "missing"}}', '{{define "e"}}{{end}}{{template "e"}}x', '<a href="?{{.x}}{{if .c}}#{{end}}{{.x}}">', '<script>`${ {{.x}} `</script>', '{{range .r}}<a href="{{.}}{{end}}">', '{{range .r}}{{if .}}<b>{{break}}{{end}}{{end}}', '<style>p { color: "{{.x}}\\', '<a onclick="{{.x}}\\"'], { x: 'X', c: true, r: [1] })],
  ['exec errors', (show, fail) => R(show, fail, ['{{template "t" .}}{{define "t"}}{{.x.y}}{{end}}', '{{call .f}}', '{{call .n}}', '{{.f}}', '{{call .f 1}}', '{{printf "%d" (index .arr 5)}}', '{{len .nil}}', '{{index .nil 0}}'], { f: () => 1, n: 1, arr: [1], nil: null })],
  ['render reuse', (show, fail) => {
    const r = $template.loadString('<p>{{.}}</p>')
    const out = [r.render(1), r.render('<'), r.render({ a: 1 }), r.render([1, 2])]
    const bad = $template.loadString('{{.x')
    for (let i = 0; i < 2; i++) { try { bad.render({}) } catch (err) { out.push(fail(err)) } }
    const esc = $template.loadString('<a href="{{.x}}')
    for (let i = 0; i < 2; i++) { try { esc.render({ x: 1 }) } catch (err) { out.push(fail(err)) } }
    out.push($template.loadString('<p>{{.}}</p>') === r, $template.loadString('').render({}), $template.loadString('plain').render())
    return out
  }],
  ['dates', (show, fail) => R(show, fail, ['<script>var d = {{.d}};</script>', '{{.d.Year}} {{.d.Month}} {{.d.UTC.Hour}} {{.d.Unix}}', '{{printf "%T" .d}}', '{{.d.UTC}}', '{{.d.Weekday}} {{printf "%d %v %T %q" .d.Month .d.Month .d.Month .d.Month}} {{eq .d.Month 1}} {{lt .d.Weekday 3}}', '{{.d.Sub .d}} {{printf "%T" (.d.Sub .d)}}', '<script>var m = {{.d.Month}}, w = "{{.d.Weekday}}";</script>'], { d: new Date('2026-01-02T03:04:05.123Z') })],
  ['record', (show, fail) => {
    const r = new Record($app.findCollectionByNameOrId('_superusers'))
    r.set('email', 'a@b.c')
    r.set('id', 'abc123def456ghi')
    return R(show, fail, ['{{.r.Email}}|{{.r.Get "email"}}|{{.r.GetString "email"}}|{{.r.Collection.Name}}|{{printf "%T" .r}}|{{.r.Id}}|{{.r.Verified}}', '<script>var r = {{.r}};</script>', '<a title="{{.r.Email}}" href="mailto:{{.r.Email}}">{{.r.Get "email"}}</a>', '{{.r.Missing}}', '{{.r.Collection.Missing}}', '{{range .list}}{{.Email}},{{end}}'], { r, list: [r, r] })
  }],
  ['unicode', (show, fail) => R(show, fail, ['{{.s}}', '<p title={{.s}}>', '<script>var s = "{{.s}}", v = {{.s}};</script>', '<a href="/{{.s}}">', '<style>p { font-family: "{{.s}}" }</style>'], { s: 'héllo 日本 \u2028 \uFFFE \uFDD0 \u0000 \u{1F600}' })],
  ['loadFiles', (show, fail, W) => {
    const out = []
    out.push($template.loadFiles(W + '/page.html', W + '/layout.html').render({ x: '<x>' }))
    out.push($template.loadFiles(W + '/layout.html', W + '/page.html').render({ x: 1 }))
    out.push($template.loadFiles(W + '/plain.html').render({ x: 'p' }))
    for (const args of [[W + '/missing.html'], [W + '/page.html', W + '/missing.html'], [W + '/bad.html'], [W]]) {
      try { out.push($template.loadFiles(...args).render({})) } catch (err) { out.push(fail(err)) }
    }
    return out
  }],
  ['loadFS', (show, fail, W) => {
    const out = []
    const fsys = $os.dirFS(W)
    for (const p of [['*.html'], ['page.html', 'layout.html'], ['sub/*.html'], ['*/*.html'], ['*.txt'], ['['], ['sub/[a-'], [], ['plain.html', 'nope*']]) {
      try { out.push($template.loadFS(fsys, ...p).render({ x: 'f' })) } catch (err) { out.push(fail(err)) }
    }
    return out
  }],
  ['loadFiles none (cached by loadString(""))', (show, fail) => { try { return $template.loadFiles() } catch (err) { return fail(err) } }],
  ['addFuncs', (show, fail) => {
    const out = []
    const ret = $template.addFuncs({ up: (s) => String(s).toUpperCase(), num: 5 })
    out.push(typeof ret, typeof ret.loadString)
    return out
  }],
  ['funcs after addFuncs', (show, fail) => { try { return $template.loadString('a{{.}}').render(1) } catch (err) { return fail(err) } }],
];

const dir = mkdtempSync(join(tmpdir(), `template-js-probe-${kind}-`));
const work = mkdtempSync(join(tmpdir(), `template-js-work-${kind}-`));
writeFileSync(join(work, 'layout.html'), '{{define "base"}}<html><body>{{block "content" .}}default {{.x}}{{end}}</body></html>{{end}}');
writeFileSync(join(work, 'page.html'), '{{template "base" .}}{{define "content"}}<p>page {{.x}}</p>{{end}}');
writeFileSync(join(work, 'plain.html'), '<p title="{{.x}}">plain</p>\n');
writeFileSync(join(work, 'bad.html'), '{{.x');
writeFileSync(join(work, 'notes.md'), 'x');
mkdirSync(join(work, 'sub'));
writeFileSync(join(work, 'sub', 'a.html'), '<i>{{.x}}</i>');
writeFileSync(join(work, 'sub', 'b.html'), '{{define "b"}}B{{end}}');
writeFileSync(join(dir, 'main.pb.js'), hooks);
const mask = (s) => s
  .replace(/0x[0-9a-f]{6,}/g, '0x<addr>')
  .replaceAll(work.replaceAll('\\', '\\\\\\\\'), '<W>').replaceAll(work.replaceAll('\\', '\\\\'), '<W>').replaceAll(work, '<W>');
try {
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    const su = new PocketBase(server.url);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    for (const [label, fn] of cases) {
      const init = {
        method: 'POST',
        headers: { 'content-type': 'application/json', authorization: su.authStore.token },
        body: JSON.stringify({ code: String(fn).replace(/\bR\(/g, '((show, fail, list, data) => list.map((t) => { try { return $template.loadString(t).render(data) } catch (err) { return fail(err) } }))('), w: work }),
      };
      const res = await fetch(server.url + '/tpl', init);
      const text = await res.text();
      let line;
      try {
        const j = JSON.parse(text);
        line = 'error' in j ? `error ${j.error}` : j.value;
      } catch {
        line = `${res.status} ${text}`;
      }
      console.log(mask(`${label}: ${res.status === 200 ? line : `${res.status} ${text}`}`).replaceAll(server.url, '<url>'));
    }
  } finally {
    await server.stop();
  }
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
