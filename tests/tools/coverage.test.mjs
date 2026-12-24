// The report of tools/coverage.mjs: which lines and methods no test reached.
import assert from 'node:assert/strict';
import test from 'node:test';
import { readCoverage, untested } from '../../tools/coverage.mjs';

const lines = (hits) => `<lines>${Object.entries(hits).map(([n, h]) => `<line number="${n}" hits="${h}" branch="False" />`).join('')}</lines>`;
const method = (name, hits) => `<method line-rate="1" name="${name}" signature="()">${lines(hits)}</method>`;
const type = (name, file, ...methods) => `<class line-rate="1" name="${name}" filename="${file}"><methods>${methods.join('')}</methods></class>`;
const report = (...classes) => `<?xml version="1.0"?><coverage><packages><package name="p"><classes>${classes.join('\n')}</classes></package></packages></coverage>`;

test('a line counts as reached when any of the builds reached it', () => {
  const files = readCoverage(report(
    type('SmrutiBase.Db', 'D:\\repo\\src\\SmrutiBase\\Core\\Db.cs', method('Open', { 1: 0, 2: 5, 3: 0 })),
    type('SmrutiBase.Db', 'D:/repo/src/SmrutiBase/Core/Db.cs', method('Open', { 1: 1, 2: 0, 3: 0 }))));
  assert.deepEqual([...files.keys()], ['src/SmrutiBase/Core/Db.cs']);
  const r = untested(files, { min: 1 });
  assert.equal(`${r.reached}/${r.lines}`, '2/3');
  assert.deepEqual(r.methods, [{ path: 'src/SmrutiBase/Core/Db.cs', name: 'Db.Open', missed: 1, lines: 3, from: 3, to: 3 }]);
});

test("the compiler's own methods count for the one they were written in", () => {
  const files = readCoverage(report(
    type('SmrutiBase.Db.&lt;SaveAsync&gt;d__7', 'C:/r/src/A.cs', method('MoveNext', { 1: 1, 2: 0 })),
    type('SmrutiBase.Db.&lt;&gt;c', 'C:/r/src/A.cs', method('&lt;SaveAsync&gt;b__7_0', { 3: 0 })),
    type('SmrutiBase.Db', 'C:/r/src/A.cs', method('&lt;Save&gt;g__Inner|3_0', { 9: 0 }))));
  assert.deepEqual(untested(files, { min: 1 }).methods.map((m) => `${m.name} ${m.missed}/${m.lines}`), ['Db.Save 1/1', 'Db.SaveAsync 2/3']);
});

test('methods that never ran come first, then the ones with the most lines left', () => {
  const files = readCoverage(report(
    type('N.A', 'C:/r/src/A.cs', method('Partly', { 1: 1, 2: 0, 3: 0, 4: 0 }), method('Never', { 5: 0, 6: 0 }), method('One', { 7: 0 }), method('All', { 8: 2 }))));
  assert.deepEqual(untested(files, { min: 2 }).methods.map((m) => m.name), ['A.Never', 'A.Partly']);
  assert.deepEqual(untested(files, { min: 1, file: 'b.cs' }).methods, []);
});

test("a class's own list of its lines belongs to no method", () => {
  const both = `<class line-rate="1" name="N.A" filename="C:/r/src/A.cs"><methods>${method('First', { 1: 0 })}${method('Last', { 2: 1 })}</methods>${lines({ 1: 0, 2: 1, 3: 0 })}</class>`;
  const r = untested(readCoverage(report(both)), { min: 1 });
  assert.equal(`${r.reached}/${r.lines}`, '1/3');
  assert.deepEqual(r.methods.map((m) => m.name), ['A.First']);
});

test('files the compiler generated are left out', () => {
  assert.equal(readCoverage(report(type('N.A', 'C:/r/src/P/obj/Release/net11.0/G.g.cs', method('M', { 1: 0 })))).size, 0);
});
