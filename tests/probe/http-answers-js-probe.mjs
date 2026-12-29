// $http.send against servers that answer oddly: one block for each answer, with what the hook gets, whether the next
// request goes over the same connection, and what the server was asked. http-js-probe.mjs has the ordinary cases.
// The server is a plain TCP one, so every byte of an answer is ours: status lines, headers, lengths, chunks, compressed
// bodies, connections that end or break. Then certificates nobody knows, NO_PROXY in all its forms, and cookies that a
// script changes.
// Nothing here depends on who is faster: an answer that ends the connection isn't followed by a second request, and the
// others wait a moment first, so that what the server sent too much has arrived.
// Usage: node tests/probe/http-answers-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createServer as createTlsServer } from 'node:tls';
import zlib from 'node:zlib';
import { anyDnsServer } from '../lib/dns.mjs';
import { startServer } from '../lib/servers.mjs';
import { makeCertificate } from '../lib/x509.mjs';

const kind = process.argv[2] ?? 'pb';
// (RST only with nothing sent before it: what a client has not read yet by then is lost on Windows, so it would be chance)
const FIN = Symbol('the end'), RST = Symbol('broken');
const L = (s) => (Buffer.isBuffer(s) ? s : Buffer.from(s, 'latin1'));
const cat = (...parts) => Buffer.concat(parts.map(L));

const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const { code, T } = e.requestInfo().body
  const plain = (x, depth) => {
    if (depth > 20) return "<deep>"
    if (x === undefined) return "<undefined>"
    if (x === null || typeof x !== "object") return x
    if (Array.isArray(x)) return Array.from(x, (y) => plain(y, depth + 1))
    const out = {}
    for (const k of Object.keys(x).sort()) out[k] = plain(x[k], depth + 1)
    return out
  }
  const S = (v) => { try { return JSON.stringify(plain(v, 0)) } catch (err) { return "(json: " + err + ")" } }
  const text = (body) => body.length > 200 ? body.length + " bytes" : JSON.stringify(toString(body))
  const D = (r) => r.statusCode + " " + S(r.headers) + " " + text(r.body) + (r.json === null ? "" : " json " + S(r.json))
  const G = (options) => { try { return D($http.send(options)) } catch (err) { return "throws " + String(err) } }
  try { return e.string(200, String(new Function("T", "S", "D", "G", code)(T, S, D, G))) } catch (err) { return e.string(200, "throws " + String(err)) }
}, $apis.requireSuperuserAuth())
`;

// ---- the server that says what it is told to ---------------------------------------------------------------------------

let script = {}, connections = 0, asked = [];
const server = createServer((socket) => {
  const id = ++connections;
  let data = '', requests = 0;
  socket.on('error', () => {}).on('data', (chunk) => {
    data += chunk.toString('latin1');
    for (;;) {
      const end = data.indexOf('\r\n\r\n');
      if (end < 0) return;
      const head = data.slice(0, end), length = Number(/^content-length: (\d+)/im.exec(head)?.[1] ?? 0);
      if (data.length < end + 4 + length) return;
      const body = data.slice(end + 4, end + 4 + length);
      data = data.slice(end + 4 + length);
      const [line, ...headers] = head.split('\r\n'), path = line.split(' ')[1].replace(/^http:\/\/[^/]+/, '').split('?')[0];
      asked.push({ connection: id, line, headers, body });
      requests++;
      const said = path === '/again' ? ['HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok'] : (script[`${path}#${requests}`] ?? script[path] ?? ['HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n']);
      for (const part of said) {
        if (part === FIN) socket.end();
        else if (part === RST) socket.resetAndDestroy();
        else if (part instanceof Function) part(socket);
        else socket.write(L(part));
      }
    }
  });
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port, T = `http://127.0.0.1:${port}`;

// ---- the answers -------------------------------------------------------------------------------------------------------

const ok = (headers, body = '') => cat(`HTTP/1.1 200 OK\r\n${headers.map((h) => `${h}\r\n`).join('')}\r\n`, body);
const chunked = (body, ...headers) => ok(['Transfer-Encoding: chunked', ...headers], body);
const gz = (text) => zlib.gzipSync(Buffer.from(text));
const gzipped = (body, ...headers) => ok(['Content-Encoding: gzip', `Content-Length: ${body.length}`, ...headers], body);
const line = (l) => `${l}\r\nContent-Length: 2\r\n\r\nok`;

const answers = {
  // the status line
  'HTTP/1.1 200': line('HTTP/1.1 200'), 'a reason of a space': line('HTTP/1.1 200 '), 'two spaces': line('HTTP/1.1  200 OK'), 'a tab': line('HTTP/1.1\t200 OK'), 'only the version': line('HTTP/1.1'), 'the version and a space': line('HTTP/1.1 '),
  'two digits': line('HTTP/1.1 20 OK'), 'four digits': line('HTTP/1.1 2000 OK'), 'letters': line('HTTP/1.1 abc OK'), 'a minus': line('HTTP/1.1 -20 OK'), 'a plus': line('HTTP/1.1 +20 OK'), 'status 000': line('HTTP/1.1 000 None'), 'status 099': line('HTTP/1.1 099 Low'),
  'status 600': line('HTTP/1.1 600 High'), 'status 999': line('HTTP/1.1 999 Higher'), 'a reason in UTF-8': line('HTTP/1.1 200 \u00c3\u00a9t\u00c3\u00a9'), 'a reason with quotes': line('HTTP/1.1 200 "x" \\y'),
  'HTTP/1.2': line('HTTP/1.2 200 OK'), 'HTTP/2.0': line('HTTP/2.0 200 OK'), 'HTTP/0.9': [line('HTTP/0.9 200 OK'), FIN], 'HTTP/1.10': line('HTTP/1.10 200 OK'), 'HTTP/1': line('HTTP/1 200 OK'), 'HTTP/a.b': line('HTTP/a.b 200 OK'), 'http/1.1': line('http/1.1 200 OK'),
  'ICY': line('ICY 200 OK'), 'no HTTP at all': ['hello there\r\n', FIN], 'no HTTP, one word': ['hello\r\n', FIN], 'quotes and controls': ['a"b\\\u0001\u007f\u00e9 x\r\n', FIN], 'an empty line first': `\r\n${line('HTTP/1.1 200 OK')}`, 'nothing': [FIN], 'broken at once': [RST],
  'cut in the version': ['HTTP/1', FIN], 'cut after the status line': ['HTTP/1.1 200 OK\r\n', FIN], 'cut in a header': ['HTTP/1.1 200 OK\r\nContent-Le', FIN], 'line feeds only': 'HTTP/1.1 200 OK\nContent-Length: 2\n\nok',

  // headers
  'no colon': ok(['Content-Length: 2', 'nocolon'], 'ok'), 'no name': ok(['Content-Length: 2', ': x'], 'ok'), 'a space before the colon': ok(['Content-Length: 2', 'X-A : b'], 'ok'), 'a space in the name': ok(['Content-Length: 2', 'X A: b'], 'ok'),
  'a first line that goes on': ok([' X-A: b', 'Content-Length: 2'], 'ok'), 'a value over two lines': ok(['X-A: b', '  c', '\td', 'Content-Length: 2'], 'ok'), 'a value of two empty lines': ok(['X-A:', ' ', 'Content-Length: 2'], 'ok'),
  'a name in UTF-8': ok(['Content-Length: 2', 'X-\u00c3\u00a9: b'], 'ok'), 'a name with quotes': ok(['Content-Length: 2', 'X-"a": b'], 'ok'), 'a name with a control': ok(['Content-Length: 2', 'X-\u0001: b'], 'ok'), 'an underscore and small letters': ok(['Content-Length: 2', 'x_a-b: c', 'x-a--b: d'], 'ok'),
  'spaces around a value': ok(['Content-Length: 2', 'X-A: \t b \t '], 'ok'), 'controls in a value': ok(['Content-Length: 2', 'X-A: a\u0001b\u007f'], 'ok'), 'a zero in a value': ok(['Content-Length: 2', 'X-A: a\0b'], 'ok'), 'a return in a value': ok(['Content-Length: 2', 'X-A: a\rb'], 'ok'), 'bytes that are no UTF-8': ok(['Content-Length: 2', 'X-A: \u00ff\u00fe'], 'ok'),
  'a long value': ok(['Content-Length: 2', `X-A: ${'v'.repeat(70000)}`], 'ok'), 'too many headers': [Buffer.from('HTTP/1.1 200 OK\r\n' + `X-A: ${'v'.repeat(65536)}\r\n`.repeat(170) + 'Content-Length: 2\r\n\r\nok'), FIN],
  'Pragma: no-cache': ok(['Content-Length: 2', 'Pragma: no-cache'], 'ok'), 'Pragma beside Cache-Control': ok(['Content-Length: 2', 'Pragma: no-cache', 'Cache-Control: private'], 'ok'), 'another Pragma': ok(['Content-Length: 2', 'Pragma: No-Cache'], 'ok'),
  'Connection: close': [ok(['Content-Length: 2', 'Connection: close'], 'ok'), FIN], 'Connection: a list': [ok(['Content-Length: 2', 'Connection: x, CLOSE'], 'ok'), FIN], 'Connection: keep-alive': ok(['Content-Length: 2', 'Connection: keep-alive'], 'ok'), 'Connection: other': ok(['Content-Length: 2', 'Connection: closed'], 'ok'),

  // lengths
  'the same length twice': ok(['Content-Length: 2', 'Content-Length: 2'], 'ok'), 'the same length with spaces': ok(['Content-Length: 2', 'Content-Length:  2 '], 'ok'), 'two lengths': ok(['Content-Length: 2', 'Content-Length: 3'], 'ok'), 'a list of lengths': ok(['Content-Length: 2, 2'], 'ok'),
  'a negative length': ok(['Content-Length: -2'], 'ok'), 'a length with a plus': ok(['Content-Length: +2'], 'ok'), 'an empty length': ok(['Content-Length:'], 'ok'), 'a length of letters': ok(['Content-Length: 2x'], 'ok'), 'a length in hex': ok(['Content-Length: 0x2'], 'ok'), 'a length with zeros': ok(['Content-Length: 002'], 'ok'),
  'a length with too many zeros': ok([`Content-Length: ${'0'.repeat(30)}2`], 'ok'), 'the largest length': [ok(['Content-Length: 9223372036854775807'], 'ok'), FIN], 'a length past 64 bits': ok(['Content-Length: 9223372036854775808'], 'ok'), 'a much larger length': ok(['Content-Length: 99999999999999999999999'], 'ok'),
  'less than the length': [ok(['Content-Length: 5'], 'ok'), FIN], 'more than the length': ok(['Content-Length: 2'], 'okmore'), 'a length of 0 and a body': ok(['Content-Length: 0'], 'body'), 'no length': [ok([], 'until the end'), FIN], 'no length, nothing': [ok([]), FIN],
  'HTTP/1.0 until the end': ['HTTP/1.0 200 OK\r\n\r\nold', FIN], 'HTTP/1.0 with a length': ['HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok', FIN], 'HTTP/1.0 keep-alive': 'HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nContent-Length: 2\r\n\r\nok', 'HTTP/1.0 chunked': ['HTTP/1.0 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nok\r\n0\r\n\r\n', FIN],

  // Transfer-Encoding
  'chunked in other letters': ok(['transfer-encoding: ChunKED'], '2\r\nok\r\n0\r\n\r\n'), 'chunked twice': ok(['Transfer-Encoding: chunked', 'Transfer-Encoding: chunked'], '0\r\n\r\n'), 'chunked, chunked': ok(['Transfer-Encoding: chunked, chunked'], '0\r\n\r\n'), 'gzip, chunked': ok(['Transfer-Encoding: gzip, chunked'], '0\r\n\r\n'),
  'identity': ok(['Transfer-Encoding: identity', 'Content-Length: 2'], 'ok'), 'an empty encoding': ok(['Transfer-Encoding:', 'Content-Length: 2'], 'ok'), 'chunked with spaces': ok(['Transfer-Encoding:   chunked  '], '2\r\nok\r\n0\r\n\r\n'), 'chunked and a length': chunked('2\r\nok\r\n0\r\n\r\n', 'Content-Length: 50'),
  'chunked and a bad length': chunked('2\r\nok\r\n0\r\n\r\n', 'Content-Length: x'),

  // chunks
  'capital hex': chunked('A\r\n0123456789\r\n0\r\n\r\n'), 'zeros before the size': chunked('0002\r\nok\r\n000\r\n\r\n'), 'an extension': chunked('2;a=b;c="d"\r\nok\r\n0;x\r\n\r\n'), 'spaces after the size': chunked('2  \r\nok\r\n0 \r\n\r\n'), 'a space before the size': chunked(' 2\r\nok\r\n0\r\n\r\n'),
  'no size': chunked('\r\nok\r\n0\r\n\r\n'), 'only an extension': chunked(';a\r\nok\r\n0\r\n\r\n'), 'a size of letters': chunked('zz\r\nok\r\n0\r\n\r\n'), 'a size with 0x': chunked('0x2\r\nok\r\n0\r\n\r\n'), 'a negative size': chunked('-2\r\nok\r\n0\r\n\r\n'), 'a size of 17 digits': chunked('10000000000000002\r\nok\r\n0\r\n\r\n'), 'a size of 16 digits': [chunked('ffffffffffffffff\r\nok\r\n0\r\n\r\n'), FIN],
  'a size line without a return': chunked('2\nok\r\n0\r\n\r\n'), 'a return in a size line': chunked('2\r;\r\nok\r\n0\r\n\r\n'), 'no line end after a chunk': chunked('2\r\nokX\r\n0\r\n\r\n'), 'a line feed after a chunk': chunked('2\r\nok\n0\r\n\r\n'), 'a good chunk, then a bad one': chunked('2\r\nok\r\nzz\r\nno\r\n0\r\n\r\n'),
  'a chunk cut short': [chunked('5\r\nok'), FIN], 'no last chunk': [chunked('2\r\nok\r\n'), FIN], 'no end after the last chunk': [chunked('2\r\nok\r\n0\r\n'), FIN], 'a long extension': chunked(`2;${'x'.repeat(3000)}\r\nok\r\n0\r\n\r\n`), 'a size line of 5000': chunked(`2;${'x'.repeat(5000)}\r\nok\r\n0\r\n\r\n`),
  'small chunks with long extensions': chunked(`1;${'x'.repeat(3000)}\r\na\r\n`.repeat(20) + '0\r\n\r\n'), 'more after the last chunk': chunked('2\r\nok\r\n0\r\n\r\nmore'),
  'a trailer': chunked('2\r\nok\r\n0\r\nX-T: 1\r\nX-U: 2\r\n\r\n', 'Trailer: X-T'), 'a trailer nobody spoke of': chunked('2\r\nok\r\n0\r\nX-T: 1\r\n\r\n'), 'a broken trailer': chunked('2\r\nok\r\n0\r\nnocolon\r\n\r\n', 'Trailer: X-T'), 'a trailer cut short': [chunked('2\r\nok\r\n0\r\nX-T: 1', 'Trailer: X-T'), FIN],
  'a trailer that may not be': chunked('2\r\nok\r\n0\r\n\r\n', 'Trailer: X-T, content-length'), 'a trailer without chunks': ok(['Trailer: X-T', 'Content-Length: 2'], 'ok'), 'two trailer lines': chunked('2\r\nok\r\n0\r\n\r\n', 'Trailer: a, b', 'Trailer: c'), 'an empty trailer': chunked('2\r\nok\r\n0\r\n\r\n', 'Trailer:'),

  // answers before the answer, and answers without a body
  '100, then 200': cat('HTTP/1.1 100 Continue\r\n\r\n', ok(['Content-Length: 2'], 'ok')), '103 with headers, then 200': cat('HTTP/1.1 103 Early Hints\r\nLink: </a>\r\n\r\n', ok(['Content-Length: 2'], 'ok')), 'seven times 100': cat('HTTP/1.1 100 Continue\r\n\r\n'.repeat(7), ok(['Content-Length: 2'], 'ok')),
  '199, then 200': cat('HTTP/1.1 199 x\r\n\r\n', ok(['Content-Length: 2'], 'ok')), '100, then the end': ['HTTP/1.1 100 Continue\r\n\r\n', FIN], '100 with a length': cat('HTTP/1.1 100 Continue\r\nContent-Length: 3\r\n\r\n', ok(['Content-Length: 2'], 'ok')), '101 and more': ['HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\n\r\nanything', FIN], '101 with Connection: Upgrade': ['HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\nConnection: a, upgrade\r\n\r\nanything', FIN], '101 with a length': ['HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\nConnection: upgrade\r\nContent-Length: 3\r\n\r\nanything', FIN],
  '204 with a length': 'HTTP/1.1 204 No Content\r\nContent-Length: 5\r\n\r\n', '204 with a body': 'HTTP/1.1 204 No Content\r\nContent-Length: 2\r\n\r\nok', '204 chunked': 'HTTP/1.1 204 No Content\r\nTransfer-Encoding: chunked\r\n\r\n', '304 with a length': 'HTTP/1.1 304 Not Modified\r\nContent-Length: 5\r\n\r\n', '205 with a body': 'HTTP/1.1 205 Reset\r\nContent-Length: 2\r\n\r\nok',

  // compressed
  'gzip in chunks': chunked(cat(`${gz('zipped text').length.toString(16)}\r\n`, gz('zipped text'), '\r\n0\r\n\r\n'), 'Content-Encoding: gzip'), 'gzip twice, one after the other': gzipped(cat(gz('one '), gz('two'))), 'gzip and more': gzipped(cat(gz('text'), 'more')), 'gzip and zeros': gzipped(cat(gz('text'), Buffer.alloc(20))),
  'an empty gzip': gzipped(gz('')), 'gzip without a body': gzipped(Buffer.alloc(0)), 'x-gzip': ok(['Content-Encoding: x-gzip', `Content-Length: ${gz('text').length}`], gz('text')), 'gzip, gzip': ok(['Content-Encoding: gzip, gzip', `Content-Length: ${gz('text').length}`], gz('text')), 'gzip with spaces': ok(['Content-Encoding:  gzip ', `Content-Length: ${gz('text').length}`], gz('text')),
  'gzip with a wrong checksum': gzipped(cat(gz('text').subarray(0, -8), Buffer.from([1, 2, 3, 4]), gz('text').subarray(-4))), 'gzip with a wrong length': gzipped(cat(gz('text').subarray(0, -4), Buffer.from([9, 0, 0, 0]))), 'gzip of JSON': gzipped(gz('{"a":[1]}'), 'Content-Type: application/json'),
  'gzip cut in its head': gzipped(gz('text').subarray(0, 5)), 'gzip cut in the middle': gzipped(gz('a longer text to cut, and cut, and cut').subarray(0, 20)), 'gzip of 100,000 bytes': gzipped(gz('0123456789'.repeat(10000))), 'gzip with a name and a comment': gzipped(cat([0x1f, 0x8b, 8, 0x18, 0, 0, 0, 0, 0, 3].reduce((b, x) => Buffer.concat([b, Buffer.from([x])]), Buffer.alloc(0)), 'name\0comment\0', gz('text').subarray(10))),

  // JSON or not
  'JSON after a mark': ok(['Content-Length: 8'], '\u00ef\u00bb\u00bf{"a"}'), 'JSON of one word': ok(['Content-Length: 4'], 'nul!'), 'spaces only': ok(['Content-Length: 3'], ' \n '),
};
const endsConnection = (said) => [said].flat().some((p) => typeof p === 'symbol');
const code = (options) => `return G({ url: T + ${options} })`;

const blocks = [];
Object.entries(answers).forEach(([name, said], i) => blocks.push({ name, script: { [`/a${i}`]: [said].flat() }, again: !endsConnection(said), code: `return G({ url: T + "/a${i}" })` }));
for (const [name, said] of Object.entries({
  'HEAD with a length': 'HTTP/1.1 200 OK\r\nContent-Length: 50\r\n\r\n', 'HEAD without a length': 'HTTP/1.1 200 OK\r\n\r\n', 'HEAD chunked': 'HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n', 'HEAD with a bad length': 'HTTP/1.1 200 OK\r\nContent-Length: x\r\n\r\n', 'HEAD with two lengths': 'HTTP/1.1 200 OK\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n',
  'HEAD with gzip': 'HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: 50\r\n\r\n', 'HEAD and a body': 'HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok',
})) blocks.push({ name, script: { '/head': [said] }, again: true, code: 'return G({ url: T + "/head", method: "HEAD" })' });

// a connection that was used before, and ends or breaks when the next request arrives
const good = 'HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok';
for (const [how, end] of [['the end', FIN], ['broken', RST], ['half an answer, then the end', 'half']]) {
  const second = end === 'half' ? ['HTTP/1.1 200 OK\r\nX-Half', FIN] : [end];
  for (const [what, options] of [['GET', '{}'], ['HEAD', '{ method: "HEAD" }'], ['OPTIONS', '{ method: "OPTIONS" }'], ['DELETE', '{ method: "DELETE" }'], ['POST', '{ method: "POST", body: "b" }'], ['PUT without a body', '{ method: "PUT" }'], ['POST with an Idempotency-Key', '{ method: "POST", body: "b", headers: { "Idempotency-Key": "1" } }'], ['POST with an X-Idempotency-Key', '{ method: "POST", body: "b", headers: { "X-Idempotency-Key": "1" } }'], ['GET with a body', '{ body: "b" }']])
    blocks.push({ name: `used before, then ${how}: ${what}`, script: { '/used#1': [good], '/used#2': second }, code: `const first = G({ url: T + "/used" }); return first + "\\n    " + G({ url: T + "/used", ...${options} })` });
}

// redirects to odd places
for (const to of ['', '?q=1', '#f', '/x y', '//127.0.0.1:PORT/z', 'http:', 'http:/one', 'HTTP://127.0.0.1:PORT/up', '/\u00c3\u00a9', '/\u00ff', '/%zz', './a/../b', '\t/tab', ' /space ', 'mailto:a@example.test', '/q?a=b;c=d', '//', '///x', '/a\\b', '?', '..'])
  blocks.push({ name: `redirect to ${JSON.stringify(to)}`, script: { '/dir/r': [`HTTP/1.1 302 Found\r\nLocation: ${to.replace('PORT', port)}\r\nContent-Length: 0\r\n\r\n`] }, code: 'return G({ url: T + "/dir/r?old=1#of" })' });
blocks.push({ name: 'redirect with two places', script: { '/r': ['HTTP/1.1 302 Found\r\nLocation: /one\r\nLocation: /two\r\nContent-Length: 0\r\n\r\n'] }, code: code('"/r"') });
blocks.push({ name: 'redirect with a cookie', script: { '/r': ['HTTP/1.1 302 Found\r\nLocation: /again\r\nSet-Cookie: a=1\r\nContent-Length: 0\r\n\r\n'] }, code: 'const r = $http.send({ url: T + "/r" }); return D(r) + " " + S(r.cookies)' });
blocks.push({ name: 'redirect with a body of 5000', script: { '/r': [`HTTP/1.1 302 Found\r\nLocation: /again\r\nContent-Length: 5000\r\n\r\n${'x'.repeat(5000)}`] }, anyConnection: true, code: code('"/r"') }); // Go reads the rest beside the next request: which one wins is chance
blocks.push({ name: 'redirect in a wrong answer', script: { '/r': ['HTTP/1.1 302 Found\r\nLocation: /bad\r\nContent-Length: 0\r\n\r\n'], '/bad': ['nonsense\r\n', FIN] }, code: code('"/r"') });

// cookies: what a server sets, and what a script makes of one
const cookies = ['a=1; Expires=Tue, 29 Feb 2023 10:00:00 GMT', 'a=1; Expires=Thu, 29 Feb 2024 10:00:00 GMT', 'a=1; Expires=Thursday, 29-Feb-24 10:00:00 GMT', 'a=1; Expires=Thu Feb 29 10:00:00 2024', 'a=1; Expires=Thu, 29 Feb 2024 10:00:00 +0200', 'a=1; Expires=Thu, 29-Feb-2024 10:00:00 UTC', 'a=1; Expires=0', 'a=1; Expires=', 'a=1; Expires=Mon, 01 Jan 1500 00:00:00 GMT', 'a=1; Max-Age=0', 'a=1; Max-Age=-1', 'a=1; Max-Age=+5', 'a=1; Max-Age=01', 'a=1; Max-Age=99999999999999999999', 'a=1; Max-Age=1.5',
  'a=1; SameSite', 'a=1; SameSite=LAX; Secure=1; HttpOnly=no; Partitioned=x', 'a="1 2"; Path="/a b"', 'a="1', 'a=1"', 'a=\u00c3\u00a9', 'a=1,2', 'a=1\\2', 'a= 1 ;Path= /x ', 'a\u00c3\u00a9=1', '"a"=1', 'a==1', 'a=1; Domain=example.test:80', 'a=1; Domain=..x', 'a=1; Path=/\u0001', 'a=1;; ;Path', '\u0001=1', 'a;b=1'];
blocks.push({ name: 'cookies a server sets', script: Object.fromEntries(cookies.map((c, i) => [`/c${i}`, [ok(['Content-Length: 0', `Set-Cookie: ${c}`])]])), code: `return ${JSON.stringify(cookies)}.map((c, i) => JSON.stringify(c) + " " + S($http.send({ url: T + "/c" + i }).cookies)).join("\\n    ")` });
const values = ['"text"', '""', '"5"', '"é✓"', '5', '-1.9', '1e20', 'NaN', 'true', 'false', 'null', 'undefined', '[]', '["a", 5, null]', '[["a"]]', '{ a: 1 }', 'new Date(Date.UTC(2024, 1, 29, 10, 0, 0, 5))', '"2024-02-29T10:00:00Z"', '"2024-02-29 10:00:00.000Z"', 'new DateTime("2024-02-29 10:00:00.000Z")', 'new DateTime("2024-02-29 10:00:00.000Z").time()', 'new Set(["a"])', '() => 1', 'Symbol("s")', 'other.expires', 'other.unparsed'];
for (const strict of [false, true])
  for (const field of ['name', 'value', 'quoted', 'path', 'domain', 'expires', 'rawExpires', 'maxAge', 'secure', 'httpOnly', 'sameSite', 'partitioned', 'raw', 'unparsed'])
    blocks.push({ name: `cookie.${field} set${strict ? ' in strict code' : ''}`, script: { '/c': [ok(['Content-Length: 0', 'Set-Cookie: a="1"; Path=/p; Domain=d.test; Expires=Thu, 29 Feb 2024 10:00:00 GMT; Max-Age=5; Secure; HttpOnly; SameSite=Lax; Partitioned; x=y', 'Set-Cookie: b=2; Expires=Fri, 01 Mar 2024 10:00:00 GMT; one; two=2'])] },
      code: `${strict ? '"use strict"; ' : ''}const out = []; for (const [shown, make] of [${values.map((v) => `[${JSON.stringify(v)}, (other) => (${v})]`).join(', ')}]) { const r = $http.send({ url: T + "/c" }), c = r.cookies.a; let how = "ok"; try { c.${field} = make(r.cookies.b) } catch (err) { how = "throws " + String(err) } out.push(shown + ": " + how + " " + S(c.${field}) + " " + typeof c.${field} + " " + String(c.${field}) + " | " + String(c)) } return out.join("\\n    ")` });

// ---- certificates nobody knows -------------------------------------------------------------------------------------------

const tls = [];
for (const [name, certificate] of [['for its address', makeCertificate('127.0.0.1')], ['for another name', makeCertificate('example.test')], ['for another address', makeCertificate('192.0.2.1')]]) {
  const s = createTlsServer(certificate, (socket) => socket.on('error', () => {}).end(good)).on('tlsClientError', () => {});
  await new Promise((r) => s.listen(0, '127.0.0.1', r));
  tls.push(s);
  for (const host of ['127.0.0.1', 'localhost']) blocks.push({ name: `a certificate ${name}, asked for ${host}`, code: `return G({ url: "https://${host}:${s.address().port}/", timeout: 20 })`, port: s.address().port });
}
blocks.push({ name: 'https to a server that ends', script: {}, tcp: [FIN], code: 'return G({ url: "https://127.0.0.1:TCP/", timeout: 20 })' });
blocks.push({ name: 'https to a server that breaks', script: {}, tcp: [RST], code: 'return G({ url: "https://127.0.0.1:TCP/", timeout: 20 })' });
blocks.push({ name: 'https to a server that says something else', script: {}, tcp: ['220 mail.example.test\r\n'], code: 'return G({ url: "https://127.0.0.1:TCP/", timeout: 20 })' });
blocks.push({ name: 'https to a server that refuses', script: {}, tcp: [Buffer.from([21, 3, 1, 0, 2, 2, 40]), FIN], code: 'return G({ url: "https://127.0.0.1:TCP/", timeout: 20 })' });
blocks.push({ name: 'https to an old protocol', script: {}, tcp: [Buffer.from([0x80, 0x2e, 1, 0, 2, 0, 0x15, 0, 0, 0])], code: 'return G({ url: "https://127.0.0.1:TCP/", timeout: 20 })' });
// answers only once the client has spoken
let tcpSays = [];
const tcp = createServer((socket) => socket.on('error', () => {}).once('data', () => { for (const part of tcpSays) { if (part === FIN) socket.end(); else if (part === RST) socket.resetAndDestroy(); else socket.write(L(part)); } }));
await new Promise((r) => tcp.listen(0, '127.0.0.1', r));

// ---- proxies: one server for each environment ------------------------------------------------------------------------------

// A request that goes past the proxy fails at once: a name nobody has, or an address of this computer that no port answers on.
const asks = (...urls) => `return [${urls.map((u) => JSON.stringify(u)).join(', ')}].map((u) => u + " " + G({ url: u, timeout: 5 })).join("\\n    ")`;
const viaProxy = { script: { '/p': [ok(['Content-Length: 5'], 'proxy')] } };
const HTTP_PROXY = `http://127.0.0.1:${port}`;
const environments = {
  'no proxy': [{}, blocks],
  'a list of names and addresses': [{ HTTP_PROXY, NO_PROXY: ' one.invalid , .two.invalid,*.three.invalid,four.invalid:81,0.0.0.0/8,[::]:82, ,:83,fd00::/8,1.2.3.4/33,x/8, UPPER.invalid,ü.invalid,a:b:c' }, [{ name: 'which go past it', ...viaProxy,
    code: asks('http://one.invalid/p', 'http://sub.one.invalid/p', 'http://xone.invalid/p', 'http://two.invalid/p', 'http://a.two.invalid/p', 'http://three.invalid/p', 'http://b.three.invalid/p', 'http://four.invalid/p', 'http://four.invalid:81/p', 'http://sub.four.invalid:81/p', 'http://0.0.0.0:1/p', 'http://[::]:1/p', 'http://[::]:82/p', 'http://five.invalid:83/p', 'http://upper.invalid/p', 'http://ONE.invalid/p', 'http://1.2.3.4/p', 'http://xn--tda.invalid/p', 'http://ü.invalid/p', 'http://six.invalid/p') }]],
  'every name past it': [{ HTTP_PROXY, NO_PROXY: 'x.invalid,*' }, [{ name: 'which go past it', ...viaProxy, code: asks('http://any.invalid/p', 'http://0.0.0.0:1/p') }]],
  'a proxy without http://': [{ HTTP_PROXY: `127.0.0.1:${port}`, NO_PROXY: '0.0.0.0,[::]' }, [{ name: 'which go past it', ...viaProxy, code: asks('http://any.invalid/p', 'http://0.0.0.0:1/p', 'http://[::]:1/p') }]],
  'names in small letters': [{ http_proxy: HTTP_PROXY, no_proxy: 'x.invalid' }, [{ name: 'which go past it', ...viaProxy, code: asks('http://any.invalid/p', 'http://x.invalid/p') }]],
  'a proxy that is no address': [{ HTTP_PROXY: 'http://[::1' }, [{ name: 'a request', ...viaProxy, code: asks('http://any.invalid/p') }]],
  'a program of a web server': [{ HTTP_PROXY, REQUEST_METHOD: 'GET' }, [{ name: 'a request', ...viaProxy, code: asks('http://any.invalid/p', `${T}/p`) }]],
  'a proxy for https that refuses': [{ HTTPS_PROXY: HTTP_PROXY }, [
    { name: '502', script: { 'any.invalid:443': ['HTTP/1.1 502 Bad Gateway\r\nContent-Length: 4\r\n\r\nsays'] }, code: asks('https://any.invalid/p') }, { name: 'without a reason', script: { 'any.invalid:443': ['HTTP/1.1 407\r\n\r\n'] }, code: asks('https://any.invalid/p') },
    { name: 'the end', script: { 'any.invalid:443': [FIN] }, code: asks('https://any.invalid/p') }, { name: 'nonsense', script: { 'any.invalid:443': ['nonsense\r\n\r\n', FIN] }, code: asks('https://any.invalid/p') },
    { name: '200, then the end', script: { 'any.invalid:443': ['HTTP/1.1 200 OK\r\n\r\n', FIN] }, code: asks('https://any.invalid/p') }, { name: '200, then something else', script: { 'any.invalid:443': ['HTTP/1.1 200 OK\r\n\r\nhello there', FIN] }, code: asks('https://any.invalid/p') },
  ]],
};

// ---- the run -----------------------------------------------------------------------------------------------------------

const dir = mkdtempSync(join(tmpdir(), `http-answers-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const none = { HTTP_PROXY: '', HTTPS_PROXY: '', NO_PROXY: '', http_proxy: '', https_proxy: '', no_proxy: '', REQUEST_METHOD: '' };
const show = (s) => anyDnsServer(s).replace(/[\u0000-\u0008\u000b-\u001f\u007f]/g, (c) => `\\x${c.charCodeAt(0).toString(16).padStart(2, '0')}`);

async function run([title, [env, list]]) {
  const lines = [];
  // Windows has one variable for both spellings
  const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`], env: Object.fromEntries([...Object.entries(none).filter(([k]) => !Object.keys(env).some((e) => e.toLowerCase() === k.toLowerCase())), ...Object.entries(env)]) });
  try {
    const auth = await (await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json();
    const call = async (js) => (await fetch(srv.url + '/run', { method: 'POST', headers: { 'content-type': 'application/json', authorization: auth.token }, body: JSON.stringify({ code: js, T }), signal: AbortSignal.timeout(120_000) })).text();
    lines.push(`== ${title}`);
    for (const block of list) {
      script = block.script ?? {};
      tcpSays = block.tcp ?? [];
      asked = [];
      const mask = (s) => show(s).replace(/(GMT[+-]\d{4}) \([^)]*\)/g, '$1').replaceAll(`:${port}`, ':PORT').replaceAll(`:${tcp.address().port}`, ':TCP').replaceAll(`:${block.port ?? port}`, ':TLS').replaceAll(`:${new URL(srv.url).port}`, ':OWN').replace(/127\.0\.0\.1:\d+->/g, '127.0.0.1:N->').replace(/\[::1\]:\d+->/g, '[::1]:N->');
      lines.push(`${block.name}: ${mask(await call(block.code.replace('TCP', tcp.address().port)))}`);
      if (block.again) await call('sleep(30); return G({ url: T + "/again" })');
      // the connections of this block by number
      const names = new Map();
      for (const r of asked) {
        if (!names.has(r.connection)) names.set(r.connection, names.size + 1);
        lines.push(`  ${block.anyConnection ? '-' : names.get(r.connection)} > ${mask(r.line)}${r.line.includes('/again') ? '' : ` | ${r.headers.map(mask).join(' | ')}${r.body ? ` | ${JSON.stringify(r.body)}` : ''}`}`);
      }
    }
  } finally { await srv.stop(); }
  return lines.join('\n');
}

try {
  for (const environment of Object.entries(environments)) console.log(await run(environment));
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  for (const s of [server, tcp, ...tls]) s.close();
  setTimeout(() => process.exit(0), 200).unref();
}
