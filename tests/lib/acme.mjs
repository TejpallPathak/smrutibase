// A certificate authority for tests: Pebble (Let's Encrypt's own test server, tools/get-pebble.mjs) with a name server that
// sends every name to this computer, and a proxy in front that keeps a log of the requests and can answer one of them
// itself. Everything listens on 127.0.0.1. A server uses it through `env`.
//
// Pebble wants each signed request to name an https:// address. On Linux the proxy speaks https, with a certificate that
// the server trusts through SSL_CERT_FILE. Windows and macOS have nothing like it, so there the proxy speaks http, checks
// the server's signature, and signs the same request again for the https:// address with the server's account key.
//
// PocketBase can't be told to ask another authority. Its Go takes a proxy from HTTPS_PROXY and the certificates it trusts
// from SSL_CERT_FILE on every system, so `goEnv` leads it to a second proxy, which is Let's Encrypt for it.
import { spawn } from 'node:child_process';
import { createPublicKey, sign, verify } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer, request as httpRequest } from 'node:http';
import { createServer as createTlsServer, request as httpsRequest } from 'node:https';
import { createServer as createTcpServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { freePort, root } from './servers.mjs';
import { makeCertificate } from './x509.mjs';

/** Let's Encrypt's own address, which PocketBase always asks. */
const REAL = 'acme-v02.api.letsencrypt.org';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** A name server over TCP, as Pebble asks it: A is 127.0.0.1, and a name in `missing` doesn't exist. */
async function startNames(missing) {
  const reply = (query) => {
    let at = 12;
    const labels = [];
    while (query[at]) { labels.push(query.toString('ascii', at + 1, at + 1 + query[at])); at += query[at] + 1; }
    const type = query.readUInt16BE(at + 1), question = query.subarray(12, at + 5);
    const gone = missing.has(labels.join('.').toLowerCase()), found = !gone && type === 1;
    const head = Buffer.from([query[0], query[1], 0x85, gone ? 0x83 : 0x80, 0, 1, 0, found ? 1 : 0, 0, 0, 0, 0]);
    return Buffer.concat([head, question, found ? Buffer.from([0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 1, 0, 4, 127, 0, 0, 1]) : Buffer.alloc(0)]);
  };
  const server = createTcpServer((socket) => {
    let data = Buffer.alloc(0);
    socket.on('error', () => {}).on('data', (d) => {
      data = Buffer.concat([data, d]);
      // each message has its length in front
      while (data.length >= 2 && data.length >= 2 + data.readUInt16BE(0)) {
        const answer = reply(data.subarray(2, 2 + data.readUInt16BE(0)));
        data = data.subarray(2 + data.readUInt16BE(0));
        socket.write(Buffer.concat([Buffer.from([answer.length >> 8, answer.length & 255]), answer]));
      }
    });
  });
  await new Promise((done, fail) => { server.once('error', fail); server.listen(0, '127.0.0.1', done); });
  return { address: `127.0.0.1:${server.address().port}`, stop: () => new Promise((r) => server.close(r)) };
}

/** One request to Pebble, whatever its certificate: { status, headers, body }. It refuses those without a User-Agent. */
const ask = (port, path, { method = 'GET', headers = { 'user-agent': 'test' }, body } = {}) => new Promise((done, fail) => {
  const req = httpsRequest({ host: '127.0.0.1', port, path, method, headers, rejectUnauthorized: false, agent: false }, (res) => {
    const parts = [];
    res.on('data', (d) => parts.push(d)).on('end', () => done({ status: res.statusCode, headers: res.headers, body: Buffer.concat(parts) })).on('error', fail);
  });
  req.on('error', fail);
  req.end(body);
});

/** The signed request for the https:// address, or an answer that says what is wrong with it. */
function signAgain(body, url, keyFile) {
  const refuse = (detail) => ({ answer: { status: 400, headers: { 'content-type': 'application/problem+json' }, body: JSON.stringify({ type: 'test:refused', detail }) } });
  const request = JSON.parse(body), key = readFileSync(keyFile, 'utf8'), p1363 = { dsaEncoding: 'ieee-p1363' };
  if (!verify('sha256', Buffer.from(`${request.protected}.${request.payload}`), { key: createPublicKey(key), ...p1363 }, Buffer.from(request.signature, 'base64url'))) return refuse('the signature is wrong');
  const head = JSON.parse(Buffer.from(request.protected, 'base64url'));
  if (head.url !== url) return refuse(`signed for ${head.url}, sent to ${url}`);
  request.protected = Buffer.from(JSON.stringify({ ...head, url: url.replace('http:', 'https:') })).toString('base64url');
  request.signature = sign('sha256', Buffer.from(`${request.protected}.${request.payload}`), { key, ...p1363 }).toString('base64url');
  return { body: Buffer.from(JSON.stringify(request)) };
}

/**
 * @param tlsPort  where Pebble makes its check over TLS (443 in real life)
 * @param httpPort where it makes its check over HTTP (80 in real life)
 * @param validity how long its certificates last, in seconds
 */
export async function startAuthority({ tlsPort, httpPort, validity = 90 * 86_400 }) {
  const tls = process.platform === 'linux';
  const folder = mkdtempSync(join(tmpdir(), 'pebble-test-'));
  const missing = new Set(), names = await startNames(missing);
  const port = await freePort(), management = await freePort();
  const authority = makeCertificate('Test root', { ca: true }), own = makeCertificate('127.0.0.1', { issuer: authority });
  writeFileSync(join(folder, 'root.pem'), authority.cert);
  writeFileSync(join(folder, 'cert.pem'), own.cert);
  writeFileSync(join(folder, 'key.pem'), own.key);
  writeFileSync(join(folder, 'config.json'), JSON.stringify({ pebble: {
    listenAddress: `127.0.0.1:${port}`, managementListenAddress: `127.0.0.1:${management}`,
    certificate: join(folder, 'cert.pem'), privateKey: join(folder, 'key.pem'), httpPort, tlsPort,
    profiles: { default: { description: 'for tests', validityPeriod: validity } },
  } }));
  const exe = join(root, 'tools', 'bin', process.platform === 'win32' ? 'pebble.exe' : 'pebble');
  let output = '';
  const proc = spawn(exe, ['-config', join(folder, 'config.json'), '-dnsserver', names.address], {
    stdio: ['ignore', 'pipe', 'pipe'],
    // no waiting before a check, no refused nonces and no reused checks: nothing by chance
    env: { ...process.env, PEBBLE_VA_NOSLEEP: '1', PEBBLE_WFE_NONCEREJECT: '0', PEBBLE_AUTHZREUSE: '0' },
  });
  proc.on('error', (e) => { output += e.message; });
  proc.stdout.setEncoding('utf8').on('data', (d) => { output += d; });
  proc.stderr.setEncoding('utf8').on('data', (d) => { output += d; });

  const requests = [], client = { keyFile: '' };
  let override = null;
  const handler = (tls) => (req, res) => {
    const parts = [];
    req.on('data', (d) => parts.push(d)).on('end', async () => {
      let body = Buffer.concat(parts);
      // a signed request's payload; an empty one only asks for something
      let payload = '';
      try { payload = Buffer.from(JSON.parse(body).payload, 'base64url').toString(); } catch { /* not a signed request */ }
      const entry = { method: req.method, path: req.url, payload, agent: req.headers['user-agent'] ?? '', at: Date.now() };
      requests.push(entry);
      let answer = override?.(entry);
      if (answer?.drop) { req.socket.destroy(); return; }
      if (!answer) {
        try {
          if (!tls && body.length) {
            const again = signAgain(body, `http://${req.headers.host}${req.url}`, client.keyFile);
            body = again.body ?? body;
            answer = again.answer;
          }
          answer ??= await ask(port, req.url === '/directory' ? '/dir' : req.url, { method: req.method, headers: { ...req.headers, 'content-length': body.length, 'x-forwarded-proto': tls ? 'https' : 'http' }, body });
        } catch (e) { answer = { status: 502, headers: {}, body: String(e) }; }
      }
      entry.status = answer.status;
      entry.answer = String(answer.body);
      const { 'transfer-encoding': _, connection: __, ...headers } = answer.headers;
      res.writeHead(answer.status, headers);
      res.end(req.method === 'HEAD' ? undefined : answer.body);
    });
  };
  const front = tls ? createTlsServer({ cert: own.cert, key: own.key }, handler(true)) : createServer(handler(false));
  const real = makeCertificate(REAL, { issuer: authority }), asReal = createTlsServer({ cert: real.cert, key: real.key }, handler(true));
  const proxy = createServer((_, res) => res.writeHead(502).end()).on('connect', (req, socket) => {
    socket.on('error', () => {});
    if (req.url !== `${REAL}:443`) { socket.end('HTTP/1.1 403 Forbidden\r\n\r\n'); return; } // nothing leaves this computer
    socket.write('HTTP/1.1 200 OK\r\n\r\n');
    asReal.emit('connection', socket);
  });
  const listen = (server) => new Promise((done, fail) => { server.once('error', fail); server.listen(0, '127.0.0.1', done); });
  await Promise.all([listen(front), listen(proxy)]);

  const stop = async () => {
    for (const server of [front, asReal, proxy]) server.closeAllConnections();
    await Promise.all([front, proxy].map((server) => new Promise((r) => server.close(r))));
    if (proc.exitCode === null && proc.pid) { const exited = new Promise((r) => proc.once('exit', r)); proc.kill(); await exited; }
    await names.stop();
    rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 });
  };
  // Pebble opens its two ports one after the other
  const answer = (on, path) => ask(on, path).then((r) => (r.status === 200 ? r.body.toString() : null), () => null);
  let rootCertificate, intermediate;
  for (const until = Date.now() + 30_000; ;) {
    rootCertificate = await answer(management, '/roots/0');
    intermediate = await answer(management, '/intermediates/0');
    if (rootCertificate && intermediate && await answer(port, '/dir')) break;
    if (proc.exitCode !== null || Date.now() > until) { await stop(); throw new Error(`Pebble didn't start:\n${output}`); }
    await sleep(20);
  }
  const directory = `${tls ? 'https' : 'http'}://127.0.0.1:${front.address().port}/dir`;
  return {
    /** The environment with which a server asks this authority. */
    env: { SB_ACME_DIRECTORY: directory, ...(tls && { SSL_CERT_FILE: join(folder, 'root.pem') }) },
    /** The environment with which PocketBase takes this authority for Let's Encrypt. */
    goEnv: { HTTPS_PROXY: `http://127.0.0.1:${proxy.address().port}`, SSL_CERT_FILE: join(folder, 'root.pem') },
    /** The folder in which a server with this data folder keeps this authority's certificates. */
    folderIn: (dataDir) => join(dataDir, '.autocert_cache', `127.0.0.1_${front.address().port}`),
    /** Says which server asks from now on, by its data folder. */
    serves(dataDir) { client.keyFile = join(this.folderIn(dataDir), 'acme_account+key'); },
    /** Every request so far: { method, path, payload, agent, at, status, answer }, `at` in milliseconds. */
    requests,
    /** Names that don't exist. */
    missing,
    /** Answers requests itself while set: a function that gives { status, headers, body }, { drop: true } or nothing. */
    answerWith(f) { override = f; },
    /** The authority's own certificate, which visitors have to trust. */
    root: rootCertificate,
    /** The certificate between that one and the domains'. */
    intermediate,
    log: () => output,
    stop,
  };
}

/** One plain HTTP request without following redirects: { status, headers, body }. */
export const plain = (port, path, { method = 'GET', headers = {} } = {}) => new Promise((done, fail) => {
  const req = httpRequest({ host: '127.0.0.1', port, path, method, headers, agent: false }, (res) => {
    const parts = [];
    res.on('data', (d) => parts.push(d)).on('end', () => done({ status: res.statusCode, headers: res.headers, body: Buffer.concat(parts).toString() })).on('error', fail);
  });
  req.on('error', fail);
  req.end();
});
