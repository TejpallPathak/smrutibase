// The system collections (superusers, MFAs, OTPs, sign-in origins, linked accounts) and what may be changed in them, by
// every kind of visitor: their records, their rules and fields, and truncating, deleting and renaming collections.
import { makeApp, sorted, unordered } from '../lib.mjs';
import { filter } from '../grammar.mjs';

export async function prepare(p, r) {
  await makeApp(p, r);
  const x = await p.send({ path: '/api/collections/_superusers/records', as: 'su' });
  p.own = { pb: JSON.parse(x.pb.text).items[0].id, sb: JSON.parse(x.sb.text).items[0].id };
}
const system = ['_superusers', '_mfas', '_otps', '_authOrigins', '_externalAuths'];
export async function step(p, r) {
  const c = r.pick(system), as = r.pick(['su', 'su', 'su', 'ann', 'bob', undefined]), id = r.id(), base = `/api/collections/${c}/records`;
  const u = r.pick(p.users), ref = r.of([8, () => ({ collectionRef: '_pb_users_auth_', recordRef: u.id })], [1, { collectionRef: 'fuzzdocs0000001', recordRef: p.docs[0] }], [1, { collectionRef: 'nope', recordRef: 'nope' }], [1, {}]);
  const body = {
    _superusers: () => ({ email: r.pick([`${id}@example.test`, 'x', '']), password: r.pick(['long-enough-1', 'short', '']), passwordConfirm: r.pick(['long-enough-1', 'short', 'other']), ...(r.chance(0.2) && { emailVisibility: r.chance(0.5), verified: r.chance(0.5) }), ...(r.chance(0.2) && { tokenKey: r.pick(['x', 'k'.repeat(40)]) }) }),
    _mfas: () => ({ ...ref, method: r.pick(['password', 'otp', '', 5]) }), _otps: () => ({ ...ref, password: r.pick(['123456', '', 5]), sentTo: 'x@example.test' }), _authOrigins: () => ({ ...ref, fingerprint: r.pick(['a', 'b', '']) }),
    _externalAuths: () => ({ ...ref, provider: r.pick(['google', 'github', 'nope', '']), providerId: r.pick(['1', '2', '']) }),
  }[c]();
  p.made ??= []; const known = r.pick([...p.made.slice(-6), 'nope']);
  const act = r.pick(['list', 'list', 'create', 'create', 'create', 'view', 'update', 'delete', 'collection', 'patch', 'truncate', 'drop', 'signin']);
  const send = (request, note, normal = sorted) => p.send({ as, ...request }, { note: `${note ?? act} as ${as}: ${request.method ?? 'GET'} ${request.path} ${JSON.stringify(request.body)}`, normal });
  switch (act) {
    case 'list': await send({ path: `${base}?sort=id&perPage=200${r.chance(0.5) ? '&filter=' + encodeURIComponent(r.pick(["recordRef = @request.auth.id", "id != ''", "collectionRef ~ 'users'", "email ~ 'example'", "password != ''", "created > '2024-01-01'", filter(r)])) : ''}${r.pick(['', '&expand=recordRef', '&fields=id'])}` }, act, (t) => unordered(sorted(t))); break;
    case 'create': { const x = await send({ method: 'POST', path: base, body: { id, ...body } }); if (x.pb.status === 200 && x.sb.status === 200) { p.made.push(id); p.fixed.add(id); } break; }
    case 'view': await send({ path: `${base}/${known}` }); break;
    case 'update': await send({ method: 'PATCH', path: `${base}/${known}`, body }); break;
    case 'delete': await send({ method: 'DELETE', path: `${base}/${known}` }); break;
    case 'collection': await send({ path: `/api/collections/${c}` }); break;
    case 'patch': {
      const stored = JSON.parse((await p.send({ path: `/api/collections/${c}`, as: 'su' }, { check: false })).pb.text), fields = stored.fields;
      await send({ method: 'PATCH', path: `/api/collections/${c}`, body: r.of([2, { listRule: r.pick(['', null, "id != ''"]) }], [1, { name: r.pick(['renamed', c]) }], [1, { system: false }], [1, () => ({ fields: fields.slice(1) })], [1, () => ({ fields: [...fields, { name: `extra${r.int(3)}`, type: 'text' }] })], [1, () => ({ fields: fields.map((f, i) => (i === 1 ? { ...f, name: 'other' } : f)) })], [1, { indexes: [] }], [1, { type: 'base' }], [1, { manageRule: '' }], [1, { authRule: r.pick(['', null, 'verified = true']) }], [1, { passwordAuth: { enabled: false } }], [1, { otp: { enabled: true } }]) });
      if (as === 'su' && r.chance(0.8)) await p.send({ method: 'PATCH', path: `/api/collections/${c}`, as: 'su', body: { fields, passwordAuth: { enabled: true, identityFields: ['email'] }, otp: { enabled: false } } }, { check: false });
      break;
    }
    case 'truncate': if (c !== '_superusers' || as !== 'su') await send({ method: 'DELETE', path: `/api/collections/${c}/truncate` }); break;
    case 'drop': await send({ method: 'DELETE', path: `/api/collections/${c}` }); break;
    default: await send({ method: 'POST', path: `/api/collections/${r.pick(system)}/auth-with-password`, body: { identity: r.pick([p.users[0].email, 'x']), password: 'long-enough-1' } });
  }
}
