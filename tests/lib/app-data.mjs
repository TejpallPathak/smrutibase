// An app with every kind of collection, field, rule and setting, filled through the API of a running PocketBase
// (0.23 or newer) as an app's own requests do. The tests of PocketBase's data use it (pocketbase-data-probe.mjs), and
// tools/gen-pocketbase-backups.mjs for the stored backups of older versions.
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from './logs.mjs';

export const userPassword = 'probe-12345';

const field = (name, type, more = {}) => ({ name, type, ...more });
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAoAAAAKCAIAAAACUFjqAAAAEklEQVR4nGP4z8CABzGMSjNgCRYAt8pjnQuW8k0AAAAASUVORK5CYII=', 'base64');

/** Fills the server. `su` is an SDK client that is signed in as superuser. */
export async function fillApp(su) {
  const url = su.baseURL;
  const tags = await su.collections.create({
    name: 'tags', type: 'base', listRule: '', viewRule: '', fields: [field('name', 'text', { required: true, presentable: true })],
    indexes: ["CREATE UNIQUE INDEX `idx_tags_name` ON `tags` (`name` COLLATE NOCASE) WHERE `name` != ''"],
  });
  const docs = {
    name: 'docs', type: 'base', listRule: '', viewRule: '', createRule: '@request.auth.id != ""', updateRule: '@request.auth.id != ""', deleteRule: null,
    indexes: ['CREATE INDEX `idx_docs_t` ON `docs` (`t`, `n` DESC)'],
    fields: [
      field('t', 'text', { max: 5000 }), field('auto', 'text', { autogeneratePattern: '[a-z]{8}' }), field('ed', 'editor'),
      field('n', 'number'), field('i', 'number', { onlyInt: true }), field('b', 'bool'), field('em', 'email'), field('u', 'url'), field('d', 'date'),
      field('s1', 'select', { values: ['a', 'b', 'c'], maxSelect: 1 }), field('s2', 'select', { values: ['a', 'b', 'c'], maxSelect: 3 }),
      field('f1', 'file', { maxSelect: 1, thumbs: ['20x20'] }), field('f2', 'file', { maxSelect: 5, protected: true }),
      field('r1', 'relation', { collectionId: tags.id, maxSelect: 1 }), field('r2', 'relation', { collectionId: tags.id, maxSelect: 9 }),
      field('j', 'json'), field('h', 'text', { hidden: true }), field('pw', 'password'),
      field('created', 'autodate', { onCreate: true }), field('updated', 'autodate', { onCreate: true, onUpdate: true }),
    ],
  };
  // geoPoint fields came with PocketBase 0.27
  const { id: docsId } = await su.collections.create({ ...docs, fields: [...docs.fields, field('g', 'geoPoint')] }).catch(() => su.collections.create(docs));
  const members = await su.collections.create({
    name: 'Members', type: 'auth', listRule: 'id = @request.auth.id', viewRule: 'id = @request.auth.id', createRule: '', updateRule: 'id = @request.auth.id',
    fields: [field('nick', 'text'), field('fav', 'relation', { collectionId: docsId, maxSelect: 9 })],
    passwordAuth: { enabled: true, identityFields: ['email'] }, otp: { enabled: true, duration: 180, length: 6 },
  });
  await su.collections.create({
    name: 'stats', type: 'view', listRule: '', viewRule: '',
    viewQuery: 'SELECT tags.id, tags.name, COUNT(docs.id) as total, SUM(docs.n) as sum FROM tags LEFT JOIN docs ON docs.r1 = tags.id GROUP BY tags.id',
  });
  await su.collections.create({ name: 'docs_view', type: 'view', listRule: '', viewRule: '', viewQuery: 'SELECT id, t, n, j, r2, f1, created FROM docs' });

  const tagIds = [];
  for (const name of ['red', 'Grün', 'blue 😀']) tagIds.push((await su.collection('tags').create({ name })).id);
  const json = [5, -1.5, 0, 'text', '', true, null, [1, 'a', { b: null }], { a: { b: [1.0, 1e21] }, 'ü': '<&>' }, '5', []];
  const records = [];
  for (let i = 0; i < json.length; i++) {
    const form = new FormData();
    const values = {
      t: ['plain', 'ünï 😀 \'"<&>', '', ' spaces ', 'x'.repeat(3000)][i % 5], ed: '<p>Hi <b>x</b></p>', n: [0, 1.5, -3, 1e20, 0.1][i % 5],
      i: i * 1_000_003, b: i % 2 === 0, em: i % 3 ? `a${i}@example.com` : '', u: i % 3 ? 'https://example.com/ä?x=1' : '',
      d: ['2024-02-29 12:30:45.123Z', '', '1999-12-31 23:59:59.999Z'][i % 3], s1: ['a', 'b', ''][i % 3], h: `hidden ${i}`, pw: `secret-${i}-x`,
      j: JSON.stringify(json[i]), g: JSON.stringify({ lon: 10.5 * i, lat: -i }),
    };
    for (const [k, v] of Object.entries(values)) form.append(k, String(v));
    for (const v of [['a'], [], ['c', 'a']][i % 3]) form.append('s2', v);
    if (i % 2) form.append('r1', tagIds[i % 3]);
    for (const v of tagIds.slice(0, i % 4)) form.append('r2', v);
    if (i % 3 !== 1) form.append('f1', new File([png], 'Bild ä.png', { type: 'image/png' }));
    for (let k = 0; k < i % 3; k++) form.append('f2', new File([`file ${i} ${k}`], `n${k}.txt`, { type: 'text/plain' }));
    records.push(await su.collection('docs').create(form));
  }
  await fetch(su.files.getURL(records[0], records[0].f1, { thumb: '20x20' })); // makes the thumb

  const users = [];
  for (const nick of ['u1', 'u2'])
    users.push(await su.collection('Members').create({
      email: `${nick}@example.com`, password: userPassword, passwordConfirm: userPassword, nick, verified: nick === 'u1', emailVisibility: true, fav: [records[0].id, records[1].id],
    }));
  await new PocketBase(url).collection('Members').authWithPassword('u1@example.com', userPassword); // a sign-in origin
  await su.collection('_externalAuths').create({ collectionRef: members.id, recordRef: users[0].id, provider: 'google', providerId: '123' });
  await su.settings.update({
    meta: { appName: 'Möbel & Co', appURL: 'https://example.com', senderName: 'S', senderAddress: 'a@example.com' },
    smtp: { host: 'smtp.example.com', port: 587, username: 'u', password: 'p' }, backups: { cron: '0 3 * * 1', cronMaxKeep: 4 },
    logs: { maxDays: 9, minLevel: 0, logIP: true }, batch: { enabled: true, maxRequests: 20, timeout: 5 },
    trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: false }, rateLimits: { enabled: false, rules: [{ label: '*:auth', maxRequests: 9, duration: 3 }] },
  });
  await logsStored(url, su.authStore.token);
}

/**
 * Indexes that somebody made by hand: PocketBase 0.40 lists them in their collection, or drops them when it has the same
 * one. `db` is the closed server's data.db.
 */
export function addForeignIndexes(db) {
  db.exec("CREATE INDEX ext_docs_n ON docs (n DESC); CREATE UNIQUE INDEX ext_tags ON tags (name COLLATE NOCASE) WHERE name != '';"
    + ' CREATE UNIQUE INDEX ext_email ON Members (email); CREATE INDEX ext_expr ON docs (lower(t), created)');
}
