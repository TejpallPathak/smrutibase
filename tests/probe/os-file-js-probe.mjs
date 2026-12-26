// Open files in JS hooks (Go's *os.File, from $os.openRoot): every method on a file opened in every way (to read, to write,
// both, to append, new, emptied, a folder), and on one that is closed, renamed, removed or replaced while it is open. After
// each call: where the file's position is, and what is in the folder. os-root-js-probe.mjs has the paths, os-js-probe.mjs
// the usual cases.
// A missing reader or writer isn't tried: it is a Go panic, which ends the request with everything still open.
// Usage: node tests/probe/os-file-js-probe.mjs pb|sb
import { chmodSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const win = process.platform === 'win32', mac = process.platform === 'darwin';
const base = realpathSync.native(mkdtempSync(join(tmpdir(), 'probe-file-'))), W = join(base, 'work');
// open's flags, which differ by system
const F = { RDONLY: 0, WRONLY: 1, RDWR: 2, ...(mac ? { APPEND: 0x8, CREATE: 0x200, TRUNC: 0x400, EXCL: 0x800 } : { APPEND: 0x400, CREATE: 0x40, TRUNC: 0x200, EXCL: 0x80 }) };

function make() {
  try { for (const f of readdirSync(W)) chmodSync(join(W, f), lstatSync(join(W, f)).isDirectory() ? 0o755 : 0o666); } catch { /* the first time there is none */ }
  rmSync(W, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
  for (const d of [W, join(W, 'dir'), join(W, 'dir', 'sub'), join(W, 'empty')]) mkdirSync(d);
  for (const [f, text] of [['a.txt', 'hello world'], ['b.txt', 'other'], ['dir/one', '1'], ['dir/two', '22'], ['none.txt', '']]) writeFileSync(join(W, f), text);
}
/** The folder's files with their contents; a folder that was not touched is left out. */
const look = () => readdirSync(W).sort().filter((n) => !['b.txt', 'dir', 'empty', 'none.txt'].includes(n) || !untouched(n)).map((n) => {
  const st = lstatSync(join(W, n));
  return n + (st.isDirectory() ? '/' : `=${JSON.stringify(readFileSync(join(W, n), 'latin1'))}`) + (win ? ((st.mode & 0o200) ? '' : ' (read-only)') : ` ${(st.mode & 0o7777).toString(8)}`);
}).join(', ');
const untouched = (n) => (lstatSync(join(W, n)).isDirectory() ? true : readFileSync(join(W, n), 'latin1') === (n === 'b.txt' ? 'other' : ''));

const hooks = String.raw`
routerAdd("POST", "/file", (e) => {
  const { W, open, code } = e.requestInfo().body
  const S = (v) => { if (v === null || v === undefined) return String(v); try { return typeof v === "object" ? JSON.stringify(v) : String(v) } catch (err) { return "(json: " + err + ")" } }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "ok" : S(v) } catch (err) { return "throws " + String(err) } }
  const info = (s) => [s.name(), s.isDir() ? "folder" : s.size(), String(s.mode())].join(" ")
  const root = $os.openRoot(W)
  // a Uint8Array gets the bytes read; an array is only a copy of them on its way to Go
  const R = (n) => { const b = new Uint8Array(n); return T(() => f.read(b)) + " [" + b + "]" }, RA = (n, off) => { const b = new Uint8Array(n); return T(() => f.readAt(b, off)) + " [" + b + "]" }
  let f, out = ""
  try {
    try { f = new Function("root", "return " + open)(root) } catch (err) { return e.string(200, "open throws " + String(err)) }
    try { out = String(new Function("f", "root", "S", "T", "info", "R", "RA", "return " + code)(f, root, S, T, info, R, RA)) } catch (err) { out = "throws " + String(err) }
    out += " | at " + T(() => f.seek(0, 1))
  } finally { if (f) { try { f.close() } catch (_) {} } root.close() }
  return e.string(200, out)
}, $apis.requireSuperuserAuth())
`;

const opens = {
  'to read': `root.openFile("a.txt", ${F.RDONLY}, 0)`,
  'to write': `root.openFile("a.txt", ${F.WRONLY}, 0)`,
  'both': `root.openFile("a.txt", ${F.RDWR}, 0)`,
  'to append': `root.openFile("a.txt", ${F.WRONLY | F.APPEND}, 0)`,
  'to read and append': `root.openFile("a.txt", ${F.RDWR | F.APPEND}, 0)`,
  'emptied': `root.openFile("a.txt", ${F.RDWR | F.TRUNC}, 0)`,
  'new': `root.openFile("new.txt", ${F.RDWR | F.CREATE | F.EXCL}, 0o644)`,
  'a folder': `root.open("dir")`,
  'closed': `(() => { const f = root.open("a.txt"); f.close(); return f })()`,
  'a closed folder': `(() => { const f = root.open("dir"); f.close(); return f })()`,
};
const read = (n, kind) => (kind === 'array' ? `(() => { const b = Array(${n}).fill(0); return T(() => f.read(b)) + " [" + b + "]" })()` : `R(${n})`);
const readAt = (n, off) => `RA(${n}, ${off})`;
const calls = [
  read(5, 'array'), read(5), `${read(8)} + " then " + ${read(8)} + " then " + ${read(8)}`, read(0), 'T(() => f.read("text"))', 'T(() => f.read(null))',
  readAt(4, 6), readAt(4, 9), readAt(4, 11), readAt(4, 50), readAt(4, -1), readAt(0, 3), `${read(2)} + " then " + ${readAt(2, 6)} + " then " + ${read(2)}`,
  'T(() => f.write("XY"))', 'T(() => f.write([65, 0, 255]))', 'T(() => f.write([]))', 'T(() => f.writeString("ä€"))', 'T(() => f.writeString(""))', 'T(() => f.write("X")) + " " + T(() => f.write("Y"))',
  `${read(3)} + " then " + T(() => f.write("XY")) + " then " + ${read(3)}`,
  'T(() => f.writeAt("XY", 3))', 'T(() => f.writeAt("XY", 11))', 'T(() => f.writeAt("XY", 14))', 'T(() => f.writeAt("XY", -1))', 'T(() => f.writeAt("", 3))', 'T(() => f.writeAt("XY", 3)) + " " + T(() => f.write("Z"))',
  'T(() => f.seek(4, 0))', 'T(() => f.seek(-2, 2))', 'T(() => f.seek(3, 0)) + " " + T(() => f.seek(3, 1))', 'T(() => f.seek(-1, 0))', 'T(() => f.seek(-1, 1))', 'T(() => f.seek(100, 0)) + " " + T(() => f.write("Z"))', `T(() => f.seek(100, 0)) + " " + ${read(2)}`, 'T(() => f.seek(0, 3))', 'T(() => f.seek(0, -1))',
  'T(() => info(f.stat()))', 'T(() => f.name().split(/[\\\\/]/).slice(-2).join("/"))', 'T(() => f.sync())', 'T(() => typeof f.fd())',
  'T(() => f.truncate(5))', 'T(() => f.truncate(14))', 'T(() => f.truncate(0))', 'T(() => f.truncate(-1))', 'T(() => f.seek(8, 0)) + " " + T(() => f.truncate(2)) + " " + T(() => f.write("Z"))',
  'T(() => f.chmod(0o444))', 'T(() => f.chmod(0o600))', 'T(() => f.chmod(0o444)) + " " + T(() => f.chmod(0o666)) + " " + T(() => info(f.stat()))', 'T(() => f.chmod(0o444)) + " " + T(() => f.write("Z"))',
  'T(() => f.close()) + " " + T(() => f.close())',
  'T(() => f.readdirnames(-1).sort())', 'T(() => f.readdirnames(0).sort())', 'T(() => f.readdirnames(2).length) + " " + T(() => f.readdirnames(2).length) + " " + T(() => f.readdirnames(2).length)', 'T(() => f.readdirnames(-1).length) + " " + T(() => f.readdirnames(-1).length)',
  'T(() => f.readdirnames(-1).length) + " " + T(() => f.seek(0, 0)) + " " + T(() => f.readdirnames(-1).length)',
  'T(() => f.readDir(-1).map((d) => [d.name(), d.isDir(), String(d.type()), info(d.info())].join(" ")).sort())', 'T(() => f.readDir(1).length) + " " + T(() => f.readDir(-1).length) + " " + T(() => f.readDir(1).length)', 'T(() => f.readDir(0).length)',
  'T(() => f.readdir(-1).map(info).sort())', 'T(() => f.readdir(1).length)',
  'T(() => { const g = root.open("b.txt"); try { return f.readFrom(g) } finally { g.close() } })', 'T(() => { const g = root.open("none.txt"); try { return f.readFrom(g) } finally { g.close() } })',
  'T(() => { const g = root.create("copy.txt"); try { return f.writeTo(g) } finally { g.close() } })', `${read(6)} + " then " + T(() => { const g = root.create("copy.txt"); try { return f.writeTo(g) } finally { g.close() } })`,
  'T(() => toString(f))', 'T(() => toBytes(f, 4))', 'S(f)', 'Object.keys(f).join()',
  // changed under the open file
  'T(() => root.rename("a.txt", "moved.txt")) + " " + T(() => info(f.stat())) + " " + T(() => f.chmod(0o600)) + " " + T(() => f.truncate(3)) + " " + T(() => f.sync())',
  `T(() => root.rename("a.txt", "moved.txt")) + " " + T(() => root.writeFile("a.txt", "second", 0o644)) + " " + T(() => info(f.stat())) + " " + T(() => f.chmod(0o600)) + " " + ${read(5)}`,
  `T(() => root.remove("a.txt")) + " " + T(() => info(f.stat())) + " " + T(() => f.chmod(0o600)) + " " + T(() => f.write("Z")) + " " + ${read(5)}`,
  'T(() => root.rename("dir", "moved")) + " " + T(() => info(f.stat())) + " " + T(() => f.readdirnames(-1).sort()) + " " + T(() => f.chmod(0o700))',
  'T(() => root.removeAll("dir")) + " " + T(() => info(f.stat())) + " " + T(() => f.readdirnames(-1).sort())',
  'T(() => f.readdirnames(1).length) + " " + T(() => root.writeFile("dir/three", "3", 0o644)) + " " + T(() => info(f.stat()))',
  // written to by another
  `T(() => root.writeFile("a.txt", "abc", 0o644)) + " " + T(() => info(f.stat())) + " " + ${read(5)} + " " + T(() => f.write("Z"))`,
];

// Left out on Linux and macOS: a folder's position, which each file system numbers in its own way; a folder that gets
// another name while it is open (SmrutiBase keeps it by its path there: RESULTS §8); and a copy that can't work, whose
// error names the system's call for copying.
const folder = (how) => how.endsWith('a folder') || how.endsWith('closed folder');
const compared = (how, code) => win || !(
  (folder(how) && (/^T\(\(\) => (f\.seek|root\.(rename|removeAll)\("dir")/.test(code)))
  || (/readFrom|writeTo/.test(code) && (folder(how) || how === 'closed' || (code.includes('readFrom') ? how === 'to read' : ['to write', 'to append'].includes(how)))));

make();
mkdirSync(join(base, 'hooks'));
writeFileSync(join(base, 'hooks', 'file.pb.js'), hooks);
const srv = await startServer(process.argv[2] ?? 'pb', { extraArgs: [`--hooksDir=${join(base, 'hooks')}`] });
const slashes = (s) => (win ? s.replaceAll('\\\\', '/').replaceAll('\\', '/') : s);
const mask = (s) => slashes(s).replaceAll(slashes(W), '<W>').replaceAll(slashes(base), '<BASE>');
try {
  const auth = await (await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json();
  for (const [how, open] of Object.entries(opens)) {
    console.log(`== ${how}`);
    for (const code of calls.filter((c) => compared(how, c))) {
      make();
      const res = await fetch(srv.url + '/file', { method: 'POST', headers: { 'content-type': 'application/json', authorization: auth.token }, body: JSON.stringify({ W, open, code }), signal: AbortSignal.timeout(30_000) });
      const text = mask(await res.text());
      console.log(`${code}\n    ${folder(how) && !win ? text.replace(/ \| at .*$/, '') : text}\n    ${look()}`);
    }
  }
} finally {
  await srv.stop();
  try { make(); } catch { /* removed below */ }
  rmSync(base, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
}
