// Probe: the geoPoint field (B4) - collection schema, stored value, accepted inputs, validation, filters and sort
// with geoPoint paths and geoDistance(), multipart input, rules on @request.body.<geoPoint>.
// Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/geopoint-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)
  ?.replace(/"(?!fixed)[a-z0-9]{15}"/g, '"<id>"')
  .replace(/pbc_\d+/g, '<colid>')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>');
const fid = (s) => ('fixed' + s).padEnd(15, '0').slice(0, 15);
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response)}`); }
  };
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };

  await show('create collection', async () => {
    const c = await su.collections.create({
      name: 'places', type: 'base', ...open,
      fields: [{ name: 'title', type: 'text' }, { name: 'loc', type: 'geoPoint' }, { name: 'home', type: 'geoPoint', required: true, hidden: false, presentable: true, help: 'h' }],
    });
    return c.fields.filter((f) => f.name !== 'id');
  });
  await show('field options ignored', async () => {
    const c = await su.collections.update('places', { fields: [...(await su.collections.getOne('places')).fields, { name: 'extra', type: 'geoPoint', max: 5, min: 1, maxSelect: 3 }] });
    return c.fields.find((f) => f.name === 'extra');
  });

  const make = (label, body) => show(label, () => su.collection('places').create({ title: label, home: { lon: 1, lat: 1 }, ...body }).then((r) => ({ loc: r.loc, home: r.home, extra: r.extra })));
  await make('default', {});
  await make('object', { loc: { lon: 23.5, lat: 42.25 } });
  await make('lat only', { loc: { lat: 10 } });
  await make('string json', { loc: '{"lon":3,"lat":4}' });
  await make('empty string', { loc: '' });
  await make('null', { loc: null });
  await make('array', { loc: [1, 2] });
  await make('number', { loc: 5 });
  await make('string number lon', { loc: { lon: '1', lat: 2 } });
  await make('lat then bad lon', { loc: { lat: 2, lon: 'x' } });
  await make('upper-case keys', { loc: { Lon: 7, LAT: 8 } });
  await make('extra keys', { loc: { lon: 1, lat: 2, alt: 3 } });
  await make('null lon', { loc: { lon: null, lat: 5 } });
  await make('bool', { loc: true });
  await make('lat out of range', { loc: { lon: 0, lat: 91 } });
  await make('lon out of range', { loc: { lon: -181, lat: 0 } });
  await make('both out of range', { loc: { lon: 500, lat: 500 } });
  await make('edges', { loc: { lon: 180, lat: -90 } });
  await make('tiny', { loc: { lon: 0.0000001, lat: 1e-10 } });
  await make('precise', { loc: { lon: 12.345678901234567, lat: -0.1 } });
  await make('negative zero', { loc: { lon: -0, lat: 0 } });
  await show('required zero', () => su.collection('places').create({ title: 'r', home: { lon: 0, lat: 0 } }));
  await show('required missing', () => su.collection('places').create({ title: 'r' }));
  await show('multipart', async () => {
    const fd = new FormData();
    fd.append('title', 'mp');
    fd.append('loc', '{"lon":9,"lat":8}');
    fd.append('home', '{"lon":1,"lat":1}');
    const r = await su.collection('places').create(fd);
    return r.loc;
  });
  await show('update keeps other', async () => {
    await su.collection('places').create({ id: fid('u1'), title: 'u', loc: { lon: 1, lat: 2 }, home: { lon: 3, lat: 4 } });
    return (await su.collection('places').update(fid('u1'), { title: 'u2' })).loc;
  });
  await show('update lat only', async () => (await su.collection('places').update(fid('u1'), { loc: { lat: 50 } })).loc);

  await su.collection('places').create({ id: fid('sofia'), title: 'Sofia', loc: { lon: 23.3219, lat: 42.6977 }, home: { lon: 1, lat: 1 } });
  await su.collection('places').create({ id: fid('plovdiv'), title: 'Plovdiv', loc: { lon: 24.7453, lat: 42.1354 }, home: { lon: 1, lat: 1 } });
  await su.collection('places').create({ id: fid('london'), title: 'London', loc: { lon: -0.1276, lat: 51.5072 }, home: { lon: 1, lat: 1 } });
  const ids = (l) => l.items.map((x) => x.title).join(',') + ` (${l.totalItems})`;
  const f = (label, filter, sort = 'title') => show(label, () => su.collection('places').getList(1, 50, { filter, sort }).then(ids));
  await f('lon path', 'loc.lon > 20');
  await f('lat path', 'loc.lat < 45 && loc.lat > 40');
  await f('geoDistance < 200', 'geoDistance(loc.lon, loc.lat, 23.3219, 42.6977) < 200');
  await f('geoDistance > 1000', 'geoDistance(loc.lon, loc.lat, 23.3219, 42.6977) > 1000');
  await f('geoDistance home', 'geoDistance(home.lon, home.lat, loc.lon, loc.lat) < 1');
  await f('whole field = text', 'loc = \'{"lon":0,"lat":0}\'');
  await f('whole field != ""', 'loc != ""');
  await f('unknown subkey', 'loc.alt = null');
  await f('sort by distance', 'loc.lat != 0', 'geoDistance(loc.lon, loc.lat, 23.3219, 42.6977)');
  await f('sort by lon', 'loc.lat != 0', '-loc.lon');
  await f('modifier', 'loc:length = 2');
  await f('lon modifier lower', 'loc.lon:lower = "1"');

  await su.collections.create({ name: 'georule', type: 'base', listRule: '', viewRule: '', createRule: '@request.body.loc.lat > 0 && geoDistance(@request.body.loc.lon, @request.body.loc.lat, 0, 0) < 1000', fields: [{ name: 'loc', type: 'geoPoint' }] });
  await show('rule body geo ok', () => guest.collection('georule').create({ loc: { lon: 1, lat: 1 } }).then((r) => r.loc));
  await show('rule body geo far', () => guest.collection('georule').create({ loc: { lon: 50, lat: 50 } }));
  await show('rule body geo string', () => guest.collection('georule').create({ loc: '{"lon":1,"lat":2}' }).then((r) => r.loc));
  await show('fields pick', () => su.collection('places').getOne(fid('sofia'), { fields: 'loc' }));
  await show('fields excerpt on geo', () => su.collection('places').getOne(fid('sofia'), { fields: 'loc:excerpt(3)' }));
} finally {
  await srv.stop();
}
