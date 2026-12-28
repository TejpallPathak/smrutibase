import { Component, computed, effect, ElementRef, inject, input, signal, untracked, viewChild } from '@angular/core';
import { CollectionModel } from 'pocketbase';
import { Newest } from './newest';
import { errorText, Pb } from './pb';
import { cleanPasted, escapeHtml, safeAddress, tidy } from './rich-text-html';

interface Tool { id: string; title: string; icon: string; run: () => void; on?: () => boolean; off?: () => boolean; }
interface Media { url: string; name: string; thumb: string; kind: 'image' | 'video' | 'audio'; }

const STYLES: readonly (readonly [string, string])[] = [
  ['p', 'Paragraph'], ['h1', 'Heading 1'], ['h2', 'Heading 2'], ['h3', 'Heading 3'], ['h4', 'Heading 4'], ['h5', 'Heading 5'], ['h6', 'Heading 6'], ['blockquote', 'Quote'], ['pre', 'Code'],
];
const KINDS: readonly (readonly [RegExp, Media['kind']])[] = [[/\.(png|jpe?g|gif|webp|svg|avif)$/i, 'image'], [/\.(mp4|webm|ogv|mov|m4v)$/i, 'video'], [/\.(mp3|ogg|wav|m4a|flac|aac)$/i, 'audio']];
/** The page in the frame. The admin UI's colours don't reach into it. */
const PAGE = `<!doctype html><html><head><meta charset="utf-8"><meta name="sb-editor"><base target="_blank"><style>
  :root { color-scheme: light dark; } html { height: 100%; }
  body { box-sizing: border-box; min-height: 100%; margin: 0; padding: .75rem; font: 15px/1.5 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; background: #fff; color: #1d2330; overflow-wrap: anywhere; }
  body:focus { outline: none; } body > :first-child { margin-top: 0; }
  img, video { max-width: 100%; height: auto; } a { color: #2f5bd3; }
  td, th { border: 1px solid #b9bfcb; padding: .3rem .5rem; min-width: 2rem; }
  pre { background: #f5f6f8; padding: .6rem; border-radius: .4rem; overflow: auto; white-space: pre-wrap; }
  blockquote { margin-inline: 0; padding-inline-start: .8rem; border-inline-start: 3px solid #b9bfcb; }
  @media (prefers-color-scheme: dark) { body { background: #14171d; color: #e4e7ee; } a { color: #7d9cf5; } pre { background: #232833; } td, th, blockquote { border-color: #4a5262; } }
</style></head><body></body></html>`;
const icon = (path: string): string => `M${path}`;

/**
 * Edits an editor field's HTML as text. It uses the browser's own editing, so markup it doesn't know stays as it is, and
 * a text nobody changed is saved as it was.
 *
 * The text comes from the app's users, so it must never run code here, in a superuser's browser: it lives in a frame whose
 * sandbox has no allow-scripts, and the page's Content-Security-Policy (Api/AdminUi.cs) allows none but the UI's own.
 */
@Component({
  selector: 'sb-rich-text',
  template: `
    <div class="editor" [class.full]="full()" (keydown.escape)="escape($event)">
      @if (!readOnly()) {
        <div class="tools">
          @if (!source()) {
            <select aria-label="Style" [value]="block()" (change)="setBlock($any($event.target).value)">
              @if (!known()) { <option value="" selected>Other</option> }
              @for (s of styles; track s[0]) { <option [value]="s[0]" [selected]="s[0] === block()">{{ s[1] }}</option> }
            </select>
          }
          <div role="toolbar" [attr.aria-label]="'Format ' + name()" (keydown)="move($event)">
            @for (group of source() ? [viewTools] : toolGroups; track $index) {
              <span role="group">
                @for (t of group; track t.id) {
                  <button type="button" [title]="t.title" [attr.aria-label]="t.title" [attr.aria-pressed]="t.on ? t.on() : null" [attr.aria-disabled]="t.off?.() || null"
                    [tabIndex]="t.id === stop() ? 0 : -1" (focus)="focused.set(t.id)" (click)="t.off?.() || t.run()">
                    <svg aria-hidden="true" viewBox="0 0 16 16"><path [attr.d]="t.icon" /></svg>
                  </button>
                }
              </span>
            }
          </div>
          @if (!source()) {
            <label class="colour" title="Text colour"><span>A</span><input type="color" aria-label="Text colour" value="#c4314b" (change)="colour('foreColor', $event)" /></label>
            <label class="colour" title="Background colour"><span class="mark">A</span><input type="color" aria-label="Background colour" value="#fff2a8" (change)="colour('hiliteColor', $event)" /></label>
          }
        </div>
        @if (panel() === 'link') {
          <div class="panel" role="group" aria-label="Link">
            <input #first type="text" inputmode="url" aria-label="Address" placeholder="https://example.com" [value]="address()" (input)="address.set($any($event.target).value)" (keydown.enter)="enter($event, setLink)" />
            <label class="inline"><input type="checkbox" [checked]="newTab()" (change)="newTab.set(!newTab())" /> in a new tab</label>
            <button type="button" (click)="setLink()">Set</button>
            @if (state().link) { <button type="button" (click)="run('unlink'); panel.set('')">Remove</button> }
          </div>
        }
        @if (panel() === 'media') {
          <div class="panel" role="group" aria-label="Picture, video or sound">
            <input #first type="text" inputmode="url" aria-label="Address" placeholder="Address of a picture" [value]="address()" (input)="address.set($any($event.target).value)" (keydown.enter)="enter($event, setPicture)" />
            <input type="text" aria-label="Description" placeholder="Description, for people who can't see it" [value]="description()" (input)="description.set($any($event.target).value)" (keydown.enter)="enter($event, setPicture)" />
            <button type="button" (click)="setPicture()">Insert</button>
            <label class="file">or from this computer <input type="file" accept="image/*" aria-label="From this computer" (change)="fromComputer($any($event.target).files)" /></label>
            @if (sources().length) {
              <label class="file">or from a collection
                <select aria-label="From a collection" (change)="listFiles($any($event.target).value)">
                  <option value="">—</option>
                  @for (c of sources(); track c.id) { <option [value]="c.name">{{ c.name }}</option> }
                </select>
              </label>
            }
            @if (files(); as list) {
              <ul class="media">
                @for (m of list; track m.url) {
                  <li><button type="button" [title]="m.name" (click)="insertMedia(m)">@if (m.kind === 'image') { <img [src]="m.thumb" alt="" width="64" height="64" loading="lazy" /> } <span>{{ m.name }}</span></button></li>
                } @empty { <li class="muted">No pictures, videos or sounds in its latest 50 records.</li> }
              </ul>
            }
          </div>
        }
        @if (panel() === 'table' && !state().table) {
          <div class="panel" role="group" aria-label="New table">
            <label class="inline">Rows <input #first #rows type="number" min="1" max="50" value="3" (keydown.enter)="enter($event, insertTable)" /></label>
            <label class="inline">Columns <input #columns type="number" min="1" max="20" value="3" (keydown.enter)="enter($event, insertTable)" /></label>
            <button type="button" (click)="insertTable()">Insert</button>
          </div>
        }
        @if (state().table && !source()) {
          <div class="panel" role="group" aria-label="This table">
            <button type="button" (click)="changeTable('row')">Add a row</button>
            <button type="button" (click)="changeTable('column')" [disabled]="state().merged">Add a column</button>
            <button type="button" (click)="changeTable('-row')">Delete the row</button>
            <button type="button" (click)="changeTable('-column')" [disabled]="state().merged">Delete the column</button>
          </div>
        }
        @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
      }
      <div class="view" [hidden]="source()"><iframe #frame sandbox="allow-same-origin" [title]="'Text of ' + name()"></iframe></div>
      @if (source()) {
        <textarea #code class="view" spellcheck="false" [attr.aria-label]="'HTML of ' + name()" [attr.name]="name()" [readOnly]="readOnly()" [value]="text()"></textarea>
      }
      @if (page()) { <p class="muted note">This text is a whole page with its own head, so it is shown as HTML.</p> }
      @if (elsewhere()) { <p class="muted note">Pictures from other servers are in the text, but they are not loaded here.</p> }
    </div>
  `,
  styles: `
    .editor { display: grid; grid-template-columns: minmax(0, 1fr); border: 1px solid var(--line); border-radius: .4rem; background: var(--bg); }
    .editor:focus-within { border-color: var(--accent); }
    .editor.full { position: fixed; inset: 0; z-index: 5; border-radius: 0; border: 0; grid-template-rows: auto; align-content: start; }
    .editor.full .view { height: calc(100dvh - 7rem); resize: none; }
    .tools { display: flex; flex-wrap: wrap; align-items: center; gap: .35rem; padding: .35rem; border-bottom: 1px solid var(--line); background: var(--panel); border-radius: .4rem .4rem 0 0; }
    .tools select { padding: .25rem .4rem; }
    [role=toolbar] { display: contents; }
    [role=group]:not(.panel) { display: inline-flex; gap: .1rem; padding-right: .35rem; border-right: 1px solid var(--line); }
    .tools button { display: inline-grid; place-items: center; min-width: 1.9rem; min-height: 1.9rem; padding: 0; background: none; border-color: transparent; }
    .tools button:hover { background: var(--hover); }
    .tools button[aria-pressed=true] { background: var(--accent-soft); color: var(--accent); border-color: currentColor; }
    .tools button[aria-disabled] { opacity: .45; cursor: default; }
    @media (pointer: coarse) { .tools button { min-width: 2.4rem; min-height: 2.4rem; } }
    svg { width: 1.05rem; height: 1.05rem; fill: none; stroke: currentColor; stroke-width: 1.5; stroke-linecap: round; stroke-linejoin: round; }
    .colour { display: inline-flex; align-items: center; gap: .15rem; font-weight: 600; cursor: pointer; }
    .colour input { width: 1.6rem; height: 1.6rem; padding: 0; border: 0; background: none; cursor: pointer; }
    .colour .mark { background: var(--accent-soft); padding: 0 .2rem; border-radius: .2rem; }
    .panel { display: flex; flex-wrap: wrap; align-items: center; gap: .5rem; padding: .5rem; border-bottom: 1px solid var(--line); font-size: .9rem; }
    .panel input[type=text] { flex: 1 1 14rem; min-width: 0; }
    .panel input[type=number] { width: 4.5rem; }
    .inline, .file { display: inline-flex; flex-wrap: wrap; align-items: center; gap: .35rem; min-width: 0; }
    .file input { max-width: min(15rem, 100%); }
    .media { flex-basis: 100%; display: grid; grid-template-columns: repeat(auto-fill, minmax(6rem, 1fr)); gap: .4rem; max-height: 14rem; overflow: auto; list-style: none; margin: 0; padding: 0; }
    .media button { width: 100%; height: 100%; display: grid; justify-items: center; gap: .2rem; padding: .3rem; font-size: .75rem; }
    .media img { object-fit: cover; border-radius: .3rem; }
    .media span { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .view { height: 17rem; min-height: 6rem; resize: vertical; overflow: hidden; }
    .view[hidden] { display: none; }
    iframe { display: block; width: 100%; height: 100%; border: 0; }
    textarea { width: 100%; border: 0; border-radius: 0; overflow: auto; }
    .note { margin: 0; padding: .35rem .6rem; font-size: .8rem; border-top: 1px solid var(--line); }
    .error { padding: 0 .6rem; }
  `,
})
export class RichText {
  private readonly pb = inject(Pb);
  readonly name = input.required<string>();
  /** The HTML to begin with. Read the result with read(). */
  readonly start = input('');
  readonly readOnly = input(false);
  /** Leave this server's own address out of links and pictures (the field's convertURLs). */
  readonly convertUrls = input(false);
  private readonly frame = viewChild.required<ElementRef<HTMLIFrameElement>>('frame');
  private readonly code = viewChild<ElementRef<HTMLTextAreaElement>>('code');
  private readonly first = viewChild<ElementRef<HTMLInputElement>>('first');
  private readonly rows = viewChild<ElementRef<HTMLInputElement>>('rows');
  private readonly columns = viewChild<ElementRef<HTMLInputElement>>('columns');

  readonly styles = STYLES;
  readonly source = signal(false);
  readonly full = signal(false);
  /** The HTML as it was before the browser read it, and what the browser made of it. */
  readonly text = signal('');
  private untouched = '';
  /** A whole page: the frame would lose its head, so only its HTML can be edited. */
  readonly page = computed(() => /<(!doctype|html|head|body)\b/i.test(this.text()));
  readonly elsewhere = signal(false);
  readonly state = signal({ bold: false, italic: false, underline: false, strike: false, bullets: false, numbers: false, center: false, right: false, rtl: false, link: false, table: false, merged: false });
  readonly block = signal('p');
  readonly known = computed(() => STYLES.some(([tag]) => tag === this.block()));
  readonly panel = signal<'' | 'link' | 'media' | 'table'>('');
  readonly address = signal('');
  readonly newTab = signal(false);
  readonly description = signal('');
  readonly files = signal<Media[] | null>(null);
  readonly error = signal('');
  /** Collections with files that anybody can open by their address. */
  readonly sources = computed((): CollectionModel[] => this.pb.collections().filter((c) => c.fields.some((f) => f.type === 'file' && !f['protected'] && !f.hidden)));
  readonly focused = signal('');

  readonly viewTools: Tool[] = [
    { id: 'html', title: 'HTML', icon: icon('5 4 1.5 8 5 12M11 4l3.5 4L11 12M9 3 7 13'), run: () => this.toggleSource(), on: () => this.source(), off: () => this.page() },
    { id: 'full', title: 'Full screen', icon: icon('6 2H2v4M10 2h4v4M6 14H2v-4M10 14h4v-4'), run: () => this.full.set(!this.full()), on: () => this.full() },
  ];
  readonly toolGroups: Tool[][] = [
    [
      { id: 'bold', title: 'Bold', icon: icon('4.5 2.5h4a2.6 2.6 0 0 1 0 5.2h-4zM4.5 7.7h4.8a2.8 2.8 0 0 1 0 5.8H4.5z'), run: () => this.run('bold'), on: () => this.state().bold },
      { id: 'italic', title: 'Italic', icon: icon('7 2.5h5M4 13.5h5M10 2.5 6 13.5'), run: () => this.run('italic'), on: () => this.state().italic },
      { id: 'underline', title: 'Underline', icon: icon('4 2v5a4 4 0 0 0 8 0V2M3.5 14h9'), run: () => this.run('underline'), on: () => this.state().underline },
      { id: 'strike', title: 'Strikethrough', icon: icon('2 8h12M11.5 4.5C11 3 9.7 2.5 8 2.5c-2 0-3.5 1-3.5 2.6M4.5 11c.4 1.6 1.7 2.5 3.5 2.5 2.2 0 3.6-1 3.6-2.7'), run: () => this.run('strikeThrough'), on: () => this.state().strike },
    ],
    [
      { id: 'bullets', title: 'Bullet list', icon: icon('6 4h8M6 8h8M6 12h8M2.5 4h.01M2.5 8h.01M2.5 12h.01'), run: () => this.keepCaret('insertUnorderedList'), on: () => this.state().bullets },
      { id: 'numbers', title: 'Numbered list', icon: icon('7 4h7M7 8h7M7 12h7M2 3l1.2-.8V6M2 10.2c.4-.9 2-.8 2 .2 0 .8-1.3 1.3-2 2.4h2.2'), run: () => this.keepCaret('insertOrderedList'), on: () => this.state().numbers },
      { id: 'outdent', title: 'Less indent', icon: icon('2 3h12M8 8h6M2 13h12M5 6 2.5 8 5 10'), run: () => this.run('outdent') },
      { id: 'indent', title: 'More indent', icon: icon('2 3h12M8 8h6M2 13h12M2.5 6 5 8l-2.5 2'), run: () => this.run('indent') },
    ],
    [
      { id: 'left', title: 'Align left', icon: icon('2 3h12M2 6.5h7M2 10h12M2 13.5h7'), run: () => this.styled('justifyLeft'), on: () => !this.state().center && !this.state().right },
      { id: 'center', title: 'Align in the middle', icon: icon('2 3h12M4.5 6.5h7M2 10h12M4.5 13.5h7'), run: () => this.styled('justifyCenter'), on: () => this.state().center },
      { id: 'right', title: 'Align right', icon: icon('2 3h12M7 6.5h7M2 10h12M7 13.5h7'), run: () => this.styled('justifyRight'), on: () => this.state().right },
      { id: 'rtl', title: 'Right to left text', icon: icon('9 2H6.5a2.5 2.5 0 0 0 0 5H8M8 2v7M11 2v7M13 12.5H3M5 10.5l-2 2 2 2'), run: () => this.toggleDirection(), on: () => this.state().rtl },
    ],
    [
      { id: 'link', title: 'Link', icon: icon('6.5 9.5 9.5 6.5M7 4.5 8.7 2.8a3.2 3.2 0 0 1 4.5 4.5L11.5 9M9 11.5l-1.7 1.7a3.2 3.2 0 0 1-4.5-4.5L4.5 7'), run: () => this.openLink(), on: () => this.state().link },
      { id: 'media', title: 'Picture, video or sound', icon: icon('2 3h12v10H2zM2 11l3.5-3.5 3 3L10.5 8.5 14 12M10.5 5.7h.01'), run: () => this.open('media') },
      { id: 'table', title: 'Table', icon: icon('2 3h12v10H2zM2 6.5h12M2 9.8h12M6 3v10M10 3v10'), run: () => this.open('table'), off: () => this.state().table },
      { id: 'clear', title: 'Clear formatting', icon: icon('3 3h8M7 3 5.5 13M9.5 9.5l4 4M13.5 9.5l-4 4'), run: () => this.run('removeFormat') },
    ],
    [
      { id: 'undo', title: 'Undo', icon: icon('5 3 2 6l3 3M2 6h7.5a4 4 0 0 1 0 8H6'), run: () => this.run('undo') },
      { id: 'redo', title: 'Redo', icon: icon('11 3l3 3-3 3M14 6H6.5a4 4 0 0 0 0 8H10'), run: () => this.run('redo') },
    ],
    this.viewTools,
  ];
  private readonly shown = computed(() => (this.source() ? [this.viewTools] : this.toolGroups).flat());
  /** The one button that Tab reaches; the arrow keys go on from there. */
  readonly stop = computed(() => (this.shown().some((t) => t.id === this.focused()) ? this.focused() : this.shown()[0].id));

  constructor() {
    effect(() => {
      const frame = this.frame().nativeElement;
      untracked(() => {
        this.text.set(this.start());
        if (this.page()) this.source.set(true);
        frame.onload = () => { if (frame.contentDocument?.querySelector('meta[name=sb-editor]')) this.ready(frame.contentDocument); };
        frame.srcdoc = PAGE;
      });
    });
  }

  /** The HTML to save: exactly what it was when nothing changed. */
  read(): string {
    const code = this.code()?.nativeElement;
    if (this.source() && code) return code.value === this.lines(this.text()) ? this.text() : code.value;
    const body = this.doc?.body;
    if (!body || body.innerHTML === this.untouched) return this.text();
    return tidy(body, this.convertUrls() ? window.location.origin : '');
  }

  /** A text box turns every line end into \n. */
  private lines(s: string): string {
    return s.replace(/\r\n?/g, '\n');
  }

  private get doc(): Document | null {
    return this.frame().nativeElement.contentDocument;
  }

  private ready(doc: Document): void {
    this.fill();
    const body = doc.body;
    if (this.readOnly()) return;
    body.contentEditable = 'true';
    body.setAttribute('role', 'textbox');
    body.setAttribute('aria-multiline', 'true');
    body.setAttribute('aria-label', this.name());
    doc.execCommand('defaultParagraphSeparator', false, 'p');
    doc.addEventListener('selectionchange', () => this.look());
    doc.addEventListener('input', () => this.look());
    doc.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); this.openLink(); }
      if (e.key === 'Escape' && this.full()) this.full.set(false);
    });
    doc.addEventListener('paste', (e) => this.paste(e));
    doc.addEventListener('dragover', (e) => { if (e.dataTransfer?.types.includes('Files')) e.preventDefault(); });
    doc.addEventListener('drop', (e) => {
      if (!e.dataTransfer?.files.length) return;
      e.preventDefault(); // otherwise the browser would open the file
      void this.insertFiles(e.dataTransfer.files);
    });
  }

  private fill(): void {
    const body = this.doc!.body;
    body.innerHTML = this.page() ? '' : this.text() || '<p><br></p>';
    this.untouched = body.innerHTML;
    this.look();
  }

  /** What is chosen now, for the buttons. */
  private look(): void {
    const doc = this.doc!, on = (command: string): boolean => doc.queryCommandState(command);
    this.elsewhere.set([...doc.images].some((i) => /^https?:/.test(i.src) && URL.parse(i.src)?.origin !== window.location.origin));
    const at = this.at();
    const table = at?.closest('table');
    this.block.set(at?.closest('blockquote') ? 'blockquote' : String(doc.queryCommandValue('formatBlock') || 'p').toLowerCase());
    this.state.set({
      bold: on('bold'), italic: on('italic'), underline: on('underline'), strike: on('strikeThrough'), bullets: on('insertUnorderedList'), numbers: on('insertOrderedList'),
      center: on('justifyCenter'), right: on('justifyRight'), rtl: at?.closest('[dir]')?.getAttribute('dir') === 'rtl',
      link: Boolean(at?.closest('a[href]')), table: Boolean(table), merged: Boolean(table?.querySelector('[colspan], [rowspan]')),
    });
  }

  /** The element that the caret is in. */
  private at(): Element | null {
    const node = this.doc?.getSelection()?.anchorNode;
    return !node ? null : node.nodeType === 1 ? (node as Element) : node.parentElement;
  }

  run(command: string, value?: string): void {
    const doc = this.doc!;
    doc.body.focus();
    doc.execCommand(command, false, value);
    this.look();
  }

  /** For the list commands: Chrome makes the text anew and leaves the caret at its start. The text's characters stay the same. */
  private keepCaret(command: string): void {
    const doc = this.doc!, selection = doc.getSelection();
    const ends = selection?.rangeCount ? [[selection.anchorNode!, selection.anchorOffset], [selection.focusNode!, selection.focusOffset]] as const : [];
    const places = ends.map(([node, offset]) => {
      const before = doc.createRange();
      before.setStart(doc.body, 0);
      before.setEnd(node, offset);
      return { length: before.toString().length, first: offset === 0 };
    });
    const inText = ends.length > 0 && ends.every(([node]) => node.nodeType === 3 && node.textContent);
    this.run(command);
    if (!inText) return; // an empty line: the browser is right
    const find = ({ length, first }: { length: number; first: boolean }): [Node, number] | null => {
      const texts = doc.createTreeWalker(doc.body, NodeFilter.SHOW_TEXT);
      for (let sum = 0; texts.nextNode();) {
        const size = texts.currentNode.textContent!.length;
        if (first ? length < sum + size : length <= sum + size) return [texts.currentNode, length - sum];
        sum += size;
      }
      return null;
    };
    const [from, to] = places.map(find);
    if (from && to) doc.getSelection()!.setBaseAndExtent(...from, ...to);
    this.look();
  }

  /** Puts HTML in the place of an element, in one step that Undo takes back. */
  private swap(old: Element, html: string): void {
    const doc = this.doc!, range = doc.createRange(), selection = doc.getSelection()!;
    range.selectNode(old);
    doc.body.focus();
    selection.removeAllRanges();
    selection.addRange(range);
    this.run('insertHTML', html);
  }

  setBlock(tag: string): void {
    if (this.block() === 'blockquote' && tag !== 'blockquote') this.run('outdent');
    if (tag) this.run('formatBlock', tag);
  }

  /** For what needs a style: without this, browsers write old tags and attributes, such as <font> and align. */
  private styled(command: string, value?: string): void {
    this.run('styleWithCSS', 'true');
    this.run(command, value);
    this.run('styleWithCSS', 'false');
  }

  colour(command: string, e: Event): void {
    this.styled(command, (e.target as HTMLInputElement).value);
  }

  toggleDirection(): void {
    const doc = this.doc!, dir = this.state().rtl ? null : 'rtl', chosen = (): Element[] => {
      const selection = doc.getSelection();
      return selection?.rangeCount ? [...doc.body.children].filter((e) => selection.getRangeAt(0).intersectsNode(e)) : [];
    };
    if (!chosen().length) this.run('formatBlock', 'p');
    for (const e of chosen()) {
      if (dir) e.setAttribute('dir', dir);
      else e.removeAttribute('dir');
    }
    doc.body.focus();
    this.look();
  }

  toggleSource(): void {
    const html = this.read();
    this.text.set(html);
    this.panel.set('');
    this.source.set(!this.source());
    if (!this.source()) {
      if (this.page()) this.source.set(true);
      else this.fill();
    }
  }

  // ---- the row under the buttons ------------------------------------------------------------------------------------------

  open(panel: 'link' | 'media' | 'table'): void {
    this.error.set('');
    this.panel.set(this.panel() === panel ? '' : panel);
    if (panel === 'media') { this.address.set(''); this.description.set(''); this.files.set(null); }
    setTimeout(() => this.first()?.nativeElement.focus());
  }

  enter(e: Event, done: () => void): void {
    e.preventDefault(); // Enter would save the record
    done.call(this);
  }

  escape(e: Event): void {
    if (!this.panel() && !this.full()) return;
    e.preventDefault(); // Escape would close the record
    e.stopPropagation();
    if (this.panel()) { this.panel.set(''); this.doc?.body.focus(); } else this.full.set(false);
  }

  openLink(): void {
    const link = this.at()?.closest('a[href]');
    this.address.set(link?.getAttribute('href') ?? '');
    this.newTab.set(link?.getAttribute('target') === '_blank');
    this.open('link');
  }

  setLink(): void {
    const href = safeAddress(this.address()), doc = this.doc!;
    if (!href) { this.error.set('Type an address, for example https://example.com.'); return; }
    this.error.set('');
    const old = this.at()?.closest('a[href]'), tab = (a: Element): void => {
      if (this.newTab()) { a.setAttribute('target', '_blank'); a.setAttribute('rel', 'noopener'); }
      else { a.removeAttribute('target'); a.removeAttribute('rel'); }
    };
    if (old) {
      const link = old.cloneNode(true) as Element;
      link.setAttribute('href', href);
      tab(link);
      this.swap(old, link.outerHTML);
    } else if (doc.getSelection()?.isCollapsed ?? true) {
      this.run('insertHTML', `<a href="${escapeHtml(href)}"${this.newTab() ? ' target="_blank" rel="noopener"' : ''}>${escapeHtml(href)}</a>`);
    } else {
      this.run('createLink', href);
      const range = doc.getSelection()!.getRangeAt(0);
      for (const a of doc.querySelectorAll('a[href]')) if (range.intersectsNode(a) && a.getAttribute('href') === href) tab(a);
    }
    this.panel.set('');
  }

  setPicture(): void {
    const src = safeAddress(this.address());
    if (!src) { this.error.set('Type the address of a picture.'); return; }
    this.insertPicture(src, this.description());
  }

  private insertPicture(src: string, alt: string): void {
    this.error.set('');
    this.panel.set('');
    this.run('insertHTML', `<img src="${escapeHtml(src)}" alt="${escapeHtml(alt)}">`);
  }

  fromComputer(files: FileList | null): void {
    if (files?.length) void this.insertFiles(files, this.description());
  }

  /** Pictures go into the text itself, as PocketBase's editor puts them. */
  private async insertFiles(files: FileList, alt = ''): Promise<void> {
    const pictures = [...files].filter((f) => f.type.startsWith('image/'));
    if (!pictures.length) { this.error.set('Only pictures can go into the text itself. Upload other files to a file field, then pick them from its collection.'); return; }
    for (const file of pictures) {
      const url = await new Promise<string>((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(String(reader.result));
        reader.onerror = () => reject(reader.error);
        reader.readAsDataURL(file);
      }).catch(() => '');
      if (url) this.insertPicture(url, alt || file.name.replace(/\.[^.]+$/, ''));
      else this.error.set(`${file.name} can't be read.`);
    }
  }

  private readonly newest = new Newest();

  async listFiles(name: string): Promise<void> {
    const wanted = this.newest.ask();
    this.files.set(null);
    this.error.set('');
    const collection = this.sources().find((c) => c.name === name);
    if (!collection) return;
    try {
      const fields = collection.fields.filter((f) => f.type === 'file' && !f['protected'] && !f.hidden).map((f) => f.name);
      const sort = collection.fields.some((f) => f.name === 'created') ? '-created' : '';
      const { items } = await this.pb.client.collection(name).getList(1, 50, { sort, filter: fields.map((f) => `${f}:length > 0`).join(' || '), skipTotal: true });
      if (!wanted()) return;
      this.files.set(items.flatMap((r) => fields.flatMap((f) => [r[f]].flat().filter(Boolean)).flatMap((file: string) => {
        const kind = KINDS.find(([ending]) => ending.test(file))?.[1];
        return kind ? [{ kind, name: file, url: this.pb.client.files.getURL(r, file), thumb: this.pb.client.files.getURL(r, file, { thumb: '100x100' }) }] : [];
      })));
    } catch (err) {
      if (wanted()) this.error.set(errorText(err));
    }
  }

  insertMedia(m: Media): void {
    if (m.kind === 'image') { this.insertPicture(m.url, this.description()); return; }
    this.panel.set('');
    this.run('insertHTML', m.kind === 'video' ? `<video controls width="300" src="${escapeHtml(m.url)}"></video>` : `<audio controls src="${escapeHtml(m.url)}"></audio>`);
  }

  // ---- tables ---------------------------------------------------------------------------------------------------------------

  insertTable(): void {
    const count = (e: ElementRef<HTMLInputElement> | undefined, most: number): number => Math.min(most, Math.max(1, Math.floor(Number(e?.nativeElement.value)) || 1));
    const rows = count(this.rows(), 50), columns = count(this.columns(), 20);
    const doc = this.doc!, at = doc.getSelection()?.anchorNode ?? doc.body;
    const place = [...doc.querySelectorAll('table')].filter((t) => t.compareDocumentPosition(at) & Node.DOCUMENT_POSITION_FOLLOWING).length;
    this.panel.set('');
    this.run('insertHTML', `<table border="1" style="border-collapse: collapse; width: 100%;"><tbody>${`<tr>${'<td><br></td>'.repeat(columns)}</tr>`.repeat(rows)}</tbody></table>`);
    this.goTo(place, 0, 0);
  }

  /** The caret into a cell of a table, and a line after a table at the end, or nobody could write below it. */
  private goTo(table: number, row: number, column: number): void {
    const doc = this.doc!, last = doc.body.lastElementChild;
    if (last?.localName === 'table') {
      const line = doc.createElement('p');
      line.append(doc.createElement('br'));
      last.after(line);
    }
    const rows = doc.querySelectorAll('table')[table]?.rows, cells = rows?.[Math.min(row, rows.length - 1)]?.cells;
    const cell = cells?.[Math.min(column, cells.length - 1)];
    if (cell) doc.getSelection()!.collapse(cell, 0);
    this.look();
  }

  changeTable(what: 'row' | 'column' | '-row' | '-column'): void {
    const doc = this.doc!, cell = this.at()?.closest('td, th') as HTMLTableCellElement | null, table = cell?.closest('table');
    if (!cell || !table) return;
    const row = cell.closest('tr')!, y = [...table.rows].indexOf(row), x = cell.cellIndex, place = [...doc.querySelectorAll('table')].indexOf(table);
    const copy = table.cloneNode(true) as HTMLTableElement, empty = (c: Element): void => { c.innerHTML = '<br>'; };
    if (what === 'row') {
      const added = copy.rows[y].cloneNode(true) as HTMLTableRowElement;
      [...added.cells].forEach(empty);
      copy.rows[y].after(added);
    } else if (what === 'column') {
      for (const r of [...copy.rows]) {
        const beside = r.cells[Math.min(x, r.cells.length - 1)], added = beside.cloneNode(false) as Element;
        empty(added);
        beside.after(added);
      }
    } else if (what === '-row') copy.rows[y].remove();
    else for (const r of [...copy.rows]) r.cells[x]?.remove();
    const left = [...copy.rows].some((r) => r.cells.length);
    this.swap(table, left ? copy.outerHTML : '<p><br></p>');
    if (left) this.goTo(place, what === 'row' ? y + 1 : y, what === 'column' ? x + 1 : x);
  }

  // ---- the keyboard, pasting -------------------------------------------------------------------------------------------------

  /** One Tab stop for all the buttons, and the arrow keys between them. */
  move(e: KeyboardEvent): void {
    const buttons = [...(e.currentTarget as HTMLElement).querySelectorAll('button')], i = buttons.indexOf(e.target as HTMLButtonElement);
    const to = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: buttons.length - 1 }[e.key];
    if (i < 0 || to === undefined) return;
    e.preventDefault();
    buttons[(to + buttons.length) % buttons.length].focus();
  }

  private paste(e: ClipboardEvent): void {
    const data = e.clipboardData, html = data?.getData('text/html');
    if (html) {
      e.preventDefault();
      this.run('insertHTML', cleanPasted(html));
    } else if (data?.files.length) {
      e.preventDefault();
      void this.insertFiles(data.files);
    }
  }
}
