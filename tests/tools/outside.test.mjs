// Tests of what keeps the tests on this computer: no test server may ask somebody else's server (tests/lib/servers.mjs).
// Run them with: node --test "tests/tools/*.test.mjs"
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { mapping } from '../fuzz/areas/oauth2.mjs';
import { random } from '../fuzz/lib.mjs';
import { noInternet, startServer } from '../lib/servers.mjs';

test('a test server has a proxy that nobody listens on, and a test can give it another', async () => {
  const hooks = mkdtempSync(join(tmpdir(), 'outside-'));
  writeFileSync(join(hooks, 'main.pb.js'), 'routerAdd("GET", "/env", (e) => e.json(200, ["HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY"].map((k) => $os.getenv(k))))');
  try {
    for (const env of [{}, { HTTPS_PROXY: 'http://127.0.0.1:2' }]) {
      const server = await startServer('sb', { env, extraArgs: [`--hooksDir=${hooks}`, '--hooksWatch=false'] });
      try { assert.deepEqual(await (await fetch(`${server.url}/env`)).json(), [env.HTTPS_PROXY ?? 'http://127.0.0.1:1', 'http://127.0.0.1:1', '127.0.0.1,localhost,::1']); } finally { await server.stop(); }
    }
  } finally { rmSync(hooks, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
  assert.equal(noInternet.https_proxy, 'http://127.0.0.1:1');
});

test('no made-up sign-in loads a picture from Discord or Yandex', () => {
  const r = random('outside');
  for (let i = 0; i < 200; i++) {
    for (const name of ['discord', 'yandex']) assert.equal(mapping(r, name).avatarURL, '');
    assert.equal(mapping(r, 'github').avatarURL, 'avatar');
  }
});
