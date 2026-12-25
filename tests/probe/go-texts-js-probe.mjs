// The texts that Go's fmt, strconv, time and mime functions read and write, as a hook or a request meets them (TASKS T6):
// $template's printf with every verb and flag, its number and string literals, dates in the formats PocketBase accepts,
// time layouts, durations (a command's flags), and the headers of a form's parts. tools/coverage.mjs showed that no test
// reached most of these. One line per format, layout or header; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/go-texts-js-probe.mjs pb|sb [group,group]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', only = process.argv[3]?.split(',');

// Each group is the body of a function (line, date) that calls line(name, value or function).
const groups = {
  printf: String.raw`
    const values = [42, -7, 0, 65, 128512, 123456789012, 3.14159, -0.5, 1e21, 1e-7, 100.25, "h\u00e9 \"x\"\n", "", true, null, [1, "a", null, 2.5], { b: 1, a: "x" }, date]
    const formats = ["%v", "%+v", "%#v", "%T", "%t", "%b", "%c", "%d", "%o", "%O", "%q", "%x", "%X", "%U", "%e", "%E", "%f", "%F", "%g", "%G", "%s", "%p", "%z", "%w",
      "%5d", "%-5d", "%05d", "%+d", "% d", "%+05d", "%-05d", "%.4d", "%8.4d", "%.0d", "%+.3e", "%08.3f", "%+08.2f", "%-8.2f", "%.0f", "%#.0f", "%#g", "%.3g", "%#.3g", "%+g", "% g", "%012.4g", "%#x", "%#X", "% x", "% #x", "% X", "%+q", "%#q", "%#+q", "%#U", "%8U", "%#o", "%#b",
      "%6.2s", "%-10s", "%.2s", "%.2q", "%10q", "%-10q", "%010s", "%.3x", "%6x", "%06x", "%#6x", "%10v", "%-10v", "%010v", "%#10v", "%.2v", "%t", "%6t", "%-6t", "%5c", "%-5c", "%05c", "%#v", "% v", "%+#v", "%.1f", "%20.10f", "%-20.3e", "%x", "%.2x", "%b", "%.3b"]
    for (const f of formats) line(f, () => values.map((v) => { try { return $template.loadString("{{raw (printf " + JSON.stringify("[" + f + "]") + " .v)}}").render({ v }) } catch (err) { return "throws " + err } }).join(" "))
  `,
  arguments: String.raw`
    for (const f of ["%d", "%d %d", "%d %d %d %d", "%", "%%", "%d%", "%!", "%[2]d %[1]d", "%[3]d %d", "%[4]d", "%[0]d", "%[x]d", "%[1d", "%[]d", "%[1]", "%[2]*[1]d", "%*d", "%-*d", "%.*d", "%.*f", "%.[2]*f", "%[1]*.[2]*[3]f", "%[3]*.[2]*[1]f", "%6.[1]d", "%.[]d", "%-", "%+", "%#", "% ", "%5", "%5.", "%.", "%.d", "%1000000d", "%.1000001d", "%99999999999d", "%\u00e9", "%d\u00e9", "a%[1]db", "%[2]d", "%[1]d %[1]d", "%s %[1]s %s", "%d extra"])
      line(f, () => $template.loadString("{{raw (printf " + JSON.stringify(f) + " .a .b .c)}}").render({ a: 8, b: 3, c: 1.5 }))
    line("%*d negative", () => $template.loadString('{{raw (printf "[%*d]" .a 5)}}').render({ a: -6 }))
    line("%.*f negative", () => $template.loadString('{{raw (printf "[%.*f]" .a 5.5)}}').render({ a: -6 }))
    line("%*d not a number", () => $template.loadString('{{raw (printf "[%*d]" .a 5)}}').render({ a: "x" }))
    line("%*d too wide", () => $template.loadString('{{raw (printf "[%*d]" .a 5)}}').render({ a: 1e7 }))
    line("%*d a float", () => $template.loadString('{{raw (printf "[%*d]" .a 5)}}').render({ a: 6.5 }))
    line("no arguments", () => $template.loadString('{{raw (printf "%d %s")}}|{{raw (print 1 2 "a" "b" 3 nil)}}|{{raw (println "a" 1 true)}}').render({}))
  `,
  quoting: String.raw`
    const texts = ["\u0000\u0007\b\f\n\r\t\u000b\\\"'" + "\u0060", "\u001b\u007f", "\u0080\u0085\u00a0\u00ad", "\u200b\u200e\u2028\u2029\ufeff", "\u{1F600} \u65e5\u672c \u0915\u093f", "e\u0301", "\ud800x", "\ufffd", String.fromCodePoint(0x10ffff, 0xe000), "a\u0060b", "no quotes"]
    for (const t of texts) line(JSON.stringify(t), () => ["%q", "%+q", "%#q", "%#+q", "% x", "%.3q", "%#v", "%8.2q"].map((f) => $template.loadString("{{raw (printf " + JSON.stringify(f) + " .v)}}").render({ v: t })).join(" "))
    for (const c of [0, 7, 10, 34, 39, 92, 65, 127, 128, 160, 233, 8203, 65279, 65533, 55296, 128512, 1114111, 1114112, -1]) line("char " + c, () => ["%q", "%+q", "%#q", "%c", "%U", "%#U", "%x"].map((f) => $template.loadString("{{raw (printf " + JSON.stringify(f) + " .v)}}").render({ v: c })).join(" "))
  `,
  literals: String.raw`
    const q = '"', b = "\\", t = "\u0060"
    const texts = ["0x1F", "0X1f", "0b1011", "0B1", "0o17", "0O7", "017", "0", "00", "08", "1_000", "0x_1F", "1__0", "_1", "1_", "0b12", "0o8", "0xg", "9223372036854775807", "9223372036854775808", "18446744073709551615", "-9223372036854775808", "-9223372036854775809", "+5", "-0", "- 5",
      "1.5", ".5", "5.", "1e3", "1E-3", "1e", "1e+", "1.5e400", "0x1p-2", "0x1.8p1", "0x.8p0", "0X1P+3", "0x1p", "0x1.8", "0x1p-2000", "0x1p2000", "0x1_0p1", "1_0.5", "1e1_0", "0x1.fffffffffffffp1023", "0x1.00000000000001p0", "4.9e-324", "2e-324", "0.1e1", "1i", "1.5i", "1+2i", "1+2", "0x1p1i", "1.2.3", "1a", "0x", "12abc",
      "'a'", "'" + b + "n'", "'" + b + "''", "'\u00e9'", "'ab'", "''", "'" + b + "x41'", "'" + b + "101'", "'" + b + "u00e9'", "'" + b + "U0001F600'", "'" + b + "U00110000'", "'" + b + "ud800'", "'" + b + "400'", "'" + b + "q'", "'a",
      q + "a" + b + "tb" + b + "x41" + b + "u00e9" + b + "U0001F600" + b + "101" + b + "a" + b + "b" + b + "f" + b + "r" + b + "v" + b + b + b + q + q, q + b + "'" + q, q + b + "xZZ" + q, q + b + "u12" + q, q + b + "x4" + q, q + b + "09" + q, q + b + "8" + q, q + b + "xff" + q, q + "open", q + "a\nb" + q, t + "raw " + b + "n " + q + "x" + q + t, t + "open", t + "two\nlines" + t]
    for (const x of texts) line(x, () => { const r = $template.loadString("{{printf " + t + "%T %v" + t + " " + x + " | raw}}"); return r.render({}) })
  `,
  dates: String.raw`
    const texts = ["2024-02-29", "2024-02-29 01:02:03", "2024-02-29 01:02:03.004Z", "2024-02-29 01:02:03.004", "2024-02-29T01:02:03", "2024-02-29T01:02:03Z", "2024-02-29T01:02:03.123456789Z", "2024-02-29T01:02:03+05:30", "2024-02-29T01:02:03-0700", "2024-02-29 01:02:03 +0530 IST", "2024-02-29 01:02:03.5 -0700 MST", "2024-02-29 01:02:03Z0700", "2024-02-29 01:02:03 +05:30",
      "Thu, 29 Feb 2024 01:02:03 GMT", "Thu, 29 Feb 2024 01:02:03 +0530", "29 Feb 24 01:02 UTC", "29 Feb 24 01:02 +0100", "Thursday, 29-Feb-24 01:02:03 PST", "Thu Feb 29 01:02:03 2024", "Thu Feb 29 01:02:03 EST 2024", "Thu Feb 29 01:02:03 -0500 2024", "29 Feb 2024", "Feb 29 01:02:03", "Feb 29 01:02:03.004", "Feb 29 01:02:03.004005", "Feb 29 01:02:03.004005006", "3:04PM", "2024-02-29 01:02:03.004 +0000 UTC m=+0.1", "15:04:05",
      "2023-02-29", "2024-13-01", "2024-00-10", "2024-1-2", "2024-02-29T25:00:00Z", "2024-02-29T01:60:00Z", "2024-02-29T01:02:60Z", "2024-02-29T01:02:03,5Z", "2024-02-29T01:02:03+25:00", "2024-02-29T01:02:03+05:99", "0000-01-01", "0001-01-01 00:00:00Z", "9999-12-31 23:59:59.999Z", "10000-01-01", "-001-01-01", "24-02-29", "2024-02-29 ", " 2024-02-29", "2024-02-29x", "Thu, 29 feb 2024 01:02:03 gmt", "Mon, 29 Feb 2024 01:02:03 GMT", "Thu, 9 Feb 2024 01:02:03 GMT", "29 Feb 69 01:02 UTC", "29 Feb 68 01:02 UTC", "",
      0, 1, -1, 1709168523, 1709168523000, 1.5, 1e12, "1709168523", "1.5", true, null, [], {}, [1], "now", "2024", "202402", "20240229", "2024-060"]
    for (const x of texts) line(JSON.stringify(x), () => { const r = new Record(new Collection({ name: "x", fields: [{ name: "d", type: "date" }] })); r.set("d", x); const d = new DateTime(x), now = Math.abs(d.unix() - Date.now() / 1000) < 60; return [now ? "now" : String(d), now ? "now" : d.unix(), r.getString("d")] })
  `,
  layouts: String.raw`
    const zone = new DateTime("2024-02-09 15:04:05.006Z").time(), early = new DateTime("2009-12-31 00:00:09Z").time()
    for (const l of ["2006-01-02T15:04:05.999999999Z07:00", "Mon Jan _2 15:04:05 2006", "Monday, 02-Jan-06 15:04:05 MST", "3:04PM", "03:04:05 pm", "3:4:5", "Jan 2 06", "January 02 2006", "1/2/06", "01/_2/2006", "002", "__2", "2006 002 __2", ".000", ".000000", ",000", ",999", ".999", ".000000000", "05.00", "05,00", "05.9", "15h", "Z0700", "Z07:00", "Z07", "Z070000", "Z07:00:00", "-0700", "-07:00", "-07", "-070000", "-07:00:00", "MST", "Mon", "Monday", "Janet", "Monet", "Jan2", "_2006", "_20", "2006x", "06", "PM", "pm", "Pm", "0", "00", "20", "200", "text only", "", "2", "02", "1", "01", "15", "04", "05", "2006-01-02T15:04:05Z0700 MST -07 PM"])
      line(JSON.stringify(l), () => [zone.format(l), early.format(l), zone.appendFormat([], l).length])
    const t = zone
    line("parts", () => [t.year(), Number(t.month()), t.day(), t.hour(), t.minute(), t.second(), t.nanosecond(), t.yearDay(), Number(t.weekday()), t.isoWeek(), t.date(), t.clock(), t.unix(), t.unixMilli(), t.unixMicro(), t.unixNano(), t.isZero(), t.isDST()])
    line("arithmetic", () => [t.add(1), t.add(-1e9), t.addDate(0, 1, 30), t.addDate(-1, -2, -9), t.truncate(6e10), t.round(6e10), t.truncate(0), t.sub(early), early.sub(t)].map(String))
    line("compare", () => [t.before(early), t.after(early), t.equal(t.utc()), t.compare(early), early.compare(t), t.compare(t)])
    line("bounds", () => t.zoneBounds().map(String))
    line("zone", () => [t.zone(), String(t.location()), t.utc().zone()])
    line("marshal", () => [toString(t.marshalJSON()), toString(t.marshalText()), t.marshalBinary(), t.gobEncode(), t.goString()])
    line("year days", () => ["2023-01-01", "2023-02-28", "2023-03-01", "2023-12-31", "2024-02-29", "2024-03-01", "2024-12-31", "1900-03-01", "2000-03-01"].map((d) => new DateTime(d).time().yearDay()))
    line("weeks", () => ["2021-01-03", "2021-01-04", "2020-12-31", "2024-12-30", "2023-01-01", "2016-01-01"].map((d) => new DateTime(d).time().isoWeek()))
  `,
  durations: String.raw`
    const texts = ["0", "5s", "30s", "1478s", "-5s", "+5s", "-0", "+0", "5.0s", "5.6s", "5.", ".5s", "1.0s", "1.00s", "1.004s", "1.0040s", "100.00100s", "10ns", "11us", "12\u00b5s", "12\u03bcs", "13ms", "14s", "15m", "16h", "3h30m", "10.5s4m", "-2m3.4s", "1h2m3s4ms5us6ns", "39h9m14.425s", "52763797000ns", "0.3333333333333333333h", "9007199254740993ns", "9223372036854775807ns", "9223372036854775.807us", "9223372036s854ms775us807ns", "-9223372036854775808ns", "-9223372036854775.808us", "-2562047h47m16.854775808s", "0.100000000000000000000h", "0.830103483285477580700h",
      "", "3", "-", "s", ".", "-.", ".s", "+.s", "1d", "1 s", "1s ", "9223372036854775810ns", "9223372036854775808ns", "-9223372036854775809ns", "3000000h", "0.9223372036854775808ns1h", "1e3s", "0x1s", "\u0085\u0085", "\uffff", "hello \uffff world", "1H", "1sm", "1s-1m"]
    for (const x of texts) line(JSON.stringify(x), () => { const c = new Command({ use: "x" }); c.flags().duration("d", 0, "u"); c.parseFlags(["--d=" + x]); const d = c.flags().getDuration("d"); return [String(d), Number(d)] })
    for (const n of [0, 1, 999, 1000, 1100, 1e6, 2200000, 1e9, 3.3e9, 6e10, 3.6e12, 9e13 + 1, -1, -1500, 9223372036854775000]) line("of " + n, () => { const t = new DateTime("2024-01-01 00:00:00Z").time(), d = t.add(n).sub(t); return [String(d), d.hours(), d.minutes(), d.seconds(), d.milliseconds(), d.microseconds(), d.nanoseconds(), String(d.abs()), String(d.round(1e6)), String(d.truncate(1e6)), String(d.round(0)), String(d.truncate(-5))] })
  `,
};

// Content-Disposition headers of a part, and Content-Type headers of the request with the same body.
const dispositions = ['form-data; name="title"', 'form-data; name=title', 'FORM-DATA; NAME="title"', 'form-data;name="title"', 'form-data; name="title";', 'form-data; name="title"; ;', 'form-data ; name = "title"', 'form-data; name="ti\\"t\\\\le"', 'form-data; name="ti\\tle"', 'form-data; name="title', 'form-data; name=', 'form-data; name=""', 'form-data', '', ';', 'form-data; =x', 'form-data; name', 'form-data; name="a"; name="b"', 'form-data; name="a"; NAME="a"', 'attachment; name="title"', 'form data; name="title"', 'form-data; name="tïtle"',
  'form-data; name="doc"; filename="a.txt"', 'form-data; name="doc"; filename="C:\\dir\\a.txt"', 'form-data; name="doc"; filename="../../a.txt"', 'form-data; name="doc"; filename="a/b/"', 'form-data; name="doc"; filename=""', 'form-data; name="doc"; filename="."', 'form-data; name="doc"; filename="a b;c.txt"', 'form-data; name="doc"; filename=a b.txt', 'form-data; name="doc"; filename="ä.txt"',
  "form-data; name=\"doc\"; filename*=UTF-8''%e2%82%ac%20rates.txt", "form-data; name=\"doc\"; filename*=utf-8'en'a%20b.txt", "form-data; name=\"doc\"; filename*=iso-8859-1''%e4.txt", "form-data; name=\"doc\"; filename*=us-ascii'en'a%20b.txt", "form-data; name=\"doc\"; filename*=UTF-8''%e2%82", "form-data; name=\"doc\"; filename*=UTF-8''%zz.txt", "form-data; name=\"doc\"; filename*=UTF-8''%4", 'form-data; name="doc"; filename*=x', "form-data; name=\"doc\"; filename=\"plain.txt\"; filename*=UTF-8''ext.txt",
  'form-data; name="doc"; filename*0="a"; filename*1="b.txt"', "form-data; name=\"doc\"; filename*0*=UTF-8''%e2%82%ac; filename*1=\" b\"; filename*2*=%20c.txt", 'form-data; name="doc"; filename*0="a"; filename*2="c"', 'form-data; name="doc"; filename*1="b"', 'form-data; name="doc"; filename*00="a"', "form-data; name*=UTF-8''titl%65", 'form-data; name="title"; x*0=a; x*0=b'];
const types = ['multipart/form-data; boundary=B', 'multipart/form-data; boundary="B"', 'Multipart/Form-Data; Boundary=B', 'multipart/form-data;boundary=B', 'multipart/form-data; boundary=B; charset=utf-8', 'multipart/form-data; charset=utf-8; boundary=B', 'multipart/form-data', 'multipart/form-data; boundary=', 'multipart/form-data; boundary=C', 'multipart/form-data; boundary="B', 'multipart/form-data; boundary=B; boundary=C', 'multipart/mixed; boundary=B', 'multipart/form-data; boundary=B;', 'multipart/form-data; boundary=B ; ', "multipart/form-data; boundary*=UTF-8''B", 'multipart/form-data; boundary*0=B', 'multipart; boundary=B', 'multipart/; boundary=B', 'multipart/form-data, boundary=B'];

const hooks = `
routerAdd("POST", "/run/{group}", (e) => {
  const out = [], date = new DateTime("2024-01-02 03:04:05.006Z").time()
  const line = (name, value) => { let text; try { const v = typeof value === "function" ? value() : value; text = typeof v === "string" ? JSON.stringify(v) : JSON.stringify(v) ?? "undefined" } catch (err) { text = "throws " + err } out.push(name + " -> " + text) }
  const all = { ${Object.entries(groups).map(([name, code]) => `${name}: () => {${code}}`).join(',\n')} }
  all[e.request.pathValue("group")]()
  return e.json(200, out)
})
routerAdd("POST", "/part", (e) => {
  const out = []
  try { const p = e.request.multipartReader().nextPart(); out.push(p.formName(), p.fileName(), p.header) } catch (err) { out.push("throws " + err) }
  return e.json(200, out)
})
routerAdd("POST", "/form", (e) => {
  const out = []
  try { out.push(e.request.formValue("title")) } catch (err) { out.push("throws " + err) }
  try { out.push(e.findUploadedFiles("doc").map((f) => f.originalName)) } catch (err) { out.push("throws " + err) }
  return e.json(200, out)
})
`;

const dir = mkdtempSync(join(tmpdir(), 'go-texts-js-probe-'));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = async (path, type, body) => {
    const res = await fetch(server.url + path, { method: 'POST', headers: { 'content-type': type }, body });
    const text = await res.text();
    try { return [res.status, JSON.parse(text)]; } catch { return [res.status, text]; }
  };
  const long = (text) => (text.length > 1500 ? `${text.slice(0, 1300)}<${text.length}>${text.slice(-150)}` : text);
  for (const name of Object.keys(groups)) {
    if (only && !only.includes(name)) continue;
    const [code, lines] = await post(`/run/${name}`, 'application/json', '{}');
    if (!Array.isArray(lines)) console.log(`${name} answers ${code}`);
    else for (const l of lines) console.log(long(`${name} ${l}`.replaceAll('\n', '\\n').replaceAll('\r', '\\r').replace(/0x[0-9a-f]{8,}/g, '<pointer>')));
  }
  if (!only || only.includes('headers')) {
    const part = (disposition) => `--B\r\nContent-Disposition: ${disposition}\r\n\r\nvalue\r\n--B--\r\n`;
    for (const d of dispositions) for (const path of ['part', 'form']) console.log(`${path} ${d} -> ${JSON.stringify(await post(`/${path}`, 'multipart/form-data; boundary=B', part(d)))}`);
    for (const t of types) for (const path of ['part', 'form']) console.log(`${path}, type ${t} -> ${JSON.stringify(await post(`/${path}`, t, part('form-data; name="title"')))}`);
  }
} finally {
  await server.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit(0);
