<script setup lang="ts">
import { computed, nextTick, onUnmounted, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { ApiError, describeError, type TemplateBody } from '@/api'
import TemplateProbe from '@/components/TemplateProbe.vue'
import { isUnanswered } from '@/changes'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import NotificationSettings from '@/components/NotificationSettings.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { findExample, missingExample, nameOf } from '@/examples'
import { useFetched } from '@/fetched'
import { request } from '@/session'
import { useRoute } from 'vue-router'
import { findIncompatibility } from '../../../examples/notifications/compatibility'

/** 只有基本測試會在通知中附上追蹤碼。 */
interface TestResult {
  topic: string
  published: 'accepted' | 'rejected' | 'unknown'
  publishReason: string | null
  received: boolean
  receiveReason: string | null
  trackingId: string | null
  auditSaved: boolean
  actual?: { title: string; message: string; priority: number | null; tags: string[] | null }
}

const { data, problem, pending, reload } = useFetched(() => request<{ topics: string[]; disabledReason: string | null }>('GET', '/api/test-notifications'))
const topic = ref('')
const sending = ref(false)
const sendProblem = ref('')
const result = shallowRef<TestResult>()
const resultHeading = useTemplateRef('resultHeading')
const settings = useTemplateRef('settings')
interface NotificationContent { topic: string; title: string; message: string; priority: number; tags: string[] }
const revision = ref<number>()
const templateRevision = ref<number>()
const probe = useTemplateRef('probe')
/** 從通知模板前來時要預選的登錄識別碼。只代為選擇，仍須填寫資料、預覽並確認才會發送。 */
const { template: wanted, example: wantedExample } = useRoute().query
const preferred = typeof wanted === 'string' ? wanted : undefined
/** 從通知範例前來時要帶入的資料。沒有模板的範例改填自訂通知。 */
const example = findExample(wantedExample)
/** 自訂通知的欄位由範例帶入，預覽前要套用範例的必填規則。編輯後仍成立，清除草稿或主動退出後才不成立。 */
const filled = ref(false)
/** 使用者已主動退出範例。與設定變更造成的清除分開，才不會誤報原因，也不再自動帶入。 */
const exited = ref(false)
const settled = ref(false)
const templateMode = computed(() => mode.value === 'template')
const mode = ref('basic')
const custom = computed(() => mode.value === 'custom')
const title = ref('')
const message = ref('')
const priority = ref(3)
const tags = ref('')
const preview = shallowRef<NotificationContent>()
const previewHeading = useTemplateRef('previewHeading')
const previewing = ref(false)
const invalid = ref('')
const wasCustom = ref(false)
const codeLabel = computed(() => wasCustom.value ? '追蹤碼' : '測試碼')
let generation = 0
let left = false

// 只保留本頁記憶體中的草稿；換版或離頁後舊回應不再有權更新畫面。
function clearDraft() {
  generation++
  preview.value = undefined
  title.value = message.value = tags.value = ''
  priority.value = 3
  mode.value = 'basic'
  filled.value = false
}
onUnmounted(() => { left = true; clearDraft() })
// 設定變更時先清除草稿。對應的模式從未開放變成開放時，才帶入網址指定的模板或範例；範例的 topic 只是示意，主題仍由使用者選擇。
watch([revision, templateRevision], ([customNow, templateNow], [customBefore, templateBefore]) => {
  clearDraft()
  if ((preferred || example?.template) && templateNow !== undefined && templateBefore === undefined) mode.value = 'template'
  if (!example || example.template || exited.value || customNow === undefined || customBefore !== undefined) return
  const content = example.payload as unknown as NotificationContent
  title.value = content.title
  message.value = content.message
  priority.value = content.priority
  tags.value = content.tags.join(', ')
  mode.value = 'custom'
  filled.value = true
})
watch(mode, (_, prior) => { if (prior === 'template') result.value = undefined })
watch([topic, title, message, priority, tags, mode], () => {
  generation++
  preview.value = undefined
  invalid.value = sendProblem.value = ''
}, { flush: 'sync' })

// 以 UTF-8 顯示欄位用量；完整序列化限制由後台統一判斷。
function bytes(text: string) {
  return new TextEncoder().encode(text).length
}

/** 保留目前的輸入，改依一般自訂通知的規則。先前的預覽以範例為準，因此一併作廢。 */
async function exitExample() {
  generation++
  preview.value = undefined
  invalid.value = sendProblem.value = ''
  filled.value = false
  exited.value = true
  // 按鈕隨提示消失，焦點移到規則改變的欄位。
  await nextTick()
  document.getElementById('custom-title')?.focus()
}

// 送出的內容以後台正規化後的預覽為準，編輯中的回應一律捨棄。範例的必填規則比後台嚴格，在送出前先檢查。
async function showPreview() {
  if (previewing.value || sending.value || revision.value === undefined) return
  const current = ++generation
  preview.value = undefined
  sendProblem.value = invalid.value = ''
  const missing = filled.value && findIncompatibility('root', { topic: topic.value, title: title.value, message: message.value })
  if (missing) {
    invalid.value = missing.slice('missing-'.length)
    sendProblem.value = {
      topic: '請選擇測試主題。',
      title: '範例的標題必填，不能只有空白。一般自訂通知可以省略標題，需要時請按「改用一般自訂通知」。',
      message: '範例的本文必填，不能只有空白。',
    }[invalid.value]!
    await nextTick()
    document.getElementById(`custom-${invalid.value}`)?.focus()
    return
  }
  previewing.value = true
  try {
    const response = await request<NotificationContent>('POST', '/api/test-notifications/custom/preview', {
      topic: topic.value, revision: revision.value, title: title.value, message: message.value,
      priority: priority.value, tags: tags.value.split(','),
    })
    if (current !== generation) return
    preview.value = response
    await nextTick()
    previewHeading.value?.focus()
  } catch (error) {
    if (current !== generation) return
    sendProblem.value = describeError(error)
    invalid.value = error instanceof ApiError ? error.field ?? '' : ''
    await nextTick()
    document.getElementById(`custom-${invalid.value}`)?.focus()
  } finally {
    previewing.value = false
  }
}

const outcomes = {
  accepted: { tone: 'good', label: '已接受' },
  rejected: { tone: 'bad', label: '沒有接受' },
  unknown: { tone: 'warning', label: '結果未知' },
} as const

/** 送出一次，不重試。沒有收到後台的回應時測試可能已經送出，因此顯示未知而不是失敗。 */
async function submit(template?: TemplateBody) {
  if (templateMode.value && !template) return
  if (sending.value || (custom.value && !preview.value)) return
  // 等待期間仍可改選主題，結果要屬於送出的那一個。
  const sent = topic.value
  const content = custom.value ? preview.value : undefined
  wasCustom.value = !!content || !!template
  const current = generation
  preview.value = undefined
  sending.value = true
  sendProblem.value = ''
  result.value = undefined
  try {
    const response = template ? await request<TestResult>('POST', '/api/test-notifications/template', template) : content
      ? await request<TestResult>('POST', '/api/test-notifications/custom', { ...content, revision: revision.value })
      : await request<TestResult>('POST', '/api/test-notifications', { topic: sent })
    if (left || (template && current !== generation)) return
    result.value = response ?? describeLost(sent)
  } catch (error) {
    if (left || (template && current !== generation)) return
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
  <PageHeader title="測試通知" :pending="pending" :problem="problem" :reload-disabled="templateMode && sending" @reload="if (templateMode) clearDraft(); settings?.refresh(); reload()" />
  <template v-if="data">
    <p class="mb-5">基本測試會發送固定內容與測試碼。後台會確認測試接收端是否收到，手機是否顯示通知需人工確認。</p>

    <div v-if="data.disabledReason" class="flex gap-2.5 rounded-md border bg-card p-3">
      <StateMark tone="warning" class="mt-1.5" />
      <div class="min-w-0">
        <p class="font-bold">目前不能發送測試</p>
        <p class="wrap-anywhere">{{ data.disabledReason }}</p>
      </div>
    </div>
    <p v-if="wantedExample !== undefined && !example" role="alert" class="mb-4">{{ missingExample }}</p>
    <template v-else-if="example && !example.template && settled">
      <p v-if="revision === undefined" class="mb-4 wrap-anywhere">目前不能使用自訂通知，請依部署手冊開放 TestNotifications__AllowCustom 並確認收發設定。</p>
      <p v-else-if="!filled && !exited" class="mb-4">設定已變更，範例內容已清除。請回<RouterLink to="/examples" class="text-primary underline underline-offset-4">通知範例</RouterLink>重新帶入。</p>
      <div v-else-if="filled && custom" class="mb-4 flex flex-wrap items-center gap-x-4 gap-y-2">
        <p>已帶入範例「{{ nameOf(example) }}」，標題與本文都要填寫。請選擇測試主題，預覽後再確認發送。</p>
        <Button type="button" variant="outline" class="h-auto min-h-11 max-w-full whitespace-normal" :disabled="previewing || sending" @click="exitExample">改用一般自訂通知</Button>
      </div>
    </template>
    <p v-if="(preferred || example?.template) && settled && templateRevision === undefined" class="mb-4 wrap-anywhere">目前不能使用模板測試，請依部署手冊開放 TestNotifications__AllowTemplates 並確認收發設定。</p>
    <form v-if="!data.disabledReason" class="grid grid-cols-1 gap-4 rounded-md border bg-card p-4" autocomplete="off" @submit.prevent="templateMode ? probe?.showPreview() : custom ? showPreview() : submit()">
      <fieldset v-if="revision !== undefined || templateRevision !== undefined" class="flex flex-wrap gap-x-5" :disabled="sending">
        <legend class="font-medium">通知模式</legend>
        <label class="flex min-h-11 items-center gap-2"><input v-model="mode" name="mode" type="radio" value="basic">基本測試</label>
        <label v-if="revision !== undefined" class="flex min-h-11 items-center gap-2"><input v-model="mode" name="mode" type="radio" value="custom">自訂通知</label>
        <label v-if="templateRevision !== undefined" class="flex min-h-11 items-center gap-2"><input v-model="mode" name="mode" type="radio" value="template">模板測試</label>
      </fieldset>
      <fieldset :disabled="(custom || templateMode) && sending">
        <legend class="font-medium">測試主題</legend>
        <label v-for="name in data.topics" :key="name" class="flex min-h-9 w-fit max-w-full items-center gap-2.5 pointer-coarse:min-h-11">
          <input v-model="topic" type="radio" name="topic" :value="name" required class="size-4.5 shrink-0">
          <span class="min-w-0 font-mono wrap-anywhere" translate="no">{{ name }}</span>
        </label>
      </fieldset>
      <TemplateProbe v-if="templateMode && templateRevision !== undefined" ref="probe" :topic :revision="templateRevision" :sending="sending || !!settings?.busy" :preferred :example="example?.template ? example : undefined" @confirm="submit" @invalidate="result = undefined; sendProblem = ''" />
      <fieldset v-if="custom" :disabled="sending" class="grid min-w-0 grid-cols-1 gap-3 border-t pt-4">
        <legend class="font-bold">通知內容</legend>
        <label for="custom-title">標題（{{ filled ? '範例必填' : '選填' }}）</label>
        <span id="title-size" class="text-sm tabular-nums">{{ bytes(title) }} / 256 位元組</span>
        <input id="custom-title" name="title" v-model="title" :required="filled" class="min-h-11 min-w-0 rounded-md border bg-background px-3" :aria-invalid="invalid === 'title'" :aria-describedby="invalid === 'title' ? 'title-size send-error' : 'title-size'">
        <label for="custom-message">本文</label>
        <span id="message-size" class="text-sm tabular-nums">{{ bytes(message) }} / 4096 位元組。含標題、標籤與格式的完整通知也須在 4096 位元組內。</span>
        <textarea id="custom-message" name="message" v-model="message" required rows="4" class="min-w-0 rounded-md border bg-background p-3" :aria-invalid="invalid === 'message'" :aria-describedby="invalid === 'message' ? 'message-size send-error' : 'message-size'" />
        <label for="custom-priority">優先度（1 最低，5 最高）</label>
        <select id="custom-priority" name="priority" v-model="priority" class="min-h-11 rounded-md border bg-background px-3 text-foreground">
          <option v-for="n in 5" :key="n" :value="n">{{ n }}</option>
        </select>
        <label for="custom-tags">標籤（選填）</label>
        <p id="tag-hint" class="text-sm">以半形逗號分隔，最多 8 個，每個最多 32 位元組。</p>
        <input id="custom-tags" name="tags" v-model="tags" :spellcheck="false" class="min-h-11 min-w-0 rounded-md border bg-background px-3" :aria-invalid="invalid === 'tags'" :aria-describedby="invalid === 'tags' ? 'tag-hint send-error' : 'tag-hint'">
      </fieldset>
      <p v-if="sendProblem" id="send-error" role="alert" class="text-destructive">{{ sendProblem }}</p>
      <Button v-if="custom" type="submit" variant="outline" class="justify-self-start" :disabled="previewing || sending">{{ previewing ? '正在預覽…' : '預覽通知' }}</Button>
      <section v-if="preview" id="custom-preview" class="space-y-2 border-s-4 border-primary ps-3 wrap-anywhere">
        <h2 ref="previewHeading" tabindex="-1" class="font-bold">自訂通知預覽</h2>
        <p>優先度 {{ preview.priority }}，標籤：{{ preview.tags.join('、') || '無' }}</p>
        <p class="font-bold">{{ preview.title }}</p>
        <p class="whitespace-pre-wrap">{{ preview.message }}</p>
      </section>
      <p v-if="!templateMode && topic && (!custom || preview)" class="wrap-anywhere">{{ custom ? '自訂通知' : '基本測試' }}將送往 {{ topic }}，訂閱者可能收到通知。</p>
      <div class="flex flex-wrap items-center gap-x-4 gap-y-2">
        <Button v-if="mode === 'basic'" type="submit" :aria-disabled="sending">{{ sending ? '正在等待收件…' : '發送測試' }}</Button>
        <Button v-else-if="preview" id="custom-send" type="button" @click="submit()">確認發送</Button>
        <p role="status" class="text-muted-foreground">{{ sending ? '通常幾秒內完成，沒有收到時會等待 10 秒以上。' : '' }}</p>
      </div>
    </form>

    <section v-if="result" class="mt-6" aria-labelledby="result-heading">
      <h2 id="result-heading" ref="resultHeading" tabindex="-1" class="text-lg font-bold wrap-anywhere">
        <span class="font-mono" translate="no">{{ result.topic }}</span> 的測試結果
      </h2>
      <p v-if="result.trackingId">{{ codeLabel }} <RouterLink :to="{ path: '/audit', query: { trackingId: result.trackingId } }" class="text-primary underline"><span class="font-mono font-bold wrap-anywhere" translate="no">{{ result.trackingId }}</span></RouterLink> <CopyButton :label="codeLabel" :text="result.trackingId" /></p>
      <p v-else>稍後到<RouterLink to="/audit" class="text-primary underline underline-offset-4">操作紀錄</RouterLink>，依主題與時間找這次的{{ codeLabel }}。剛斷線時可能還沒有紀錄，不代表沒有送出。</p>
      <dl class="mt-3">
        <div class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">ntfy 伺服器</dt>
          <dd>
            <p class="flex items-center gap-2 font-bold"><StateMark :tone="outcomes[result.published].tone" />{{ outcomes[result.published].label }}</p>
            <p v-if="result.publishReason">{{ result.publishReason }}</p>
            <div v-if="result.actual" class="mt-3 space-y-1 wrap-anywhere">
              <h3 class="font-bold">ntfy 實際結果</h3>
              <p>{{ result.actual.title }}</p>
              <p class="whitespace-pre-wrap">{{ result.actual.message }}</p>
              <p>優先度 {{ result.actual.priority ?? '無法判定' }}，標籤：{{ result.actual.tags ? result.actual.tags.join('、') || '無' : '無法判定' }}</p>
            </div>
          </dd>
        </div>
        <div class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">測試接收端</dt>
          <dd>
            <p class="flex items-center gap-2 font-bold"><StateMark :tone="result.received ? 'good' : 'warning'" />{{ result.received ? (wasCustom ? '已收到相同識別碼的通知' : '已收到相同的測試碼') : '未驗證送達' }}</p>
            <p v-if="result.receiveReason" class="wrap-anywhere">{{ result.receiveReason }}</p>
          </dd>
        </div>
        <div v-if="result.published !== 'rejected'" class="grid gap-x-4 border-y py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">手機</dt>
          <dd v-if="wasCustom">請在手機上人工確認通知內容與時間。</dd>
          <dd v-else>後台無法得知手機是否顯示通知。請在手機上找到相同的測試碼才算完成。</dd>
        </div>
      </dl>
      <p v-if="!result.auditSaved" class="mt-3">這次的結果沒有存入操作紀錄，請自行記下{{ codeLabel }}。</p>
    </section>
    <NotificationSettings ref="settings" :locked="templateMode && sending" @available="revision = $event" @templates="templateRevision = $event; settled = true" @changed="topic = ''; result = undefined; reload()" />
  </template>
</template>
