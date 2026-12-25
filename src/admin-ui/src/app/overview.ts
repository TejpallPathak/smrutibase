import { afterNextRender, Component, computed, effect, ElementRef, inject, Injector, signal, viewChild } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { CollectionModel } from 'pocketbase';
import { Pb } from './pb';
import { HEAD_HEIGHT, relationsDiagram, ROW_HEIGHT, TABLE_WIDTH } from './relations-layout';

interface RuleChoice {
  id: string;
  title: string;
  /** The collections that have this rule. */
  has: (c: CollectionModel) => boolean;
  rule: (c: CollectionModel) => string | null | undefined;
  /** What no rule and an empty rule mean. */
  none: string;
  empty: string;
  /** An empty rule opens the data to the whole internet. */
  data?: boolean;
}
const record = (id: string, title: string): RuleChoice => ({
  id, title, has: (c) => c.type !== 'view' || id === 'listRule' || id === 'viewRule', rule: (c) => c[id], none: 'Superusers only', empty: 'Everybody, without signing in', data: true,
});
const RULES: readonly RuleChoice[] = [
  record('listRule', 'List'), record('viewRule', 'View'), record('createRule', 'Create'), record('updateRule', 'Update'), record('deleteRule', 'Delete'),
  { id: 'authRule', title: 'Sign in', has: (c) => c.type === 'auth', rule: (c) => c['authRule'], none: 'Nobody', empty: 'Every account' },
  { id: 'manageRule', title: 'Manage accounts', has: (c) => c.type === 'auth', rule: (c) => c['manageRule'], none: 'Superusers only', empty: 'Everybody who may update the record' },
  { id: 'mfaRule', title: 'Second factor', has: (c) => c.type === 'auth' && Boolean(c['mfa']?.enabled), rule: (c) => c['mfa'].rule ?? '', none: 'Every account', empty: 'Every account' },
];

/** All collections at once: how they relate, and one rule across them (PocketBase's "Collections overview"). */
@Component({
  selector: 'sb-overview',
  imports: [RouterLink],
  template: `
    <header class="bar">
      <h1>Collections overview</h1>
      <nav class="actions" aria-label="Overview">
        <a routerLink="/overview" [attr.aria-current]="rules() ? null : 'page'">Relations</a>
        <a routerLink="/overview" [queryParams]="{ show: 'rules' }" [attr.aria-current]="rules() ? 'page' : null">Rules</a>
      </nav>
    </header>
    @if (rules()) {
      <div class="bar">
        <fieldset class="choices">
          <legend class="sr-only">Which rule</legend>
          @for (r of ruleChoices; track r.id) {
            <label><input type="radio" name="rule" [value]="r.id" [checked]="r.id === choice().id" (change)="choice.set(r)" />{{ r.title }}</label>
          }
        </fieldset>
        <label class="inline"><input type="checkbox" [checked]="system()" (change)="system.set(!system())" /> System collections</label>
      </div>
      <div class="table-wrap" tabindex="0" role="group" [attr.aria-label]="choice().title + ' rule of each collection'">
        <table>
          <thead><tr><th scope="col">Collection</th><th scope="col">{{ choice().title }}</th></tr></thead>
          <tbody>
            @for (row of ruleRows(); track row.name) {
              <tr>
                <th scope="row"><a [routerLink]="['/collections', row.name]">{{ row.name }}</a> <span class="tag">{{ row.type }}</span></th>
                <td>@if (row.rule) { <code>{{ row.rule }}</code> } @else { <span [class.open]="row.rule === '' && choice().data">{{ row.rule === '' ? choice().empty : choice().none }}</span> }</td>
              </tr>
            } @empty { <tr><td colspan="2" class="muted">No collection has this rule.</td></tr> }
          </tbody>
        </table>
      </div>
    } @else {
      @if (!diagram().tables.length) { <p class="muted">No collections yet. Create one with "+ New" on the left, or tick "System collections".</p> }
      <div class="bar">
        <div class="actions">
          <button type="button" (click)="zoomTo(zoom() - .1)" [disabled]="zoom() <= smallest" aria-label="Smaller">−</button>
          <output aria-label="Size">{{ percent() }}</output>
          <button type="button" (click)="zoomTo(zoom() + .1)" [disabled]="zoom() >= largest" aria-label="Larger">+</button>
          <button type="button" (click)="fit(smallest)">Show all</button>
        </div>
        <div class="actions">
          <label class="inline"><input type="checkbox" [checked]="allFields()" (change)="allFields.set(!allFields())" /> Every field</label>
          <label class="inline"><input type="checkbox" [checked]="system()" (change)="system.set(!system())" /> System collections</label>
        </div>
      </div>
      <div #canvas class="canvas" tabindex="0" role="region" aria-label="Diagram of the collections and their relations" [class.dragging]="dragging()"
        (wheel)="wheel($event)" (pointerdown)="grab($event)" (pointermove)="drag($event)" (pointerup)="release()" (pointercancel)="release()">
        <div #sheet class="sheet" [style.width.px]="diagram().width * zoom()" [style.height.px]="diagram().height * zoom()">
          <div class="scaled" [style.width.px]="diagram().width" [style.height.px]="diagram().height" [style.transform]="'scale(' + zoom() + ')'" [class.chosen]="active()">
            <!-- each line's text is in its field's row: "→ users" -->
            <svg aria-hidden="true" [attr.width]="diagram().width" [attr.height]="diagram().height">
              <defs>
                <marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M 0 0 L 10 5 L 0 10 z" fill="context-stroke" /></marker>
              </defs>
              @for (l of diagram().lines; track l.from + l.field) { <path [attr.d]="l.path" marker-end="url(#arrow)" /> }
            </svg>
            @for (t of diagram().tables; track t.id) {
              <section [style.left.px]="t.x" [style.top.px]="t.y" [style.width.px]="tableWidth" [style.height.px]="t.height" [class.near]="near().has(t.id)"
                (pointerenter)="active.set(t.id)" (pointerleave)="active.set('')" (focusin)="active.set(t.id)" (focusout)="active.set('')">
                <h2 [style.height.px]="headHeight"><a [routerLink]="['/collections', t.name]" draggable="false" [title]="t.name">{{ t.name }}</a> <span class="tag">{{ t.type }}</span></h2>
                <ul>
                  @for (f of t.fields; track f.name) {
                    <li [style.height.px]="rowHeight" [class.relation]="f.to">
                      <span class="name" [title]="f.name">{{ f.name }}@if (f.hidden) { <span class="tag">hidden</span> }</span>
                      @if (f.to) { <span class="kind" [title]="f.to">→ {{ f.to }}{{ f.many ? ' (many)' : '' }}</span> } @else { <span class="kind">{{ f.type }}</span> }
                    </li>
                  }
                </ul>
              </section>
            }
            @if (active()) {
              <svg aria-hidden="true" class="front" [attr.width]="diagram().width" [attr.height]="diagram().height">
                @for (l of activeLines(); track l.from + l.field) { <path [attr.d]="l.path" marker-end="url(#arrow)" /> }
              </svg>
            }
          </div>
        </div>
      </div>
      <p class="muted small-text">An arrow runs from a relation field to the collection it points to. Drag or scroll to move, and hold Ctrl while you scroll to change the size.</p>
    }
  `,
  styles: `
    h1 { font-size: 1.3rem; margin: 0; }
    header a { padding: .35rem .7rem; border-radius: .4rem; color: inherit; text-decoration: none; }
    header a:hover { background: var(--hover); }
    header a[aria-current] { background: var(--accent-soft); color: var(--accent); font-weight: 600; }
    .inline { display: inline-flex; gap: .35rem; align-items: center; }
    .small-text { font-size: .8rem; margin: .5rem 0 0; }
    output { min-width: 3rem; text-align: center; font-variant-numeric: tabular-nums; }
    .canvas { height: max(22rem, calc(100dvh - 12rem)); overflow: auto; border: 1px solid var(--line); border-radius: .5rem; background: var(--panel); cursor: grab; user-select: none; }
    .canvas:focus-visible, .table-wrap:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
    .canvas.dragging { cursor: grabbing; }
    .sheet { margin: 0 auto; overflow: hidden; }
    .scaled { position: relative; transform-origin: 0 0; }
    svg { position: absolute; inset: 0; pointer-events: none; fill: none; stroke: var(--muted); stroke-width: 1.5; }
    svg.front { stroke: var(--accent); stroke-width: 2.5; }
    .chosen svg:not(.front) { opacity: .35; }
    section { position: absolute; background: var(--bg); border-radius: .4rem; overflow: hidden; box-shadow: 0 0 0 1px var(--line); font-size: .82rem; }
    .chosen section:not(.near) { opacity: .45; }
    .chosen section.near { box-shadow: 0 0 0 2px var(--accent); }
    h2 { display: flex; align-items: center; justify-content: space-between; gap: .5rem; margin: 0; padding: 0 .6rem; font-size: .9rem; background: var(--hover); }
    h2 a { color: inherit; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    h2 a:focus-visible { outline-offset: -2px; }
    ul { list-style: none; margin: 0; padding: 0; }
    li { display: flex; align-items: center; justify-content: space-between; gap: .5rem; padding: 0 .6rem; border-top: 1px solid var(--line); white-space: nowrap; }
    .name, .kind { overflow: hidden; text-overflow: ellipsis; min-width: 0; }
    .name { flex: 0 1 auto; }
    .name .tag { margin-left: .35rem; }
    .kind { flex: 0 1 auto; max-width: 60%; color: var(--muted); }
    .relation .kind { color: var(--accent); }
    .table-wrap { overflow: auto; border: 1px solid var(--line); border-radius: .5rem; }
    table { width: 100%; border-collapse: collapse; font-size: .9rem; }
    th, td { text-align: left; vertical-align: top; padding: .5rem .7rem; border-bottom: 1px solid var(--line); }
    tbody tr:last-child > * { border-bottom: 0; }
    thead th { background: var(--panel); }
    tbody th { font-weight: 400; white-space: nowrap; }
    td { min-width: 14rem; }
    code { font-family: var(--mono); font-size: .92em; font-variant-ligatures: none; overflow-wrap: anywhere; }
    .open { font-weight: 600; color: var(--danger); }
  `,
})
export class Overview {
  readonly pb = inject(Pb);
  private readonly injector = inject(Injector);
  private readonly query = toSignal(inject(ActivatedRoute).queryParamMap);
  private readonly canvas = viewChild<ElementRef<HTMLElement>>('canvas');
  private readonly sheet = viewChild<ElementRef<HTMLElement>>('sheet');

  readonly tableWidth = TABLE_WIDTH;
  readonly headHeight = HEAD_HEIGHT;
  readonly rowHeight = ROW_HEIGHT;
  readonly smallest = .2;
  readonly largest = 1.5;
  readonly ruleChoices = RULES;

  readonly rules = computed(() => this.query()?.get('show') === 'rules');
  readonly system = signal(false);
  readonly allFields = signal(true);
  readonly choice = signal(RULES[0]);
  readonly ruleRows = computed(() => this.pb.collections().filter((c) => (this.system() || !c.system) && this.choice().has(c))
    .map((c) => ({ name: c.name, type: c.type, rule: this.choice().rule(c) })));

  readonly diagram = computed(() => relationsDiagram(this.pb.collections(), { system: this.system(), allFields: this.allFields() }));
  readonly zoom = signal(1);
  readonly percent = computed(() => `${Math.round(this.zoom() * 100)}%`);
  /** The collection under the pointer or with the focus, or ''. */
  readonly active = signal('');
  readonly activeLines = computed(() => this.diagram().lines.filter((l) => l.from === this.active() || l.to === this.active()));
  readonly near = computed(() => new Set([this.active(), ...this.activeLines().flatMap((l) => [l.from, l.to])]));
  readonly dragging = signal(false);
  private from: { x: number; y: number; left: number; top: number } | null = null;

  constructor() {
    // Once the collections are there. Readable first: a large picture starts at its top left, and "Show all" makes it fit.
    let fitted = false;
    effect(() => {
      if (fitted || !this.canvas() || !this.diagram().tables.length) return;
      fitted = true;
      this.fit(.8);
    });
  }

  /** As large as the whole picture still fits, but never under `least`. */
  fit(least: number): void {
    const box = this.canvas()?.nativeElement;
    if (!box) return;
    const { width, height } = this.diagram();
    this.zoom.set(Math.min(1, Math.max(least, Math.floor(100 * Math.min(box.clientWidth / width, box.clientHeight / height)) / 100)));
    box.scrollTo(0, 0);
  }

  /** Changes the size and keeps what is at this point of the screen (the middle without one) where it is. */
  zoomTo(wanted: number, x?: number, y?: number): void {
    const box = this.canvas()!.nativeElement, sheet = this.sheet()!.nativeElement;
    const view = box.getBoundingClientRect(), before = sheet.getBoundingClientRect(), old = this.zoom();
    const at = { x: x ?? view.left + view.width / 2, y: y ?? view.top + view.height / 2 };
    const zoom = Math.min(this.largest, Math.max(this.smallest, Math.round(wanted * 100) / 100));
    if (zoom === old) return;
    this.zoom.set(zoom);
    afterNextRender(() => {
      const after = sheet.getBoundingClientRect();
      box.scrollBy(after.left + (at.x - before.left) * zoom / old - at.x, after.top + (at.y - before.top) * zoom / old - at.y);
    }, { injector: this.injector });
  }

  /** Ctrl and the wheel, which is also what two fingers on a touchpad send. The wheel alone scrolls. */
  wheel(e: WheelEvent): void {
    if (!e.ctrlKey && !e.metaKey) return;
    e.preventDefault();
    this.zoomTo(this.zoom() * Math.exp(-Math.max(-60, Math.min(60, e.deltaY)) * .004), e.clientX, e.clientY);
  }

  // Dragging with a mouse. A finger scrolls the box by itself.
  grab(e: PointerEvent): void {
    const box = this.canvas()!.nativeElement;
    if (e.pointerType === 'mouse' && e.button === 0) this.from = { x: e.clientX, y: e.clientY, left: box.scrollLeft, top: box.scrollTop };
  }

  drag(e: PointerEvent): void {
    if (!this.from) return;
    const box = this.canvas()!.nativeElement, dx = e.clientX - this.from.x, dy = e.clientY - this.from.y;
    if (!this.dragging()) {
      if (Math.abs(dx) + Math.abs(dy) < 5) return; // still a click, perhaps on a link
      this.dragging.set(true);
      box.setPointerCapture(e.pointerId);
    }
    box.scrollTo(this.from.left - dx, this.from.top - dy);
  }

  release(): void {
    this.from = null;
    this.dragging.set(false);
  }
}
