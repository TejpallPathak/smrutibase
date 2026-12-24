// What a value looks like to JavaScript, for comparing the two servers: its type, JSON and string forms.
function describe(v) {
  const out = { type: v === null ? "null" : typeof v }
  if (v !== null && typeof v === "object") out.isArray = Array.isArray(v)
  try { out.json = JSON.stringify(v) } catch (err) { out.json = "throws " + String(err) }
  try { out.string = String(v) } catch (err) { out.string = "throws " + String(err) }
  return out
}

// The error a call throws, as a string, or "no error" with its result described.
function attempt(fn) {
  try {
    return { ok: describe(fn()) }
  } catch (err) {
    return { error: String(err) }
  }
}

// JSON with sorted keys: goja writes a Go map's keys in Go's random order.
function stable(v) {
  const sort = (x) => Array.isArray(x) ? x.map(sort)
    : x !== null && typeof x === "object" ? Object.fromEntries(Object.keys(x).sort().map((k) => [k, sort(x[k])])) : x
  const text = JSON.stringify(v)
  return text === undefined ? undefined : JSON.stringify(sort(JSON.parse(text)))
}

module.exports = { describe, attempt, stable }
