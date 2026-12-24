// Waiting for the request log. Both servers store it in batches, up to 3 seconds late, so a test that reads it after a
// fixed pause fails on a slow machine. The log is stored in the order it was written: once a marked request is in it,
// everything before that request is too.
import { randomBytes } from 'node:crypto';

/**
 * Log entries in an order of their own, by their JSON with sorted keys. PocketBase logs each request from a goroutine, so
 * two that follow each other closely come in either order. Use it for every list of entries that is compared.
 */
export function sortEntries(entries) {
  const sorted = (_, v) => (v && typeof v === 'object' && !Array.isArray(v) ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, v[k]])) : v);
  return entries.map((e) => [JSON.stringify(e, sorted), e]).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)).map(([, e]) => e);
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** In the URL of every marked request, for a test that lists all requests and has to leave these out. */
export const LOG_MARK = 'log-mark-';

/**
 * Resolves once every request answered before this call is in the log. `url` is the server's address, `token` a
 * superuser's. `failing` marks with a request that gets a 404, for a server whose log settings keep only errors; a test
 * that lists errors then leaves LOG_MARK out. With the request log switched off it can't work.
 */
export async function logsStored(url, token, { failing = false, timeoutMs = 30_000 } = {}) {
  await sleep(250); // PocketBase hands each entry over from a goroutine, a moment after the answer
  const headers = { authorization: token };
  const mark = LOG_MARK + randomBytes(8).toString('hex');
  await (await fetch(`${url}/api/${failing ? 'missing' : 'health'}?${mark}`, { headers })).text(); // as a superuser, whom no rate limit stops
  const filter = encodeURIComponent(`data.url ~ '${mark}' && data.url !~ '/api/logs'`);
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const res = await fetch(`${url}/api/logs?perPage=1&filter=${filter}`, { headers });
    const text = await res.text();
    if (!res.ok) throw new Error(`reading the log failed: ${res.status} ${text}`);
    if (JSON.parse(text).totalItems > 0) return;
    if (Date.now() > deadline) throw new Error(`the marked request wasn't in the log after ${timeoutMs / 1000} s`);
    await sleep(100);
  }
}
