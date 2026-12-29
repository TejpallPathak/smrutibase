// The request log: random requests of the other areas, and then what both servers wrote about each of them.
import { logsStored, sortEntries } from '../../lib/logs.mjs';
import { makeApp } from '../lib.mjs';
import * as requests from './requests.mjs';
import * as writes from './writes.mjs';

export const share = 0.03;
export async function prepare(p, r) {
  await requests.prepare(p, r); p.live = [...p.docs];
  await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: { logs: { minLevel: 0, logIP: true, logAuthId: true, maxDays: 5 } } });
  p.last = { pb: '', sb: '' }; await entries(p);
}
/** The entries since the last call; what differs by nature is hidden. */
async function entries(p) {
  const out = {};
  await Promise.all([p.pb, p.sb].map(async (s) => {
    await logsStored(s.url, s.tokens.su); const all = [];
    const rows = JSON.parse((await p.ask(s, { path: `/api/logs?perPage=1000&skipTotal=1&sort=-@rowid&filter=${encodeURIComponent(`${p.last[s.kind] ? `created >= '${p.last[s.kind]}' && ` : ''}data.url !~ '/api/logs' && data.url !~ 'log-mark-'`)}`, as: 'su' })).text).items;
    const seen = (p.seenLogs ??= { pb: new Set(), sb: new Set() })[s.kind];
    for (const x of rows) { if (seen.has(x.id)) continue; seen.add(x.id); all.push(x); }
    if (rows[0]) p.last[s.kind] = rows[0].created;
    out[s.kind] = sortEntries(all.map((x) => { const d = { ...x.data }; for (const k of ['execTime', 'start']) delete d[k]; if (d.type !== 'request') delete d.details; return JSON.parse(p.mask(s, JSON.stringify({ level: x.level, message: x.message, data: d })).replaceAll(`127.0.0.1:${s.port}`, '<host>').replace(/_[a-z0-9]{10}(?=\.\w+)/g, '_<random>').replace(/\/[a-z0-9]{11,13}(?=_<random>)/g, '/<random>').replace(/unable to (unmarshal|marshal)/g, 'cannot $1').replace(/"details":"(?:EOF|XML syntax error[^"]*)"/, '"details":"<not XML>"')); })).map((x) => JSON.stringify(x));
  }));
  return out;
}
export async function step(p, r, i) {
  for (let k = 0; k < 25; k++) await (r.chance(0.6) ? requests : writes).step(p, r, i * 25 + k);
  const { pb, sb } = await entries(p); p.count += pb.length;
  const [only, ours] = [pb.filter((x) => !sb.includes(x)), sb.filter((x) => !pb.includes(x))];
  // an entry and the one that the other server wrote about the same request
  for (const x of only) {
    const a = JSON.parse(x), at = ours.findIndex((y) => { const b = JSON.parse(y); return a.message === b.message && a.data.status === b.data.status; }), y = at < 0 ? null : ours.splice(at, 1)[0];
    p.differs(`log entry of ${a.message} (${a.data.status})`, `200 ${x.slice(0, 60)} ${parts(x, y)}`, `200 ${x.slice(0, 60)} ${parts(y, x)}`, {}, `${a.data.error ?? a.message}: ${y ? '' : 'missing'}`);
  }
  for (const y of ours) p.differs(`log entry that only SmrutiBase has: ${JSON.parse(y).message}`, '200 -', `200 ${y}`, {}, `only ours: ${JSON.parse(y).message.slice(0, 40)}`);
}
/** The members of an entry's data that differ from the other's. */
const parts = (x, other) => { if (!x) return 'none'; const [a, b] = [JSON.parse(x).data, JSON.parse(other ?? '{"data":{}}').data]; return JSON.stringify(Object.fromEntries(Object.entries(a).filter(([k, v]) => JSON.stringify(v) !== JSON.stringify(b[k])))); };
