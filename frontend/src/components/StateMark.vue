<script setup lang="ts">
/** 狀態圖示，以形狀和顏色同時區分。旁邊一律有文字，因此對輔助技術隱藏。 */
defineProps<{ tone: 'good' | 'warning' | 'bad' }>()
</script>

<template>
  <svg
    viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"
    class="size-4 shrink-0" :class="{ good: 'text-success', warning: 'text-warning', bad: 'text-destructive' }[tone]"
  >
    <path v-if="tone === 'good'" d="m2.5 8.5 3.5 4 7.5-9" />
    <path v-else-if="tone === 'warning'" d="M8 2 1.5 13.5h13zM8 7v2.5" />
    <path v-else d="m3.5 3.5 9 9m0-9-9 9" />
  </svg>
</template>
