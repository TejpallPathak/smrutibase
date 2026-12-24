// Prints PocketBase's (or SmrutiBase's) answer to collection names that its validator refuses, one line per case.
// Usage: node tests/probe/collection-name-probe.mjs pb|sb
// Expected differences: none (names are looked up ignoring case, TASKS B21).
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
try {
  const auth = await fetch(`${srv.url}/api/collections/_superusers/auth-with-password`, {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ identity: srv.email, password: srv.password }),
  });
  const { token } = await auth.json();
  const send = async (method, path, body) => {
    const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', authorization: token }, body: JSON.stringify(body) });
    const text = await res.text();
    let data;
    try { data = JSON.parse(text).data; } catch { data = text; }
    return `${res.status} ${JSON.stringify(data)}`;
  };
  const names = ['', ' ', 'a b', 'bad-name', 'x'.repeat(255), 'x'.repeat(256), 'a_via_b', 'A_VIA_B', '_under', '__x', 'é', '1abc', 'users', 'USERS',
    '_superusers', '_mfas', 'ok_name'];
  for (const name of names) {
    console.log(`create ${JSON.stringify(name.length > 20 ? `${name[0]}*${name.length}` : name)}: ${await send('POST', '/api/collections', { name, type: 'base' })}`);
  }
  // Renames of an existing collection.
  await send('POST', '/api/collections', { name: 'renamed_src', type: 'base' });
  for (const name of ['', 'a b', '_under', 'users', 'renamed_src', 'RENAMED_SRC', 'a_via_b', 'renamed_dst']) {
    console.log(`rename ${JSON.stringify(name)}: ${await send('PATCH', '/api/collections/renamed_src', { name })}`);
    if (name === 'renamed_dst') await send('PATCH', '/api/collections/renamed_dst', { name: 'renamed_src' });
  }
  console.log(`rename system: ${await send('PATCH', '/api/collections/_superusers', { name: 'admins' })}`);
} finally {
  await srv.stop();
}
