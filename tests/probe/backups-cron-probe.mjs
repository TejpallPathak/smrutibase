// Probe: backups.cron "* * * * *" with cronMaxKeep 1 creates "@auto_..." backups on the minute and keeps only
// the newest one; manual backups are never pruned. Takes up to about 2 minutes.
// Usage: node tests/probe/backups-cron-probe.mjs [pb|sb]
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const srv = await startServer(process.argv[2] ?? 'sb');
try {
  const su = new PocketBase(srv.url);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.settings.update({ backups: { cron: '* * * * *', cronMaxKeep: 1 } });
  await su.backups.create('manual.zip');
  const list = async () => (await su.backups.getFullList()).map((b) => b.key).filter((k) => !k.endsWith('.tmp')); // one that is being written
  const seen = new Set();
  const t0 = Date.now();
  while (Date.now() - t0 < 135_000) {
    await new Promise((r) => setTimeout(r, 5000));
    const keys = await list();
    keys.filter((k) => k.startsWith('@auto_')).forEach((k) => seen.add(k));
    console.log(`${Math.round((Date.now() - t0) / 1000)}s: ${JSON.stringify(keys)}`);
    if (seen.size >= 2) break;
  }
  // the old one goes after the new one is there
  let keys = await list();
  const autos = () => keys.filter((k) => k.startsWith('@auto_'));
  for (let i = 0; i < 100 && autos().length > 1; i++) { await new Promise((r) => setTimeout(r, 100)); keys = await list(); }
  const auto = autos();
  console.log(`RESULT: auto backups seen ${seen.size}, kept now ${auto.length}, manual kept: ${keys.includes('manual.zip')}`);
} finally { await srv.stop(); }
