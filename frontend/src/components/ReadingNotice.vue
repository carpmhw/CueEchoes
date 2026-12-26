<script setup lang="ts">
import { advice, formatTime, type Reading } from '@/ntfy'
import StateMark from './StateMark.vue'

/** 清單取不到最新資料時的說明，正常時不顯示。舊資料必須標明時間，否則會被當成現況。 */
defineProps<{ reading: Reading<unknown> }>()
</script>

<template>
  <div v-if="reading.state !== 'ok'" class="mb-4 flex gap-2.5 rounded-md border bg-card p-3">
    <StateMark tone="bad" class="mt-1.5" />
    <div>
      <p class="font-bold">{{ reading.reason }}</p>
      <p>{{ advice[reading.state] }}</p>
      <p v-if="reading.lastSuccessAt" class="mt-1">以下是 <span class="tabular-nums">{{ formatTime(reading.lastSuccessAt) }}</span> 的資料，可能已經變更。</p>
      <p v-else class="mt-1">沒有先前的資料可以顯示，這不代表清單是空的。</p>
    </div>
  </div>
</template>
