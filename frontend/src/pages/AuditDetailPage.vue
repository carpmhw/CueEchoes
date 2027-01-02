<script setup lang="ts">
import { ref, useTemplateRef, watch } from 'vue'
import { useRoute } from 'vue-router'
import { ApiError, describeError } from '@/api'
import { Button } from '@/components/ui/button'
import { actions, decisions, outcomeLabel, type AuditEntry } from '@/audit'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import { useFetched } from '@/fetched'
import { describePermission } from '@/ntfy'
import { request } from '@/session'
import { useTime } from '@/workspace'

const showTime = useTime()
const route = useRoute()
const clock = new Intl.DateTimeFormat('zh-TW', { timeZone: 'Asia/Taipei', dateStyle: 'medium', timeStyle: 'medium' })
/** 過期事件不再顯示舊資料，仍保留回到原查詢的路徑。 */
async function detail() {
  try {
    return await request<AuditEntry>('GET', `/api/audit/${route.params.id}`)
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return null
    throw error
  }
}
const { data: entry, pending, readAt, reload, problem } = useFetched(detail)
const dialog = useTemplateRef('confirmation')
const decision = ref<keyof typeof decisions>('applied')
const saving = ref(false)
const failure = ref('')
/** 先讓管理員核實追蹤碼，預設焦點放在取消。 */
function confirm(value: keyof typeof decisions) {
  decision.value = value
  failure.value = ''
  dialog.value!.showModal()
}
/** 結論不可覆寫；以重讀的原始事件顯示結果，不自行推定儲存成功。 */
async function save() {
  if (saving.value || !entry.value?.unresolved) return
  saving.value = true
  const current = entry.value
  try {
    const review = await request<AuditEntry['review']>('POST', `/api/audit/${current.id}/review`, { decision: decision.value })
    if (entry.value === current) {
      entry.value = { ...current, review, unresolved: false }
      await reload()
    }
  } catch (error) {
    if (entry.value !== current) return
    if (error instanceof ApiError && error.status === 404) entry.value = null
    else failure.value = error instanceof ApiError && error.status === 409 ? '狀態已變更，請重新整理。'
      : error instanceof ApiError && error.status === 503 ? '無法儲存核對結論，請重新整理。' : describeError(error)
  } finally {
    saving.value = false
    dialog.value?.close()
  }
}
watch(() => route.params.id, () => {
  failure.value = ''
  entry.value = undefined
  void reload()
})
</script>

<template>
  <PageHeader title="操作詳情" :pending="pending" :problem="problem" :time="entry ? `讀取時間 ${showTime(readAt)}` : undefined" @reload="reload" />
  <p v-if="entry === null" role="alert">找不到這筆紀錄，可能已過期。</p>
  <section v-if="entry" class="mt-5 space-y-2 wrap-anywhere">
    <h2 class="text-xl font-bold">{{ actions[entry.action] ?? entry.action }}</h2>
    <p>{{ entry.action.startsWith('admin.') ? '本機管理員' : '操作對象' }}：{{ entry.username }}</p>
    <p v-if="entry.topic">主題：{{ entry.topic }} <span v-if="entry.permission">{{ describePermission(entry.permission) }}</span></p>
    <p v-if="entry.token">Token 摘要：{{ entry.token }}</p>
    <p>操作者：{{ entry.actor }}</p>
    <p>追蹤碼：<span class="font-mono">{{ entry.trackingId }}</span> <CopyButton label="追蹤碼" :text="entry.trackingId" /></p>
    <p>開始（台北）：{{ clock.format(new Date(entry.startedAt)) }}</p>
    <p>結束（台北）：{{ entry.completedAt ? clock.format(new Date(entry.completedAt)) : '尚無紀錄' }}</p>
    <p>原始結果：{{ outcomeLabel(entry) }}</p>
    <p v-if="entry.received !== null">{{ entry.received ? '測試接收端已收到' : '未驗證送達' }}</p>
    <p v-if="typeof entry.markdown === 'boolean'">格式：{{ entry.markdown ? 'Markdown' : '純文字' }}</p>
    <p v-if="typeof entry.hasIcon === 'boolean'">圖示：{{ entry.hasIcon ? '有' : '無' }}</p>
    <h2 class="border-t pt-4 text-lg font-bold">人工核對</h2>
    <p v-if="entry.review" role="status">{{ decisions[entry.review.decision] }} · {{ entry.review.reviewer }} · {{ clock.format(new Date(entry.review.reviewedAt)) }}（台北）</p>
    <p v-else>尚無核對結論</p>
    <template v-if="entry.unresolved && !problem">
      <p>請先查證。核對不會重送操作，不確定時請保留原狀。</p>
      <div class="flex flex-wrap gap-2">
        <Button v-for="(label, value) in decisions" :key="value" variant="outline" :data-decision="value"
          :disabled="pending || saving" @click="confirm(value)">{{ label }}</Button>
      </div>
      <dialog ref="confirmation" aria-labelledby="review-title" class="m-auto w-[min(28rem,calc(100%-2rem))] overscroll-contain rounded-md border bg-card p-4 text-foreground backdrop:bg-black/60" @cancel="saving && $event.preventDefault()">
        <form method="post" @submit.prevent="save">
          <h2 id="review-title" class="text-lg font-bold">確認核對結論</h2>
          <p class="my-3">追蹤碼 {{ entry.trackingId }}：{{ decisions[decision] }}。儲存後不可覆寫。</p>
          <div class="flex flex-wrap gap-2">
            <Button type="button" autofocus variant="outline" :disabled="saving" @click="dialog?.close()">取消</Button>
            <Button type="submit" :disabled="saving">{{ saving ? '儲存中…' : '確認儲存' }}</Button>
          </div>
        </form>
      </dialog>
    </template>
    <p v-if="failure" role="alert" class="text-destructive">{{ failure }}</p>
  </section>
</template>
