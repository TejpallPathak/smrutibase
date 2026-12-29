// Generates tools/quickjs/collate-tables.h: Unicode's root collation order for String.prototype.localeCompare in hooks, taken
// from golang.org/x/text/collate, which PocketBase's JavaScript engine compares with. Only what the root order ("und") reads
// is kept: the original has the tables of every language in 1.2 MB. The code that reads it is tools/quickjs/collate.c.
// The version is the one in PocketBase's go.mod; raise TAG and the hashes when it changes. Go's own list of ideographs comes
// from the Go version that PocketBase was built with.
// Run: node tools/gen-go-collate.mjs
import { createHash } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { root } from '../tests/lib/servers.mjs';
import { download } from './download.mjs';

const TAG = 'v0.45.0', GO = 'go1.27.5';
const SOURCES = {
  tables: [`https://raw.githubusercontent.com/golang/text/${TAG}/collate/tables.go`, '470786e0371903f7449b12e261dba458ed3e0c785c95fd3becd7c40864878469'],
  unicode: [`https://raw.githubusercontent.com/golang/go/${GO}/src/unicode/tables.go`, 'ac0e5d5d1b58ed4b02d7cb4a0085bdefbdb4f7aae6fadddbc9477f8463da8bd8'],
};
const read = async ([url, sha256]) => {
  const data = Buffer.from(await download(url)), hash = createHash('sha256').update(data).digest('hex');
  if (hash !== sha256) throw new Error(`${url}: SHA-256 ${hash}, expected ${sha256}`);
  return data.toString('utf8');
};
const go = await read(SOURCES.tables), unicode = await read(SOURCES.unicode);

/** A Go array of numbers, whose elements may name their index. */
function numbers(name) {
  const at = go.search(new RegExp(`^var ${name} = \\[\\d+\\]`, 'm')), length = Number(/\[(\d+)\]/.exec(go.slice(at))[1]);
  const out = new Array(length).fill(0); let i = 0;
  for (const part of go.slice(go.indexOf('{\n', at) + 1, go.indexOf('\n}\n', at)).replace(/\/\/.*/g, '').split(',')) {
    const m = /^\s*(?:(\w+):\s*)?(\w+)\s*$/.exec(part);
    if (m) { if (m[1]) i = Number(m[1]); out[i++] = Number(m[2]); }
  }
  return out;
}
const values = numbers('mainValues'), lookup = numbers('mainLookup'), expand = numbers('mainExpandElem'), contract = numbers('mainContractElem');
const entries = [...go.slice(go.indexOf('var mainCTEntries')).matchAll(/\{(\w+), (\w+), (\w+), (\w+)\}/g)].map((m) => m.slice(1).map(Number));
const und = /\{ \/\/ und\n\s*lookupOffset: (\w+),\n\s*valuesOffset: (\w+),/.exec(go), first = Number(und[1]) << 6;
if (Number(und[2]) !== 0) throw new Error('the root order no longer starts at the first value');

// the blocks that a UTF-8 text can reach, numbered anew; a block holds the 64 values of a last byte (0x80 to 0xBF)
const valueBlocks = new Map(), indexBlocks = new Map();
const valueBlock = (i) => { if (!valueBlocks.has(i)) valueBlocks.set(i, valueBlocks.size); return valueBlocks.get(i); };
const indexRows = [];
const indexBlock = (i, deep) => {
  const key = `${i} ${deep}`;
  if (!indexBlocks.has(key)) {
    const n = indexBlocks.size; indexBlocks.set(key, n); indexRows[n] = null;
    indexRows[n] = Array.from({ length: 64 }, (_, b) => { const next = lookup[(i << 6) + 0x80 + b]; return deep ? indexBlock(next, false) : valueBlock(next); });
  }
  return indexBlocks.get(key);
};
const leads = Array.from({ length: 64 }, (_, b) => { const c = 0xc0 + b, i = lookup[first + c]; return c < 0xc2 || c > 0xf4 ? 0 : c < 0xe0 ? valueBlock(i) : indexBlock(i, c >= 0xf0); });
const kept = [...values.slice(0, 128), ...[...valueBlocks.keys()].flatMap((i) => Array.from({ length: 64 }, (_, b) => values[(i << 6) + 0x80 + b]))];

// what those values point to: contractions (a small trie of bytes) and expansions
let lastEntry = 0, lastContract = 0;
const walk = (at, n) => {
  lastEntry = Math.max(lastEntry, at + n);
  let last = 0;
  for (let i = at; i < at + n; i++) {
    const [low, high, next, index] = entries[i];
    if (next !== 0) { last = Math.max(last, walk(at + high + n, next)); if (index !== 0xff) last = Math.max(last, index); } else last = Math.max(last, index === 0xff ? 0 : index + Math.max(0, high - low));
  }
  return last;
};
for (const v of kept) if (v >= 0xc0000000 && v <= 0xdfffffff) lastContract = Math.max(lastContract, ((v >>> 16) & 0x1fff) + walk((v >>> 4) & 0xfff, v & 15));
const contracts = contract.slice(0, lastContract + 1), expansions = [], moved = new Map();
const move = (v) => {
  if (v < 0xe0000000 || v > 0xefffffff) return v;
  const i = v & 0xffff;
  if (!moved.has(i)) { moved.set(i, expansions.length); expansions.push(...expand.slice(i, i + 1 + expand[i])); }
  return (0xe0000000 + moved.get(i)) >>> 0;
};
const [newValues, newContracts] = [kept.map(move), contracts.map(move)];

const ideographic = /var _Ideographic = &RangeTable\{([^]*?)\n\}/.exec(unicode)[1].matchAll(/\{(0x[0-9a-f]+), (0x[0-9a-f]+), (\d+)\}/g);
const ideographs = [...ideographic].flatMap(([, low, high, step]) => (step === '1' ? [Number(low), Number(high)] : Array.from({ length: (high - low) / step + 1 }, (_, i) => Array(2).fill(Number(low) + i * step)).flat()));

const table = (type, name, list, per = 16) => `static const ${type} ${name}[${list.length}] = {\n${Array.from({ length: Math.ceil(list.length / per) }, (_, i) => list.slice(i * per, (i + 1) * per).map((x) => (x < 10 ? x : '0x' + x.toString(16))).join(',')).join(',\n')}\n};\n`;
const text = `/*
 * Generated by tools/gen-go-collate.mjs from golang.org/x/text ${TAG} (collate/tables.go: CLDR 23, Unicode 6.2) and from Go's
 * unicode package (${GO}). Don't edit. Read by collate.c.
 *
 * Copyright 2009 The Go Authors. All rights reserved. BSD 3-Clause license (THIRD-PARTY-NOTICES.md).
 */
${table('uint16_t', 'sb_collate_leads', leads)}${table('uint16_t', 'sb_collate_index', indexRows.flat())}${table('uint32_t', 'sb_collate_values', newValues, 12)}${table('uint32_t', 'sb_collate_expand', expansions, 12)}${table('uint32_t', 'sb_collate_contract', newContracts, 12)}${table('uint8_t', 'sb_collate_states', entries.slice(0, lastEntry).flat(), 24)}${table('uint32_t', 'sb_collate_ideographs', ideographs)}`;
const file = join(root, 'tools', 'quickjs', 'collate-tables.h');
writeFileSync(file, text);
console.log(`${file}: ${valueBlocks.size} blocks of values, ${expansions.length} expansion elements, ${newContracts.length} contractions, ${lastEntry} states, ${ideographs.length / 2} ranges of ideographs; ${text.length} bytes of source`);
