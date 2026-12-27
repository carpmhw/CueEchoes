<script setup lang="ts">
import { describePermission, type AccessRule } from '@/ntfy'
import type { Result } from '@/permissions'

/** 現況與模擬共用同一種標示，以副本身分辨識這次假設的規則。 */
defineProps<{ result: Result; simulated?: AccessRule }>()
</script>

<template>
  <p v-if="result.warning">{{ result.warning }}</p>
  <details v-if="result.candidates.length">
    <summary class="cursor-pointer py-2 font-medium hover:underline">{{ simulated ? '模擬後' : '現況' }}判斷依據（{{ result.candidates.length }}）</summary>
    <ul class="divide-y border-l-2 pl-3">
      <li v-for="{ rule, reason, warning } in result.candidates" :key="`${rule.username}/${rule.topic}`" class="py-2">
        <p><span translate="no">{{ rule.username === '*' ? '所有人（*）' : rule.username }}</span> ·
          <code translate="no">{{ rule.topic }}</code> · {{ describePermission(rule.permission) }} ·
          {{ rule === simulated ? '模擬規則' : rule.provisioned ? '設定檔' : '手動' }}</p>
        <p>{{ reason }}</p>
        <p v-if="warning">{{ warning }}</p>
      </li>
    </ul>
  </details>
</template>
