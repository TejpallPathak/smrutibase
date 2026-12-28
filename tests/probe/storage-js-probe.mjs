// Probe: the storage on disk at its edges, through $filesystem.local in a JavaScript hook (T6, B69), on both servers:
//   names    42 file names, most of which a disk can't hold as they are (they are escaped there, and listed as given)
//   copies   from and to odd places
//   attrs    the side file (<name>.attrs) with 33 contents, damaged ones too, as attributes, list, read and copy see it
//   folders  prefixes, empty folders, files where a folder is and the reverse
//   thumbs   every size format
//   deep     a folder whose path is far longer than the 260 characters Windows takes without a special form
//   closed   after close()
// Temporary file names in the errors are masked.
//
// Usage: node tests/probe/storage-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { makePng, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooks = mkdtempSync(join(tmpdir(), `${kind}-storage-hooks-`));
const work = mkdtempSync(join(tmpdir(), `${kind}-storage-`));
writeFileSync(join(work, 'picture.png'), await makePng(20, 12));
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
routerAdd('GET', '/storage/{group}', (e) => {
  const group = e.request.pathValue('group');
  const dir = $os.getenv('PROBE_WORK') + '/' + group;
  $os.mkdirAll(dir, 0o755);
  const fs = $filesystem.local(dir);
  const out = [];
  const back = dir.replaceAll('/', '\\');
  const mask = (s) => s.replaceAll(dir, '<dir>').replaceAll(back, '<dir>').replace(/\.[0-9a-f]{16}\.tmp/g, '.<n>.tmp');
  // Go's json words this one of two ways, chosen once for each process
  const line = (label, fn) => {
    let text;
    try { const v = fn(); text = v === undefined ? 'done' : JSON.stringify(v); } catch (err) { text = 'throws ' + String(err).replace('unable to', 'cannot'); }
    out.push(label + ' => ' + mask(text));
  };
  const show = (n) => JSON.stringify(n.length > 40 ? n.slice(0, 5) + '...' + n.length : n);
  const short = (k) => k.length > 60 ? k.length : k;
  const put = (k, t) => fs.upload(toBytes(t ?? 'text'), k);
  const read = (k) => { const r = fs.getReader(k); try { return toString(r); } finally { r.close(); } };
  const keys = (p) => fs.list(p).map((o) => short(o.key));

  if (group === 'names') {
    const names = ['a.txt', 'sub/b.txt', 'a:b', 'a?b*c', 'q"q', '<x>', 'p|p', 'back\\slash', 'tab\tx', 'nl\nx', 'nul\u0000x', 'end/', '//x', 'a//b', 'a/../b', '../out', 'a/..', '..', '.', '',
      '/', '/abs', 'ü/é 😀.txt', 'sp ace ', 'dot.', 'x__0x41__y', '__0x', '__0xZZ__', '__0x-41__', '__0x110000__', '__0xd800__', 'a.attrs', 'A.TXT', 'x'.repeat(240), 'x'.repeat(300), '\ud800x', '%41', 'a/./b',
      '..a/b', 'a../b', 'a.. /b', 'trail../'];
    for (const n of names) line(show(n), () => { put(n); const a = fs.attributes(n); return [fs.exists(n), a.contentType, a.size]; });
    for (const p of ['', 'a', 'sub', 'sub/', 'a/', 'x__', 'x_', '__', 'ü', 'end', '/', '//', '..', 'nothing']) line('list ' + show(p), () => keys(p));
    line('on the disk', () => $os.readDir(dir).map((f) => short(f.name())).filter((n) => !String(n).endsWith('.attrs')));
    for (const n of names) line('delete ' + show(n), () => { fs.delete(n); return fs.exists(n); });
    line('what is left', () => keys(''));
  }

  if (group === 'copies') {
    for (const [a, b] of [['a.txt', 'b.txt'], ['a.txt', 'a.txt'], ['a.txt', 'n/e/w.txt'], ['missing', 'x'], ['a.txt', ''], ['a.txt', '../x'], ['', 'x'], ['a.txt', 'c:d'], ['a.txt', 'a.txt/x'], ['a.txt', 'n'], ['n', 'z'], ['a.txt', 'x.attrs']])
      line('copy ' + JSON.stringify([a, b]), () => { put('a.txt'); fs.copy(a, b); const c = fs.attributes(b); return [c.contentType, c.metadata, read(b)]; });
  }

  if (group === 'attrs') {
    const attributes = (k) => { const a = fs.attributes(k); return [a.contentType, a.cacheControl, a.metadata, a.md5, a.md5 === null]; };
    $os.writeFile(dir + '/none', 'text', 0o644);
    line('no side file', () => attributes('none'));
    line('no side file, copied', () => { fs.copy('none', 'none2'); return attributes('none2'); });
    const contents = ['{', '', ' ', '[]', 'null', '5', 'true', '{"user.content_type": 5}', '{"user.content_type":null}', '{"USER.content_type":"text/x"}', '{"user.content_type":"text/x","md5":"zz"}', '{"md5":"AAAA"}', '{"md5":"AAA"}',
      '{"md5":"A==="}', '{"md5":"AA==x"}', '{"md5":"AA AA"}', '{"md5":"AA\\nAA"}', '{"md5":"AA\\rAA"}', '{"md5":"AAAA*AAA"}', '{"md5":"AB=="}', '{"md5":true}', '{"md5":[1,2]}', '{"md5":""}', '{"md5":null}',
      '{"user.metadata":{"a":1}}', '{"user.metadata":{"a":null}}', '{"user.metadata":[]}', '{"user.metadata":null}', '{"user.metadata":{"original-filename":"n.txt"}}', '{"user.metadata":{"a":"b","a":"c"}}',
      '{"user.content_type":"a"} x', '{"user.content_type":"a","user.content_type":"b"}', '{"user.content_type":5,"md5":"zz"'];
    contents.forEach((text, i) => {
      const name = 'f' + i; // a file of its own: a server remembers the type of one that stays the same
      $os.writeFile(dir + '/' + name, 'text ' + i, 0o644);
      $os.writeFile(dir + '/' + name + '.attrs', text, 0o644);
      line('attributes ' + text, () => attributes(name));
      line('  list', () => fs.list(name).filter((o) => o.key === name).map((o) => [o.key, o.md5, o.size]));
      line('  read', () => read(name));
      line('  copy', () => { fs.copy(name, name + '-copy'); return attributes(name + '-copy'); });
    });
  }

  if (group === 'folders') {
    for (const k of ['a/1', 'a/2', 'a/b/3', 'a/b/4', 'ab/5', 'a', 'b', 'c/d/e/f', 'c/d/e/g', 'ü/1', 'x:y/1', 'x:y/2']) line('put ' + k, () => put(k));
    line('isEmptyDir', () => ['a', 'a/', 'a/b', 'c', 'c/d', 'nothing', '', 'b', 'ü', 'x:y'].map((d) => [d, fs.isEmptyDir(d)]));
    for (const p of ['a/b', 'nothing', 'x:y/', 'c/', 'ü', 'a/', '']) line('deletePrefix ' + JSON.stringify(p), () => { const errors = fs.deletePrefix(p); return [String(errors), errors.length, keys(''), fs.isEmptyDir(p)]; });
    line('on the disk', () => $os.readDir(dir).map((f) => f.name()));
    line('delete an empty folder', () => { $os.mkdirAll(dir + '/empty/x', 0o755); fs.delete('empty/x'); return $os.readDir(dir + '/empty').length; });
    line('delete a full folder', () => { put('full/x'); fs.delete('full'); });
    line('delete twice', () => { put('t'); fs.delete('t'); fs.delete('t'); });
    line('exists', () => [fs.exists('full'), fs.exists('full/'), fs.exists('full/x')]);
    line('attributes of a folder', () => fs.attributes('full'));
    line('reader of a folder', () => fs.getReader('full'));
    line('upload over a folder', () => put('full'));
    line('upload below a file', () => put('full/x/y'));
    line('uploadFile', () => { fs.uploadFile($filesystem.fileFromBytes('text', 'Näme ß.TXT'), 'up/k'); const a = fs.attributes('up/k'); return [a.contentType, a.metadata, a.size]; });
    line('uploadFile below a file', () => fs.uploadFile($filesystem.fileFromBytes('text', 'x'), 'full/x/y'));
  }

  if (group === 'thumbs') {
    fs.upload($os.readFile($os.getenv('PROBE_WORK') + '/picture.png'), 'p.png');
    line('of a text', () => { put('n.txt'); fs.createThumb('n.txt', 'thumbs/n', '10x10'); });
    line('of a missing file', () => fs.createThumb('missing', 'thumbs/m', '10x10'));
    for (const size of ['5x5', '5x5t', '5x5b', '5x5f', '0x5', '5x0', '0x0', 'x', '5', '-5x5', '5x5z', ' 5x5', '5X5', '']) line(JSON.stringify(size), () => {
      fs.createThumb('p.png', 'thumbs/p' + size, size);
      const a = fs.attributes('thumbs/p' + size);
      return [a.contentType, a.size > 0, a.metadata]; // the sizes differ: see png-thumbs-probe.mjs, which compares the pixels
    });
    line('below a file', () => fs.createThumb('p.png', 'n.txt/x', '5x5'));
  }

  if (group === 'deep') {
    const long = Array.from({ length: 12 }, (_, i) => 'a-folder-with-a-long-name-' + i).join('/');
    line('put', () => { put(long + '/a.txt'); return [fs.exists(long + '/a.txt'), read(long + '/a.txt')]; });
    line('copy', () => { fs.copy(long + '/a.txt', long + '/b.txt'); return fs.list(long).map((o) => o.key.length); });
    line('delete', () => { fs.delete(long + '/a.txt'); return fs.list(long).map((o) => o.key.length); });
    const other = $filesystem.local(dir + '/' + long + '/storage');
    line('a storage in it', () => { other.upload(toBytes('text'), 'x/y.txt'); other.delete('x/y.txt'); return [other.isEmptyDir('x'), other.exists('x/y.txt')]; });
    other.close();
    const os = dir + '/os/' + long;
    line('$os', () => {
      $os.mkdirAll(os, 0o755);
      $os.writeFile(os + '/a.txt', 'text', 0o644);
      $os.rename(os + '/a.txt', os + '/b.txt');
      const names = $os.readDir(os).map((f) => f.name());
      const size = $os.stat(os + '/b.txt').size();
      $os.remove(os + '/b.txt');
      return [names, size, $os.readDir(os).length];
    });
    line('$os.removeAll', () => { $os.removeAll(dir + '/os'); return $os.readDir(dir).map((f) => f.name()); });
    line('deletePrefix', () => { const errors = fs.deletePrefix('a-folder-with-a-long-name-0'); return [String(errors), keys('')]; });
  }

  fs.close();
  if (group === 'closed') for (const [name, run] of Object.entries({
    exists: () => fs.exists('x'), attributes: () => fs.attributes('x'), list: () => fs.list(''), upload: () => put('x'), copy: () => fs.copy('x', 'y'), delete: () => fs.delete('x'),
    deletePrefix: () => String(fs.deletePrefix('x')), isEmptyDir: () => fs.isEmptyDir('x'), getReader: () => fs.getReader('x'), close: () => fs.close(),
  })) line(name, run);
  return e.json(200, out);
});

routerAdd('GET', '/local', (e) => {
  const work = $os.getenv('PROBE_WORK');
  $os.writeFile(work + '/a-file', 'x', 0o644);
  return e.json(200, ['', '.', work + '/made/a/b', work + '/a-file', work + '/a-file/b', work + '/nul\u0000x'].map((p) => {
    let text;
    try { const fs = $filesystem.local(p); text = 'made, exists: ' + fs.exists('nothing-here'); fs.close(); } catch (err) { text = 'throws ' + String(err); }
    return JSON.stringify(p.replace(work, '<dir>')) + ' => ' + text.replaceAll(work, '<dir>').replaceAll(work.replaceAll('/', '\\'), '<dir>');
  }));
});
`);

const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`, '--hooksWatch=false'], env: { PROBE_WORK: work.replaceAll('\\', '/') } });
try {
  for (const path of ['/storage/names', '/storage/copies', '/storage/attrs', '/storage/folders', '/storage/thumbs', '/storage/deep', '/storage/closed', '/local']) {
    const res = await fetch(srv.url + path);
    console.log(`== ${path} ${res.status}`);
    const body = await res.json();
    for (const l of Array.isArray(body) ? body : [JSON.stringify(body)]) console.log(l);
  }
} finally {
  await srv.stop();
  for (const d of [hooks, work]) rmSync(d, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
