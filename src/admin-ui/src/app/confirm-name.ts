import { Component, ElementRef, input, OnInit, output, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';

/** Asks before something that can't be undone: the button works once the name is typed, as in PocketBase's admin UI. */
@Component({
  selector: 'sb-confirm-name',
  imports: [FormsModule],
  template: `
    <dialog #dialog aria-labelledby="confirm-name-title" (close)="cancelled.emit()">
      <form class="form" (ngSubmit)="confirm()">
        <h1 id="confirm-name-title">{{ title() }}</h1>
        <p>{{ text() }}</p>
        <label>Type {{ word() }} to confirm
          <input name="confirmName" [(ngModel)]="typed" autocomplete="off" autocapitalize="none" spellcheck="false" autofocus /></label>
        <div class="actions">
          <button type="button" (click)="dialog.close()">Cancel</button>
          <button type="submit" class="danger" [disabled]="typed !== word()">{{ action() }}</button>
        </div>
      </form>
    </dialog>
  `,
  styles: `
    dialog { width: min(28rem, 95vw); }
    .form { display: grid; gap: .9rem; }
    h1 { margin: 0; font-size: 1.1rem; }
    p { margin: 0; }
    .actions { justify-content: flex-end; }
  `,
})
export class ConfirmName implements OnInit {
  readonly title = input.required<string>();
  readonly text = input.required<string>();
  readonly word = input.required<string>();
  readonly action = input.required<string>();
  readonly confirmed = output<void>();
  readonly cancelled = output<void>();
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  typed = '';

  ngOnInit(): void {
    queueMicrotask(() => this.dialog().nativeElement.showModal());
  }

  confirm(): void {
    if (this.typed === this.word()) this.confirmed.emit();
  }
}
