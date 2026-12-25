<script setup lang="ts">
import { computed } from 'vue'
import { manuals, manualVersion } from '@/manuals'
import type { Capability } from '@/ntfy'
import StateMark from './StateMark.vue'

const props = defineProps<{ title: string; capabilities: Capability[] }>()
const available = computed(() => props.capabilities.filter((capability) => capability.enabled).length)
</script>

<template>
  <details class="border-t last:border-b">
    <summary class="min-h-10 cursor-pointer py-2 pointer-coarse:min-h-11">
      <span class="font-bold">{{ title }}</span>
      <span class="ml-3 text-muted-foreground tabular-nums">{{ available }} 項支援，{{ capabilities.length - available }} 項停用</span>
    </summary>
    <ul class="grid gap-2.5 pb-4 pl-4">
      <li v-for="capability in capabilities" :key="capability.id" class="flex gap-2.5">
        <StateMark :tone="capability.enabled ? 'good' : 'bad'" class="mt-1.5" />
        <div class="min-w-0">
          <p>{{ capability.title }}<span class="sr-only">：{{ capability.enabled ? '支援' : '停用' }}</span></p>
          <p v-if="capability.reason" class="text-muted-foreground">{{ capability.reason }}</p>
          <details v-if="capability.manual && manuals[capability.manual]">
            <summary class="w-fit cursor-pointer text-primary underline underline-offset-4 pointer-coarse:py-2">改用指令操作（ntfy {{ manualVersion }}）</summary>
            <p class="mt-2">在執行 ntfy 的主機上操作，後台不會執行這些指令。</p>
            <pre class="my-2 rounded-md border bg-card p-3 text-sm whitespace-pre-wrap wrap-anywhere" translate="no"><code>{{ manuals[capability.manual]!.commands }}</code></pre>
            <p>{{ manuals[capability.manual]!.note }}</p>
          </details>
        </div>
      </li>
    </ul>
  </details>
</template>
