import { Component, computed, OnInit, signal } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import PocketBase from 'pocketbase';
import { apiUrlFromPage, publish, runScenario, Step } from '../../shared/scenario.js';

@Component({
  selector: 'fe-root',
  template: `
    <main>
      <h1>Angular ({{ passed() }}/{{ steps().length }})</h1>
      <ul>
        @for (s of steps(); track s.name) {
          <li>{{ s.ok ? 'PASS' : 'FAIL' }} {{ s.name }} ({{ s.detail }})</li>
        }
      </ul>
    </main>
  `,
})
class App implements OnInit {
  readonly steps = signal<Step[]>([]);
  readonly passed = computed(() => this.steps().filter((s) => s.ok).length);

  async ngOnInit(): Promise<void> {
    publish(await runScenario(PocketBase, apiUrlFromPage(), (s) => this.steps.set(s)));
  }
}

bootstrapApplication(App).catch((err) => console.error(err));
