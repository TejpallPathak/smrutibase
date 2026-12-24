// The download of the tools (tools/download.mjs) against a server that misbehaves. Run: node --test "tests/tools/*.test.mjs"
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { test } from 'node:test';
import { download } from '../../tools/download.mjs';

// a server that answers each request with the next of these functions, the last one again and again
async function served(answers, run) {
  let asked = 0;
  const server = createServer((req, res) => answers[Math.min(asked++, answers.length - 1)](res));
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const quiet = console.error;
  console.error = () => {};
  try { return await run(`http://127.0.0.1:${server.address().port}/file`, () => asked); }
  finally { console.error = quiet; server.closeAllConnections(); await new Promise((r) => server.close(r)); }
}
const good = (res) => res.end('the file');
const status = (code) => (res) => { res.statusCode = code; res.end(); };
const cut = (res) => { res.writeHead(200, { 'content-length': 100 }); res.write('half'); setTimeout(() => res.destroy(), 20); };
const refuse = (res) => res.socket.destroy();
const waits = [0.01, 0.01, 0.01];

test('tries again after a busy server, a refused connection and a file cut in half', () =>
  served([status(503), refuse, cut, good], async (url, asked) => {
    assert.equal((await download(url, { waits })).toString(), 'the file');
    assert.equal(asked(), 4);
  }));

test('a file that is not there is an error at once', () =>
  served([status(404), good], async (url, asked) => {
    await assert.rejects(download(url, { waits }), /HTTP 404$/);
    assert.equal(asked(), 1);
  }));

test('gives up after the last try and says why', () =>
  served([status(503)], async (url, asked) => {
    await assert.rejects(download(url, { waits }), /HTTP 503, after 4 tries$/);
    assert.equal(asked(), 4);
  }));

test('a server that never answers is left after the time limit', () =>
  served([() => {}], async (url) => {
    await assert.rejects(download(url, { waits: [], limit: 0.1 }), /timeout, after 1 tries$/);
  }));
