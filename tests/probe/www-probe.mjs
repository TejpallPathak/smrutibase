// "www." in front of the host that `serve --http` names leads to the host without it (PocketBase's wwwRedirect), also
// without https. The host name is compared as it was sent, so only a request without a port in its Host header matches.
import { request } from 'node:http';
import { freePort, startServer } from '../lib/servers.mjs';

const port = await freePort();
const srv = await startServer(process.argv[2], { port, extraArgs: [`--http=localhost:${port}`] });
const ask = (host, path, method = 'GET') => new Promise((done, fail) => {
  request({ host: '127.0.0.1', port, path, method, headers: { host } }, (res) => {
    let text = '';
    res.setEncoding('utf8').on('data', (d) => { text += d; }).on('end', () => done(`${res.statusCode} ${res.headers.location ?? '-'} ${res.headers['content-type'] ?? '-'} ${res.headers['x-frame-options'] ?? '-'} ${JSON.stringify(text.slice(0, 60))}`));
  }).on('error', fail).end();
});
try {
  for (const [host, path, method] of [['www.localhost', '/api/health'], ['www.localhost', '/a%20b/?x=1&y=%20'], ['www.localhost', '/api/collections/x/records', 'POST'], ['www.localhost', '/nothing', 'HEAD'],
    ['www.localhost', '/_/'], ['localhost', '/api/health'], [`www.localhost:${port}`, '/api/health'], ['www.www.localhost', '/api/health'], ['www.other.test', '/api/health'], ['WWW.localhost', '/api/health']])
    console.log(`${method ?? 'GET'} ${host.replace(port, 'PORT')} ${path}: ${await ask(host, path, method)}`);
} finally { await srv.stop(); }
