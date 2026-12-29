// The files area with the files on S3, a storage of its own for each server; at the end both have the same objects.
import { startS3 } from '../../lib/s3.mjs';
import * as files from './files.mjs';

let s3 = {};
export const cleanup = async () => { await Promise.all(Object.values(s3).map((s) => s.stop())); };
export const share = 0.5;
export async function prepare(p, r) {
  for (const kind of ['pb', 'sb']) s3[kind] = await startS3({ buckets: ['files'] });
  await files.prepare(p, r);
  await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: (s) => ({ s3: { enabled: true, bucket: 'files', region: s3[s.kind].region, endpoint: s3[s.kind].url, accessKey: s3[s.kind].accessKey, secret: s3[s.kind].secret, forcePathStyle: true } }) }, { check: false });
  p.records = [];
}
// a stored file's name ends with ten letters of the server's own; a name with nothing left of it is made up entirely
const own = (text) => text.replace(/_[a-z0-9]{10}(?=[./ ]|$)/gm, '_<random>').replace(/(^|\/|\d[tbf]?_|thumbs_)[a-z0-9]{10,13}(?=_<random>)/gm, '$1<random>');
/** What one server asked of its storage since the last call. A thumb's size is its compressor's. */
const asked = (p, s) => own(s3[s.kind].log.splice(0).map((e) => `${e.method} ${decodeURIComponent(e.url)} ${e.status} ${e.headers['content-type'] ?? ''} ${e.headers.range ?? ''} ${/^(PUT|POST)$/.test(e.method) && !/thumbs_/.test(e.url) ? e.size : ''}`).join('\n')).split('\n').sort().join('\n');
export async function step(p, r, i) {
  await files.step(p, r, i);
  // files are deleted after the answer: until both have asked the same number of times and nothing more comes
  for (let i = 0, last = -1; i < 1200; i++) { const n = ['pb', 'sb'].map((k) => s3[k].log.length); if (n[0] === n[1] && n[0] === last) break; last = n[0] === n[1] ? n[0] : -1; await new Promise((next) => setTimeout(next, 25)); }
  const [a, b] = [asked(p, p.pb), asked(p, p.sb)];
  if (a !== b) p.differs(`what was asked of S3 at step ${i}`, `200 ${a}`, `200 ${b}`, {}, `s3 ${shape(a, b)}`);
}
const shape = (a, b) => { let i = 0; while (i < a.length && a[i] === b[i]) i++; return `${a.slice(Math.max(0, i - 20), i + 20)} | ${b.slice(Math.max(0, i - 20), i + 20)}`.replace(/[a-z0-9]{15}/g, '<id>').replace(/\d+/g, '#').replace(/\n/g, ' '); };
export async function finish(p) {
  const list = (s) => s3[s.kind].keys('files').map(own).sort().join('\n'), [a, b] = [list(p.pb), list(p.sb)]; p.count += a.split('\n').length;
  if (a !== b) p.differs('the objects in the end', `200 ${a}`, `200 ${b}`, {});
}
