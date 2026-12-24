// Runs every built frontend in headless Chrome against PocketBase and the .NET prototype,
// same-origin (served from the backend's public folder) and cross-origin (served from another port: CORS).
// Usage: node run.mjs [--servers=pb,sb] [--json=out.json]   (build first: node build.mjs)
import { createReadStream, existsSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { dirname, extname, join, normalize } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';
import { freePort, label, setupSchema, startServer } from '../lib/servers.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const dist = join(here, 'dist');
const arg = (name, fallback) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=')[1] ?? fallback;
const kinds = arg('servers', 'pb,sb').split(',');
const frameworks = ['html', 'angular', 'react', 'vue', 'svelte'].filter((f) => existsSync(join(dist, f, 'index.html')));
if (frameworks.length === 0) throw new Error('No builds in tests/frontends/dist: run node build.mjs first');

// A plain static server on another port, for the cross-origin runs.
const types = { '.html': 'text/html', '.js': 'text/javascript', '.mjs': 'text/javascript', '.css': 'text/css', '.json': 'application/json' };
const staticPort = await freePort();
const staticServer = createServer((req, res) => {
  const path = normalize(decodeURIComponent(new URL(req.url, 'http://x').pathname)).replace(/^([/\\])+/, '');
  let file = join(dist, path);
  if (!file.startsWith(dist) || !existsSync(file)) { res.writeHead(404).end(); return; }
  if (statSync(file).isDirectory()) file = join(file, 'index.html');
  res.writeHead(200, { 'content-type': types[extname(file)] ?? 'application/octet-stream' });
  createReadStream(file).pipe(res);
}).listen(staticPort, '127.0.0.1');
const staticOrigin = `http://127.0.0.1:${staticPort}`;

// Chrome: CHROME_PATH, else the installed Google Chrome. CI (Linux runners) needs --no-sandbox.
let browser;
try {
  browser = await chromium.launch({
    headless: true,
    ...(process.env.CHROME_PATH ? { executablePath: process.env.CHROME_PATH } : { channel: process.env.BROWSER_CHANNEL ?? 'chrome' }),
    args: process.env.CI ? ['--no-sandbox'] : [],
  });
} catch (err) {
  console.error(`Chrome failed to launch (the browser's own output follows):\n${err.message}`);
  staticServer.close();
  process.exit(2);
}
const chromeVersion = browser.version();
console.log(`Chrome ${chromeVersion}; frameworks: ${frameworks.join(', ')}`);

const results = [];
try {
  for (const kind of kinds) {
    const server = await startServer(kind, { publicDir: dist });
    try {
      await setupSchema(server);
      for (const fw of frameworks) {
        for (const mode of ['same-origin', 'cross-origin']) {
          const url = mode === 'same-origin'
            ? `${server.url}/${fw}/index.html`
            : `${staticOrigin}/${fw}/index.html?api=${encodeURIComponent(server.url)}`;
          const context = await browser.newContext();
          const page = await context.newPage();
          const errors = [];
          page.on('pageerror', (e) => errors.push(e.message));
          page.on('console', (m) => { if (m.type() === 'error') errors.push(m.text()); });
          const t0 = performance.now();
          let steps = [];
          try {
            await page.goto(url, { waitUntil: 'load', timeout: 20_000 });
            await page.waitForSelector('#result[data-done="true"]', { state: 'attached', timeout: 60_000 });
            steps = JSON.parse(await page.textContent('#result'));
          } catch (err) {
            steps = [{ name: 'page', ok: false, detail: err.message.split('\n')[0] }];
          }
          await context.close();
          const ok = steps.length > 0 && steps.every((s) => s.ok);
          results.push({ server: label(kind), framework: fw, mode, ok, passed: steps.filter((s) => s.ok).length, total: steps.length, ms: Math.round(performance.now() - t0), steps, errors });
          console.log(`${ok ? 'PASS' : 'FAIL'} ${label(kind).padEnd(16)} ${fw.padEnd(8)} ${mode.padEnd(12)} ${steps.filter((s) => s.ok).length}/${steps.length} in ${Math.round(performance.now() - t0)} ms`);
          if (!ok) {
            for (const s of steps.filter((x) => !x.ok)) console.log(`     ✗ ${s.name}: ${s.detail}`);
            for (const e of errors.slice(0, 5)) console.log(`     console: ${e}`);
          }
        }
      }
    } finally {
      await server.stop();
    }
  }
} finally {
  await browser.close();
  staticServer.close();
}

const sizes = existsSync(join(dist, 'sizes.json')) ? JSON.parse(readFileSync(join(dist, 'sizes.json'), 'utf8')) : {};
console.log('\n| Frontend | Bundle (brotli) | ' + kinds.flatMap((k) => [`${label(k)} same-origin`, `${label(k)} cross-origin (CORS)`]).join(' | ') + ' |');
console.log('|---|---|' + kinds.flatMap(() => ['---', '---']).join('|') + '|');
for (const fw of frameworks) {
  const cells = kinds.flatMap((k) => ['same-origin', 'cross-origin'].map((m) => {
    const r = results.find((x) => x.framework === fw && x.mode === m && x.server === label(k));
    return r ? `${r.ok ? 'pass' : 'FAIL'} ${r.passed}/${r.total}` : '-';
  }));
  console.log(`| ${fw} | ${sizes[fw]?.brotliKB ?? '?'} KB | ${cells.join(' | ')} |`);
}
const json = arg('json');
if (json) writeFileSync(json, JSON.stringify({ chrome: chromeVersion, results, sizes }, null, 2));
// PocketBase runs are the reference and are reported, but only a failure of the .NET server fails the job
// (PocketBase on Windows serves .mjs as text/plain when the registry says so, which breaks the plain-HTML app).
process.exitCode = results.filter((r) => r.server === label('sb')).every((r) => r.ok) ? 0 : 1;
