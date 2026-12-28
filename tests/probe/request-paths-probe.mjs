// Requests that the SDK never sends but other clients do (TASKS B72): paths with double slashes, dot segments and escapes,
// page numbers that aren't numbers, bodies of other types, the health check of a superuser, and how the request log and
// the lists of logs and backups write them. One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/request-paths-probe.mjs [pb|sb]
import { connect } from 'node:net';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', srv = await startServer(kind);
const mask = (t) => t.replaceAll(srv.url, '<url>').replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/"size":\d+/g, '"size":0').replace(/[ps]b_backup/g, 'backup').replace(/[A-Z]:\\\\\S*?[ps]b-test-\w+|\/\S*?[ps]b-test-\w+/g, '<data>');
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
let token = '';
// the bytes as they are: fetch would clean the path
const raw = (method, path, headers = {}, body = '') => new Promise((resolve) => {
  const socket = connect(srv.port, '127.0.0.1'), parts = [];
  socket.on('data', (d) => parts.push(d)); socket.on('error', () => resolve('error')); socket.on('close', () => resolve(Buffer.concat(parts).toString('utf8')));
  const all = { Host: 'x', Connection: 'close', ...(token && { Authorization: token }), ...headers, ...(body && { 'Content-Length': Buffer.byteLength(body) }) };
  socket.write(`${method} ${path} HTTP/1.1\r\n${Object.entries(all).filter(([, v]) => v !== null).map(([k, v]) => `${k}: ${v}`).join('\r\n')}\r\n\r\n${body}`);
});
const show = async (method, path, headers, body, { order = false } = {}) => {
  const text = await raw(method, path, headers, body), [head, ...rest] = text.split('\r\n\r\n'), type = head.match(/^content-type: (.*)$/im)?.[1] ?? '-', to = head.match(/^location: (.*)$/im)?.[1];
  let answer = rest.join('\r\n\r\n').replace(/^[0-9a-f]+\r\n([\s\S]*?)\r\n0\r\n[\s\S]*$/, '$1');
  if (!order) try { answer = JSON.stringify(sorted(JSON.parse(answer))); } catch { /* no JSON */ }
  console.log(`${method} ${path} ${headers ? JSON.stringify(headers) : ''} ${body ?? ''} -> ${head.split(' ')[1]} ${type}${to ? ` to ${to}` : ''} ${mask(answer).slice(0, 600)}`.replace(/\s+/g, ' '));
};
try {
  token = JSON.parse((await raw('POST', '/api/collections/_superusers/auth-with-password', { 'Content-Type': 'application/json' }, JSON.stringify({ identity: srv.email, password: srv.password }))).match(/\{.*\}/s)[0]).token;
  const su = token, post = (path, body) => fetch(srv.url + path, { method: 'POST', headers: { authorization: su, 'content-type': 'application/json' }, body: JSON.stringify(body) });
  await post('/api/collections', { id: 'pathsnotes00001', name: 'notes', type: 'base', listRule: '', viewRule: '', deleteRule: '', fields: [{ name: 't', type: 'text' }] });
  for (let i = 0; i < 3; i++) await post('/api/collections/notes/records', { id: `note0000000000${i}`, t: `n${i}` });

  console.log('=== paths');
  for (const path of ['//api//health', '/api//collections/notes/records?page=1&a=%zz', '/api/./health', '/api/x/../health', '/api/collections/../../..', '//', '/api/health%zz', '/api/health%', '/api/%zz?x=1', '/api/heal%74h', '/api/collections/no%74es/records?fields=id', '/api/collections/notes/records/%2e%2e',
    '/api/collections/notes/records/%2e%2e/health', '/api/collections/notes/records/note00000000001%2F', '/api/collections/n%C3%A9/records', '/api/collections/notes/records/%252F', '/a%20b', '/api/crons/x%2Fy', '/api/logs/x%2Fy', '/api/collections/notes/records/%2F', '/api/collections/notes/records/%2f', '/api/collections/%2F/records', '/api/crons/%2F', '/api/files/%2F/x/y']) await show('GET', path);
  for (const method of ['POST', 'PUT', 'DELETE', 'HEAD', 'OPTIONS']) await show(method, '//api//nope');
  await show('DELETE', '/api/backups/x%2F..%2Fy.zip'.replace('..', 'z'));
  console.log('=== pages');
  for (const list of ['/api/collections/notes/records', '/api/collections', '/api/logs']) for (const q of ['page=x', 'page=1.5', 'page=0', 'page=-2', 'page=+2', 'page=99999999999', 'page=99999999999999999999', 'page=', 'perPage=x', 'perPage=0', 'perPage=-1', 'perPage=2', 'perPage=5000', 'skipTotal=x', 'skipTotal=t', 'skipTotal=1', 'skipTotal=True', 'skipTotal=0', 'skipTotal=yes'])
    await show('GET', `${list}?${q}${list === '/api/logs' ? '&filter=level%3D77' : '&fields=page,perPage,totalPages'}`);
  for (const q of ['filter=nope%3D1', 'filter=(', 'sort=nope&filter=level%3D77']) await show('GET', `/api/logs/stats?${q}`);
  console.log('=== bodies');
  const types = { 'text/plain': 'x', 'application/xml': '<a', 'text/xml': '<a>', 'x/y': '{}', 'application/json': '{"a":' };
  for (const [type, body] of Object.entries(types)) for (const [method, path] of [['DELETE', '/api/collections/notes/records/nope'], ['POST', '/api/sql'], ['POST', '/api/collections/users/auth-with-password'], ['POST', '/api/collections/notes/records'], ['PATCH', '/api/settings']]) await show(method, path, { 'Content-Type': type }, body);
  await show('DELETE', '/api/collections/notes/records/note00000000002', { 'Content-Type': 'application/json' }, '{}');
  console.log('=== health');
  await show('GET', '/api/health'); await show('GET', '/api/health', { 'X-Forwarded-For': '1.2.3.4' }); await show('GET', '/api/health', { 'Fly-Client-IP': '1.2.3.4', 'CF-Connecting-IP': '' }); await show('GET', '/api/health', { Authorization: null }); await show('GET', '/api/health', { Authorization: null, 'X-Forwarded-For': '1.2.3.4' });
  console.log('=== lists of logs and backups, their members in order');
  await fetch(`${srv.url}/api/collections/nope/records/a%20b%2Fc?filter=t~%27x%27`, { headers: { authorization: su } });
  await fetch(`${srv.url}/api/logs/nope`, { headers: { authorization: su } });
  await logsStored(srv.url, su);
  for (const what of ["message ~ 'a b/c'", "data.url ~ 'logs/nope'"]) {
    const res = await fetch(`${srv.url}/api/logs?filter=${encodeURIComponent(what)}`, { headers: { authorization: su } }), item = (await res.json()).items[0];
    console.log(`${what}: ${Object.keys(item).join(' ')} | ${item.message} | ${item.data.url} | ${JSON.stringify(item.data.details)}`);
  }
  await post('/api/backups', { name: 'a.zip' });
  await show('GET', '/api/backups', undefined, undefined, { order: true });
} finally { await srv.stop(); }
