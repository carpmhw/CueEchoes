<script setup lang="ts">
import { Button } from '@/components/ui/button'

/** 需要讀取資料的頁面共用的標題列。time 說明畫面內容是何時的資料，尚未讀到時省略。 */
defineProps<{ title: string; pending: boolean; problem: string; time?: string }>()
defineEmits<{ reload: [] }>()
</script>

<template>
  <div class="mb-6 flex flex-wrap items-center gap-x-4 gap-y-2">
    <h1 tabindex="-1" class="text-2xl font-bold">{{ title }}</h1>
    <Button variant="outline" size="sm" class="ml-auto" :aria-disabled="pending" @click="pending || $emit('reload')">重新整理</Button>
    <p role="status" class="w-full text-muted-foreground tabular-nums">
      {{ pending ? '正在讀取…' : time }}
    </p>
    <p v-if="problem" role="alert" class="w-full text-destructive">
      {{ problem }}<template v-if="time">以下是上次讀到的內容。</template>
    </p>
  </div>
</template>
