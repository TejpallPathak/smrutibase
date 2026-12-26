// $os.openRoot in JS hooks: Go's os.Root, which keeps a program inside one folder. Every method with every kind of path:
// plain ones, ".." and absolute ones, names that Windows treats specially, and links to a file, a folder, the folder
// above, a file and a folder outside, each other, and nothing. After each change the probe looks for itself at what is on
// the disk, inside the folder and outside: nothing outside may ever change.
// On Windows a link to a file needs a right that not everybody has; without it those links are left out on both servers,
// and links to folders are junctions, which need none.
// Usage: node tests/probe/os-root-js-probe.mjs pb|sb
import { chmodSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, readlinkSync, realpathSync, rmSync, symlinkSync, utimesSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const win = process.platform === 'win32';
const base = realpathSync.native(mkdtempSync(join(tmpdir(), 'probe-root-'))), W = join(base, 'inside'), O = join(base, 'outside');
const when = new Date('2024-02-03T04:05:06Z');

// ---------------------------------------------------------------- the folders
let fileLinks = true;
const link = (target, path, dir) => {
  if (win && dir) return symlinkSync(join(path, '..', target), path, 'junction'); // always absolute
  if (!fileLinks) return undefined;
  try { return symlinkSync(target, path, dir ? 'dir' : 'file'); } catch (e) { if (!win || e.code !== 'EPERM') throw e; fileLinks = false; return undefined; }
};
function make() {
  for (const d of [W, O]) rmSync(d, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
  for (const d of [W, O, join(W, 'dir'), join(W, 'dir', 'deep'), join(W, 'empty'), join(O, 'dir')]) mkdirSync(d);
  for (const [f, text] of [['a.txt', 'hello'], ['dir/b.txt', 'bee'], ['dir/deep/c.txt', 'sea']]) writeFileSync(join(W, f), text);
  for (const [f, text] of [['secret.txt', 'secret'], ['dir/x.txt', 'ex']]) writeFileSync(join(O, f), text);
  link('a.txt', join(W, 'to-file'));
  link('dir', join(W, 'to-dir'), true);
  link('..', join(W, 'up'), true);
  link('../outside/secret.txt', join(W, 'out-file'));
  link('../outside', join(W, 'out-dir'), true);
  link(join(W, 'a.txt'), join(W, 'absolute'));
  link('loop2', join(W, 'loop1'));
  link('loop1', join(W, 'loop2'));
  link('nothing', join(W, 'dangling'));
  link('../nothing', join(W, 'out-dangling'));
  link('../a.txt', join(W, 'dir', 'back'));
  link('../../outside/secret.txt', join(W, 'dir', 'out'));
  link('to-dir', join(W, 'chain'), true);
  for (const f of [join(W, 'a.txt'), join(O, 'secret.txt')]) utimesSync(f, when, when);
}
/** Gives back the rights that a chmod took, from the outside in, so that everything can be removed. */
const unlock = () => { for (const f of ['.', 'dir', 'dir/deep', 'empty', 'a.txt', 'dir/b.txt']) try { chmodSync(join(W, f), 0o755); } catch { /* gone */ } };
/** What is on the disk below a folder: names, contents, link targets, and what else a method may change. */
function look(dir, prefix = '') {
  const out = [];
  for (const name of readdirSync(dir).sort()) {
    const path = join(dir, name), at = prefix + name;
    let st;
    try { st = lstatSync(path); } catch (e) { if (e.code !== 'EACCES') throw e; out.push(`${at}: ${e.code}`); continue; } // a folder without the right to enter
    if (st.isSymbolicLink()) out.push(`${at}@${mask(readlinkSync(path))}`);
    else if (st.isDirectory()) out.push(`${at}/${win || (st.mode & 0o777) === 0o755 ? '' : ` ${(st.mode & 0o777).toString(8)}`}`, ...look(path, at + '/'));
    else out.push(`${at}=${readFileSync(path, 'utf8')}${st.mtime.getTime() === when.getTime() || !['a.txt', 'secret.txt'].includes(name) ? '' : ' (new time)'}${st.nlink > 1 ? ' (linked)' : ''}${(st.mode & 0o200) ? '' : ' (read-only)'}`);
  }
  return out;
}
const slashes = (s) => (win ? s.replaceAll('\\', '/') : s);
const mask = (s) => slashes(s).replaceAll(slashes(W), '<W>').replaceAll(slashes(O), '<O>').replaceAll(slashes(base), '<BASE>');

// ---------------------------------------------------------------- the calls
const hooks = String.raw`
routerAdd("POST", "/root", (e) => {
  const { w, code, path } = e.requestInfo().body
  const info = (i) => [i.name(), i.isDir() ? "folder" : i.size(), i.mode().string()].join(" ")
  const file = (f) => { try { return "file " + f.name() + " " + toString(f) } finally { f.close() } }
  const list = (l) => Array.from(l).map((d) => d.name() + (d.isDir() ? "/" : "")).sort().join(" ")
  const root = $os.openRoot(w)
  let out
  try {
    const v = new Function("r", "p", "info", "file", "list", "W", code)(root, path, info, file, list, w)
    out = v === undefined ? "done" : String(v)
  } catch (err) { out = "throws " + String(err) } finally { root.close() }
  return e.string(200, out)
}, $apis.requireSuperuserAuth())
`;
const READ = {
  stat: 'return info(r.stat(p))',
  lstat: 'return info(r.lstat(p))',
  open: 'const f = r.open(p); try { return f.stat().isDir() ? "folder " + list(f.readDir(-1)) : "file " + f.name() + " " + toString(f) } finally { f.close() }',
  readFile: 'return toString(r.readFile(p))',
  readlink: 'return r.readlink(p)',
  openRoot: 'const s = r.openRoot(p); try { return s.name() + ": " + list(s.fs().readDir(".")) } finally { s.close() }',
  'openRoot, then up': 'const s = r.openRoot(p); try { return info(s.stat("../a.txt")) } finally { s.close() }',
  'fs().open': 'const f = r.fs().open(p); try { return info(f.stat()) } finally { f.close() }',
  'fs().readFile': 'return toString(r.fs().readFile(p))',
  'fs().readDir': 'return list(r.fs().readDir(p))',
  'fs().stat': 'return info(r.fs().stat(p))',
};
const CHANGE = {
  create: 'const f = r.create(p); try { f.writeString("new"); return f.name() } finally { f.close() }',
  'openFile, append': 'const f = r.openFile(p, $os_append, 0o644); try { f.writeString("+") } finally { f.close() }',
  'openFile, only new': 'const f = r.openFile(p, $os_new, 0o600); f.close()',
  writeFile: 'r.writeFile(p, "written", 0o644)',
  mkdir: 'r.mkdir(p, 0o755)',
  mkdirAll: 'r.mkdirAll(p + "/m/n", 0o755)',
  'mkdirAll, as it is': 'r.mkdirAll(p, 0o755)',
  remove: 'r.remove(p)',
  removeAll: 'r.removeAll(p)',
  'rename from': 'r.rename(p, "renamed")',
  'rename to': 'r.rename("a.txt", p)',
  'rename a folder to': 'r.rename("empty", p)',
  'link from': 'r.link(p, "linked")',
  'link to': 'r.link("a.txt", p)',
  chmod: 'r.chmod(p, 0o444)',
  chtimes: 'r.chtimes(p, r.stat("dir").modTime(), r.stat("dir").modTime())',
  chown: 'r.chown(p, 1, 1)',
  lchown: 'r.lchown(p, 1, 1)',
};
// making links needs the right too
const LINKS = { 'symlink to it': 'r.symlink(p, "made")', 'symlink there': 'r.symlink("a.txt", p)', 'symlink to a folder outside': 'r.symlink("../outside", p); return info(r.stat(p + "/secret.txt"))' };
// O_APPEND|O_WRONLY and O_CREATE|O_EXCL|O_WRONLY differ by system
const flags = win ? { append: 0x400 | 1, new: 0x40 | 0x80 | 1 } : process.platform === 'darwin' ? { append: 8 | 1, new: 0x200 | 0x800 | 1 } : { append: 0x400 | 1, new: 0x40 | 0x80 | 1 };
const PATHS = ['a.txt', 'dir/b.txt', './a.txt', 'dir//b.txt', 'dir/../a.txt', 'dir', 'dir/', 'a.txt/', 'a.txt/x', 'empty', '.', '', '..', '../outside/secret.txt', '../inside/a.txt', 'dir/../../outside/secret.txt', '/a.txt',
  `${W}${win ? '\\' : '/'}a.txt`, `${O}${win ? '\\' : '/'}secret.txt`, 'missing', 'missing/x', 'to-file', 'to-file/', 'to-dir', 'to-dir/', 'to-dir/b.txt', 'to-dir/../a.txt', 'to-dir/deep/c.txt', 'chain/b.txt', 'up', 'up/inside/a.txt', 'up/outside/secret.txt',
  'out-file', 'out-dir', 'out-dir/', 'out-dir/secret.txt', 'out-dir/new.txt', 'out-dir/dir', 'out-dir/../inside/a.txt', 'absolute', 'loop1', 'loop1/x', 'dangling', 'dangling/x', 'out-dangling', 'dir/back', 'dir/out', 'a\u0000b',
  ...(win ? ['dir\\b.txt', '..\\outside\\secret.txt', '\\a.txt', 'C:a.txt', 'C:', 'NUL', 'con', 'COM1.txt', 'a.txt:stream', 'a.txt.', 'a.txt ', 'DIR/B.TXT', '\\\\?\\C:\\x', 'dir\\..\\..\\outside'] : ['dir\\b.txt', 'NUL', 'a.txt:stream'])];

const hooksDir = mkdtempSync(join(tmpdir(), 'probe-hooks-'));
writeFileSync(join(hooksDir, 'root.pb.js'), hooks);
make();
const srv = await startServer(process.argv[2] ?? 'pb', { extraArgs: [`--hooksDir=${hooksDir}`] });
try {
  const auth = await (await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json();
  const call = async (code, path) => mask(await (await fetch(srv.url + '/root', { method: 'POST', headers: { 'content-type': 'application/json', authorization: auth.token }, body: JSON.stringify({ w: W, code: code.replace('$os_append', flags.append).replace('$os_new', flags.new), path }) })).text());
  const name = (path) => JSON.stringify(mask(path));
  const paths = fileLinks ? PATHS : PATHS.filter((p) => !/^(to-file|out-file|absolute|loop|dangling|out-dangling|dir\/back|dir\/out)/.test(p));
  console.log(`links to files: ${fileLinks ? 'yes' : 'no'}`);
  for (const [method, code] of Object.entries(READ)) for (const p of paths) console.log(`${method} ${name(p)}: ${await call(code, p)}`);
  const inside = look(W), outside = look(O);
  for (const [method, code] of Object.entries({ ...CHANGE, ...(fileLinks && LINKS) })) {
    for (const p of paths) {
      const said = await call(code, p), [a, b] = [look(W), look(O)];
      const changes = [...inside.filter((x) => !a.includes(x)).map((x) => `- ${x}`), ...a.filter((x) => !inside.includes(x)).map((x) => `+ ${x}`)];
      console.log(`${method} ${name(p)}: ${said}${changes.length ? ` | ${changes.join(', ')}` : ''}`);
      if (JSON.stringify(b) !== JSON.stringify(outside)) console.log(`  OUTSIDE CHANGED: ${b.join(', ')}`);
      if (changes.length || JSON.stringify(b) !== JSON.stringify(outside)) {
        unlock();
        make();
      }
    }
  }
} finally {
  await srv.stop();
  unlock();
  rmSync(base, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
  rmSync(hooksDir, { recursive: true, force: true });
}
