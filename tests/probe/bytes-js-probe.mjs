// Bytes a hook reads. Part "text": bytes that aren't valid UTF-8 become text with one U+FFFD for each bad byte, as a Go
// string does (toString, readerToString, files, commands, a query, an HTTP answer, the request's body, templates). Part
// "bmp": $filesystem's createThumb of BMP files (golang.org/x/image/bmp: 1 to 32 bits, both row orders, the headers with
// transparency, and the files it refuses), the thumb's bytes as a hash. One line per case; run it with pb and sb and diff
// the two outputs:
//   node tests/probe/bytes-js-probe.mjs pb > pb.txt; node tests/probe/bytes-js-probe.mjs sb > sb.txt
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb';
const hooks = mkdtempSync(join(tmpdir(), 'bytes-js-'));

writeFileSync(join(hooks, 'bytes.pb.js'), String.raw`
routerAdd("POST", "/text", (e) => {
  const out = [], line = (n, f) => { try { const v = f(); out.push(n + " -> " + (typeof v === "string" ? v.length + ": " + Array.from(v).map((c) => c.codePointAt(0).toString(16)).join(" ") : JSON.stringify(v))) } catch (err) { out.push(n + " throws " + err) } }
  const samples = { cut: [0xe2, 0x82], "cut 4": [0xf0, 0x9f, 0x98], lone: [0x80, 0x41], overlong: [0xc0, 0xaf], surrogate: [0xed, 0xa0, 0x80], "too high": [0xf4, 0x90, 0x80, 0x80], mixed: [0x41, 0xe2, 0x82, 0x42, 0xff], good: [0xc3, 0xa9, 0xf0, 0x9f, 0x98, 0x80], "with a zero": [0x41, 0, 0x42] }
  const root = $os.tempDir() + "/bytes-js-" + $security.randomString(8), db = $app.db()
  $os.mkdirAll(root, 0o755)
  const open = (b) => $filesystem.fileFromBytes(b, "x").reader.open()
  for (const [n, b] of Object.entries(samples)) {
    const hex = b.map((x) => x.toString(16).padStart(2, "0")).join("")
    line(n + " toString", () => toString(b))
    line(n + " toString of a reader", () => { const r = open(b); try { return toString(r) } finally { r.close() } })
    line(n + " readerToString", () => { const r = open(b); try { return readerToString(r) } finally { r.close() } })
    line(n + " readFile", () => { $os.writeFile(root + "/f", b, 0o644); return toString($os.readFile(root + "/f")) })
    line(n + " template", () => { $os.writeFile(root + "/t", b, 0o644); return $template.loadFiles(root + "/t").render({}) })
    line(n + " column", () => { const r = new DynamicModel({ s: "" }); db.newQuery("SELECT CAST(x'" + hex + "' AS TEXT) AS s").one(r); return r.s })
    line(n + " blob column", () => { const r = new DynamicModel({ s: "" }); db.newQuery("SELECT x'" + hex + "' AS s").one(r); return r.s })
    line(n + " nullable column", () => { const r = new DynamicModel({ s: nullString() }); db.newQuery("SELECT CAST(x'" + hex + "' AS TEXT) AS s").one(r); return String(r.s) })
    line(n + " command", () => toString($os.exec("node", "-e", "process.stdout.write(Buffer.from([" + b + "]))").output()))
    line(n + " Buffer", () => Buffer.from(b).toString())
    line(n + " encrypted", () => $security.decrypt($security.encrypt(b, "a".repeat(32)), "a".repeat(32)))
    line(n + " hash", () => $security.sha256(toString(b)))
    line(n + " answer", () => { const r = $http.send({ url: "http://" + e.request.host + "/raw", method: "POST", body: JSON.stringify(b) }); return [toString(r.body).length, r.raw.length] })
  }
  line("body", () => readerToString(e.request.body))
  $os.removeAll(root)
  return e.json(200, out)
})
routerAdd("POST", "/raw", (e) => e.blob(200, "application/octet-stream", JSON.parse(readerToString(e.request.body))))
routerAdd("POST", "/bmp", (e) => {
  const fs = $app.newFilesystem(), out = []
  try {
    e.findUploadedFiles("f").forEach((f, i) => {
      fs.uploadFile(f, "b/" + i)
      for (const size of ["10x10", "0x15", "20x0", "10x20f", "10x20t", "10x20b", "80x80"]) {
        const name = f.originalName + " " + size, key = "t/" + i + size
        try { fs.createThumb("b/" + i, key, size); const s = toBytes(fs.getReader(key)); out.push(name + " -> " + s.length + " " + fs.attributes(key).contentType + " " + $security.sha256(s.join())) } catch (err) { out.push(name + " throws " + String(err).replace(/\[key[^\]]*\]/, "[key]")) }
      }
    })
  } finally { fs.close() }
  return e.json(200, out)
})`);

function bmp(bits, w, h, { topDown = false, compression = 0, header = 40, colors = 0, planes = 1, offset, alpha } = {}) {
  const row = Math.ceil((Math.abs(w) * bits) / 32) * 4, palette = (bits <= 8 ? colors || 1 << bits : colors) * 4, start = 14 + header + palette, b = Buffer.alloc(start + row * h);
  b.write('BM'); b.writeUInt32LE(b.length, 2); b.writeUInt32LE(offset ?? start, 10); b.writeUInt32LE(header, 14);
  b.writeInt32LE(w, 18); b.writeInt32LE(topDown ? -h : h, 22); b.writeUInt16LE(planes, 26); b.writeUInt16LE(bits, 28); b.writeUInt32LE(compression, 30); b.writeUInt32LE(colors, 46);
  if (header >= 108 && compression === 3) [0xff0000, 0xff00, 0xff, 0xff000000].forEach((mask, i) => b.writeUInt32LE(mask, 54 + 4 * i));
  for (let i = 0; i < palette; i++) b[14 + header + i] = i % 4 === 3 ? 0 : (i * 37) & 255;
  for (let i = start; i < b.length; i++) b[i] = alpha !== undefined && (i - start) % 4 === 3 ? alpha : (i * 73 + (i >> 5) * 11) & 255;
  return b;
}
const files = {
  '24 bits': bmp(24, 40, 30), '24 bits, odd size': bmp(24, 41, 31), '24 bits, top down': bmp(24, 40, 30, { topDown: true }), '24 bits, large': bmp(24, 160, 120), '24 bits, colors': bmp(24, 40, 30, { colors: 4 }), '24 bits, newest header': bmp(24, 40, 30, { header: 124 }),
  '32 bits': bmp(32, 40, 30), '32 bits, top down': bmp(32, 40, 30, { topDown: true }), '32 bits with transparency': bmp(32, 40, 30, { header: 108 }), '32 bits with masks': bmp(32, 40, 30, { header: 108, compression: 3 }), '32 bits, newest header': bmp(32, 40, 30, { header: 124, compression: 3 }), '32 bits, all opaque': bmp(32, 40, 30, { header: 124, alpha: 255 }), '32 bits, all clear': bmp(32, 40, 30, { header: 124, alpha: 0 }),
  '8 bits': bmp(8, 40, 30), '8 bits, top down': bmp(8, 41, 30, { topDown: true }), '8 bits, few colors': bmp(8, 40, 30, { colors: 16 }), '4 bits': bmp(4, 41, 30), '4 bits, few colors': bmp(4, 41, 30, { colors: 3 }), '2 bits': bmp(2, 41, 30), '1 bit': bmp(1, 41, 30),
  '16 bits': bmp(16, 40, 30), compressed: bmp(8, 40, 30, { compression: 1 }), 'masks in an old header': bmp(32, 40, 30, { compression: 3 }), 'too many colors': bmp(4, 40, 30, { colors: 17 }), 'other offset': bmp(24, 40, 30, { offset: 60 }), 'two planes': bmp(24, 40, 30, { planes: 2 }), 'old header': bmp(24, 40, 30, { header: 64 }),
  'no width': bmp(24, 0, 30), 'no size': bmp(24, 0, 0), 'negative width': bmp(24, -40, 30), 'cut in a row': bmp(24, 40, 30).subarray(0, 3000), 'cut after the header': bmp(24, 40, 30).subarray(0, 54), 'cut in the header': bmp(24, 40, 30).subarray(0, 40), 'cut early': bmp(24, 40, 30).subarray(0, 16), 'cut in the colors': bmp(8, 40, 30).subarray(0, 100), 'cut before the colors': bmp(8, 40, 30).subarray(0, 54),
};

const server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooks] });
try {
  const form = new FormData();
  for (const [name, data] of Object.entries(files)) form.append('f', new Blob([data]), name);
  const answers = await Promise.all([['text', Buffer.from([0x41, 0xe2, 0x82, 0xff, 0xf0, 0x9f])], ['bmp', form]].map(async ([part, body]) => [part, await (await fetch(server.url + '/' + part, { method: 'POST', body })).json()]));
  for (const [part, lines] of answers) {
    if (!Array.isArray(lines)) throw new Error(part + ': ' + JSON.stringify(lines));
    for (const l of lines) console.log(`${part} ${l}`);
  }
} finally {
  await server.stop();
  rmSync(hooks, { recursive: true, force: true, maxRetries: 10 });
}
