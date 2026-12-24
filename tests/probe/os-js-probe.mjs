// $os, $filepath and the Go values they give in JS hooks (B9 phase 2 step 4, part 6): the path functions with walk
// and walkDir, stat and the os.FileInfo, fs.FileMode and fs.DirEntry values, the file functions (readFile, writeFile,
// readDir, truncate, mkdir, mkdirAll, rename, remove, removeAll, tempDir, getwd, getenv), dirFS, openRoot and
// openInRoot with os.Root and *os.File, exec.Cmd ($os.cmd and $os.exec, with os.Process, os.ProcessState and the exec
// errors), and Go's time.Time and time.Duration as a modification time shows them.
// One line per case; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/os-js-probe.mjs pb > pb.txt
//   node tests/probe/os-js-probe.mjs sb > sb.txt
//
// Each case is the body of a function run in a hooks route (e, show, canon, fail, W = a work folder, errJson). The
// cases run in order on one work folder, so a later case sees what an earlier one wrote. The server runs in the work
// folder, so relative paths stay in it. The exec cases start the node that runs this script, found on PATH as "node".
// Masked: the work folder (<W>), node's path (<node>) and a file's creation and access times (Windows Filetime
// numbers). sub/c.md gets a fixed modification time, so the time format case gives the same date every day.
// The expected output is for Windows; os.FileInfo's fields, errno texts and paths differ by OS.
//
// Known difference: "go value identity" (goja's === compares the Go values two wrappers hold, so m.perm() ===
// m.perm() is true; QuickJS-ng compares the objects, so two calls give two different objects; TASKS B31).
import { chmodSync, lstatSync, mkdtempSync, readdirSync, rmSync, writeFileSync, mkdirSync, utimesSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/os", (e) => {
  const info = e.requestInfo().body
  const canon = (v) => {
    const walk = (x, depth) => {
      if (depth > 20) return "<deep>"
      if (x === undefined) return "<undefined>"
      if (typeof x === "function") return "<function " + x.name + "/" + x.length + ">"
      if (x === null || typeof x !== "object") return x
      if (Array.isArray(x)) return Array.from(x, (y) => walk(y, depth + 1))
      const out = {}
      for (const k of Object.keys(x).sort()) out[k] = walk(x[k], depth + 1)
      return out
    }
    try { return JSON.stringify(walk(v, 0)) } catch (err) { return "(canon: " + err + ")" }
  }
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
    if (typeof v === "function") return "function " + v.name + "/" + v.length
    return typeof v + (Array.isArray(v) ? " array" : "") + " " + canon(v)
  }
  const fail = (err) => "throws " + String(err)
  const errJson = (err) => { try { return JSON.stringify(err) } catch (x) { return "(json: " + x + ")" } }
  let out
  try {
    const fn = new Function("e", "show", "canon", "fail", "W", "errJson", info.code)
    const v = fn(e, show, canon, fail, info.w, errJson)
    out = { value: typeof v === "string" && v.startsWith("=") ? v.slice(1) : show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

// [label, code]
const cases = [
  ['$os keys', 'return Object.keys($os).sort().map(k => k + ":" + typeof $os[k] + "/" + (typeof $os[k] === "function" ? $os[k].length + "/" + $os[k].name : ""))'],
  ['$filepath keys', 'return Object.keys($filepath).sort().map(k => k + ":" + typeof $filepath[k] + "/" + $filepath[k].length + "/" + $filepath[k].name)'],
  ['$os args', 'return [Array.isArray($os.args), $os.args.length > 0, typeof $os.args[0]]'],
  ['base', 'return ["", ".", "/", "a", "a/", "a/b", "a/b/", "a\\\\b", "C:\\\\", "C:", "C:a", "\\\\\\\\host\\\\share", "\\\\\\\\host\\\\share\\\\x", "//x/y", "...", "a/.."].map(p => [p, $filepath.base(p)])'],
  ['clean', 'return ["", ".", "..", "/", "//", "a//b", "a/./b", "a/../b", "../a", "/../a", "a/b/../..", "C:", "C:.", "C:..", "C:\\\\..\\\\a", "c:/a/../b", "\\\\\\\\host\\\\share\\\\..\\\\x", "//host/share/../x", "\\\\\\\\?\\\\C:\\\\a\\\\..", "a\\\\b/c", "\\\\a", "/a/", "a:b", "C:a\\\\..\\\\..", "NUL", "a/NUL", "\\\\\\\\.\\\\NUL", "//./x/../y"].map(p => [p, $filepath.clean(p)])'],
  ['dir', 'return ["", ".", "/", "a", "a/", "a/b", "/a", "C:\\\\", "C:\\\\a", "C:a", "\\\\\\\\host\\\\share", "\\\\\\\\host\\\\share\\\\x\\\\y", "a\\\\b\\\\c"].map(p => [p, $filepath.dir(p)])'],
  ['ext', 'return ["", "a", "a.b", "a.b.c", ".x", "a/b.c/d", "a\\\\b.c\\\\d", "a.", "a.b/"].map(p => [p, $filepath.ext(p)])'],
  ['fromSlash toSlash', 'return ["", "a/b", "a\\\\b", "/a/b/", "C:/x"].map(p => [p, $filepath.fromSlash(p), $filepath.toSlash(p)])'],
  ['isAbs', 'return ["", "/", "/a", "a", "C:", "C:\\\\", "C:/", "C:a", "\\\\a", "\\\\\\\\host\\\\share", "\\\\\\\\host\\\\share\\\\", "\\\\\\\\host", "//host/share/x", "\\\\\\\\?\\\\C:\\\\", "NUL"].map(p => [p, $filepath.isAbs(p)])'],
  ['join', 'return [$filepath.join(), $filepath.join(""), $filepath.join("", ""), $filepath.join("a"), $filepath.join("a", "b"), $filepath.join("a", "", "b"), $filepath.join("/", "a"), $filepath.join("a", "/b"), $filepath.join("C:", "a"), $filepath.join("C:\\\\", "a"), $filepath.join("\\\\", "host", "share"), $filepath.join("\\\\\\\\host", "share"), $filepath.join("//", "host"), $filepath.join("a", "..", "..", "b"), $filepath.join("", "C:"), $filepath.join("", "\\\\\\\\host"), $filepath.join(".", "C:a")]'],
  ['join args', 'const out = []; for (const a of [[1, 2], [null], [undefined], [["a", "b"]], [{}]]) { try { out.push($filepath.join(...a)) } catch (err) { out.push(fail(err)) } } return out'],
  ['split', 'return ["", "a", "a/b", "a/b/", "/", "C:\\\\a\\\\b", "C:a", "C:", "\\\\\\\\host\\\\share\\\\x", "a\\\\b"].map(p => [p, show($filepath.split(p))])'],
  ['splitList', 'return ["", "a", "a;b", "a:b", "a;;b", "\\"a;b\\";c", "a;\\"b"].map(p => [p, show($filepath.splitList(p))])'],
  ['rel', 'const out = []; for (const [b, t] of [["a", "a/b"], ["a/b", "a"], ["/a", "/b/c"], ["a", "/b"], ["/a", "b"], ["C:\\\\a", "C:\\\\a\\\\b"], ["C:\\\\a", "D:\\\\b"], ["C:\\\\A", "c:\\\\a\\\\x"], ["", ""], [".", "a"], ["a/..", "b"], ["../a", "b"], ["a", "../b"]]) { try { out.push([b, t, show($filepath.rel(b, t))]) } catch (err) { out.push([b, t, fail(err), errJson(err)]) } } return out'],
  ['match', 'const out = []; for (const [p, n] of [["*", "abc"], ["*", "a/b"], ["*", "a\\\\b"], ["a?c", "abc"], ["[a-c]", "b"], ["[^a]", "a"], ["[!a]", "b"], ["\\\\*", "*"], ["[", "a"], ["a[", "a"], ["[]", "a"], ["[a-]", "a"], ["*.txt", "x.TXT"], ["", ""], ["a*b*c", "axxbyyc"], ["[\\\\]]", "]"], ["*x", "xxx"]]) { try { out.push([p, n, show($filepath.match(p, n))]) } catch (err) { out.push([p, n, fail(err), errJson(err)]) } } return out'],
  ['glob', 'const out = []; for (const p of [W + "/*.txt", W + "/sub/*", W + "/sub/*/*.txt", W + "/[", W + "/nothing*", W + "/SUB/B.TXT", W + "/sub\\\\*.md", "*.txt", W + "/a.txt"]) { try { out.push(show($filepath.glob(p))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['walk shape', 'const out = []; $filepath.walk(W + "/sub", (path, info, err) => { out.push([path, typeof info, info === null ? "null" : [Object.keys(info), info.name(), info.size(), info.isDir(), typeof info.mode(), String(info.mode())], err === null ? "null" : typeof err]) }); return out'],
  ['walk return', 'const out = []; const r = $filepath.walk(W + "/sub", (path, info, err) => { out.push(path); return info.name() === "deep" ? "stop" : undefined }); return [out, show(r)]'],
  ['walk throw', 'const out = []; try { $filepath.walk(W + "/sub", (path, info, err) => { out.push(path); if (info.name() === "b.txt") throw new Error("boom") }) } catch (err) { out.push(fail(err)) } return out'],
  ['walk missing', 'const out = []; const r = $filepath.walk(W + "/missing", (path, info, err) => { out.push([path, info === null ? "null" : typeof info, err === null ? "null" : [String(err), errJson(err)]]); return err }); return [out, show(r)]'],
  ['walk return err', 'const out = []; try { const r = $filepath.walk(W + "/missing", (path, info, err) => err); out.push(show(r)) } catch (err) { out.push(fail(err)) } return out'],
  ['walk args', 'const out = []; for (const a of [[W + "/sub"], [W + "/sub", null], [W + "/sub", 5]]) { try { out.push(show($filepath.walk(...a))) } catch (err) { out.push(fail(err)) } } return out'],
  ['walkDir shape', 'const out = []; $filepath.walkDir(W + "/sub", (path, d, err) => { out.push([path, d === null ? "null" : [Object.keys(d), d.name(), d.isDir(), String(d.type()), String(d), JSON.stringify(d)], err === null ? "null" : typeof err]) }); return out'],
  ['walkDir info', 'const out = []; $filepath.walkDir(W + "/sub", (path, d, err) => { const i = d.info(); out.push([i.name(), i.size(), i.isDir(), String(i.mode())]) }); return out'],
  ['walkDir file root', 'const out = []; $filepath.walkDir(W + "/a.txt", (path, d, err) => { out.push([path, d.name(), d.isDir()]) }); return out'],
  ['walkDir missing', 'const out = []; const r = $filepath.walkDir(W + "/missing", (path, d, err) => { out.push([path, d === null ? "null" : typeof d, String(err)]); return null }); return [out, show(r)]'],
  ['stat file', 'const i = $os.stat(W + "/a.txt"); return [String(i).slice(0, 2), Object.keys(i), i.name(), i.size(), i.isDir(), String(i.mode()), typeof i.modTime(), typeof i.sys(), i.sys() === null ? "null" : Object.keys(i.sys()), JSON.stringify(Object.assign({}, i, {creationTime: 0, lastAccessTime: 0, lastWriteTime: 0})), i.fileAttributes, i.fileSizeLow, i.reparseTag]'],
  ['stat dir', 'const i = $os.stat(W + "/sub"); return [i.name(), i.size(), i.isDir(), String(i.mode()), i.fileAttributes]'],
  ['stat errors', 'const out = []; for (const p of ["", W + "/missing", W + "/a.txt/x", W + "/missing/x", "\\0bad"]) { try { out.push(show($os.stat(p))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['stat time', 'const t = $os.stat(W + "/a.txt").modTime(); return [Object.keys(t).length, Object.keys(t).slice(0, 8), typeof t.unix(), t.unix() > 1700000000, t.year() > 2020, JSON.stringify(t).length, String(t).length > 20, t.isZero(), t.location === undefined, typeof t.utc, t.utc === undefined ? "no utc" : String(t.utc()).endsWith("UTC")]'],
  ['stat creationTime', 'const i = $os.stat(W + "/a.txt"); const c = i.creationTime; return [typeof c, Object.keys(c), typeof c.lowDateTime, typeof c.nanoseconds, c.nanoseconds === undefined ? "none" : typeof c.nanoseconds()]'],
  ['file mode', 'const m = $os.stat(W + "/a.txt").mode(); const d = $os.stat(W + "/sub").mode(); return [typeof m, Object.keys(m), String(m), m.isDir(), m.isRegular(), String(m.perm()), String(m.type()), m.string(), JSON.stringify(m), String(d), d.isDir(), d.isRegular(), String(d.perm()), String(d.type()), JSON.stringify(d), typeof m.perm()]'],
  ['file mode values', 'const m = $os.stat(W + "/a.txt").mode(); return [m + 0, Number(m), m == 438, m.valueOf === Object.prototype.valueOf]'],
  ['go value identity', 'const m = $os.stat(W + "/a.txt").mode(); const s = $os.stat(W + "/a.txt"); return [m === m, m.perm() === m.perm(), s.mode() === s.mode(), s === s]'],
  ['readFile', 'const b = $os.readFile(W + "/a.txt"); return [show(b), toString(b), Array.isArray(b)]'],
  ['readFile errors', 'const out = []; for (const p of ["", W + "/missing", W + "/sub", W + "/a.txt/x"]) { try { out.push(show($os.readFile(p))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['writeFile', 'const out = []; for (const [n, d, p] of [["w1.txt", "hello", 0o644], ["w2.txt", [104, 105], 0o600], ["w3.txt", toBytes("xy"), 420], ["w4.txt", "", 0], ["w5.txt", "a", undefined]]) { try { out.push(show($os.writeFile(W + "/" + n, d, p)), toString($os.readFile(W + "/" + n)), String($os.stat(W + "/" + n).mode())) } catch (err) { out.push(fail(err)) } } return out'],
  ['writeFile errors', 'const out = []; for (const a of [[W + "/missing/x.txt", "a", 0o644], [W + "/sub", "a", 0o644], [W + "/a.txt", {a: 1}, 0o644], [W + "/a.txt", 5, 0o644], [W + "/a.txt", null, 0o644], ["", "a", 0o644]]) { try { out.push(show($os.writeFile(...a))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['writeFile null data', 'const out = []; try { $os.writeFile(W + "/n.txt", null, 0o644); out.push(toString($os.readFile(W + "/n.txt"))) } catch (err) { out.push(fail(err)) } return out'],
  ['readDir', 'const l = $os.readDir(W + "/sub"); return [Array.isArray(l), l.length, l.map(d => [Object.keys(d), d.name(), d.isDir(), String(d.type()), String(d), JSON.stringify(d), d.info().size()])]'],
  ['readDir root', 'return $os.readDir(W).map(d => d.name())'],
  ['readDir errors', 'const out = []; for (const p of ["", W + "/missing", W + "/a.txt"]) { try { out.push(show($os.readDir(p))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['readDir empty', 'return show($os.readDir(W + "/empty"))'],
  ['truncate', 'const out = []; $os.writeFile(W + "/t.txt", "hello world", 0o644); for (const n of [5, 0, 20, -1]) { try { out.push(show($os.truncate(W + "/t.txt", n)), $os.stat(W + "/t.txt").size()) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } try { $os.truncate(W + "/missing", 1) } catch (err) { out.push(fail(err)) } return out'],
  ['mkdir', 'const out = []; for (const a of [[W + "/m1", 0o755], [W + "/m1", 0o755], [W + "/m2/x", 0o755], [W + "/a.txt", 0o755], ["", 0o755], [W + "/m3"]]) { try { out.push(show($os.mkdir(...a))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } out.push(String($os.stat(W + "/m1").mode())); return out'],
  ['mkdirAll', 'const out = []; for (const a of [[W + "/ma/b/c", 0o755], [W + "/ma/b/c", 0o755], [W + "/a.txt/x", 0o755], [W + "/a.txt", 0o755], ["", 0o755]]) { try { out.push(show($os.mkdirAll(...a))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['rename', 'const out = []; $os.writeFile(W + "/r1.txt", "r", 0o644); $os.writeFile(W + "/r3.txt", "s", 0o644); for (const a of [[W + "/r1.txt", W + "/r2.txt"], [W + "/r1.txt", W + "/r2.txt"], [W + "/r2.txt", W + "/r3.txt"], [W + "/r3.txt", W + "/sub"], [W + "/r3.txt", W + "/missing/x"], ["", W + "/x"], [W + "/empty", W + "/empty2"]]) { try { out.push(show($os.rename(...a))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } out.push(toString($os.readFile(W + "/r3.txt"))); return out'],
  ['remove', 'const out = []; $os.writeFile(W + "/x1.txt", "x", 0o644); $os.mkdir(W + "/xd", 0o755); for (const p of [W + "/x1.txt", W + "/x1.txt", W + "/xd", W + "/sub", "", W + "/missing/x"]) { try { out.push(show($os.remove(p))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['removeAll', 'const out = []; $os.mkdirAll(W + "/ra/b/c", 0o755); $os.writeFile(W + "/ra/b/f.txt", "x", 0o644); for (const p of [W + "/ra", W + "/ra", W + "/missing/x", "", ".", W + "/a.txt/x"]) { try { out.push(show($os.removeAll(p))) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['tempDir getwd getenv', 'return [$os.tempDir().length > 0, $os.getwd() === W, $os.getenv("NOPE_VAR_X"), typeof $os.getenv("PATH"), $os.getenv()]'],
  ['getwd type', 'return [show($os.getwd()), (() => { try { return show($os.getwd(1)) } catch (err) { return fail(err) } })()]'],
  ['dirFS', 'const f = $os.dirFS(W); return [typeof f, String(f), Object.keys(f), JSON.stringify(f), f.length, typeof f.open]'],
  ['dirFS methods', 'const f = $os.dirFS(W); const out = []; for (const fn of [() => toString(f.readFile("a.txt")), () => f.readDir("sub").map(d => d.name()), () => f.stat("a.txt").name(), () => toString(f.open("a.txt")), () => f.readFile("../x"), () => f.readFile("/a.txt"), () => f.readFile("missing"), () => f.stat("sub").isDir(), () => f.readLink("a.txt"), () => f.lstat("a.txt").name()]) { try { out.push(show(fn())) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['openRoot', 'const r = $os.openRoot(W); try { return [typeof r, Object.keys(r), r.name(), JSON.stringify(r), String(r)] } finally { r.close() }'],
  ['openRoot methods', 'const r = $os.openRoot(W); const out = []; try { for (const fn of [() => r.stat("a.txt").name(), () => toString(r.readFile("a.txt")), () => r.readFile("../x"), () => r.stat("/a.txt"), () => { r.writeFile("rw.txt", "rw", 0o644); return toString(r.readFile("rw.txt")) }, () => r.mkdir("rd", 0o755), () => r.remove("rd"), () => { const f = r.open("a.txt"); try { return toString(f) } finally { f.close() } }, () => { const f = r.create("rc.txt"); try { f.writeString("made"); return f.name() } finally { f.close() } }, () => toString(r.readFile("rc.txt")), () => r.openRoot("sub").name(), () => typeof r.fs(), () => r.lstat("a.txt").size(), () => r.rename("rc.txt", "rc2.txt"), () => r.mkdirAll("x/y/z", 0o755), () => r.removeAll("x")]) { try { out.push(show(fn())) } catch (err) { out.push(fail(err) + " " + errJson(err)) } } } finally { r.close() } return out'],
  ['openRoot errors', 'const out = []; for (const p of ["", W + "/missing", W + "/a.txt"]) { try { const r = $os.openRoot(p); out.push(r.name()); r.close() } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['openInRoot', 'const out = []; for (const [d, n] of [[W, "a.txt"], [W, "sub/b.txt"], [W, "../x"], [W, "missing"], [W, "/a.txt"], [W + "/missing", "a.txt"]]) { try { const f = $os.openInRoot(d, n); try { out.push([f.name(), Object.keys(f), toString(f)]) } finally { f.close() } } catch (err) { out.push(fail(err) + " " + errJson(err)) } } return out'],
  ['os file methods', 'const f = $os.openInRoot(W, "a.txt"); try { const st = f.stat(); return [st.name(), st.size(), f.fd() > 0, typeof f.readDir, (() => { try { return show(f.readDir(-1)) } catch (err) { return fail(err) } })(), (() => { try { return show(f.readdirnames(-1)) } catch (err) { return fail(err) } })(), (() => { try { return show(f.write([65])) } catch (err) { return fail(err) } })(), (() => { try { return show(f.writeString("x")) } catch (err) { return fail(err) } })(), (() => { try { return show(f.sync()) } catch (err) { return fail(err) } })(), (() => { try { return show(f.truncate(1)) } catch (err) { return fail(err) } })(), (() => { try { return show(f.chmod(0o600)) } catch (err) { return fail(err) } })()] } finally { f.close() }'],
  ['os file dir', 'const f = $os.openInRoot(W, "sub"); try { return [show(f.readDir(-1).map(d => d.name())), (() => { try { return show(f.readdirnames(-1)) } catch (err) { return fail(err) } })(), (() => { try { return show(f.readdir(-1).map(i => i.name())) } catch (err) { return fail(err) } })()] } finally { f.close() }'],
  ['cmd shape', 'const c = $os.cmd("node", "-e", "1"); return [typeof c, Object.keys(c), String(c), c.path, show(c.args), c.env === null ? "null" : typeof c.env, c.dir, c.stdin, c.stdout, c.stderr, show(c.extraFiles), c.process, c.processState, c.err, typeof c.sysProcAttr, c.cancel, typeof c.waitDelay, String(c.waitDelay)]'],
  ['cmd json', 'const c = $os.cmd("node", "-e", "1"); try { return JSON.stringify(c) } catch (err) { return fail(err) }'],
  ['exec same', 'return [$os.exec === $os.cmd, $os.exec.name, String($os.exec("node"))]'],
  ['cmd output', 'return toString($os.cmd("node", "-e", "process.stdout.write(\\"out\\"); process.stderr.write(\\"err\\")").output())'],
  ['cmd combinedOutput', 'return toString($os.cmd("node", "-e", "process.stdout.write(\\"out\\"); process.stderr.write(\\"err\\")").combinedOutput()).split("").sort().join("")'],
  ['cmd run', 'const c = $os.cmd("node", "-e", "1"); const r = c.run(); return [show(r), c.processState === null ? "null" : [Object.keys(c.processState), c.processState.exitCode(), c.processState.success(), String(c.processState), c.processState.exited()], c.process === null ? "null" : [Object.keys(c.process), typeof c.process.pid]]'],
  ['cmd exit code', 'const c = $os.cmd("node", "-e", "process.exit(3)"); try { c.run(); return "no error" } catch (err) { return [fail(err), errJson(err), err.value === undefined ? "no value" : Object.keys(err.value), c.processState.exitCode()] }'],
  ['cmd output exit code', 'try { $os.cmd("node", "-e", "process.stderr.write(\\"bad\\"); process.exit(2)").output(); return "no error" } catch (err) { return [fail(err), errJson(err)] }'],
  ['cmd missing', 'const out = []; for (const a of [["no-such-cmd-xyz"], [""], ["./no-such"], ["C:\\\\no\\\\such.exe"]]) { try { const c = $os.cmd(...a); out.push([c.path, c.err === null ? "null" : [String(c.err), errJson(c.err)], (() => { try { c.run(); return "ran" } catch (err) { return fail(err) + " " + errJson(err) } })()]) } catch (err) { out.push(fail(err)) } } return out'],
  ['cmd args', 'const out = []; for (const a of [[], [5], ["node", 5], ["node", null], ["node", ["a", "b"]]]) { try { const c = $os.cmd(...a); out.push(show(c.args)) } catch (err) { out.push(fail(err)) } } return out'],
  ['cmd quoting', 'const args = ["a b", "c\\"d", "e\\\\\\\\", "f\\\\\\"g", "", "h&i", "%PATH%", "j k\\\\"]; return toString($os.cmd("node", "-e", "process.stdout.write(JSON.stringify(process.argv.slice(1)))", ...args).output())'],
  ['cmd dir env', 'const c = $os.cmd("node", "-e", "process.stdout.write(process.cwd() + \\"|\\" + process.env.X_VAR + \\"|\\" + (process.env.PATH ? \\"p\\" : \\"-\\"))"); c.dir = W + "/sub"; c.env = ["X_VAR=hello"]; try { return toString(c.output()) } catch (err) { return fail(err) }'],
  ['cmd env append', 'const c = $os.cmd("node", "-e", "process.stdout.write(process.env.X_VAR + \\"|\\" + (process.env.PATH ? \\"p\\" : \\"-\\"))"); c.env = [...c.environ(), "X_VAR=two"]; return [toString(c.output()), Array.isArray(c.environ())]'],
  ['cmd bad dir', 'const c = $os.cmd("node", "-e", "1"); c.dir = W + "/missing"; try { c.run(); return "ran" } catch (err) { return [fail(err), errJson(err)] }'],
  ['cmd stdin', 'const c = $os.cmd("node", "-e", "let s=\\"\\"; process.stdin.on(\\"data\\", d => s += d); process.stdin.on(\\"end\\", () => process.stdout.write(s.toUpperCase()))"); c.stdin = $filesystem.fileFromBytes("piped in", "a.txt").reader.open(); try { return toString(c.output()) } catch (err) { return fail(err) }'],
  ['cmd run twice', 'const c = $os.cmd("node", "-e", "1"); c.run(); try { c.run(); return "ran" } catch (err) { return [fail(err), errJson(err)] }'],
  ['cmd start wait', 'const c = $os.cmd("node", "-e", "setTimeout(() => {}, 50)"); const out = [show(c.start()), typeof c.process.pid]; out.push(show(c.wait()), c.processState.exitCode()); try { c.wait() } catch (err) { out.push(fail(err)) } return out'],
  ['cmd wait unstarted', 'const c = $os.cmd("node", "-e", "1"); try { c.wait(); return "waited" } catch (err) { return [fail(err), errJson(err)] }'],
  ['cmd stdout set', 'const c = $os.cmd("node", "-e", "1"); const out = []; for (const v of [null, 5, "x", {}]) { try { c.stdout = v; out.push(c.stdout === null ? "null" : typeof c.stdout) } catch (err) { out.push(fail(err)) } } return out'],
  ['cmd output with stdout', 'const c = $os.cmd("node", "-e", "1"); c.stdout = $filesystem.fileFromBytes("x", "a.txt").reader.open(); try { c.output(); return "ok" } catch (err) { return [fail(err), errJson(err)] }'],
  ['cmd pipes', 'const c = $os.cmd("node", "-e", "process.stdout.write(\\"piped\\")"); const p = c.stdoutPipe(); c.start(); const s = toString(p); c.wait(); return [Object.keys(p), s]'],
  ['cmd string', 'return [String($os.cmd("node", "a b", "c")), $os.cmd("node", "a b").string()]'],
  ['time methods', 'const t = $os.stat(W + "/a.txt").modTime(); return Object.keys(t)'],
  ['time values', 'const i = $os.stat(W + "/a.txt"); const t = i.modTime(); const u = t.utc(); return [typeof u.year(), typeof u.month(), String(u.month()).length > 2, u.month() + 0 > 0, typeof u.weekday(), JSON.stringify(u.month()), show(u.date()).slice(0, 20), show(u.clock()).slice(0, 14), show(u.zone()), String(u.location()), JSON.stringify(u.location()), Object.keys(u.location()), show(u.isoWeek()).slice(0, 14), u.isDST(), typeof u.nanosecond(), typeof u.unixNano(), u.equal(t), u.before(t), u.after(t), u.compare(t)]'],
  ['time format', 'const t = $os.stat(W + "/sub/c.md").modTime().utc().truncate(86400000000000); return [t.format("2006-01-02"), t.format("Mon Jan _2"), t.hour(), t.minute(), t.second(), JSON.stringify(t).slice(11), String(t).slice(10), t.goString().slice(0, 20), toString(t.marshalJSON()).slice(11), toString(t.marshalText()).slice(10), (() => { try { return show(t.appendFormat([65], "2006").length) } catch (err) { return fail(err) } })()]'],
  ['time duration', 'const t = $os.stat(W + "/a.txt").modTime(); const d = t.sub(t.add(1500000000)); return [typeof d, Object.keys(d), String(d), d + 0, d.seconds(), d.milliseconds(), d.abs() + 0, String(d.abs()), d.hours() < 0, JSON.stringify(d), d.round(1000000000) + 0, d.truncate(1000000000) + 0]'],
  ['time add args', 'const t = $os.stat(W + "/a.txt").modTime(); const out = []; for (const v of [1, "2", null, 1.5, {}]) { try { out.push(t.add(v).sub(t) + 0) } catch (err) { out.push(fail(err)) } } return out'],
  ['time addDate in', 'const t = $os.stat(W + "/a.txt").modTime().utc().truncate(86400000000000); const out = [t.addDate(0, 1, 1).sub(t) / 86400000000000 > 28]; try { out.push(String(t.in(null))) } catch (err) { out.push(fail(err)) } try { out.push(t.in(t.location()).equal(t)) } catch (err) { out.push(fail(err)) } return out'],
  ['time unmarshal', 'const t = $os.stat(W + "/a.txt").modTime(); const out = []; try { t.unmarshalJSON(toBytes("\\"2020-01-02T03:04:05Z\\"")); out.push(String(t), t.year()) } catch (err) { out.push(fail(err)) } try { t.unmarshalText(toBytes("bad")); out.push("ok") } catch (err) { out.push(fail(err)) } return out'],
  ['time zoneBounds round', 'const t = $os.stat(W + "/a.txt").modTime().utc(); return [show(t.zoneBounds()).slice(0, 40), t.round(0).equal(t), t.round(3600000000000).minute(), show(t.marshalBinary()).slice(0, 20), show(t.gobEncode()).slice(0, 20), show(t.appendText([]).length > 10), show(t.appendBinary([]).length)]'],
  ['time local', 'const t = $os.stat(W + "/a.txt").modTime(); return [String(t.local().location()), String(t.location()), t.local().equal(t), String(t.utc().local().location())]'],
  ['walk err arg', 'let e1; $filepath.walk(W + "/missing", (path, info, err) => { e1 = err; return null }); return [Object.keys(e1), JSON.stringify(e1), e1 instanceof Error, String(e1), e1.error(), e1.op, e1.path, typeof e1.err, String(e1.err), JSON.stringify(e1.err), Object.keys(e1.err), e1.timeout(), typeof e1.unwrap(), String(e1.unwrap()), e1.err.error(), e1.err + 0, e1.err == 2, Object.keys(e1.err.__proto__ || {}), Object.getPrototypeOf(e1) === Object.prototype, Object.getPrototypeOf(e1.err) === Number.prototype, e1.err.temporary(), e1.err.is ? e1.err.is.length : "none"]'],
  ['walkDir err arg', 'let e1; $filepath.walkDir(W + "/missing", (path, d, err) => { e1 = err; return null }); return [Object.keys(e1), JSON.stringify(e1), String(e1)]'],
  ['stat err catch', 'try { $os.stat(W + "/missing") } catch (err) { return [Object.keys(err), String(err), err.name, Object.keys(err.value), JSON.stringify(err.value), String(err.value), typeof err.value.err, String(err.value.err), err.value.err + 0] }'],
  ['walk return value', 'const out = []; for (const v of [undefined, null, 0, false, "", {}, [], new Error("x")]) { try { out.push(show($filepath.walk(W + "/a.txt", () => v))) } catch (err) { out.push(fail(err)) } } return out'],
  ['walk this args', 'const out = []; $filepath.walk(W + "/a.txt", function (...a) { out.push([a.length, typeof this, this === undefined, this === globalThis]) }); return out'],
  ['walk path types', 'const out = []; for (const p of [5, null, undefined, ["a"], {}]) { try { $filepath.walk(p, (path, info, err) => { out.push([path, String(err)]) }) } catch (err) { out.push(fail(err)) } } return out'],
  ['walk mutate', 'const out = []; $filepath.walk(W + "/sub", (path, info, err) => { out.push(path); if (info.name() === "sub") $os.writeFile(W + "/sub/a0.txt", "x", 0o644) }); $os.remove(W + "/sub/a0.txt"); return out'],
  ['fileinfo props', 'const i = $os.stat(W + "/sub/b.txt"); return [typeof i.fileAttributes, i.fileAttributes, typeof i.creationTime, Object.keys(i.creationTime), JSON.stringify(i.creationTime), typeof i.creationTime.nanoseconds(), i.fileSizeLow, i.fileSizeHigh, i.reparseTag, typeof i.mutex, Object.keys(i.mutex), JSON.stringify(i.mutex), typeof i.lock, i.tryLock(), i.unlock(), i.tryLock(), i.unlock()]'],
  ['fileinfo set', 'const i = $os.stat(W + "/sub/b.txt"); const out = []; i.fileSizeLow = 99; out.push(i.fileSizeLow, i.size()); i.fileAttributes = 16; out.push(i.isDir(), String(i.mode())); try { i.extra = 1; out.push(i.extra) } catch (err) { out.push(fail(err)) } i.fileSizeLow = "x"; out.push(i.fileSizeLow); return out'],
  ['modTime', 'const i = $os.stat(W + "/sub/b.txt"); const t = i.modTime(); return [typeof t, Object.keys(t).length, String(t.location()), t.isZero(), typeof t.unix(), t.year() > 2000, typeof String(t), JSON.stringify(t).length]'],
];

const dir = mkdtempSync(join(tmpdir(), `os-js-probe-${kind}-`));
const work = mkdtempSync(join(tmpdir(), `os-js-work-${kind}-`));
writeFileSync(join(work, 'a.txt'), 'file a');
writeFileSync(join(work, 'noext'), '<html><body>x</body></html>');
mkdirSync(join(work, 'sub'));
writeFileSync(join(work, 'sub', 'b.txt'), 'bee');
writeFileSync(join(work, 'sub', 'c.md'), '# c');
const fixed = new Date('2026-01-02T03:04:05Z');
utimesSync(join(work, 'sub', 'c.md'), fixed, fixed);
mkdirSync(join(work, 'sub', 'deep'));
writeFileSync(join(work, 'sub', 'deep', 'd.txt'), 'dee');
mkdirSync(join(work, 'empty'));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const node = process.execPath;
const mask = (s) => s
  .replaceAll(work.replaceAll('\\', '\\\\\\\\'), '<W>').replaceAll(work.replaceAll('\\', '\\\\'), '<W>').replaceAll(work, '<W>')
  .replaceAll(node.replaceAll('\\', '\\\\\\\\'), '<node>').replaceAll(node.replaceAll('\\', '\\\\'), '<node>').replaceAll(node, '<node>')
  .replace(/(lowDateTime|highDateTime)(\\*"):[0-9]+/g, '$1$2:<n>');
const cwd = process.cwd();
try {
  process.chdir(work);
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    const su = new PocketBase(server.url);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    for (const [label, code] of cases) {
      const init = {
        method: 'POST',
        headers: { 'content-type': 'application/json', authorization: su.authStore.token },
        body: JSON.stringify({ code, w: work }),
      };
      const res = await fetch(server.url + '/os', init);
      const text = await res.text();
      let line;
      try {
        const j = JSON.parse(text);
        line = 'error' in j ? `error ${j.error}` : j.value;
      } catch {
        line = `${res.status} ${text}`;
      }
      console.log(mask(`${label}: ${res.status === 200 ? line : `${res.status} ${text}`}`).replaceAll(server.url, '<url>'));
    }
  } finally {
    await server.stop();
  }
} finally {
  process.chdir(cwd);
  // the chmod cases leave a folder that can't be entered or emptied off Windows
  const unlock = (path) => {
    if (!lstatSync(path).isDirectory()) return;
    chmodSync(path, 0o700);
    for (const name of readdirSync(path)) unlock(join(path, name));
  };
  unlock(work);
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
