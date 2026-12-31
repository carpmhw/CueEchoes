<script setup lang="ts">
import { nextTick, ref, shallowRef, useTemplateRef } from 'vue'
import { describeError } from '@/api'
import { isUnanswered } from '@/changes'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import NotificationSettings from '@/components/NotificationSettings.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { request } from '@/session'

/** 一次測試的結果。trackingId 也是訊息中的測試碼，沒有收到後台回應時為 null。 */
interface TestResult {
  topic: string
  published: 'accepted' | 'rejected' | 'unknown'
  publishReason: string | null
  received: boolean
  receiveReason: string | null
  trackingId: string | null
  auditSaved: boolean
}

const { data, problem, pending, reload } = useFetched(() => request<{ topics: string[]; disabledReason: string | null }>('GET', '/api/test-notifications'))
const topic = ref('')
const sending = ref(false)
const sendProblem = ref('')
const result = shallowRef<TestResult>()
const resultHeading = useTemplateRef('resultHeading')
const settings = useTemplateRef('settings')

const outcomes = {
  accepted: { tone: 'good', label: '已接受' },
  rejected: { tone: 'bad', label: '沒有接受' },
  unknown: { tone: 'warning', label: '結果未知' },
} as const

/** 送出一次，不重試。沒有收到後台的回應時測試可能已經送出，因此顯示未知而不是失敗。 */
async function submit() {
  if (sending.value) return
  // 等待期間仍可改選主題，結果要屬於送出的那一個。
  const sent = topic.value
  sending.value = true
  sendProblem.value = ''
  result.value = undefined
  try {
    result.value = await request<TestResult | undefined>('POST', '/api/test-notifications', { topic: sent }) ?? describeLost(sent)
  } catch (error) {
    if (isUnanswered(error)) result.value = describeLost(sent)
    else sendProblem.value = describeError(error)
  } finally {
    sending.value = false
  }
  await nextTick()
  resultHeading.value?.focus()
}

/** 後台沒有回應時能確定的內容。 */
function describeLost(sent: string): TestResult {
  return {
    topic: sent, published: 'unknown', publishReason: '沒有收到後台的回應，測試可能已經送出。', received: false,
    receiveReason: '沒有收到後台的回應。', trackingId: null, auditSaved: true,
  }
}
</script>

<template>
  <PageHeader title="測試通知" :pending="pending" :problem="problem" @reload="settings?.refresh(); reload()" />
  <template v-if="data">
    <p class="mb-5">對測試主題發送一則固定內容的訊息，再由後台的測試接收端確認是否收到。手機是否顯示通知需人工確認。</p>

    <div v-if="data.disabledReason" class="flex gap-2.5 rounded-md border bg-card p-3">
      <StateMark tone="warning" class="mt-1.5" />
      <div class="min-w-0">
        <p class="font-bold">目前不能發送測試</p>
        <p class="wrap-anywhere">{{ data.disabledReason }}</p>
      </div>
    </div>
    <form v-else class="grid grid-cols-1 gap-4 rounded-md border bg-card p-4" @submit.prevent="submit">
      <fieldset>
        <legend class="font-medium">測試主題</legend>
        <label v-for="name in data.topics" :key="name" class="flex min-h-9 w-fit max-w-full items-center gap-2.5 pointer-coarse:min-h-11">
          <input v-model="topic" type="radio" name="topic" :value="name" required class="size-4.5 shrink-0">
          <span class="min-w-0 font-mono wrap-anywhere" translate="no">{{ name }}</span>
        </label>
      </fieldset>
      <p v-if="sendProblem" role="alert" class="text-destructive">{{ sendProblem }}</p>
      <div class="flex flex-wrap items-center gap-x-4 gap-y-2">
        <Button type="submit" :aria-disabled="sending">{{ sending ? '正在等待收件…' : '發送測試' }}</Button>
        <p role="status" class="text-muted-foreground">{{ sending ? '通常幾秒內完成，沒有收到時會等待 10 秒以上。' : '' }}</p>
      </div>
    </form>

    <section v-if="result" class="mt-6" aria-labelledby="result-heading">
      <h2 id="result-heading" ref="resultHeading" tabindex="-1" class="text-lg font-bold wrap-anywhere">
        <span class="font-mono" translate="no">{{ result.topic }}</span> 的測試結果
      </h2>
      <p v-if="result.trackingId">測試碼 <RouterLink :to="{ path: '/audit', query: { trackingId: result.trackingId } }" class="text-primary underline"><span class="font-mono font-bold wrap-anywhere" translate="no">{{ result.trackingId }}</span></RouterLink> <CopyButton label="測試碼" :text="result.trackingId" /></p>
      <p v-else>稍後到<RouterLink to="/audit" class="text-primary underline underline-offset-4">操作紀錄</RouterLink>，依主題與時間找這次的測試碼。剛斷線時可能還沒有紀錄，不代表沒有送出。</p>
      <dl class="mt-3">
        <div class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">ntfy 伺服器</dt>
          <dd>
            <p class="flex items-center gap-2 font-bold"><StateMark :tone="outcomes[result.published].tone" />{{ outcomes[result.published].label }}</p>
            <p v-if="result.publishReason">{{ result.publishReason }}</p>
          </dd>
        </div>
        <div class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">測試接收端</dt>
          <dd>
            <p class="flex items-center gap-2 font-bold"><StateMark :tone="result.received ? 'good' : 'warning'" />{{ result.received ? '已收到相同的測試碼' : '未驗證送達' }}</p>
            <p v-if="result.receiveReason" class="wrap-anywhere">{{ result.receiveReason }}</p>
          </dd>
        </div>
        <div v-if="result.published !== 'rejected'" class="grid gap-x-4 border-y py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">手機</dt>
          <dd>後台無法得知手機是否顯示通知。請在手機上找到相同的測試碼才算完成。</dd>
        </div>
      </dl>
      <p v-if="!result.auditSaved" class="mt-3">這次的結果沒有存入操作紀錄，請自行記下測試碼。</p>
    </section>
    <NotificationSettings ref="settings" @changed="topic = ''; result = undefined; reload()" />
  </template>
</template>
