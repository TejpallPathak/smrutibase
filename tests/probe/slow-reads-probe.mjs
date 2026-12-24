// Do slow queries hold up the fast ones? Limits the server to 2 CPUs' worth of threads, runs --slow (default 8) list
// requests whose filter takes seconds, and times single-record views sent one after another in the meantime.
// SmrutiBase runs at most max(4, CPUs) quick reads at the same time (Core/ReaderPool.cs); a read longer than 50 ms no
// longer counts. Without that rule 8 slow queries keep every place, and each view waits (113 ms when this was written).
//
//   node tests/probe/slow-reads-probe.mjs [pb|sb] [--slow=8] [--rows=400] [--most=50]
// --most: exit code 1 when the median view beside the slow lists takes longer than that many milliseconds.
//
// SMRUTIBASE_EXE measures another build. It prints timings, so the two servers' output isn't compared line by line.
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb';
const option = (name, fallback) => Number(process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=')[1] ?? fallback);
const slowCount = option('slow', 8), rows = option('rows', 400);

const srv = await startServer(kind, { env: { DOTNET_PROCESSOR_COUNT: '2', GOMAXPROCS: '2' } });
try {
  const api = async (method, path, body, token) => {
    const res = await fetch(srv.url + path, {
      method, body: body === undefined ? undefined : JSON.stringify(body),
      headers: { ...(body === undefined ? {} : { 'content-type': 'application/json' }), ...(token ? { authorization: token } : {}) },
    });
    return { status: res.status, json: await res.json().catch(() => null) };
  };
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  await api('POST', '/api/collections', { name: 'big', type: 'base', viewRule: '', listRule: '', fields: [{ name: 'n', type: 'number' }] }, su);
  await api('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 1000, timeout: 60 } }, su);
  const made = await api('POST', '/api/batch', {
    requests: Array.from({ length: rows }, (_, i) => ({ method: 'POST', url: '/api/collections/big/records', body: { n: i + 1 } })),
  }, su);
  const id = made.json[0].body.id;

  const times = async (count, until) => {
    const list = [];
    while (until ? !until.done : list.length < count) {
      const start = performance.now();
      const r = await api('GET', `/api/collections/big/records/${id}`);
      if (r.status !== 200) throw new Error(`view answered ${r.status}`);
      list.push(performance.now() - start);
      await new Promise((ok) => setTimeout(ok, 5));
    }
    return list.sort((a, b) => a - b);
  };
  const show = (name, list, most = 0) => {
    const at = (p) => list[Math.min(list.length - 1, Math.floor(list.length * p))].toFixed(1);
    console.log(`${name}: ${list.length} views, p50 ${at(0.5)} ms, p90 ${at(0.9)} ms, p99 ${at(0.99)} ms, longest ${list.at(-1).toFixed(1)} ms`);
    if (most && Number(at(0.5)) > most) { console.log(`FAIL the median view took ${at(0.5)} ms beside slow lists, at most ${most} ms is expected`); process.exitCode = 1; }
  };

  show('alone', await times(100));
  const filter = '@collection.big:a.n ?< @collection.big:b.n && @collection.big:b.n ?< @collection.big:c.n && @collection.big:c.n ?< @collection.big:a.n';
  const state = { done: false };
  const started = performance.now();
  const slow = Promise.all(Array.from({ length: slowCount }, () =>
    api('GET', `/api/collections/big/records?skipTotal=1&filter=${encodeURIComponent(filter)}`, undefined, su).then((r) => r.status)));
  const watch = times(0, state);
  const statuses = await slow;
  state.done = true;
  const seconds = ((performance.now() - started) / 1000).toFixed(1);
  show(`beside ${slowCount} slow lists (${seconds} s, answered ${[...new Set(statuses)].join(', ')})`, await watch, option('most', 0));
} finally {
  await srv.stop();
}
