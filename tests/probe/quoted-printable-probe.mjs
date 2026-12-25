// Form parts sent with "Content-Transfer-Encoding: quoted-printable" (TASKS B41): Go's mime/multipart decodes them before
// PocketBase sees them, so a value or a file is stored decoded. Each case is posted as a record's text and as its file, read
// by a hook with e.request.formValue, requestInfo and multipartReader, and some as @jsonPayload, in a batch and as a
// backup. One line per answer; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/quoted-printable-probe.mjs pb|sb
//
// The cases: escapes in both letter cases, soft line breaks, an "=" that is none, blanks at the end of a line, bytes that must
// be escaped, a line over Go's 4,096 bytes, and an escaped boundary, which must stay a part of the value.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooks = `
routerAdd("POST", "/reader", (e) => {
  const reader = e.request.multipartReader(), out = []
  for (let i = 0; i < 9; i++) {
    let part, text
    try { part = reader.nextPart() } catch (err) { out.push("end " + err); break }
    try { text = readerToString(part) } catch (err) { text = "throws " + err }
    out.push([part.formName(), part.fileName(), text, part.header.get("Content-Transfer-Encoding")])
  }
  return e.json(200, out)
})
routerAdd("POST", "/raw", (e) => {
  const reader = e.request.multipartReader(), part = reader.nextRawPart()
  return e.json(200, [readerToString(part), part.header.get("Content-Transfer-Encoding")])
})
routerAdd("POST", "/form", (e) => {
  let value
  try { value = e.request.formValue("title") } catch (err) { value = "throws " + err }
  return e.json(200, [value, Object.entries(e.requestInfo().body).sort()])
})
`;

const cases = {
  escape: 'a=3Db', 'upper case': 'caf=C3=A9', 'lower case': 'caf=c3=a9', 'soft break': 'ab=\r\ncd', 'soft break, LF': 'ab=\ncd', 'soft break after blanks': 'ab= \t\r\ncd',
  'soft break alone': '=\r\n=\r\nx', 'soft break at the end': 'ab=\r\n', 'a plain =': 'x=y', 'a plain = and a digit': 'a=4', 'not hexadecimal': 'a=G1b', 'half hexadecimal': 'a=4Gb', '= at the end': 'ab=', 'only =': '=',
  '= before CR': 'a=\rb', '= before LF in a line': 'a=\n\nb', lines: 'a\r\nb\nc', 'blanks before a line end': 'a \r\nb\t\nc', 'blanks at the end': 'ab  ', 'only blanks': '  \t', empty: '',
  'control byte': 'a\u0001b', 'delete byte': 'a\u007fb', 'escaped control byte': 'a=01b', tab: 'a\tb', 'not escaped UTF-8': 'caf\u00e9 \u{1F600}', 'broken UTF-8': 'a=C3b', 'zero byte': 'a=00b',
  'line of 4096': 'x'.repeat(4096), 'line of 4095 and its end': `${'x'.repeat(4094)}\r\ny`, 'line of 4096 and its end': `${'x'.repeat(4095)}\r\ny`, 'line of 5000': 'x'.repeat(5000), 'many soft lines': `${'y'.repeat(70)}=\r\n`.repeat(200) + 'z',
  'an error after good text': `${'w'.repeat(100)}\r\n`.repeat(20) + 'a\u0002b', 'escaped boundary': 'a=0D=0A--B=0D=0AContent-Disposition: form-data; name=3D"other"=0D=0A=0D=0Ab',
};
const long = (text) => (text.length > 170 ? `${text.slice(0, 90)}<${text.length} characters>${text.slice(-60)}` : text);

const dir = mkdtempSync(join(tmpdir(), 'quoted-printable-'));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const json = async (method, path, body, token) => (await fetch(server.url + path, { method, headers: { 'content-type': 'application/json', ...(token ? { authorization: token } : {}) }, body: JSON.stringify(body) })).json();
  const { token } = await json('POST', '/api/collections/_superusers/auth-with-password', { identity: server.email, password: server.password });
  const fields = [{ name: 'title', type: 'text', max: 100000 }, { name: 'other', type: 'text' }, { name: 'doc', type: 'file', maxSelect: 1, maxSize: 100000 }];
  await json('POST', '/api/collections', { name: 'posts', type: 'base', createRule: '', viewRule: '', fields }, token);
  await json('PATCH', '/api/settings', { batch: { enabled: true } }, token);

  // [name, content, file name, encoding, more header lines]
  const body = (...parts) => parts.map(([name, content, file, encoding = 'quoted-printable', ...more]) => ['--B', `Content-Disposition: form-data; name="${name}"${file ? `; filename="${file}"` : ''}`, ...(file ? ['Content-Type: text/plain'] : []),
    ...(encoding ? [`Content-Transfer-Encoding: ${encoding}`] : []), ...more, '', content].join('\r\n') + '\r\n').join('') + '--B--\r\n';
  const post = async (path, text, auth) => {
    const res = await fetch(server.url + path, { method: 'POST', headers: { 'content-type': 'multipart/form-data; boundary=B', ...(auth ? { authorization: auth } : {}) }, body: text });
    const answer = await res.text();
    try { return [res.status, JSON.parse(answer)]; } catch { return [res.status, answer]; }
  };
  const stored = async (r) => long(JSON.stringify(await (await fetch(`${server.url}/api/files/posts/${r.id}/${r.doc}`)).text()));
  const record = async (label, text) => {
    const [code, r] = await post('/api/collections/posts/records', text);
    console.log(`${label}: ${code} ${r.id ? long(JSON.stringify([r.title, r.other])) + (r.doc ? ` file ${await stored(r)}` : '') : JSON.stringify(r)}`);
  };

  for (const [name, content] of Object.entries(cases)) {
    await record(`${name}, text`, body(['title', content]));
    await record(`${name}, file`, body(['doc', content, 'a.txt']));
    for (const path of ['form', 'reader']) {
      const [code, r] = await post(`/${path}`, body(['title', content], ['other', 'next', null, null]));
      console.log(`${name}, ${path}: ${code} ${(Array.isArray(r) ? r : [r]).map((x) => long(JSON.stringify(x))).join(' ')}`);
    }
  }
  await record('encoding in upper case', body(['title', 'a=3Db', null, 'QUOTED-PRINTABLE']));
  await record('another encoding', body(['title', 'YT1i', null, 'base64'], ['other', 'a=3Db', null, '8bit']));
  await record('no encoding', body(['title', 'a=3Db', null, null]));
  await record('two of the same header', body(['title', 'a=3Db', null, 'quoted-printable', 'Content-Transfer-Encoding: 8bit']));
  await record('the second header', body(['title', 'a=3Db', null, '8bit', 'Content-Transfer-Encoding: quoted-printable']));
  await record('every part its own way', body(['title', 'a=3Db'], ['other', 'a=3Db', null, null], ['doc', 'c=3Dd', 'a.txt']));
  await record('@jsonPayload', body(['@jsonPayload', '{"title":"a=3Db","other":"x=\r\ny"}']));
  console.log(`a raw part: ${JSON.stringify(await post('/raw', body(['title', 'a=3Db'])))}`);
  const [code, items] = await post('/api/batch', body(['@jsonPayload', '{"requests":[{"method":"POST","url":"/api/collections/posts/records","body":{"title":"b=3Dc"}}]}'], ['requests.0.doc', 'c=3Dd', 'a.txt']));
  console.log(`batch: ${code} ${Array.isArray(items) ? `${items[0].body.title} file ${await stored(items[0].body)}` : JSON.stringify(items)}`);
  // a zip with nothing in it, every byte escaped
  const zip = [0x50, 0x4b, 5, 6, ...new Array(18).fill(0)].map((b) => `=${b.toString(16).toUpperCase().padStart(2, '0')}`).join('');
  const upload = async (label, content) => {
    const [status, answer] = await post('/api/backups/upload', body(['file', content, `${label}.zip`]), token);
    const listed = (await (await fetch(server.url + '/api/backups', { headers: { authorization: token } })).json()).find((b) => b.key === `${label}.zip`);
    console.log(`backup ${label}: ${status} ${answer === '' ? '' : JSON.stringify(answer).replace(/_\w{10}\.zip/, '_<random>.zip')} ${listed ? `${listed.size} bytes` : 'not stored'}`);
  };
  await upload('good', zip);
  await upload('bad', 'no zip');
  // forms that stop too early or have odd parts, posted as a record, to a hook and as a backup
  const odd = {
    'no end': '--B\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc', 'no end, a line break': '--B\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n', 'only the start': '--B', 'only the start line': '--B\r\n', nothing: '', 'only the end': '--B--\r\n', 'only the end, no line break': '--B--',
    'another boundary': '--C\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--C--\r\n', 'text before and after': 'before\r\n--B\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\nafter', 'line feeds alone': '--B\nContent-Disposition: form-data; name="title"\n\nabc\n--B--\n',
    'no headers': '--B\r\n\r\nabc\r\n--B--\r\n', 'no colon': '--B\r\nContent-Disposition form-data\r\n\r\nabc\r\n--B--\r\n', 'a folded header': '--B\r\nContent-Disposition: form-data;\r\n name="title"\r\n\r\nabc\r\n--B--\r\n', 'a header that starts with a blank': '--B\r\n Content-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n', 'a control byte in a header': '--B\r\nContent-Disposition: form-data; name="ti\u0001tle"\r\n\r\nabc\r\n--B--\r\n',
    'a boundary with blanks': '--B  \r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--  \r\n', 'nearly a boundary': '--B\r\nContent-Disposition: form-data; name="title"\r\n\r\na\r\n--Bx\r\n--\r\n-B\r\n--B--\r\n', 'an empty value': '--B\r\nContent-Disposition: form-data; name="title"\r\n\r\n\r\n--B--\r\n', 'a value that is missing': '--B\r\nContent-Disposition: form-data; name="title"\r\n\r\n--B--\r\n', 'a byte order mark': '--B\r\nContent-Disposition: form-data; name="title"\r\n\r\n\ufeffabc\r\n--B--\r\n',
    'a part without a name': '--B\r\nContent-Disposition: form-data\r\n\r\nx\r\n--B\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n', 'a part without a disposition': '--B\r\nX: y\r\n\r\nx\r\n--B\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n', 'another charset': '--B\r\nContent-Disposition: form-data; name="title"\r\nContent-Type: text/plain; charset=iso-8859-1\r\n\r\ncaf\u00e9\r\n--B--\r\n',
    '1000 parts': body(...Array.from({ length: 1000 }, () => ['title', 'x', null, null])), '1001 parts': body(...Array.from({ length: 1001 }, () => ['title', 'x', null, null])), '10000 headers': `--B\r\n${'X: y\r\n'.repeat(9999)}Content-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n`, '10001 headers': `--B\r\n${'X: y\r\n'.repeat(10000)}Content-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n`,
    'a long header': `--B\r\nX: ${'y'.repeat(100000)}\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n`, 'a long line before': `${'y'.repeat(5000)}\r\n--B\r\nContent-Disposition: form-data; name="title"\r\n\r\nabc\r\n--B--\r\n`,
  };
  for (const [name, text] of Object.entries(odd)) {
    await record(`form with ${name}`, text);
    for (const path of ['form', 'reader']) {
      const [status, r] = await post(`/${path}`, text);
      console.log(`${path} with ${name}: ${status} ${(Array.isArray(r) ? r : [r]).map((x) => long(JSON.stringify(x))).join(' ')}`);
    }
    const [status, answer] = await post('/api/backups/upload', text, token);
    console.log(`backup with ${name}: ${status} ${long(JSON.stringify(answer))}`);
  }
} finally {
  await server.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit(0);
