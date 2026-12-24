// Tests of tests/lib/servers.mjs. Run them with: node --test "tests/tools/*.test.mjs"
import assert from 'node:assert/strict';
import { createServer } from 'node:net';
import { test } from 'node:test';
import { freePort } from '../lib/servers.mjs';

test('a free port can be listened on, and no outgoing connection is ever given it', async () => {
  for (let i = 0; i < 200; i++) {
    const port = await freePort();
    assert.ok(port >= 20_000 && port < 32_000, String(port));
    const server = createServer();
    await new Promise((ok, fail) => server.once('error', fail).listen(port, '127.0.0.1', ok));
    await new Promise((ok) => server.close(ok));
  }
});
