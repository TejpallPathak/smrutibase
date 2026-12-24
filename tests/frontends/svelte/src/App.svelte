<script>
  import { onMount } from 'svelte';
  import PocketBase from 'pocketbase';
  import { apiUrlFromPage, publish, runScenario } from '../../shared/scenario.js';

  let steps = $state([]);
  const passed = $derived(steps.filter((s) => s.ok).length);
  onMount(async () => publish(await runScenario(PocketBase, apiUrlFromPage(), (s) => (steps = s))));
</script>

<main>
  <h1>Svelte ({passed}/{steps.length})</h1>
  <ul>
    {#each steps as s (s.name)}
      <li>{s.ok ? 'PASS' : 'FAIL'} {s.name} ({s.detail})</li>
    {/each}
  </ul>
</main>
