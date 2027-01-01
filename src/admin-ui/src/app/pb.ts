import { Injectable, signal } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { inject } from '@angular/core';
import PocketBase, { ClientResponseError, CollectionModel, LocalAuthStore } from 'pocketbase';

/** One SDK client for the admin, with its own auth-store key so it never mixes with an app user's session. */
@Injectable({ providedIn: 'root' })
export class Pb {
  readonly client = new PocketBase(window.location.origin, new LocalAuthStore('sb_admin_auth'));
  readonly signedIn = signal(this.isSuperuser());
  readonly collections = signal<CollectionModel[]>([]);
  /** The meta.hideControls setting: hide collection create and edit controls. */
  readonly hideControls = signal(false);
  /** The batch.enabled setting. */
  readonly batch = signal(false);

  constructor() {
    this.client.autoCancellation(false);
    this.client.authStore.onChange(() => this.signedIn.set(this.isSuperuser()));
  }

  isSuperuser(): boolean {
    return this.client.authStore.isValid && this.client.authStore.record?.collectionName === '_superusers';
  }

  async signIn(email: string, password: string): Promise<void> {
    // An expired or revoked token makes every request fail with 401, even sign-in: clear it first.
    this.client.authStore.clear();
    await this.client.collection('_superusers').authWithPassword(email, password);
    this.left = false;
  }

  /** Whether the sign-in ended because somebody asked for it. Otherwise the server ended it, as after a new password. */
  left = false;

  signOut(): void {
    this.left = true;
    this.client.authStore.clear();
    this.collections.set([]);
  }

  async loadCollections(): Promise<CollectionModel[]> {
    const list = await this.client.collections.getFullList({ batch: 200 });
    list.sort((a, b) => Number(a.system) - Number(b.system) || a.name.localeCompare(b.name));
    this.collections.set(list);
    return list;
  }

  async loadSettings(): Promise<void> {
    const s = await this.client.settings.getAll();
    this.hideControls.set(Boolean(s['meta']?.hideControls));
    this.batch.set(Boolean(s['batch']?.enabled));
  }
}

/** Validation errors as "path.to.field" -> message. Settings errors are nested ({"meta":{"appName":{...}}}). */
export function fieldErrors(err: ClientResponseError): Record<string, string> {
  const out: Record<string, string> = {};
  const walk = (node: unknown, path: string): void => {
    if (!node || typeof node !== 'object') return;
    const o = node as Record<string, unknown>;
    if (typeof o['code'] === 'string' && typeof o['message'] === 'string') { out[path] = o['message']; return; }
    for (const [k, v] of Object.entries(o)) walk(v, path ? `${path}.${k}` : k);
  };
  walk(err.response?.['data'], '');
  return out;
}

export function errorText(err: unknown): string {
  if (err instanceof ClientResponseError) {
    const fields = Object.entries(fieldErrors(err)).map(([k, v]) => `${k}: ${v}`);
    return [err.response?.['message'] ?? err.message, ...fields].filter(Boolean).join(' — ');
  }
  return err instanceof Error ? err.message : String(err);
}

export const superuserGuard: CanActivateFn = () => {
  const pb = inject(Pb);
  return pb.isSuperuser() ? true : inject(Router).parseUrl('/login');
};
