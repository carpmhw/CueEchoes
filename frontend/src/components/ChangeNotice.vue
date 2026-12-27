<script setup lang="ts">
import { onMounted, useTemplateRef } from 'vue'
import type { ChangeResult } from '@/changes'
import CopyButton from './CopyButton.vue'
import StateMark from './StateMark.vue'

/** 變更送出後的結果。原本的按鈕可能已經消失，因此把焦點移到這裡，螢幕閱讀器也會讀出結果。 */
defineProps<{ result: ChangeResult }>()
const notice = useTemplateRef('notice')
onMounted(() => notice.value!.focus())
</script>

<template>
  <div ref="notice" tabindex="-1" class="mb-4 flex gap-2.5 rounded-md border bg-card p-3">
    <StateMark :tone="{ succeeded: 'good', failed: 'bad', unknown: 'warning' }[result.outcome] as 'good'" class="mt-1.5" />
    <div class="min-w-0">
      <p class="font-bold">{{ { succeeded: '已完成', failed: '沒有執行', unknown: '結果未知' }[result.outcome] }}</p>
      <p>{{ result.message }}</p>
      <p v-if="result.outcome === 'unknown'">
        核對前不要重做。到<RouterLink to="/audit" class="text-primary underline underline-offset-4">操作紀錄</RouterLink>可以查看這次送出的內容。
      </p>
      <p v-if="!result.auditSaved">這次的結果沒有存入操作紀錄，請自行記下追蹤碼。</p>
      <p v-if="result.trackingId">追蹤碼 <RouterLink :to="{ path: '/audit', query: { trackingId: result.trackingId } }" class="text-primary underline"><span class="font-mono wrap-anywhere" translate="no">{{ result.trackingId }}</span></RouterLink> <CopyButton label="追蹤碼" :text="result.trackingId" /></p>
    </div>
  </div>
</template>
