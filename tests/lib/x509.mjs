// Small certificates for tests: Node can read them but not make them. ECDSA P-256 keys, written as DER by hand.
import { createPublicKey, generateKeyPairSync, randomBytes, sign } from 'node:crypto';

const der = (tag, ...parts) => {
  const body = Buffer.concat(parts.map((p) => Buffer.from(p)));
  const length = body.length < 128 ? [body.length] : body.length < 256 ? [0x81, body.length] : [0x82, body.length >> 8, body.length & 255];
  return Buffer.concat([Buffer.from([tag, ...length]), body]);
};
const sequence = (...parts) => der(0x30, ...parts);
const oid = (hex) => der(6, Buffer.from(hex, 'hex'));
const time = (date) => der(0x17, Buffer.from(date.toISOString().replace(/^..|[-:T]|\.\d+/g, '')));
const name = (cn) => sequence(der(0x31, sequence(oid('550403'), der(0x0c, Buffer.from(cn)))));
const extension = (id, critical, value) => sequence(oid(id), ...(critical ? [der(1, [0xff])] : []), der(4, value));
const pem = (label, data) => `-----BEGIN ${label}-----\n${data.toString('base64').match(/.{1,64}/g).join('\n')}\n-----END ${label}-----\n`;

/** A certificate for `cn`, signed by `issuer` (another result of this function) or by itself: { cert, key } as PEM. */
export function makeCertificate(cn, { issuer, ca = false } = {}) {
  const { privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const spki = createPublicKey(privateKey).export({ type: 'spki', format: 'der' });
  const ecdsaSha256 = sequence(oid('2a8648ce3d040302'));
  const day = 86_400_000, now = Date.now();
  const isIp = /^\d+\.\d+\.\d+\.\d+$/.test(cn);
  const body = sequence(
    der(0xa0, der(2, [2])),
    der(2, [0x01], randomBytes(8)),
    ecdsaSha256,
    name(issuer ? issuer.cn : cn),
    sequence(time(new Date(now - day)), time(new Date(now + 30 * day))),
    name(cn),
    spki,
    der(0xa3, sequence(
      extension('551d13', true, sequence(...(ca ? [der(1, [0xff])] : []))),
      extension('551d11', false, sequence(isIp ? der(0x87, cn.split('.').map(Number)) : der(0x82, Buffer.from(cn)))),
    )),
  );
  const signature = sign('sha256', body, issuer?.privateKey ?? privateKey);
  return {
    cn, privateKey,
    cert: pem('CERTIFICATE', sequence(body, ecdsaSha256, der(3, [0], signature))),
    key: privateKey.export({ type: 'pkcs8', format: 'pem' }),
  };
}
