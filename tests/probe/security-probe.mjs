// What PocketBase's $security gives a JS hook (B9 phase 2 step 4), one line per case, so the outputs of PocketBase and
// SmrutiBase can be compared with diff. Random values are printed by their length and alphabet only; encrypt's output
// is decrypted here with Node's AES-GCM, a ciphertext made here is decrypted by the server, and the JWTs the server
// makes are checked here with Node's HMAC. Objects are printed with sorted keys (Go's map order is random), and the
// last section prints the request log of the calls that panicked (the details up to the stack).
// Usage: node tests/probe/security-probe.mjs [pb|sb]
import { createCipheriv, createDecipheriv, createHmac } from 'node:crypto';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

// The cases run inside the route: a handler can't see the file's top-level variables (each runs from its own source).
const hooks = String.raw`
routerAdd("POST", "/sec", (e) => {
  const body = e.requestInfo().body
  const a = body.args || []
  const sorted = (v) => {
    if (Array.isArray(v)) return v.map(sorted)
    if (v && typeof v === "object") {
      const out = {}
      for (const k of Object.keys(v).sort()) out[k] = sorted(v[k])
      return out
    }
    return v
  }
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
    let s
    try { s = JSON.stringify(sorted(v)) } catch (err) { s = "(stringify: " + err + ")" }
    return typeof v + (Array.isArray(v) ? " array" : "") + " " + s
  }
  const run = (fn) => { try { return { value: show(fn()) } } catch (err) { return { error: String(err) } } }
  // a random string: its length, whether every character is in the allowed set, and its characters when only one
  // is possible
  const randomInfo = (s, allowed) => {
    if (typeof s !== "string") return s
    const chars = Array.from(s)
    const ok = chars.every((c) => allowed.includes(c))
    const distinct = chars.filter((c, i) => chars.indexOf(c) === i)
    return s.length + " " + ok + (distinct.length === 1 && allowed.length === 1 ? " " + distinct[0].codePointAt(0) : "")
  }
  const alnum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
  const alphabetOf = (x) => (x === undefined || x === null ? "" : String(x)) + "�"
  const claimsInfo = (c) => {
    const t = {}
    for (const k of Object.keys(c).sort()) t[k] = Array.isArray(c[k]) ? "array" : c[k] === null ? "null" : typeof c[k]
    return JSON.stringify(sorted(c)) + " types " + JSON.stringify(t)
  }
  const custom = [
    () => $security.encrypt(new Uint8Array([104, 105]), "abcdefghijklmnopqrstuvwxyz012345").length,
    () => $security.encrypt({ length: 2, 0: 104, 1: 105 }, "abcdefghijklmnopqrstuvwxyz012345").length,
    () => $security.encrypt(true, "abcdefghijklmnopqrstuvwxyz012345"),
    () => $security.encrypt({}, "abcdefghijklmnopqrstuvwxyz012345"),
    () => $security.encrypt(() => 1, "abcdefghijklmnopqrstuvwxyz012345"),
    () => $security.createJWT({ f: () => 1 }, "secret", 60),
    () => $security.createJWT({ n: NaN }, "secret", 60),
    () => $security.createJWT({ n: Infinity }, "secret", 60),
    () => $security.createJWT({ n: -Infinity }, "secret", 60),
    () => $security.createJWT({ u: undefined, z: -0 }, "secret", 60),
    () => $security.createJWT({ d: new Date(Date.UTC(2026, 0, 2, 3, 4, 5, 678)) }, "secret", 60),
    () => $security.createJWT(5, "secret", 60),
    () => $security.createJWT(true, "secret", 60),
    () => $security.randomString(NaN),
    () => $security.randomString(Infinity),
    () => $security.randomStringByRegex("[a-c]{2}", 0, 1).length,
    () => $security.randomStringByRegex("[a-c]{2}", -1).length,
    () => [typeof $security.parseJWT, $security.parseJWT.name, $security.parseJWT.length, $security.randomStringByRegex.length].join(" "),
    () => { const c = $security.parseUnverifiedJWT(body.token); return [Array.isArray(c.arr), typeof c.obj, c instanceof Object, Object.keys(c).length].join(" ") },
  ]
  const cases = {
    keys: () => Object.keys($security).join(","),
    types: () => Object.keys($security).map((k) => k + ":" + typeof $security[k] + ":" + $security[k].length).join(","),
    randomString: () => randomInfo($security.randomString(...a), alnum),
    randomStringWithAlphabet: () => randomInfo($security.randomStringWithAlphabet(...a), alphabetOf(a[1])),
    randomStringByRegex: () => {
      const s = $security.randomStringByRegex(...a)
      if (typeof s !== "string") return s
      return (body.fixed ? s.length + " " : "") + new RegExp("^(?:" + body.check + ")$", "u").test(s)
    },
    pseudorandomString: () => randomInfo($security.pseudorandomString(...a), alnum),
    pseudorandomStringWithAlphabet: () => randomInfo($security.pseudorandomStringWithAlphabet(...a), alphabetOf(a[1])),
    encrypt: () => $security.encrypt(...a),
    decrypt: () => $security.decrypt(...a),
    decryptInfo: () => { const b = $security.decrypt(...a); return [typeof b, b.length, Array.from(b).map((c) => c.codePointAt(0)).join("/")].join(" ") },
    hs256: () => $security.hs256(...a),
    hs512: () => $security.hs512(...a),
    md5: () => $security.md5(...a),
    sha256: () => $security.sha256(...a),
    sha512: () => $security.sha512(...a),
    equal: () => $security.equal(...a),
    createJWT: () => $security.createJWT(...a),
    parseUnverifiedJWT: () => claimsInfo($security.parseUnverifiedJWT(...a)),
    parseJWT: () => claimsInfo($security.parseJWT(...a)),
    // the nesting depth of the claim "deep" (printing 10,000 nested arrays would make a very long line)
    depth: () => { let v = $security.parseUnverifiedJWT(...a).deep, d = 0; while (Array.isArray(v)) { d++; v = v[0] } return d },
    custom: () => custom[body.index](),
  }
  return e.json(200, run(cases[body.name]))
})
`;

const dir = mkdtempSync(join(tmpdir(), `security-probe-${kind}-`));
writeFileSync(join(dir, 'security.pb.js'), hooks);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
const call = async (name, args, extra = {}) => {
  const res = await fetch(server.url + '/sec', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ name, args, ...extra }) });
  const text = await res.text();
  let out;
  try { out = JSON.parse(text); } catch { out = text; }
  return { status: res.status, out };
};
const line = (label, r) => console.log(`${label} -> ${r.status} ${typeof r.out === 'object' ? (r.out.error !== undefined ? 'error ' + JSON.stringify(r.out.error) : r.out.value ?? JSON.stringify(r.out)) : JSON.stringify(r.out)}`);
const fmt = (x) => (x === key32 ? 'key32' : JSON.stringify(x) ?? 'undefined');
const p = async (name, args, extra) => line(`${name}(${args.map(fmt).join(', ')})`, await call(name, args, extra));
const valueOf = (r) => (typeof r.out?.value === 'string' && r.out.value.startsWith('string ') ? JSON.parse(r.out.value.slice(7)) : null);

const key32 = 'abcdefghijklmnopqrstuvwxyz012345';
const b64url = (b) => Buffer.from(b).toString('base64url');
const seg = (v) => b64url(typeof v === 'string' ? v : JSON.stringify(v));
const sign = (alg, input, key) => (alg === 'none' ? '' : createHmac({ HS256: 'sha256', HS384: 'sha384', HS512: 'sha512' }[alg], key).update(input).digest('base64url'));
// a token from raw header and payload texts (or values, written as JSON), signed with HMAC
const rawJwt = (alg, header, payload, key = 'secret') => {
  const input = `${seg(header)}.${seg(payload)}`;
  return `${input}.${sign(alg, input, key)}`;
};
const hsJwt = (alg, header, payload, key) => rawJwt(alg, header ?? { alg, typ: 'JWT' }, payload, key);
const now = () => Math.floor(Date.now() / 1000);
// fixed times for the tokens made here, so their lines don't change from run to run
const FUTURE = 4102444800; // 2100-01-01
const PAST = 1000000000; // 2001-09-09
// The second in which the server made a token: it is asked again when the clock went on to the next one meanwhile.
let second = now();
const inOneSecond = async (ask) => {
  for (;;) {
    second = now();
    const answer = await ask();
    if (now() === second) return answer;
  }
};
// an exp the server set from the current time, as an offset from that second, so the line doesn't change from run to run
// (values far from now, such as an exp given in the payload, are printed as they are)
const maskExp = (text) => text.replace(/"exp":(-?\d+)/g, (m, v) => (Math.abs(Number(v) - second) > 1e8 ? m : `"exp":now${Number(v) - second >= 0 ? '+' : ''}${Number(v) - second}`));

try {
  await p('keys', []);
  await p('types', []);
  for (let i = 17; i < 18; i++) line(`custom ${i}`, await call('custom', [], { index: i }));

  // Random strings: length and alphabet only.
  for (const args of [[0], [1], [16], [100], [-1], [1.5], ['5'], [null], [], [true], ['x']]) await p('randomString', args);
  for (const i of [13, 14]) line(`custom ${i}`, await call('custom', [], { index: i }));
  for (const args of [[10, 'ab'], [5, ''], [0, ''], [1, 'é'], [6, 'xyz'], [0, 'ab'], [-1, 'ab'], [3, 5], [3, [1, 2]], [3], [2, null]]) await p('randomStringWithAlphabet', args);
  for (const [pattern, check, fixed, flags] of [
    ['[a-c]{5}', '[a-c]{5}', true], ['\\d{3}', '[0-9]{3}', true], ['x+y*', 'x+y*'], ['(a|bb)', 'a|bb'], ['.{3}', '[A-Za-z0-9]{3}', true],
    ['[^a]', '[^a]'], ['\\x{10000}', '\\u{10000}', true], ['(', ''], ['a{1001}', ''], ['(?i)ab', 'ab', true], ['', ''], ['^\\w$', '\\w'],
    ['\\b', ''], ['a{2,}', 'a{2,6}'], ['[a-z]{2}', '[a-z]{2}', true, 0], ['\\d', '', false, 0], ['(?i)a', '', false, 0],
    ['\\pL', '', false, 0], ['a.b', 'a[A-Za-z0-9]b', true, 0], ['[[:digit:]]{2}', '[0-9]{2}', true],
  ]) {
    await p('randomStringByRegex', flags === undefined ? [pattern] : [pattern, flags], { check, fixed });
  }
  for (const i of [15, 16]) line(`custom ${i}`, await call('custom', [], { index: i }));
  for (const args of [[8], [0], [-2], ['3']]) await p('pseudorandomString', args);
  for (const args of [[8, 'xy'], [4, ''], [0, ''], [4, '0'], [1, 'é']]) await p('pseudorandomStringWithAlphabet', args);

  // encrypt: the server's output decrypted here (nonce 12 bytes, then the ciphertext and the 16-byte tag, std base64).
  const nodeOpen = (c, key) => {
    const raw = Buffer.from(c, 'base64');
    const k = Buffer.from(key);
    const d = createDecipheriv(`aes-${k.length * 8}-gcm`, k, raw.subarray(0, 12));
    d.setAuthTag(raw.subarray(raw.length - 16));
    return Buffer.concat([d.update(raw.subarray(12, raw.length - 16)), d.final()]).toString('hex');
  };
  for (const [data, key] of [['hello', key32], ['', key32], ['स्मृति', key32], [[104, 105], key32], [[256, -1, 1.7, '65', null, true], key32], [null, key32], [undefined, key32],
    ['hello', 'abcdefghijklmnop'], ['hello', 'abcdefghijklmnopqrstuvwx'], ['hello', 'é'.repeat(8)], ['hello', 'é'.repeat(16)], ['x'.repeat(100), key32]]) {
    const r = await call('encrypt', data === undefined ? [] : [data, key]);
    const c = valueOf(r);
    let node = 'n/a';
    if (c !== null) {
      try { node = nodeOpen(c, data === undefined ? '' : key); } catch (err) { node = 'node failed: ' + err.message; }
    }
    console.log(`encrypt(${fmt(data)}, ${fmt(key)}) -> ${r.status} ${c !== null ? `base64 of ${Buffer.from(c, 'base64').length} bytes, std alphabet ${/^[A-Za-z0-9+/]*={0,2}$/.test(c)}, Node decrypts ${node}` : JSON.stringify(r.out)}`);
  }
  for (const args of [['hello', 'short'], ['hello', ''], ['hello', key32 + 'x'], ['hello', 5], [5, key32], ['hello'], [{ a: 1 }, key32]]) await p('encrypt', args);
  for (let i = 0; i < 5; i++) line(`custom ${i}`, await call('custom', [], { index: i }));

  // decrypt: a ciphertext made here with Node (a fixed nonce, so the same text each run).
  const nodeSeal = (data, key = key32) => {
    const iv = Buffer.from('0123456789ab');
    const k = Buffer.from(key);
    const cph = createCipheriv(`aes-${k.length * 8}-gcm`, k, iv);
    const ct = Buffer.concat([cph.update(Buffer.from(data)), cph.final()]);
    return Buffer.concat([iv, ct, cph.getAuthTag()]).toString('base64');
  };
  const good = nodeSeal('from node');
  line('decrypt(node "from node", key32)', await call('decrypt', [good, key32]));
  line('decryptInfo(node "", key32)', await call('decryptInfo', [nodeSeal(''), key32]));
  line('decryptInfo(node "स्मृति", key32)', await call('decryptInfo', [nodeSeal('स्मृति'), key32]));
  line('decryptInfo(node bytes c3 41 ff ed a0 80 f0 9f 98, key32)', await call('decryptInfo', [nodeSeal(Buffer.from('c341ffeda080f09f98', 'hex')), key32]));
  line('decrypt(node aes-128, 16-byte key)', await call('decrypt', [nodeSeal('k16', 'abcdefghijklmnop'), 'abcdefghijklmnop']));
  line('decrypt(node aes-192, 24-byte key)', await call('decrypt', [nodeSeal('k24', 'abcdefghijklmnopqrstuvwx'), 'abcdefghijklmnopqrstuvwx']));
  line('decrypt(node, 1000 bytes)', await call('decryptInfo', [nodeSeal('y'.repeat(1000)), key32]));
  line('decrypt(node, wrong key)', await call('decrypt', [good, 'ABCDEFGHIJKLMNOPQRSTUVWXYZ012345']));
  line('decrypt(node, short key)', await call('decrypt', [good, 'short']));
  line('decrypt(node, no key)', await call('decrypt', [good]));
  const tampered = Buffer.from(good, 'base64'); tampered[14] ^= 1;
  line('decrypt(tampered, key32)', await call('decrypt', [tampered.toString('base64'), key32]));
  const tamperedTag = Buffer.from(good, 'base64'); tamperedTag[tamperedTag.length - 1] ^= 1;
  line('decrypt(tampered tag, key32)', await call('decrypt', [tamperedTag.toString('base64'), key32]));
  line('decrypt(url-safe base64, key32)', await call('decrypt', [Buffer.from(good, 'base64').toString('base64url'), key32]));
  line('decrypt(with newlines, key32)', await call('decrypt', [good.slice(0, 8) + '\r\n' + good.slice(8, 20) + '\n' + good.slice(20), key32]));
  line('decrypt(without padding, key32)', await call('decrypt', [good.replace(/=+$/, ''), key32]));
  for (const c of ['', 'not base64!', 'A', 'AA', 'AA==', 'AAAA', 'AAAAA', 'AAAA====', 'AA=A', 'AAA=AAAA', 'AA==\n', '\n', 'AAAAAAAAAAAAAAAA', Buffer.alloc(27).toString('base64'), Buffer.alloc(28).toString('base64'), 'AAAAAAAAAAAAAAAAAAAAAAéAAAAAAAAAAAAAAAAAAA']) {
    line(`decrypt(${JSON.stringify(c)}, key32)`, await call('decrypt', [c, key32]));
  }
  line('decrypt(null, key32)', await call('decrypt', [null, key32]));
  line('decrypt(5, key32)', await call('decrypt', [5, key32]));

  // Hashes and comparisons.
  for (const name of ['hs256', 'hs512']) {
    for (const args of [['text', 'secret'], ['', ''], ['स्मृति', 'कुंजी'], [123, 'secret'], ['text'], [null, null], ['text', 'k'.repeat(200)], [{ a: 1 }, [1, 2]]]) await p(name, args);
  }
  for (const name of ['md5', 'sha256', 'sha512']) for (const args of [['text'], [''], ['स्मृति'], [42], [null], [], [true], ['z'.repeat(300)]]) await p(name, args);
  for (const args of [['a', 'a'], ['a', 'b'], ['', ''], ['abc', 'abcd'], [1, '1'], ['a'], [null, ''], ['é', 'é']]) await p('equal', args);

  // JWTs made by the server, checked here: the raw header and payload (exp as an offset from now).
  for (const args of [
    [{ a: 1, b: 'x', c: [1, 2], d: { e: true } }, 'secret', 60], [{}, 'secret', 0], [{ exp: 5 }, 'secret', 60], [{ a: 1 }, '', 60],
    [{ a: 1 }, 'secret', -10], [{ a: 1.5 }, 'secret', 1.5], [null, 'secret', 60], ['x', 'secret', 60], [{ a: 1 }, 'secret'], [{ a: 1 }, 'secret', '30'],
    [[1, 2], 'secret', 60], [{ z: 1, a: 2, M: 3, é: 4, _: 5 }, 'secret', 60], [{ html: '<a href="x">&</a>', ls: '  ', ctl: '\u0001\b\f\n\r\t', q: '"\\' }, 'secret', 60],
    [{ big: 12345678901, e21: 1e21, small: 1e-7, f: 0.1, neg: -2.5, max: Number.MAX_SAFE_INTEGER, huge: 1.7976931348623157e308 }, 'secret', 60], [{ n: null, nested: { b: [{ y: 1, x: 2 }] } }, 'secret', 60],
  ]) {
    const r = await inOneSecond(() => call('createJWT', args));
    const t = valueOf(r);
    let info = JSON.stringify(r.out);
    if (t !== null) {
      const [h, pl, sig] = t.split('.');
      const want = createHmac('sha256', args[1] === null || args[1] === undefined ? '' : String(args[1])).update(`${h}.${pl}`).digest('base64url');
      info = `header ${Buffer.from(h, 'base64url').toString()} payload ${maskExp(Buffer.from(pl, 'base64url').toString())} signature ${sig === want ? 'valid' : 'INVALID'}`;
    }
    console.log(`createJWT(${args.map((x) => JSON.stringify(x)).join(', ')}) -> ${r.status} ${info}`);
  }
  for (let i = 5; i < 13; i++) {
    const r = await inOneSecond(() => call('custom', [], { index: i }));
    const t = valueOf(r);
    console.log(`custom ${i} -> ${r.status} ${t !== null ? `payload ${maskExp(Buffer.from(t.split('.')[1], 'base64url').toString())}` : JSON.stringify(r.out)}`);
  }

  // JWTs made here, read by the server.
  const fresh = { sub: 'u1', n: 7, f: 1.25, big: 12345678901, s: 'x', arr: [1, 'a'], obj: { k: null }, exp: FUTURE };
  const freshText = (extra = '') => `{"sub":"u1","n":7,"exp":${FUTURE}${extra}}`;
  const tokens = {
    'HS256 valid': hsJwt('HS256', null, fresh, 'secret'),
    'HS384 valid': hsJwt('HS384', null, fresh, 'secret'),
    'HS512 valid': hsJwt('HS512', null, fresh, 'secret'),
    'HS256 expired': hsJwt('HS256', null, { ...fresh, exp: PAST }, 'secret'),
    'HS256 no exp': hsJwt('HS256', null, { a: 1 }, 'secret'),
    'HS256 exp 0': hsJwt('HS256', null, { a: 1, exp: 0 }, 'secret'),
    'HS256 exp null': hsJwt('HS256', null, { a: 1, exp: null }, 'secret'),
    'HS256 exp 1.5': hsJwt('HS256', null, { a: 1, exp: 1.5 }, 'secret'),
    'HS256 nbf in the future': hsJwt('HS256', null, { ...fresh, nbf: FUTURE }, 'secret'),
    'HS256 iat in the future': hsJwt('HS256', null, { ...fresh, iat: FUTURE }, 'secret'),
    'HS256 expired, nbf and iat in the future': hsJwt('HS256', null, { exp: PAST, nbf: FUTURE, iat: FUTURE }, 'secret'),
    'HS256 exp as a string': hsJwt('HS256', null, { ...fresh, exp: String(FUTURE) }, 'secret'),
    'HS256 exp a string, nbf an object': hsJwt('HS256', null, { exp: 'x', nbf: {}, iat: true }, 'secret'),
    'alg none': hsJwt('none', null, fresh, ''),
    'RS256 header': hsJwt('HS256', { alg: 'RS256', typ: 'JWT' }, fresh, 'secret'),
    'alg XYZ': hsJwt('HS256', { alg: 'XYZ' }, fresh, 'secret'),
    'alg 5': hsJwt('HS256', { alg: 5 }, fresh, 'secret'),
    'no alg': hsJwt('HS256', { typ: 'JWT' }, fresh, 'secret'),
    'no typ': hsJwt('HS256', { alg: 'HS256' }, fresh, 'secret'),
    'payload an array': hsJwt('HS256', null, [1, 2], 'secret'),
    'payload a string': rawJwt('HS256', { alg: 'HS256' }, '"x"'),
    'payload a number': rawJwt('HS256', { alg: 'HS256' }, '5'),
    'payload true': rawJwt('HS256', { alg: 'HS256' }, 'true'),
    'payload null': rawJwt('HS256', { alg: 'HS256' }, 'null'),
    'payload {': rawJwt('HS256', { alg: 'HS256' }, '{'),
    'payload empty': rawJwt('HS256', { alg: 'HS256' }, ''),
    'payload nope': rawJwt('HS256', { alg: 'HS256' }, 'nope'),
    'payload trailing': rawJwt('HS256', { alg: 'HS256' }, '{"a":1} x'),
    'payload two values': rawJwt('HS256', { alg: 'HS256' }, '{"a":1}{"b":2}'),
    'payload bad key': rawJwt('HS256', { alg: 'HS256' }, '{a:1}'),
    'payload bad colon': rawJwt('HS256', { alg: 'HS256' }, '{"a" 1}'),
    'payload bad comma': rawJwt('HS256', { alg: 'HS256' }, '{"a":1 "b":2}'),
    'payload bad array': rawJwt('HS256', { alg: 'HS256' }, '{"a":[1 2]}'),
    'payload bad number': rawJwt('HS256', { alg: 'HS256' }, '{"a":01}'),
    'payload bad decimal': rawJwt('HS256', { alg: 'HS256' }, '{"a":1.}'),
    'payload bad exponent': rawJwt('HS256', { alg: 'HS256' }, '{"a":1e}'),
    'payload bad literal': rawJwt('HS256', { alg: 'HS256' }, '{"a":tru}'),
    'payload bad escape': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\x"}'),
    'payload bad unicode escape': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\u12G4"}'),
    'payload control character': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\u0001"}'),
    'payload trailing comma': rawJwt('HS256', { alg: 'HS256' }, '{"a":1,}'),
    'payload big number': rawJwt('HS256', { alg: 'HS256' }, freshText(',"b":1e400,"c":1e400')),
    'payload numbers': rawJwt('HS256', { alg: 'HS256' }, freshText(',"i":-0,"e":1E2,"m":123456789012345678901234567890,"t":0.30000000000000004')),
    'payload duplicate keys': rawJwt('HS256', { alg: 'HS256' }, freshText(',"d":1,"d":2')),
    'payload escapes': rawJwt('HS256', { alg: 'HS256' }, freshText(',"s":"\\u00e9\\ud83d\\ude00\\ud800x\\/\\b","t":"tab\\there"')),
    'payload deep': rawJwt('HS256', { alg: 'HS256' }, freshText(`,"deep":${'['.repeat(10001)}${']'.repeat(10001)}`)),
    'payload whitespace': rawJwt('HS256', { alg: 'HS256' }, ` \t\n{"a" : [ 1 , 2 ] ,"exp":${FUTURE}}\r\n `),
    'header null': rawJwt('HS256', 'null', fresh),
    'header an array': rawJwt('HS256', '[1]', fresh),
    'header bad': rawJwt('HS256', '{"alg":"HS256"', fresh),
    'header big number': rawJwt('HS256', '{"alg":"HS256","x":1e400}', fresh),
    'header repeated alg': rawJwt('HS256', '{"alg":"none","alg":"HS256"}', fresh),
    'payload nested big number': rawJwt('HS256', { alg: 'HS256' }, '{"a":[1,{"b/c~":[1e400]}]}'),
    'payload big number in an object': rawJwt('HS256', { alg: 'HS256' }, '{"o":{"k.1":-1e400},"p":1e999}'),
    'payload big number, then a bad value': rawJwt('HS256', { alg: 'HS256' }, '{"a":1e400,"b":x}'),
    'payload non-ASCII character': rawJwt('HS256', { alg: 'HS256' }, '{"a":é}'),
    'payload non-ASCII after a value': rawJwt('HS256', { alg: 'HS256' }, '{"a":1 “}'),
    'payload escaped newline': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\\n"}'),
    'payload escaped space': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\ "}'),
    'payload escaped backtick': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\`"}'),
    'payload escaped é': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\é"}'),
    'payload short unicode escape': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\u1"}'),
    'payload cut unicode escape': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\u12'),
    'payload cut escape': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\\'),
    'payload minus': rawJwt('HS256', { alg: 'HS256' }, '{"a":-}'),
    'payload minus at the end': rawJwt('HS256', { alg: 'HS256' }, '{"a":-'),
    'payload exponent sign': rawJwt('HS256', { alg: 'HS256' }, '{"a":1e+}'),
    'payload leading dot': rawJwt('HS256', { alg: 'HS256' }, '{"a":.5}'),
    'payload raw tab': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\t"}'),
    'payload raw newline': rawJwt('HS256', { alg: 'HS256' }, '{"a":"\n"}'),
    'payload raw DEL': rawJwt('HS256', { alg: 'HS256' }, freshText(',"del":"a\u007fb"')),
    'payload leading comma': rawJwt('HS256', { alg: 'HS256' }, ',{}'),
    'payload leading colon': rawJwt('HS256', { alg: 'HS256' }, ' :'),
    'payload close bracket': rawJwt('HS256', { alg: 'HS256' }, ']'),
    'payload array closed by }': rawJwt('HS256', { alg: 'HS256' }, '{"a":[1}'),
    'payload object closed by ]': rawJwt('HS256', { alg: 'HS256' }, '{"a":{"b":1]}'),
    'payload array trailing comma': rawJwt('HS256', { alg: 'HS256' }, '{"a":[1,]}'),
    'payload nul': rawJwt('HS256', { alg: 'HS256' }, '{"a":nul}'),
    'payload nux': rawJwt('HS256', { alg: 'HS256' }, '{"a":nux}'),
    'payload fals': rawJwt('HS256', { alg: 'HS256' }, '{"a":falsy}'),
    'payload nullx': rawJwt('HS256', { alg: 'HS256' }, '{"a":nullx}'),
    'payload empty name': rawJwt('HS256', { alg: 'HS256' }, freshText(',"":1')),
    'payload broken surrogate pair': rawJwt('HS256', { alg: 'HS256' }, freshText(',"s":"\\ud800\\u0041\\udc00\\udc00\\ud83d"')),
    'payload whitespace only': rawJwt('HS256', { alg: 'HS256' }, ' \n '),
    'payload object in an array': rawJwt('HS256', { alg: 'HS256' }, '[{"a":1}]'),
  };
  // bytes that aren't valid UTF-8 where a value, an escape or a name starts
  const hex = (h) => Buffer.from(h, 'hex');
  const rawBytesJwt = (...parts) => {
    const input = `${b64url('{"alg":"HS256"}')}.${b64url(Buffer.concat(parts.map((x) => (Buffer.isBuffer(x) ? x : Buffer.from(x)))))}`;
    return `${input}.${sign('HS256', input, 'secret')}`;
  };
  tokens['payload invalid byte as a value'] = rawBytesJwt('{"a":', hex('ff'), '}');
  tokens['payload invalid byte after a value'] = rawBytesJwt('{"a":1', hex('c3'), '}');
  tokens['payload invalid byte after an escape'] = rawBytesJwt('{"a":"\\', hex('e2'), '"}');
  tokens['payload invalid byte as a name'] = rawBytesJwt('{', hex('80'), ':1}');
  tokens['payload cut UTF-8 at the end'] = rawBytesJwt('{"a":"x', hex('e282'));
  // invalid UTF-8 inside a JSON string (the bytes as they are, not escaped)
  const badUtf8 = Buffer.concat([Buffer.from(`{"exp":${FUTURE},"s":"a`), Buffer.from('ff', 'hex'), Buffer.from('b"}')]);
  tokens['payload invalid UTF-8'] = (() => { const input = `${b64url('{"alg":"HS256"}')}.${b64url(badUtf8)}`; return `${input}.${sign('HS256', input, 'secret')}`; })();
  for (const [label, t] of Object.entries(tokens)) {
    line(`parseUnverifiedJWT(${label})`, await call('parseUnverifiedJWT', [t]));
    line(`parseJWT(${label}, "secret")`, await call('parseJWT', [t, 'secret']));
  }
  line('parseJWT(HS256 valid, "wrong")', await call('parseJWT', [tokens['HS256 valid'], 'wrong']));
  line('parseJWT(HS256 valid, "")', await call('parseJWT', [tokens['HS256 valid'], '']));
  line('parseJWT(HS256 valid, null)', await call('parseJWT', [tokens['HS256 valid'], null]));
  line('custom 18', await call('custom', [], { index: 18, token: tokens['HS256 valid'] }));
  // the nesting limit: 10,000 levels with the claims object, then one more
  for (const n of [9999, 10000]) {
    line(`depth(object and ${n} arrays)`, await call('depth', [rawJwt('HS256', { alg: 'HS256' }, freshText(`,"deep":${'['.repeat(n)}${']'.repeat(n)}`))]));
  }
  const valid = tokens['HS256 valid'];
  for (const [label, t] of [
    ['""', ''], ['"abc"', 'abc'], ['"a.b"', 'a.b'], ['"a.b.c"', 'a.b.c'], ['"a.b.c.d"', 'a.b.c.d'], ['"..""', '..'], ['valid+x', `${valid}x`],
    ['valid+!', `${valid}!`], ['valid with padding', `${valid}=`], ['valid sig cut', valid.slice(0, -1)], ['header with !', `!${valid}`],
    ['payload with =', valid.replace('.', '.=')], ['payload with !', valid.replace('.', '.!')], ['std base64 header', valid.replace(/^[^.]*/, Buffer.from('{"alg":"HS256"}').toString('base64'))],
  ]) {
    line(`parseUnverifiedJWT(${label})`, await call('parseUnverifiedJWT', [t]));
    line(`parseJWT(${label}, "secret")`, await call('parseJWT', [t, 'secret']));
  }
  line('parseJWT(null, "secret")', await call('parseJWT', [null, 'secret']));
  line('parseUnverifiedJWT()', await call('parseUnverifiedJWT', []));
  line('parseUnverifiedJWT(5)', await call('parseUnverifiedJWT', [5]));

  // The request log of the calls that ended in a 500 (a Go panic): the error and the details up to the stack.
  const su = new PocketBase(server.url);
  await su.collection('_superusers').authWithPassword(server.email, server.password);
  await logsStored(server.url, su.authStore.token);
  const logs = (await su.logs.getList(1, 200, { filter: 'data.status = 500', sort: 'created' })).items;
  console.log(`request log: ${logs.length} entries with status 500`);
  for (const l of logs) {
    const details = String(l.data.details ?? '').replace(/^(\[PANIC RECOVER\] [\s\S]*?) (?:goroutine \d+ \[|\s*at )[\s\S]*$/, '$1 <stack>');
    console.log(`  ${l.level} ${l.message} | error ${JSON.stringify(l.data.error)} | details ${JSON.stringify(details)}`);
  }
} finally {
  await server.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
