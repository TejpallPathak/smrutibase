import { Component, computed, input } from '@angular/core';
import { FormsModule } from '@angular/forms';

/** A field as the collections API gives it; only the edited options change, the rest is sent back as it came. */
export type FieldData = Record<string, any>;

interface Option {
  key: string;
  label: string;
  /** int: an empty box is 0. number and date: an empty box is no limit. list: separated by commas. lines: one value a line. */
  kind: 'int' | 'number' | 'text' | 'date' | 'list' | 'lines' | 'check';
  hint?: string;
}

const DOMAINS: Option[] = [
  { key: 'onlyDomains', label: 'Only these domains', kind: 'list', hint: 'e.g. example.com, example.org' },
  { key: 'exceptDomains', label: 'All domains except', kind: 'list', hint: 'not together with the list of allowed domains' },
];

const OPTIONS: Record<string, Option[]> = {
  text: [
    { key: 'min', label: 'Min length', kind: 'int', hint: '0: no minimum' },
    { key: 'max', label: 'Max length', kind: 'int', hint: '0: 5,000 characters' },
    { key: 'pattern', label: 'Pattern', kind: 'text', hint: 'a regular expression, e.g. ^[a-z0-9]+$' },
    { key: 'autogeneratePattern', label: 'Autogenerate pattern', kind: 'text', hint: 'fills an empty value on create, e.g. [a-z0-9]{10}' },
  ],
  number: [
    { key: 'min', label: 'Min', kind: 'number', hint: 'empty: no minimum' },
    { key: 'max', label: 'Max', kind: 'number', hint: 'empty: no maximum' },
    { key: 'onlyInt', label: 'whole numbers only', kind: 'check' },
  ],
  email: DOMAINS,
  url: DOMAINS,
  date: [
    { key: 'min', label: 'Earliest', kind: 'date', hint: 'UTC, e.g. 2026-01-31 00:00:00Z' },
    { key: 'max', label: 'Latest', kind: 'date', hint: 'UTC, e.g. 2026-12-31 23:59:59Z' },
  ],
  select: [
    { key: 'values', label: 'Values', kind: 'lines', hint: 'one on each line' },
    { key: 'maxSelect', label: 'Max selected', kind: 'int', hint: '1: a single value' },
  ],
  json: [{ key: 'maxSize', label: 'Max size (bytes)', kind: 'int', hint: '0: about 1 MB' }],
  file: [
    { key: 'maxSelect', label: 'Max files', kind: 'int', hint: '1: a single file' },
    { key: 'maxSize', label: 'Max file size (bytes)', kind: 'int', hint: '0: about 5 MB' },
    { key: 'mimeTypes', label: 'Allowed file types', kind: 'list', hint: 'empty: any, e.g. image/png, application/pdf' },
    { key: 'thumbs', label: 'Thumbnail sizes', kind: 'list', hint: 'e.g. 100x100, 0x300, 480x720f' },
    { key: 'protected', label: 'protected: a download needs a file token and the view rule', kind: 'check' },
  ],
  relation: [
    { key: 'minSelect', label: 'Min records', kind: 'int', hint: '0: no minimum' },
    { key: 'maxSelect', label: 'Max records', kind: 'int', hint: '1: a single record' },
    { key: 'cascadeDelete', label: 'delete this record when a record it points to is deleted', kind: 'check' },
  ],
  editor: [
    { key: 'maxSize', label: 'Max size (bytes)', kind: 'int', hint: '0: about 5 MB' },
    { key: 'convertURLs', label: "strip the server's own domain from URLs", kind: 'check' },
  ],
  autodate: [
    { key: 'onCreate', label: 'set when the record is created', kind: 'check' },
    { key: 'onUpdate', label: 'set when the record is changed', kind: 'check' },
  ],
  password: [
    { key: 'min', label: 'Min length', kind: 'int', hint: '0: no minimum' },
    { key: 'max', label: 'Max length', kind: 'int', hint: '0: 71 characters' },
    { key: 'pattern', label: 'Pattern', kind: 'text', hint: 'a regular expression' },
    { key: 'cost', label: 'bcrypt cost', kind: 'int', hint: '0: 10' },
  ],
};

/** The options of one collection field, by its type. It edits <code>field</code> in place. */
@Component({
  selector: 'sb-field-options',
  imports: [FormsModule],
  template: `
    <div class="grid">
      @for (o of options(); track o.key) {
        @if (o.kind === 'check') {
          <label class="check"><input type="checkbox" [ngModelOptions]="alone" [ngModel]="!!field()[o.key]" (ngModelChange)="field()[o.key] = $event" [attr.name]="o.key" /> {{ o.label }}</label>
        } @else {
          <label [class.wide]="o.kind === 'lines'">{{ o.label }}
            @switch (o.kind) {
              @case ('lines') { <textarea rows="4" spellcheck="false" [ngModelOptions]="alone" [ngModel]="shown(o)" (ngModelChange)="set(o, $event)" [attr.name]="o.key"></textarea> }
              @case ('int') { <input type="number" min="0" step="1" [ngModelOptions]="alone" [ngModel]="field()[o.key]" (ngModelChange)="set(o, $event)" [attr.name]="o.key" /> }
              @case ('number') { <input type="number" step="any" [ngModelOptions]="alone" [ngModel]="field()[o.key]" (ngModelChange)="set(o, $event)" [attr.name]="o.key" /> }
              @default { <input spellcheck="false" autocapitalize="none" [ngModelOptions]="alone" [ngModel]="shown(o)" (ngModelChange)="set(o, $event)" [attr.name]="o.key" /> }
            }
            @if (o.hint) { <span class="muted small-text">{{ o.hint }}</span> }
          </label>
        }
      }
      <label class="wide">Help text <input [ngModelOptions]="alone" [(ngModel)]="field()['help']" name="help" /></label>
      @if (!system()) {
        <label class="check"><input type="checkbox" [ngModelOptions]="alone" [ngModel]="!!field()['hidden']" (ngModelChange)="field()['hidden'] = $event; field()['presentable'] = !$event && field()['presentable']" name="hidden" /> hidden: only superusers see it in the API</label>
        <label class="check"><input type="checkbox" [ngModelOptions]="alone" [ngModel]="!!field()['presentable']" (ngModelChange)="field()['presentable'] = $event" [disabled]="!!field()['hidden']" name="presentable" /> presentable: shown where records are listed for a relation</label>
      }
    </div>
  `,
  styles: `
    .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(13rem, 1fr)); gap: .6rem .9rem; align-items: start; padding: .5rem 0 .75rem; }
    .wide { grid-column: 1 / -1; }
    .check { display: flex; gap: .4rem; align-items: baseline; grid-column: 1 / -1; }
    .small-text { font-size: .8rem; }
  `,
})
export class FieldOptions {
  readonly field = input.required<FieldData>();
  /** The field's type, apart from the field itself: a change of it must show the new type's options. */
  readonly type = input.required<string>();
  readonly system = input(false);
  readonly options = computed(() => OPTIONS[this.type()] ?? []);
  /** The form around it sends the field list itself, so these boxes don't register in it. */
  readonly alone = { standalone: true };
  // What was typed into a list box, so that a comma or a new line isn't taken away while typing.
  private readonly typed: Record<string, string> = {};

  shown(o: Option): string {
    const v = this.field()[o.key];
    if (o.kind === 'list' || o.kind === 'lines') return this.typed[o.key] ?? ((v as string[] | null) ?? []).join(o.kind === 'list' ? ', ' : '\n');
    return v ?? '';
  }

  set(o: Option, value: unknown): void {
    if (o.kind === 'list' || o.kind === 'lines') {
      this.typed[o.key] = String(value ?? '');
      this.field()[o.key] = this.typed[o.key].split(o.kind === 'list' ? ',' : '\n').map((x) => x.trim()).filter(Boolean);
    } else if (o.kind === 'int') this.field()[o.key] = value === null || value === '' ? 0 : Number(value);
    else if (o.kind === 'number') this.field()[o.key] = value === null || value === '' ? null : Number(value);
    else this.field()[o.key] = value;
  }
}
