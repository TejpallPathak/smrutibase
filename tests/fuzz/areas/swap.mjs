// What is on the disk: after random changes to records, collections and settings, each server opens the folder that the other
// one wrote, and must answer as the other did: every collection, record, setting, file and filter. Then the changes go on, on
// the swapped folders. So an app can move from PocketBase and back at any time (D7).
import { startServer } from '../../lib/servers.mjs';
import { sorted } from '../lib.mjs';
import * as collections from './collections.mjs';
import * as files from './files.mjs';
import * as settings from './settings.mjs';
import * as writes from './writes.mjs';

export const share = 0.4;
export async function prepare(p, r) { await files.prepare(p, r); p.live = [...p.docs]; p.own = []; p.at = 0; }

const change = async (p, r, i) => { const [area] = [r.of([6, writes], [3, collections], [2, files], [1, settings])]; await area.step(p, r, i); };
export async function step(p, r, i) {
  await change(p, r, i);
  if (++p.at === (p.every ??= 120)) { p.at = 0; await swap(p); }
}
export async function finish(p) { await swap(p); }

/** Everything a server knows, one line for each answer. */
export async function state(p, s) {
  const out = [], json = async (path) => { const x = await p.ask(s, { path, as: 'su' }); try { return JSON.parse(x.text); } catch { return {}; } };
  const say = (what, x, normal = (t) => t) => out.push([what, `${x.status} ${normal(x.text.replaceAll(s.url, '<url>'))}`]);
  say('settings', await p.ask(s, { path: '/api/settings', as: 'su' }));
  const all = (await json('/api/collections?perPage=500&sort=id')).items ?? [];
  for (const c of all) {
    say(`collection ${c.name}`, await p.ask(s, { path: `/api/collections/${encodeURIComponent(c.id)}`, as: 'su' }));
    if (['_superusers', '_authOrigins', '_otps', '_mfas'].includes(c.name)) continue;
    const base = `/api/collections/${encodeURIComponent(c.id)}/records`, sort = c.type === 'view' ? '' : '&sort=@rowid';
    say(`records of ${c.name}`, await p.ask(s, { path: `${base}?perPage=1000${sort}`, as: 'su' }));
    if (c.type === 'view') continue;
    for (const f of c.fields.filter((x) => !x.hidden).slice(0, 30)) for (const test of f.type === 'relation' ? [`${f.name}.id != ''`] : [`${f.name} != ''`, `${f.name} > 1`, `${f.name} ~ 'a'`]) say(`${c.name} with ${test}`, await p.ask(s, { path: `${base}?perPage=1000&fields=id${sort}&filter=${encodeURIComponent(test)}`, as: 'su' }), sorted);
    const kept = c.fields.filter((f) => f.type === 'file'); if (!kept.length) continue;
    const token = (await p.ask(s, { method: 'POST', path: '/api/files/token', as: 'su' })).text, records = (await json(`${base}?perPage=1000`)).items ?? [];
    for (const x of records.slice(0, 40)) for (const name of kept.flatMap((f) => x[f.name] ?? []).filter(Boolean)) { const a = await p.ask(s, { path: `/api/files/${c.id}/${x.id}/${encodeURIComponent(name)}?token=${JSON.parse(token).token}` }); out.push([`file ${name}`, `${a.status} ${a.headers.get('content-type')} ${a.headers.get('content-disposition')} ${a.buffer.toString('base64').slice(0, 200)} ${a.buffer.length}`]); }
  }
  for (const u of p.users) { const x = await p.ask(s, { method: 'POST', path: '/api/collections/users/auth-with-password?fields=record', body: { identity: u.email, password: u.password } }); say(`sign-in of ${u.name}`, x, sorted); }
  return out;
}

async function swap(p) {
  await p.send({ method: 'PATCH', path: '/api/collections/users', as: 'su', body: { passwordAuth: { enabled: true, identityFields: ['email'] }, authRule: '' } }, { check: false });
  const before = { pb: await state(p, p.pb), sb: await state(p, p.sb) };
  await Promise.all([p.pb.end(), p.sb.end()]);
  const [pb, sb] = await Promise.all([startServer('pb', { from: p.sb }), startServer('sb', { from: p.pb })]);
  const [a, b] = [p.pb, p.sb]; pb.tokens = {}; sb.tokens = {};
  await Promise.all([a.stop(), b.stop()]); [p.pb, p.sb] = [pb, sb];
  await p.signIn('su', '_superusers', pb.email, null); for (const u of p.users) try { await p.signIn(u.name, 'users', u.email, u.password); } catch { /* its password was changed */ }
  for (const [now, wrote] of [[p.sb, 'pb'], [p.pb, 'sb']]) {
    const after = new Map(await state(p, now)); p.count += after.size;
    for (const [what, was] of before[wrote]) { const is = after.get(what) ?? 'nothing'; if (is !== was) p.differs(`${what}, written by ${wrote} and read by ${now.kind}`, was, is, {}); }
  }
  // the names of files and what each server made up stand in the other's folder now
  if (p.names) [p.names.pb, p.names.sb] = [p.names.sb, p.names.pb];
  for (const x of [...(p.records ?? []), ...(p.gone ? [p.gone] : [])]) [x.pb, x.sb] = [x.sb, x.pb];
  p.token = undefined;
}
