// How long a realtime connection stays open when messages keep coming (idleTimeout, set to 6 seconds by a hook): each
// message starts the time again, but not for a client that waits for an OAuth2 sign-in ("@oauth2"), which must not stay open
// by itself. One line per client.
// Usage: node tests/probe/realtime-idle-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', hooks = mkdtempSync(join(tmpdir(), 'realtime-idle-js-'));
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
onRealtimeConnectRequest((e) => { e.idleTimeout = 6000000000; e.next() })
routerAdd("POST", "/send", (e) => {
  const clients = $app.subscriptionsBroker().clients(), message = new SubscriptionMessage({ name: "news", data: JSON.stringify({ text: "hello" }) })
  for (const id in clients) clients[id].send(message)
  return e.noContent(204)
})
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`] });
const post = async (path, body) => (await fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body ?? {}) })).status;

/** A client with these topics: how many messages it got, and whether its connection ended. */
async function connect(...subscriptions) {
  const stop = new AbortController(), res = await fetch(srv.url + '/api/realtime', { signal: stop.signal }), decoder = new TextDecoder(), client = { ended: false, messages: 0, stop: () => stop.abort() };
  let seen = '', ready;
  const connected = new Promise((go) => { ready = go; });
  (async () => {
    try { for await (const part of res.body) { seen += decoder.decode(part, { stream: true }); client.messages = seen.split('event:news').length - 1; if (/"clientId":"[^"]+"/.test(seen)) ready(); } } catch { /* stopped by the test */ }
    client.ended = true;
  })();
  await connected;
  client.subscribed = await post('/api/realtime', { clientId: seen.match(/"clientId":"([^"]+)"/)[1], subscriptions });
  return client;
}

try {
  const clients = { '@oauth2': await connect('@oauth2'), '@oauth2 and another topic': await connect('@oauth2', 'other'), 'another topic': await connect('other'), 'no topic': await connect() };
  // until the first two have ended, with a message five times a second
  for (const end = Date.now() + 60_000; Date.now() < end && !(clients['@oauth2'].ended && clients['@oauth2 and another topic'].ended);) {
    await post('/send');
    await new Promise((go) => setTimeout(go, 200));
  }
  for (const [what, c] of Object.entries(clients)) console.log(`${what}: subscribed ${c.subscribed}, ${c.messages > 0 ? 'got messages' : 'NO MESSAGE'}, ${c.ended ? 'ended' : 'still open'}`);
  for (const c of Object.values(clients)) c.stop();
} finally {
  await srv.stop();
  rmSync(hooks, { recursive: true, force: true });
}
