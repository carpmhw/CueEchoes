<script setup lang="ts">
import { computed } from 'vue'
import type { Capability } from '@/ntfy'
import ManualSteps from './ManualSteps.vue'
import StateMark from './StateMark.vue'

const props = defineProps<{ title: string; capabilities: Capability[] }>()
const available = computed(() => props.capabilities.filter((capability) => capability.enabled).length)
</script>

<template>
  <details class="border-t last:border-b">
    <summary class="min-h-10 cursor-pointer py-2 pointer-coarse:min-h-11">
      <span class="font-bold">{{ title }}</span>
      <span class="ml-3 text-muted-foreground tabular-nums">{{ available }} 項可用，{{ capabilities.length - available }} 項停用</span>
    </summary>
    <ul class="grid gap-2.5 pb-4 pl-4">
      <li v-for="capability in capabilities" :key="capability.id" class="flex gap-2.5">
        <StateMark :tone="capability.enabled ? 'good' : 'bad'" class="mt-1.5" />
        <div class="min-w-0">
          <p>{{ capability.title }}<span class="sr-only">：{{ capability.enabled ? '可用' : '停用' }}</span></p>
          <p v-if="capability.reason" class="text-muted-foreground wrap-anywhere">{{ capability.reason }}</p>
          <ManualSteps :anchor="capability.manual" />
        </div>
      </li>
    </ul>
  </details>
</template>
