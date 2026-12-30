// Random tests: the same random requests to PocketBase and SmrutiBase, area by area, and a list of everything that differs.
// The requests come from a seed, so a run can be repeated; each area has its own servers, and the areas run side by side.
// Every pull request runs the same seed. To look for mistakes, run others, and more steps:
// Usage: node tests/fuzz/fuzz.mjs [--areas=filters,writes] [--seed=1] [--count=400] [--seconds=60] [--most=40] [--full]
import { readdirSync } from 'node:fs';
import { availableParallelism } from 'node:os';
import { fileURLToPath } from 'node:url';
import { Pair, random } from './lib.mjs';

const arg = (name, other) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=').slice(1).join('=') ?? other;
const all = readdirSync(fileURLToPath(new URL('./areas', import.meta.url))).filter((f) => f.endsWith('.mjs')).map((f) => f.slice(0, -4));
const modules = Object.fromEntries(await Promise.all(all.map(async (a) => [a, await import(`./areas/${a}.mjs`)])));
const areas = arg('areas', all.filter((a) => !modules[a].byHand).join(',')).split(','), seed = arg('seed', '1'), count = Number(arg('count', 400));

/** Whether a server ended by itself. When it is PocketBase, the area stops there and what that step noted doesn't count. */
function ended(p) {
  if (p.pb.proc.exitCode === null && p.sb.proc.exitCode === null) return false;
  if (p.sb.proc.exitCode !== null) throw new Error(`SmrutiBase ended by itself:\n${p.sb.log().slice(-3000)}`);
  p.ended = p.step;
  for (const [key, d] of p.found) if (d.step === p.step) p.found.delete(key);
  return true;
}

async function run(area) {
  const module = modules[area], r = random(`${area}:${seed}`);
  let p;
  try { p = await Pair.start(area, seed, module.options); } catch (e) { p = new Pair(area, seed); p.broken = e; return p; }
  p.quiet = process.argv.includes('--quiet'); // leave out what is known to differ, to see what hides behind it
  try {
    await module.prepare?.(p, r);
    // an area whose steps take long exports the share of them that it makes
    const start = performance.now(), end = start + Number(arg('seconds', 'Infinity')) * 1000, steps = Math.ceil(count * (module.share ?? 1));
    for (let i = 0; i < steps && performance.now() < end; i++) { p.step = i; await module.step(p, r, i); if (ended(p)) break; }
    if (!p.ended) await module.finish?.(p, r);
    p.took = performance.now() - start;
  } catch (e) { p.broken = e; } finally { await p.stop(); }
  return p;
}
// an area has two servers: at most ten areas at a time, and no more than there are CPUs
const results = [], waiting = areas.map((area, i) => [area, i]);
await Promise.all(Array.from({ length: Math.max(2, Math.min(10, availableParallelism())) }, async () => { for (let next; (next = waiting.shift());) results[next[1]] = await run(next[0]); }));
for (const m of Object.values(modules)) await m.cleanup?.(); // every area made its hooks folder when it was read, also those that didn't run
console.log(`Seconds: ${results.map((p) => `${p.area} ${Math.round((p.took ?? 0) / 1000)}`).join(', ')}`);
let kinds = 0;
for (const p of results) {
  kinds += p.report(Number(arg('most', 40)));
  if (p.ended !== undefined) console.log(`(PocketBase itself ended at step ${p.ended}: ${p.pb.log().match(/fatal error.*|panic.*/)?.[0] ?? ''})`);
  if (p.broken) { kinds++; console.log(`!!! ${p.area} stopped at step ${p.step}: ${p.broken.stack}`); }
}
console.log(`\nFuzz: ${kinds} kinds of differences in ${results.reduce((s, p) => s + p.count, 0)} requests (${areas.join(', ')}; seed ${seed})`);
process.exit(kinds ? 1 : 0);
