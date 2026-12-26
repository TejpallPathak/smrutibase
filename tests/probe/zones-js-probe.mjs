// Time zones in a hook (new Timezone, DateTime with a zone, time.in, zone, zoneBounds, isDST), as Go reads its zone files.
// The zones are made here and given to both servers as a ZONEINFO archive and as a folder, so the lines are the same on
// every system: past changes, the rule for the years after the last change (every form of the TZ text), zones without
// changes, and broken files; then JavaScript's own dates in the computer's zone (only a computer with summer time shows
// much there: GitHub's Windows ARM64 machines have US Pacific time). One line per zone and moment; run it with pb and sb and diff the two outputs:
//   node tests/probe/zones-js-probe.mjs pb > pb.txt; node tests/probe/zones-js-probe.mjs sb > sb.txt
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb';
const at = (text) => Date.parse(text) / 1000;

// A TZif file: version 1's block with 32-bit times, then for later versions the 64-bit block and the rule.
function tzif({ types, changes = [], rule = '', version = '2', leap = 0, std = 0, ut = 0 }) {
  const names = [...new Set(types.map((t) => t[2]))], chars = Buffer.from(names.map((n) => n + '\0').join(''), 'latin1');
  const offsetOf = (n) => names.slice(0, names.indexOf(n)).reduce((s, x) => s + x.length + 1, 0);
  const block = (size, list) => {
    const head = Buffer.alloc(44);
    head.write('TZif' + version, 'latin1');
    [ut, std, leap, list.length, types.length, chars.length].forEach((n, i) => head.writeUInt32BE(n, 20 + 4 * i));
    const times = Buffer.alloc(size * list.length);
    list.forEach(([t], i) => (size === 8 ? times.writeBigInt64BE(BigInt(t), 8 * i) : times.writeInt32BE(t, 4 * i)));
    const infos = Buffer.concat(types.map(([offset, dst, name]) => { const b = Buffer.alloc(6); b.writeInt32BE(offset, 0); b[4] = dst; b[5] = offsetOf(name); return b; }));
    return Buffer.concat([head, times, Buffer.from(list.map(([, type]) => type)), infos, chars, Buffer.alloc(leap * (size + 4)), Buffer.alloc(std), Buffer.alloc(ut)]);
  };
  const first = block(4, changes.filter(([t]) => Math.abs(t) < 2 ** 31));
  return version === '\0' ? first : Buffer.concat([first, block(8, changes), Buffer.from('\n' + rule + '\n', 'latin1')]);
}

const cet = [[1050, 0, 'LMT'], [3600, 0, 'CET'], [7200, 1, 'CEST']];
const past = [[at('1892-04-30T23:42:30Z'), 1], [at('2023-03-26T01:00:00Z'), 2], [at('2023-10-29T01:00:00Z'), 1]];
const one = (offset, name, rule) => tzif({ types: [[offset, 0, name]], rule });
const byRule = (rule, std = [-18000, 0, 'EST'], dst = [-14400, 1, 'EDT']) => tzif({ types: [std, dst], changes: [[at('2007-03-11T07:00:00Z'), 1], [at('2007-11-04T06:00:00Z'), 0]], rule });
const zones = {
  'Test/Middle': tzif({ types: cet, changes: past, rule: 'CET-1CEST,M3.5.0,M10.5.0/3' }), 'Test/NoRule': tzif({ types: cet, changes: past }), 'Test/Version1': tzif({ types: cet, changes: past, version: '\0' }),
  'Test/Version3': tzif({ types: cet, changes: past, version: '3', rule: 'CET-1CEST,M3.5.0/-2,M10.5.0/26' }), 'Test/Flags': tzif({ types: cet, changes: past, std: 3, ut: 3, leap: 2, rule: 'CET-1CEST,M3.5.0,M10.5.0/3' }),
  'Test/Fixed': one(19800, 'IST', 'IST-5:30'), 'Test/FixedNoRule': one(12345, 'ODD', ''), 'Test/Digits': one(12600, '+0330', '<+0330>-3:30'), 'Test/Seconds': one(1172, 'AMT', 'AMT-0:19:32'), 'Test/West': one(-12600, 'NST', 'NST3:30'), 'Test/OtherRule': one(3600, 'CET', 'EET-2'),
  'Test/Weeks': byRule('EST5EDT,M3.2.0,M11.1.0'), 'Test/Julian': byRule('EST5EDT,J60,J300'), 'Test/DayOfYear': byRule('EST5EDT,59/1,299/3:30'), 'Test/Negative': byRule('EST5EDT,59/-1,300/25'), 'Test/DefaultRule': byRule('EST5EDT'), 'Test/OwnOffset': byRule('EST5EDT3,M3.2.0,M11.1.0'),
  'Test/South': byRule('AEST-10AEDT,M10.1.0,M4.1.0/3', [36000, 0, 'AEST'], [39600, 1, 'AEDT']), 'Test/WinterTime': byRule('IST-1GMT0,M10.5.0,M3.5.0/1', [3600, 0, 'IST'], [0, 1, 'GMT']), 'Test/AlwaysSummer': byRule('XXX3EDT4,0/0,J365/25', [-10800, 0, 'XXX'], [-14400, 1, 'EDT']),
  'Test/OddDays': byRule('EST5EDT,M2.5.6/24,M12.5.1/167'), 'Test/SignedOffset': byRule('EST+5EDT+4:00:00,M3.2.0/+2,M11.1.0/2:00:00'),
  'Test/OnlySummer': tzif({ types: [[7200, 1, 'SUM'], [3600, 1, 'SOM']], changes: [[at('2020-01-01T00:00:00Z'), 1]] }), 'Test/SummerFirst': tzif({ types: [[7200, 1, 'SUM'], [3600, 0, 'STD']], changes: [[at('2020-01-01T00:00:00Z'), 0], [at('2021-01-01T00:00:00Z'), 1]] }), 'Test/SameTwice': tzif({ types: cet, changes: [[at('2020-01-01T00:00:00Z'), 1], [at('2021-01-01T00:00:00Z'), 1], [at('2022-01-01T00:00:00Z'), 2]] }),
};
for (const [i, rule] of ['EST', '5', 'ES5', 'EST5EDT,', 'EST5EDT,M3', 'EST5EDT,M3.2', 'EST5EDT,M3.2.0', 'EST5EDT,M3.2.0,', 'EST5EDT,M13.2.0,M11.1.0', 'EST5EDT,M3.6.0,M11.1.0', 'EST5EDT,M3.2.7,M11.1.0', 'EST5EDT,M0.2.0,M11.1.0', 'EST5EDT,J0,J300', 'EST5EDT,J366,J300', 'EST5EDT,366,300', 'EST5EDT,X1,300', 'EST5EDT,59/x,300', 'EST5EDT,59/168,300', 'EST5EDT,59,300x', 'EST25', 'EST5:60', 'EST5:00:61', 'EST5:', '<EST5', '<>5', 'EST5EDTx', 'EST5<EDT', ',M3.2.0,M11.1.0', 'EST-24:59:59EDT,1,2', 'EST5EDT 1', 'E1T5', 'EST+-5', 'EST5EDT;M3.2.0,M11.1.0', 'EST5EDT,M003.02.00,M11.1.0', 'EST5EDT,M3.2.0/2:3:4,M11.1.0'].entries()) zones['Rule/' + i] = byRule(rule);
const good = zones['Test/Middle'];
Object.assign(zones, {
  'Broken/Empty': Buffer.alloc(0), 'Broken/Text': Buffer.from('not a zone file'), 'Broken/Version': Buffer.concat([Buffer.from('TZif9'), good.subarray(5)]), 'Broken/NoTypes': tzif({ types: [] }), 'Broken/Type': tzif({ types: cet, changes: [[0, 7]] }),
  'Broken/Name': (() => { const b = Buffer.from(one(3600, 'CET', '')); b[44 + 5] = 99; b[b.length - 2 - 4 - 1] = 99; return b; })(), 'Broken/Count': (() => { const b = Buffer.from(good); b.writeUInt32BE(0x7fffffff, 32); return b; })(), 'Broken/LongRule': Buffer.concat([one(3600, 'CET', ''), Buffer.from('junk')]),
});
for (const n of [4, 20, 43, 44, 60, 100, 150, 180, good.length - 30, good.length - 3, good.length - 1]) zones['Cut/' + n] = good.subarray(0, n);

// Go's zone archive: a zip whose files are stored, found through the central directory.
function zip(entries, method = 0) {
  const locals = [], central = [];
  let offset = 0;
  for (const [name, data] of entries) {
    const l = Buffer.alloc(30), c = Buffer.alloc(46);
    l.write('PK\x03\x04', 'latin1'); l.writeUInt16LE(20, 4); l.writeUInt16LE(method, 8); l.writeUInt32LE(data.length, 18); l.writeUInt32LE(data.length, 22); l.writeUInt16LE(name.length, 26);
    c.write('PK\x01\x02', 'latin1'); c.writeUInt16LE(20, 6); c.writeUInt16LE(method, 10); c.writeUInt32LE(data.length, 20); c.writeUInt32LE(data.length, 24); c.writeUInt16LE(name.length, 28); c.writeUInt32LE(offset, 42);
    locals.push(l, Buffer.from(name), data); central.push(c, Buffer.from(name));
    offset += 30 + name.length + data.length;
  }
  const directory = Buffer.concat(central), end = Buffer.alloc(22);
  end.write('PK\x05\x06', 'latin1'); end.writeUInt16LE(entries.length, 8); end.writeUInt16LE(entries.length, 10); end.writeUInt32LE(directory.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, directory, end]);
}

const work = mkdtempSync(join(tmpdir(), 'zones-js-')), hooks = join(work, 'hooks'), folder = join(work, 'folder');
mkdirSync(hooks);
const few = Object.entries(zones).filter(([n]) => /^Test\/(Middle|Fixed|South)$|^Broken\/(Text|Empty)$/.test(n));
for (const [name, data] of few) { mkdirSync(dirname(join(folder, name)), { recursive: true }); writeFileSync(join(folder, name), data); }
const sources = { archive: join(work, 'zones.zip'), folder, compressed: join(work, 'compressed.zip'), 'not an archive': join(work, 'text.zip'), missing: join(work, 'none.zip') };
writeFileSync(sources.archive, zip(Object.entries(zones)));
writeFileSync(sources.compressed, zip(few, 8));
writeFileSync(sources['not an archive'], 'This is not a zip file, but it is longer than the end record of one.');

writeFileSync(join(hooks, 'zones.pb.js'), String.raw`
routerAdd("POST", "/zones", (e) => {
  const names = e.requestInfo().body.names, out = []
  const instants = ["1800-01-01 00:00:00Z", "1892-04-30 23:42:29Z", "1892-04-30 23:42:30Z", "1969-12-31 23:59:59Z", "2007-03-11 06:59:59Z", "2007-03-11 07:00:00Z", "2020-06-01 12:00:00Z", "2021-06-01 00:00:00Z", "2023-03-26 00:59:59Z", "2023-03-26 01:00:00Z", "2023-10-29 01:00:00Z", "2024-01-01 00:00:00Z", "2024-02-29 12:00:00Z", "2024-03-10 06:59:59Z", "2024-03-10 07:00:00Z", "2024-03-31 01:00:00Z", "2024-07-01 12:00:00Z", "2024-10-26 23:00:00Z", "2024-10-27 01:00:00Z", "2024-11-03 06:00:00Z", "2024-12-31 23:59:59Z", "2038-01-19 03:14:08Z", "2100-02-28 23:00:00Z", "2400-07-01 00:00:00Z"]
  const clocks = ["2023-03-26 02:30:00", "2023-10-29 02:30:00", "2024-03-10 02:30:00", "2024-03-31 02:30:00", "2024-07-01 12:00:00", "2024-10-27 02:30:00", "2024-11-03 01:30:00", "1850-01-01 00:00:00", "2050-12-31 23:59:59"]
  for (const name of names) {
    try {
      const zone = new Timezone(name)
      out.push(name + " is " + zone.string())
      if (zone.string() === "UTC") continue
      for (const text of instants) { const t = new DateTime(text).time().in(zone), [from, to] = t.zoneBounds(); out.push(name + " " + text + " = " + t.string() + " " + t.zone().join("/") + " " + t.isDST() + " " + from.string() + " .. " + to.string()) }
      for (const text of clocks) out.push(name + " clock " + text + " = " + new DateTime(text, name).string())
    } catch (err) { out.push(name + " throws " + err) }
  }
  return e.json(200, out)
})
routerAdd("GET", "/here", (e) => {
  const out = []
  for (const year of [1975, 2001, 2026, 2050]) for (let month = 0; month < 12; month++) {
    const local = new Date(year, month, 1, 12, 30), utc = new Date(Date.UTC(year, month, 1, 12, 30))
    out.push(local.toISOString() + " " + local.getTimezoneOffset() + " " + utc.getDate() + "." + utc.getHours() + ":" + utc.getMinutes() + " " + new Date(year + "-0" + (month % 9 + 1) + "-20T08:00:00").getTime())
  }
  return e.json(200, out)
})`);

const names = [...Object.keys(zones), 'Test/None', '', 'UTC', '../Test/Middle', '/Test/Middle', 'Test\\Middle', 'test/middle', 'Test'];
try {
  const parts = await Promise.all(Object.entries(sources).map(async ([source, path]) => {
    const server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooks], env: { ZONEINFO: path } });
    try {
      const wanted = source === 'archive' ? names : ['Test/Middle', 'Test/Fixed', 'Test/South', 'Broken/Text', 'Broken/Empty', 'Test/None', 'Test', '../Test/Middle'];
      const answer = await (await fetch(server.url + '/zones', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ names: wanted }) })).json();
      if (!Array.isArray(answer)) throw new Error(source + ': ' + JSON.stringify(answer));
      const here = source === 'archive' ? await (await fetch(server.url + '/here')).json() : [];
      return [...answer.map((l) => `${source}: ${l}`), ...here.map((l) => `the computer's zone: ${l}`)];
    } finally { await server.stop(); }
  }));
  for (const lines of parts) for (const l of lines) console.log(l);
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 10 });
}
