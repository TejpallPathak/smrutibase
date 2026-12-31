// Tests of how the random requests over a raw connection read the answers (tests/fuzz/areas/wire.mjs).
// Run them with: node --test "tests/tools/*.test.mjs"
import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { answers, cleanup, onlyWhatCame } from '../fuzz/areas/wire.mjs';

after(cleanup); // the area makes its hooks folder when it is read

const p = { mask: (_, text) => text }, methods = ['GET', 'GET'];
const read = (text, end) => answers(p, null, { end, bytes: Buffer.from(text) }, methods);
const withLength = (body) => `HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: ${body.length}\r\n\r\n${body}`;
const inChunks = (...parts) => `HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n${[...parts, ''].map((x) => `${x.length.toString(16)}\r\n${x}\r\n`).join('')}`;

test('whole answers are read, with a length and in chunks', () => {
  assert.deepEqual(read(withLength('one') + inChunks('t', 'wo'), 'ended'), ['200 text/plain one', '200  two', 'ended']);
});

test('an answer that a reset cut off, wherever, is not compared, and those before it are', () => {
  const first = withLength('one');
  for (const second of [withLength('2026-12-31 10:00'), inChunks('2026-12-31', ' 10:00')]) {
    const all = first + second;
    for (let n = first.length; n < all.length; n++) {
      const a = read(all.slice(0, n), 'reset'), b = read(all, 'ended');
      onlyWhatCame(a, b);
      assert.deepEqual([a, b], [['200 text/plain one'], ['200 text/plain one']], `${n} of ${all.length} bytes`);
    }
  }
});

test('an answer that ends too early without a reset is a difference', () => {
  const all = withLength('one') + withLength('two');
  for (const n of [all.length - 1, all.length - 5]) {
    const a = read(all.slice(0, n), 'ended'), b = read(all, 'ended');
    onlyWhatCame(a, b);
    assert.notDeepEqual(a, b);
  }
});
