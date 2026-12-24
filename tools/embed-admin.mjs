// Brotli-compresses the built admin UI (src/admin-ui/dist) into src/SmrutiBase/AdminUi/, which the
// server embeds as resources and serves at /_/. Run after the Angular build in src/admin-ui/.
import { mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { brotliCompressSync, constants } from 'node:zlib';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const src = join(root, 'src', 'admin-ui', 'dist');
const out = join(root, 'src', 'SmrutiBase', 'AdminUi');
const walk = (d) => readdirSync(d, { withFileTypes: true }).flatMap((e) => (e.isDirectory() ? walk(join(d, e.name)) : [join(d, e.name)]));

rmSync(out, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
let raw = 0, packed = 0, count = 0;
for (const file of walk(src)) {
  const rel = relative(src, file);
  const data = readFileSync(file);
  const br = brotliCompressSync(data, { params: { [constants.BROTLI_PARAM_QUALITY]: 11, [constants.BROTLI_PARAM_SIZE_HINT]: data.length } });
  mkdirSync(dirname(join(out, rel)), { recursive: true });
  writeFileSync(join(out, rel + '.br'), br);
  raw += data.length; packed += br.length; count++;
}
console.log(`Embedded ${count} admin files: ${(raw / 1024).toFixed(1)} KB raw -> ${(packed / 1024).toFixed(1)} KB brotli in ${relative(root, out)}`);
