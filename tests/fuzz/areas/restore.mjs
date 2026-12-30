// Restoring a backup in a running server: after random changes a backup is made, by SmrutiBase or by PocketBase, the changes
// go on, and then SmrutiBase restores one of the backups. It must answer again as the server that made it did at that moment:
// every collection, record, setting, file, filter and sign-in. PocketBase opens the same backup as a data folder, and the
// changes go on on both. (PocketBase itself can't restore on Windows.)
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { startServer } from '../../lib/servers.mjs';
import { zipFiles } from '../../lib/zip.mjs';
import * as collections from './collections.mjs';
import * as files from './files.mjs';
import * as rules from './rules.mjs';
import * as settings from './settings.mjs';
import { state } from './swap.mjs';
import * as writes from './writes.mjs';

export const share = 0.2;
export async function prepare(p, r) { await files.prepare(p, r); p.live = [...p.docs]; p.own = []; p.kept = []; p.at = 0; }
const open = { passwordAuth: { enabled: true, identityFields: ['email'] }, authRule: '' };
export async function step(p, r, i) {
  const area = r.of([6, writes], [3, collections], [2, files], [1, settings], [1, rules]); await area.step(p, r, i);
  if (++p.at % 25 === 0) await keep(p, r);
  if (p.at % 60 === 0) await back(p, r);
}
export async function finish(p, r) { if (p.kept.length) await back(p, r); }

/** A backup of one of the servers, with what that server answers now. */
async function keep(p, r) {
  await p.send({ method: 'PATCH', path: '/api/collections/users', as: 'su', body: open }, { check: false });
  const s = r.pick([p.pb, p.sb, p.sb]), name = `kept${p.at}.zip`, made = await p.ask(s, { method: 'POST', path: '/api/backups', as: 'su', body: { name } });
  if (made.status !== 204) return p.differs(`a backup of ${s.kind}`, '204', `${made.status} ${made.text}`, {});
  const token = JSON.parse((await p.ask(s, { method: 'POST', path: '/api/files/token', as: 'su' })).text).token;
  p.kept.push({ name, by: s.kind, password: s.password, zip: (await p.ask(s, { path: `/api/backups/${name}?token=${token}` })).buffer, was: await state(p, s), more: { live: [...p.live], own: [...p.own], names: p.names && { ...p.names }, records: p.records && p.records.map((x) => ({ ...x })), gone: p.gone && { ...p.gone } } });
}
const signIn = async (p) => { await p.signIn('su', '_superusers', p.pb.email, null); for (const u of p.users) try { await p.signIn(u.name, 'users', u.email, u.password); } catch { /* its password was changed */ } };
async function back(p, r) {
  const k = p.kept.splice(r.int(p.kept.length), 1)[0]; p.kept.length = 0;
  const form = new FormData(); form.append('file', new File([k.zip], `up-${k.name}`, { type: 'application/zip' }));
  for (const [what, request] of [['upload', { method: 'POST', path: '/api/backups/upload', body: form }], ['restore', { method: 'POST', path: `/api/backups/up-${k.name}/restore` }]]) { const x = await p.ask(p.sb, { ...request, as: 'su' }); p.count++; if (x.status !== 204) return p.differs(`${what} of a backup by ${k.by}`, '204', `${x.status} ${x.text}`, {}); }
  // PocketBase goes on from the same backup
  const dir = mkdtempSync(join(tmpdir(), 'fuzz-restore-')); for (const [name, content] of zipFiles(k.zip)) { mkdirSync(dirname(join(dir, name)), { recursive: true }); writeFileSync(join(dir, name), content); }
  const old = p.pb; await old.end(); p.pb = await startServer('pb', { from: { dataDir: dir, password: k.password } }); p.pb.tokens = {}; p.sb.password = k.password; await old.stop(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  await signIn(p);
  for (const s of [p.sb, p.pb]) { const now = new Map(await state(p, s)); p.count += now.size; for (const [what, was] of k.was) { const is = now.get(what) ?? 'nothing'; if (is !== was) p.differs(`${what}, kept by ${k.by} and brought back in ${s.kind}`, was, is, {}); } }
  const m = k.more; p.live = m.live; p.own = m.own; p.token = undefined;
  // both have what the server that made the backup had made up
  if (m.names) p.names = { pb: m.names[k.by], sb: m.names[k.by] }; p.records = m.records?.map((x) => ({ ...x, pb: x[k.by], sb: x[k.by] })); if (m.gone) p.gone = { ...m.gone, pb: m.gone[k.by], sb: m.gone[k.by] };
}
