<script setup lang="ts">
import { computed } from 'vue'
import { compareLines } from '@/templates'

/** 兩份 YAML 的逐行差異。以符號與讀出的文字區分增減，不只靠顏色；長行會折行，不另外橫向捲動。 */
const { before, after, label } = defineProps<{ before: string; after: string; label: string }>()
const lines = computed(() => compareLines(before, after))
const marks = { same: { sign: ' ', text: '' }, added: { sign: '+', text: '新增' }, removed: { sign: '−', text: '移除' } }
</script>

<template>
  <p v-if="lines.every((line) => line.change === 'same')">{{ label }}：YAML 內容相同。</p>
  <template v-else>
    <p>{{ label }}：</p>
    <ol class="rounded-md border font-mono text-sm" :aria-label="label">
      <li v-for="(line, index) in lines" :key="index" :data-change="line.change" class="flex gap-2 px-2" :class="{ 'bg-accent text-accent-foreground': line.change === 'added', 'text-destructive': line.change === 'removed' }">
        <span aria-hidden="true" class="w-3 shrink-0 select-none">{{ marks[line.change].sign }}</span>
        <span v-if="marks[line.change].text" class="sr-only">{{ marks[line.change].text }}</span>
        <code class="min-w-0 whitespace-pre-wrap wrap-anywhere" translate="no">{{ line.text }}</code>
      </li>
    </ol>
  </template>
</template>
