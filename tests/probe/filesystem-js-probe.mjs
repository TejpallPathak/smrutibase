// $filesystem and file values in JS hooks (B9 phase 2 step 4): $filesystem (the local and s3 filesystems and the file
// constructors), the readers and what they open, toString, toBytes and readerToString, $app.newFilesystem() and
// newBackupsFilesystem(), e.findUploadedFiles, files in FormData and mail attachments, and record file values.
// One line per case; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/filesystem-js-probe.mjs pb > pb.txt
//   node tests/probe/filesystem-js-probe.mjs sb > sb.txt
//
// Each case is the body of a function run in a hooks route (e, show, canon, fail, W = a work folder, ECHO = an echo
// server's URL that answers a request's Content-Type and raw body). The server runs in the work folder, so relative
// paths stay in it. Masked: the work folder (<W>), the random parts of file names, a writer's temporary name and the
// eTag's time.
//
// Known difference: "bytes field element" (a Go []byte is an array that goes back to Go as the []byte, but a struct's
// []byte field read by a script is a copy, so changing one element doesn't change the field; assigning it does). Left
// out for later (TASKS): a time value's methods, onDelete()/onNewWriter() hook objects, and the descriptors of a Go
// struct object's fields (accessors here, data properties in goja).
import { mkdtempSync, rmSync, writeFileSync, mkdirSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/fs", (e) => {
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
    const fn = new Function("e", "show", "canon", "fail", "W", "errJson", "ECHO", info.code)
    const v = fn(e, show, canon, fail, info.w, errJson, info.echo)
    out = { value: typeof v === "string" && v.startsWith("=") ? v.slice(1) : show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

// [label, code, {fields, files: [[field, name, content, type]]} for a multipart request]
const cases = [
  ['$filesystem keys', 'return Object.keys($filesystem).sort().map(k => k + ":" + typeof $filesystem[k] + "/" + $filesystem[k].length + "/" + $filesystem[k].name)'],
  ['fileFromBytes shape', 'const f = $filesystem.fileFromBytes("hello", "Ab c.TXT"); return [typeof f, Object.keys(f), Object.getOwnPropertyNames(f), JSON.stringify(f), String(f), f.name, f.originalName, f.size, typeof f.reader, String(f.reader), Object.keys(f.reader), Object.getOwnPropertyNames(f.reader), Object.getPrototypeOf(f) === Object.prototype, f instanceof Object, f.constructor === Object]'],
  ['file reader open', 'const f = $filesystem.fileFromBytes("hello", "a.txt"); const r = f.reader.open(); return [typeof r, String(r), Object.keys(r), toString(r), toString(f.reader.open()), JSON.stringify(r)]'],
  ['file reader bytes', 'const f = $filesystem.fileFromBytes("hello", "a.txt"); return [show(f.reader.bytes), JSON.stringify(f.reader)]'],
  ['fileFromBytes empty', 'try { return show($filesystem.fileFromBytes("", "a.txt")) } catch (err) { return fail(err) }'],
  ['fileFromBytes array', 'return show($filesystem.fileFromBytes([104, 105], "a.txt"))'],
  ['fileFromBytes no name', 'try { return show($filesystem.fileFromBytes("hello")) } catch (err) { return fail(err) }'],
  ['fileFromBytes number name', 'try { return show($filesystem.fileFromBytes("hello", 5)) } catch (err) { return fail(err) }'],
  ['fileFromBytes object data', 'try { return show($filesystem.fileFromBytes({a: 1}, "a.json")) } catch (err) { return fail(err) }'],
  ['fileFromBytes null data', 'try { return show($filesystem.fileFromBytes(null, "a.json")) } catch (err) { return fail(err) }'],
  ['fileFromBytes number data', 'try { return show($filesystem.fileFromBytes(5, "a.json")) } catch (err) { return fail(err) }'],
  ['fileFromBytes ArrayBuffer', 'try { return show($filesystem.fileFromBytes(new Uint8Array([104, 105]).buffer, "a.txt")) } catch (err) { return fail(err) }'],
  ['fileFromBytes Uint8Array', 'try { return show($filesystem.fileFromBytes(new Uint8Array([104, 105]), "a.txt")) } catch (err) { return fail(err) }'],
  ['fileFromBytes no ext', 'return [$filesystem.fileFromBytes("<html><body>x</body></html>", "page").name, $filesystem.fileFromBytes("%PDF-1.4 x", "doc").name, $filesystem.fileFromBytes("plain", "x").name, $filesystem.fileFromBytes("plain", ".hidden.tar.gz").name]'],
  ['fileFromPath', 'const f = $filesystem.fileFromPath(W + "/a.txt"); return [show(f), String(f.reader), Object.keys(f.reader), toString(f.reader.open())]'],
  ['fileFromPath noext', 'const f = $filesystem.fileFromPath(W + "/noext"); return show(f)'],
  ['fileFromPath missing', 'try { return show($filesystem.fileFromPath(W + "/missing.txt")) } catch (err) { return fail(err) + " " + JSON.stringify(err) }'],
  ['fileFromPath dir', 'try { const f = $filesystem.fileFromPath(W + "/sub"); return [show(f), (() => { try { return toString(f.reader.open()) } catch (err) { return fail(err) } })()] } catch (err) { return fail(err) }'],
  ['fileFromURL bad', 'try { return show($filesystem.fileFromURL("http://127.0.0.1:1/x")) } catch (err) { return fail(err) + " " + JSON.stringify(err) }'],
  ['fileFromURL 404', 'try { return show($filesystem.fileFromURL("http://127.0.0.1:" + e.request.host.split(":")[1] + "/api/missing")) } catch (err) { return fail(err) }'],
  ['fileFromURL ok', 'try { const f = $filesystem.fileFromURL("http://127.0.0.1:" + e.request.host.split(":")[1] + "/api/health?x=1"); return [show(f), toString(f.reader.open())] } catch (err) { return fail(err) }'],
  ['fileFromMultipart null', 'try { return show($filesystem.fileFromMultipart(null)) } catch (err) { return fail(err) }'],
  ['fileFromMultipart obj', 'try { return show($filesystem.fileFromMultipart({filename: "a.txt", size: 3})) } catch (err) { return fail(err) }'],
  ['local shape', 'const fs = $filesystem.local(W + "/store"); try { return [typeof fs, String(fs), Object.keys(fs).sort(), JSON.stringify(fs)] } finally { fs.close() }'],
  ['newFilesystem shape', 'const fs = $app.newFilesystem(); try { return [typeof fs, String(fs), Object.keys(fs).sort().map(k => k + "/" + (typeof fs[k] === "function" ? fs[k].length : typeof fs[k]))] } finally { fs.close() }'],
  ['upload and read', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("abc", "x/y.txt"); const r = fs.getReader("x/y.txt"); try { return [String(r), Object.keys(r).sort(), r.size(), r.contentType(), typeof r.modTime(), String(r.modTime()).length > 20, toString(r), fs.exists("x/y.txt"), fs.exists("x/none")] } finally { r.close() } } finally { fs.close() }'],
  ['attributes', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("abc", "x/z.json"); const a = fs.attributes("x/z.json"); return [Object.keys(a).sort(), a.contentType, a.size, a.md5 === null ? "null" : typeof a.md5, JSON.stringify(a.metadata), typeof a.modTime, a.eTag.length] } finally { fs.close() }'],
  ['list', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("1", "l/a.txt"); fs.upload("22", "l/b/c.txt"); const l = fs.list("l/"); return l.map(o => [Object.keys(o).sort().join(","), o.key, o.size, o.isDir, typeof o.modTime, o.md5 === null ? "null" : typeof o.md5]) } finally { fs.close() }'],
  ['errors', 'const fs = $filesystem.local(W + "/store"); try { const out = []; for (const f of [() => fs.getReader("nope.txt"), () => fs.attributes("nope.txt"), () => fs.delete("nope.txt"), () => fs.copy("nope.txt", "b.txt"), () => fs.getReuploadableFile("nope.txt", true)]) { try { out.push(show(f())) } catch (err) { out.push(fail(err)) } } return out } finally { fs.close() }'],
  ['bytes reader open ops', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); return [r.len(), r.size(), r.seek(2, 0), r.len(), r.readByte(), r.len(), (() => { try { return r.unreadByte() } catch (err) { return fail(err) } })(), r.len(), r.readRune(), (() => { try { return r.read([0, 0]) } catch (err) { return fail(err) } })(), r.len(), String(r.close())]'],
  ['bytes reader read buffer', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); const b = [0, 0, 0]; const n = r.read(b); return [n, b, r.len()]'],
  ['bytes reader readAt', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); try { return [r.readAt([0,0], 1), r.len()] } catch (err) { return fail(err) }'],
  ['bytes reader writeTo', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); try { return r.writeTo(null) } catch (err) { return fail(err) }'],
  ['bytes reader seek errs', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); const out = []; for (const a of [[-1, 0], [0, 3], [100, 0], [1, 1], [-1, 2]]) { try { out.push(r.seek(a[0], a[1])) } catch (err) { out.push(fail(err)) } } return out'],
  ['bytes reader eof', 'const r = $filesystem.fileFromBytes("hi", "a.txt").reader.open(); r.seek(2, 0); const out = []; for (const f of [() => r.readByte(), () => r.read([0]), () => r.readRune()]) { try { out.push(f()) } catch (err) { out.push(fail(err) + " " + JSON.stringify(err)) } } return out'],
  ['bytes reader reset', 'const r = $filesystem.fileFromBytes("hi", "a.txt").reader.open(); try { r.reset([65, 66, 67]); return [r.len(), toString(r)] } catch (err) { return fail(err) }'],
  ['bytes reader embedded', 'const r = $filesystem.fileFromBytes("hi", "a.txt").reader.open(); return [typeof r.reader, String(r.reader), r.reader === null ? "null" : Object.keys(r.reader), JSON.stringify(r)]'],
  ['path reader open', 'const r = $filesystem.fileFromPath(W + "/a.txt").reader.open(); try { return [String(r), Object.keys(r), JSON.stringify(r), r.name(), (() => { const b = [0,0]; const n = r.read(b); return [n, b] })(), r.seek(0, 0), toString(r)] } finally { r.close() }'],
  ['path reader open missing', 'const f = $filesystem.fileFromPath(W + "/a.txt"); f.reader.path = W + "/gone.txt"; try { return show(f.reader.open()) } catch (err) { return fail(err) + " " + JSON.stringify(err) }'],
  ['multipart reader open', 'const f = $filesystem.fileFromMultipart({filename: "a.txt", size: 3}); try { return show(f.reader.open()) } catch (err) { return fail(err) + " " + JSON.stringify(err) }'],
  ['multipart header', 'const f = $filesystem.fileFromMultipart({filename: "a.txt", size: 3, header: {"X-A": ["1"]}}); const h = f.reader.header; return [Object.keys(h), JSON.stringify(h), h.header.get("x-a"), Object.keys(h.header), JSON.stringify(h.header)]'],
  ['toString values', 'return [toString("a"), toString(5), toString(1.5), toString(true), toString(null), toString(undefined), toString([1, "a"]), toString({b: 2, a: 1}), toString([104, 105]), toString(new Uint8Array([104, 105])), toString($filesystem.fileFromBytes("hey", "a.txt")), toString($filesystem.fileFromBytes("hey", "a.txt").reader)]'],
  ['toString reader max', 'const r = $filesystem.fileFromBytes("hello world", "a.txt").reader.open(); return [toString(r, 5), toString(r, 3), toString(r)]'],
  ['toBytes values', 'return [show(toBytes("ab")), show(toBytes(null)), show(toBytes([104, 105])), show(toBytes(5)), show(toBytes({a: 1})), show(toBytes($filesystem.fileFromBytes("hey", "a.txt").reader.open(), 2)), typeof toBytes("ab"), Array.isArray(toBytes("ab")), toBytes("ab") instanceof Uint8Array, toBytes("ab") instanceof ArrayBuffer]'],
  ['readerToString', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); const out = [readerToString(r, 2), readerToString(r)]; for (const v of ["abc", null, 5, {}]) { try { out.push(readerToString(v)) } catch (err) { out.push(fail(err)) } } return out'],
  ['file fields set', 'const f = $filesystem.fileFromBytes("hello", "a.txt"); f.name = "x.txt"; f.originalName = 7; f.size = "12"; const out = [f.name, f.originalName, f.size]; try { f.size = "abc"; out.push(f.size) } catch (err) { out.push(fail(err)) } f.extra = 1; out.push(f.extra === undefined, canon(f.asMap()), Object.keys(f.asMap()).sort()); return out'],
  ['file reader set', 'const f = $filesystem.fileFromBytes("hello", "a.txt"); const g = $filesystem.fileFromPath(W + "/a.txt"); f.reader = g.reader; const out = [JSON.stringify(f.reader)]; f.reader = {path: "x"}; out.push(JSON.stringify(f.reader)); f.reader = null; out.push(f.reader === null ? "null" : typeof f.reader); return out'],
  ['bytes field set', 'const f = $filesystem.fileFromBytes("hello", "a.txt"); f.reader.bytes = [65, 66]; const out = [toString(f.reader.open()), f.size]; f.reader.bytes = "CD"; out.push(toString(f.reader.open())); return out'],
  ['blob reader ops', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "r/a.txt"); const r = fs.getReader("r/a.txt"); try { const b = [0, 0]; const out = [r.read(b), b, r.seek(1, 0), toString(r), r.seek(-2, 2), toString(r), r.size(), r.contentType(), JSON.stringify(r), String(r.modTime()).length > 20, typeof r.modTime().unix()]; try { r.seek(-10, 0) } catch (err) { out.push(fail(err)) } return out } finally { r.close() } } finally { fs.close() }'],
  ['blob reader closed', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "r/b.txt"); const r = fs.getReader("r/b.txt"); r.close(); const out = []; for (const f of [() => r.close(), () => r.read([0]), () => r.size()]) { try { out.push(show(f())) } catch (err) { out.push(fail(err)) } } return out } finally { fs.close() }'],
  ['getFile', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "r/c.txt"); const r = fs.getFile("r/c.txt"); try { return [Object.keys(r), toString(r)] } finally { r.close() } } finally { fs.close() }'],
  ['attributes order', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "a/x.txt"); const a = fs.attributes("a/x.txt"); return [Object.keys(a), a.md5, a.eTag.replace(/[0-9a-f]+-/, "<t>-"), JSON.stringify(a.metadata), typeof a.createTime, String(a.createTime), JSON.stringify(Object.assign({}, a, {modTime: 0, eTag: 0})), JSON.stringify(a).replace(/"modTime":"[^"]*"/, "<m>").replace(/"etag":"[^"]*"/, "<e>")] } finally { fs.close() }'],
  ['attributes set', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "a/y.txt"); const a = fs.attributes("a/y.txt"); a.contentType = "x/y"; a.size = 9; a.metadata = {k: "v"}; a.foo = 1; return [a.contentType, a.size, JSON.stringify(a.metadata), a.foo === undefined, fs.attributes("a/y.txt").contentType] } finally { fs.close() }'],
  ['uploadFile', 'const fs = $filesystem.local(W + "/store"); try { const f = $filesystem.fileFromBytes("<b>x</b>", "Page One.html"); fs.uploadFile(f, "u/" + f.name); const a = fs.attributes("u/" + f.name); return [a.contentType, JSON.stringify(a.metadata), toString(fs.getReader("u/" + f.name))] } finally { fs.close() }'],
  ['uploadMultipart', 'const fs = $filesystem.local(W + "/store"); try { const out = []; try { fs.uploadMultipart({filename: "m.txt", size: 2}, "u/m.txt"); out.push("ok") } catch (err) { out.push(fail(err)) } try { fs.uploadMultipart(null, "u/n.txt") } catch (err) { out.push(fail(err)) } return out } finally { fs.close() }'],
  ['upload values', 'const fs = $filesystem.local(W + "/store"); try { const out = []; for (const v of ["", [104, 105], 5, null, {a: 1}]) { try { fs.upload(v, "v/k.bin"); out.push(fs.attributes("v/k.bin").size + ":" + fs.attributes("v/k.bin").contentType) } catch (err) { out.push(fail(err)) } } return out } finally { fs.close() }'],
  ['list and delete', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("1", "d/a.txt"); fs.upload("22", "d/b/c.txt"); const l = fs.list("d/"); const out = [Object.keys(l[0]), JSON.stringify(l.map(o => Object.assign({}, o, {modTime: 0}))), fs.isEmptyDir("d"), fs.isEmptyDir("d/b"), fs.isEmptyDir("zz"), show(fs.deletePrefix("d/")), fs.list("d/").length, fs.isEmptyDir("d")]; try { out.push(show(fs.deletePrefix(""))) } catch (err) { out.push(fail(err)) } return out } finally { fs.close() }'],
  ['copy', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "c/a.txt"); fs.copy("c/a.txt", "c/b.txt"); return [toString(fs.getReader("c/b.txt")), JSON.stringify(fs.attributes("c/b.txt").metadata)] } finally { fs.close() }'],
  ['getReuploadableFile', 'const fs = $filesystem.local(W + "/store"); try { const f0 = $filesystem.fileFromBytes("hello", "Orig Name.txt"); fs.uploadFile(f0, "g/" + f0.name); const a = fs.getReuploadableFile("g/" + f0.name, true); const b = fs.getReuploadableFile("g/" + f0.name, false); return [show(a), b.originalName, b.name === a.name, Object.keys(a.reader), typeof a.reader.open] } finally { fs.close() }'],
  ['createThumb', 'const fs = $filesystem.local(W + "/store"); try { const out = []; for (const s of ["10x10", "0x0", "abc"]) { try { fs.createThumb("nope.png", "t/x.png", s); out.push("ok") } catch (err) { out.push(fail(err)) } } fs.upload("not an image", "t/a.png"); try { fs.createThumb("t/a.png", "t/thumb.png", "10x10") } catch (err) { out.push(fail(err)) } return out } finally { fs.close() }'],
  ['newWriter', 'const fs = $filesystem.local(W + "/store"); try { const w = fs.newWriter("w/a.txt", null); return [Object.keys(w), JSON.stringify(w), (() => { try { return w.write([104, 105]) } catch (err) { return fail(err) } })(), (() => { try { return show(w.close()) } catch (err) { return fail(err) } })(), toString(fs.getReader("w/a.txt"))] } finally { fs.close() }'],
  ['setContext null', 'const fs = $filesystem.local(W + "/store"); try { return [(() => { try { return show(fs.setContext(null)) } catch (err) { return fail(err) } })()] } finally { fs.close() }'],
  ['close twice', 'const fs = $filesystem.local(W + "/store"); fs.close(); try { return [show(fs.close()), (() => { try { return fs.exists("x") } catch (err) { return fail(err) } })()] } catch (err) { return fail(err) }'],
  ['local errors', 'const out = []; for (const p of ["", W + "/a.txt"]) { try { const fs = $filesystem.local(p); out.push(String(fs)); fs.close() } catch (err) { out.push(fail(err)) } } return out'],
  ['s3 errors', 'const out = []; for (const a of [["", "r", "http://x", "a", "s", false], ["b", "", "http://x", "a", "s", false], ["b", "r", "", "a", "s", false]]) { try { const fs = $filesystem.s3(...a); out.push(Object.keys(fs).length); fs.close() } catch (err) { out.push(fail(err)) } } return out'],
  ['newBackupsFilesystem', 'const fs = $app.newBackupsFilesystem(); try { fs.upload("x", "probe.txt"); return [fs.exists("probe.txt"), fs.list("").map(o => o.key)] } finally { fs.delete("probe.txt"); fs.close() }'],
  ['record unsaved', 'const c = new Collection({type: "base", name: "fs_docs_" + $security.randomString(4), fields: [{type: "file", name: "doc", maxSelect: 2, maxSize: 1000}]}); $app.save(c); const r = new Record(c); const f = $filesystem.fileFromBytes("hello", "Doc.txt"); r.set("doc", [f, "old.txt"]); const u = r.get("doc:unsaved"); const out = [show(r.get("doc")), Array.isArray(u), u.length, u[0] === f, JSON.stringify(u[0])]; $app.save(r); out.push(show(r.get("doc")), show(r.get("doc:unsaved"))); $app.delete(c); return out'],
  ['record set single', 'const c = new Collection({type: "base", name: "fs_one_" + $security.randomString(4), fields: [{type: "file", name: "doc", maxSize: 1000}]}); $app.save(c); const r = new Record(c); r.set("doc", $filesystem.fileFromBytes("hello", "One.txt")); const out = [show(r.get("doc")), show(r.getUnsavedFiles("doc").map(x => x.originalName))]; $app.save(r); out.push(show(r.get("doc")).replace(/one_[a-z0-9]+/, "one_<r>")); $app.delete(c); return out'],
  ['reuploadable shape', 'const fs = $filesystem.local(W + "/store"); try { const f0 = $filesystem.fileFromBytes("hello", "Orig Name.txt"); fs.uploadFile(f0, "g/" + f0.name); const a = fs.getReuploadableFile("g/" + f0.name, true); const b = fs.getReuploadableFile("g/" + f0.name, false); return [show(a), typeof a.reader, a.reader.name, a.reader.length, Object.keys(a.reader), b.originalName, b.name === a.name, a.name === f0.name, b.name.startsWith("orig_name_"), JSON.stringify(a)] } finally { fs.close() }'],
  ['reuploadable call', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "g/x.txt"); const a = fs.getReuploadableFile("g/x.txt", true); const r = a.reader(); try { return [show(a.originalName), Object.keys(r), toString(r)] } finally { r.close() } } catch (err) { return fail(err) } finally { fs.close() }'],
  ['reuploadable upload', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "g/y.txt"); const a = fs.getReuploadableFile("g/y.txt", false); fs.uploadFile(a, "h/" + a.name); return [toString(fs.getReader("h/" + a.name)), JSON.stringify(fs.attributes("h/" + a.name).metadata)] } catch (err) { return fail(err) } finally { fs.close() }'],
  ['readerToString "abc"', 'try { return readerToString("abc") } catch (err) { return fail(err) }'],
  ['readerToString 5', 'try { return readerToString(5) } catch (err) { return fail(err) }'],
  ['readerToString {}', 'try { return readerToString({}) } catch (err) { return fail(err) }'],
  ['readerToString file', 'try { return readerToString($filesystem.fileFromBytes("hey", "a.txt")) } catch (err) { return fail(err) }'],
  ['readerToString ok', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); return [readerToString(r, 2), readerToString(r), readerToString(r)]'],
  ['readerToString null', 'try { return readerToString(null) } catch (err) { return fail(err) }'],
  ['toString reader error', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "q/a.txt"); const r = fs.getReader("q/a.txt"); r.close(); try { return toString(r) } catch (err) { return fail(err) } } finally { fs.close() }'],
  ['toBytes edge', 'return [show(toBytes([300, 1.7, true, null, "7"])), show(toBytes([-1])), show(toBytes(["a"])), show(toBytes(1.5)), show(toBytes(true)), show(toBytes(undefined)), show(toBytes(new Uint8Array([1, 2]).buffer)), show(toBytes([[1]])), show(toBytes({b: [2], a: "x"}))]'],
  ['toString edge', 'return [toString(new Uint8Array([104, 105]).buffer), toString(1e21), toString(-0), toString(NaN), toString(new Date(0)) === "" ? "empty" : "date", toString([]), toString({}), toString(() => 1), toString(Symbol("s"))]'],
  ['toString maxes', 'const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); return [toString(r, -1), toString(r, 0)]'],
  ['uploadMultipart script header', 'const fs = $filesystem.local(W + "/store"); try { fs.uploadMultipart({filename: "m.txt", size: 2}, "u/m.txt"); return "ok" } catch (err) { return fail(err) + " " + errJson(err) } finally { fs.close() }'],
  ['uploadMultipart undefined', 'const fs = $filesystem.local(W + "/store"); try { fs.uploadMultipart(undefined, "u/n.txt"); return "ok" } catch (err) { return fail(err) } finally { fs.close() }'],
  ['fileFromMultipart fields', 'const f = $filesystem.fileFromMultipart({filename: "dir/x y.txt", size: "7", header: {"content-type": ["text/plain"]}, extra: 1}); return [f.name.replace(/_[a-z0-9]{10}/, "_<r>"), f.originalName, f.size, JSON.stringify(f.reader.header), f.reader.header.header.get("Content-Type"), f.reader.header.header.values("content-type")]'],
  ['fileFromMultipart bad', 'const out = []; for (const v of ["x", 5, [1]]) { try { out.push(show($filesystem.fileFromMultipart(v))) } catch (err) { out.push(fail(err)) } } return out'],
  ['mimeheader methods', 'const f = $filesystem.fileFromMultipart({filename: "a.txt"}); const h = f.reader.header.header; h.add("x-a", "1"); h.add("X-A", 2); h.set("y", "3"); const out = [h.get("x-a"), show(h.values("X-A")), h.get("Y"), show(h.values("none")), h.get("none")]; h.del("x-a"); out.push(h.get("x-a"), JSON.stringify(f.reader.header), Object.keys(h)); return out'],
  ['findUploadedFiles json', 'try { return show(e.findUploadedFiles("f")) } catch (err) { return fail(err) + " " + errJson(err) }'],
  ['findUploadedFiles missing', 'try { return show(e.findUploadedFiles("nope")) } catch (err) { return fail(err) + " " + errJson(err) }', { files: [['f', 'a.txt', 'hello', 'text/plain']] }],
  ['findUploadedFiles shape', 'const fs = e.findUploadedFiles("f"); return [fs.length, fs.map(f => [f.name.replace(/_[a-z0-9]{10}/, "_<r>"), f.originalName, f.size, Object.keys(f.reader), Object.keys(f.reader.header), f.reader.header.filename, f.reader.header.size, JSON.stringify(f.reader.header.header), f.reader.header.header.get("content-type"), f.reader.header.header.get("Content-Disposition")])]', { files: [['f', 'a.txt', 'hello', 'text/plain'], ['f', 'dir/B c.bin', 'xyz', '']] }],
  ['findUploadedFiles open', 'const f = e.findUploadedFiles("f")[0]; const r = f.reader.open(); try { return [String(r), Object.keys(r), JSON.stringify(r), toString(r)] } finally { r.close() }', { files: [['f', 'a.txt', 'hello', 'text/plain']] }],
  ['findUploadedFiles after requestInfo', 'const info = e.requestInfo(); const fs = e.findUploadedFiles("f"); return [Object.keys(info.body).sort(), fs.length, toString(fs[0].reader.open())]', { files: [['f', 'a.txt', 'hello', 'text/plain']] }],
  ['section reader ops', 'const r = e.findUploadedFiles("f")[0].reader.open(); const tries = (fns) => fns.map((f) => { try { return show(f()) } catch (err) { return fail(err) } }); try { const b = new Uint8Array(4); return tries([() => r.size(), () => r.seek(2, 0), () => r.read(b), () => toString(b), () => r.read(b), () => r.read(b), () => r.seek(-3, 2), () => r.seek(1, 1), () => r.seek(0, 3), () => r.seek(-9, 0), () => r.seek(50, 0), () => r.read(b), () => r.readAt(b, 1), () => toString(b), () => r.readAt(b, 4), () => toString(b), () => r.readAt(b, 6), () => r.readAt(b, -1), () => r.readAt([], 6), () => r.seek(0, 0), () => toString(r.sectionReader), () => r.closer, () => { r.closer = 5; return r.closer }, () => { r.sectionReader = 5; return typeof r.sectionReader }]) } finally { r.close() }', { files: [['f', 'a.txt', 'hello!', 'text/plain']] }],
  ['bytes reader runes', 'const r = $filesystem.fileFromBytes("a\\u00e9\\u65e5\\ud83d\\ude00", "a.txt").reader.open(); const out = []; for (const f of [() => r.unreadRune(), () => r.readRune(), () => r.readRune(), () => r.unreadRune(), () => r.unreadRune(), () => r.readRune(), () => r.readRune(), () => r.readByte(), () => r.unreadRune(), () => r.readRune(), () => r.seek(0, 0), () => r.unreadByte(), () => r.unreadRune(), () => { r.reset([0xe9, 0x61]); return r.readRune() }, () => r.readRune(), () => r.readRune()]) { try { out.push(show(f())) } catch (err) { out.push(fail(err)) } } return out'],
  ['bytes reader writes', 'const fs = $filesystem.local(W + "/store"); try { const r = $filesystem.fileFromBytes("hello", "a.txt").reader.open(); r.readByte(); const w = fs.newWriter("wt/a.txt", null); const out = [r.writeTo(w), r.len(), r.writeTo(w)]; w.close(); out.push(toString(fs.getReader("wt/a.txt"))); const b = fs.getReader("wt/a.txt"), w2 = fs.newWriter("wt/b.txt", null); out.push(b.writeTo(w2)); w2.close(); b.close(); out.push(toString(fs.getReader("wt/b.txt"))); for (const v of [5, "x", {}]) { try { r.writeTo(v) } catch (err) { out.push(fail(err)) } } return out } finally { fs.close() }'],
  ['findUploadedFiles header open', 'const f = e.findUploadedFiles("f")[0]; const r = f.reader.header.open(); try { return [Object.keys(r), toString(r)] } finally { r.close() }', { files: [['f', 'a.txt', 'hello', 'text/plain']] }],
  ['findUploadedFiles upload', 'const f = e.findUploadedFiles("f")[0]; const fs = $filesystem.local(W + "/store"); try { fs.uploadFile(f, "mp/" + f.name); fs.uploadMultipart(f.reader.header, "mp/raw.txt"); return [toString(fs.getReader("mp/" + f.name)), JSON.stringify(fs.attributes("mp/" + f.name).metadata), fs.attributes("mp/raw.txt").contentType, JSON.stringify(fs.attributes("mp/raw.txt").metadata)] } finally { fs.close() }', { files: [['f', 'a b.txt', 'hello', 'text/plain']] }],
  ['formdata file send', 'const fd = new FormData(); fd.append("f", "v"); fd.append("f", $filesystem.fileFromBytes("hello", "Hi \\"q\\".txt")); fd.append("f", 5); const res = $http.send({url: ECHO, method: "POST", body: fd}); return [res.statusCode, res.json.type, res.json.raw]'],
  ['formdata file get', 'const fd = new FormData(); const f = $filesystem.fileFromBytes("hello", "a.txt"); fd.append("f", f); return [show(fd.get("f")).replace(/_[a-z0-9]{10}/, "_<r>"), JSON.stringify(fd.values()).replace(/_[a-z0-9]{10}/, "_<r>")]'],
  ['formdata file path', 'const fd = new FormData(); fd.append("f", $filesystem.fileFromPath(W + "/a.txt")); const res = $http.send({url: ECHO, method: "POST", body: fd}); return res.json.raw'],
  ['formdata file error', 'const fd = new FormData(); const f = $filesystem.fileFromPath(W + "/a.txt"); f.reader.path = W + "/gone.txt"; fd.append("f", f); try { return $http.send({url: ECHO, method: "POST", body: fd}).statusCode } catch (err) { return fail(err) }'],
  ['mail attachments reader', 'const m = new MailerMessage({attachments: {"a.txt": $filesystem.fileFromBytes("hi", "a.txt").reader.open(), "b.txt": $filesystem.fileFromPath(W + "/a.txt").reader.open()}}); return [Object.keys(m.attachments).sort(), Object.keys(m.attachments).sort().map(k => k + "=" + JSON.stringify(m.attachments[k])), JSON.stringify(m).length > 0]'],
  ['mail attachments file', 'try { const m = new MailerMessage({attachments: {"a.txt": $filesystem.fileFromBytes("hi", "a.txt")}}); return JSON.stringify(m.attachments) } catch (err) { return fail(err) }'],
  ['serve', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("hello", "s/a.txt"); fs.serve(e.response, e.request, "s/a.txt", "Name.txt"); return "=" } catch (err) { return fail(err) } finally { fs.close() }'],
  ['serve missing', 'const fs = $filesystem.local(W + "/store"); try { fs.serve(e.response, e.request, "s/none.txt", "x.txt"); return "served" } catch (err) { return fail(err) } finally { fs.close() }'],
  ['newWriter options', 'const fs = $filesystem.local(W + "/store"); try { const w = fs.newWriter("w/b.bin", {contentType: "x/y", metadata: {k: "v"}, cacheControl: "no-cache"}); w.write("abc"); w.close(); const a = fs.attributes("w/b.bin"); return [a.contentType, JSON.stringify(a.metadata), a.cacheControl, a.size] } catch (err) { return fail(err) } finally { fs.close() }'],
  ['newWriter readFrom', 'const fs = $filesystem.local(W + "/store"); try { const w = fs.newWriter("w/c.txt", null); const n = w.readFrom($filesystem.fileFromBytes("hello", "a.txt").reader.open()); w.close(); return [n, toString(fs.getReader("w/c.txt")), fs.attributes("w/c.txt").contentType] } catch (err) { return fail(err) } finally { fs.close() }'],
  ['newWriter closed', 'const fs = $filesystem.local(W + "/store"); try { const w = fs.newWriter("w/d.txt", null); w.close(); const out = []; for (const f of [() => w.write("x"), () => w.close()]) { try { out.push(show(f())) } catch (err) { out.push(fail(err)) } } return out } finally { fs.close() }'],
  ['newWriter bad opts', 'const fs = $filesystem.local(W + "/store"); try { const w = fs.newWriter("w/e.txt", "x"); return Object.keys(w) } catch (err) { return fail(err) } finally { fs.close() }'],
  ['setContext values', 'const fs = $filesystem.local(W + "/store"); const out = []; for (const v of [undefined, 5, {}]) { try { out.push(show(fs.setContext(v))) } catch (err) { out.push(fail(err)) } } fs.close(); return out'],
  ['deletePrefix error', 'const fs = $filesystem.local(W + "/store"); try { const errs = fs.deletePrefix(""); return [errs.length, Object.keys(errs[0]), errs[0].error(), String(errs[0]), JSON.stringify(errs[0])] } finally { fs.close() }'],
  ['list empty', 'const fs = $filesystem.local(W + "/store"); try { return [show(fs.list("nothing/")), show(fs.list("").map(o => [Object.keys(o), o.key, o.size, o.isDir, o.md5, String(o.modTime).length > 20]))] } finally { fs.close() }'],
  ['list object set', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("1", "lo/a.txt"); const o = fs.list("lo/")[0]; o.key = 5; o.size = "9"; o.isDir = 1; o.md5 = [1]; o.x = 1; return [o.key, o.size, o.isDir, show(o.md5), o.x === undefined, String(o.modTime).length > 10] } finally { fs.close() }'],
  ['attributes json full', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("", "at/e.txt"); const a = fs.attributes("at/e.txt"); return [a.size, a.contentType, show(a.md5), a.eTag.replace(/[0-9a-f]+-/, "<t>-"), typeof a.modTime.unix()] } finally { fs.close() }'],
  ['exists errors', 'const fs = $filesystem.local(W + "/store"); try { return [fs.exists(""), fs.exists("../x"), fs.exists("a/../../x")] } catch (err) { return fail(err) } finally { fs.close() }'],
  ['key errors', 'const fs = $filesystem.local(W + "/store"); const out = []; for (const k of ["", "../x", "a\\\\b", "a//b", "/abs"]) { try { fs.upload("x", k); out.push("ok " + k) } catch (err) { out.push(fail(err)) } } fs.close(); return out'],
  ['local relative', 'const fs = $filesystem.local("fs_rel_probe"); try { fs.upload("x", "a.txt"); return fs.exists("a.txt") } finally { fs.deletePrefix(""); fs.close() }'],
  ['delete then isEmptyDir', 'const fs = $filesystem.local(W + "/store"); try { fs.upload("1", "de/a.txt"); fs.delete("de/a.txt"); return [fs.exists("de/a.txt"), fs.isEmptyDir("de"), (() => { try { fs.delete("de/a.txt"); return "ok" } catch (err) { return fail(err) } })()] } finally { fs.close() }'],
  ['createThumb ok', 'const fs = $filesystem.local(W + "/store"); try { const png = [137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,0,1,0,0,0,1,8,6,0,0,0,31,21,196,137,0,0,0,13,73,68,65,84,120,156,99,248,207,192,240,31,0,5,0,1,255,137,153,61,29,0,0,0,0,73,69,78,68,174,66,96,130]; fs.upload(png, "t/p.png"); fs.createThumb("t/p.png", "t/thumbs/p_2x2.png", "2x2"); const a = fs.attributes("t/thumbs/p_2x2.png"); return [a.contentType, a.size > 0, JSON.stringify(a.metadata)] } catch (err) { return fail(err) } finally { fs.close() }'],
  ['file reader types', 'return [typeof $filesystem.fileFromBytes("x", "a").reader.open, $filesystem.fileFromBytes("x", "a").reader.open.name, $filesystem.fileFromBytes("x", "a").asMap.name]'],
  ['file instanceof', 'const f = $filesystem.fileFromBytes("x", "a"); return [Object.getPrototypeOf(f) === Object.prototype, f.constructor === Object, delete f.name, f.name.length > 0, Object.isExtensible(f), Object.isFrozen(f)]'],
  ['formdata identity', 'const fd = new FormData(); const f = $filesystem.fileFromBytes("hello", "a.txt"); fd.append("f", f); return [fd.get("f") === f, fd.get("f") === fd.get("f")]'],
  ['byte slices', 'const b = toBytes("ab"); const out = [Array.isArray(b), b.length, toString(b), toString({b: b}), JSON.stringify(b), typeof b[0]]; b[0] = 65; out.push(toString(b)); b.push(67); out.push(toString(b), b.length); b[1] = 300; out.push(toString(b).length, toBytes(b)); return out'],
  ['byte slice copies', 'const b = toBytes("hey"); return [toString(b.slice(1)), toString(Array.from(b)), toString([...b]), toString(b.map(x => x + 1))]'],
  ['http body bytes', 'const res = $http.send({url: "http://127.0.0.1:" + e.request.host.split(":")[1] + "/api/health"}); return [Array.isArray(res.body), toString(res.body) === res.raw, toString({b: res.body}).slice(0, 12)]'],
  ['bytes field element', 'const f = $filesystem.fileFromBytes("hello", "a.txt"); const b = f.reader.bytes; b[0] = 72; return [toString(f.reader.open()), toString(b), f.reader.bytes === f.reader.bytes]'],
];

// The echo server for FormData bodies sent with $http.send.
const echo = createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const raw = Buffer.concat(chunks).toString('utf8').replace(/[0-9a-f]{60}/g, '<b>');
    res.setHeader('content-type', 'application/json');
    res.end(JSON.stringify({ type: String(req.headers['content-type']).replace(/boundary=[0-9a-f]+/, 'boundary=<b>'), raw }));
  });
});
await new Promise((resolve) => echo.listen(0, '127.0.0.1', resolve));
const echoUrl = `http://127.0.0.1:${echo.address().port}/echo`;

const dir = mkdtempSync(join(tmpdir(), `fs-probe-${kind}-`));
const work = mkdtempSync(join(tmpdir(), `fs-work-${kind}-`));
writeFileSync(join(work, 'a.txt'), 'file a');
writeFileSync(join(work, 'noext'), '<html><body>x</body></html>');
mkdirSync(join(work, 'sub'));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const mask = (s) => s
  .replaceAll(work.replaceAll('\\', '\\\\\\\\'), '<W>').replaceAll(work.replaceAll('\\', '\\\\'), '<W>').replaceAll(work, '<W>')
  .replace(/_[a-z0-9]{10}(?=[.\\"])/g, '_<rand>')
  // a name shorter than 3 letters gets 10 random ones (PocketBase's normalizeName)
  .replace(/(?<![A-Za-z0-9_])[a-z0-9]{10,11}(?=_<r(and)?>)/g, '<short>')
  .replace(/\.[0-9a-f]{16}\.tmp/g, '.<hex>.tmp')
  .replace(/[0-9a-f]{16}-(?=[0-9])/g, '<t>-');
const cwd = process.cwd();
try {
  process.chdir(work);
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    const su = new PocketBase(server.url);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    for (const [label, code, multi] of cases) {
      let init;
      if (multi) {
        const fd = new FormData();
        fd.append('code', code);
        fd.append('w', work);
        fd.append('echo', echoUrl);
        for (const [k, v] of Object.entries(multi.fields ?? {})) fd.append(k, v);
        for (const [field, name, content, type] of multi.files ?? []) fd.append(field, new Blob([content], { type: type ?? '' }), name);
        init = { method: 'POST', headers: { authorization: su.authStore.token }, body: fd };
      } else {
        init = {
          method: 'POST',
          headers: { 'content-type': 'application/json', authorization: su.authStore.token },
          body: JSON.stringify({ code, w: work, echo: echoUrl }),
        };
      }
      // A connection for each request: after the "serve" case, which writes more than its Content-Length, Go closes the
      // connection without saying so, and the next request on it now and then ends in ECONNRESET.
      init.headers.connection = 'close';
      const res = await fetch(server.url + '/fs', init);
      const text = await res.text();
      let line;
      try {
        const j = JSON.parse(text);
        line = 'error' in j ? `error ${j.error}` : j.value;
      } catch {
        line = `${res.status} ${text}`;
      }
      console.log(mask(`${label}: ${res.status === 200 ? line : `${res.status} ${text}`}`).replaceAll(server.url, '<url>').replaceAll(echoUrl, '<echo>'));
    }
  } finally {
    await server.stop();
  }
} finally {
  process.chdir(cwd);
  echo.close();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
