<script setup lang="ts">
import { computed, nextTick, onUnmounted, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { ApiError, describeError, TemplateBody } from '@/api'
import { Button } from '@/components/ui/button'
import { describeIncompatibility, formatPayload, nameOf, type NotificationExample } from '@/examples'
import { useFetched } from '@/fetched'
import { iconHint, parseIcon } from '@/icon'
import { request } from '@/session'

interface Catalog {
  revision: number
  items: { id: string; name: string }[]
  examples: { templateId: string; label: string; payload: object }[]
  /** 已實測可由發送端指定的選項，沒有列出的停用。 */
  options: string[]
}
interface Preview {
  name: string; bytes: number; reason: string | null; markdown: boolean; icon: string | null
  estimate: { title: string; message: string; priority: number } | null
}
const props = defineProps<{ topic: string; revision: number; sending: boolean; preferred?: string; example?: NotificationExample }>()
const emit = defineEmits<{ confirm: [body: TemplateBody]; invalidate: [] }>()
const path = '/api/test-notifications/template'
const { data, problem, reload } = useFetched(() => request<Catalog>('GET', path + 's'))
const catalog = shallowRef<Catalog>()
const id = ref('builtin-grafana')
const examples = computed(() => catalog.value?.examples.filter(e => e.templateId === id.value) ?? [])
const names = computed(() => catalog.value?.items.filter(t => !t.id.startsWith('builtin-')) ?? [])
const payload = ref('')
const name = ref('')
/** 送出時以標頭指定，不寫入事件或模板。 */
const markdown = ref(false)
const icon = ref('')
const error = ref('')
/** 錯誤屬於哪個欄位，沒有指明時是 JSON。 */
const invalid = ref<'payload' | 'icon' | 'markdown'>('payload')
const notice = ref('')
const missing = ref(false)
/** 等待登錄模板後帶入的範例。 */
const waiting = shallowRef(props.example)
/** 編輯區目前使用的範例，送出前依它的規則檢查。按「重設內容」或改選模板後才不再套用。 */
const loaded = shallowRef<NotificationExample>()
const preview = shallowRef<Preview>()
const confirmed = shallowRef<TemplateBody>()
const busy = ref(false)
const heading = useTemplateRef('heading')
const editor = useTemplateRef('editor')
const registration = useTemplateRef('registration')
let generation = 0
let left = false
onUnmounted(() => { left = true })
watch(data, value => { if (value) catalog.value = value }, { immediate: true })
// 從通知模板前來時預選名稱，只在第一次讀到目錄時套用，之後以使用者的選擇為準。
watch(catalog, value => {
  if (!props.preferred) return
  if (value!.items.some(t => t.id === props.preferred)) id.value = props.preferred
  else missing.value = true
}, { once: true })
const available = computed(() => catalog.value?.items.find(t => t.name === waiting.value?.template))
// 只在同名模板第一次出現時自動帶入。使用者已先填寫時保留輸入，改由按鈕決定。
watch(available, (item, previous) => { if (item && !previous && !payload.value) applyExample() })

// 先改選模板再填入，改選會清空編輯區。
function applyExample() {
  const example = waiting.value!
  id.value = available.value!.id
  payload.value = formatPayload(example)
  loaded.value = example
  waiting.value = undefined
}

// 編輯、切換來源或重設後，晚到的預覽不再具有確認效力。
function invalidate() {
  generation++
  preview.value = confirmed.value = undefined
  error.value = ''
  emit('invalidate')
}
watch([payload, markdown, icon, () => props.topic, () => props.revision, catalog], invalidate, { flush: 'sync' })
watch(id, () => { payload.value = ''; loaded.value = undefined; invalidate() }, { flush: 'sync' })

// 範例只從目錄取用，重設和載入都不觸發上游讀取。重設時格式與圖示一併清空，載入範例則保留。
function load(sample?: object) {
  invalidate()
  loaded.value = undefined
  if (!sample) [markdown.value, icon.value] = [false, '']
  payload.value = sample ? JSON.stringify(sample, null, 2) : ''
  editor.value?.focus()
}

/** 顯示原因並移到有問題的欄位。 */
async function refuse(field: typeof invalid.value, reason: string) {
  invalid.value = field
  error.value = reason
  await nextTick()
  document.getElementById(field === 'payload' ? 'template-json' : `template-${field}`)?.focus()
}

// 回傳的行數含一行請求欄位，欄位位置以 UTF-8 位元組計。
async function showPreview() {
  if (busy.value || props.sending || !props.topic) return
  invalidate()
  const incompatible = loaded.value && describeIncompatibility(loaded.value, payload.value)
  if (incompatible) return refuse('payload', `與範例不相容：${incompatible}。沒有送出；這是範例的規則，不代表 ntfy 也會拒絕。要改測其他資料，請先按「重設內容」。`)
  const address = parseIcon(icon.value)
  if (address === undefined) return refuse('icon', iconHint)
  const current = generation
  const body = new TemplateBody(props.topic, props.revision, id.value, payload.value,
    { ...(markdown.value && { markdown: true }), ...(address && { icon: address }) })
  busy.value = true
  try {
    const result = await request<Preview>('POST', path + '/preview', body)
    if (left || current !== generation) return
    // 事件文字原樣嵌入請求，多餘的括號可能把內容變成選項；後台讀到的和表單不同時就不是單一物件。
    if (!!result.markdown !== markdown.value || (result.icon ?? '') !== address) return await refuse('payload', '只能是一個 JSON 物件，請檢查結尾是否有多餘的內容。')
    preview.value = result
    confirmed.value = body
    await nextTick()
    heading.value?.focus()
  } catch (e) {
    if (left || current !== generation) return
    const position = e instanceof ApiError && e.line && e.column ? `第 ${Math.max(1, e.line - 1)} 行，第 ${e.column} 欄（UTF-8 位元組）。` : ''
    const field = e instanceof ApiError && (e.field === 'icon' || e.field === 'markdown') ? e.field : 'payload'
    await refuse(field, position + describeError(e))
  } finally {
    busy.value = false
  }
}
defineExpose({ showPreview })

// 僅能確認一次，結果未知時也不自動重送。
function confirm() {
  if (!confirmed.value || props.sending || busy.value) return
  emit('confirm', confirmed.value)
  confirmed.value = undefined
}

// 目錄修訂獨立於帳號設定，衝突時請使用者重新核對。
async function change(remove?: string) {
  if (!catalog.value || busy.value || props.sending) return
  busy.value = true
  notice.value = ''
  invalidate()
  const revision = catalog.value.revision
  try {
    const updated = remove
      ? await request<Catalog>('DELETE', `${path}s/${remove}`, { revision })
      : await request<Catalog>('POST', path + 's', { revision, name: name.value })
    if (left) return
    catalog.value = updated
    if (remove === id.value) id.value = 'builtin-grafana'
    name.value = ''
    notice.value = remove ? '已解除登錄。' : '已登錄名稱，請試送確認上游輸出。'
  } catch (e) {
    notice.value = describeError(e)
    if (e instanceof ApiError && e.status === 409) await reload()
  } finally {
    busy.value = false
  }
  await nextTick()
  registration.value?.focus()
}
</script>

<template>
  <p v-if="problem" role="alert">{{ problem }}</p>
  <fieldset v-if="catalog" class="grid min-w-0 grid-cols-1 gap-3 border-t pt-3" :disabled="sending">
    <legend class="font-bold">模板測試</legend>
    <p v-if="missing">指定的模板已解除登錄，請重新選擇。</p>
    <div v-if="waiting && available" class="flex flex-wrap items-center gap-2">
      <p>{{ waiting.template }} 已登錄，目前的內容仍保留。</p>
      <Button type="button" variant="outline" @click="applyExample">改用範例</Button>
    </div>
    <p v-else-if="waiting">尚未登錄 {{ waiting.template }}。請先確認 ntfy 已安裝，再到「自訂模板設定」登錄同名模板，就會帶入範例「{{ nameOf(waiting) }}」。</p>
    <p v-if="loaded">已帶入範例「{{ nameOf(loaded) }}」。預覽前會先檢查範例的必要欄位。</p>
    <label for="template-name">命名模板</label>
    <select id="template-name" name="templateId" v-model="id" class="min-h-11 min-w-0 rounded-md border bg-background px-2 text-foreground">
      <option v-for="t in catalog.items" :key="t.id" :value="t.id">{{ t.name }}（{{ t.id.startsWith('builtin-') ? '內建' : '已登錄' }}）</option>
    </select>
    <details class="wrap-anywhere">
      <summary class="cursor-pointer py-2 font-medium">自訂模板設定</summary>
      <p>只登錄預期已安裝的名稱。解除登錄不會刪除 ntfy 檔案。</p>
      <label for="registration">自訂名稱（英數、底線、連字號）</label>
      <div class="flex flex-wrap gap-2 py-2">
        <input id="registration" name="registration" spellcheck="false" ref="registration" v-model="name" class="min-h-11 min-w-0 flex-1 rounded-md border bg-background px-2" @keydown.enter.prevent="change()">
        <Button type="button" variant="outline" :disabled="busy || !name" @click="change()">登錄名稱</Button>
      </div>
      <p role="status">{{ notice }}</p>
      <div v-for="item in names" :key="item.id" class="flex flex-wrap items-center justify-between gap-2">
        <span>{{ item.name }}</span>
        <Button type="button" variant="outline" :disabled="busy" :aria-label="`解除登錄 ${item.name}`" @click="change(item.id)">解除登錄</Button>
      </div>
    </details>
    <div class="flex flex-wrap gap-2">
      <Button v-for="(example, index) in examples" :id="index === 0 ? 'template-example' : undefined" :key="example.label" type="button" variant="outline" class="h-auto min-h-11 max-w-full whitespace-normal" @click="load(example.payload)">載入{{ example.label }}範例</Button>
      <Button id="template-reset" type="button" variant="outline" @click="load()">重設內容</Button>
    </div>
    <label for="template-json">Webhook JSON</label>
    <p id="json-hint">請使用合成資料，不要貼入憑證。限 32 KiB 的物件，最多 16 層。</p>
    <textarea id="template-json" name="payload" ref="editor" v-model="payload" rows="9" required wrap="off" spellcheck="false" class="w-full min-w-0 overflow-x-auto rounded-md border bg-background p-3 font-mono" :aria-invalid="!!error && invalid === 'payload'" :aria-describedby="error && invalid === 'payload' ? 'json-hint json-error' : 'json-hint'" />
    <fieldset id="template-options" class="grid min-w-0 grid-cols-1 gap-2">
      <legend class="font-medium">格式與圖示（選填）</legend>
      <p>只套用到這次試送。ntfy 從發送端的標頭讀取這兩項，寫在模板或事件裡都沒有作用；正式服務要自行加上標頭。</p>
      <label class="flex min-h-11 w-fit items-center gap-2"><input id="template-markdown" v-model="markdown" name="markdown" type="checkbox" :disabled="!catalog.options.includes('markdown')" :aria-describedby="error && invalid === 'markdown' ? 'json-error' : undefined">本文使用 Markdown</label>
      <p v-if="!catalog.options.includes('markdown')">尚未確認這個 ntfy 版本能套用 Markdown，因此停用。</p>
      <label for="template-icon">圖示網址</label>
      <p id="template-icon-hint" class="text-sm">請填 https:// 開頭的 PNG 或 JPEG 直接連結，手機也要能連線。ntfy 官方只列出 Android App 支援圖示。後台不會下載圖片，請勿填入含有憑證的網址。</p>
      <input id="template-icon" v-model="icon" name="icon" inputmode="url" autocapitalize="off" spellcheck="false" class="min-h-11 min-w-0 rounded-md border bg-background px-3" :disabled="!catalog.options.includes('icon')" :aria-invalid="!!error && invalid === 'icon'" :aria-describedby="error && invalid === 'icon' ? 'template-icon-hint json-error' : 'template-icon-hint'">
      <p v-if="!catalog.options.includes('icon')">尚未確認這個 ntfy 版本能套用圖示，因此停用。</p>
    </fieldset>
    <p v-if="error" id="json-error" role="alert" class="text-destructive">{{ error }}</p>
    <Button variant="outline" type="submit" class="justify-self-start" :disabled="busy">預覽模板</Button>
    <section v-if="preview" class="space-y-2 border-s-4 border-primary ps-3 wrap-anywhere">
      <h2 ref="heading" tabindex="-1" class="font-bold">{{ preview.estimate ? '本機預估' : '送出摘要' }}</h2>
      <p>{{ preview.name }} → {{ topic }} · {{ preview.bytes }} 位元組</p>
      <template v-if="preview.estimate">
        <p class="font-medium">{{ preview.estimate.title }}</p>
        <p class="whitespace-pre-wrap">{{ preview.estimate.message }}</p>
        <p>優先度 {{ preview.estimate.priority }}。同名檔案可能覆蓋內建模板，以 ntfy 實際結果為準。</p>
      </template>
      <p v-else>{{ preview.reason }}</p>
      <p>格式：{{ preview.markdown ? 'Markdown' : '純文字' }}</p>
      <p>圖示：<span translate="no">{{ preview.icon ?? '無' }}</span></p>
      <p v-if="confirmed">確認後會真的通知訂閱者。</p>
      <Button v-if="confirmed" id="template-send" type="button" @click="confirm">確認發送</Button>
    </section>
  </fieldset>
</template>
