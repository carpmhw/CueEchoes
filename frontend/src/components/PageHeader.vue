<script setup lang="ts">
import { Button } from '@/components/ui/button'
import { useWorkspace } from '@/workspace'

/** 需要讀取資料的頁面共用的標題列。time 說明畫面內容是何時的資料，尚未讀到時省略。reloadDisabled 只擋下重新整理，不顯示為讀取中。 */
defineProps<{ title: string; pending: boolean; problem: string; time?: string; reloadDisabled?: boolean }>()
defineEmits<{ reload: [] }>()
const workspace = useWorkspace()
</script>

<template>
  <div class="mb-6 flex flex-wrap items-center gap-x-4 gap-y-2">
    <h1 tabindex="-1" class="text-2xl font-bold">{{ title }}</h1>
    <Button variant="outline" size="sm" class="ml-auto" :aria-disabled="pending || reloadDisabled" @click="pending || reloadDisabled || $emit('reload')">重新整理</Button>
    <p class="flex w-full flex-wrap items-center gap-x-3 text-muted-foreground tabular-nums">
      <!-- 相對時間會自行前進，放在即時區域內會被反覆讀出，因此與讀取狀態分開。只說後台已回應：ntfy 的資料可能仍是舊的。 -->
      <span role="status" :class="{ 'sr-only': !pending }">{{ pending ? '正在讀取…' : problem ? '' : '後台已回應' }}</span>
      <template v-if="time">
        <span class="min-w-0">{{ time }}</span>
        <button type="button" class="text-primary underline underline-offset-4 pointer-coarse:min-h-11" @click="workspace.relative = !workspace.relative">{{ workspace.relative ? '改看完整時間' : '改看相對時間' }}</button>
      </template>
    </p>
    <p v-if="problem" role="alert" class="w-full text-destructive">
      {{ problem }}<template v-if="time">以下是上次讀到的內容。</template>
    </p>
  </div>
</template>
