// Bytes between a hook and Go: every kind of value a script can give a Go method that wants a []byte (an array, typed
// arrays, a view of a part, an ArrayBuffer, a DataView, a Buffer, what toBytes returns, text, odd values), given to every
// method that reads into it, and to those that write it. goja shares the memory of a typed array with Go, so
// file.read(new Uint8Array(1024)) fills the array; an ordinary array is only copied on its way to Go.
// Usage: node tests/probe/buffers-js-probe.mjs pb|sb
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const W = realpathSync.native(mkdtempSync(join(tmpdir(), 'probe-buffers-')));
for (const d of ['hooks', 'work', 'store']) mkdirSync(join(W, d));

// name: [the value, how to look at it afterwards]
const buffers = {
  'an array': ['[1, 2, 3, 4, 5, 6, 7, 8]', 'S(b)'],
  'Uint8Array': ['new Uint8Array(8)', '"" + b'],
  'Uint8Array with values': ['new Uint8Array([9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9])', '"" + b'],
  'a part of one': ['(() => { const all = new Uint8Array(12); const part = all.subarray(2, 8); part.all = all; return part })()', '"" + b + " of " + b.all'],
  'Uint8ClampedArray': ['new Uint8ClampedArray(6)', '"" + b'],
  'Int8Array': ['new Int8Array(6)', '"" + b'],
  'Uint16Array': ['new Uint16Array(4)', '"" + b'],
  'Int32Array with values': ['new Int32Array([1, -1, 70000])', '"" + b'],
  'Float64Array': ['new Float64Array([1.5, 0])', '"" + new Uint8Array(b.buffer)'],
  'ArrayBuffer': ['new ArrayBuffer(8)', '"" + new Uint8Array(b)'],
  'DataView': ['(() => { const all = new Uint8Array(12); const v = new DataView(all.buffer, 3, 5); v.all = all; return v })()', '"" + b.all'],
  'Buffer': ['Buffer.from("........")', 'b.toString("hex")'],
  'toBytes': ['toBytes("........")', 'S(b)'],
  'toBytes, longer': ['toBytes("some more than the text")', 'S(b)'],
  'nothing in it': ['new Uint8Array(0)', '"" + b'],
  'an empty array': ['[]', 'S(b)'],
  'text': ['"......"', 'b'],
  'null': ['null', 'S(b)'],
  'undefined': ['undefined', 'S(b)'],
  'a Set': ['new Set([1, 2, 3])', 'S([...b])'],
  'a number': ['5', 'S(b)'],
  'an object': ['({ length: 3 })', 'S(b)'],
  'true': ['true', 'S(b)'],
  'odd elements': ['[1.9, -1, 256, "7", null, "x", 1e30, NaN]', 'S(b)'],
};
// name: what is opened, and which method reads
const readers = {
  'a file': ['$os.openInRoot(W + "/work", "text.txt")', 'r.read(b)'],
  'a file, from the 5th byte': ['$os.openInRoot(W + "/work", "text.txt")', 'r.readAt(b, 4)'],
  'a file, near its end': ['$os.openInRoot(W + "/work", "text.txt")', 'r.readAt(b, 9)'],
  'bytes': ['$filesystem.fileFromBytes("hello world", "a.txt").reader.open()', 'r.read(b)'],
  'bytes, from the 5th': ['$filesystem.fileFromBytes("hello world", "a.txt").reader.open()', 'r.readAt(b, 4)'],
  'a file by its path': ['$filesystem.fileFromPath(W + "/work/text.txt").reader.open()', 'r.read(b)'],
  'the storage': ['fs.getReader("k.txt")', 'r.read(b)'],
};
// name: a call with the value, and what it gives
const takers = {
  'write': 'const f = root.create("w.txt"); try { return T(() => f.write(b)) } finally { f.close() }',
  'writeAt': 'const f = root.create("w.txt"); try { return T(() => f.writeAt(b, 2)) } finally { f.close() }',
  '$os.writeFile': 'return T(() => $os.writeFile(W + "/work/w.txt", b, 0o644))',
  'fileFromBytes': 'return T(() => { const f = $filesystem.fileFromBytes(b, "a.bin"); const r = f.reader.open(); try { return f.size + " " + S(toBytes(r)) } finally { r.close() } })',
  'upload': 'return T(() => { fs.upload(b, "u.bin"); const r = fs.getReader("u.bin"); try { return S(toBytes(r)) } finally { r.close() } })',
  'toString': 'return T(() => toString(b))',
  'toBytes': 'return T(() => S(toBytes(b)))',
};

writeFileSync(join(W, 'hooks', 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => {
  const { W, code } = e.requestInfo().body
  const S = (v) => { if (v === null || v === undefined) return String(v); try { return typeof v === "object" ? JSON.stringify(v) : String(v) } catch (err) { return "(json: " + err + ")" } }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "ok" : S(v) } catch (err) { return "throws " + String(err) } }
  const root = $os.openRoot(W + "/work"), fs = $filesystem.local(W + "/store")
  try { return e.string(200, String(new Function("W", "S", "T", "root", "fs", code)(W, S, T, root, fs))) } catch (err) { return e.string(200, "throws " + String(err)) } finally { root.close(); fs.close() }
}, $apis.requireSuperuserAuth())
// what the request itself sent, which can be read once
routerAdd("POST", "/body/{buffer}", (e) => {
  const code = { ${Object.entries(buffers).map(([n, [make, look]]) => `${JSON.stringify(encodeURIComponent(n))}: () => { const b = ${make}; return [b, () => ${look}] }`).join(',\n    ')} }
  const S = JSON.stringify, T = (fn) => { try { return S(fn()) } catch (err) { return "throws " + String(err) } }
  const [b, look] = code[encodeURIComponent(e.request.pathValue("buffer"))]()
  if (e.request.header.get("content-type").startsWith("multipart/")) {
    const part = e.request.multipartReader().nextPart()
    return e.string(200, T(() => part.read(b)) + " " + look())
  }
  return e.string(200, T(() => e.request.body.read(b)) + " " + look() + " | then " + T(() => e.request.body.read(new Uint8Array(100))))
}, $apis.requireSuperuserAuth())
`);

const srv = await startServer(process.argv[2] ?? 'pb', { extraArgs: [`--hooksDir=${join(W, 'hooks')}`] });
try {
  const auth = await (await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json();
  const run = async (code) => (await (await fetch(srv.url + '/run', { method: 'POST', headers: { 'content-type': 'application/json', authorization: auth.token }, body: JSON.stringify({ W, code }), signal: AbortSignal.timeout(120_000) })).text()).replaceAll('\\', '/').replaceAll(W.replaceAll('\\', '/'), '<W>');
  writeFileSync(join(W, 'work', 'text.txt'), 'hello world');
  await run('fs.upload("hello world", "k.txt")');
  for (const [kind, [make, look]] of Object.entries(buffers)) {
    console.log(`== ${kind}`);
    for (const [from, [open, read]] of Object.entries(readers))
      console.log(`${from}: ${await run(`const r = ${open}, b = ${make}; try { return T(() => ${read}) + " " + (${look}) + " | then " + T(() => ${read}) + " " + (${look}) } finally { r.close() }`)}`);
    for (const type of ['text/plain', 'multipart/form-data; boundary=x'])
      console.log(`${type.split(';')[0]}: ${await (await fetch(srv.url + '/body/' + encodeURIComponent(kind), { method: 'POST', headers: { 'content-type': type, authorization: auth.token }, body: type.startsWith('multi') ? '--x\r\nContent-Disposition: form-data; name="a"\r\n\r\nhello world\r\n--x--\r\n' : 'hello world' })).text()}`);
    for (const [name, code] of Object.entries(takers)) {
      rmSync(join(W, 'work', 'w.txt'), { force: true });
      let written = '';
      const answer = await run(`const b = ${make}; ${code}`);
      if (name.toLowerCase().includes('write')) try { written = ` -> ${readFileSync(join(W, 'work', 'w.txt')).toString('hex')}`; } catch { written = ' -> no file'; }
      console.log(`${name}: ${answer}${written}`);
    }
  }
} finally {
  await srv.stop();
  rmSync(W, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
}
