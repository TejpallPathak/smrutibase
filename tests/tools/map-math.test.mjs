// The arithmetic of the admin UI's map picker (src/admin-ui/src/app/map-math.ts).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { at, onScreen, project, readPlace, tiles, unproject, worldSize } from '../../src/admin-ui/src/app/map-math.ts';

const near = (a, b, by = 1e-6) => assert.ok(Math.abs(a - b) <= by, `${a} is not ${b}`);

test('a point has the map picture that map servers give it', () => {
  // zoom, x and y of the picture with the city, as openstreetmap.org's own addresses have them
  for (const [lon, lat, z, x, y] of [[-0.1278, 51.5074, 10, 511, 340], [-74.006, 40.7128, 12, 1205, 1540], [0, 0, 1, 1, 1], [151.2093, -33.8688, 5, 29, 19]]) {
    const p = project({ lon, lat });
    assert.deepEqual([Math.floor(p.x * 2 ** z), Math.floor(p.y * 2 ** z)], [x, y], `${lat}, ${lon}`);
  }
});

test('there and back gives the same point, at the edges too', () => {
  for (const [lon, lat] of [[77.5946, 12.9716], [-122.4194, 37.7749], [0, 0], [179.999999, 85], [-180, -85], [23.3219, -42.6977]]) {
    const back = unproject(project({ lon, lat }));
    near(back.lon, lon); near(back.lat, lat);
  }
  assert.ok(Object.is(unproject({ x: .5, y: .5 }).lat, 0));
  near(unproject({ x: 1.25, y: .5 }).lon, -90); // once round the world
  for (const lat of [90, -90, 500]) assert.ok(Number.isFinite(project({ lon: 0, lat }).y));
});

test('the pictures cover the box without a gap, and only real ones are asked for', () => {
  for (const [center, zoom, width, height] of [[{ x: .7, y: .46 }, 8, 600, 240], [{ x: .7, y: .46 }, 8.4, 600, 240], [{ x: .01, y: .3 }, 3, 900, 300], [{ x: .99, y: .02 }, 2, 390, 240], [{ x: .5, y: .5 }, 19, 600, 240]]) {
    const all = tiles(center, zoom, width, height);
    for (const t of all) assert.ok(t.x >= 0 && t.x < 2 ** t.z && t.y >= 0 && t.y < 2 ** t.z && t.z <= 19, JSON.stringify(t));
    assert.equal(new Set(all.map((t) => t.key)).size, all.length);
    assert.ok(Math.min(...all.map((t) => t.left)) <= 0 && Math.max(...all.map((t) => t.left + t.size)) >= width);
    const top = Math.min(...all.map((t) => t.top)), bottom = Math.max(...all.map((t) => t.top + t.size)), world = worldSize(zoom);
    assert.ok(top <= Math.max(0, height / 2 - center.y * world) + 1e-6 && bottom >= Math.min(height, height / 2 + (1 - center.y) * world) - 1e-6);
    assert.ok(all.length <= (Math.ceil(width / 180) + 1) * (Math.ceil(height / 180) + 1), `${all.length} pictures`);
  }
});

test('a pixel and its place agree, also across the edge of the world', () => {
  const center = project({ lon: 179.9, lat: 10 }), place = at(400, 60, center, 6, 600, 240);
  const pixel = onScreen(place, center, 6, 600, 240);
  near(pixel.left, 400, 1e-3); near(pixel.top, 60, 1e-3);
  const beyond = onScreen(project({ lon: -179.9, lat: 10 }), center, 6, 600, 240); // two tenths of a degree to the right
  assert.ok(beyond.left > 300 && beyond.left < 330, String(beyond.left));
});

test('coordinates and links from other maps are read', () => {
  const place = { lat: 12.9716, lon: 77.5946 };
  for (const text of ['12.9716, 77.5946', ' 12.9716 77.5946 ', '(12.9716,77.5946)', '12.9716° N, 77.5946° E', 'geo:12.9716,77.5946', 'https://www.openstreetmap.org/#map=13/12.9716/77.5946',
    'https://www.openstreetmap.org/?mlat=12.9716&mlon=77.5946#map=12/1.5/2.5', 'https://www.google.com/maps/@12.9716,77.5946,13z', 'https://www.google.com/maps/place/X/@1.5,2.5,17z/data=!3m1!4b1!4m6!3d12.9716!4d77.5946',
    'https://maps.google.com/?q=12.9716,77.5946', 'https://www.google.com/maps/search/?api=1&query=12.9716%2C77.5946']) assert.deepEqual(readPlace(text), place, text);
  assert.deepEqual(readPlace('33.8688 S, 151.2093 E'), { lat: -33.8688, lon: 151.2093 });
  assert.deepEqual(readPlace('-33.8688,-151'), { lat: -33.8688, lon: -151 });
  for (const text of ['', 'Bengaluru', '12.9716', '91, 10', '10, 181', '1,2,3', 'https://example.com/12.9716/77.5946', '100%, 5']) assert.equal(readPlace(text), null, text);
});
