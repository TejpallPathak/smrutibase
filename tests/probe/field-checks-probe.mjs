// Probe: record field checks (B12): url and email values and their domain lists, the text field's default limit and
// the primary key checks, the editor field's maxSize and convertURLs, the date field's min and max, the JSON field's
// maxSize, and how each field's options are stored. Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/field-checks-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)?.replace(/"[a-z0-9]{15}"/g, '"<id>"');
const pick = (f, keys) => Object.fromEntries(keys.map((k) => [k, f[k]]));
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response?.data ?? e.message)}`); }
  };

  // ---- 1. field options as stored ----
  console.log('== 1. options');
  await show('only domain with port', async () => (await su.collections.create({ name: 'portdomain', type: 'base', fields: [{ name: 'u', type: 'url', onlyDomains: ['example.com:8080'] }] })).name);
  await show('create checks', async () => {
    const c = await su.collections.create({
      name: 'checks', type: 'base',
      fields: [
        { name: 'url', type: 'url' },
        { name: 'urlOnly', type: 'url', onlyDomains: ['example.com'] },
        { name: 'urlExcept', type: 'url', exceptDomains: ['bad.com'] },
        { name: 'email', type: 'email' },
        { name: 'emailOnly', type: 'email', onlyDomains: ['example.com'] },
        { name: 'emailExcept', type: 'email', exceptDomains: ['bad.com'] },
        { name: 'text', type: 'text' },
        { name: 'textLimits', type: 'text', min: 2, max: 4 },
        { name: 'editor', type: 'editor' },
        { name: 'editorSmall', type: 'editor', maxSize: 10, convertURLs: true },
        { name: 'date', type: 'date' },
        { name: 'dateLimits', type: 'date', min: '2020-01-01 00:00:00.000Z', max: '2020-12-31 12:00:00.000Z' },
        { name: 'json', type: 'json' },
        { name: 'jsonSmall', type: 'json', maxSize: 10 },
      ],
    });
    return c.fields.filter((f) => f.name !== 'id').map((f) => {
      const { id, ...rest } = f;
      return rest;
    });
  });
  for (const [label, field] of [
    ['date min text', { name: 'd', type: 'date', min: 'not a date' }],
    ['date min number', { name: 'd', type: 'date', min: 5 }],
    ['date min short', { name: 'd', type: 'date', min: '2020-01-01' }],
    ['date min RFC3339', { name: 'd', type: 'date', min: '2020-01-01T10:00:00Z' }],
    ['date max before min', { name: 'd', type: 'date', min: '2021-01-01 00:00:00.000Z', max: '2020-01-01 00:00:00.000Z' }],
    ['date min null', { name: 'd', type: 'date', min: null }],
    ['editor maxSize negative', { name: 'e', type: 'editor', maxSize: -1 }],
    ['editor min max', { name: 'e', type: 'editor', min: 3, max: 5 }],
    ['editor convertURLs text', { name: 'e', type: 'editor', convertURLs: 'yes' }],
    ['json maxSize negative', { name: 'j', type: 'json', maxSize: -5 }],
    ['url only and except', { name: 'u', type: 'url', onlyDomains: ['a.com'], exceptDomains: ['b.com'] }],
    ['url bad domain', { name: 'u', type: 'url', onlyDomains: ['not a domain'] }],
    ['email bad domain', { name: 'm', type: 'email', exceptDomains: ['-x.com'] }],
  ]) {
    await show(`option ${label}`, async () => {
      const c = await su.collections.create({ name: 'opt' + Math.random().toString(36).slice(2, 8), type: 'base', fields: [field] });
      const f = c.fields.find((x) => x.name === field.name);
      await su.collections.delete(c.id);
      const { id, ...rest } = f;
      return rest;
    });
  }

  // ---- 2. record values ----
  const tryField = async (section, field, values) => {
    console.log(`== ${section}`);
    for (const v of values) {
      await show(`${field} ${JSON.stringify(v).slice(0, 60)}`, async () => {
        const r = await su.collection('checks').create({ [field]: v });
        await su.collection('checks').delete(r.id);
        return r[field];
      });
    }
  };
  await tryField('2. url', 'url', [
    'https://example.com', 'http://a.b/c?d=1#e', 'ftp://example.com/x', 'example.com', 'www.example.com', 'http://localhost',
    'http://localhost:8090/x', 'https://exa mple.com', 'http://example.com:8080/x', '//example.com', 'mailto:a@b.com',
    'https://例え.jp', 'https://xn--r8jz45g.jp', 'http://1.2.3.4', 'http://[::1]/', 'https://a_b.com', 'javascript:alert(1)',
    'http://-a.com', 'https://example', 'HTTPS://EXAMPLE.COM', 'https://user:pw@example.com', 'https://example.com/a b',
    'https://example.com/%zz', 'http://example.com.', 'http://300.1.1.1', 'http://a.b.c.d.e.f.g.com', 'tel:+123',
    'https:example.com', 'https://', 'http://exa\tmple.com', 'https://example.com:99999', ' https://example.com',
  ]);
  await tryField('3. url domains (only)', 'urlOnly', [
    'https://example.com', 'https://EXAMPLE.com', 'https://example.com:443/x', 'https://example.com:8080/x', 'https://sub.example.com',
    'https://user@example.com',
  ]);
  await tryField('4. url domains (except)', 'urlExcept', ['https://bad.com', 'https://BAD.com', 'https://bad.com:80', 'https://good.com']);
  await tryField('5. email', 'email', [
    'a@b.com', '"a b"@x.com', 'a@b', 'a@localhost', 'A@B.COM', 'a.b@sub.example.com', 'a..b@x.com', 'a@x.com.', 'ünicode@x.com',
    'a@ünicode.com', 'a@[1.2.3.4]', 'a+b@x.com', 'a@x_y.com', '.a@x.com', 'a.@x.com', 'a@-x.com', 'a@x', 'Name <a@x.com>', 'a@@x.com',
    'a@x..com', ' a@x.com', 'a@x.com ', 'x'.repeat(65) + '@x.com', 'a@' + 'x'.repeat(250) + '.com', "o'neil@x.com", 'a/b@x.com',
    'a@123.123.123.123', 'a"b@x.com', '"a"@x.com', 'a@x.c', 'a@x.co1',
    '"a.b"@x.com', '"a\\ b"@x.com', '"a\\"b"@x.com', '"a\tb"@x.com', '"a@b"@x.com', '""@x.com', '" a"@x.com', '"a "@x.com',
    '"a"."b"@x.com', '"a".b@x.com', '"\u00e9"@x.com', '"a\r\n b"@x.com', '"a,b"@x.com', '"(a)"@x.com',
  ]);
  await tryField('6. email domains (only)', 'emailOnly', ['a@example.com', 'a@EXAMPLE.com', 'a@sub.example.com', 'a@other.com']);
  await tryField('7. email domains (except)', 'emailExcept', ['a@bad.com', 'a@BAD.COM', 'a@good.com']);
  await tryField('8. text default limit', 'text', ['x'.repeat(5000), 'x'.repeat(5001), '😀'.repeat(5000), '😀'.repeat(5001)]);
  await tryField('9. text limits', 'textLimits', ['a', 'ab', 'abcd', 'abcde', '😀', '😀😀']);
  await tryField('10. editor', 'editor', ['<p>hi</p>', 'x'.repeat(6000)]);
  await tryField('11. editor maxSize', 'editorSmall', ['0123456789', '01234567890', 'ééééé', 'éééééé', '<a href="https://x.com">x</a>']);
  await tryField('12. date limits', 'dateLimits', [
    '2019-12-31 23:59:59.999Z', '2020-01-01 00:00:00.000Z', '2020-06-01 10:00:00.000Z', '2020-12-31 12:00:00.000Z',
    '2020-12-31 12:00:00.001Z', '2021-01-01', '', 'not a date',
  ]);
  await tryField('13. json', 'json', [{ a: 'x'.repeat(10) }, 'x'.repeat(2_000)]);
  await tryField('14. json maxSize', 'jsonSmall', [{ a: 1 }, { a: 12345 }, { a: 123456 }, 'abcdefgh', 'abcdefghi', [1, 2, 3, 4], 1234567890, 12345678901]);

  // ---- 3. primary keys ----
  console.log('== 15. primary keys');
  await show('default id ABC', () => su.collection('checks').create({ id: 'ABCABCABCABCABC' }));
  await show('default id short', () => su.collection('checks').create({ id: 'abc' }));
  await show('default id change', async () => {
    const r = await su.collection('checks').create({ id: 'aaaaaaaaaaaaaaa' });
    try { return await su.collection('checks').update(r.id, { id: 'bbbbbbbbbbbbbbb' }); } finally { await su.collection('checks').delete(r.id); }
  });
  await show('default id same', async () => {
    const r = await su.collection('checks').create({ id: 'ccccccccccccccc' });
    try { return (await su.collection('checks').update(r.id, { id: 'ccccccccccccccc', text: 'x' })).text; } finally { await su.collection('checks').delete(r.id); }
  });
  await show('create loose', async () => {
    const c = await su.collections.create({
      name: 'loose', type: 'base',
      fields: [{ name: 'id', type: 'text', primaryKey: true, system: true, required: true, pattern: '^.+$', min: 1, max: 40, autogeneratePattern: '[a-z0-9]{15}' }],
    });
    return pick(c.fields[0], ['pattern', 'min', 'max']);
  });
  for (const id of ['MixedCase1', 'mixedcase1', 'a/b', 'a\\b', 'a.b', 'con', 'CON', 'nul', 'com1', 'aux1', '..', '.', 'a b', 'a?b', 'a*b', 'a:b', 'a<b', 'a|b', 'a"b', 'normal-id_1']) {
    await show(`loose id ${JSON.stringify(id)}`, async () => (await su.collection('loose').create({ id })).id);
  }
} finally {
  await srv.stop();
}
