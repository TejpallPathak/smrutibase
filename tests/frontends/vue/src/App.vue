<script setup>
import { computed, onMounted, ref } from 'vue';
import PocketBase from 'pocketbase';
import { apiUrlFromPage, publish, runScenario } from '../../shared/scenario.js';

const steps = ref([]);
const passed = computed(() => steps.value.filter((s) => s.ok).length);
onMounted(async () => publish(await runScenario(PocketBase, apiUrlFromPage(), (s) => (steps.value = s))));
</script>

<template>
  <main>
    <h1>Vue ({{ passed }}/{{ steps.length }})</h1>
    <ul>
      <li v-for="s in steps" :key="s.name">{{ s.ok ? 'PASS' : 'FAIL' }} {{ s.name }} ({{ s.detail }})</li>
    </ul>
  </main>
</template>
