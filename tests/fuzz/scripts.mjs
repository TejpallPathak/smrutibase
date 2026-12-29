// Hooks for the random tests that compare what expressions give: a route that evaluates a list of them, each on its own,
// and shows every result with its type. A bundle is one request, so thousands of expressions take seconds.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const hooks = String.raw`
routerAdd("POST", "/lines", (e) => {
  const sorted = (x, depth) => {
    if (depth > 12 || x === null || typeof x !== "object") return x
    if (Array.isArray(x)) return Array.from(x, (y) => sorted(y, depth + 1))
    return Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k], depth + 1)]))
  }
  const S = (v, depth) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "function") return "function"
    if (typeof v === "symbol" || typeof v === "bigint") return typeof v + " " + String(v)
    if (typeof v === "number") return Object.is(v, -0) ? "-0" : String(v)
    if (typeof v !== "object") return JSON.stringify(v)
    if (Array.isArray(v) && !depth) return "[" + Array.from(v, (x) => S(x, 1)).join(", ") + "]"
    let t
    try { t = JSON.stringify(v); t = t === undefined ? "no JSON" : JSON.stringify(sorted(JSON.parse(t), 0)) } catch (err) { t = "no JSON: " + String(err) }
    let s = ""
    try { s = String(v) } catch (err) { s = "no text: " + String(err) }
    return t + (s && s !== "[object Object]" && s.length < 400 ? " text " + s : "")
  }
  const all = JSON.parse(toString(e.requestInfo().body.list))
  return e.json(200, all.map((code) => {
    try { return S(new Function("e", "S", /\breturn\b/.test(code) ? code : "return (" + code + ")")(e, S)).slice(0, 6000) } catch (err) { return "throws " + String(err).slice(0, 2000) }
  }))
})
`;

/** The options of an area whose hooks are these and `more`. */
export function scripts(name, more = '', { files = {}, ...options } = {}) {
  const dir = mkdtempSync(join(tmpdir(), `fuzz-${name}-`));
  writeFileSync(join(dir, 'lines.pb.js'), hooks);
  if (more) writeFileSync(join(dir, 'more.pb.js'), more);
  for (const [file, text] of Object.entries(files)) writeFileSync(join(dir, file), text);
  return { dir, options: { ...options, extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false', ...(options.extraArgs ?? [])] }, cleanup: () => rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }) };
}

/** Evaluates each [kind, code] on both servers. `normal` takes out of a result what differs by nature. */
export async function lines(p, list, { as = 'su', normal = (t) => t } = {}) {
  const ask = (s, some) => p.ask(s, { method: 'POST', path: '/lines', as, body: { list: JSON.stringify(some.map(([, code]) => code)) } });
  const [pb, sb] = await Promise.all([ask(p.pb, list), ask(p.sb, list)]);
  p.count += list.length;
  let [a, b] = [pb, sb].map((x) => { try { const v = JSON.parse(x.text); return Array.isArray(v) ? v : undefined; } catch { return undefined; } });
  if (!a || !b) { // one of them ended the request: a Go panic passes through a script's try. One at a time then
    const one = async (s) => { const out = []; for (const x of list) { const r = await ask(s, [x]); if (r.status === 0) { out.push('no answer'); break; } let v; try { v = JSON.parse(r.text); } catch { /* not a list */ } out.push(Array.isArray(v) ? v[0] : `answers ${r.status} ${r.text}`); } return out; };
    [a, b] = await Promise.all([one(p.pb), one(p.sb)]);
  }
  for (const [i, [kind, code]] of list.entries()) {
    if (a[i] === undefined || b[i] === undefined) continue; // the server ended before it
    const [x, y] = [normal(p.mask(p.pb, a[i])), normal(p.mask(p.sb, b[i]))];
    if (x !== y) p.differs(`${kind}: ${code}`, x, y, { method: 'POST', path: '/lines' }, `${kind} ${shape(x, y)}`);
  }
}

// where two results part, without the values
function shape(a, b) {
  const kind = (t) => (t.startsWith('throws') ? 'throws' : t.startsWith('answers') ? 'ends the request' : 'gives');
  if (kind(a) !== kind(b)) return `${kind(a)}/${kind(b)}`;
  let i = 0; while (i < a.length && a[i] === b[i]) i++;
  const near = (t) => t.slice(Math.max(0, i - 12), i + 16).replace(/\d+/g, '#').replace(/[a-zA-Z]{3,}/g, (w) => (kind(a) === 'throws' ? w : 'w'));
  return `${kind(a)} ${near(a)} | ${near(b)}`;
}
