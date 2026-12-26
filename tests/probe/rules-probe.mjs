// Probe: filter and rule parity (B4) - relation paths, multi-value all-of/any-of, @collection joins, _via_ back-relations,
// @request.* (auth, body modifiers, :changed, query, headers, context), macros, strftime(), geoDistance(), sort,
// superuser-only filter fields, rule validation messages, logs filters and realtime subscription options.
// Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/rules-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { EventSource } from 'eventsource';
import { startServer } from '../lib/servers.mjs';

globalThis.EventSource = EventSource;
const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)
  ?.replace(/"(?!fixed)[a-z0-9]{15}"/g, '"<id>"')
  .replace(/pbc_\d+/g, '<colid>')
  .replace(/_pb_users_auth_/g, '<colid>')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>');
// Fixed 15-character ids keep the output comparable.
const fid = (s) => ('fixed' + s).padEnd(15, '0').slice(0, 15);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const clients = [];
try {
  const client = () => { const c = new PocketBase(srv.url); c.autoCancellation(false); clients.push(c); return c; };
  const su = client();
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const text = (name, extra = {}) => ({ name, type: 'text', ...extra });
  const rel = (name, collectionId, maxSelect = 1, extra = {}) => ({ name, type: 'relation', collectionId, maxSelect, ...extra });
  const auto = [{ name: 'created', type: 'autodate', onCreate: true }, { name: 'updated', type: 'autodate', onCreate: true, onUpdate: true }];
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  const usersId = (await su.collections.getOne('users')).id;

  const teams = await su.collections.create({ name: 'rteams', type: 'base', ...open, fields: [text('name'), ...auto] });
  const authors = await su.collections.create({
    name: 'rauthors', type: 'base', ...open,
    fields: [text('name'), rel('team', teams.id), { name: 'tags', type: 'select', maxSelect: 3, values: ['a', 'b', 'c'] },
      text('secret', { hidden: true }), rel('owner', usersId), ...auto],
  });
  const posts = await su.collections.create({
    name: 'rposts', type: 'base', ...open,
    fields: [text('title'), rel('author', authors.id), rel('editors', authors.id, 5), { name: 'n', type: 'number' },
      { name: 'meta', type: 'json' }, { name: 'published', type: 'bool' }, ...auto],
  });
  await su.collections.create({
    name: 'rcomments', type: 'base', ...open,
    fields: [rel('post', posts.id), text('body'), { name: 'votes', type: 'number' }, ...auto],
  });
  await su.collections.create({
    name: 'rprofiles', type: 'base', ...open, fields: [rel('user', usersId), text('bio'), ...auto],
    indexes: ['CREATE UNIQUE INDEX `idx_rprofiles_user` ON `rprofiles` (`user`)'],
  });
  await su.collections.create({
    name: 'rmembers', type: 'base', ...open, fields: [rel('user', usersId), rel('team', teams.id), ...auto],
  });

  await su.collection('users').create({ id: fid('alice'), email: 'alice@example.test', password: 'Password-123', passwordConfirm: 'Password-123', name: 'Alice', emailVisibility: false });
  await su.collection('users').create({ id: fid('bob'), email: 'bob@example.test', password: 'Password-123', passwordConfirm: 'Password-123', name: 'Bob', verified: true });
  for (const [id, name] of [['red', 'red'], ['blue', 'blue'], ['green', 'green']]) await su.collection('rteams').create({ id: fid('team' + id), name });
  await su.collection('rauthors').create({ id: fid('auali'), name: 'alice', team: fid('teamred'), tags: ['a', 'b'], secret: 's1', owner: fid('alice') });
  await su.collection('rauthors').create({ id: fid('aubob'), name: 'bob', team: fid('teamblue'), tags: ['a'], secret: 's2', owner: fid('bob') });
  await su.collection('rauthors').create({ id: fid('aucy'), name: 'Cy', team: '', tags: [], secret: '', owner: '' });
  await su.collection('rposts').create({ id: fid('p1'), title: 'first 50% off', author: fid('auali'), editors: [fid('auali'), fid('aubob')], n: 1, meta: { a: { b: 1 }, list: ['x', 'y'] }, published: true });
  await su.collection('rposts').create({ id: fid('p2'), title: 'second_post', author: fid('aubob'), editors: [fid('aubob')], n: 5, meta: { a: { b: 2 } }, published: false });
  await su.collection('rposts').create({ id: fid('p3'), title: 'Third', author: '', editors: [], n: 0, meta: null, published: false });
  await su.collection('rposts').create({ id: fid('p4'), title: '', author: fid('aucy'), editors: [fid('auali')], n: 10, meta: [1, 2], published: true });
  await su.collection('rcomments').create({ id: fid('c1'), post: fid('p1'), body: 'great post', votes: 3 });
  await su.collection('rcomments').create({ id: fid('c2'), post: fid('p1'), body: 'approved', votes: 2 });
  await su.collection('rcomments').create({ id: fid('c3'), post: fid('p2'), body: 'great', votes: 1 });
  await su.collection('rprofiles').create({ id: fid('pralice'), user: fid('alice'), bio: 'hi' });
  await su.collection('rmembers').create({ id: fid('m1'), user: fid('alice'), team: fid('teamred') });
  await su.collection('rmembers').create({ id: fid('m2'), user: fid('bob'), team: fid('teamblue') });

  const alice = client();
  await alice.collection('users').authWithPassword('alice@example.test', 'Password-123');
  const bob = client();
  await bob.collection('users').authWithPassword('bob@example.test', 'Password-123');
  const guest = client();

  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response)}`); }
  };
  const ids = (list) => list.items.map((x) => x.id.replace(/^fixed/, '').replace(/0+$/, '')).join(',') + ` (${list.totalItems})`;
  const listOf = (c, name, filter, sort, extra = {}) => c.collection(name).getList(1, 50, { filter, sort: sort ?? 'id', ...extra }).then(ids);
  const f = (label, filter, sort, c = su, name = 'rposts') => show(label, () => listOf(c, name, filter, sort));

  // ---- relation paths, multi-value all-of vs any-of ----
  await f('rel single', 'author.name = "alice"');
  await f('rel nested', 'author.team.name = "red"');
  await f('rel nested !=', 'author.team.name != "red"');
  await f('multi all-of =', 'editors.name = "alice"');
  await f('multi any-of ?=', 'editors.name ?= "alice"');
  await f('multi all-of !=', 'editors.name != "alice"');
  await f('multi any-of ?!=', 'editors.name ?!= "alice"');
  await f('multi ~', 'editors.name ~ "b"');
  await f('multi ?~', 'editors.name ?~ "b"');
  await f('multi id ?=', `editors.id ?= "${fid('aubob')}"`);
  await f('multi field direct =', `editors = "${fid('aubob')}"`);
  await f('multi field direct ?=', `editors ?= "${fid('aubob')}"`);
  await f('multi field ~', `editors ~ "${fid('aubob')}"`);
  await f('multi :length', 'editors:length = 2');
  await f('multi :length >', 'editors:length > 0');
  await f('select :each', 'author.tags:each = "a"');
  await f('select :each ?=', 'author.tags:each ?= "b"');
  await f('select :length', 'author.tags:length = 1');
  await f('multi vs multi', 'editors.name = editors.name');
  await f('rel = ""', 'author = ""');
  await f('rel != ""', 'author != ""');
  await f('multi = ""', 'editors = ""');
  await f('rel path = null', 'author.name = null');
  await f('number = null', 'n = null');
  await f('number = 0', 'n = 0');
  await f('text = ""', 'title = ""');
  await f('bool', 'published = true');
  await f('bool false', 'published = false');
  await f('like %', 'title ~ "50%"');
  await f('like _', 'title ~ "d_p"');
  await f('like wildcard explicit', 'title ~ "fir%"');
  await f('not like', 'title !~ "o"');
  await f('like column right', 'title ~ author.name');
  await f('case', 'title ~ "THIRD"');
  await f('json path', 'meta.a.b = 1');
  await f('json path >', 'meta.a.b > 0');
  await f('json index', 'meta.list.0 = "x"');
  await f('json index 1', 'meta.list.1 ?= "y"');
  await f('json missing', 'meta.zzz = null');
  await f('json whole null', 'meta = null');
  await f('json :length?', 'meta:length = 2');
  await f('number compare', 'n >= 5 && n < 10');
  await f('or group', '(n = 1 || n = 10) && published = true');
  await f('number vs string', 'n = "5"');
  await f('string vs number', 'title = 5');
  await f('id ?=', `id ?= "${fid('p1')}"`);

  // ---- back-relations ----
  await f('via any', 'rcomments_via_post.body ?~ "great"');
  await f('via all', 'rcomments_via_post.body ~ "great"');
  await f('via all votes >', 'rcomments_via_post.votes > 1');
  await f('via any votes >', 'rcomments_via_post.votes ?> 2');
  await f('via id ?!=', 'rcomments_via_post.id ?!= ""');
  await f('via = ""', 'rcomments_via_post.id = ""');
  await f('via :length', 'rcomments_via_post:length = 2');
  await f('via nested', 'author.rposts_via_author.title ?~ "first"');
  await f('via unique (single)', 'rprofiles_via_user.bio = "hi"', 'id', su, 'users');
  await f('via unique !=', 'rprofiles_via_user.bio != "hi"', 'id', su, 'users');
  await f('via unknown collection', 'nope_via_post.id != ""');
  await f('via non-relation field', 'rcomments_via_body.id != ""');
  await f('via wrong target', 'rmembers_via_team.id != ""');
  await f('via on users from author', 'owner.rprofiles_via_user.bio = "hi"', 'id', su, 'rauthors');

  // ---- @collection ----
  await f('@collection join', '@collection.rteams.name = "red" && @collection.rteams.id = author.team');
  await f('@collection any', '@collection.rteams.name ?= "red"');
  await f('@collection all', '@collection.rteams.name = "red"');
  await f('@collection alias', '@collection.rteams:t.name = "blue" && @collection.rteams:t.id = author.team');
  await f('@collection two aliases', '@collection.rteams:x.name = "red" && @collection.rteams:y.name = "blue"');
  await f('@collection unknown', '@collection.nope.id != ""');
  await f('@collection no field', '@collection.rteams != ""');
  await f('@collection members', `@collection.rmembers.user ?= "${fid('alice')}" && @collection.rmembers.team ?= author.team`);
  await f('@collection users email', '@collection.users.email ?= "bob@example.test"');

  // ---- macros and functions ----
  await f('@now', 'created <= @now');
  await f('@todayStart', 'created >= @todayStart && created <= @todayEnd');
  await f('@yesterday', 'created > @yesterday && created < @tomorrow');
  await f('@year', '@year >= 2025 && @month >= 1 && @day >= 1 && @hour >= 0 && @minute >= 0 && @second >= 0 && @weekday >= 0');
  await f('@monthStart', 'created >= @monthStart && created <= @yearEnd && @yearStart <= @monthEnd');
  await f('unknown macro', 'created > @nope');
  await f('strftime year', "strftime('%Y', created) = strftime('%Y', @now)");
  await f('strftime literal', "strftime('%Y-%m-%d', '2026-01-02 03:04:05.000Z') = '2026-01-02'");
  await f('strftime json', "strftime('%Y', meta.a.b) = null");
  await f('strftime multi', "strftime('%Y', editors.created) = strftime('%Y', @now)");
  await f('strftime multi any', "strftime('%Y', editors.created) ?= strftime('%Y', @now)");
  await f('strftime no args', 'strftime() = 1');
  await f('strftime 11 args', "strftime('%Y',1,2,3,4,5,6,7,8,9,10) = 1");
  await f('strftime bad format arg', 'strftime(1, created) = 1');
  await f('unknown function', 'nope(1) = 1');
  await f('geoDistance literal', 'geoDistance(23.0, 42.0, 23.1, 42.1) < 20');
  await f('geoDistance far', 'geoDistance(0, 0, 0, 90) > 10000');
  await f('geoDistance few args', 'geoDistance(1, 2, 3) < 1');
  await f('geoDistance text arg', "geoDistance('a', 2, 3, 4) < 1");
  await f('function nested depth', 'strftime(strftime(strftime(strftime(1)))) = 1');

  // ---- sort ----
  await f('sort relation', '', 'author.name,-n');
  await f('sort nested relation', '', '-author.team.name,id');
  await f('sort multi path', '', 'editors.name,id');
  await f('sort via', '', '-rcomments_via_post.votes,id');
  await f('sort @rowid', '', '-@rowid');
  await f('sort json', '', 'meta.a.b,id');
  await f('sort @collection', '', '@collection.rteams.name,id');
  await f('sort unknown', '', 'nope');
  await f('sort literal', '', '"x"');
  await f('sort macro', '', '@now');
  await show('sort @random', () => su.collection('rposts').getList(1, 50, { sort: '@random' }).then((l) => l.totalItems));
  await f('sort function', '', "strftime('%Y', created),id");
  await f('sort :length', '', '-editors:length,id');
  await f('sort :lower', '', 'title:lower');

  // ---- errors and limits ----
  await f('unknown field', 'nope = 1');
  await f('bad syntax', 'title ~');
  await f('bad operator', 'title === 1');
  await f('unbalanced', '(title = 1');
  await f('modifier on plain', 'title:length = 1');
  await f('unknown modifier', 'title:nope = 1');
  await f('too many expressions', Array.from({ length: 201 }, (_, i) => `n = ${i}`).join(' || '));
  await f('long filter', 'title = "' + 'x'.repeat(3600) + '"');
  await f('long sort', '', 'x'.repeat(300));
  await f('many sort', '', Array.from({ length: 9 }, () => 'id').join(','));

  // ---- guests/users with superuser-only filter fields and hidden fields ----
  await f('guest @request filter', '@request.auth.id = ""', 'id', guest);
  await f('guest @collection filter', '@collection.rteams.id != ""', 'id', guest);
  await f('guest @request sort', '', '@request.auth.id', guest);
  await f('user @request filter', '@request.auth.id != ""', 'id', alice);
  await f('superuser @request filter', '@request.auth.collectionName = "_superusers"');
  await f('guest hidden field', 'secret = "s1"', 'id', guest, 'rauthors');
  await f('superuser hidden field', 'secret = "s1"', 'id', su, 'rauthors');
  await f('guest hidden via relation', 'author.secret = "s1"', 'id', guest);
  await f('guest hidden sort', '', 'secret', guest, 'rauthors');
  await f('guest email (not visible)', 'email = "alice@example.test"', 'id', guest, 'users');
  await f('guest email via relation', 'owner.email = "alice@example.test"', 'id', guest, 'rauthors');
  await f('guest email visible', 'owner.email = "bob@example.test"', 'id', guest, 'rauthors');

  // ---- rules: list/view/update/delete with @request.* ----
  const coll = (name, rules, fields = [text('title')]) => su.collections.create({ name, type: 'base', fields: [...fields, ...auto], ...rules });
  await coll('rprivate', { listRule: 'owner = @request.auth.id', viewRule: 'owner = @request.auth.id' }, [text('title'), rel('owner', usersId)]);
  await su.collection('rprivate').create({ id: fid('priv1'), title: 'a', owner: fid('alice') });
  await su.collection('rprivate').create({ id: fid('priv2'), title: 'b', owner: fid('bob') });
  await show('owner rule alice', () => listOf(alice, 'rprivate'));
  await show('owner rule guest', () => listOf(guest, 'rprivate'));
  await show('owner rule view other', () => alice.collection('rprivate').getOne(fid('priv2')));

  await coll('rteamrule', { listRule: '@collection.rmembers.user ?= @request.auth.id && @collection.rmembers.team ?= team' }, [text('title'), rel('team', teams.id)]);
  await su.collection('rteamrule').create({ id: fid('tr1'), title: 'red doc', team: fid('teamred') });
  await su.collection('rteamrule').create({ id: fid('tr2'), title: 'blue doc', team: fid('teamblue') });
  await show('@collection rule alice', () => listOf(alice, 'rteamrule'));
  await show('@collection rule bob', () => listOf(bob, 'rteamrule'));
  await show('@collection rule guest', () => listOf(guest, 'rteamrule'));
  await show('@collection rule alice with filter', () => listOf(alice, 'rteamrule', 'title ~ "blue"'));

  await coll('rauthrule', {
    listRule: '@request.auth.verified = true', viewRule: '@request.auth.name = "Alice"',
    createRule: '@request.auth.collectionName = "users" && @request.auth.email ~ "@example.test"',
    updateRule: '@request.auth.rprofiles_via_user.bio ?= "hi"',
  });
  await su.collection('rauthrule').create({ id: fid('ar1'), title: 'x' });
  await show('auth verified alice', () => listOf(alice, 'rauthrule'));
  await show('auth verified bob', () => listOf(bob, 'rauthrule'));
  await show('auth name view alice', () => alice.collection('rauthrule').getOne(fid('ar1')).then((r) => r.id));
  await show('auth name view bob', () => bob.collection('rauthrule').getOne(fid('ar1')).then((r) => r.id));
  await show('auth create alice', () => alice.collection('rauthrule').create({ title: 'y' }).then((r) => r.title));
  await show('auth create guest', () => guest.collection('rauthrule').create({ title: 'y' }));
  await show('auth via update alice', () => alice.collection('rauthrule').update(fid('ar1'), { title: 'z' }).then((r) => r.title));
  await show('auth via update bob', () => bob.collection('rauthrule').update(fid('ar1'), { title: 'z' }));

  await coll('rreq', {
    listRule: '@request.query.k = "1" || @request.headers.x_probe = "yes"', viewRule: '@request.method = "GET" && @request.context = "default"',
  });
  await su.collection('rreq').create({ id: fid('rq1'), title: 'x' });
  await show('query rule miss', () => listOf(guest, 'rreq'));
  await show('query rule hit', () => listOf(guest, 'rreq', '', 'id', { k: '1' }));
  await show('header rule hit', () => listOf(guest, 'rreq', '', 'id', { headers: { 'X-Probe': 'yes' } }));
  await show('method/context view', () => guest.collection('rreq').getOne(fid('rq1')).then((r) => r.id));

  // ---- body modifiers, :changed, normalized body ----
  await coll('rbody', {
    listRule: '', viewRule: '',
    createRule: '@request.body.n:isset = false && @request.body.tags:length < 3 && (@request.body.tags:each ?= "a" || @request.body.tags:length = 0) && @request.body.title:lower != "bad"',
    updateRule: '@request.body.title:changed = false && (@request.body.n:isset = false || @request.body.n < 10)',
    deleteRule: '@request.body.title:isset = false',
  }, [text('title'), { name: 'n', type: 'number' }, { name: 'tags', type: 'select', maxSelect: 3, values: ['a', 'b', 'c'] }]);
  await show('body create ok', () => guest.collection('rbody').create({ id: fid('bd1'), title: 'Good', tags: ['a', 'b'] }).then((r) => r.title));
  await show('body create n set', () => guest.collection('rbody').create({ title: 'x', n: 1 }));
  await show('body create lower bad', () => guest.collection('rbody').create({ title: 'BAD' }));
  await show('body create tags no a', () => guest.collection('rbody').create({ title: 'x', tags: ['b'] }));
  await show('body create tags+ modifier', () => guest.collection('rbody').create({ title: 'x', 'tags+': ['a'] }).then((r) => r.tags));
  await show('body create too many tags', () => guest.collection('rbody').create({ title: 'x', tags: ['a', 'b', 'c'] }));
  await show('changed same title', () => guest.collection('rbody').update(fid('bd1'), { title: 'Good', n: 2 }).then((r) => r.n));
  await show('changed other title', () => guest.collection('rbody').update(fid('bd1'), { title: 'Other' }));
  await show('changed no title', () => guest.collection('rbody').update(fid('bd1'), { n: 3 }).then((r) => r.n));
  await show('n+ normalized pass', () => guest.collection('rbody').update(fid('bd1'), { 'n+': 4 }).then((r) => r.n));
  await show('n+ normalized fail', () => guest.collection('rbody').update(fid('bd1'), { 'n+': 4 }));
  await show('delete rule body', () => guest.collection('rbody').delete(fid('bd1')));

  await coll('rbodyrel', { listRule: '', viewRule: '', createRule: '@request.body.author.name = "alice" && @request.body.author.team.name ?= "red"' }, [text('title'), rel('author', authors.id)]);
  await show('body relation ok', () => guest.collection('rbodyrel').create({ title: 'x', author: fid('auali') }).then((r) => r.title));
  await show('body relation fail', () => guest.collection('rbodyrel').create({ title: 'x', author: fid('aubob') }));
  await show('body relation missing', () => guest.collection('rbodyrel').create({ title: 'x' }));

  await coll('rcreateself', { listRule: '', viewRule: '', createRule: 'title != "bad" && author.name = "alice"' }, [text('title'), rel('author', authors.id)]);
  await show('create rule own fields ok', () => guest.collection('rcreateself').create({ title: 'ok', author: fid('auali') }).then((r) => r.title));
  await show('create rule own fields fail', () => guest.collection('rcreateself').create({ title: 'bad', author: fid('auali') }));
  await show('create rule relation fail', () => guest.collection('rcreateself').create({ title: 'ok', author: fid('aubob') }));
  // A back-relation to the collection itself is valid, but the create rule runs on a stand-in table, so it fails.
  await show('create rule via: save rule', () => su.collections.update('rposts', { createRule: 'rcomments_via_post.id = ""' }).then((c) => c.createRule));
  await show('create rule via on dummy', () => guest.collection('rposts').create({ title: 'x' }));
  await su.collections.update('rposts', { createRule: '' });

  // ---- rule validation messages ----
  const badRule = async (label, rule) => {
    await show(label, () => su.collections.create({ name: 'rbad', type: 'base', fields: [text('title')], listRule: rule }).then((c) => c.listRule));
    await su.collections.delete('rbad').catch(() => {});
  };
  await badRule('rule unknown field', 'nope = 1');
  await badRule('rule incomplete', 'title ~');
  await badRule('rule @collection unknown', '@collection.missing.id = 1');
  await badRule('rule via unknown', 'nope_via_x.id = 1');
  await badRule('rule strftime empty', 'strftime() = 1');
  await badRule('rule geo few args', 'geoDistance(1,2) < 1');
  await badRule('rule bad modifier', 'title:each = 1');
  await badRule('rule body ok', '@request.body.anything:isset = true');
  await badRule('rule changed on unknown', '@request.body.nope:changed = false');
  await badRule('rule auth unknown', '@request.auth.nope = 1');
  await badRule('rule empty parens', '()');
  await badRule('rule empty group and expr', '() && title = 1');
  await badRule('rule comment only', '// nothing');
  await show('rule errors combined', () => su.collections.create({ name: 'rposts', type: 'base', listRule: 'nope = 1', viewRule: 'title ~' }));

  // ---- expand view rule with @request.context ----
  await coll('rexpctx', { listRule: '', viewRule: '@request.context = "expand"' });
  await su.collection('rexpctx').create({ id: fid('ex1'), title: 'ctx' });
  await coll('rexpparent', { listRule: '', viewRule: '' }, [text('title'), rel('child', (await su.collections.getOne('rexpctx')).id)]);
  await su.collection('rexpparent').create({ id: fid('ep1'), title: 'p', child: fid('ex1') });
  await show('expand context', () => guest.collection('rexpparent').getOne(fid('ep1'), { expand: 'child' }).then((r) => r.expand?.child?.title ?? null));
  await show('direct view context', () => guest.collection('rexpctx').getOne(fid('ex1')));

  // ---- logs filters ----
  await show('logs filter', () => su.logs.getList(1, 1, { filter: 'data.status = 999 && level >= 0' }).then((l) => l.totalItems));
  await show('logs sort rowid', () => su.logs.getList(1, 1, { sort: '-@rowid' }).then((l) => typeof l.totalItems));
  await show('logs unknown field', () => su.logs.getList(1, 1, { filter: 'nope = 1' }));
  await show('logs json path', () => su.logs.getList(1, 1, { filter: 'data.auth.x.y:lower = "x"' }).then((l) => l.totalItems));
  await show('logs bad json path', () => su.logs.getList(1, 1, { filter: 'data. = 1' }));
  await show('logs stats filter', () => su.logs.getStats({ filter: 'data.status = 999' }));

  // ---- realtime subscription options ----
  const events = {};
  const sub = async (c, label, topic, opts) => {
    events[label] = [];
    try { await c.collection('rposts').subscribe(topic, (e) => events[label].push(e), opts); console.log(`subscribe ${label}: ok`); }
    catch (e) { console.log(`subscribe ${label}: error ${e.status} ${norm(e.response)}`); }
  };
  const rt = client(); await rt.collection('_superusers').authWithPassword(srv.email, srv.password);
  const rtGuest = client();
  const rtAlice = client(); await rtAlice.collection('users').authWithPassword('alice@example.test', 'Password-123');
  await sub(rt, 'su filter n>5', '*', { filter: 'n > 5' });
  await sub(rt, 'su expand+fields', '*', { expand: 'author.team', fields: 'id,title,expand.author.name,expand.author.expand.team.name' });
  await sub(rtGuest, 'guest @request filter', '*', { filter: '@request.auth.id = ""' });
  await sub(rtGuest, 'guest filter title', '*', { filter: 'title ~ "rt"' });
  await sub(rtGuest, 'guest hidden filter', '*', { filter: 'author.secret = "s1"' });
  await sub(rtAlice, 'alice header filter', '*', { headers: { 'X-Probe': 'yes' }, filter: 'title != ""' });
  await sub(rtAlice, 'alice one record', fid('rt1'));
  await sub(rtAlice, 'alice query rule', '*', { query: { k: 1 } });
  await sleep(300);
  await su.collection('rposts').create({ id: fid('rt1'), title: 'rt one', author: fid('auali'), n: 7 });
  await su.collection('rposts').create({ id: fid('rt2'), title: 'rt two', author: fid('aubob'), n: 2 });
  await su.collection('rposts').update(fid('rt1'), { n: 3 });
  await su.collection('rposts').delete(fid('rt2'));
  // until no event has come for a while: a busy server sends them later
  const count = () => Object.values(events).reduce((n, list) => n + list.length, 0);
  for (let quiet = 0, before = count(), i = 0; quiet < 8 && i < 100; i++) { await sleep(100); quiet = count() === before ? quiet + 1 : 0; before = count(); }
  for (const [label, list] of Object.entries(events)) {
    const shown = list.map((e) => `${e.action}:${e.record.id.replace(/^fixed/, '').replace(/0+$/, '')}`).sort().join(',');
    console.log(`events ${label}: ${shown}`);
  }
  console.log(`event payload expand+fields: ${norm(events['su expand+fields'].find((e) => e.action === 'create' && e.record.id === fid('rt1')))}`); // two events may come in either order
  console.log(`event payload plain: ${norm(events['guest filter title'].find((e) => e.action === 'create')?.record ? Object.keys(events['guest filter title'][0].record).sort() : null)}`);
} finally {
  for (const c of clients) { try { c.realtime.unsubscribe(); } catch { /* ignore */ } }
  await srv.stop();
}
