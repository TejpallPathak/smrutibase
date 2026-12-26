// The arithmetic of the map picker (map-point.ts): plain functions without Angular, because a test runs them
// (tests/tools/map-math.test.mjs). A place on the map is x and y from 0 to 1, from the top left of the whole world in the
// Web Mercator projection that map servers use. At zoom z the world is 2^z pictures of 256 pixels wide and high.

export interface Place { x: number; y: number; }
export interface Point { lon: number; lat: number; }
export interface Tile { key: string; z: number; x: number; y: number; left: number; top: number; size: number; }

export const TILE = 256, MAX_ZOOM = 19;
const clamp = (v: number, min: number, max: number): number => Math.min(max, Math.max(min, v));

export function project({ lon, lat }: Point): Place {
  const s = Math.sin((clamp(lat, -89.9999, 89.9999) * Math.PI) / 180);
  return { x: (lon + 180) / 360, y: clamp(.5 - Math.log((1 + s) / (1 - s)) / (4 * Math.PI), 0, 1) };
}

/** Six digits, about 10 centimetres, as PocketBase's picker keeps them. */
export function unproject({ x, y }: Place): Point {
  const six = (v: number): number => Number(v.toFixed(6)) || 0; // no -0
  return { lon: six((((x % 1) + 1) % 1) * 360 - 180), lat: six((Math.atan(Math.sinh(Math.PI * (1 - 2 * clamp(y, 0, 1)))) * 180) / Math.PI) };
}

/** How many pixels wide the world is. */
export const worldSize = (zoom: number): number => TILE * 2 ** zoom;

/** The pictures that cover a box around a place. The world repeats to the left and right, but not up and down. */
export function tiles(center: Place, zoom: number, width: number, height: number): Tile[] {
  const z = clamp(Math.round(zoom), 0, MAX_ZOOM), n = 2 ** z, size = worldSize(zoom) / n, out: Tile[] = [];
  const cx = center.x * n, cy = center.y * n;
  for (let j = Math.max(0, Math.floor(cy - height / 2 / size)); j <= Math.min(n - 1, Math.floor(cy + height / 2 / size)); j++) {
    for (let i = Math.floor(cx - width / 2 / size); i <= Math.floor(cx + width / 2 / size); i++) {
      out.push({ key: `${z}/${i}/${j}`, z, x: ((i % n) + n) % n, y: j, left: width / 2 + (i - cx) * size, top: height / 2 + (j - cy) * size, size });
    }
  }
  return out;
}

/** Where a place is in the box, by the shorter way round the world. */
export function onScreen(place: Place, center: Place, zoom: number, width: number, height: number): { left: number; top: number } {
  const dx = place.x - center.x;
  return { left: width / 2 + (dx - Math.round(dx)) * worldSize(zoom), top: height / 2 + (place.y - center.y) * worldSize(zoom) };
}

/** The place at a pixel of the box. */
export const at = (left: number, top: number, center: Place, zoom: number, width: number, height: number): Place =>
  ({ x: center.x + (left - width / 2) / worldSize(zoom), y: clamp(center.y + (top - height / 2) / worldSize(zoom), 0, 1) });

const N = String.raw`(-?\d{1,3}(?:\.\d+)?)`;
const LINKS = [ // the marker of a link says more than the middle of its map, so it comes first
  new RegExp(`[?&]mlat=${N}&mlon=${N}`), new RegExp(`!3d${N}!4d${N}`), new RegExp(`[?&](?:q|query|ll|destination|center)=${N},\\s*${N}`, 'i'),
  new RegExp(`#map=[\\d.]+/${N}/${N}`), new RegExp(`/@${N},${N}`), new RegExp(`^geo:${N},${N}`, 'i'),
];
const PLAIN = new RegExp(String.raw`^\(?\s*${N}\s*°?\s*([NS])?\s*[,;\s]\s*${N}\s*°?\s*([EW])?\s*\)?$`, 'i');

/** Coordinates as maps copy them ("12.9716, 77.5946": latitude first), or a link to OpenStreetMap, Google Maps and others. */
export function readPlace(text: string): Point | null {
  let s = text.trim();
  try { s = decodeURIComponent(s); } catch { /* a % that isn't an escape */ }
  const plain = PLAIN.exec(s), link = plain ? null : LINKS.map((re) => re.exec(s)).find(Boolean);
  if (!plain && !link) return null;
  const lat = plain ? Number(plain[1]) * (plain[2]?.toUpperCase() === 'S' ? -1 : 1) : Number(link![1]);
  const lon = plain ? Number(plain[3]) * (plain[4]?.toUpperCase() === 'W' ? -1 : 1) : Number(link![2]);
  return Math.abs(lat) <= 90 && Math.abs(lon) <= 180 ? { lon, lat } : null;
}
