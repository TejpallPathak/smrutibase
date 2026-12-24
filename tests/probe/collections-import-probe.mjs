// Probe: collection import (B10), PocketBase's PUT /api/collections/import and app.ImportCollections: who may call
// it, the form and its errors, new collections (base, auth, view, relations between imported collections, explicit
// and generated ids), updates of existing ones by id or name (rules, options, fields merged with the existing ones),
// deleteMissing (collections and fields), system collections, validation failures (the error text with the
// collection's errors as indented JSON), type mismatches, and the request log of a failed import.
// Prints one line per case; run it with pb and sb and diff the two outputs.
// Usage: node tests/probe/collections-import-probe.mjs [pb|sb]
// Left out on purpose: reading a collection right after a failed import. PocketBase's cache then still holds what the
// rolled-back saves loaded (its reload after the error runs on the finished transaction); SmrutiBase reloads it from
// the database. Masked: the JSON syntax error's log details (SmrutiBase writes .NET's parser text there) and the field
// in "missing or unknown field type in {...}" (a Go map, so its keys come in random order).
// Expected differences: none.
import { logsStored, sortEntries } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const ids = new Map();
const mask = (s) => String(s)
  // Go's json v2 says "cannot" or "unable to", chosen at random once per process
  .replaceAll('json: unable to unmarshal', 'json: cannot unmarshal')
  // the field's JSON in this error comes from a Go map, written in random key order
  .replace(/missing or unknown field type in \{[^}]*\}/g, 'missing or unknown field type in <field>')
  .replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d(\.\d+)?Z/g, '<date>')
  .replace(/127\.0\.0\.1:\d+/g, '127.0.0.1:<port>')
  .replaceAll(srv.email, '<superuser>')
  .replace(/(?<![A-Za-z0-9_])[a-z0-9]{15}(?![A-Za-z0-9_])/g, (m) => {
    if (!ids.has(m)) ids.set(m, `<id${ids.size + 1}>`);
    return ids.get(m);
  });
const line = (label, value) => console.log(`${label}: ${mask(typeof value === 'string' ? value : JSON.stringify(value))}`);

async function api(method, path, body, token, raw) {
  const h = {};
  if (token) h.authorization = token;
  if (body !== undefined) h['content-type'] = 'application/json';
  const res = await fetch(srv.url + path, { method, headers: h, body: raw ?? (body === undefined ? undefined : JSON.stringify(body)) });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json };
}

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  await api('POST', '/api/collections/users/records', { email: 'u1@probe.test', password: 'Password-123', passwordConfirm: 'Password-123' }, su);
  const user = (await api('POST', '/api/collections/users/auth-with-password', { identity: 'u1@probe.test', password: 'Password-123' })).json.token;
  const imp = async (label, body, token = su) => {
    const r = await api('PUT', '/api/collections/import', body, token);
    line(label, `${r.status} ${JSON.stringify(r.json)}`);
    return r;
  };
  const raw = async (label, text) => {
    const r = await api('PUT', '/api/collections/import', {}, su, text);
    line(label, `${r.status} ${JSON.stringify(r.json)}`);
  };
  // One line per non-system collection: name, type, fields (name:type, system ones starred), rules and indexes.
  const summary = async (label) => {
    const list = (await api('GET', '/api/collections?perPage=200&sort=created', undefined, su)).json.items;
    line(label, list.filter((c) => !c.system).map((c) => `${c.name}(${c.type}) [${c.fields.map((f) => (f.system ? '*' : '') + f.name + ':' + f.type).join(' ')}] list=${c.listRule} view=${c.viewRule}` +
      (c.indexes.length ? ` idx=${JSON.stringify(c.indexes)}` : '') + (c.viewQuery ? ` q=${c.viewQuery}` : '')));
  };
  const view = async (label, name, pick = (c) => c) => {
    const r = await api('GET', `/api/collections/${name}`, undefined, su);
    line(label, `${r.status} ${JSON.stringify(r.status === 200 ? pick(r.json) : r.json)}`);
    return r.json;
  };

  // --- 1. access and the form ---------------------------------------------------------------------------------------
  await imp('guest', { collections: [{ name: 'x1' }] }, '');
  await imp('user', { collections: [{ name: 'x1' }] }, user);
  await imp('empty body', {});
  await imp('no collections', { collections: [] });
  await imp('null collections', { collections: null });
  await imp('collections not an array', { collections: 'x' });
  await imp('an item not an object', { collections: [1] });
  await imp('deleteMissing not a bool', { collections: [{ name: 'x1' }], deleteMissing: 'yes' });
  await raw('invalid JSON', '{"collections": [');
  await imp('the form names other case', { Collections: [{ name: 'x2' }] });
  await summary('collections after the form errors');

  // --- 2. new collections -------------------------------------------------------------------------------------------
  await imp('a new base collection', { collections: [{ name: 'a1', type: 'base', fields: [{ name: 'title', type: 'text', max: 20 }], listRule: '', indexes: ['CREATE INDEX idx_a1_title ON a1 (title)'] }] });
  await view('the new collection', 'a1', (c) => ({ ...c, id: c.id.startsWith('pbc_') ? 'pbc_<generated>' : c.id }));
  await imp('no type', { collections: [{ name: 'a2' }] });
  await imp('an explicit id', { collections: [{ id: 'abcdefghij12345', name: 'a3', type: 'base' }] });
  await view('the explicit id', 'a3', (c) => c.id);
  await imp('an auth collection with options', { collections: [{ name: 'members', type: 'auth', passwordAuth: { enabled: true, identityFields: ['email'] }, otp: { enabled: true, length: 6 }, authToken: { duration: 3600 } }] });
  await view('the auth collection', 'members', (c) => ({ fields: c.fields.map((f) => f.name), passwordAuth: c.passwordAuth, otp: c.otp, authToken: c.authToken, authRule: c.authRule, manageRule: c.manageRule }));
  await imp('a view before its source', { collections: [{ name: 'v1', type: 'view', viewQuery: 'select id, title from a5' }, { name: 'a5', type: 'base', fields: [{ name: 'title', type: 'text' }] }] });
  await view('the view', 'v1', (c) => ({ fields: c.fields.map((f) => f.name + ':' + f.type), viewQuery: c.viewQuery }));
  await imp('a relation to a collection in the same import', { collections: [
    { name: 'r2', type: 'base', fields: [{ name: 'link', type: 'relation', collectionId: 'rrrrrrrrrrrrrr1', maxSelect: 1 }] },
    { id: 'rrrrrrrrrrrrrr1', name: 'r1', type: 'base' },
  ] });
  await view('the relation', 'r2', (c) => c.fields.find((f) => f.name === 'link'));
  await summary('collections after the new ones');

  // --- 3. failures (nothing is kept) ---------------------------------------------------------------------------------
  await imp('an unknown type', { collections: [{ name: 'b1', type: 'nope' }] });
  await imp('a bad name', { collections: [{ name: 'b 2', type: 'base' }] });
  await imp('a bad rule', { collections: [{ name: 'b3', type: 'base', listRule: 'nope = 1' }] });
  await imp('an unknown field type', { collections: [{ name: 'b5', type: 'base', fields: [{ name: 'x', type: 'nope' }] }] });
  await imp('two errors', { collections: [{ name: 'b6', type: 'base', listRule: 'nope = 1', viewRule: 'nope2 = 1' }] });
  await imp('the same name twice', { collections: [{ name: 'b7', type: 'base' }, { name: 'b7', type: 'base' }] });
  await imp('a name taken by another collection', { collections: [{ name: 'A1', type: 'base' }] });
  await imp('a good one and a bad one', { collections: [{ name: 'b8', type: 'base' }, { name: 'b9', type: 'base', listRule: 'nope = 1' }] });
  await imp('a name that is a number', { collections: [{ name: 5 }] });
  await imp('fields not an array', { collections: [{ name: 'b10', fields: 'x' }] });
  await imp('a rule that is a number', { collections: [{ name: 'b11', listRule: 1 }] });
  await imp('a view with a bad query', { collections: [{ name: 'b12', type: 'view', viewQuery: 'select nope' }] });
  await summary('collections after the failures');
  // the import finds a name in any letter case; the routes below need the stored one (SmrutiBase's lookups compare
  // names exactly until TASKS B21)
  await imp('the name back in its letter case', { collections: [{ name: 'a1' }] });

  // --- 4. updates ---------------------------------------------------------------------------------------------------
  const a1 = (await api('GET', '/api/collections/a1', undefined, su)).json;
  await imp('rules by name', { collections: [{ name: 'a1', viewRule: '', listRule: null }] });
  await imp('a new field by id', { collections: [{ id: a1.id, name: 'a1', fields: [{ name: 'body', type: 'editor' }] }] });
  await view('fields after adding one', 'a1', (c) => c.fields.map((f) => `${f.name}:${f.type}:${f.id === a1.fields.find((x) => x.name === f.name)?.id ? 'same id' : 'new id'}`));
  await imp('an existing field by name with new options', { collections: [{ name: 'a1', fields: [{ name: 'title', type: 'text', max: 50 }] }] });
  await view('the field after its new options', 'a1', (c) => c.fields.filter((f) => f.name === 'title').map((f) => ({ id: f.id === a1.fields[1].id, max: f.max })));
  await imp('an existing field by name with another type', { collections: [{ name: 'a1', fields: [{ name: 'title', type: 'number' }] }] });
  await imp('auth options of an existing collection', { collections: [{ name: 'members', otp: { enabled: false }, authRule: 'verified = true' }] });
  await view('the auth collection after', 'members', (c) => ({ otp: c.otp, authRule: c.authRule, passwordAuth: c.passwordAuth }));
  await imp('a system collection rule', { collections: [{ name: 'users', listRule: '' }] });
  await view('users after', 'users', (c) => ({ listRule: c.listRule, fields: c.fields.map((f) => f.name) }));
  await imp('a system collection name', { collections: [{ name: 'users', id: '_pb_users_auth_' }, { id: 'pbc_3142635823', name: 'admins' }] });
  await imp('an update with a type mismatch', { collections: [{ name: 'a1', listRule: [] }] });
  await summary('collections after the updates');

  // --- 5. deleteMissing ---------------------------------------------------------------------------------------------
  await api('POST', '/api/collections/a5/records', { title: 'kept' }, su);
  await imp('deleteMissing keeps the listed ones', { collections: [{ name: 'a1', fields: [{ name: 'title', type: 'text' }] }, { name: 'a5', fields: [{ name: 'title', type: 'text' }] }, { name: 'v1' }, { name: 'users' }], deleteMissing: true });
  await summary('collections after deleteMissing');
  await view('a1 fields after deleteMissing', 'a1', (c) => c.fields.map((f) => `${f.name}:${f.type}:${f.max ?? ''}`));
  await view('v1 after deleteMissing', 'v1', (c) => ({ fields: c.fields.map((f) => f.name), viewQuery: c.viewQuery }));
  line('a5 records', (await api('GET', '/api/collections/a5/records', undefined, su)).json?.items?.map((r) => r.title));
  await view('users fields after deleteMissing', 'users', (c) => c.fields.map((f) => f.name));
  await view('a deleted collection', 'r1');

  // --- 6. the request log of the failed imports ---------------------------------------------------------------------
  await logsStored(srv.url, su);
  const logs = (await api('GET', '/api/logs?perPage=50&sort=created&filter=' + encodeURIComponent('data.url = "/api/collections/import" && data.status >= 400'), undefined, su)).json.items;
  line('request log', sortEntries(logs.map((l) => ({ status: l.data.status, details: typeof l.data.details === 'string' && l.data.details.startsWith('jsontext:') ? '<json syntax error>' : l.data.details }))));

  // --- 7. imports that drop a column (TASKS B13) ---------------------------------------------------------------------
  await imp('deleteMissing without the fields a view reads', { collections: [{ name: 'a5' }, { name: 'v1' }, { name: 'a1' }, { name: 'users' }], deleteMissing: true });
  await summary('collections after it');
  await imp('deleteMissing with an empty field list', { collections: [{ name: 'a1', fields: [] }, { name: 'users', fields: [] }], deleteMissing: true });
  await summary('collections after the empty field list');

  // --- 8. the field checks (TASKS B13) ------------------------------------------------------------------------------
  await imp('a field without a name', { collections: [{ name: 'b4', type: 'base', fields: [{ type: 'text' }] }] });
  await imp('a relation to a missing collection', { collections: [{ name: 'b13', fields: [{ name: 'link', type: 'relation', collectionId: 'missingmissing1' }] }] });
} finally {
  await srv.stop();
}
