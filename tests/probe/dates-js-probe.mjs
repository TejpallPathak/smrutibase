// Dates in a hook and in a record, on both servers: every kind of text that becomes a date, with one character changed at each
// place; layouts that a script gives (a flag's formats, time.format); a time's own unmarshalJSON and unmarshalText; arithmetic;
// what a JavaScript Date looks like as text; date fields with limits, filters and sorting.
// A text that is no date gives the current time in new DateTime(): shown as "now".
// Usage: node tests/probe/dates-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const lines = []
  const line = (...parts) => { lines.push(parts.join(" ")) }
  const T = (fn) => { try { return JSON.stringify(fn()) ?? "undefined" } catch (err) { return "throws " + String(err).replace("unable to", "cannot") } }
  // a date's text, or "now" for the current time
  const D = (...args) => { const d = new DateTime(...args); return Math.abs(d.unix() * 1000 - Date.now()) < 300000 ? "now" : d.string() }
  const flags = (layouts, text) => { const f = new Command({ use: "x" }).flags(); f.time("t", new DateTime("2020-01-01").time(), layouts, ""); f.set("t", text); return f.getTime("t") }
  try { new Function("line", "T", "D", "flags", e.requestInfo().body.code)(line, T, D, flags) } catch (err) { line("stopped: " + err) }
  return e.string(200, lines.join("\n"))
}, $apis.requireSuperuserAuth())
`;

const parts = {
  'a text with one character changed': String.raw`
    const texts = ["2024-02-29 13:04:05.123Z", "2024-02-29", "2024-02-29T13:04:05+05:30", "2024-02-29T13:04:05", "Thu, 29 Feb 2024 13:04:05 -0330", "Thu, 29 Feb 2024 13:04:05 MST", "29 Feb 24 13:04 +0200", "29 Feb 24 13:04 UTC", "Thursday, 29-Feb-24 13:04:05 GMT",
      "2024-02-29 13:04:05.123456789 +0530 IST", "2024-02-29T13:04:05-0700", "2024-02-29 13:04:05Z0700", "2024-02-29 13:04:05", "Thu Feb 29 13:04:05 2024", "Thu Feb 29 13:04:05 CEST 2024", "Thu Feb 29 13:04:05 -0800 2024", "2024-02-29 13:04:05-08:00", "29 Feb 2024",
      "2024-02-29 13:04:05 -07:00", "2024-02-29 13:04:05 -0700", "3:04PM", "Feb 29 13:04:05", "Feb 28 13:04:05.123", "Feb 28 13:04:05.123456", "Feb  8 13:04:05.123456789", "Mon, 01 Jan 2024 00:00:00 GMT+3"]
    for (const t of texts) for (let i = 0; i <= t.length; i++) line(t, "at", i + ":", [t.slice(0, i) + t.slice(i + 1), ...["9", " ", "x"].map((c) => t.slice(0, i) + c + t.slice(i + 1)), t.slice(0, i) + "0" + t.slice(i), t.slice(0, i)].map((s) => T(() => D(s))).join(" "))`,

  'other texts, and values that are none': String.raw`
    for (const s of ["", " ", "0", "1700000000", "1.7e9", "2024", "2024-2-9", "2024-02-30", "2023-02-29", "2024-13-01", "2024-00-10", "2024-01-00", "0000-01-01", "0001-01-01", "9999-12-31 23:59:59.999Z", "10000-01-01", "-2024-01-01", "2024-01-01T24:00:00Z", "2024-01-01T23:60:00Z", "2024-01-01T23:59:60Z", "2024-01-01T1:02:03Z",
      "2024-01-01 01:02:03,5Z", "2024-01-01T01:02:03.Z", "2024-01-01T01:02:03.1234567891Z", "2024-01-01T01:02:03+24:00", "2024-01-01T01:02:03+23:59", "2024-01-01T01:02:03+00:60", "2024-01-01t01:02:03z", "2024-01-01 01:02Z", "2024-01-01T01:02", "2024/01/01", "01/02/2024", "1 Jan 2024", "01 January 2024", "01 jan 2024", "01 JAN 2024",
      "Tue, 01 Jan 2024 00:00:00 GMT", "Mon, 1 Jan 2024 00:00:00 GMT", "Mon Jan 01 2024 00:00:00 GMT+0530 (India Standard Time)", "12:00AM", "12:00PM", "0:30PM", "13:00PM", "3:04pm", "Jan 1 00:00:00", "Jan  1 00:00:00.000", "2024-01-01 00:00:00 +0000 UTC m=+0.5", "２０２４-01-01", "2024-01-01\n", "\t2024-01-01", "2024-01-01\u0000",
      "2024-01-01 00:00:00 +0530 +0530", "2024-01-01 00:00:00 +0000 GMT+3", "2024-01-01 00:00:00 +0000 GMT-25", ...["GMT+3", "GMT-11", "GMT+23", "GMT-24", "GMT+0", "GMT+x", "+03", "+0345", "ChST", "MeST", "WITA", "ABCD", "ABCDT", "ABCDE", "AB", "utc", "Z"].map((z) => "Mon, 01 Jan 2024 00:00:00 " + z)]) line(JSON.stringify(s) + ":", T(() => D(s)), T(() => D(s, "Asia/Kolkata")))
    for (const v of [0, 1, -1, 1700000000, 1700000000.9, -62135596800, -62135596801, 253402300799, 253402300800, 1e15, 1e19, NaN, Infinity, true, null, undefined, [], [2024], {}, new Set(["2024-01-01"])]) line(String(v) + ":", T(() => D(v)))`,

  'a layout and a time': String.raw`
    const layouts = ["2006-002", "2006-__2", "2006-01-02 002", "2006 Jan 2 __2", "002 2006", "January _2, 2006", "Jan 2 2006", "1/2/06", "01/02/2006", "3:04pm", "3PM", "03:04:05 PM", "03 PM", "15h4m5s", "15:4:5", "15:04Z07", "15:04Z0700", "15:04Z07:00", "15:04Z070000", "15:04Z07:00:00", "15:04-07", "15:04-0700", "15:04-07:00", "15:04-070000",
      "15:04-07:00:00", "15:04 MST", "05.000", "05.00", "05,000", "05.999", "05,999999999", "05 .000", "5.0", "4:05.999999", "_2006", "_2", "__2", "2006-1-2", "Monday Mon", "Mon, Jan", "PM pm", "20060102150405", "2006-01-02T15:04:05.999999999Z07:00", "2006-01-02T15:04:05Z07:00", "x", "", "Jan", "January", "Janet 2006", "Mont 2", "MSTx", "GMT",
      "0106", "010206", "00", "03", "06", "07", "2006 2006", "2 02", "15 3PM", "3 pm 15", "é2006ü"]
    const times = [["2006-01-02T15:04:05.999999999Z07:00", "2024-02-29T13:04:05.120000009+05:30"], ["2006-01-02T15:04:05Z07:00", "2023-12-31T00:00:00-03:30"], ["2006-01-02T15:04:05Z07:00", "0009-03-01T12:59:59Z"], ["2006-01-02T15:04:05-07:00:00", "2024-12-31T23:09:08-00:19:32"], ["2006-01-02 15:04:05 MST", "2024-07-04 07:08:09 GMT+3"], ["2006-01-02 15:04:05 MST", "2024-01-09 00:00:01 QQQ"]].map(([layout, s]) => flags([layout], s))
    for (const l of layouts) for (const t of times) {
      const s = t.format(l)
      const other = [s, " " + s, s + " ", s + "x", s.slice(0, -1), s.slice(1), s.toUpperCase(), s.toLowerCase(), s.replace(/\d/, "9"), s.replace(/\d(?=\D*$)/, "9"), s.replace(/[+-]/, "x"), s.replace(/[+]/, "-"), s.replace(/:/, ""), s.replace(/ /, "  ")]
      line(JSON.stringify(l), JSON.stringify(s) + ":", other.map((v) => T(() => { const r = flags([l], v); return r.string() + (r.nanosecond() ? "" : " whole") }).replace(/^throws .*$/s, "no")).join(" | "))
    }
    for (const s of ["2024-01-02", "x"]) line("two layouts,", s + ":", T(() => flags(["15:04", "2006-01-02"], s).string()))`,

  "a time's own readers": String.raw`
    const texts = ["2024-02-29T13:04:05Z", "2024-02-29T13:04:05+05:30", "2024-02-29T13:04:05.123456789-03:30", "2023-02-29T13:04:05Z", "2024-02-30T13:04:05Z", "2024-13-01T00:00:00Z", "2024-00-01T00:00:00Z", "2024-01-00T00:00:00Z", "2024-1-1T00:00:00Z", "2024-01-01T24:00:00Z", "2024-01-01T0:00:00Z", "2024-01-01T00:60:00Z", "2024-01-01T00:00:60Z",
      "2024-01-01T00:00:00", "2024-01-01T00:00:00,5Z", "2024-01-01T00:00:00.Z", "2024-01-01T00:00:00z", "2024-01-01t00:00:00Z", "2024-01-01 00:00:00Z", "2024-01-01T00:00:00+24:00", "2024-01-01T00:00:00+23:60", "2024-01-01T00:00:00+0530", "2024-01-01T00:00:00Zx", "2024-01-01", "24-01-01T00:00:00Z", "x", "", "é", "\u0001\"\\", "99999-01-01T00:00:00Z", "0000-01-01T00:00:00Z", "2024-01-01T00:00:00.1234567890Z"]
    const start = () => new DateTime("2020-01-01").time()
    for (const s of texts) {
      line("unmarshalJSON", JSON.stringify(s) + ":", T(() => { const t = start(); t.unmarshalJSON(toBytes(JSON.stringify(s))); return t.string() }))
      line("unmarshalText", JSON.stringify(s) + ":", T(() => { const t = start(); t.unmarshalText(toBytes(s)); return t.string() }))
      line("after an error", JSON.stringify(s) + ":", T(() => { const t = start(); try { t.unmarshalText(toBytes(s)) } catch (err) { } return t.string() }))
      line("unmarshal into a DateTime", JSON.stringify(s) + ":", T(() => { const m = new DynamicModel({ d: new DateTime("2020-01-01") }); unmarshal({ d: s }, m); return m.d.string() }))
      line("unmarshal into a time", JSON.stringify(s) + ":", T(() => { const m = new DynamicModel({ d: start() }); unmarshal({ d: s }, m); return m.d.string() }))
    }
    for (const s of ["null", "5", "true", "[]", "{}", "\"x", "\"2024-01-01T00:00:00Z", "", "\"2024-01-01T00:00:00Z\" "]) line("unmarshalJSON of", s + ":", T(() => { const t = start(); t.unmarshalJSON(toBytes(s)); return t.string() }))`,

  'arithmetic': String.raw`
    const dates = ["2024-02-29 00:00:00.000Z", "0001-01-02", "9999-12-31 23:59:59.999Z", "1969-12-31 23:59:59.999Z", "1900-03-01"].map((s) => new DateTime(s))
    for (const a of dates) {
      for (const m of ["unix", "unixMilli", "unixMicro", "unixNano", "weekday", "yearDay", "isoWeek", "isZero", "string", "clock", "date", "nanosecond"]) line(a.string(), m + ":", T(() => a.time()[m]()))
      for (const b of dates) line(a.string(), "and", b.string() + ":", T(() => [a.before(b), a.after(b), a.compare(b), a.equal(b), a.sub(b).string()]))
      for (const [y, m, d] of [[0, 0, 1], [0, 1, 0], [1, 0, 0], [0, 12, 31], [-1, -1, -1], [0, 0, -366], [8000, 0, 0], [0, 1e6, 0], [0, 0, 1.9], ["1", "x", null]]) line(a.string(), "addDate", JSON.stringify([y, m, d]) + ":", T(() => a.addDate(y, m, d).string()))
      for (const n of [1, 1e6, 1e9, 86400e9, -1, 1e18, 9223372036854775807, 0.5]) line(a.string(), "add", n + ":", T(() => a.add(n).string()))
    }`,

  'a JavaScript Date as text': String.raw`
    for (const d of [new Date(0), new Date(1709212345678), new Date(1720083245678), new Date(-62135596800000), new Date(253402300800000), new Date(-1e14), new Date(NaN)]) for (const m of ["toString", "toDateString", "toTimeString", "toUTCString", "toLocaleString", "toLocaleDateString", "toLocaleTimeString", "valueOf", "getTimezoneOffset"]) line(m, T(() => d[m]()))
    line("joined:", T(() => new Date(0) + 1), T(() => "at " + new Date(1709212345678)), T(() => Date.parse(String(new Date(5000)))), T(() => String([new Date(5)])), T(() => { const r = new Record($app.findCollectionByNameOrId("users")); r.set("name", String(new Date(5))); return r.getString("name") }))
    line("the function:", T(() => [Date.prototype.toString.name, Date.prototype.toString.length, Object.keys(Date.prototype).length]))
    for (const s of ["2024-02-29", "2024-02-29T10:00", "2024-02-29 10:00", "Thu, 29 Feb 2024 10:00:00 GMT", "Feb 29 2024", "29 Feb 2024 10:00:00 +0530", "Thu Feb 29 2024 10:00:00 GMT+0530 (IST)", "2024/02/29", "02/29/2024", "2024-02-30", "x", "", "2024", "2024-02", "2024-02-29T10:00:00.123456Z", "2024-02-29T24:00:00Z", "12:00", "Feb 29, 2024 5:00 PM"]) line("Date.parse", JSON.stringify(s) + ":", T(() => Date.parse(s)))`,

  'date fields': String.raw`
    $app.save(new Collection({ type: "base", name: "dates", fields: [{ type: "text", name: "t" }, { type: "date", name: "d" }, { type: "date", name: "limited", min: "2024-01-01 00:00:00.000Z", max: "2024-12-31T23:59:59+05:30" }] }))
    for (const s of ["2024-02-29", "2024-02-29T13:04:05+05:30", "Mon, 01 Jan 2024 00:00:00 GMT+3", "Mon, 01 Jan 2024 00:00:00 GMT-11", "Mon, 01 Jan 2024 00:00:00 GMT", "3:04PM", "Jan  2 15:04:05", "0001-01-01", "0000-01-01", "-1", "x", "", 0, 5, 1.5, -5, true, null, [], ["2024-01-01"], {}, "9999-12-31 23:59:59.999Z", "2024-01-01 00:00:00.9999Z", "2024-01-01 00:00:00.0005Z"])
      for (const f of ["d", "limited"]) line(f, JSON.stringify(s) + ":", T(() => { const r = new Record($app.findCollectionByNameOrId("dates"), { t: JSON.stringify(s) }); r.set(f, s); $app.save(r); const x = $app.findRecordById("dates", r.id); return [r.getString(f), x.getString(f), x.getDateTime(f).string(), x.getInt(f), x.getBool(f), x.getFloat(f), r.getDateTime(f).time().unixMilli()] }))
    line("sorted:", T(() => $app.findRecordsByFilter("dates", "d != ''", "d,t", 0, 0).map((r) => r.getString("t") + "=" + r.getString("d"))))
    for (const f of ["d > '2024-01-01'", "d >= '2024-01-01 00:00:00.000Z'", "d < '2024'", "d = '2024-01-01 03:00:00.000Z'", "d ~ '2024-02'", "d > @now", "d < @yearStart", "d = null", "d > 5"]) line("filter", f + ":", T(() => $app.findRecordsByFilter("dates", f, "t", 0, 0).length))
    for (const s of ["2024-01-01", "Mon, 01 Jan 2024 00:00:00 GMT+3", "x", "", null, "2024-01-01T00:00:00+24:00"]) line("min", JSON.stringify(s) + ":", T(() => { const c = new Collection({ type: "base", name: "lim" + $security.randomStringWithAlphabet(8, "abc"), fields: [{ type: "date", name: "d", min: s, max: "2025-01-01" }] }); $app.save(c); const f = $app.findCollectionByNameOrId(c.id).fields.getByName("d"); return [f.min.string(), f.max.string()] }))`,
};

const dir = mkdtempSync(join(tmpdir(), `dates-js-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = (path, body, token) => fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body), signal: AbortSignal.timeout(60_000) });
  const { token } = await (await post('/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json();
  for (const [name, code] of Object.entries(parts)) {
    const res = await post('/run', { code }, token);
    console.log(`== ${name}${res.status === 200 ? '' : ` (${res.status})`}\n${await res.text()}`);
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
