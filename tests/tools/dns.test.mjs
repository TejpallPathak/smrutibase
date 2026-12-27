import test from 'node:test';
import assert from 'node:assert/strict';
import { anyDnsServer } from '../lib/dns.mjs';

test('the DNS server of an error is hidden, and nothing else', () => {
  assert.equal(anyDnsServer('dial tcp: lookup a.invalid on 127.0.0.53:53: no such host'), 'dial tcp: lookup a.invalid on DNS: no such host');
  assert.equal(anyDnsServer('lookup a.invalid on [2001:db8::1]:53: no such host'), 'lookup a.invalid on DNS: no such host');
  assert.equal(anyDnsServer('{"Name":"a.invalid","Server":"10.0.0.2:53"}'), '{"Name":"a.invalid","Server":"DNS"}');
  assert.equal(anyDnsServer(String.raw`{\"Server\":\"10.0.0.2:53\"}`), String.raw`{\"Server\":\"DNS\"}`);
  for (const same of ['lookup a.invalid: no such host', 'dial tcp 127.0.0.1:53: connect: connection refused', '"Server":""']) assert.equal(anyDnsServer(same), same);
});
