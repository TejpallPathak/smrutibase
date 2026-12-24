import { Component, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import PocketBase, { BaseAuthStore, getTokenPayload } from 'pocketbase';
import { errorText } from './pb';

type Mode = 'verification' | 'password-reset' | 'email-change';

const TITLES: Record<Mode, string> = {
  verification: 'Confirm verification',
  'password-reset': 'Confirm password reset',
  'email-change': 'Confirm email change',
};
const INVALID: Record<Mode, string> = {
  verification: 'Invalid or expired verification token.',
  'password-reset': 'Invalid or expired password reset token.',
  'email-change': 'Invalid or expired email change token.',
};

/**
 * The public pages that the default email templates link to ({APP_URL}/_/#/auth/confirm-.../{TOKEN}), as in PocketBase's
 * admin UI: verification is confirmed on load (with a Resend button if the token is refused); password reset and email
 * change ask for the new password or the current one. They use their own SDK client with an in-memory auth store, so
 * they never touch a superuser's or an app user's session.
 */
@Component({
  selector: 'sb-auth-confirm',
  imports: [FormsModule],
  template: `
    <main class="page">
      <section class="card">
        <h1>{{ title }}</h1>
        @if (invalid) {
          <p class="error" role="alert">{{ invalidText }}</p>
        } @else if (mode === 'verification') {
          @if (busy()) {
            <p class="muted" role="status">Please wait…</p>
          } @else if (done()) {
            <p class="ok" role="status">Successfully verified <strong>{{ email }}</strong>.</p>
          } @else if (resent()) {
            <p class="ok" role="status">Please check your email for the new verification link.</p>
          } @else {
            <p class="error" role="alert">{{ invalidText }}</p>
            @if (error()) { <p class="error">{{ error() }}</p> }
            <button type="button" (click)="resend()" [disabled]="resending()">{{ resending() ? 'Sending…' : 'Resend' }}</button>
          }
        } @else if (done()) {
          <div class="ok" role="status">
            @if (mode === 'password-reset') {
              <p>The password was successfully changed.</p>
              <p>You can go back to sign in with your new password.</p>
            } @else {
              <p>The email was successfully changed.</p>
              <p>You can go back and sign in with your new email address.</p>
            }
          </div>
        } @else {
          <form (ngSubmit)="submit()">
            @if (mode === 'password-reset') {
              <p>Type your new password for <strong>{{ email }}</strong>:</p>
              <label>New password <input name="password" type="password" autocomplete="new-password" required autofocus [(ngModel)]="password" /></label>
              <label>New password confirm <input name="passwordConfirm" type="password" autocomplete="new-password" required [(ngModel)]="passwordConfirm" /></label>
            } @else {
              <p>Type your password to confirm changing your email address to <strong>{{ newEmail }}</strong>:</p>
              <label>Password <input name="password" type="password" autocomplete="current-password" required autofocus [(ngModel)]="password" /></label>
            }
            @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
            <button type="submit" class="primary" [disabled]="busy()">{{ mode === 'password-reset' ? 'Set new password' : 'Confirm new email' }}</button>
          </form>
        }
      </section>
    </main>
  `,
  styles: `
    .page { min-height: 100dvh; display: grid; place-items: center; padding: 1rem; }
    .card { width: min(26rem, 100%); display: grid; gap: .9rem; text-align: center; }
    h1 { font-size: 1.25rem; margin: 0; }
    form { display: grid; gap: .9rem; text-align: left; }
    p { margin: 0; overflow-wrap: anywhere; }
    .ok { color: var(--accent); display: grid; gap: .4rem; }
  `,
})
export class AuthConfirm implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly client = new PocketBase(window.location.origin, new BaseAuthStore());
  readonly mode: Mode = this.route.snapshot.data['mode'];
  readonly title = TITLES[this.mode];
  readonly invalidText = INVALID[this.mode];
  private readonly token: string = this.route.snapshot.paramMap.get('token') ?? '';
  private readonly payload: Record<string, unknown> = getTokenPayload(this.token);
  readonly email = String(this.payload['email'] ?? '');
  readonly newEmail = String(this.payload['newEmail'] ?? '');
  private readonly collectionId = String(this.payload['collectionId'] ?? '');
  /** PocketBase's pages refuse a token without these claims before calling the API. */
  readonly invalid = !this.collectionId || !(this.mode === 'email-change' ? this.newEmail : this.email);
  readonly busy = signal(false);
  readonly done = signal(false);
  readonly resending = signal(false);
  readonly resent = signal(false);
  readonly error = signal('');
  password = '';
  passwordConfirm = '';

  ngOnInit(): void {
    document.title = this.title;
    this.client.autoCancellation(false);
    if (!this.invalid && this.mode === 'verification') void this.confirmVerification();
  }

  private async confirmVerification(): Promise<void> {
    this.busy.set(true);
    try {
      await this.client.collection(this.collectionId).confirmVerification(this.token);
      this.done.set(true);
    } catch {
      this.done.set(false);
    } finally {
      this.busy.set(false);
    }
  }

  async resend(): Promise<void> {
    this.resending.set(true);
    this.error.set('');
    try {
      await this.client.collection(this.collectionId).requestVerification(this.email);
      this.resent.set(true);
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.resending.set(false);
    }
  }

  async submit(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      const records = this.client.collection(this.collectionId);
      if (this.mode === 'password-reset') await records.confirmPasswordReset(this.token, this.password, this.passwordConfirm);
      else await records.confirmEmailChange(this.token, this.password);
      this.done.set(true);
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
