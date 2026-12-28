// Requests as no SDK sends them: every route with other methods, paths, headers, encodings and bodies.
import { makeApp, sorted } from '../lib.mjs';

export async function prepare(p, r) {
  await makeApp(p, r);
  const form = new FormData(); form.append('f1', new File(['0123456789'.repeat(20)], 'a.txt', { type: 'text/plain' }));
  const x = await p.send({ method: 'PATCH', path: `/api/collections/docs/records/${p.docs[0]}`, as: 'su', body: form });
  p.names = { pb: JSON.parse(x.pb.text).f1, sb: JSON.parse(x.sb.text).f1 };
}
const routes = ['/api/health', '/api/settings', '/api/collections', '/api/collections/docs', '/api/collections/nope', '/api/collections/meta/scaffolds', '/api/collections/meta/oauth2-providers', '/api/collections/docs/records', '/api/collections/DOCS/records', '/api/collections/docs/records/fuzzdoc00000001', '/api/collections/users/auth-methods', '/api/collections/users/auth-with-password', '/api/collections/users/auth-refresh', '/api/collections/docs/auth-refresh', '/api/collections/users/request-otp', '/api/collections/users/request-verification', '/api/collections/users/confirm-verification',
  '/api/collections/users/request-password-reset', '/api/collections/users/confirm-password-reset', '/api/collections/users/request-email-change', '/api/collections/users/confirm-email-change', '/api/collections/users/impersonate/fuzzuser0000000', '/api/collections/users/auth-with-otp', '/api/collections/users/auth-with-oauth2', '/api/collections/docs/truncate', '/api/collections/import', '/api/logs/x', '/api/backups', '/api/backups/x.zip', '/api/backups/upload', '/api/crons', '/api/crons/nope', '/api/files/token', '/api/files/docs/fuzzdoc00000000/<file>', '/api/files/docs/fuzzdoc00000000/nope.txt', '/api/files/docs/nope/a.txt', '/api/batch', '/api/realtime', '/api/sql', '/api/settings/test/s3', '/api/settings/test/email', '/api/oauth2-redirect', '/api/nope', '/api', '/', '/nope', '/api/collections/docs/records/', '/favicon.ico', '/robots.txt'];
export async function step(p, r) {
  const method = r.of([10, 'GET'], [6, 'POST'], [3, 'PATCH'], [2, 'PUT'], [1, 'DELETE'], [3, 'HEAD'], [2, 'OPTIONS'], [0.5, 'PROPFIND']);
  let route = r.pick(routes);
  if (method === 'DELETE' && !/nope|x\.zip|\/x$/.test(route)) route = '/api/collections/docs/records/nope';
  if (method === 'PUT' && /import/.test(route)) route = '/api/nope';
  if (/realtime/.test(route) && method === 'GET') route = '/api/health';
  if (/truncate|impersonate/.test(route) && method !== 'GET' && r.chance(0.7)) route = '/api/collections/nope/truncate';
  route = r.of([10, route], [0.7, route + '/'], [0.4, route.replace('/api', '/API')], [0.4, route.replaceAll('/', '//')], [0.4, route + '/..'], [0.3, route + '%2F'], [0.3, route.replace(/o/, '%6F')], [0.3, route + '/%2e%2e/health'], [0.3, route + ';x=1'], [0.2, route + '%zz'], [0.3, route + '?'], [0.5, route + '?fields=id,status'], [0.4, route + '?thumb=100x100&download=1'], [0.3, route + '?a=%zz&page=1'], [0.3, route + '?page=1&page=2']);
  const headers = {}, set = (k, values, chance) => { if (r.chance(chance)) headers[k] = r.pick(values); };
  set('content-type', ['application/json', 'application/json; charset=utf-8', 'APPLICATION/JSON', 'text/plain', 'application/xml', 'multipart/form-data', 'multipart/form-data; boundary=x', 'application/x-www-form-urlencoded', '', 'x/y', 'application/json;;', 'application/jsonx'], 0.6);
  set('authorization', ['x', 'Bearer x', 'Bearer ', 'eyJhbGciOiJIUzI1NiJ9.e30.x', 'Basic YTpi', ' '], 0.15);
  set('range', ['bytes=0-4', 'bytes=5-', 'bytes=-3', 'bytes=0-1,3-4', 'bytes=500-', 'x', 'bytes=4-2', 'bytes= 0-2'], 0.15); set('if-none-match', ['*', '"x"'], 0.05); set('if-modified-since', ['Mon, 01 Jan 2035 00:00:00 GMT', 'x'], 0.08);
  set('accept-encoding', ['gzip', 'br', 'identity', 'gzip;q=0', '*'], 0.2); set('origin', ['https://example.test', 'null', 'x'], 0.2); set('access-control-request-method', ['PATCH', 'x'], 0.1); set('access-control-request-headers', ['authorization,x-a'], 0.1);
  set('x-forwarded-for', ['1.2.3.4'], 0.05); set('accept', ['text/html', 'x'], 0.1); set('accept-language', ['de'], 0.05);
  // ("null" empties PocketBase's whole settings or collection before it checks them, or makes it panic: not copied)
  const body = ['GET', 'HEAD'].includes(method) ? undefined : r.pick([undefined, '', '{}', '[]', ...(/confirm-password|request-email-change|settings|collections\/docs$/.test(route) ? [] : ['null']), '5', '{"a":', '{"identity":"ann@example.test","password":"x"}', '{"email":"ann@example.test"}', '{"token":"x"}', 'a=1&b=2', '--x\r\nContent-Disposition: form-data; name="a"\r\n\r\n1\r\n--x--\r\n', '{"a":1}{"b":2}', '\ufeff{}', '{"requests":[]}', '{"query":"select 1"}', '{"a":1,"a":2}', '{"email":5}', '{"clientId":"x"}', '"x"', ' {} ']);
  await p.send({ method, path: (s) => route.replace('<file>', p.names[s.kind]), headers, body, raw: true, as: headers.authorization ? undefined : r.pick(['su', 'ann', undefined, 'su']) },
    { note: `${method} ${route} ${JSON.stringify(headers)} ${JSON.stringify(body)}`, shownHeaders: ['content-type', 'location', 'allow', 'content-range', 'accept-ranges', 'content-encoding', 'vary', 'access-control-allow-origin', 'access-control-allow-methods', 'access-control-allow-headers', 'cache-control', 'content-disposition', 'x-content-type-options', 'x-frame-options', 'content-security-policy'],
      normal: (t) => (t.startsWith('--') ? t.replace(/[0-9a-f]{60}/g, '<boundary>') : /"key":"[ps]b_backup/.test(t) ? '<backups>' : /^<!doctype|<html/i.test(t.trim()) || t.includes('<title>') ? '<a page>' : /health|scaffolds|fields=/.test(route) ? sorted(t) : t) });
}
