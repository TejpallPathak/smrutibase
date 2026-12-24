// Builds the five test frontends with each framework's own toolchain into tests/frontends/dist/<name>/
// and reports bundle sizes (raw and brotli). Usage: node build.mjs [react vue ...]
import { execFileSync } from 'node:child_process';
import { copyFileSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { brotliCompressSync, constants } from 'node:zlib';

const here = dirname(fileURLToPath(import.meta.url));
const dist = join(here, 'dist');
const nm = join(here, 'node_modules');
const wanted = process.argv.slice(2);
const frameworks = ['html', 'angular', 'react', 'vue', 'svelte'].filter((f) => wanted.length === 0 || wanted.includes(f));

const run = (args, cwd) => execFileSync(process.execPath, args, { cwd, stdio: ['ignore', 'pipe', 'pipe'], encoding: 'utf8', env: { ...process.env, NG_CLI_ANALYTICS: 'false' } });

function walk(dir) {
  return readdirSync(dir, { withFileTypes: true }).flatMap((e) => (e.isDirectory() ? walk(join(dir, e.name)) : [join(dir, e.name)]));
}

const sizes = {};
for (const fw of frameworks) {
  const out = join(dist, fw);
  const t0 = performance.now();
  try {
    if (fw === 'html') {
      rmSync(out, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
      mkdirSync(out, { recursive: true });
      copyFileSync(join(here, 'html', 'index.html'), join(out, 'index.html'));
      copyFileSync(join(here, 'shared', 'scenario.js'), join(out, 'scenario.js'));
      copyFileSync(join(nm, 'pocketbase', 'dist', 'pocketbase.es.mjs'), join(out, 'pocketbase.es.mjs'));
    } else if (fw === 'angular') {
      run([join(nm, '@angular', 'cli', 'bin', 'ng.js'), 'build'], join(here, 'angular'));
    } else {
      run([join(nm, 'vite', 'bin', 'vite.js'), 'build', '--logLevel', 'warn'], join(here, fw));
    }
  } catch (err) {
    console.error(`${fw}: build failed\n${err.stdout ?? ''}${err.stderr ?? err}`);
    process.exitCode = 1;
    continue;
  }
  const files = walk(out).filter((f) => /\.(js|mjs|css|html)$/.test(f));
  const raw = files.reduce((n, f) => n + statSync(f).size, 0);
  const br = files.reduce((n, f) => n + brotliCompressSync(readFileSync(f), { params: { [constants.BROTLI_PARAM_QUALITY]: 11 } }).length, 0);
  sizes[fw] = { files: files.length, rawKB: +(raw / 1024).toFixed(1), brotliKB: +(br / 1024).toFixed(1), buildSeconds: +((performance.now() - t0) / 1000).toFixed(1) };
  console.log(`${fw.padEnd(8)} ${String(sizes[fw].rawKB).padStart(7)} KB raw, ${String(sizes[fw].brotliKB).padStart(6)} KB brotli, built in ${sizes[fw].buildSeconds} s`);
}
mkdirSync(dist, { recursive: true });
writeFileSync(join(dist, 'sizes.json'), JSON.stringify(sizes, null, 2));
