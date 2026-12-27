// Automatic HTTPS in Linux images, for the matrix's distro jobs: the server runs in a container of each image, and the
// certificate authority (Pebble) here. An image with OpenSSL 3 must serve https; one without it must say so at the start
// and still run a plain `serve`. Which of the two an image is, is looked up in the image itself.
// Usage: node tests/https/containers.mjs --build=out/alma8 --images=ubuntu:20.04,fedora:latest [--table=distros.md]
import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { appendFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { connect } from 'node:tls';
import { startAuthority } from '../lib/acme.mjs';
import { freePort } from '../lib/servers.mjs';

const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const build = resolve(arg('build')), table = arg('table'), name = 'smrutibase-https';
const docker = (...args) => spawnSync('docker', args, { encoding: 'utf8', timeout: 120_000 });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const get = (port, ca) => new Promise((done) => {
  const socket = connect({ host: '127.0.0.1', port, servername: 'example.test', ca }, () => socket.write('GET /api/health HTTP/1.1\r\nHost: example.test\r\nConnection: close\r\n\r\n'));
  let text = '';
  socket.setEncoding('utf8').on('data', (d) => { text += d; }).on('error', (e) => done(e.message)).on('end', () => done(`${socket.getProtocol()} ${text.split('\r\n')[0]}`));
});

let failed = 0;
for (const image of arg('images').split(',')) {
  docker('rm', '-f', name);
  if (docker('pull', '-q', image).status !== 0) { console.log(`${image}: skipped, the image is not available`); continue; }
  const libraries = docker('run', '--rm', image, 'sh', '-c', 'ls /lib/libssl.so.3 /lib64/libssl.so.3 /usr/lib/libssl.so.3 /usr/lib64/libssl.so.3 /usr/lib/*-linux-gnu/libssl.so.3 2>/dev/null').stdout.trim();
  const https = await freePort(), http = await freePort(), ca = await startAuthority({ tlsPort: https, httpPort: http });
  let result, ok = false;
  try {
    const serve = (args) => docker('run', '-d', '--name', name, '--network', 'host', '-e', `PW=p${randomBytes(16).toString('hex')}`, '-e', `SB_ACME_DIRECTORY=${ca.env.SB_ACME_DIRECTORY}`, '-e', 'SSL_CERT_FILE=/root.pem',
      '-v', `${build}:/app:ro`, '-v', `${ca.env.SSL_CERT_FILE}:/root.pem:ro`, image, 'sh', '-c', `/app/smrutibase superuser create admin@example.test "$PW" --dir=/tmp/d && exec /app/smrutibase serve ${args} --dir=/tmp/d`);
    const log = () => { const l = docker('logs', name); return l.stdout + l.stderr; };
    serve(`example.test --https=127.0.0.1:${https} --http=127.0.0.1:${http}`);
    for (const end = Date.now() + 30_000; Date.now() < end && !/> Certificate: |No certificate for |needs OpenSSL|panic|core dumped/.test(log());) await sleep(200);
    if (libraries) {
      result = await get(https, ca.root);
      ok = /^TLSv1\.3 HTTP\/1\.1 200/.test(result);
    } else {
      ok = log().includes('HTTPS needs OpenSSL 3 (libssl.so.3), which was not found on this system');
      docker('rm', '-f', name);
      serve(`--http=127.0.0.1:${http}`);
      let plain = false;
      for (let i = 0; i < 100 && !plain; i++, await sleep(100)) plain = await fetch(`http://127.0.0.1:${http}/api/health`).then((r) => r.ok, () => false);
      result = `${ok ? 'a clear error for https' : 'NO clear error for https'}, plain http ${plain ? 'works' : 'FAILS'}`;
      ok &&= plain;
    }
    if (!ok) console.log(log().split('\n').slice(-30).join('\n'));
  } finally {
    docker('rm', '-f', name);
    await ca.stop();
  }
  if (!ok) failed++;
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${image} (${libraries ? 'OpenSSL 3' : 'no OpenSSL 3'}): ${result}`);
  if (table) appendFileSync(table, `| ${image} | https, ${libraries ? 'OpenSSL 3' : 'no OpenSSL 3'} | ${ok ? 'pass' : 'FAIL'} | ${result} |\n`);
}
process.exitCode = failed ? 1 : 0;
