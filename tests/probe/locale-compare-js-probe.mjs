// String.prototype.localeCompare in hooks (B78): PocketBase's engine compares by Unicode's root collation, so a list that a
// hook sorts with a.localeCompare(b) has letters before their capitals, accents beside their letters and digits first.
// Every character up to U+2FFFF against the next one and against three others, 256 in a line; combining marks in every
// order; names, sentences and random texts sorted. Run it with pb and sb and diff the two outputs.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { random } from '../fuzz/lib.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', dir = mkdtempSync(join(tmpdir(), 'locale-compare-'));
writeFileSync(join(dir, 'a.pb.js'), String.raw`
routerAdd("GET", "/blocks/{from}", (e) => {
  const from = parseInt(e.request.pathValue("from")), out = []
  for (let block = from; block < from + 0x1000; block += 256) {
    let line = ""
    for (let c = block; c < block + 256; c++) {
      if (c >= 0xd800 && c <= 0xdfff) continue
      const x = String.fromCodePoint(c), next = String.fromCodePoint(c + 1 === 0xd800 ? 0xe000 : c + 1), of = (a, b) => a.localeCompare(b) + 1
      line += (of(x, next) * 27 + of("m" + x, "mm") * 9 + of(x + "z", "zz") * 3 + of(x, "\u4e2d")).toString(36).padStart(2, "0")
    }
    out.push(block.toString(16) + " " + line)
  }
  return e.string(200, out.join("\n"))
})
routerAdd("POST", "/sort", (e) => e.json(200, e.requestInfo().body.lists.map((list) => Array.from(list).sort((a, b) => a.localeCompare(b)))))
routerAdd("POST", "/pairs", (e) => { const all = e.requestInfo().body.list; return e.string(200, Array.from(all, (a) => Array.from(all, (b) => "<=>"[a.localeCompare(b) + 1]).join("")).join("\n")) })
routerAdd("GET", "/odd", (e) => {
  const run = (f) => { try { return JSON.stringify(f()) } catch (err) { return "throws " + err.name } }
  return e.string(200, [run(() => "a".localeCompare()), run(() => "undefined".localeCompare()), run(() => "null".localeCompare(null)), run(() => "5".localeCompare(5)), run(() => String.prototype.localeCompare.call(null, "a")), run(() => String.prototype.localeCompare.call(5, "5")), run(() => "a".localeCompare("B", "de", { sensitivity: "base" })),
    run(() => "\ud83d".localeCompare("\ufffd")), run(() => "a\u0000b".localeCompare("ab")), run(() => "".localeCompare("")), run(() => "".localeCompare("\u0301")), run(() => "x".repeat(5000).localeCompare("x".repeat(5000) + "\u0301")), run(() => "\u0301".repeat(100).localeCompare("\u0301".repeat(101))), run(() => ("é" + "\u0323".repeat(40)).localeCompare("e")),
    run(() => String.prototype.localeCompare.length), run(() => "a".localeCompare({ toString() { throw new RangeError("x") } })), run(() => "ab".localeCompare("a" + "b".repeat(1)))].join("\n"))
})
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] });
const post = async (path, body) => (await fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) })).text();
try {
  console.log(`=== odd calls\n${await (await fetch(srv.url + '/odd')).text()}`);
  console.log('=== lists');
  const lists = [['Zoe', 'anna', 'Émile', 'émile', 'Emile', 'emily', 'Anna', 'zoe', 'Ángel', 'Angel', 'Öner', 'Oscar', 'ñandú', 'nube'], ['item 10', 'item 9', 'Item 1', 'item1', 'item-1', 'item_1', 'item.1', 'ITEM 1', 'item  1'], ['co-op', 'coop', 'co op', 'CO-OP', 'cooperate', 'co—op', 'coöp'], ['ß', 'ss', 'SS', 'ẞ', 'sz', 'st'], ['Æsir', 'aesir', 'Aesir', 'æsir', 'afar', 'ad'],
    ['Straße', 'Strasse', 'STRASSE', 'Strase'], ['中', '一', '丁', 'あ', 'ア', 'ｱ', 'い', '한', '하', 'ａ', 'a', 'A', 'Ａ'], ['١', '1', '２', '2', '²', '½', '1/2', 'Ⅳ', 'IV', '④', '4'], ['Ω', 'ω', 'Ω', 'α', 'Ж', 'ж', 'я', 'א', 'ا', 'ก'], ['😀', '!', '?', ' ', '\t', '\n', '~', '#', '$', '€', '0', 'a', ''], ['e\u0301', '\u00e9', 'e', '\u00c9', 'E', 'f', 'e\u0323\u0301', 'e\u0301\u0323', '\u1eb9\u0301'], ['ﬁ', 'fi', 'FI', 'ﬀ', 'ff'], ['क्ष', 'क', 'ख', 'ஔ', 'ஒ', 'เก', 'กเ', 'ແກ', 'ก']];
  for (const list of JSON.parse(await post('/sort', { lists }))) console.log(JSON.stringify(list));
  console.log('=== marks in every order, and what they can join');
  const marks = ['\u0301', '\u0308', '\u0323', '\u0327', '\u0338', '\u0345', '\u0653', '\u0c56', '\u0f71', '\u0f72', '\u1ab0', '\u05b0', '\u3099'], bases = ['', 'a', 'E', 'ا', 'л', 'ཀ', '\u0cbf', 'か', 'l·', 'L\u00b7'];
  const all = bases.flatMap((b) => marks.flatMap((x) => [b + x, ...marks.slice(0, 7).map((y) => b + x + y)])).slice(0, 700);
  console.log(await post('/pairs', { list: all.filter((_, i) => i % 4 === 0) })); console.log(await post('/pairs', { list: all.filter((_, i) => i % 4 === 2) }));
  console.log('=== random texts');
  const r = random('collate'), letters = [...'aAbBzZéÉèñöÖßæ0129 -_.,\'"中あア한Ωжا😀', '\u0301', '\u0323', '\u0308', '\u0327', '\u0f71', '\u0f72', '\u0f74', '\u0cc6', '\u0cd5', '\u0cc2', '\u1025', '\u102e', 'ー', 'ﾞ', 'ｶ', '\u0e40', '\u0e01'];
  const text = () => Array.from({ length: r.int(6) }, () => (r.chance(0.15) ? String.fromCodePoint(r.pick([r.int(0x3000), r.int(0xd800), 0xe000 + r.int(0x1ff0), 0x10000 + r.int(0x1ffff)])) : r.pick(letters))).join('');
  const texts = Array.from({ length: 300 }, () => Array.from({ length: 20 }, text));
  for (const list of JSON.parse(await post('/sort', { lists: texts }))) console.log(JSON.stringify(list));
  console.log('=== every character');
  const at = Array.from({ length: 0x30 }, (_, i) => i * 0x1000), out = [];
  await Promise.all(Array.from({ length: 6 }, async () => { for (let i; (i = at.shift()) !== undefined;) out[i / 0x1000] = await (await fetch(`${srv.url}/blocks/${i}`)).text(); }));
  console.log(out.join('\n'));
} finally { await srv.stop(); rmSync(dir, { recursive: true, force: true }); }
