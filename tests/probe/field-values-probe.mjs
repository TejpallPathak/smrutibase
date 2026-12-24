// Probe: what a record create stores for odd JSON values in every field type (PocketBase's field setters on the
// request path, B9 step 8), the error when it refuses, and the date field's cases (required, min/max, update, form
// body). Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/field-values-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)?.replace(/"[a-z0-9]{15}"/g, '"<id>"');
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response?.data)}`); }
  };

  // ---- every field type with odd values ----
  const target = await su.collections.create({ name: 'targets', type: 'base', fields: [{ name: 'title', type: 'text' }] });
  for (const id of ['aaaaaaaaaaaaaaa', 'bbbbbbbbbbbbbbb', '555555555555555']) await su.collection('targets').create({ id, title: id[0] });
  await su.collections.create({
    name: 'vals', type: 'base',
    fields: [
      { name: 'text', type: 'text' },
      { name: 'editor', type: 'editor' },
      { name: 'email', type: 'email' },
      { name: 'url', type: 'url' },
      { name: 'number', type: 'number' },
      { name: 'bool', type: 'bool' },
      { name: 'one', type: 'select', values: ['a', 'b', '5', 'true', '1.5'], maxSelect: 1 },
      { name: 'many', type: 'select', values: ['a', 'b', '5', 'true', '1.5'], maxSelect: 5 },
      { name: 'rel', type: 'relation', collectionId: target.id, maxSelect: 1 },
      { name: 'rels', type: 'relation', collectionId: target.id, maxSelect: 5 },
      { name: 'json', type: 'json' },
      { name: 'date', type: 'date' },
      { name: 'geo', type: 'geoPoint' },
    ],
  });
  const inputs = [
    ['object', { a: 1 }],
    ['empty object', {}],
    ['list', ['a', 'b']],
    ['list of one', ['a']],
    ['empty list', []],
    ['nested list', [['a']]],
    ['number 5', 5],
    ['number 1.5', 1.5],
    ['big number', 1e21],
    ['bool true', true],
    ['bool false', false],
    ['null', null],
    ['text Inf', 'Inf'],
    ['text NaN', 'NaN'],
    ['text 0x10', '0x10'],
    ['text 1_000', '1_000'],
    ['text " 5 "', ' 5 '],
    ['empty text', ''],
    ['text with id', 'aaaaaaaaaaaaaaa'],
    ['text t', 't'],
    ['text TRUE', 'TRUE'],
  ];
  for (const f of ['text', 'editor', 'email', 'url', 'number', 'bool', 'one', 'many', 'rel', 'rels', 'json', 'date', 'geo']) {
    for (const [label, value] of inputs) await show(`${f} = ${label}`, async () => (await su.collection('vals').create({ [f]: value }))[f]);
  }

  // ---- date fields: forms of a date, required, min and max, update, form body ----
  await su.collections.create({
    name: 'dates', type: 'base',
    fields: [
      { name: 'when', type: 'date' },
      { name: 'must', type: 'date', required: true },
      { name: 'ranged', type: 'date', min: '2020-01-01 00:00:00.000Z', max: '2030-01-01 00:00:00.000Z' },
    ],
  });
  const pick = (r) => ({ when: r.when, must: r.must, ranged: r.ranged });
  const ok = { must: '2024-01-01 00:00:00.000Z' };
  const cases = [
    ['valid', { when: '2024-01-02 03:04:05.678Z' }],
    ['date only', { when: '2024-01-02' }],
    ['iso with offset', { when: '2024-01-02T03:04:05+02:00' }],
    ['unix text', { when: '1700000000' }],
    ['year 0', { when: '0000-01-01 00:00:00.000Z' }],
    ['month 13', { when: '2024-13-01 00:00:00.000Z' }],
    ['required not a date', { must: 'nope' }],
    ['required empty', { must: '' }],
    ['ranged not a date', { ranged: 'nope' }],
    ['ranged below', { ranged: '2010-01-01' }],
    ['ranged above', { ranged: '2040-01-01' }],
  ];
  for (const [label, body] of cases) await show('date create ' + label, () => su.collection('dates').create({ ...ok, ...body }).then(pick));
  const rec = await su.collection('dates').create({ ...ok, when: '2024-01-02 03:04:05.678Z' });
  await show('date update not a date', () => su.collection('dates').update(rec.id, { when: 'not a date' }).then(pick));
  await show('date update required not a date', () => su.collection('dates').update(rec.id, { must: 'nope' }).then(pick));
  const fd = new FormData();
  fd.append('must', '2024-01-01');
  fd.append('when', 'garbage');
  await show('date form not a date', () => su.collection('dates').create(fd).then(pick));
  await show('date collection options', async () => (await su.collections.getOne('dates')).fields.filter((f) => f.name === 'ranged').map((f) => [f.min, f.max]));
} finally {
  await srv.stop();
}
