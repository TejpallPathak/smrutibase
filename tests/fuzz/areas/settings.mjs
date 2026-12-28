// Settings, logs, crons, SQL, batches and backups' names: the superuser's routes with right and wrong bodies.
import { makeApp, texts, unordered as anyOrder } from '../lib.mjs';
import { view } from './collections.mjs';
import { filter } from '../grammar.mjs';

export async function prepare(p, r) { await makeApp(p, r); }
// the rows in one order; which five rows a "limit 5" gives, and their numbers, depend on the ids that each server made
const unordered = (t, query) => (/limit|row_number|max\(id\)/i.test(query) ? t.replace(/"(rows|items)":\[.*\]/s, '#') : anyOrder(t));
const odd = [null, true, false, 0, -1, 1.5, '', 'x', [], {}, 1e20, '5', ['a']];
const good = {
  meta: { appName: ['x', ''], appURL: ['http://x.test', 'x', ''], senderName: ['x', ''], senderAddress: ['a@b.test', 'x', ''], hideControls: [true], accentColor: ['#123456', 'x', ''] },
  logs: { maxDays: [5, 0, -1], minLevel: [0, -4, 8, 99], logIP: [true], logAuthId: [true, false] },
  smtp: { enabled: [false, true], port: [587, 0, 70000], host: ['127.0.0.1', '', 'x y'], username: ['x'], password: ['x'], authMethod: ['PLAIN', 'LOGIN', 'x', ''], tls: [true], localName: ['x', 'a b', ''] },
  s3: { enabled: [false], bucket: ['b', ''], region: ['r', ''], endpoint: ['http://x', 'x', ''], accessKey: ['k'], secret: ['s'], forcePathStyle: [true] },
  backups: { cron: ['0 0 * * *', 'x', '', '* * * * * *', '@daily'], cronMaxKeep: [3, 0, -1] },
  batch: { enabled: [true], maxRequests: [50, 0, -1], timeout: [3, 0, -1], maxBodySize: [0, 100000, -1] },
  rateLimits: { enabled: [false], rules: [[], [{ label: '/api/', maxRequests: 100, duration: 10 }], [{ label: 'x', maxRequests: 0, duration: 1 }], [{ label: '*:auth', duration: 3, maxRequests: 2, audience: 'x' }], [{ label: '/a', duration: 1, maxRequests: 1 }, { label: '/a', duration: 1, maxRequests: 1 }], [{}]] },
  trustedProxy: { headers: [['X-Real-IP'], [], null, ['']], useLeftmostIP: [true, false] }, superuserIPs: { }, nope: { a: [1] },
};
export async function step(p, r) {
  const act = r.of([8, 'settings'], [5, 'batch'], [5, 'sql'], [3, 'view'], [2, 'logs'], [1, 'crons'], [1, 'backups'], [1, 'tests']);
  if (act === 'settings') {
    const body = {};
    for (const s of r.some(Object.keys(good), 3)) { if (r.chance(0.05)) { body[s] = r.pick(odd); continue; } body[s] = {}; for (const k of r.some(Object.keys(good[s]), 4)) body[s][k] = r.chance(0.1) ? r.pick(odd) : r.pick(good[s][k]); if (r.chance(0.05)) body[s].nope = 1; }
    if (body.smtp?.enabled === true) body.smtp.host = '127.0.0.1';
    await p.send({ method: 'PATCH', path: `/api/settings${r.pick(['', '', '?fields=logs.maxDays'])}`, as: r.chance(0.95) ? 'su' : 'ann', body }, { normal: (t) => t });
    await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: { smtp: { enabled: false }, s3: { enabled: false }, trustedProxy: { headers: [], useLeftmostIP: false }, rateLimits: { enabled: false, rules: [] }, batch: { enabled: true, maxRequests: 50, timeout: 3, maxBodySize: 0 }, backups: { cron: '' }, logs: { maxDays: 5, minLevel: 0 } } }, { check: false });
  } else if (act === 'batch') {
    const one = () => { const id = r.id(), c = r.pick(['tags', 'tags', 'docs', 'nope', 'users']), known = r.pick([...p.tags, id, 'nope']); return r.of(
      [6, { method: 'POST', url: `/api/collections/${c}/records${r.pick(['', '?expand=r1', '?fields=id'])}`, body: { id, name: r.pick(texts), n: r.pick([1, 'x', null]) } }], [4, { method: 'PATCH', url: `/api/collections/tags/records/${known}`, body: { 'n+': 1, name: r.pick(texts) } }], [2, { method: 'PUT', url: `/api/collections/${c}/records`, body: { id: r.pick([known, id]), name: 'put' } }], [2, { method: 'DELETE', url: `/api/collections/tags/records/${r.pick([id, 'nope'])}` }],
      [1, { method: r.pick(['GET', 'post', '', null, 5]), url: r.pick(['/api/collections/tags/records', '/api/health', '', null, 'collections/tags/records', 'http://x/api/collections/tags/records', '//x'])}], [0.5, r.pick(odd)], [0.5, { method: 'POST', url: '/api/collections/tags/records', body: r.pick(odd), headers: r.pick([{ Authorization: 'x' }, { 'x-a': 'b' }, null, 5, []]) }]); };
    await p.send({ method: 'POST', path: '/api/batch', as: r.pick(['su', 'su', 'ann', undefined]), body: r.chance(0.95) ? { requests: Array.from({ length: r.int(5) }, one) } : r.pick([{}, { requests: null }, { requests: 5 }, { requests: [null] }, []]) });
  } else if (act === 'sql') {
    const query = r.of([4, () => view(r)], [1, () => r.pick(['', ' ', 'select 1; select 2', 'select', 'insert into tags (id) values (1)', 'delete from tags where id = "x"', 'update tags set n = 1 where id = "x"', 'pragma table_info(tags)', 'create table zz (a)', 'drop table if exists zz', 'select null, 1.0, 1e20, x\'00ff\', "é"', 'with a as (select 1 as x) select * from a', 'explain select 1', 'select * from nope', 'select 1 as a, 2 as a', '-- x', 'values (1,2),(3,4)', 'select "a\nb" as `x y`', 'select count(*) from _collections'])], [0.2, () => r.pick(odd)]);
    await p.send({ method: 'POST', path: '/api/sql', as: r.chance(0.95) ? 'su' : 'ann', body: { query } }, { normal: (t) => unordered(t, query).replace(/"(execTime|duration)":[\d.e-]+/g, '"$1":0') });
  }
  else if (act === 'view') { const id = 'fuzzview0000001', viewQuery = view(r); await p.send({ method: 'POST', path: '/api/collections', as: 'su', body: { id, name: 'fuzzview', type: 'view', viewQuery, listRule: '' } }); p.fixed.add(id); await p.send({ path: `/api/collections/fuzzview/records?perPage=1000&${new URLSearchParams(r.chance(0.4) ? { filter: filter(r) } : {})}`, as: r.pick(['su', 'ann']) }, { normal: (t) => unordered(t, viewQuery) }); await p.send({ method: 'DELETE', path: '/api/collections/fuzzview', as: 'su' }, { check: false }); }
  else if (act === 'logs') await p.send({ path: `/api/logs${r.pick(['/stats', '', '/nope'])}?${r.pick(['filter=level=99', 'filter=nope=1', 'filter=level>50%26%26data.status=1', 'sort=nope&filter=level=99', 'filter=data.url=%27none%27', 'filter=(', 'filter=data.x.y=1%26%26level>70'])}`, as: r.chance(0.9) ? 'su' : undefined }, { normal: (t) => t.replace(/"execTime":[\d.e-]+/g, '#').replace(/"total(Items|Pages)?":-?\d+/g, '#') });
  else if (act === 'crons') await p.send({ method: r.pick(['GET', 'POST']), path: `/api/crons${r.pick(['', '/nope', '/__pbLogsCleanup__', '/__pbMFACleanup__'])}`, as: r.pick(['su', 'ann']) });
  else if (act === 'backups') await p.send({ method: r.pick(['POST', 'DELETE', 'GET']), path: `/api/backups${r.pick(['', '/nope.zip', '/x%2F..%2Fy.zip', '/nope.zip/restore'])}`, as: r.pick(['su', 'ann']), ...{} , body: undefined }, { check: true, normal: (t) => t.replace(/"size":\d+|"modified":"[^"]*"|pb_backup_\w+|sb_backup_\w+/g, '#') });
  else await p.send({ method: 'POST', path: `/api/settings/test/${r.pick(['s3', 'email'])}`, as: 'su', body: r.pick([{}, { filesystem: 'x' }, { filesystem: 'storage' }, { filesystem: 'backups' }, { email: 'x' }, { email: 'a@b.test' }, { email: 'a@b.test', template: 'x' }, { email: 'a@b.test', template: 'verification', collection: 'nope' }]) });
}
