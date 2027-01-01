// $inflector, PocketBase's text helpers for hooks: names and sentences made from texts of several alphabets, from letters
// that Unicode changes in an odd way, from every kind of JavaScript value, in a migration and as functions of a template. One
// line per case. The words that PocketBase's own tests use are in tests/unit/PocketBase/ToolsTests.cs.
// Usage: node tests/probe/inflector-js-probe.mjs [pb|sb]
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', folder = mkdtempSync(join(tmpdir(), 'inflector-js-')), hooks = join(folder, 'hooks'), migrations = join(folder, 'migrations');
mkdirSync(hooks);
mkdirSync(migrations);
writeFileSync(join(migrations, '1700000000_names.js'), 'migrate((app) => { const s = app.settings(); s.meta.appName = $inflector.camelize("made in a migration"); app.save(s) })');
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => { try { const v = new Function("e", e.request.header.get("x-code"))(e); return e.json(200, v === undefined ? "nothing" : v) } catch (err) { return e.json(200, "threw " + err) } })
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`, `--migrationsDir=${migrations}`] });
const run = async (code) => (await fetch(srv.url + '/run', { method: 'POST', headers: { 'x-code': code } })).text();
// a header takes no other letters than Latin ones
const js = (v) => JSON.stringify(v).replace(/[\u007f-\uffff]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, '0')}`);

const texts = [
  '', ' ', '  leading and trailing  ', 'hello world', 'Hello, World!', 'HELLO WORLD', 'snake_case_text', 'kebab-case-text', 'camelCaseText', 'PascalCaseText', 'myTestDB', 'HTTPServer2Go', 'a1B2c3',
  '___', '--a--b--', 'tab\tand\nline', 'no stop', 'a stop.', 'a question?', 'a call!', 'a colon:', 'an ellipsis…', 'a stop. ', '.', '123 go', '١٢٣ ٤', 'x²y³', 'Ⅷ ⅷ',
  'straße', 'über alles', 'ÄÖÜ äöü', 'Здравей, свят 123', 'ЗДРАВЕЙ', 'щука и ёж', 'їжак', 'Αθήνα Ελλάς', 'ΑΘΉΝΑ', 'ΐ', 'mañana', 'Œuvre', 'œuvre æther', 'Ça va ÿ', 'naïve café', 'Łódź', 'đ', 'İstanbul', 'ıspanak', 'ſecret',
  'ǆ ǅ Ǆ', 'ŉ', 'ﬁn', '日本語 テキスト', '中文 and english', 'עברית', 'हिन्दी', '𐐨𐐩 deseret', '𝒜bc', 'e\u0301 combining', '\u00a0space\u00a0', '\u2003em space\u2003', '\u200bzero', '😀 smile', 'a😀b', 'tail\ud83d', '\ud83dhead', 'nul\u0000byte',
];
const words = [
  'people', 'children', 'men', 'women', 'statuses', 'categories', 'boxes', 'news', 'series', 'movies', 'mice', 'lice', 'oxen', 'oxens', 'taxes taxes', 'quizzes', 'matrices', 'vertices', 'aliases', 'viruses', 'viri', 'cacti',
  'analyses', 'theses', 'parentheses', 'bases', 'buses', 'houses', 'wives', 'wolves', 'moves', 'hives', 'data', 'media', 'criteria', 'tomatoes', 'shoes', 'sea-bass', 'sea bass', 'bass', 'glass', 'menus', 'submenus\n', 'PEOPLE', 'Gate\u017f', 'ca\u212aes', 'us', 's', 'ss', '', 'two words',
  'posts\n', 'line\nposts', 'хлебs',
];
const functions = ['ucFirst', 'sentenize', 'snakecase', 'camelize', 'singularize'];
const values = ['undefined', 'null', 'true', '0', '-1.5', '1e21', 'NaN', '12345678901234567890n', '[]', '["a b", "c"]', '{}', '{ toString: () => "made up" }', '() => 1', '/a b/g', 'Symbol("some text")', 'new Date(0)', 'new Error("bad thing")', 'new Uint8Array([97, 98])', '$app.settings().meta.appName'];

try {
  console.log(`members: ${await run('return [typeof $inflector, Object.keys($inflector), Object.keys($inflector).map((k) => typeof $inflector[k])]')}`);
  const many = async (what, list, code) => JSON.parse(await run(`return ${js(list)}.map((t) => ${code})`)).forEach((v, i) => console.log(`${what} ${js(list[i])}: ${js(v)}`));
  for (const f of functions) await many(f, texts, `$inflector.${f}(t)`);
  for (const delimiter of ['-', '', '_', ' and ', '\u00e9\ud83d']) await many(`slugify ${js(delimiter)}`, texts, `$inflector.slugify(t, ${js(delimiter)})`);
  await many('singularize', words, '$inflector.singularize(t)');
  for (const f of [...functions, 'slugify']) {
    for (const v of values) console.log(`${f}(${v}): ${await run(`return $inflector.${f}(${v}, "-")`)}`);
    console.log(`${f}(): ${await run(`return $inflector.${f}()`)}`);
  }
  for (const v of values) console.log(`slugify("a b", ${v}): ${await run(`return $inflector.slugify("a b", ${v})`)}`);
  console.log(`in a migration: ${await run('return $app.settings().meta.appName')}`);
  const template = (text, data) => run(`return $template.loadString(${js(text)}).render(${data})`);
  await run('$template.addFuncs({ ucFirst: $inflector.ucFirst, slug: $inflector.slugify, one: $inflector.singularize })');
  for (const [text, data] of [['{{ucFirst .}}', '"some <b> text"'], ['{{slug . "-"}}', '"Some text, ü"'], ['{{one .}}', '"people"'], ['{{slug .}}', '"one argument"'], ['{{one .}}', '5'], ['{{. | one | ucFirst}}', '"children"']]) console.log(`template ${text} of ${data}: ${await template(text, data)}`);
} finally {
  await srv.stop();
  rmSync(folder, { recursive: true, force: true });
}
