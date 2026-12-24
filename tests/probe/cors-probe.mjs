// Probe: CORS answers with serve's --origins (PocketBase's apis.CORS): every origin by default, then a list with an
// exact origin, a wildcard host part ("https://*.b.example"), patterns ("*" any text, "?" one character) and a scheme
// that must match. For each Origin header it prints a GET's and a preflight's status and CORS headers. Each server's
// start banner is printed first (time and port masked).
// Usage: node tests/probe/cors-probe.mjs [pb|sb]
// Expected differences: none (Windows x64).
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const origins = [
  '', 'https://a.example', 'http://a.example', 'https://A.example', 'https://x.b.example', 'https://x.y.b.example',
  'https://b.example', 'http://localhost:5173', 'http://localhost', 'https://c1.example', 'https://c12.example',
  'https://d.example.evil', 'null', 'https://' + 'x'.repeat(300) + '.b.example',
];
const configs = [
  ['default (every origin)', []],
  ['a list', ['--origins=https://a.example,https://*.b.example,http://localhost:*,https://c?.example']],
  ['the list given twice', ['--origins', 'https://a.example', '--origins', 'https://*.b.example']],
  ['an empty list', ['--origins=']],
];
const pick = (r) => ['access-control-allow-origin', 'access-control-allow-methods', 'access-control-allow-headers', 'vary']
  .map((h) => `${h}=${JSON.stringify(r.headers.get(h))}`).join(' ');

for (const [label, extraArgs] of configs) {
  const srv = await startServer(kind, { extraArgs });
  try {
    console.log(`== ${label}`);
    console.log('banner: ' + JSON.stringify(srv.log().replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /, '<time> ').replaceAll(String(srv.port), '<port>')));
    for (const origin of origins) {
      const headers = origin ? { Origin: origin } : {};
      const get = await fetch(`${srv.url}/api/health`, { headers });
      await get.arrayBuffer();
      const pre = await fetch(`${srv.url}/api/health`, {
        method: 'OPTIONS',
        headers: { ...headers, 'Access-Control-Request-Method': 'PATCH', 'Access-Control-Request-Headers': 'x-one, content-type' },
      });
      await pre.arrayBuffer();
      const shown = origin.length > 60 ? origin.slice(0, 20) + `...(${origin.length})` : origin;
      console.log(`${JSON.stringify(shown)}: GET ${get.status} ${pick(get)} | OPTIONS ${pre.status} ${pick(pre)}`);
    }
  } finally {
    await srv.stop();
  }
}
