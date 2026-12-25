// Sign-ins of one user at the same moment (TASKS B45). The first sign-in from a device stores where it came from (an
// _authOrigins record, one for each user and device), and of several at once only one can store it. PocketBase logs that
// and signs everybody in; so does any other error of the login alert, such as one a hook throws. Prints the statuses, the
// stored origins and the log entry; run it with pb and sb and diff the two outputs:
//   node tests/probe/concurrent-sign-ins-probe.mjs pb > pb.txt; node tests/probe/concurrent-sign-ins-probe.mjs sb > sb.txt
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb', users = 24, atOnce = 12;
const hooks = mkdtempSync(join(tmpdir(), 'sign-ins-'));
writeFileSync(join(hooks, 'main.pb.js'), `
onRecordCreate((e) => {
  const user = $app.findRecordById("users", e.record.get("recordRef"))
  if (user.get("name") === "plain error") throw new Error("not today")
  if (user.get("name") === "api error") throw new ForbiddenError("not from here", { device: new ValidationError("unknown", "Unknown device") })
  e.next()
}, "_authOrigins")
`);

const server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooks] });
try {
  const call = async (method, path, body, token) => {
    const r = await fetch(server.url + path, { method, headers: { 'content-type': 'application/json', ...(token ? { authorization: token } : {}) }, body: body && JSON.stringify(body) });
    return { status: r.status, json: await r.json().catch(() => null) };
  };
  const superuser = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: server.email, password: server.password })).json.token;
  const make = async (name) => (await call('POST', '/api/collections/users/records', { email: `${name.replace(' ', '-')}@example.test`, name, password: 'pass123456', passwordConfirm: 'pass123456' }, superuser)).json;
  const signIn = (name) => call('POST', '/api/collections/users/auth-with-password', { identity: `${name.replace(' ', '-')}@example.test`, password: 'pass123456' });
  const origins = async (id) => (await call('GET', `/api/collections/_authOrigins/records?filter=${encodeURIComponent(`recordRef = "${id}"`)}`, undefined, superuser)).json.totalItems;

  const statuses = {}, stored = {};
  for (let i = 0; i < users; i++) {
    const user = await make('user' + i);
    for (const r of await Promise.all(Array.from({ length: atOnce }, () => signIn('user' + i)))) {
      const answer = r.status === 200 ? '200' : `${r.status} ${JSON.stringify(r.json)}`;
      statuses[answer] = (statuses[answer] ?? 0) + 1;
    }
    const n = await origins(user.id);
    stored[n] = (stored[n] ?? 0) + 1;
  }
  for (const [answer, n] of Object.entries(statuses)) console.log(`${n} of ${users * atOnce} sign-ins: ${answer}`);
  for (const [n, count] of Object.entries(stored)) console.log(`${count} of ${users} users have ${n} origin`);

  for (const name of ['plain error', 'api error']) {
    const user = await make(name), r = await signIn(name);
    console.log(`a hook's ${name}: ${r.status} ${r.json?.record?.id === user.id ? 'signed in' : JSON.stringify(r.json)}, ${await origins(user.id)} origins`);
  }
  await logsStored(server.url, superuser);
  const logs = (await call('GET', `/api/logs?perPage=200&filter=${encodeURIComponent('message ~ "login alert"')}`, undefined, superuser)).json.items;
  // how many sign-ins met is chance; what is said about them isn't
  for (const entry of [...new Set(logs.map((l) => `${l.level} ${l.message} ${JSON.stringify(l.data).replace(/ at \S*pb\.js:[^"]*/, ' at <hook>')}`))].sort()) console.log('log: ' + entry);
} finally {
  await server.stop();
  rmSync(hooks, { recursive: true, force: true, maxRetries: 10 });
}
