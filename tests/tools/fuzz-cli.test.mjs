// A test of the random command lines (tests/fuzz/areas/cli.mjs). Run it with: node --test "tests/tools/*.test.mjs"
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { commandLine } from '../fuzz/areas/cli.mjs';
import { random } from '../fuzz/lib.mjs';

test('no made-up "serve" has an argument: it would be a domain, and the server would open port 443 to the network', () => {
  const r = random('fuzz-cli'), wrong = new Set();
  let serves = 0;
  for (let i = 0; i < 50_000; i++) {
    const [args] = commandLine(r);
    if (!args.includes('serve')) continue;
    serves++;
    for (const a of args) if (a !== 'serve' && !/^-./.test(a)) wrong.add(a);
  }
  assert.ok(serves > 2000, String(serves));
  assert.deepEqual([...wrong], []);
});
