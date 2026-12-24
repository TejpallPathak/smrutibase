// The public files route (serve --publicDir): content types, folders, missing files, Range and conditional requests,
// HEAD. One line per case with the status, chosen headers and the body. Run it with pb and sb and diff the outputs:
//
//   node tests/probe/public-files-probe.mjs pb > pb.txt
//   node tests/probe/public-files-probe.mjs sb > sb.txt
import { mkdirSync, mkdtempSync, rmSync, utimesSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const pub = mkdtempSync(join(tmpdir(), `public-files-${kind}-`));
const files = {
  'index.html': '<p>root</p>', 'a.txt': 'file a contents\n', 'app.js': 'let a = 1;', 'style.css': 'p{}', 'data.json': '{"a":1}',
  'icon.svg': '<svg xmlns="http://www.w3.org/2000/svg"/>', 'noext': 'no extension', 'noext-html': '<!DOCTYPE html><p>x</p>',
  'raw.unknownext': '\x00\x01\x02\x03', 'empty.txt': '', 'sub/index.html': '<p>sub</p>', 'none/other.txt': 'other',
};
const fixed = new Date(Date.UTC(2026, 0, 2, 3, 4, 5));
for (const [name, body] of Object.entries(files)) {
  mkdirSync(join(pub, name, '..'), { recursive: true });
  writeFileSync(join(pub, name), body);
  utimesSync(join(pub, name), fixed, fixed);
}
const modified = fixed.toUTCString();
const shown = ['content-type', 'content-length', 'last-modified', 'content-range', 'accept-ranges', 'etag', 'cache-control', 'location'];
const get = (path, headers = {}, method = 'GET') => [`${method} ${path} ${JSON.stringify(headers)}`, path, { method, headers, redirect: 'manual' }];
const cases = [
  ...['/', ...Object.keys(files).map((f) => '/' + f), '/sub', '/sub/', '/none/', '/missing.txt', '/missing'].map((p) => get(p)),
  get('/a.txt', { range: 'bytes=0-3' }),
  get('/a.txt', { range: 'bytes=5-' }),
  get('/a.txt', { range: 'bytes=-4' }),
  get('/a.txt', { range: 'bytes=500-' }),
  get('/a.txt', { range: 'nonsense' }),
  get('/a.txt', { range: 'bytes=0-3', 'if-range': modified }),
  get('/a.txt', { range: 'bytes=0-3', 'if-range': new Date(0).toUTCString() }),
  get('/a.txt', { 'if-modified-since': modified }),
  get('/a.txt', { 'if-modified-since': new Date(0).toUTCString() }),
  get('/', { 'if-modified-since': modified }),
  get('/a.txt', { 'if-unmodified-since': new Date(0).toUTCString() }),
  get('/a.txt', { 'if-none-match': '*' }),
  get('/a.txt', { 'if-match': '"x"' }),
  get('/a.txt', {}, 'HEAD'),
  get('/a.txt', { 'if-modified-since': modified }, 'HEAD'),
  get('/a.txt', { range: 'bytes=0-3' }, 'HEAD'),
];

const srv = await startServer(kind, { publicDir: pub });
try {
  for (const [name, path, init] of cases) {
    const res = await fetch(srv.url + path, init);
    const headers = shown.filter((h) => res.headers.has(h)).map((h) => `${h}=${res.headers.get(h)}`).join('; ');
    console.log(`${name}: ${res.status} [${headers}] ${JSON.stringify(await res.text())}`);
  }
} finally {
  await srv.stop();
  rmSync(pub, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
