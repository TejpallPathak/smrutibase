import { Component, computed, DestroyRef, effect, ElementRef, inject, input, numberAttribute, output, signal, untracked, viewChild } from '@angular/core';
import { at, MAX_ZOOM, onScreen, Place, Point, project, readPlace, tiles, unproject, worldSize } from './map-math';

const MIN_ZOOM = 1;

/**
 * A map to set a geoPoint field. Its pictures come from OpenStreetMap's servers, whose rules it keeps
 * (https://operations.osmfoundation.org/policies/tiles/): only what somebody looks at, with the credit always visible, and
 * the page's address in the Referer. There is no search for addresses: OpenStreetMap's service for that (Nominatim) allows
 * one request a second for all installations of a program together. A link from any map site can be pasted instead.
 */
@Component({
  selector: 'sb-map-point',
  template: `
    <div class="paste">
      <input type="text" [attr.aria-label]="'Coordinates or a map link for ' + name()" placeholder="Paste a link to a place on a map, or 12.9716, 77.5946 (latitude, longitude)"
        (input)="paste($any($event.target).value)" (keydown.enter)="$event.preventDefault()" />
      <a href="https://www.openstreetmap.org/search" target="_blank" rel="noopener">Look up a place</a>
    </div>
    @if (unread()) { <p class="error small-text" role="alert">There are no coordinates in this text.</p> }
    <div #box class="map" tabindex="0" role="application" [class.dragging]="dragging()"
      [attr.aria-label]="'Map for ' + name() + '. Click to set the point. The arrow keys move it, plus and minus change the size.'"
      (pointerdown)="down($event)" (pointermove)="move($event)" (pointerup)="up($event)" (lostpointercapture)="lost($event)" (wheel)="wheel($event)" (keydown)="key($event)">
      @for (t of shown(); track t.key) {
        <img [src]="'https://tile.openstreetmap.org/' + t.z + '/' + t.x + '/' + t.y + '.png'" alt="" draggable="false" [style.left.px]="t.left" [style.top.px]="t.top"
          [style.width.px]="t.size + .5" [style.height.px]="t.size + .5" (load)="loaded.set(true)" (error)="failed.set(true)" />
      }
      <svg class="pin" aria-hidden="true" viewBox="0 0 24 32" [style.left.px]="pin().left" [style.top.px]="pin().top"><path d="M12 31C8 24 2 18.5 2 12a10 10 0 0 1 20 0c0 6.5-6 12-10 19z" /><circle cx="12" cy="12" r="4" /></svg>
      <div class="zoom">
        <button type="button" aria-label="Larger" [disabled]="zoom() >= max" (click)="zoomTo(zoom() + 1)">+</button>
        <button type="button" aria-label="Smaller" [disabled]="zoom() <= min" (click)="zoomTo(zoom() - 1)">−</button>
      </div>
      <p class="credit">© <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener">OpenStreetMap contributors</a> · <a href="https://www.openstreetmap.org/fixthemap" target="_blank" rel="noopener">Report a map issue</a></p>
    </div>
    @if (failed() && !loaded()) { <p class="error small-text" role="alert">The map's pictures can't be loaded. You can still type or paste the coordinates.</p> }
    <p class="muted small-text">The pictures come from OpenStreetMap's servers, which see your IP address, this page's address and the area you look at.</p>
  `,
  styles: `
    :host { display: grid; grid-template-columns: minmax(0, 1fr); gap: .4rem; }
    .paste { display: flex; flex-wrap: wrap; gap: .5rem .75rem; align-items: center; }
    .paste input { flex: 1 1 16rem; min-width: 0; }
    p { margin: 0; }
    .small-text { font-size: .8rem; }
    .map { position: relative; height: 17rem; overflow: hidden; border: 1px solid var(--line); border-radius: .5rem; background: var(--hover); cursor: crosshair; touch-action: none; user-select: none; -webkit-user-select: none; }
    .map:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
    .map.dragging { cursor: grabbing; }
    img { position: absolute; max-width: none; pointer-events: none; }
    .pin { position: absolute; width: 24px; height: 32px; margin: -31px 0 0 -12px; cursor: grab; fill: var(--accent); stroke: #fff; stroke-width: 1.5; }
    .pin circle { fill: #fff; stroke: none; }
    .zoom { position: absolute; right: .5rem; top: .5rem; display: grid; gap: .25rem; }
    .zoom button { min-width: 2.2rem; min-height: 2.2rem; padding: 0; font-size: 1.1rem; background: var(--bg); }
    .credit { position: absolute; right: 0; bottom: 0; padding: .1rem .4rem; font-size: .72rem; background: rgb(255 255 255 / .85); color: #1d2330; border-top-left-radius: .3rem; }
    .credit a { color: #1f47b0; }
  `,
})
export class MapPoint {
  readonly name = input.required<string>();
  readonly lon = input(0, { transform: numberAttribute });
  readonly lat = input(0, { transform: numberAttribute });
  readonly moved = output<Point>();
  private readonly box = viewChild.required<ElementRef<HTMLElement>>('box');

  readonly min = MIN_ZOOM;
  readonly max = MAX_ZOOM;
  private readonly size = signal({ width: 0, height: 0 });
  private readonly center = signal<Place>({ x: .5, y: .5 });
  readonly zoom = signal(MIN_ZOOM);
  readonly loaded = signal(false);
  readonly failed = signal(false);
  readonly unread = signal(false);
  readonly dragging = signal(false);
  private readonly place = computed(() => project({ lon: this.lon() || 0, lat: this.lat() || 0 }));
  readonly shown = computed(() => this.size().width ? tiles(this.center(), this.zoom(), this.size().width, this.size().height) : []);
  readonly pin = computed(() => onScreen(this.place(), this.center(), this.zoom(), this.size().width, this.size().height));

  /** The fingers or the mouse button on the map, and how everything was when the last of them came. */
  private readonly pointers = new Map<number, { x: number; y: number }>();
  private from: { x: number; y: number; spread: number; center: Place; zoom: number; pin: boolean } | null = null;

  constructor() {
    effect((done) => {
      const box = this.box().nativeElement;
      const watch = new ResizeObserver(() => this.size.set({ width: box.clientWidth, height: box.clientHeight }));
      watch.observe(box);
      untracked(() => {
        const set = this.lon() !== 0 || this.lat() !== 0; // 0, 0 is a field nobody has set
        this.center.set(set ? this.place() : { x: .5, y: .42 });
        this.zoom.set(set ? 8 : MIN_ZOOM);
      });
      done(() => watch.disconnect());
    });
    // typed coordinates: the map goes there when the point has left it
    effect(() => {
      const place = this.place();
      untracked(() => {
        const { left, top } = this.pin(), { width, height } = this.size();
        if (width && !this.pointers.size && (left < 12 || top < 32 || left > width - 12 || top > height - 4)) this.center.set(place);
      });
    });
    inject(DestroyRef).onDestroy(() => this.pointers.clear());
  }

  paste(text: string): void {
    const point = readPlace(text);
    this.unread.set(!point && text.trim() !== '');
    if (!point) return;
    this.center.set(project(point));
    if (this.zoom() < 13) this.zoom.set(13);
    this.moved.emit(point);
  }

  /** Changes the size and keeps the place under this pixel (the middle without one) where it is. */
  zoomTo(wanted: number, left?: number, top?: number): void {
    const { width, height } = this.size(), zoom = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, wanted));
    const x = left ?? width / 2, y = top ?? height / 2, still = at(x, y, this.center(), this.zoom(), width, height);
    this.zoom.set(zoom);
    this.goTo({ x: still.x - (x - width / 2) / worldSize(zoom), y: still.y - (y - height / 2) / worldSize(zoom) });
  }

  private goTo(center: Place): void {
    this.center.set({ x: ((center.x % 1) + 1) % 1, y: Math.min(1, Math.max(0, center.y)) });
  }

  private setPoint(left: number, top: number): void {
    const { width, height } = this.size();
    this.moved.emit(unproject(at(left, top, this.center(), this.zoom(), width, height)));
  }

  /** Ctrl and the wheel, or two fingers on a touchpad. The wheel alone scrolls the form. */
  wheel(e: WheelEvent): void {
    if (!e.ctrlKey && !e.metaKey) return;
    e.preventDefault();
    const p = this.pixel(e);
    this.zoomTo(this.zoom() - Math.max(-60, Math.min(60, e.deltaY)) * .01, p.x, p.y);
  }

  key(e: KeyboardEvent): void {
    if (e.target !== e.currentTarget) return; // a button on the map
    const step = e.shiftKey ? 64 : 8, by = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step] }[e.key];
    if (by) this.setPoint(this.pin().left + by[0], this.pin().top + by[1]);
    else if (e.key === '+' || e.key === '=') this.zoomTo(this.zoom() + 1, this.pin().left, this.pin().top);
    else if (e.key === '-') this.zoomTo(this.zoom() - 1, this.pin().left, this.pin().top);
    else return;
    e.preventDefault();
  }

  // ---- the mouse and fingers: a click sets the point, dragging moves the map or the pin, two fingers change the size ----------

  private pixel(e: MouseEvent): { x: number; y: number } {
    const r = this.box().nativeElement.getBoundingClientRect(), box = this.box().nativeElement;
    return { x: e.clientX - r.left - box.clientLeft, y: e.clientY - r.top - box.clientTop };
  }

  /** The middle of the pointers, and how far apart two of them are. */
  private grip(): { x: number; y: number; spread: number } {
    const [a, b = a] = [...this.pointers.values()];
    return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2, spread: Math.hypot(a.x - b.x, a.y - b.y) };
  }

  down(e: PointerEvent): void {
    const on = e.target as Element;
    if (e.button !== 0 || on.closest('a, button')) return;
    this.box().nativeElement.setPointerCapture(e.pointerId);
    this.pointers.set(e.pointerId, this.pixel(e));
    if (this.pointers.size > 1) this.dragging.set(true); // two fingers never mean a click
    this.from = { ...this.grip(), center: this.center(), zoom: this.zoom(), pin: this.pointers.size === 1 && !!on.closest('.pin') };
  }

  move(e: PointerEvent): void {
    const from = this.from;
    if (!from || !this.pointers.has(e.pointerId)) return;
    this.pointers.set(e.pointerId, this.pixel(e));
    const now = this.grip();
    if (!this.dragging() && Math.hypot(now.x - from.x, now.y - from.y) < 4) return; // still a click
    this.dragging.set(true);
    if (from.pin) { this.setPoint(now.x, now.y); return; }
    const { width, height } = this.size(), still = at(from.x, from.y, from.center, from.zoom, width, height);
    const zoom = from.spread > 10 && now.spread > 10 ? Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, from.zoom + Math.log2(now.spread / from.spread))) : from.zoom;
    this.zoom.set(zoom);
    this.goTo({ x: still.x - (now.x - width / 2) / worldSize(zoom), y: still.y - (now.y - height / 2) / worldSize(zoom) });
  }

  up(e: PointerEvent): void {
    if (!this.pointers.has(e.pointerId) || this.dragging() || !this.from || this.from.pin) return;
    const p = this.pixel(e);
    this.setPoint(p.x, p.y);
  }

  /** Comes after every pointerup, and also when the browser takes the pointer away. */
  lost(e: PointerEvent): void {
    this.pointers.delete(e.pointerId);
    if (this.pointers.size) this.from = { ...this.grip(), center: this.center(), zoom: this.zoom(), pin: false };
    else { this.from = null; this.dragging.set(false); }
  }
}
