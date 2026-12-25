<script setup lang="ts">
import { usePreferredDark } from '@vueuse/core'
import { computed } from 'vue'
import { theme } from '@/theme'

const systemDark = usePreferredDark()
const options = computed(() => [
  { value: 'system', label: '跟隨系統', note: `目前為${systemDark.value ? '深色' : '淺色'}` },
  { value: 'light', label: '淺色' },
  { value: 'dark', label: '深色' },
])
</script>

<template>
  <h1 tabindex="-1" class="mb-6 text-2xl font-bold">設定</h1>
  <fieldset>
    <legend class="mb-1 text-lg font-bold">外觀</legend>
    <label v-for="option in options" :key="option.value" class="flex min-h-10 w-fit items-center gap-2.5 pointer-coarse:min-h-11">
      <input v-model="theme" type="radio" name="theme" :value="option.value" class="size-4.5">
      {{ option.label }}
      <span v-if="option.note" class="text-muted-foreground">{{ option.note }}</span>
    </label>
  </fieldset>
  <h2 class="mt-8 mb-1 text-lg font-bold">工作階段</h2>
  <p>閒置 30 分鐘後會自動登出。</p>
</template>
