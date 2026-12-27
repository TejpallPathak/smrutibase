// Automatic HTTPS (`serve example.com`) against a real certificate authority: Pebble, Let's Encrypt's own test server.
// Each part starts its own authority and servers on free 127.0.0.1 ports, and the parts run at the same time.
// Usage: node tests/https/https.mjs [--only=start,visitors,...]
import { spawn } from 'node:child_process';
import { X509Certificate, randomBytes } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { connect as connectHttp2 } from 'node:http2';
import { request as httpsRequest } from 'node:https';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { connect } from 'node:tls';
import { startAuthority, plain } from '../lib/acme.mjs';
import { exePath, freePort, root } from '../lib/servers.mjs';

const only = process.argv.find((a) => a.startsWith('--only='))?.slice(7).split(',');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const results = [], intermediates = [];
const check = (part, name, ok, detail) => results.push({ part, name, ok: !!ok, detail });

/** Waits until `test` gives something, for at most a minute; asks every `pause` milliseconds. */
async function until(test, what, pause = 20, limit = 60_000) {
  for (const end = Date.now() + limit; ;) {
    const got = await test();
    if (got) return got;
    if (Date.now() > end) throw new Error(`waited ${limit / 1000} seconds for ${what}`);
    await sleep(pause);
  }
}

// ---------------------------------------------------------------- servers
const email = 'admin@example.test';
/** Runs a program to its end: { status, out, err }. Never with spawnSync, which would stop the authorities' proxies too. */
const run = (exe, args, env = process.env) => new Promise((done, fail) => {
  const proc = spawn(exe, args, { stdio: ['ignore', 'pipe', 'pipe'], env, timeout: 60_000 }), r = { out: '', err: '' };
  proc.stdout.setEncoding('utf8').on('data', (d) => { r.out += d; });
  proc.stderr.setEncoding('utf8').on('data', (d) => { r.err += d; });
  proc.once('error', fail).once('close', (status) => done({ status, ...r }));
});
async function dataFolder(kind = 'sb') {
  const dir = mkdtempSync(join(tmpdir(), 'sb-test-')), password = 'p' + randomBytes(18).toString('base64url');
  const made = await run(exePath(kind), ['superuser', 'create', email, password, `--dir=${dir}`, ...folders(dir)]);
  if (made.status !== 0) throw new Error(`superuser create failed: ${made.err || made.out}`);
  return { dir, password, remove: () => rmSync(dir, { recursive: true, force: true, maxRetries: 50, retryDelay: 100 }) };
}
const folders = (dir) => [`--hooksDir=${join(dir, 'hooks')}`, `--migrationsDir=${join(dir, 'sb_migrations')}`];

/** `serve` with the given arguments; `ca` is the certificate authority. */
async function serve(dir, args, ca, kind = 'sb') {
  if (kind === 'sb') ca.serves(dir);
  const env = { ...process.env };
  for (const name of ['HTTP_PROXY', 'HTTPS_PROXY', 'http_proxy', 'https_proxy']) delete env[name];
  Object.assign(env, kind === 'sb' ? ca.env : ca.goEnv);
  const proc = spawn(exePath(kind), ['serve', ...args, `--dir=${dir}`, ...folders(dir), '--dev=false', '--automigrate=false'], { stdio: ['ignore', 'pipe', 'pipe'], env });
  const server = { out: '', err: '', proc, started: performance.now() };
  proc.stdout.setEncoding('utf8').on('data', (d) => { server.out += d; });
  proc.stderr.setEncoding('utf8').on('data', (d) => { server.err += d; });
  server.stop = async () => {
    if (proc.exitCode !== null || proc.signalCode) return;
    const exited = new Promise((r) => proc.once('exit', r));
    proc.kill();
    await exited;
  };
  await until(() => /REST API: .*\n/.test(server.out) || proc.exitCode !== null, 'the start message');
  if (proc.exitCode !== null) throw new Error(`serve ended with ${proc.exitCode}: ${server.err}`);
  return server;
}

/** The authority, a data folder and the ports of one part; everything ends with it. */
async function part(name, options, body) {
  if (only && !only.includes(name)) return;
  const https = await freePort(), http = await freePort(), stops = [], servers = [];
  const p = {
    https, http,
    check: (text, ok, detail) => check(name, text, ok, detail),
    args: (...domains) => [...domains, `--https=127.0.0.1:${https}`, `--http=127.0.0.1:${http}`],
    async serve(dir, args, kind) { const s = await serve(dir, args, p.ca, kind); stops.push(s.stop); servers.push(s); return s; },
    async folder(kind) { const f = await dataFolder(kind); stops.unshift(f.remove); return f; },
  };
  try {
    p.ca = await startAuthority({ tlsPort: https, httpPort: http, ...options(p) });
    stops.unshift(p.ca.stop);
    intermediates.push(new X509Certificate(p.ca.intermediate).fingerprint.replaceAll(':', ''));
    await body(p);
  } catch (e) {
    const last = p.ca?.requests.slice(-3).map((r) => `${r.method} ${r.path} ${r.payload} -> ${r.status} ${r.answer}`) ?? [];
    check(name, 'runs to its end', false, [e.stack, 'the server printed:', servers.at(-1)?.err, 'the authority answered:', ...last].join('\n'));
  } finally {
    for (const stop of stops.reverse()) await stop();
  }
}

// ---------------------------------------------------------------- visitors
/** A TLS connection: { protocol, alpn, certificate, chain, socket } or { error }. */
const handshake = (port, name, options = {}) => new Promise((done) => {
  const socket = connect({ host: '127.0.0.1', port, servername: name, ALPNProtocols: ['h2', 'http/1.1'], ...options });
  // the server lets a visitor wait for a new certificate for a minute (HttpsFront.cs): longer than that, something hangs
  socket.setTimeout(75_000, () => socket.destroy(new Error('no answer in 75 seconds')));
  socket.once('error', (e) => done({ error: e.code ?? e.message }));
  socket.once('secureConnect', () => {
    const got = { protocol: socket.getProtocol(), alpn: socket.alpnProtocol, certificate: socket.getPeerX509Certificate(), type: socket.getPeerCertificate().asn1Curve ?? 'rsa' };
    if (options.keep) got.socket = socket; else socket.destroy();
    done(got);
  });
});

/** A request over HTTP/1.1: { status, headers, body }. */
const get = (port, name, path, ca, { method = 'GET', headers = {}, body } = {}) => new Promise((done, fail) => {
  const req = httpsRequest({ host: '127.0.0.1', port, servername: name, path, method, headers: { host: name, ...headers }, ca, agent: false }, (res) => {
    const parts = [];
    res.on('data', (d) => parts.push(d)).on('end', () => done({ status: res.statusCode, headers: res.headers, body: Buffer.concat(parts).toString() })).on('error', fail);
  });
  req.on('error', fail);
  req.end(body);
});

/** The same over one HTTP/2 connection, which stays open until close(). */
function http2(port, name, ca) {
  const session = connectHttp2(`https://${name}`, { createConnection: () => connect({ host: '127.0.0.1', port, servername: name, ca, ALPNProtocols: ['h2'] }) });
  session.on('error', () => {});
  const open = (path, { method = 'GET', headers = {}, body } = {}) => {
    const stream = session.request({ ':path': path, ':method': method, ...headers }, { endStream: body === undefined });
    if (body !== undefined) stream.end(body);
    return stream;
  };
  return {
    open,
    get: (path, options) => new Promise((done, fail) => {
      const stream = open(path, options), parts = [];
      let head;
      stream.on('response', (h) => { head = h; }).on('data', (d) => parts.push(d)).on('error', fail)
        .on('end', () => done({ status: head[':status'], headers: head, body: Buffer.concat(parts).toString() }));
    }),
    close: () => new Promise((r) => session.close(r)),
  };
}

const orders = (ca) => ca.requests.filter((r) => r.path.startsWith('/order-plz')).map((r) => JSON.parse(r.payload).identifiers[0].value);
const passed = (server, domain) => until(() => {
  if (server.err.includes(`No certificate for ${domain}:`)) throw new Error(`no certificate for ${domain}`);
  return server.out.includes(`> Certificate: ${domain}, valid until `);
}, `the certificate of ${domain}`).then(() => firstTook(performance.now() - server.started));
// How long this machine takes from the start to the first certificate: under a second, but 6 to 25 seconds on GitHub's
// Intel Macs, where macOS's key store is slow. The renewal, which is a matter of time, is planned from it.
let firstTook;
const speed = new Promise((r) => { firstTook = r; });

// ---------------------------------------------------------------- the parts
const parts = {
  // the first certificate, what visitors see, and what is kept
  start: () => part('start', () => ({}), async (p) => {
    const { check: ok, ca } = p, f = await p.folder();
    let s = await p.serve(f.dir, p.args('Example.test'));
    ok('the start message names the domain as it was typed', s.out.includes('Server started at https://Example.test\n'), s.out);
    await passed(s, 'example.test');
    ok('the certificate is there without a visitor', orders(ca).join() === 'example.test', orders(ca));
    ok('the authority checked it over TLS', ca.requests.some((r) => /"type": "tls-alpn-01",\s*"url": "[^"]*",\s*"token": "[^"]*",\s*"status": "valid"/.test(r.answer)), ca.requests.at(-1)?.answer);
    ok('requests name SmrutiBase', ca.requests.every((r) => /^SmrutiBase\/\d/.test(r.agent)), ca.requests[0]?.agent);

    const visit = await handshake(p.https, 'example.test', { ca: ca.root });
    ok('a visitor trusts the whole chain', !visit.error && visit.certificate.checkHost('example.test') === 'example.test', visit.error);
    ok('TLS 1.3 where the system has it', visit.protocol === (process.platform === 'darwin' ? 'TLSv1.2' : 'TLSv1.3'), visit.protocol);
    ok('HTTP/2 is offered', visit.alpn === 'h2', visit.alpn);
    ok('TLS 1.2 works', (await handshake(p.https, 'example.test', { ca: ca.root, maxVersion: 'TLSv1.2' })).protocol === 'TLSv1.2');
    const old = await handshake(p.https, 'example.test', { ca: ca.root, minVersion: 'TLSv1.1', maxVersion: 'TLSv1.1', ciphers: 'DEFAULT@SECLEVEL=0' });
    ok('TLS 1.1 is refused', old.error, old.protocol);

    const moved = await plain(p.http, '/a/b?c=%20d&e', { headers: { host: 'example.test' } });
    ok('http:// leads to https://', moved.status === 302 && moved.headers.location === 'https://example.test/a/b?c=%20d&e' && moved.body === '<a href="https://example.test/a/b?c=%20d&amp;e">Found</a>.\n\n', moved);
    const post = await plain(p.http, '/api/collections', { method: 'POST', headers: { host: 'example.test' } });
    ok('other methods are told to use https', post.status === 400 && post.body === 'Use HTTPS\n', post);
    const token = await plain(p.http, '/.well-known/acme-challenge/none', { headers: { host: 'example.test' } });
    ok('an unknown check is a 404', token.status === 404 && token.body === 'acme/autocert: certificate cache miss\n', token);
    const strange = await plain(p.http, '/.well-known/acme-challenge/none', { headers: { host: 'other.test' } });
    ok('a check for another name is a 403', strange.status === 403 && strange.body === 'acme/autocert: host "other.test" not configured in HostWhitelist\n', strange);

    const before = ca.requests.length;
    const other = await handshake(p.https, 'other.test', { ca: ca.root }), none = await handshake(p.https, undefined, { ca: ca.root });
    ok('a name that is not ours gets no certificate, and none is asked for', other.error && none.error && ca.requests.length === before, { other, none });

    const www = await get(p.https, 'www.example.test', '/a?b=%20c', ca.root);
    ok('"www." gets its certificate at the first visit and leads to the domain', www.status === 307 && www.headers.location === 'https://example.test/a?b=%20c' && orders(ca).join() === 'example.test,www.example.test', www);

    const kept = ca.folderIn(f.dir);
    const files = readdirSync(kept).sort();
    ok('the folder has the account key and the certificates', files.join() === 'acme_account+key,example.test,www.example.test', files);
    ok('a stored certificate has its key first, as Go writes it', /^-----BEGIN EC PRIVATE KEY-----\n[^-]+-----END EC PRIVATE KEY-----\n(-----BEGIN CERTIFICATE-----\n[^-]+-----END CERTIFICATE-----\n){2}$/.test(readFileSync(join(kept, 'example.test'), 'utf8')));
    if (process.platform !== 'win32') {
      const modes = [kept, ...files.map((n) => join(kept, n))].map((n) => (statSync(n).mode & 0o777).toString(8));
      ok('only the program\'s user can read them', modes.join() === '700,600,600,600', modes);
    }

    // the next start uses what is stored; one certificate and the account key are damaged
    const first = visit.certificate?.serialNumber;
    await s.stop();
    ok('nothing went wrong on the way', s.err === '', s.err);
    const asked = ca.requests.length;
    s = await p.serve(f.dir, p.args('example.test'));
    ok('the next start uses the stored certificate, without a word to the authority', (await handshake(p.https, 'example.test', { ca: ca.root })).certificate?.serialNumber === first && ca.requests.length === asked, ca.requests.slice(asked));
    await s.stop();
    writeFileSync(join(kept, 'example.test'), readFileSync(join(kept, 'example.test'), 'utf8').slice(0, 300));
    writeFileSync(join(kept, 'acme_account+key'), 'damaged');
    s = await p.serve(f.dir, p.args('example.test'));
    await passed(s, 'example.test');
    const again = await handshake(p.https, 'example.test', { ca: ca.root });
    ok('damaged files are replaced', again.certificate && again.certificate.serialNumber !== first && readFileSync(join(kept, 'acme_account+key'), 'utf8').startsWith('-----BEGIN EC'), again);
  }),

  // the API over HTTP/1.1 and HTTP/2, and a visitor whose program only knows RSA
  visitors: () => part('visitors', () => ({}), async (p) => {
    const { check: ok, ca } = p, f = await p.folder(), s = await p.serve(f.dir, p.args('example.test'));
    await passed(s, 'example.test');
    const h2 = http2(p.https, 'example.test', ca.root);
    const both = async (name, path, options) => {
      const one = await get(p.https, 'example.test', path, ca.root, options), two = await h2.get(path, options);
      const pick = (r) => JSON.stringify([r.status, r.headers['content-type'], r.headers.location, r.headers['content-length'], r.body]);
      ok(`${name}: the same over HTTP/1.1 and HTTP/2`, pick(one) === pick(two), [pick(one).slice(0, 400), pick(two).slice(0, 400)]);
      return two;
    };
    const json = { 'content-type': 'application/json' };
    ok('the API answers', (await both('health', '/api/health')).status === 200);
    await both('an unknown route', '/api/nothing');
    await both('a refused request', '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: json, body: '{' });
    await both('the admin UI', '/_/');
    const signIn = JSON.parse((await h2.get('/api/collections/_superusers/auth-with-password', { method: 'POST', headers: json, body: JSON.stringify({ identity: email, password: f.password }) })).body);
    const auth = { authorization: signIn.token };
    const made = await h2.get('/api/collections', { method: 'POST', headers: { ...json, ...auth }, body: JSON.stringify({ name: 'docs', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'title', type: 'text' }, { name: 'file', type: 'file', maxSelect: 1, maxSize: 5_000_000 }] }) });
    ok('a collection is made over HTTP/2', made.status === 200, made);

    // realtime and an upload on the same connection
    const events = h2.open('/api/realtime');
    let stream = '';
    events.setEncoding('utf8').on('data', (d) => { stream += d; });
    const id = JSON.parse((await until(() => /data:(\{"clientId".*\})/.exec(stream), 'the first realtime message'))[1]).clientId;
    ok('a realtime subscription over HTTP/2', (await h2.get('/api/realtime', { method: 'POST', headers: json, body: JSON.stringify({ clientId: id, subscriptions: ['docs'] }) })).status === 204);
    const file = randomBytes(1_500_000), boundary = 'boundary';
    const form = Buffer.concat([Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="title"\r\n\r\none\r\n--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="a.bin"\r\n\r\n`), file, Buffer.from(`\r\n--${boundary}--\r\n`)]);
    const record = JSON.parse((await h2.get('/api/collections/docs/records', { method: 'POST', headers: { ...auth, 'content-type': `multipart/form-data; boundary=${boundary}` }, body: form })).body);
    ok('its event arrives', await until(() => stream.includes(`"id":"${record.id}"`), 'the realtime event'));
    events.close();
    const path = `/api/files/docs/${record.id}/${record.file}`;
    const back = await new Promise((done, fail) => { const parts = []; h2.open(path).on('data', (d) => parts.push(d)).on('end', () => done(Buffer.concat(parts))).on('error', fail); });
    ok('a file of 1.5 MB goes up and comes back', back.equals(file), back.length);
    await both('a part of a file', path, { headers: { range: 'bytes=5-9' } });
    await h2.close();

    const rsa = { ca: ca.root, maxVersion: 'TLSv1.2', ciphers: 'ECDHE-RSA-AES128-GCM-SHA256', sigalgs: 'RSA-PSS+SHA256:RSA+SHA256' };
    const rare = await handshake(p.https, 'example.test', rsa);
    ok('a visitor that only knows RSA gets an RSA certificate', rare.type === 'rsa' && existsSync(join(ca.folderIn(f.dir), 'example.test+rsa')), rare);
    ok('everybody else keeps the first one', (await handshake(p.https, 'example.test', { ca: ca.root })).type === 'prime256v1');

    // many visitors at the same moment, half of them for a name that has no certificate yet
    const before = orders(ca).length;
    const crowd = await Promise.all(Array.from({ length: 60 }, (_, i) => handshake(p.https, i % 2 ? 'example.test' : 'www.example.test', { ca: ca.root })));
    ok('many first visitors share one new certificate', crowd.every((v) => !v.error) && orders(ca).length === before + 1, crowd.find((v) => v.error));
  }),

  // the check over TLS can't get through, as behind a service that ends TLS: the one over HTTP can
  http: () => part('http', () => ({ tlsPort: 1 }), async (p) => {
    const { check: ok, ca } = p, f = await p.folder(), s = await p.serve(f.dir, p.args('example.test'));
    await passed(s, 'example.test');
    ok('the check over HTTP takes over', orders(ca).length === 2 && ca.requests.some((r) => /"type": "http-01",\s*"url": "[^"]*",\s*"token": "[^"]*",\s*"status": "valid"/.test(r.answer)), orders(ca));
    ok('its answer is gone afterwards', (await plain(p.http, ca.log().match(/\/\.well-known\/acme-challenge\/[\w-]+/)[0], { headers: { host: 'example.test' } })).status === 404);
    ok('the certificate works', !(await handshake(p.https, 'example.test', { ca: ca.root })).error);
  }),

  // what the person who runs the server is told
  failures: () => part('failures', () => ({}), async (p) => {
    const { check: ok, ca } = p, f = await p.folder();
    ca.missing.add('lost.test');
    // the first two orders: a connection that breaks, then a nonce that is refused
    let orderCalls = 0;
    ca.answerWith((r) => {
      if (!r.path.startsWith('/order-plz')) return undefined;
      orderCalls++;
      if (orderCalls === 1) return { drop: true };
      return orderCalls === 2 ? { status: 400, headers: { 'content-type': 'application/problem+json', 'replay-nonce': 'unknown' }, body: '{"type":"urn:ietf:params:acme:error:badNonce","detail":"refused by the test"}' } : undefined;
    });
    let s = await p.serve(f.dir, p.args('example.test', 'lost.test'));
    await passed(s, 'example.test');
    // both faults happened, and an order came after them; which domain had which fault is open: they ask at the same time
    ok('a broken connection and a refused nonce only take another try', orderCalls >= 3, orderCalls);
    const told = await until(() => s.err.includes('Next try in') && s.err, 'the message about lost.test');
    ok('a domain that leads nowhere is explained', /No certificate for lost\.test: tls-alpn-01: .*lost\.test.*; http-01: .*\n  Does lost\.test lead to this server, with ports 80 and 443 open\? Next try in 1 minute\.\n/.test(told), told);
    ok('its visitors are refused at once', (await handshake(p.https, 'lost.test', { ca: ca.root })).error);
    ok('the other domain works', !(await handshake(p.https, 'example.test', { ca: ca.root })).error);
    const signIn = JSON.parse((await get(p.https, 'example.test', '/api/collections/_superusers/auth-with-password', ca.root, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: email, password: f.password }) })).body);
    const logged = await until(async () => {
      const logs = JSON.parse((await get(p.https, 'example.test', '/api/logs?filter=message~%22certificate%22&sort=message', ca.root, { headers: { authorization: signIn.token } })).body);
      return logs.items?.length >= 2 && logs.items.map((i) => `${i.level} ${i.message} ${i.data.domain}`);
    }, 'the log entries');
    ok('both are in the log', logged.join() === '8 Failed to obtain a certificate lost.test,0 Obtained a certificate example.test', logged);
    await s.stop();

    // the authority is busy and asks for patience
    rmSync(join(f.dir, '.autocert_cache'), { recursive: true });
    ca.answerWith((r) => (r.path.startsWith('/order-plz') ? { status: 429, headers: { 'content-type': 'application/problem+json', 'retry-after': '7200' }, body: '{"type":"urn:ietf:params:acme:error:rateLimited","detail":"too many certificates"}' } : undefined));
    s = await p.serve(f.dir, p.args('example.test'));
    const limited = await until(() => s.err.includes('Next try in') && s.err, 'the message about the limit');
    ok('the authority\'s own pause counts', limited.includes('429 urn:ietf:params:acme:error:rateLimited: too many certificates') && limited.endsWith('too many certificates\n  Next try in 120 minutes.\n'), limited);
    await s.stop();
    ca.answerWith(null);

    // the HTTP address is taken
    const taken = createServer();
    await new Promise((r) => taken.listen(p.http, '127.0.0.1', r));
    s = await p.serve(f.dir, p.args('example.test'));
    await passed(s, 'example.test');
    ok('without the HTTP address the app still runs, and says so', s.err.includes(`Visitors who come with http:// aren't sent to https://: listen tcp 127.0.0.1:${p.http}: bind: `), s.err);
    await s.stop();
    await new Promise((r) => taken.close(r));

    const refuse = async (name, args, text, env = {}) => {
      const r = await run(exePath('sb'), ['serve', ...args, `--dir=${f.dir}`, ...folders(f.dir), '--dev=false'], { ...process.env, ...ca.env, ...env });
      ok(`refused at the start: ${name}`, r.status === 1 && r.err.includes(text), r);
    };
    await refuse('an address with https://', p.args('https://example.test'), '"https://example.test" can\'t have a certificate: write it without https://');
    await refuse('a wildcard', p.args('*.example.test'), 'wildcard certificates aren\'t supported');
    await refuse('localhost', p.args('localhost'), 'it must be a public domain name');
    await refuse('a domain with a port', p.args('example.test:8443'), 'give a port with --https');
    await refuse('--https with an IP address', [`--https=127.0.0.1:${p.https}`], '"127.0.0.1" can\'t have a certificate');
    await refuse('another authority over plain http', p.args('example.test'), 'SB_ACME_DIRECTORY must be the https:// address', { SB_ACME_DIRECTORY: 'http://example.test/dir' });
  }),

  // a certificate that lasts 30 seconds: the new one has to be there within 10 (later renewals are in tests/unit/Acme).
  // Longer on a slow machine: the time that is left must be enough for four certificates.
  renewal: async () => {
    const life = only ? 30 : Math.max(30, Math.ceil(await Promise.race([speed, sleep(60_000).then(() => 5000)]) / 1000) * 12);
    await part('renewal', () => ({ validity: life }), async (p) => {
      const { check: ok, ca } = p, f = await p.folder(), s = await p.serve(f.dir, p.args('example.test'));
      await passed(s, 'example.test');
      const seen = new Map(), times = [];
      let failed = '';
      await until(async () => {
        const from = Date.now(), v = await handshake(p.https, 'example.test', { ca: ca.root });
        if (v.error) times.push([from, `visitor: ${failed = v.error} after ${Date.now() - from} ms`]);
        else if (!seen.has(v.certificate.serialNumber)) {
          seen.set(v.certificate.serialNumber, v.certificate);
          times.push([from, `visitor: a certificate until ${v.certificate.validTo}, after ${Date.now() - from} ms`]);
        }
        return failed || seen.size === 2;
      }, 'the renewal', 250, 60_000 + life * 1000);
      // when each thing happened, for a failure
      const story = [...times, ...ca.requests.map((r) => [r.at, `${r.method} ${r.path.slice(0, 12)} ${r.status}`])].sort((x, y) => x[0] - y[0]).map(([at, what]) => `${new Date(at).toISOString().slice(14, 23)} ${what}`);
      const [a, b] = [...seen.values()];
      ok('it is renewed, and no visitor is turned away', seen.size === 2 && !failed, story.join('\n     '));
      if (!b) return;
      const early = (new Date(a.validTo) - new Date(b.validFrom)) / 1000;
      ok('when a third of its life is left', early > 0 && early <= life / 3 + 1, `${early} seconds before its end`);
      ok('with a new key', !a.publicKey.equals(b.publicKey));
      const stored = readFileSync(join(ca.folderIn(f.dir), 'example.test'), 'utf8');
      ok('the new one is stored', new X509Certificate(stored.slice(stored.indexOf('-----BEGIN CERT'))).serialNumber === b.serialNumber);
      ok('nothing is printed about it', s.err === '' && s.out.split('> Certificate:').length === 2, s.err + s.out);
    });
  },
};

const HOOK = `for (const method of ['GET', 'POST']) routerAdd(method, '/seen/{path...}', (e) => {
  const r = e.request, i = e.requestInfo(), names = Object.keys(i.headers).sort();
  return e.json(200, { proto: r.proto, major: r.protoMajor, minor: r.protoMinor, tls: e.isTLS(), host: r.host, uri: r.requestURI, url: r.url.toString(), path: r.pathValue('path'),
    method: r.method, length: r.contentLength, encodings: r.transferEncoding, close: r.close, query: i.query, body: i.body, headers: names.map((n) => n + '=' + i.headers[n]), ip: e.realIP() });
});
`;

// PocketBase and SmrutiBase one after the other on the same ports, with the same authority and the same visitors
parts.pocketbase = () => part('pocketbase', () => ({}), async (p) => {
  const { check: ok, ca } = p, folderOf = { pb: (dir) => join(dir, '.autocert_cache'), sb: (dir) => ca.folderIn(dir) };
  const lines = {}, data = {}, serial = {};
  const show = (r) => `${r.status} ${['content-type', 'location', 'x-content-type-options', 'content-length'].map((h) => r.headers[h] ?? '-').join(' | ')} ${JSON.stringify(r.body.slice(0, 200))}`;
  for (const kind of ['pb', 'sb']) {
    const out = lines[kind] = [], f = data[kind] = await p.folder(kind), before = ca.requests.length;
    mkdirSync(join(f.dir, 'hooks'));
    writeFileSync(join(f.dir, 'hooks', 'main.pb.js'), HOOK);
    const s = await p.serve(f.dir, p.args('example.test'), kind);
    out.push(...s.out.split('\n').slice(0, 3).map((l) => `prints: ${l.replace(/^[\d/]+ [\d:]+/, 'TIME').replace('SmrutiBase', 'PocketBase')}`));
    const first = await handshake(p.https, 'example.test', { ca: ca.root });
    serial[kind] = first.certificate?.serialNumber;
    // what was asked of the authority for one certificate; how often it was asked whether it is ready depends on the time
    await sleep(300);
    const calls = ca.requests.slice(before).filter((r) => r.method !== 'HEAD').map((r) => `asks: ${r.method} ${r.path.replace('/directory', '/dir').split('/')[1]} ${r.payload.replace(/("csr":")[^"]+/, '$1CSR')} -> ${r.status}`);
    // PocketBase asks once more about a check that has passed, while it already fetches the certificate
    const done = calls.findIndex((c) => c.includes(' my-order '));
    out.push(...calls.filter((c, i) => c !== calls[i - 1] && !(i > done && c.includes(' authZ '))).filter((c, i, all) => c !== all[i - 1]));
    for (const [what, name, options] of [['the domain', 'example.test'], ['in capitals', 'EXAMPLE.test'], ['with TLS 1.2', 'example.test', { maxVersion: 'TLSv1.2' }],
      ['with only RSA', 'example.test', { maxVersion: 'TLSv1.2', ciphers: 'ECDHE-RSA-AES128-GCM-SHA256', sigalgs: 'RSA-PSS+SHA256:RSA+SHA256' }],
      ['with only http/1.1', 'example.test', { ALPNProtocols: ['http/1.1'] }], ['without a protocol list', 'example.test', { ALPNProtocols: undefined }],
      ['www', 'www.example.test'], ['another name', 'other.test'], ['a name below', 'a.example.test'], ['no name', undefined], ['one word', 'localhost'],
      ['the authority\'s check at another time', 'example.test', { ALPNProtocols: ['acme-tls/1'] }]]) {
      const v = await handshake(p.https, name, { ca: ca.root, ...options });
      const c = v.certificate;
      // macOS' own TLS has no 1.3 for servers
      out.push(`visitor, ${what}: ${v.error ? 'refused' : `${process.platform === 'darwin' ? '' : v.protocol} ${v.alpn} ${v.type} ${c.subjectAltName} ${Math.round((Date.parse(c.validTo) - Date.parse(c.validFrom)) / 86_400_000)} days`}`);
    }
    for (const [host, path, method] of [['example.test', '/'], ['example.test', '/a b?x=<1>&y=\'2\''.replace(' ', '%20')], ['example.test', '/%C3%BC/%2F?q'], ['example.test:80', '/a'], ['example.test:8080', '/a'],
      ['www.example.test', '/a'], ['other.test', '/a'], ['[::1]:80', '/a'], ['example.test', '/a', 'HEAD'], ['example.test', '/a', 'POST'], ['example.test', '/a', 'OPTIONS'], ['example.test', '/a', 'DELETE'],
      ['example.test', '/.well-known/acme-challenge/x'], ['www.example.test', '/.well-known/acme-challenge/x'], ['other.test', '/.well-known/acme-challenge/x'], ['example.test', '/.well-known/acme-challenge/'],
      ['example.test', '/.well-known/acme-challenge/x', 'POST'], ['example.test', '/.well-known/acme-challenge'], ['example.test', '/.well-known/other']])
      out.push(`http ${method ?? 'GET'} ${host} ${path}: ${show(await plain(p.http, path, { method, headers: { host } }))}`);
    for (const [host, path, method] of [['example.test', '/api/health'], ['www.example.test', '/a%20b?c=%20d'], ['www.example.test', '/api/collections/x/records', 'POST'], ['WWW.example.test', '/api/health']]) {
      const r = await get(p.https, host.toLowerCase(), path, ca.root, { method, headers: { host } });
      out.push(`https ${method ?? 'GET'} ${host} ${path}: ${show(r)}`);
    }
    // the same requests over HTTP/1.1 and HTTP/2, as a hook sees them
    const h2 = http2(p.https, 'example.test', ca.root);
    for (const [path, options] of [['/seen/a%20b?x=1&x=%202'], ['/seen/c', { headers: { cookie: 'a=1; b=2', 'x-own': 'yes', 'x-forwarded-for': '10.0.0.1' } }],
      ['/seen/d', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{"a":[1,2]}' }], ['/seen/e', { method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: 'a=1&b=%20' }]]) {
      // the members in one order: Go writes them in any
      const sorted = (v) => (v && typeof v === 'object' && !Array.isArray(v) ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
      const seen = (r) => JSON.stringify(sorted(JSON.parse(r.body)));
      out.push(`a hook over HTTP/1.1, ${path}: ${seen(await get(p.https, 'example.test', path, ca.root, options))}`);
      out.push(`a hook over HTTP/2, ${path}: ${seen(await h2.get(path, options))}`);
    }
    await h2.close();
    for (const n of readdirSync(folderOf[kind](f.dir)).sort()) out.push(`keeps ${n}: ${readFileSync(join(folderOf[kind](f.dir), n), 'utf8').match(/-----BEGIN [^-]+/g).map((l) => l.slice(11)).join(', ')}`);
    await s.stop();
  }
  // PocketBase makes its first certificate at the first visit, SmrutiBase at the start; both have asked by now
  const different = [];
  for (let i = 0; i < Math.max(lines.pb.length, lines.sb.length); i++) if (lines.pb[i] !== lines.sb[i]) different.push(`PocketBase: ${lines.pb[i]}\n     SmrutiBase: ${lines.sb[i]}`);
  ok(`what is seen, asked and kept is the same as PocketBase's (${lines.pb.length} lines)`, different.length === 0, different.join('\n     '));

  // each takes over the other's folder without a word to the authority
  for (const [kind, from] of [['sb', 'pb'], ['pb', 'sb']]) {
    const f = await p.folder(kind);
    cpSync(folderOf[from](data[from].dir), folderOf[kind](f.dir), { recursive: true });
    const before = ca.requests.length, s = await p.serve(f.dir, p.args('example.test'), kind);
    const v = await handshake(p.https, 'example.test', { ca: ca.root });
    ok(`${kind === 'sb' ? 'SmrutiBase uses PocketBase\'s certificates' : 'PocketBase uses SmrutiBase\'s certificates'}`, v.certificate?.serialNumber === serial[from] && ca.requests.length === before, v.error ?? ca.requests.slice(before));
    await s.stop();
  }
});

const pebble = await run(process.execPath, [join(root, 'tools', 'get-pebble.mjs')]);
if (pebble.status !== 0) throw new Error(`no certificate authority: ${pebble.err}`);
// one part after the other where every key goes through a key store that takes seconds for each
const slow = process.platform === 'darwin' && process.arch === 'x64';
const started = performance.now(), open = new Set(Object.keys(parts).filter((name) => !only || only.includes(name)));
// nothing here may wait for ever: a part that never ends is a failure with a name
const limit = slow ? 15 : 5;
setTimeout(() => {
  for (const r of results) if (!r.ok) console.log(`FAIL ${r.part}: ${r.name}`);
  console.log(`HTTPS: these parts didn't end within ${limit} minutes: ${[...open].join(', ')}`);
  process.exit(1);
}, limit * 60_000).unref();
const took = {};
const timed = async ([name, run]) => {
  const from = performance.now();
  await run().finally(() => open.delete(name));
  if (!only || only.includes(name)) took[name] = `${name} ${Math.round((performance.now() - from) / 1000)} s`;
};
if (slow) for (const p of Object.entries(parts)) await timed(p);
else await Promise.all(Object.entries(parts).map(timed));

// Windows' TLS takes the certificates between a domain's and the authority's root from the system's store, so .NET puts
// them there. Those of this run's authorities have to go again; another run beside it still needs its own.
if (process.platform === 'win32' && intermediates.length) {
  const clean = "$own = " + intermediates.map((i) => `'${i}'`).join(',') + "; foreach ($s in 'CurrentUser','LocalMachine') { Get-ChildItem \"Cert:\\$s\\CA\" | Where-Object { $own -contains $_.Thumbprint } | Remove-Item -ErrorAction SilentlyContinue }";
  await run('powershell', ['-NoProfile', '-Command', clean]);
}

for (const r of results) if (!r.ok) console.log(`FAIL ${r.part}: ${r.name}\n     ${(typeof r.detail === 'string' ? r.detail : JSON.stringify(r.detail) ?? '').slice(0, 3000)}`);
const bad = results.filter((r) => !r.ok).length;
console.log(`(${Object.values(took).join(', ')})`);
console.log(bad ? `HTTPS: ${bad} of ${results.length} checks failed` : `HTTPS: all ${results.length} checks passed (${Math.round((performance.now() - started) / 1000)} s)`);
process.exitCode = bad ? 1 : 0;
