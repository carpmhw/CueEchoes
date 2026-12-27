<script setup lang="ts">
import StateMark from '@/components/StateMark.vue'
import { useFetched } from '@/fetched'
import { formatTime } from '@/ntfy'
import { fetchTokenInventory } from '@/tokenInventory'

/**
 * 30 天內到期的 Token 摘要。掛載就會逐一查詢所有帳號，因此只在使用者要求時才放進畫面；
 * 重查時由外層換掉整個元件，不會沿用上一次的結果。
 */
const { data, problem, pending } = useFetched(fetchTokenInventory)
defineExpose({ pending })
</script>

<template>
  <p v-if="pending">正在查詢各帳號，帳號較多時需要一點時間…</p>
  <p v-else-if="problem" class="text-destructive">這次沒有查到結果。{{ problem }}</p>
  <template v-else-if="data">
    <div class="flex gap-2.5">
      <StateMark :tone="data.state === 'unavailable' ? 'bad' : data.state === 'partial' || data.counts[30] ? 'warning' : 'good'" class="mt-1.5" />
      <div class="min-w-0">
        <template v-if="data.state === 'unavailable'">
          <p class="font-bold">無法判定有沒有快到期的 Token</p>
          <p>{{ data.reason }}這不代表沒有。</p>
        </template>
        <p v-else-if="data.totalAccounts === 0" class="font-bold">ntfy 沒有一般帳號，因此沒有 Token。</p>
        <template v-else>
          <p class="font-bold tabular-nums">{{ data.state === 'partial' ? '查詢成功的帳號中，' : '' }}{{ data.counts[30] ? `${data.counts[30]} 枚 Token 在 30 天內到期` : '沒有 30 天內到期的 Token' }}</p>
          <p v-if="data.state === 'partial'" class="tabular-nums wrap-anywhere">
            {{ data.totalAccounts }} 個帳號只查到 {{ data.checkedAccounts }} 個，其餘帳號可能還有。沒有查到：<span translate="no">{{ data.failures.map(({ username }) => username).join('、') }}</span>
          </p>
          <p v-else class="tabular-nums">已查詢全部 {{ data.totalAccounts }} 個帳號，不含已過期的 Token。</p>
        </template>
        <!-- 外層會自動朗讀，因此固定用完整時間，不隨相對時間更新。 -->
        <p class="text-muted-foreground tabular-nums">查詢時間 {{ formatTime(data.asOf) }}</p>
      </div>
    </div>
  </template>
</template>
