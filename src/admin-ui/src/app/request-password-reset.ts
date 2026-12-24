import { Component, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import PocketBase, { BaseAuthStore } from 'pocketbase';
import { errorText } from './pb';

/**
 * PocketBase's "Forgotten superuser password" page: emails a recovery link that opens the confirm password reset page.
 * A client of its own, so a stale superuser token can't make the request fail with 401.
 */
@Component({
  selector: 'sb-request-password-reset',
  imports: [FormsModule, RouterLink],
  template: `
    <main class="page">
      <section class="card">
        <h1>Forgotten superuser password</h1>
        @if (sentTo()) {
          <p class="ok" role="status">Check <strong>{{ sentTo() }}</strong> for the recovery link!</p>
        } @else {
          <form (ngSubmit)="submit()">
            <p>Enter the email associated with your account and we'll send you a recovery link:</p>
            <label>Email <input name="email" type="email" autocomplete="username" required autofocus [(ngModel)]="email" /></label>
            @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
            <button type="submit" class="primary" [disabled]="busy()">{{ busy() ? 'Sending…' : 'Send recovery link' }}</button>
          </form>
        }
        <a routerLink="/login">Back to login</a>
      </section>
    </main>
  `,
  styles: `
    .page { min-height: 100dvh; display: grid; place-items: center; padding: 1rem; }
    .card { width: min(24rem, 100%); display: grid; gap: .9rem; text-align: center; }
    h1 { font-size: 1.25rem; margin: 0; }
    form { display: grid; gap: .9rem; text-align: left; }
    p { margin: 0; overflow-wrap: anywhere; }
    .ok { color: var(--accent); }
  `,
})
export class RequestPasswordReset {
  private readonly client = new PocketBase(window.location.origin, new BaseAuthStore());
  email = '';
  readonly busy = signal(false);
  readonly error = signal('');
  readonly sentTo = signal('');

  async submit(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      await this.client.collection('_superusers').requestPasswordReset(this.email.trim());
      this.sentTo.set(this.email.trim());
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
