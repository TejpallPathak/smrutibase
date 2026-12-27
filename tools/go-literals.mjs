// Go source as tokens, and its texts, for the scripts that copy Go's own test tables (gen-go-tests.mjs, gen-go-std-tests.mjs).
export function tokenize(text) {
  const tokens = [];
  const re = /\s+|\/\/[^\n]*|\/\*[\s\S]*?\*\/|(`[^`]*`)|("(?:\\.|[^"\\\n])*")|('(?:\\.|[^'\\\n])+')|(0[xX][\da-fA-F_]+|\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?|\.\d+)|([\p{L}_][\p{L}\p{N}_]*)|(:=|&&|\|\||[<>=!]=|<-|\.\.\.|[^\s])/uy;
  for (let m; re.lastIndex < text.length && (m = re.exec(text));) {
    const kind = m[1] ? 'raw' : m[2] ? 'string' : m[3] ? 'rune' : m[4] ? 'number' : m[5] ? 'name' : m[6] ? 'op' : null;
    if (kind) tokens.push({ kind, text: m[0], at: m.index, end: re.lastIndex });
  }
  return tokens;
}

// A literal's text; {$bytes: base64} for one that isn't UTF-8.
export function unquote(text) {
  const bytes = [];
  const push = (cp) => bytes.push(...Buffer.from(String.fromCodePoint(cp), 'utf8'));
  for (let i = 1; i < text.length - 1;) {
    if (text[i] !== '\\') { const cp = text.codePointAt(i); push(cp); i += cp > 0xffff ? 2 : 1; continue; }
    const c = text[i + 1], simple = { a: 7, b: 8, f: 12, n: 10, r: 13, t: 9, v: 11, '\\': 92, '"': 34, "'": 39 }[c];
    if (simple !== undefined) { bytes.push(simple); i += 2; }
    else if (c === 'x') { bytes.push(parseInt(text.slice(i + 2, i + 4), 16)); i += 4; }
    else if (c === 'u' || c === 'U') { const n = c === 'u' ? 4 : 8; push(parseInt(text.slice(i + 2, i + 2 + n), 16)); i += 2 + n; }
    else { bytes.push(parseInt(text.slice(i + 1, i + 4), 8)); i += 4; }
  }
  const b = Buffer.from(bytes), s = b.toString('utf8');
  return Buffer.from(s, 'utf8').equals(b) ? s : { $bytes: b.toString('base64') };
}

/** Every text in Go source, in order: "a" + `b` as one; none that isn't UTF-8. */
export function texts(source) {
  const tokens = tokenize(source), found = [];
  for (let i = 0; i < tokens.length; i++) {
    if (tokens[i].kind !== 'string' && tokens[i].kind !== 'raw') continue;
    const read = (t) => (t.kind === 'raw' ? t.text.slice(1, -1).replace(/\r/g, '') : unquote(t.text));
    let text = read(tokens[i]);
    while (tokens[i + 1]?.text === '+' && tokens[i + 1].kind === 'op' && ['string', 'raw'].includes(tokens[i + 2]?.kind)) {
      const more = read(tokens[i + 2]);
      text = typeof text === 'string' && typeof more === 'string' ? text + more : null;
      i += 2;
    }
    if (typeof text === 'string') found.push(text);
  }
  return found;
}
