// Probe: serving record files (B5) - the Content-Type and other headers per file kind, download, HEAD, Range and
// conditional requests, thumbnails (sizes, formats, EXIF rotation), stored upload names, upload validation messages,
// protected files with file tokens (POST /api/files/token), files through a view, and the 404 answers.
// Prints one line per case so `pb` and `sb` outputs can be diffed.
// Usage: node tests/probe/files-probe.mjs [pb|sb]
// Expected differences in the diff (last checked 2026-12-22):
//  - content-length of PNG and JPEG thumbs: the encoders compress differently (pixels: tests/probe/png-thumbs-probe.mjs).
import { readdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { makePng, pngSize, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const norm = (x) => JSON.stringify(x)
  ?.replace(/"(?!fixed)[a-z0-9]{15}"/g, '"<id>"')
  .replace(/pbc_\d+/g, '<colid>')
  .replace(/_[a-z0-9]{10}\.(\w+)/g, '_<rand>.$1')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<date>');
const fid = (s) => ('fixed' + s).padEnd(15, '0').slice(0, 15);
const b64 = (s) => Buffer.from(s, 'base64');
try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);
  const show = async (label, fn) => {
    try { console.log(`${label}: ${norm(await fn())}`); }
    catch (e) { console.log(`${label}: error ${e.status} ${norm(e.response ?? String(e))}`); }
  };
  const headerNames = ['content-type', 'content-disposition', 'content-security-policy', 'cache-control', 'accept-ranges', 'content-length', 'content-range', 'x-content-type-options', 'x-frame-options'];
  // Image size from the bytes: PNG IHDR, JPEG SOFn, GIF logical screen.
  const dims = (buf) => {
    const png = pngSize(buf);
    if (png !== 'not-png') return `png ${png}`;
    if (buf.length > 10 && buf.toString('latin1', 0, 3) === 'GIF') return `gif ${buf.readUInt16LE(6)}x${buf.readUInt16LE(8)} ${buf.length} bytes`;
    if (buf.length > 4 && buf[0] === 0xff && buf[1] === 0xd8) {
      for (let i = 2; i + 9 < buf.length;) {
        if (buf[i] !== 0xff) break;
        const m = buf[i + 1], len = buf.readUInt16BE(i + 2);
        if (m >= 0xc0 && m <= 0xcf && m !== 0xc4 && m !== 0xc8 && m !== 0xcc) return `jpeg ${buf.readUInt16BE(i + 7)}x${buf.readUInt16BE(i + 5)}`;
        i += 2 + len;
      }
    }
    return null;
  };
  const brief = async (res, body = true) => {
    const h = Object.fromEntries(headerNames.filter((n) => res.headers.has(n)).map((n) => [n, res.headers.get(n)]));
    if (res.headers.has('last-modified')) h['last-modified'] = '<set>';
    if (res.headers.has('etag')) h.etag = '<set>';
    const buf = body ? Buffer.from(await res.arrayBuffer()) : null;
    const out = { status: res.status, ...h };
    if (buf) {
      const img = dims(buf);
      out.body = img ?? (h['content-type']?.startsWith('application/json') ? buf.toString('utf8')
        : buf.length > 60 || buf.includes(0) ? `${buf.length} bytes` : buf.toString('latin1'));
    }
    return out;
  };
  const get = (path, init) => fetch(srv.url + path, init).then((r) => brief(r, init?.method !== 'HEAD'));

  // ---- one record per file kind ----
  await su.collections.create({
    name: 'ffiles', type: 'base', listRule: '', viewRule: '', createRule: '',
    fields: [{ name: 'label', type: 'text' }, { name: 'doc', type: 'file', maxSelect: 1, maxSize: 10_000_000, thumbs: ['50x50', '20x0', '0x20', '30x30t', '30x30b', '30x30f'] }],
  });
  const bmp = Buffer.alloc(58);
  bmp.write('BM', 0); bmp.writeUInt32LE(58, 2); bmp.writeUInt32LE(54, 10); bmp.writeUInt32LE(40, 14); bmp.writeInt32LE(1, 18); bmp.writeInt32LE(1, 22);
  bmp.writeUInt16LE(1, 26); bmp.writeUInt16LE(24, 28); bmp.writeUInt32LE(4, 34); bmp.writeUInt8(255, 54);
  const files = {
    png: [await makePng(64, 48), 'image.png'],
    jpg: [b64('/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQH/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q=='), 'photo.jpg'],
    gif: [b64('R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7'), 'anim.gif'],
    webp: [b64('UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA=='), 'pic.webp'],
    bmp: [bmp, 'bitmap.bmp'],
    pdf: [Buffer.from('%PDF-1.4\n%\xE2\xE3\xCF\xD3\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n', 'latin1'), 'doc.pdf'],
    zip: [Buffer.concat([Buffer.from('PK\x03\x04', 'latin1'), Buffer.alloc(40, 1)]), 'archive.zip'],
    gz: [Buffer.concat([Buffer.from([0x1f, 0x8b, 8, 0]), Buffer.alloc(30, 2)]), 'data.gz'],
    mp4: [Buffer.concat([Buffer.from([0, 0, 0, 0x18]), Buffer.from('ftypmp42\0\0\0\0mp42isom', 'latin1'), Buffer.alloc(40, 3)]), 'clip.mp4'],
    mp3: [Buffer.concat([Buffer.from('ID3\x03\x00\x00\x00\x00\x00\x00', 'latin1'), Buffer.alloc(40, 4)]), 'song.mp3'],
    txt: [Buffer.from('hello world\n'), 'notes.txt'],
    utf8: [Buffer.from('héllo ✓ wörld\n'), 'unicode.txt'],
    latin1: [Buffer.from('caf\xE9 cr\xE8me\n', 'latin1'), 'latin.txt'],
    html: [Buffer.from('<!DOCTYPE html><html><body><script>alert(1)</script></body></html>'), 'page.html'],
    svg: [Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"><rect/></svg>'), 'icon.svg'],
    xml: [Buffer.from('<?xml version="1.0" encoding="UTF-8"?><root><a>1</a></root>'), 'data.xml'],
    json: [Buffer.from('{"a":1,"b":[1,2]}'), 'data.json'],
    csv: [Buffer.from('a,b,c\n1,2,3\n4,5,6\n'), 'table.csv'],
    css: [Buffer.from('body { color: red; }\n'), 'style.css'],
    js: [Buffer.from('console.log("hi");\n'), 'app.js'],
    mjs: [Buffer.from('export const x = 1;\n'), 'mod.mjs'],
    md: [Buffer.from('# Title\n\ntext\n'), 'readme.md'],
    binary: [Buffer.from([0, 1, 2, 3, 0, 5, 6, 7, 8, 9, 0, 0xff]), 'blob.bin'],
    noext: [Buffer.from('plain text without extension\n'), 'README'],
    pngAsTxt: [await makePng(10, 10), 'fake.txt'],
    txtAsPng: [Buffer.from('not really a png\n'), 'fake.png'],
    // 16x8 (red left, blue right) with EXIF orientation 6: PocketBase's thumbnailer rotates it to 8x16 first.
    exif6: [b64('/9j/4QAiRXhpZgAATU0AKgAAAAgAAQESAAMAAAABAAYAAAAAAAD/4AAQSkZJRgABAQAAAQABAAD/2wCEAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRQBAwQEBQQFCQUFCRQNCw0UFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFP/AABEIAAgAEAMBIgACEQEDEQH/xAGiAAABBQEBAQEBAQAAAAAAAAAAAQIDBAUGBwgJCgsQAAIBAwMCBAMFBQQEAAABfQECAwAEEQUSITFBBhNRYQcicRQygZGhCCNCscEVUtHwJDNicoIJChYXGBkaJSYnKCkqNDU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6g4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2drh4uPk5ebn6Onq8fLz9PX29/j5+gEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoLEQACAQIEBAMEBwUEBAABAncAAQIDEQQFITEGEkFRB2FxEyIygQgUQpGhscEJIzNS8BVictEKFiQ04SXxFxgZGiYnKCkqNTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqCg4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2dri4+Tl5ufo6ery8/T19vf4+fr/2gAMAwEAAhEDEQA/APnWvAa9+rwGv3H6Mn/M4/7gf+5j+jvpDf8AMq/7jf8AuI//2Q=='), 'rotated.jpg'],
  };
  const urls = {};
  for (const [key, [bytes, name]] of Object.entries(files)) {
    await show(`upload ${key}`, async () => {
      const fd = new FormData();
      fd.append('label', key);
      fd.append('doc', new Blob([bytes]), name);
      const r = await su.collection('ffiles').create(fd, { requestKey: null });
      urls[key] = `/api/files/ffiles/${r.id}/${r.doc}`;
      return r.doc;
    });
    if (urls[key]) await show(`get ${key}`, () => get(urls[key]));
  }
  await show('upload empty', async () => {
    const fd = new FormData();
    fd.append('doc', new Blob([]), 'empty.txt');
    const r = await su.collection('ffiles').create(fd);
    urls.empty = `/api/files/ffiles/${r.id}/${r.doc}`;
    return r.doc;
  });
  if (urls.empty) {
    await show('get empty', () => get(urls.empty));
    await show('range on empty', () => get(urls.empty, { headers: { Range: 'bytes=0-3' } }));
  }
  await show('api response x-frame-options', async () => (await fetch(srv.url + '/api/health')).headers.get('x-frame-options'));

  // ---- download, HEAD, Range, conditional ----
  for (const q of ['download=1', 'download=true', 'download=0', 'download=yes', 'download=']) {
    await show(`png ?${q}`, () => get(`${urls.png}?${q}`));
    await show(`txt ?${q}`, () => get(`${urls.txt}?${q}`));
  }
  await show('HEAD txt', () => get(urls.txt, { method: 'HEAD' }));
  await show('range 0-3', () => get(urls.txt, { headers: { Range: 'bytes=0-3' } }));
  await show('range -2', () => get(urls.txt, { headers: { Range: 'bytes=-2' } }));
  await show('range 6-', () => get(urls.txt, { headers: { Range: 'bytes=6-' } }));
  await show('range unsatisfiable', () => get(urls.txt, { headers: { Range: 'bytes=100-200' } }));
  await show('range multi', async () => {
    const res = await fetch(srv.url + urls.txt, { headers: { Range: 'bytes=0-1,3-4' } });
    const r = await brief(res, false);
    const body = (await res.text()).replaceAll(/[0-9a-f]{60}/g, '<b>');
    return { ...r, 'content-type': r['content-type']?.replace(/boundary=\w+/, 'boundary=<b>'), body };
  });
  await show('range malformed', () => get(urls.txt, { headers: { Range: 'chars=0-3' } }));
  for (const range of ['bytes=', 'bytes=-0', 'bytes=5-2', 'bytes=0-1,0-20', 'bytes=0-100', 'bytes= 2 - 3 ', 'bytes=0-1,,4-5', 'bytes=x-1', 'bytes=100-200,0-1']) {
    await show(`range "${range}"`, async () => {
      const res = await fetch(srv.url + urls.txt, { headers: { Range: range } });
      const r = await brief(res, false);
      const body = (await res.text()).replaceAll(/[0-9a-f]{60}/g, '<b>');
      return { ...r, 'content-type': r['content-type']?.replace(/boundary=\w+/, 'boundary=<b>'), body };
    });
  }
  await show('HEAD with range', () => get(urls.txt, { method: 'HEAD', headers: { Range: 'bytes=0-3' } }));
  await show('POST file url', () => get(urls.txt, { method: 'POST' }));
  await show('GET unknown api route', () => get('/api/no-such-route'));
  await show('POST unknown api route', () => get('/api/no-such-route', { method: 'POST' }));
  const lastMod = (await fetch(srv.url + urls.txt)).headers.get('last-modified');
  await show('if-match x', () => get(urls.txt, { headers: { 'If-Match': '"x"' } }));
  await show('if-match *', () => get(urls.txt, { headers: { 'If-Match': '*' } }));
  await show('if-unmodified-since old', () => get(urls.txt, { headers: { 'If-Unmodified-Since': 'Thu, 01 Jan 1998 00:00:00 GMT' } }));
  await show('if-unmodified-since now', () => get(urls.txt, { headers: { 'If-Unmodified-Since': lastMod } }));
  await show('if-range same date', () => get(urls.txt, { headers: { Range: 'bytes=0-3', 'If-Range': lastMod } }));
  await show('if-range old date', () => get(urls.txt, { headers: { Range: 'bytes=0-3', 'If-Range': 'Thu, 01 Jan 1998 00:00:00 GMT' } }));
  await show('if-range etag', () => get(urls.txt, { headers: { Range: 'bytes=0-3', 'If-Range': '"abc"' } }));
  await show('if-none-match etag', () => get(urls.txt, { headers: { 'If-None-Match': '"abc"', 'If-Modified-Since': lastMod } }));
  await show('if-modified-since rfc850', () => get(urls.txt, { headers: { 'If-Modified-Since': 'Thursday, 01-Jan-99 00:00:00 GMT' } }));
  await show('if-modified-since garbage', () => get(urls.txt, { headers: { 'If-Modified-Since': 'yesterday' } }));
  await show('if-modified-since', async () => {
    const lm = (await fetch(srv.url + urls.txt)).headers.get('last-modified');
    return get(urls.txt, { headers: { 'If-Modified-Since': lm ?? 'Thu, 01 Jan 2099 00:00:00 GMT' } });
  });
  await show('if-modified-since old', () => get(urls.txt, { headers: { 'If-Modified-Since': 'Thu, 01 Jan 1998 00:00:00 GMT' } }));
  await show('if-none-match *', () => get(urls.txt, { headers: { 'If-None-Match': '*' } }));

  // ---- thumbnails ----
  for (const t of ['100x100', '50x50', '20x0', '0x20', '30x30t', '30x30b', '30x30f', '33x33', '0x0', 'abc', '50x50x']) {
    await show(`png thumb ${t}`, () => get(`${urls.png}?thumb=${t}`));
  }
  await show('png thumb 50x50 again (cached)', () => get(`${urls.png}?thumb=50x50`));
  await show('png thumb + download', () => get(`${urls.png}?thumb=50x50&download=1`));
  for (const k of ['jpg', 'gif', 'webp', 'bmp', 'svg', 'txt', 'pngAsTxt', 'txtAsPng', 'exif6']) await show(`${k} thumb 50x50`, () => get(`${urls[k]}?thumb=50x50`));
  await show('exif6 thumb 20x0', () => get(`${urls.exif6}?thumb=20x0`));
  await show('exif6 thumb 30x30f', () => get(`${urls.exif6}?thumb=30x30f`));
  await show('png thumb HEAD', () => get(`${urls.png}?thumb=30x30t`, { method: 'HEAD' }));

  // ---- not found ----
  const anyId = urls.txt.split('/')[4];
  await show('unknown collection', () => get(`/api/files/nope/${anyId}/notes.txt`));
  await show('unknown record', () => get(`/api/files/ffiles/${fid('nope')}/x.txt`));
  await show('unknown file', () => get(`/api/files/ffiles/${anyId}/other.txt`));
  await show('file of another record', () => get(`/api/files/ffiles/${urls.png.split('/')[4]}/${urls.txt.split('/')[5]}`));
  await show('traversal', () => get(`/api/files/ffiles/${anyId}/..%2F..%2Fdata.db`));
  await show('thumbs dir name', () => get(`/api/files/ffiles/${urls.png.split('/')[4]}/thumbs_${urls.png.split('/')[5]}`));

  // ---- stored names (PocketBase's normalizeName) ----
  await su.collections.create({
    name: 'fnames', type: 'base', listRule: '', viewRule: '', createRule: '',
    fields: [{ name: 'f', type: 'file', maxSelect: 1, maxSize: 10_000_000 }],
  });
  // The random part is masked; a stem of 10-12 characters is a short name plus its 10 random characters.
  const masked = (n) => {
    const m = /^(.*)_[a-z0-9]{10}((?:\.[^]*)?)$/.exec(n);
    if (!m) return n;
    const stem = m[1].length >= 10 && m[1].length <= 12 ? m[1].slice(0, -10) + '<r10>' : m[1];
    return `${stem}_<rand>${m[2]} (len ${n.length})`;
  };
  const text = Buffer.from('some text\n');
  const nameCases = [
    ['MyFile.TXT', text], ['a.b.c.png', await makePng(2, 2)], ['archive.tar.gz', files.gz[0]], ['x.png', await makePng(2, 2)],
    ['ab.txt', text], ['abc.txt', text], ['naïve café.txt', text], ['my file (1).png', await makePng(2, 2)],
    ['file.' + 'x'.repeat(30), text], ['.hidden', text], ['trailing.', text], ['MyHTMLParser.js', text], ['camelCaseName.md', text],
    ['UPPER_CASE_NAME.txt', text], ['with-dash_and.dots.v2.txt', text], ['a'.repeat(150) + '.txt', text], ['ext with space.t x t', text],
    ['weird.p#g', text], ['emoji😀.txt', text], ['noext', await makePng(2, 2)], ['noext2', Buffer.from([0, 1, 2, 3])],
    ['data', Buffer.from('{"a":[1,2]}')], ['x'.repeat(350) + '.txt', text], ['ü.txt', text], ['Ünïcödé.PNG', await makePng(2, 2)],
    ['file.tar.gz.exe', text], ['...dots...txt', text], ['dir/sub/name.txt', text], ['C:\\dir\\win.txt', text], ['a\u0000b.txt', text],
  ];
  for (const [original, bytes] of nameCases) {
    await show(`name ${JSON.stringify(original.length > 40 ? original.slice(0, 12) + `...(${original.length})` : original)}`, async () => {
      const fd = new FormData();
      fd.append('f', new Blob([bytes]), original);
      return masked((await su.collection('fnames').create(fd)).f);
    });
  }

  // ---- upload validation ----
  await su.collections.create({
    name: 'flimits', type: 'base', listRule: '', viewRule: '', createRule: '',
    fields: [
      { name: 'small', type: 'file', maxSelect: 1, maxSize: 10 },
      { name: 'typed', type: 'file', maxSelect: 1, mimeTypes: ['image/png', 'application/x-gzip', 'text/plain', 'Application/JSON'] },
      { name: 'two', type: 'file', maxSelect: 2 },
      { name: 'one', type: 'file', maxSelect: 1 },
    ],
  });
  const upload = (field, parts) => async () => {
    const fd = new FormData();
    for (const [bytes, name] of parts) fd.append(field, new Blob([bytes]), name);
    const r = await su.collection('flimits').create(fd);
    return Array.isArray(r[field]) ? r[field].map(masked) : masked(r[field]);
  };
  await show('too big', upload('small', [[Buffer.from('more than ten bytes'), 'Big File.txt']]));
  await show('exactly max size', upload('small', [[Buffer.from('ten bytes!'), 'ok.txt']]));
  await show('typed png', upload('typed', [[await makePng(2, 2), 'a.png']]));
  await show('typed gz via alias', upload('typed', [[files.gz[0], 'a.gz']]));
  await show('typed text (charset)', upload('typed', [[text, 'a.txt']]));
  await show('typed json (mixed case)', upload('typed', [[Buffer.from('{"a":1}'), 'a.json']]));
  await show('typed jpeg refused', upload('typed', [[files.jpg[0], 'My Photo.jpg']]));
  await show('typed html refused', upload('typed', [[files.html[0], 'page.html']]));
  await show('typed html named png', upload('typed', [[files.html[0], 'page.png']]));
  await show('two files', upload('two', [[text, 'a.txt'], [text, 'b.txt']]));
  await show('three files in two', upload('two', [[text, 'a.txt'], [text, 'b.txt'], [text, 'c.txt']]));
  await show('two files in one', upload('one', [[text, 'a.txt'], [text, 'b.txt']]));
  await show('too many and too big', async () => {
    const fd = new FormData();
    for (const n of ['a.txt', 'b.txt', 'c.txt']) fd.append('two', new Blob([Buffer.alloc(20, 'x')]), n);
    fd.append('small', new Blob([Buffer.from('more than ten bytes')]), 'big.txt');
    return (await su.collection('flimits').create(fd)).id;
  });

  // ---- how uploads combine with the current files on update ----
  const base = await su.collection('flimits').create((() => {
    const fd = new FormData();
    fd.append('two', new Blob([text]), 'first.txt');
    fd.append('one', new Blob([text]), 'only.txt');
    return fd;
  })());
  const update = (build) => async () => {
    const fd = new FormData();
    build(fd);
    const r = await su.collection('flimits').update(base.id, fd);
    return { two: r.two.map(masked), one: masked(r.one) };
  };
  await show('update: upload to a multi field by its name', update((fd) => fd.append('two', new Blob([text]), 'second.txt')));
  await show('update: upload with field+', update((fd) => fd.append('two+', new Blob([text]), 'third.txt')));
  await show('update: upload with +field', update((fd) => fd.append('+two', new Blob([text]), 'zero.txt')));
  await show('update: names plus an upload', async () => {
    const cur = await su.collection('flimits').getOne(base.id);
    return update((fd) => { fd.append('two', cur.two[0]); fd.append('two', new Blob([text]), 'kept.txt'); })();
  });
  await show('update: single field replaced', update((fd) => fd.append('one', new Blob([text]), 'new.txt')));
  await show('update: single field with field+', update((fd) => fd.append('one+', new Blob([text]), 'plus.txt')));
  await show('update: unknown file name (json)', () => su.collection('flimits').update(base.id, { two: ['nope.txt'] }));
  await show('update: unknown file name (form)', update((fd) => fd.append('two', 'nope.txt')));
  await show('update: remove with field-', async () => {
    const cur = await su.collection('flimits').getOne(base.id);
    const r = await su.collection('flimits').update(base.id, { 'two-': [cur.two[0]] });
    return r.two.map(masked);
  });

  // ---- file tokens and protected files ----
  await show('file token (guest)', () => guest.files.getToken());
  await show('file token (superuser)', async () => typeof (await su.files.getToken()));
  const user = async (n) => {
    await guest.collection('users').create({ id: fid(n), email: `${n}@example.test`, password: 'Password-123', passwordConfirm: 'Password-123' });
    const c = new PocketBase(srv.url);
    c.autoCancellation(false);
    await c.collection('users').authWithPassword(`${n}@example.test`, 'Password-123');
    return c;
  };
  const u1 = await user('u1'), u2 = await user('u2');
  await show('file token (user)', async () => typeof (await u1.files.getToken()));
  const usersId = (await su.collections.getOne('users')).id;
  await su.collections.create({
    name: 'fprot', type: 'base', listRule: 'owner = @request.auth.id', viewRule: 'owner = @request.auth.id', createRule: '',
    fields: [{ name: 'owner', type: 'relation', collectionId: usersId, maxSelect: 1 }, { name: 'pub', type: 'file', maxSelect: 1 },
      { name: 'sec', type: 'file', maxSelect: 2, protected: true, thumbs: ['20x20'] }],
  });
  const fd = new FormData();
  fd.append('id', fid('prot1'));
  fd.append('owner', fid('u1'));
  fd.append('pub', new Blob(['public part\n']), 'pub.txt');
  fd.append('sec', new Blob(['secret part\n']), 'sec.txt');
  fd.append('sec', new Blob([await makePng(40, 40)]), 'sec.png');
  const prot = await su.collection('fprot').create(fd);
  const secTxt = `/api/files/fprot/${prot.id}/${prot.sec[0]}`, secPng = `/api/files/fprot/${prot.id}/${prot.sec[1]}`;
  const t = { su: await su.files.getToken(), u1: await u1.files.getToken(), u2: await u2.files.getToken() };
  await show('protected, no token', () => get(secTxt));
  await show('protected, owner token', () => get(`${secTxt}?token=${t.u1}`));
  await show('protected, other user token', () => get(`${secTxt}?token=${t.u2}`));
  await show('protected, superuser token', () => get(`${secTxt}?token=${t.su}`));
  await show('protected, superuser auth header', () => get(secTxt, { headers: { Authorization: su.authStore.token } }));
  await show('protected, owner auth header', () => get(secTxt, { headers: { Authorization: u1.authStore.token } }));
  await show('protected, auth token as ?token', () => get(`${secTxt}?token=${u1.authStore.token}`));
  await show('protected, garbage token', () => get(`${secTxt}?token=abc.def.ghi`));
  await show('protected, empty token', () => get(`${secTxt}?token=`));
  await show('protected thumb, owner token', () => get(`${secPng}?thumb=20x20&token=${t.u1}`));
  await show('protected download, owner token', () => get(`${secPng}?download=1&token=${t.u1}`));
  await show('unprotected, rule-restricted, no token', () => get(`/api/files/fprot/${prot.id}/${prot.pub}`));
  await show('unprotected, garbage token', () => get(`/api/files/fprot/${prot.id}/${prot.pub}?token=x`));
  await show('sdk getURL with token', async () => (await fetch(u1.files.getURL(prot, prot.sec[0], { token: t.u1 }))).status);

  await su.collections.create({ name: 'fprotview', type: 'view', listRule: '', viewRule: '', viewQuery: 'SELECT id, sec FROM fprot' });
  await show('protected through a public view, no token', () => get(`/api/files/fprotview/${prot.id}/${prot.sec[0]}`));
  await su.collections.create({ name: 'fprotview2', type: 'view', viewRule: 'id = "nope"', viewQuery: 'SELECT id, sec FROM fprot' });
  await show('protected through a closed view, owner token', () => get(`/api/files/fprotview2/${prot.id}/${prot.sec[0]}?token=${t.u1}`));
  await show('protected through a closed view, superuser token', () => get(`/api/files/fprotview2/${prot.id}/${prot.sec[0]}?token=${t.su}`));

  await su.collections.create({
    name: 'fctx', type: 'base', listRule: '@request.context = "protectedFile"', viewRule: '@request.context = "protectedFile"', createRule: '',
    fields: [{ name: 'sec', type: 'file', maxSelect: 1, protected: true }],
  });
  const fd2 = new FormData();
  fd2.append('id', fid('ctx1'));
  fd2.append('sec', new Blob(['ctx secret\n']), 'ctx.txt');
  const ctx = await su.collection('fctx').create(fd2);
  await show('context rule: record view', () => guest.collection('fctx').getOne(ctx.id));
  await show('context rule: protected file, no token', () => get(`/api/files/fctx/${ctx.id}/${ctx.sec}`));

  await su.collections.create({ name: 'fnull', type: 'base', fields: [{ name: 'sec', type: 'file', maxSelect: 1, protected: true }] });
  const fd3 = new FormData();
  fd3.append('sec', new Blob(['null rule\n']), 'nullrule.txt');
  const nul = await su.collection('fnull').create(fd3);
  await show('null view rule: user token', () => get(`/api/files/fnull/${nul.id}/${nul.sec}?token=${t.u1}`));
  await show('null view rule: superuser token', () => get(`/api/files/fnull/${nul.id}/${nul.sec}?token=${t.su}`));

  // files that are gone from the disk (a data folder that came without its storage, for example): the field can still be
  // emptied, replaced and deleted with its record
  await su.collections.create({ id: 'fixedlost000000', name: 'flost', type: 'base', viewRule: '', fields: [{ name: 'f', type: 'file', maxSelect: 5 }] });
  const lose = (id) => { for (const f of readdirSync(join(srv.dataDir, 'storage', 'fixedlost000000', id))) rmSync(join(srv.dataDir, 'storage', 'fixedlost000000', id, f), { recursive: true }); };
  const onDisk = (id) => { try { return readdirSync(join(srv.dataDir, 'storage', 'fixedlost000000', id)).filter((f) => !f.endsWith('.attrs')).length; } catch { return 0; } };
  const withFiles = async (s) => { const form = new FormData(); form.append('id', fid(s)); for (const n of ['first', 'second', 'third']) form.append('f', new Blob([n]), `${n}.txt`); return su.collection('flost').create(form); };
  for (const [what, change] of [['one file removed', (r) => ({ 'f-': r.f[1] })], ['all files removed', () => ({ f: [] })], ['the files replaced', () => { const form = new FormData(); form.append('f', new Blob(['new']), 'newer.txt'); return form; }]]) {
    const r = await withFiles(`lost${what.length}`); lose(r.id);
    await show(`lost files, ${what}`, async () => (await su.collection('flost').update(r.id, change(r))).f);
    await show(`lost files, ${what}: the record and the disk`, async () => [(await su.collection('flost').getOne(r.id)).f, onDisk(r.id)]);
    await show(`lost files, ${what}: the record deleted`, () => su.collection('flost').delete(r.id));
  }
} finally {
  await srv.stop();
}
