// How an uploaded file's type is detected (the library PocketBase uses: gabriel-vasile/mimetype), with files made here:
// old Office files and installers (compound files, whole and broken: cycles, cut short, offsets past the end), MP3 frames,
// JSON and its kinds, the character set of HTML and XML, zip and ISO media kinds, and random changes to all of them (a
// fixed seed). A guest's upload reaches all of this, so a broken file must neither fail nor hang the request. One line per
// file: the name's extension and the stored Content-Type. Run it with pb and sb and diff the two outputs:
//   node tests/probe/file-types-probe.mjs pb > pb.txt; node tests/probe/file-types-probe.mjs sb > sb.txt
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb';
const files = [];
const add = (name, data) => files.push([name, Buffer.isBuffer(data) ? data : Buffer.from(data, 'latin1')]);

// ---- compound files (MS-CFB) ----------------------------------------------------------------------------------------

const FREE = -1, END = -2, FATSECT = -3;
const msi = [0x84, 0x10, 0x0c, 0, 0, 0, 0, 0, 0xc0, 0, 0, 0, 0, 0, 0, 0x46];

// A property set stream with the application's name (property 0x12) as its last property.
function summary(app, { type = 0x1e, length, props = 2, offset, sectionLength } = {}) {
  const text = type === 0x1f ? Buffer.from(app + '\0', 'utf16le') : Buffer.from(app + '\0', 'latin1');
  const head = 8 + 8 * props, section = Buffer.alloc(head + 8 + text.length + 8);
  section.writeUInt32LE(sectionLength ?? section.length, 0);
  section.writeUInt32LE(props, 4);
  for (let i = 0; i < props; i++) {
    section.writeUInt32LE(i === props - 1 ? 0x12 : i + 1, 8 + 8 * i);
    section.writeUInt32LE(offset ?? head, 12 + 8 * i);
  }
  section.writeUInt32LE(type, head);
  section.writeUInt32LE(length ?? app.length + 1, head + 4);
  text.copy(section, head + 8);
  const header = Buffer.alloc(48);
  header.writeUInt16LE(0xfffe, 0);
  header.writeUInt32LE(1, 24);
  header.writeUInt32LE(48, 44);
  return Buffer.concat([header, section]);
}

// entries: [{ name, type (1 storage, 2 stream), data }]; the streams go into the mini stream unless `big`.
function cfb(entries, { clsid, shift = 9, mini = 6, cutoff = 4096, big = false, scatter = false, fatLoop = false, linked = true, dirFirst, difat = false, magic = true } = {}) {
  const size = 1 << shift, miniSize = 1 << mini, sectors = [], fat = [];
  const put = (data, next) => { const b = Buffer.alloc(size); data.copy(b); sectors.push(b); fat.push(next); return sectors.length - 1; };
  const chain = (data) => {
    const n = Math.max(1, Math.ceil(data.length / size)), ids = [];
    for (let i = 0; i < n; i++) { if (scatter && i) put(Buffer.alloc(0), FREE); ids.push(put(data.subarray(i * size, (i + 1) * size), END)); }
    for (let i = 0; i + 1 < ids.length; i++) fat[ids[i]] = ids[i + 1];
    if (fatLoop) fat[ids.at(-1)] = ids[0];
    return ids[0];
  };
  const fatSector = put(Buffer.alloc(0), FATSECT);
  const dir = [], miniData = [], miniFat = [];
  const entry = (name, type, first, length, { left = FREE, right = FREE, child = FREE, id } = {}) => {
    const b = Buffer.alloc(128), text = Buffer.from(name, 'utf16le');
    text.copy(b, 0, 0, 62);
    b.writeUInt16LE(Math.min(text.length + 2, 64), 64);
    b[66] = type; b[67] = 1;
    b.writeInt32LE(left, 68); b.writeInt32LE(right, 72); b.writeInt32LE(child, 76);
    if (id) Buffer.from(id).copy(b, 80);
    b.writeInt32LE(first, 116); b.writeUInt32LE(length, 120);
    dir.push(b);
  };
  const placed = entries.map((e, i) => {
    if (e.type === 1) return [e, FREE, 0];
    const data = e.data ?? Buffer.from('content of ' + e.name);
    if (big) return [e, chain(data), data.length];
    const first = miniData.length;
    for (let at = 0; at === 0 || at < data.length; at += miniSize) { const b = Buffer.alloc(miniSize); data.copy(b, 0, at, at + miniSize); miniData.push(b); miniFat.push(miniData.length); }
    miniFat[miniFat.length - 1] = END;
    return [e, first, data.length];
  });
  const stream = Buffer.concat(miniData), streamFirst = miniData.length ? chain(stream) : END;
  entry('Root Entry', 5, streamFirst, stream.length, { child: linked && entries.length ? 1 : FREE, id: clsid });
  placed.forEach(([e, first, length], i) => entry(e.name, e.type ?? 2, first, length, { left: e.left, right: e.right ?? (linked && i + 1 < placed.length ? i + 2 : FREE), child: e.child }));
  const dirStart = chain(Buffer.concat(dir));
  let miniStart = END;
  if (miniFat.length) { const b = Buffer.alloc(size, 0xff); miniFat.forEach((x, i) => b.writeInt32LE(x, 4 * i)); miniStart = chain(b); }
  let difatStart = END;
  if (difat) { const b = Buffer.alloc(size, 0xff); b.writeInt32LE(fatSector, 0); b.writeInt32LE(difat === 'loop' ? sectors.length : END, size - 4); difatStart = put(b, -4); }
  const table = Buffer.alloc(size, 0xff);
  fat.forEach((x, i) => { if (4 * i < size) table.writeInt32LE(x, 4 * i); });
  sectors[fatSector] = table;
  const header = Buffer.alloc(Math.max(512, size));
  if (magic) Buffer.from([0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]).copy(header);
  header.writeUInt16LE(0x3e, 24); header.writeUInt16LE(3, 26); header.writeUInt16LE(0xfffe, 28);
  header.writeUInt16LE(shift, 30); header.writeUInt16LE(mini, 32);
  header.writeUInt32LE(1, 44); header.writeInt32LE(dirFirst ?? dirStart, 48);
  header.writeUInt32LE(cutoff, 56); header.writeInt32LE(miniStart, 60); header.writeUInt32LE(1, 64);
  header.writeInt32LE(difatStart, 68); header.writeUInt32LE(difat ? 3 : 0, 72);
  header.fill(0xff, 76, 512);
  if (!difat) header.writeInt32LE(fatSector, 76);
  return Buffer.concat([header, ...sectors]);
}

const office = {
  doc: [{ name: 'WordDocument' }], docs: [{ name: '1Table' }, { name: 'WordDocument' }, { name: 'Data' }], xls: [{ name: 'Workbook' }], 'xls 95': [{ name: 'Book' }], ppt: [{ name: 'Current User' }, { name: 'PowerPoint Document' }],
  msg: [{ name: '__properties_version1.0' }], 'msg recipient': [{ name: '__recip_version1.0_#00000000', type: 1 }], 'msg as a stream': [{ name: '__recip_version1.0_#00000000' }],
  'word as a storage': [{ name: 'WordDocument', type: 1 }], 'other case': [{ name: 'worddocument' }], 'longer name': [{ name: 'WordDocument2' }], none: [], 'thumbs db': [{ name: '256_1234' }], 'non latin': [{ name: 'WordDocument\u0100' }], 'wide letters': [{ name: 'Ŗ潯歋' }],
};
for (const [name, entries] of Object.entries(office)) {
  add('cfb ' + name, cfb(entries));
  add('cfb 4096 ' + name, cfb(entries, { shift: 12 }));
  add('cfb with an unknown program ' + name, cfb([{ name: '\x05SummaryInformation', data: summary('Something') }, ...entries]));
}
for (const app of ['Microsoft Office Word', 'Microsoft Excel', 'microsoft office powerpoint', 'Windows Installer XML', 'Advanced Installer 12', 'InstallShield', 'Microsoft Patch Compiler', 'NAnt', '', 'W\x01ord', 'Wo\0rd'])
  for (const type of [0x1e, 0x1f]) {
    add(`cfb program ${JSON.stringify(app)} type ${type}`, cfb([{ name: '\x05SummaryInformation', data: summary(app, { type }) }]));
    if (type === 0x1e) add(`cfb document summary ${JSON.stringify(app)}`, cfb([{ name: '\x05DocumentSummaryInformation', data: summary(app) }]));
  }
const word = (o) => [{ name: '\x05SummaryInformation', data: summary('Microsoft Word', o) }, { name: 'Other' }];
const odd = {
  'installer id': [[], { clsid: msi }], 'installer id with word': [office.doc, { clsid: msi }], 'big streams': [word(), { big: true }], 'big streams, low limit': [word(), { big: true, cutoff: 0 }],
  'scattered sectors': [word(), { scatter: true }], 'scattered big streams': [word(), { scatter: true, big: true, cutoff: 0 }], 'sectors in a loop': [word(), { fatLoop: true }], 'big sectors in a loop': [word(), { fatLoop: true, big: true, cutoff: 0 }],
  'no links': [office.doc, { linked: false }], 'no links, summary': [word(), { linked: false }], 'siblings in a loop': [[{ name: 'A', left: 2, right: 1 }, { name: 'B', left: 1, right: 2 }], {}], 'siblings in a loop with word': [[{ name: 'A', left: 2, right: 1 }, { name: 'WordDocument', left: 1, right: 2 }], {}],
  'word below a storage': [[{ name: 'Folder', type: 1, right: FREE, child: 2 }, { name: 'WordDocument' }], {}], 'folder past the end': [office.doc, { dirFirst: 5000 }], 'folder negative': [office.doc, { dirFirst: -2 }],
  'table of tables': [office.doc, { difat: true }], 'table of tables in a loop': [office.doc, { difat: 'loop' }], 'mini sectors of 128': [word(), { mini: 7 }], 'sectors of 128': [office.doc, { shift: 7 }], 'sectors of 64': [office.doc, { shift: 6 }], 'sectors of 2^21': [office.doc, { shift: 9, mini: 21 }],
  'no magic': [office.doc, { magic: false }], 'string too long': [word({ length: 5000 }), {}], 'string length 0': [word({ length: 0 }), {}], 'vector of strings': [word({ type: 0x101e }), {}], 'a number': [word({ type: 3 }), {}],
  'many properties': [word({ props: 9 }), {}], 'property past the end': [word({ offset: 4000 }), {}], 'section too long': [word({ sectionLength: 9000 }), {}], 'section too short': [word({ sectionLength: 9 }), {}],
};
for (const [name, [entries, options]] of Object.entries(odd)) add('cfb ' + name, cfb(entries, options));
const whole = cfb([...word(), ...office.doc]);
for (const n of [8, 511, 512, 516, 700, 1023, 1024, 1100, 1536, 2000, 2560, whole.length - 1]) add('cfb cut to ' + n, whole.subarray(0, n));

// ---- MP3 ------------------------------------------------------------------------------------------------------------

const rates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320], rates2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160], hz = [44100, 48000, 32000];
const frame = (version, layer, rate, freq, pad = 0, extra = 0) => {
  const h = Buffer.from([0xff, 0xe0 | (version << 3) | (layer << 1) | 1, (rate << 4) | (freq << 2) | (pad << 1), extra]);
  const kbps = (version === 3 ? rates : rates2)[rate] ?? 0, sample = (hz[freq] ?? 44100) >> (version === 3 ? 0 : version === 2 ? 1 : 2);
  const b = Buffer.alloc(Math.max(4, Math.floor(((version === 3 ? 144 : 72) * kbps * 1000) / sample) + pad), 0x55);
  h.copy(b);
  return b;
};
for (const version of [3, 2, 0, 1]) for (const layer of [1, 2, 3, 0]) for (const rate of [0, 1, 5, 9, 14, 15]) add(`mp3 version ${version} layer ${layer} rate ${rate}`, Buffer.concat([frame(version, layer, rate, 0), frame(version, layer, rate, 0, 1), frame(version, layer, rate, 0)]));
for (const freq of [0, 1, 2, 3]) add('mp3 frequency ' + freq, Buffer.concat([frame(3, 1, 9, freq), frame(3, 1, 11, freq), frame(3, 1, 9, freq)]));
add('mp3 one frame', frame(3, 1, 9, 0)); add('mp3 two frames', Buffer.concat([frame(3, 1, 9, 0), frame(3, 1, 9, 0)])); add('mp3 other frequency next', Buffer.concat([frame(3, 1, 9, 0), frame(3, 1, 9, 1), frame(3, 1, 9, 1)]));
add('mp3 emphasis 2', Buffer.concat([frame(3, 1, 9, 0, 0, 2), frame(3, 1, 9, 0, 0, 2)])); add('mp3 zeros first', Buffer.concat([Buffer.alloc(64), frame(3, 1, 9, 0), frame(3, 1, 9, 0), frame(3, 1, 9, 0)]));
add('mp3 text first', Buffer.concat([Buffer.from('junk'), frame(3, 1, 9, 0), frame(3, 1, 9, 0), frame(3, 1, 9, 0)])); add('mp3 id3', Buffer.concat([Buffer.from('ID3\x03\0\0\0\0\0\x0a'), Buffer.alloc(10), frame(3, 1, 9, 0)])); add('mp3 only the header', '\xff\xfb\x90\0');
add('mp3 cut in the second', Buffer.concat([frame(3, 1, 9, 0), frame(3, 1, 9, 0).subarray(0, 2)])); add('aac', '\xff\xf1\x50\x80\x02\x1f\xfc'); add('aac 2', '\xff\xf9\x50\x80\x02\x1f\xfc');

// ---- text -----------------------------------------------------------------------------------------------------------

const texts = {
  json: ['{}', '[]', '{"a":1}', ' \n\t{"a": 1}', '"text"', '12', 'true', 'null', '{"a":"\\u00e9\\n\\"\\\\\\/"}', '{"a":"\\x"}', '{"a":"\\u00g0"}', '{"a":"\\u12"}', '{"a":"\t"}', '{"a":-1.5e+10}', '{"a":-}', '{"a":1.}', '{"a":.5}', '{"a":1e}', '{"a":01}', '{"a":+1}', '{"a":[1,2,[3,{"b":null}]]}', '[1,]', '[,1]', '[1 2]', '{"a":1,}', '{,}', '{"a"}', '{"a":}', '{a:1}', "{'a':1}", '{"a":true,"b":false,"c":null}', '{"a":tru}', '{"a":1}x', '{"a":1} ', '{"a":1', '{"a":"b', '["a\\', '[[[[[[[[[[1]]]]]]]]]]', '{"a":1}\n{"b":2}', '{"a":1}\n{"b":2}\n', '{"a":1}\n[1]\n"x"\n5\n', '{"a":1}\r\n{"b":2}', '{"a":1}\n\n{"b":2}', '{"a":1}\n{"b":', '1\n2\n3\n', '[' + '['.repeat(4000), '{"a":'.repeat(500)],
  'json kinds': ['{"type":"FeatureCollection","features":[]}', '{"type":"Point","coordinates":[1,2]}', '{"type": "Feature"}', '{"a":{"type":"Point"}}', '{"type":"Other"}', '{"x":1,"type":"Polygon"}', '{"log":{"version":"1.2","creator":{},"entries":[]}}', '{"log":{"entries":[]}}', '{"log":{"pages":[]}}', '{"log":[]}', '{"asset":{"version":"2.0"}}', '{"asset":{"version":"1.0"}}', '{"asset":{"generator":"x","version":"2.0"}}', '{"asset":{}}', '{"bomFormat":"CycloneDX"}', '{"spdxVersion":"SPDX-2.3"}', '{"cells":[],"nbformat":4}'],
  html: ['<html>', '<!DOCTYPE html>', '<!doctype HTML ><p>', '  <HTML lang=en>', '<html', '<htmlx>', '<!-- c --><html>', '<!-- only a comment -->', '<head><title>x</title>', '<script>1</script>', '<body>', '<h1>x</h1>', '<div>x', '<p>x', '<a href=x>', '<br/>', '<table>', '<style>', '<iframe src=x>', '<b>x</b>', '<font>', '<svg xmlns="http://www.w3.org/2000/svg">', '<svg>', '<?php echo 1;', '<?xml version="1.0"?><html>', '<?xml version="1.0"?><svg>', 'text <html>'],
  charset: ['<meta charset=utf-8>', '<meta charset="iso-8859-1">', "<meta charset='windows-1252'>", '<meta charset = "utf-16">', '<META CHARSET=UTF-8 />', '<meta name=x charset=koi8-r>', '<meta charset>', '<meta charset="">', '<meta http-equiv="Content-Type" content="text/html; charset=iso-8859-2">', '<meta content="text/html; charset=\'gbk\'" http-equiv=content-type>', '<meta http-equiv=refresh content="1; charset=gbk">', '<meta content="text/html;charset=gbk">', '<meta http-equiv="content-type" content="text/html; charset">', '<meta http-equiv="content-type" content="charset = big5 ; x">', '<!-- <meta charset=gbk> --><meta charset=big5>', '<!--><meta charset=gbk>', '<!-- x', '<metax charset=gbk>', '<meta charset="gbk', "<meta a b=c 'd'=e charset=gbk>", '<meta/charset=gbk/>', '<meta charset=a&amp;b>', '<meta charset="x-user-defined">'].map((m) => '<html><head>' + m + '</head>é'),
  xml: ['<?xml version="1.0"?><a/>', '<?xml version="1.0" encoding="ISO-8859-1"?><a/>', "<?xml version='1.0' encoding='windows-1251' ?><a/>", '<?xml encoding=x?><a/>', '<?xml version="1.0" encoding="utf-8" standalone="yes"?><rss version="2.0">', '<?xml version="1.0"?><feed xmlns="http://www.w3.org/2005/Atom">', '<?xml version="1.0"?><kml xmlns="http://www.opengis.net/kml/2.2">', '<?xml version="1.0"?><gpx xmlns="http://www.topografix.com/GPX/1/1">', '<?xml version="1.0"?><COLLADA xmlns="http://www.collada.org/2005/11/COLLADASchema">', '<?xml version="1.0"?><TrainingCenterDatabase xmlns="http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2">', '<?xml version="1.0"?><xliff srcLang="en" xmlns="urn:oasis:names:tc:xliff:document:1.2">', '<?xml version="1.0"?><amf>', '<?xml version="1.0"?><model xmlns="http://schemas.microsoft.com/3dmanufacturing/core/2015/02">', '<?xml version="1.0"?><xfdf xmlns="http://ns.adobe.com/xfdf/">', '<?xml version="1.0"?><!-- c --><rss>', '<?XML version="1.0"?>', '<?xml', ' <?xml version="1.0"?><a/>'],
  bom: ['\xef\xbb\xbfabc', '\xef\xbb\xbf{"a":1}', '\xef\xbb\xbf<html>', '\xff\xfea\0b\0', '\xfe\xff\0a\0b', '\xff\xfe\0\0a\0\0\0', '\0\0\xfe\xff\0\0\0a', '\xef\xbb', '\xc3\xa9 text', '\xe9 text', '\x93quoted\x94 text', '\x81\x8d text', 'a\0b', 'a\x01b', 'a\x1bb', '\x7f', '', ' ', '\n'],
  table: ['a,b,c\n1,2,3\n', 'a,b\n1,2', 'a,b\n1,2,3\n', 'a,b,c', 'a\n1\n2\n', '"a","b"\n"1,2","3"\n', '"a\nb",c\n1,2\n', '"a,b\n1,2\n', '# comment\na,b\n1,2\n', 'a\tb\n1\t2\n', 'a\tb\tc\n1\t2\n', 'a;b\n1;2\n', 'a,b\r\n1,2\r\n', '\na,b\n1,2\n', 'a"b,c\n1,2\n', 'a,b\n1,2\n3'],
  other: ['#!/bin/sh\n', '#!/usr/bin/env python\n', '#! /usr/bin/env node', '#!/usr/bin/perl -w', '#!/usr/bin/lua', '#!/usr/bin/tclsh', '#!/usr/bin/env ruby', '#!/bin/bash', '#!x', '{\\rtf1', 'BEGIN:VCARD\n', 'BEGIN:VCALENDAR\n', 'begin:vcard\r\n', 'WEBVTT', 'WEBVTT\n\n00:01.000 --> 00:02.000\nx', '1\n00:00:01,000 --> 00:00:02,000\nx\n', '1\n00:00:01.000 --> 00:00:02,000\nx\n', '1\r\n00:00:01,000 --> 00:00:02,000\r\nx', '%!PS-Adobe-3.0', '%PDF-1.7', '\n%PDF-1.7', '%FDF-1.2', 'solid x', 'From: a\nTo: b\n', '-----BEGIN CERTIFICATE-----', 'WARC/1.0\r\n', 'gimp xcf file', '* text', '@echo off', 'function a() {}'],
};
for (const [group, list] of Object.entries(texts)) list.forEach((t, i) => add(`${group} ${i} ${JSON.stringify(t.slice(0, 40))}`, group === 'charset' ? Buffer.from(t, 'utf8') : t));

// ---- zip, media and other binary files --------------------------------------------------------------------------------

function zip(names, { descriptor = false } = {}) {
  return Buffer.concat(names.map(([name, data = 'x']) => {
    const h = Buffer.alloc(30), d = Buffer.from(data, 'latin1');
    h.write('PK\x03\x04', 'latin1'); h.writeUInt16LE(20, 4); h.writeUInt16LE(descriptor ? 8 : 0, 6);
    h.writeUInt32LE(descriptor ? 0 : d.length, 18); h.writeUInt32LE(descriptor ? 0 : d.length, 22); h.writeUInt16LE(name.length, 26);
    return Buffer.concat([h, Buffer.from(name), d]);
  }));
}
const zips = {
  empty: [], one: [['a.txt']], docx: [['[Content_Types].xml'], ['_rels/.rels'], ['word/document.xml']], xlsx: [['[Content_Types].xml'], ['_rels/.rels'], ['docProps/app.xml'], ['xl/workbook.xml']], pptx: [['[Content_Types].xml'], ['ppt/presentation.xml']], vsdx: [['[Content_Types].xml'], ['visio/document.xml']],
  'docx other order': [['word/document.xml'], ['[Content_Types].xml']], 'docx late': [['[Content_Types].xml'], ['a'], ['b'], ['c'], ['d'], ['e'], ['word/document.xml']], 'docx custom first': [['customXml/item1.xml'], ['[Content_Types].xml'], ['word/x']], jar: [['META-INF/MANIFEST.MF']], 'jar folder': [['META-INF/']], apk: [['AndroidManifest.xml']], 'apk classes': [['classes.dex'], ['resources.arsc']], aab: [['base/manifest/AndroidManifest.xml']],
  epub: [['mimetype', 'application/epub+zip']], odt: [['mimetype', 'application/vnd.oasis.opendocument.text']], ott: [['mimetype', 'application/vnd.oasis.opendocument.text-template']], ods: [['mimetype', 'application/vnd.oasis.opendocument.spreadsheet']], odp: [['mimetype', 'application/vnd.oasis.opendocument.presentation']], odg: [['mimetype', 'application/vnd.oasis.opendocument.graphics']], odf: [['mimetype', 'application/vnd.oasis.opendocument.formula']], odc: [['mimetype', 'application/vnd.oasis.opendocument.chart']], sxc: [['mimetype', 'application/vnd.sun.xml.calc']], kmz: [['doc.kml']], 'kmz second': [['a'], ['doc.kml']], '3mf': [['3D/3dmodel.model']], ear: [['META-INF/application.xml']], war: [['WEB-INF/web.xml']],
};
for (const [name, list] of Object.entries(zips)) { add('zip ' + name, zip(list)); add('zip with descriptors ' + name, zip(list, { descriptor: true })); }
const box = (brand, more = '') => Buffer.concat([Buffer.from([0, 0, 0, 16 + more.length]), Buffer.from('ftyp' + brand + '\0\0\x02\0' + more, 'latin1'), Buffer.from('\0\0\0\x08mdat', 'latin1')]);
for (const brand of ['isom', 'mp41', 'mp42', 'avc1', 'dash', 'M4A ', 'M4B ', 'M4V ', 'M4P ', 'F4V ', 'F4A ', 'qt  ', '3gp4', '3gp5', '3g2a', '3gs7', 'heic', 'heix', 'mif1', 'msf1', 'hevc', 'avif', 'avis', 'mjp2', 'dvb1', 'crx ', 'xxxx', 'MSNV']) add('ftyp ' + brand, box(brand, 'mp42isom'));
add('ftyp short', '\0\0\0\x14ftyp'); add('ftyp zero size', '\0\0\0\0ftypisom\0\0\0\0'); add('moov', '\0\0\0\x08moov\0\0\0\x6cmvhd'); add('mdat', '\0\0\0\x08mdat'); add('wide', '\0\0\0\x08wide\0\0\0\x08mdat');
const ebml = (doc, before = '') => Buffer.concat([Buffer.from([0x1a, 0x45, 0xdf, 0xa3, 0x9f]), Buffer.from(before + '\x42\x82' + String.fromCharCode(0x80 | doc.length) + doc, 'latin1')]);
for (const doc of ['webm', 'matroska', 'other', 'webmx']) { add('ebml ' + doc, ebml(doc)); add('ebml later ' + doc, ebml(doc, '\x42\x86\x81\x01\x42\xf7\x81\x01')); }
for (const form of ['WAVE', 'WEBP', 'AVI ', 'AVIX', 'QLCM', 'xxxx']) add('riff ' + form, 'RIFF\x24\0\0\0' + form + 'fmt \x10\0\0\0');
for (const form of ['AIFF', 'AIFC', 'DJVU', 'xxxx']) add('form ' + form, 'FORM\0\0\0\x24' + form);
for (const [name, head] of Object.entries({ vorbis: '\x01vorbis', opus: 'OpusHead', theora: '\x80theora', flac: '\x7fFLAC', speex: 'Speex   ', skeleton: 'fishead\0', other: 'x' })) add('ogg ' + name, 'OggS\0\x02' + '\0'.repeat(20) + '\x01\x1e' + head + '\0'.repeat(20));
const tar = (name, magic = 'ustar\x0000', sum) => { const b = Buffer.alloc(1024); b.write(name, 0); b.write('0000644\0' + '0000000\0' + '0000000\0' + '00000000001\0' + '00000000000\0' + '        ' + '0', 100, 'latin1'); b.write(magic, 257, 'latin1'); let s = 0; for (let i = 0; i < 512; i++) s += b[i]; b.write(sum ?? s.toString(8).padStart(6, '0') + '\0 ', 148, 'latin1'); return b; };
add('tar', tar('a.txt')); add('tar gnu', tar('a.txt', 'ustar  \0')); add('tar old', tar('a.txt', '\0\0\0\0\0\0\0\0')); add('tar bad sum', tar('a.txt', 'ustar\x0000', '000001\0 ')); add('tar cut', tar('a.txt').subarray(0, 300)); add('tar no name', tar(''));
const magics = { png: '\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR', apng: '\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR' + '\0'.repeat(17) + '\0\0\0\x08acTL', jpg: '\xff\xd8\xff\xe0\0\x10JFIF', gif: 'GIF89a', gif87: 'GIF87a', gif88: 'GIF88a', bmp: 'BM\x36\0\0\0', tiff: 'II*\0', 'tiff be': 'MM\0*', bigtiff: 'II+\0', ico: '\0\0\x01\0\x01\0\x10\x10', psd: '8BPS', jxl: '\xff\x0a', 'jxl box': '\0\0\0\x0cJXL \r\n\x87\n', jp2: '\0\0\0\x0cjP  \r\n\x87\n\0\0\0\x14ftypjp2 ', xcf: 'gimp xcf file\0', gzip: '\x1f\x8b\x08', bzip2: 'BZh9', xz: '\xfd7zXZ\0', zstd: '\x28\xb5\x2f\xfd', '7z': '7z\xbc\xaf\x27\x1c', rar: 'Rar!\x1a\x07\0', rar5: 'Rar!\x1a\x07\x01\0', lzip: 'LZIP\x01', cab: 'MSCF\0\0\0\0', ar: '!<arch>\n', deb: '!<arch>\ndebian-binary', rpm: '\xed\xab\xee\xdb', exe: 'MZ\x90\0', elf: '\x7fELF\x02\x01\x01' + '\0'.repeat(9) + '\x02\0', 'elf so': '\x7fELF\x02\x01\x01' + '\0'.repeat(9) + '\x03\0', 'elf be': '\x7fELF\x01\x02\x01' + '\0'.repeat(9) + '\0\x01', macho: '\xcf\xfa\xed\xfe', fat: '\xca\xfe\xba\xbe\0\0\0\x02', class: '\xca\xfe\xba\xbe\0\0\0\x34', wasm: '\0asm\x01\0\0\0', sqlite: 'SQLite format 3\0', mdb: '\0\x01\0\0Standard Jet DB', accdb: '\0\x01\0\0Standard ACE DB', dbf: '\x03\x7a\x01\x01\x01\0\0\0\x41\0\x20\0' + '\0'.repeat(20) + 'NAME', ttf: '\0\x01\0\0\0', otf: 'OTTO\0', ttc: 'ttcf\0\x01', woff: 'wOFF', woff2: 'wOF2', eot: '\0'.repeat(34) + 'LP', flv: 'FLV\x01', swf: 'CWS\x09', mpeg: '\0\0\x01\xba', midi: 'MThd\0\0\0\x06', flac: 'fLaC', ape: 'MAC \x96\x0f', au: '.snd', amr: '#!AMR\n', musepack: 'MPCK', voc: 'Creative Voice File', m3u: '#EXTM3U', asf: '\x30\x26\xb2\x75\x8e\x66\xcf\x11\xa6\xd9\0\xaa\0\x62\xce\x6c', rm: '.RMF', torrent: 'd8:announce', crx: 'Cr24\x02\0\0\0\0\0\0\0\0\0\0\0', p7s: '0\x80\x06\x09\x2a\x86\x48\x86\xf7\x0d\x01\x07\x02', dcm: '\0'.repeat(128) + 'DICM', fits: 'SIMPLE  =                    T', glb: 'glTF\x02\0\0\0', nes: 'NES\x1a', lnk: 'L\0\0\0\x01\x14\x02\0', pcap: '\xd4\xc3\xb2\xa1', pst: '!BDN', chm: 'ITSF\x03\0\0\0', dwg: 'AC1027', shp: '\0\0\x27\x0a', hdf5: '\x89HDF\r\n\x1a\n', parquet: 'PAR1', mobi: '\0'.repeat(60) + 'BOOKMOBI', lit: 'ITOLITLS', bpg: 'BPG\xfb', hdr: '#?RADIANCE\n', xar: 'xar!', marc: '00024nam a2200000 a 4500', gml: '<gml', tzif: 'TZif2', mrc: '\x1e' };
for (const [name, head] of Object.entries(magics)) { add('magic ' + name, head + '\0'.repeat(64)); add('magic alone ' + name, head); }

// ---- random changes, with a fixed seed ----------------------------------------------------------------------------------

let seed = 20261225;
const random = (n) => { seed = (Math.imul(seed, 1103515245) + 12345) & 0x7fffffff; return (seed >>> 8) % n; };
const bases = files.filter(([, b]) => b.length > 8);
const officeFiles = files.filter(([n]) => ['cfb docs', 'cfb big streams', 'cfb scattered sectors', 'cfb table of tables', 'cfb 4096 ppt'].includes(n));
for (let i = 0; i < 1500; i++) {
  const [name, base] = i % 3 ? bases[random(bases.length)] : officeFiles[random(officeFiles.length)];
  let b = Buffer.from(base);
  for (let k = random(6) + 1; k > 0; k--) b[random(random(2) ? Math.min(b.length, 128) : b.length)] = random(4) ? random(256) : [0, 0xff, 0x7f, 0x80][random(4)];
  if (random(5) === 0) b = b.subarray(0, 1 + random(b.length));
  add(`changed ${i} ${name.slice(0, 40)}`, b);
}

const hooks = mkdtempSync(join(tmpdir(), 'file-types-'));
writeFileSync(join(hooks, 'types.pb.js'), String.raw`
routerAdd("POST", "/types/{form}", (e) => {
  const fs = $app.newFilesystem(), out = []
  try {
    e.findUploadedFiles("f").forEach((file, i) => {
      const key = "types/" + e.request.pathValue("form") + "/" + i
      try { fs.uploadFile(file, key) } catch (err) { out.push("throws " + String(err).replace(/\S*[\\/]storage[\\/]\S+/g, "<path>")); return }
      out.push([(file.name.match(/\.[^.]*$/) || ["none"])[0], fs.attributes(key).contentType])
      fs.delete(key)
    })
  } finally { fs.close() }
  return e.json(200, out)
}, $apis.bodyLimit(100 << 20))`);

const server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooks] });
try {
  // 300 files in each form, four forms at once
  const batches = [];
  for (let i = 0; i < files.length; i += 300) batches.push(files.slice(i, i + 300));
  const results = [];
  await Promise.all([0, 1, 2, 3].map(async (w) => {
    for (let i = w; i < batches.length; i += 4) {
      const form = new FormData();
      for (const [, data] of batches[i]) form.append('f', new Blob([data]), 'file');
      const answer = await (await fetch(server.url + '/types/' + i, { method: 'POST', body: form })).json();
      if (answer.length !== batches[i].length) throw new Error('form ' + i + ': ' + JSON.stringify(answer).slice(0, 300));
      results[i] = answer;
    }
  }));
  batches.forEach((batch, i) => batch.forEach(([name], k) => console.log(`${name}: ${[].concat(results[i][k]).join(' ')}`)));
} finally {
  await server.stop();
  rmSync(hooks, { recursive: true, force: true, maxRetries: 10 });
}
