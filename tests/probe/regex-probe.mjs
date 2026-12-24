// Probe: text field patterns read as Go's regexp reads them (B13). Section 1 sets each pattern on a text field and
// prints the answer (Go's syntax errors); section 2 creates records against patterns and prints which values pass
// (Go's matching: code points, ASCII classes, $ at the end only, case folding, Unicode tables).
// Usage: node tests/probe/regex-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);

  console.log('== 1. patterns');
  const patterns = [
    '(', ')', 'a)', '[', '[a', '[z-a]', 'a**', 'a*+', 'a++', 'a*?', 'a*??', '*a', '+', '?', '{1}', 'a{1001}', 'a{2,1}',
    '(a{1000}){2}', 'a{1,2}{3}', 'a{,5}', 'a{01}', 'a{1', '\\', 'a\\', '\\x', '\\xZZ', '\\x4', '\\x{110000}', '\\x{}', '\\x{41',
    '\\1', '\\8', '\\0', '\\08', '\\C', '\\q', '\\Z', '\\z', '\\A', '\\_', '\\é', '\\pX', '\\p', '\\p{Foo}', '\\p{Greek}',
    '\\p{greek}', '\\p{^Greek}', '\\PL', '\\pl', '\\p{Letter}', '\\p{Uppercase Letter}', '\\p{L', '\\p{Any}', '\\p{Assigned}',
    '\\p{ascii}', '[[:foo:]]', '[[:alpha:]]', '[[:^alpha:]]', '[[:alpha:]', '[a-\\d]', '[\\d-z]', '[\\pZ]', '[\\p{Nope}]',
    '(?P<n>a)', '(?P<>a)', '(?P<n', '(?<n>a)', '(?<1a>a)', '(?<n-x>a)', "(?'n'a)", '(?P=n)', '(?i)abc', '(?i-m:x)', '(?-)',
    '(?i-)', '(?x)', '(?=a)', '(?!a)', '(?<=a)', '(?<!a)', '(?#c)', '(?', '(?i', '\\Qa.b\\E', '\\Qab', 'x{1,1001}', 'a|*',
    '()', '(|)', 'a||b', '[]a]', '[^]a]', '[a-]', '[-a]', '[a-b-c]', '\\8x', 'é+', '😀{2}',
    '('.repeat(1001) + 'a' + ')'.repeat(1001),
  ];
  let n = 0;
  for (const pattern of patterns) {
    try {
      await su.collections.create({ name: 'rx_' + ++n, type: 'base', fields: [{ name: 't', type: 'text', pattern }] });
      console.log(`${JSON.stringify(pattern).slice(0, 60)}: ok`);
    } catch (e) {
      console.log(`${JSON.stringify(pattern).slice(0, 60)}: ${e.status} ${JSON.stringify(e.response?.data?.fields?.['1']?.pattern ?? e.response?.data)}`);
    }
  }

  console.log('== 2. matching');
  const cases = [
    ['^[a-z]+$', ['abc', 'abc\n', 'ABC', 'é', '\nabc']],
    ['^\\d+$', ['123', '١٢٣', '12\n', '１２']],
    ['^\\w+$', ['abc_1', 'café', 'a-b']],
    ['^\\s+$', [' \t', ' ', ' ', '\u000b', '\r\n']],
    ['^[[:space:]]+$', ['\u000b', ' ', ' ']],
    ['\\bfoo\\b', ['a foo b', 'éfooé', '_foo', 'foo']],
    ['\\Bo\\B', ['foo', 'o', 'éoé']],
    ['^.$', ['a', '😀', '\n', 'é', '\r']],
    ['^.{2}$', ['😀😀', 'ab', '😀']],
    ['(?s)^.$', ['\n', '😀']],
    ['(?i)^k$', ['k', 'K', 'K']],
    ['(?i)^s$', ['s', 'S', 'ſ']],
    ['(?i)^ß$', ['ß', 'ẞ', 'SS']],
    ['(?i)^σ$', ['σ', 'Σ', 'ς']],
    ['(?i)^[a-c]+$', ['ABC', 'abc', 'd']],
    ['(?i)^[^k]$', ['k', 'K', 'K', 'x']],
    ['^[^a]$', ['\n', 'b', '😀', 'a']],
    ['^\\p{Greek}+$', ['αβγ', 'abc', 'Ω', 'µ']],
    ['(?i)^\\p{Greek}$', ['µ', 'Ω']],
    ['^\\p{L}+$', ['abc', '日本', '😀', '١']],
    ['^\\pN$', ['5', 'Ⅷ', '½', '٣']],
    ['^\\p{Lu}$', ['A', 'a', 'Ǆ']],
    ['(?i)^\\p{Lu}$', ['a', 'ǆ']],
    ['^\\P{L}+$', ['123', 'a']],
    ['^\\p{Han}$', ['日', 'a']],
    ['^\\p{Assigned}$', ['a', '͸']],
    ['^[[:alpha:]]+$', ['abc', 'é']],
    ['^[[:^digit:]]$', ['5', 'a', '٣']],
    ['^\\x{1F600}$', ['😀', '😃']],
    ['^[\\x{1F600}-\\x{1F64F}]$', ['😀', '😃', 'a', '🙏', '🚀']],
    ['^[^\\x00-\\x7F]+$', ['é', 'a', '😀']],
    ['^\\S+$', ['a b', 'a b']],
    ['(?m)^b$', ['a\nb\nc', 'ab', 'b\n']],
    ['^a$|^b$', ['a', 'b', 'c', 'a\n']],
    ['^a.b$', ['a\nb', 'axb']],
    ['^(?:ab|ac|ad)$', ['ac', 'ae']],
    ['^\\Qa.b\\E$', ['a.b', 'axb']],
    ['^[\\p{Lu}\\d]+$', ['AB12', 'ab']],
    ['^a{2,3}$', ['aa', 'aaaa', 'a']],
    ['^\\x41\\101$', ['AA', 'Aa']],
    ['^a\\z', ['a', 'a\n']],
    ['\\Aa', ['a', 'ba']],
    ['a$', ['ba', 'a\n']],
    ['(?m)a$', ['a\nb', 'ab']],
    ['^[\\s]+$', ['\u000b', '\f']],
    ['^\\v$', ['\u000b']],
    ['^[a-]+$', ['a-a', 'b']],
    ['^\\$\\.\\+$', ['$.+']],
    ['^(a|ab)(c|bcd)(d*)$', ['abcd', 'acd']],
    ['^(?U)a+$', ['aaa']],
    ['^é+$', ['éé', 'é']],
  ];
  let m = 0;
  for (const [pattern, values] of cases) {
    const name = 'rm_' + ++m;
    try {
      await su.collections.create({ name, type: 'base', fields: [{ name: 't', type: 'text', pattern }] });
    } catch (e) {
      console.log(`${JSON.stringify(pattern)}: collection ${e.status} ${JSON.stringify(e.response?.data)}`);
      continue;
    }
    const results = [];
    for (const value of values) {
      try {
        await su.collection(name).create({ t: value });
        results.push(`${JSON.stringify(value)} ok`);
      } catch (e) {
        results.push(`${JSON.stringify(value)} ${e.status} ${e.response?.data?.t?.code ?? JSON.stringify(e.response?.data)}`);
      }
    }
    console.log(`${JSON.stringify(pattern)}: ${results.join('; ')}`);
  }

  // PocketBase's security.RandomStringByRegex walks Go's parse tree: the settings check runs it 10 times, and records
  // get the generated values. Random examples in error texts are masked; generated values are checked by shape.
  console.log('== 3. autogenerate');
  const gens = [
    ['abc', {}], ['^abc', {}], ['abc$', {}], ['\\bx', {}], ['(?:)', {}], ['(', {}], ['[^\\x00-\\x{10FFFF}]', {}],
    ['x{0}', {}], ['a{2}', { max: 1 }], ['(?i)abc', { max: 2 }], ['\\x{1F600}', { max: 1 }], ['[a-z]{5}', { min: 6 }],
    ['(a|b){3}', { pattern: '^[ab]+$' }], ['[a-z]{3}', { pattern: '^[0-9]+$' }], ['.{4}', { pattern: '^[A-Za-z0-9]{4}$' }],
  ];
  let g = 0;
  for (const [autogeneratePattern, opts] of gens) {
    try {
      await su.collections.create({ name: 'rg_' + ++g, type: 'base', fields: [{ name: 't', type: 'text', autogeneratePattern, ...opts }] });
      console.log(`${JSON.stringify(autogeneratePattern)} ${JSON.stringify(opts)}: ok`);
    } catch (e) {
      const err = e.response?.data?.fields?.['1'] ?? e.response?.data;
      console.log(`${JSON.stringify(autogeneratePattern)} ${JSON.stringify(opts)}: ${e.status} ${JSON.stringify(err).replace(/ex\.: \\".*?\\"\./g, 'ex.: <random>.')}`);
    }
  }
  const fixed = { a: 'abc', b: '(?i)abc', c: '\\x{1F600}{2}', d: '[a]{2}(?:b|b)', e: 'é.', f: '[a-c]{3,5}', g: 'x*' };
  await su.collections.create({
    name: 'rgen', type: 'base',
    fields: [{ name: 'id', type: 'text', primaryKey: true, system: true, required: true, min: 15, max: 15, pattern: '^[a-z0-9]+$', autogeneratePattern: 'r[0-9]{14}' },
      ...Object.entries(fixed).map(([name, autogeneratePattern]) => ({ name, type: 'text', autogeneratePattern }))],
  });
  const recs = [];
  for (let i = 0; i < 30; i++) recs.push(await su.collection('rgen').create({}));
  const all = (re, key) => recs.every((r) => re.test(r[key]));
  console.log(`id r+14 digits: ${all(/^r[0-9]{14}$/, 'id')}; a: ${recs[0].a}; b: ${recs[0].b}; c: ${recs[0].c}; d: ${recs[0].d}`);
  console.log(`e é+[A-Za-z0-9]: ${all(/^é[A-Za-z0-9]$/u, 'e')}; f 3-4 of a-c (5 never): ${all(/^[a-c]{3,4}$/, 'f')}; g 0-5 x: ${all(/^x{0,5}$/, 'g')}`);
  const kept = await su.collection('rgen').create({ a: 'given', 'b:autogenerate': 'pre-' });
  console.log(`given value kept: ${kept.a}; modifier: ${kept.b}`);
  const upd = await su.collection('rgen').update(kept.id, { 'c:autogenerate': '', a: '' });
  console.log(`update with the modifier: ${upd.c}; emptied on update stays empty: ${JSON.stringify(upd.a)}`);
} finally {
  await srv.stop();
}
