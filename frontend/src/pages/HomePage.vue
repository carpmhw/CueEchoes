<script setup lang="ts">
import { computed } from 'vue'
import CapabilityGroup from '@/components/CapabilityGroup.vue'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import { useFetched } from '@/fetched'
import { advice, formatTime, type Capability, type Reading, type Status } from '@/ntfy'
import { request } from '@/session'

const { data, problem, pending, reload } = useFetched(async () => {
  const [status, capabilities] = await Promise.all([
    request<Status>('GET', '/api/status'),
    request<Capability[]>('GET', '/api/capabilities'),
  ])
  return { status, capabilities }
})

/** 先回答「現在能做什麼」。只有帳號與規則都完整時才算可用，能否修改另外由部署設定決定；只開放測試通知不算能修改。 */
const summary = computed(() => {
  const { manageable, health } = data.value!.status
  const writable = data.value!.capabilities.some((capability) => capability.kind === 'write' && capability.id !== 'message.publish' && capability.enabled)
  if (manageable && writable) return { tone: 'good', title: '可以查看與修改', text: '帳號與權限規則都已完整取得。能修改的項目列在下方。' } as const
  if (manageable) return { tone: 'good', title: '唯讀管理可用', text: '帳號與權限規則都已完整取得。' } as const
  if (health.state === 'notConfigured') return { tone: 'warning', title: '尚未連接 ntfy', text: '後台可以登入，但還沒有指定要管理的 ntfy。' } as const
  if (health.state === 'ok' || health.state === 'unhealthy')
    return { tone: 'warning', title: '目前只提供診斷', text: 'ntfy 有回應，但帳號或權限規則沒有完整取得，請勿以這裡的數字判斷現況。' } as const
  return { tone: 'bad', title: '無法確認 ntfy 的狀態', text: '這只代表後台查不到，不代表各服務的通知已經中斷。' } as const
})

const rows = computed(() => {
  const { health, version, users, rules } = data.value!.status
  return [
    { label: '服務', reading: health, value: health.state === 'ok' ? '正常' : health.state === 'unhealthy' ? '異常' : null },
    { label: '版本', reading: version, value: version.lastValue },
    { label: '帳號', reading: users, value: users.lastValue === null ? null : `${users.lastValue} 個` },
    { label: '權限規則', reading: rules, value: rules.lastValue === null ? null : `${rules.lastValue} 條` },
  ].map((row) => ({ ...row, current: isCurrent(row.reading) || row.reading.state === 'unhealthy' }))
})

/** 同一個原因通常影響好幾項，下一步只列一次。 */
const nextSteps = computed(() => [...new Set(rows.value.map((row) => advice[row.reading.state]).filter(Boolean))])

/** 版本未驗證仍是這次讀到的資料，其他失敗狀態則只剩舊資料。 */
function isCurrent(reading: Reading<unknown>) {
  return reading.state === 'ok' || reading.state === 'unverified'
}
</script>

<template>
  <PageHeader title="總覽" :pending="pending" :problem="problem" :time="data && `查詢時間 ${formatTime(data.status.observedAt)}`" @reload="reload" />
  <template v-if="data">
    <section class="rounded-md border bg-card p-4 md:p-5">
      <h2 class="flex items-center gap-2.5 text-xl font-bold">
        <StateMark :tone="summary.tone" class="size-5" />
        {{ summary.title }}
      </h2>
      <p class="mt-1">{{ summary.text }}</p>
      <ul v-if="nextSteps.length" class="mt-3 grid list-disc gap-1 pl-5">
        <li v-for="step in nextSteps" :key="step">{{ step }}</li>
      </ul>
    </section>

    <dl class="mt-6">
      <div v-for="row in rows" :key="row.label" class="grid gap-x-4 border-t py-3 last:border-b sm:grid-cols-[7rem_1fr]">
        <dt class="text-muted-foreground">{{ row.label }}</dt>
        <dd>
          <p class="flex items-center gap-2 text-lg font-bold tabular-nums">
            <StateMark :tone="row.reading.state === 'ok' ? 'good' : row.reading.state === 'unverified' ? 'warning' : 'bad'" />
            {{ row.current ? row.value : '無法取得' }}
          </p>
          <p v-if="row.reading.reason">{{ row.reading.reason }}</p>
          <p v-if="!row.current && row.reading.lastSuccessAt" class="text-muted-foreground tabular-nums">
            上次成功 {{ formatTime(row.reading.lastSuccessAt) }}<template v-if="row.value">，當時是 {{ row.value }}</template>
          </p>
        </dd>
      </div>
    </dl>
    <p v-if="data.status.upstream" class="mt-3 text-muted-foreground wrap-anywhere">管理的 ntfy：<span translate="no">{{ data.status.upstream }}</span></p>

    <h2 class="mt-9 text-lg font-bold">可以使用的操作</h2>
    <p class="mb-3">依這次連線的檢查結果與部署設定。修改類的操作預設停用，要逐項開放。</p>
    <CapabilityGroup title="查詢" :capabilities="data.capabilities.filter((capability) => capability.kind === 'read')" />
    <CapabilityGroup title="管理" :capabilities="data.capabilities.filter((capability) => capability.kind === 'write')" />
  </template>
</template>
