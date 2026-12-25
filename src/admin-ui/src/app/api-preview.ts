import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, ElementRef, inject, input, OnInit, output, signal, viewChild } from '@angular/core';
import { CollectionModel } from 'pocketbase';
import { apiTopics, codeParts, FILTER_OPERATORS, Language, textParts } from './api-docs';
import { Pb } from './pb';

const LANGUAGE = 'sb_api_language';
const LANGUAGES: readonly { id: Language; title: string }[] = [{ id: 'js', title: 'JavaScript' }, { id: 'dart', title: 'Dart' }, { id: 'curl', title: 'curl' }];

function storedLanguage(): Language {
  try {
    const stored = localStorage.getItem(LANGUAGE);
    return LANGUAGES.find((l) => l.id === stored)?.id ?? 'js';
  } catch {
    return 'js';
  }
}

/** How an app calls the API of one collection: examples, parameters, rules and answers (their texts: api-docs.ts). */
@Component({
  selector: 'sb-api-preview',
  imports: [NgTemplateOutlet],
  template: `
    <dialog #dialog aria-labelledby="api-title" closedby="any" (close)="closed.emit()">
      <header>
        <h2 id="api-title">API of {{ collection().name }}</h2>
        <button type="button" (click)="dialog.close()">Close</button>
      </header>
      <div class="columns">
        <nav aria-label="Topics">
          @for (group of groups(); track group.name) {
            <p class="muted small-text">{{ group.name }}</p>
            @for (t of group.topics; track t.id) {
              <button type="button" [attr.aria-current]="t.id === topic().id ? 'true' : null" (click)="open(t.id)">{{ t.title }}@if (t.off) { <span class="tag">off</span> }</button>
            }
          }
        </nav>
        <article #content tabindex="-1" aria-labelledby="api-topic">
          <h3 id="api-topic">{{ topic().title }}</h3>
          @if (topic().off) { <p class="off">{{ topic().off }}</p> }
          @for (text of topic().text; track $index) { <p><ng-container [ngTemplateOutlet]="rich" [ngTemplateOutletContext]="{ $implicit: text }" /></p> }

          <div class="example">
            <div class="bar">
              <fieldset>
                <legend class="sr-only">Language of the examples</legend>
                @for (l of languages; track l.id) {
                  <label><input type="radio" name="api-language" [value]="l.id" [checked]="l.id === language()" (change)="choose(l.id)" />{{ l.title }}</label>
                }
              </fieldset>
              <span class="copy">
                <span role="status">{{ copied() }}</span>
                <button type="button" class="small" (click)="copy()">Copy the example</button>
              </span>
            </div>
            <pre tabindex="0" aria-label="Example"><code>@for (p of example(); track $index) {<span [class]="p.kind">{{ p.text }}</span>}</code></pre>
          </div>

          @for (e of topic().endpoints; track e.method + e.path) {
            <section>
              @if (topic().endpoints.length > 1) { <h4>{{ e.title }}</h4> }
              <p class="endpoint"><strong>{{ e.method }}</strong> <code>{{ e.path }}</code></p>
              <p>{{ e.access.who }} @if (e.access.rule) { <code class="rule">{{ e.access.rule }}</code> } {{ e.access.refused }}</p>
              @for (table of [{ title: 'In the body', rows: e.body }, { title: 'In the address', rows: e.query }]; track table.title) {
                @if (table.rows?.length) {
                  <div class="table-wrap" tabindex="0" role="group" [attr.aria-label]="table.title">
                    <table>
                      <thead><tr><th scope="col">{{ table.title }}</th><th scope="col">Type</th><th scope="col">What it does</th></tr></thead>
                      <tbody>
                        @for (p of table.rows; track p.name) {
                          <tr>
                            <th scope="row"><code>{{ p.name }}</code>@if (p.required) { <span class="muted small-text"> required</span> }</th>
                            <td>{{ p.type }}</td>
                            <td>
                              <ng-container [ngTemplateOutlet]="rich" [ngTemplateOutletContext]="{ $implicit: p.text }" />
                              @if (p.name === 'filter') {
                                <details>
                                  <summary>All operators</summary>
                                  <ul>@for (o of operators; track o[0]) { <li><code>{{ o[0] }}</code> {{ o[1] }}</li> }</ul>
                                  <p>For a field with several values, these must hold for all of them. With a <code>?</code> in front, such as <code>?=</code>, one is enough.</p>
                                </details>
                              }
                            </td>
                          </tr>
                        }
                      </tbody>
                    </table>
                  </div>
                }
              }
              <h5>Answers</h5>
              @for (a of e.answers; track a.status; let first = $first) {
                <details class="answer" [open]="first">
                  <summary><span class="status" [class.good]="a.status < 300">{{ a.status }}</span> <ng-container [ngTemplateOutlet]="rich" [ngTemplateOutletContext]="{ $implicit: a.when }" /></summary>
                  @if (a.body !== null) { <pre tabindex="0" [attr.aria-label]="'Answer ' + a.status"><code>@for (p of json(a.body); track $index) {<span [class]="p.kind">{{ p.text }}</span>}</code></pre> }
                </details>
              }
            </section>
          }
          <p class="muted small-text">
            The examples use the official PocketBase SDKs:
            <a href="https://ganigeorgiev.com/pocketbase/js-sdk" target="_blank" rel="noopener">JavaScript</a>,
            <a href="https://ganigeorgiev.com/pocketbase/dart-sdk" target="_blank" rel="noopener">Dart</a>.
          </p>
        </article>
      </div>
    </dialog>
    <ng-template #rich let-text>@for (part of parts(text); track $index; let code = $odd) {@if (code) {<code>{{ part }}</code>} @else {{{ part }}}}</ng-template>
  `,
  styles: `
    dialog { width: min(70rem, 96vw); height: min(52rem, 92dvh); max-width: none; max-height: none; padding: 0; overflow: hidden; }
    dialog[open] { display: grid; grid-template-rows: auto minmax(0, 1fr); }
    header { display: flex; justify-content: space-between; align-items: center; gap: 1rem; padding: .75rem 1.25rem; border-bottom: 1px solid var(--line); }
    h2, h3, h4, h5 { margin: 0; overflow-wrap: anywhere; }
    h2 { font-size: 1.1rem; }
    h3 { font-size: 1.25rem; }
    h4 { font-size: 1.05rem; }
    h5 { font-size: .9rem; margin-top: .4rem; }
    p { margin: 0; max-width: 46rem; }
    .small-text { font-size: .8rem; }
    .columns { display: grid; grid-template-columns: 13rem minmax(0, 1fr); min-height: 0; }
    nav { overflow: auto; padding: .75rem; background: var(--panel); border-right: 1px solid var(--line); display: grid; align-content: start; gap: .1rem; }
    nav p { padding: .5rem .5rem .15rem; }
    nav button { text-align: left; border-color: transparent; padding: .35rem .5rem; display: flex; justify-content: space-between; align-items: center; gap: .5rem; }
    nav button[aria-current] { background: var(--accent-soft); color: var(--accent); font-weight: 600; }
    article { overflow: auto; overscroll-behavior: contain; padding: 1.25rem; display: grid; align-content: start; gap: .8rem; grid-template-columns: minmax(0, 1fr); }
    article:focus { outline: none; }
    .off { border: 1px solid var(--line); border-radius: .5rem; background: var(--panel); padding: .5rem .75rem; }
    .example, section { min-width: 0; }
    section { display: grid; gap: .6rem; grid-template-columns: minmax(0, 1fr); border-top: 1px solid var(--line); padding-top: .9rem; margin-top: .4rem; }
    .example .bar { margin: 0 0 .4rem; }
    fieldset { border: 0; margin: 0; padding: 0; display: flex; gap: .25rem; }
    fieldset label { display: block; position: relative; padding: .25rem .6rem; border-radius: .4rem; cursor: pointer; }
    fieldset label:hover { background: var(--hover); }
    fieldset label:has(:checked) { color: var(--accent); font-weight: 600; text-decoration: underline; text-underline-offset: .35rem; text-decoration-thickness: 2px; }
    fieldset label:has(:focus-visible) { outline: 2px solid var(--accent); outline-offset: 1px; }
    fieldset input { position: absolute; opacity: 0; inset: 0; margin: 0; cursor: pointer; }
    .copy { display: flex; align-items: center; gap: .6rem; font-size: .85rem; }
    pre { margin: 0; padding: .8rem 1rem; background: var(--panel); border: 1px solid var(--line); border-radius: .5rem; overflow: auto; font: .82rem/1.55 var(--mono); tab-size: 2; }
    pre:focus-visible, .table-wrap:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
    code { font-family: var(--mono); font-size: .92em; font-variant-ligatures: none; }
    pre code { font-size: inherit; }
    p > code, td > code, summary > code, li > code { background: var(--hover); border-radius: .25rem; padding: .05rem .25rem; overflow-wrap: anywhere; }
    .comment { color: var(--muted); }
    .text { color: var(--accent); }
    .endpoint { display: flex; gap: .6rem; align-items: baseline; flex-wrap: wrap; }
    .endpoint code { background: none; padding: 0; }
    .rule { display: inline-block; }
    .table-wrap { overflow: auto; border: 1px solid var(--line); border-radius: .5rem; }
    table { width: 100%; border-collapse: collapse; font-size: .88rem; }
    th, td { text-align: left; vertical-align: top; padding: .45rem .7rem; border-bottom: 1px solid var(--line); }
    tbody tr:last-child > * { border-bottom: 0; }
    thead th { background: var(--panel); font-weight: 600; }
    tbody th { font-weight: 400; white-space: nowrap; }
    td:nth-child(2) { white-space: nowrap; color: var(--muted); }
    td:last-child { min-width: 16rem; }
    td ul { margin: .4rem 0; padding: 0; list-style: none; display: grid; gap: .25rem; }
    summary { cursor: pointer; }
    .answer pre { margin-top: .4rem; }
    .status { display: inline-block; min-width: 2.4rem; font-weight: 600; color: var(--danger); }
    .status.good { color: var(--accent); }
    @media (max-width: 760px) {
      .columns { grid-template-columns: minmax(0, 1fr); grid-template-rows: auto minmax(0, 1fr); }
      nav { grid-auto-flow: column; justify-content: start; border-right: 0; border-bottom: 1px solid var(--line); }
      nav p { display: none; }
      nav button { white-space: nowrap; }
      article { padding: 1rem; }
    }
  `,
})
export class ApiPreview implements OnInit {
  private readonly pb = inject(Pb);
  readonly collection = input.required<CollectionModel>();
  readonly closed = output<void>();
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private readonly content = viewChild.required<ElementRef<HTMLElement>>('content');

  readonly languages = LANGUAGES;
  readonly operators = FILTER_OPERATORS;
  readonly parts = textParts;
  readonly language = signal(storedLanguage());
  readonly copied = signal('');
  private readonly topicId = signal('list');
  private timer = 0;

  readonly topics = computed(() => apiTopics(this.collection(), {
    // some tools find a server on "localhost" only at IPv6's address
    url: window.location.origin.replace('//localhost', '//127.0.0.1'),
    collections: this.pb.collections(),
    batch: this.pb.batch(),
  }));
  readonly topic = computed(() => this.topics().find((t) => t.id === this.topicId()) ?? this.topics()[0]);
  readonly groups = computed(() => (['Records', 'Sign-in'] as const)
    .map((name) => ({ name, topics: this.topics().filter((t) => t.group === name) })).filter((g) => g.topics.length));
  readonly example = computed(() => codeParts(this.topic().examples[this.language()], this.language()));

  ngOnInit(): void {
    queueMicrotask(() => this.dialog().nativeElement.showModal());
  }

  open(id: string): void {
    this.topicId.set(id);
    this.copied.set('');
    this.content().nativeElement.scrollTop = 0;
  }

  choose(language: Language): void {
    this.language.set(language);
    this.copied.set('');
    try { localStorage.setItem(LANGUAGE, language); } catch { /* storage is full or off: only this visit remembers */ }
  }

  async copy(): Promise<void> {
    clearTimeout(this.timer);
    try {
      await navigator.clipboard.writeText(this.topic().examples[this.language()]);
      this.copied.set('Copied');
    } catch {
      this.copied.set("Your browser didn't allow it"); // an address without https, or a permission
    }
    this.timer = window.setTimeout(() => this.copied.set(''), 3000);
  }

  json(body: unknown): { kind: string; text: string }[] {
    return codeParts(JSON.stringify(body, null, 2), 'json');
  }
}
