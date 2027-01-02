<script setup lang="ts">
import { useEventListener } from '@vueuse/core'
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { ApiError, describeError } from '@/api'
import { isUnanswered } from '@/changes'
import CopyButton from '@/components/CopyButton.vue'
import StateMark from '@/components/StateMark.vue'
import TemplateDiff from '@/components/TemplateDiff.vue'
import TemplateHistory from '@/components/TemplateHistory.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { manualVersion } from '@/manuals'
import { request } from '@/session'
import { describeTest, samplePayload, statuses, templatesPath, type TemplateContent, type TemplateList, type TemplateOpening, type TemplatePreview, type TemplateRevision, type TemplateView } from '@/templates'
import { useTime, useUnsaved } from '@/workspace'

/**
 * 檢視或編輯一份模板。開啟另一份時由頁面重新建立，內容只留在這裡，離開後全部消失。
 * 儲存、預覽與匯出都只連到後台，試送另外在測試通知頁確認。
 */
const { opening, list } = defineProps<{ opening: TemplateOpening; list: TemplateList }>()
const emit = defineEmits<{ changed: []; close: []; copy: [content: Partial<TemplateContent>] }>()
const showTime = useTime()

/** 從草稿或初始內容取出可編輯的欄位。 */
const pick = (from: Partial<TemplateContent> = {}): TemplateContent =>
  ({ name: from.name ?? '', displayName: from.displayName ?? '', description: from.description ?? '', yaml: from.yaml ?? '', payload: from.payload ?? '' })

const view = shallowRef<TemplateView | undefined>(opening.view)
/** 已儲存的內容。新草稿沒有任何已儲存的內容，帶入的文字也算尚未儲存。 */
const saved = shallowRef(pick(opening.view))
const fields = reactive(pick(opening.view ?? opening.reference ?? opening.content))
if (opening.reference) fields.name = ''
const readonly = computed(() => Boolean(opening.reference) || !list.editable || Boolean(view.value?.archivedAt))
/** 其他視窗封存後雖然不能再編輯，留在畫面上的輸入仍算未儲存。 */
const dirty = () => !opening.reference && (Object.keys(fields) as (keyof TemplateContent)[]).some((key) => fields[key] !== saved.value[key])

const busy = ref(false)
const message = ref('')
const problem = ref('')
const invalid = shallowRef<{ field: string; text: string }>()
/** 其他視窗已經更新。輸入留在原處，由使用者決定如何處理。 */
const conflict = ref(false)
const latest = shallowRef<TemplateView>()
const result = shallowRef<TemplatePreview>()
const history = ref(false)
const form = useTemplateRef('form')
const heading = useTemplateRef('heading')
const resultHeading = useTemplateRef('resultHeading')
const archiving = useTemplateRef('archiving')
let generation = 0
let left = false
onUnmounted(() => { left = true })

const confirmDiscard = useUnsaved(dirty, () => form.value)
useEventListener(window, 'beforeunload', (event) => { if (dirty()) event.preventDefault() })
defineExpose({ confirmDiscard })

// 檢查結果只屬於當時的內容。改動後立即撤下，晚到的回應也不再採用。
watch(() => [fields.yaml, fields.payload], () => {
  generation++
  result.value = undefined
}, { flush: 'sync' })
watch(fields, () => {
  invalid.value = undefined
  message.value = ''
}, { flush: 'sync' })
// 清單重新讀到同一個修訂時更新對應與實測，輸入不受影響。
watch(() => list.items.find((item) => item.id === view.value?.id), (item) => {
  if (!item || item.revision !== view.value?.revision) return
  if (item.archivedAt && !view.value.archivedAt && dirty()) problem.value = '這份草稿已在其他視窗封存，沒有儲存你的修改。輸入仍在這裡，請另存副本。'
  view.value = item
})

onMounted(() => {
  heading.value!.focus()
  if (opening.imported) void check(false)
})

const title = computed(() => opening.reference ? `參考模板 ${opening.reference.name}` : view.value ? `草稿 ${view.value.name}` : opening.imported ? '匯入前檢視' : '新草稿')
/** 實際會測到的名稱：已對應時以對應為準，否則是同名的登錄。 */
const registered = computed(() => list.registered.find((item) => item.name === (view.value?.link?.name ?? view.value?.name)))

/** 開始一次操作，先清除上一次的說明。 */
function begin() {
  busy.value = true
  problem.value = message.value = ''
  invalid.value = undefined
}

/** 採用後台存下的內容，包含補上引號後的優先度。範例資料不屬於草稿，留在原處。 */
function adopt(next: TemplateView) {
  view.value = next
  saved.value = pick(next)
  Object.assign(fields, { ...saved.value, payload: fields.payload })
  conflict.value = false
  latest.value = undefined
}

/** 說明失敗原因。欄位錯誤移到該欄位並指向所在的行，其他錯誤留在按鈕旁。輸入一律不變。 */
async function fail(error: unknown, writing: boolean) {
  const field = error instanceof ApiError ? error.field : undefined
  if (!(error instanceof ApiError) || !field) {
    conflict.value = error instanceof ApiError && error.code === 'conflict'
    problem.value = writing && isUnanswered(error) ? '沒有收到後台的回應，內容可能已經儲存。你的輸入仍在這裡，請先重新整理清單核對，再決定是否重送。' : describeError(error)
    return
  }
  const column = error.column ? `，第 ${error.column} ${field === 'payload' ? '位元組' : '欄'}` : ''
  invalid.value = { field, text: (error.line ? `第 ${error.line} 行${column}。` : '') + describeError(error) }
  await nextTick()
  const element = document.getElementById(`template-${field}`) as HTMLInputElement | HTMLTextAreaElement | null
  if (element && error.line) {
    // JSON 的欄位以位元組計算，只移到該行開頭。
    const start = element.value.split('\n').slice(0, error.line - 1).reduce((sum, line) => sum + line.length + 1, 0)
    const offset = start + (field === 'yaml' && error.column ? error.column - 1 : 0)
    element.setSelectionRange(offset, offset)
  }
  element?.focus()
}

/** 執行一次寫入並採用結果，傳回是否成功。不重試；離開頁面後不再更新畫面。 */
async function write(method: string, path: string, body: unknown, done: (next: TemplateView) => string) {
  if (busy.value) return false
  begin()
  try {
    const next = await request<TemplateView>(method, templatesPath + path, body)
    if (left) return false
    const text = done(next)
    await nextTick()
    message.value = text
    emit('changed')
    return true
  } catch (error) {
    if (!left) await fail(error, true)
    return false
  } finally {
    busy.value = false
  }
}

/** 儲存成新的修訂，或建立第一個修訂。 */
function save() {
  if (readonly.value) return
  const { payload: _, ...content } = fields
  const current = view.value
  return write(current ? 'PUT' : 'POST', current ? `/${current.id}` : '', current ? { ...content, revision: current.revision } : { ...content, imported: Boolean(opening.imported) }, (next) => {
    adopt(next)
    return next.revision === current?.revision ? '內容沒有改變，沒有增加修訂。' : `已儲存修訂 ${next.revision}，ntfy 的檔案沒有改變。`
  })
}

/** 檢查格式並依範例資料預覽。匯入時自動執行，不把焦點從標題移走。 */
async function check(focus = true) {
  if (busy.value) return
  begin()
  const current = ++generation
  try {
    const response = await request<{ preview: TemplatePreview }>('POST', `${templatesPath}/validate`, { yaml: fields.yaml, payload: fields.payload.trim() ? fields.payload : null })
    if (left || current !== generation) return
    result.value = response.preview
    await nextTick()
    if (focus) resultHeading.value?.focus()
  } catch (error) {
    if (!left && current === generation) await fail(error, false)
  } finally {
    busy.value = false
  }
}

/** 讀取其他視窗存下的最新修訂，比對或取代目前的輸入。 */
async function readLatest(replace: boolean) {
  if (busy.value) return
  busy.value = true
  try {
    const next = await request<TemplateView>('GET', `${templatesPath}/${view.value!.id}`)
    if (left) return
    latest.value = next
    if (!replace) return
    adopt(next)
    problem.value = ''
    emit('changed')
    await nextTick()
    heading.value?.focus()
  } catch (error) {
    if (!left) problem.value = describeError(error)
  } finally {
    busy.value = false
  }
}

/** 回復會取代編輯區，先確認尚未儲存的修改。 */
async function restore(from: number) {
  if (busy.value || !await confirmDiscard()) return
  const { id, revision } = view.value!
  const restored = await write('POST', `/${id}/restore`, { revision, from }, (next) => {
    adopt(next)
    return next.revision > revision ? `已由修訂 ${from} 回復成修訂 ${next.revision}，原本的歷史都保留。` : '內容沒有改變，沒有增加修訂。'
  })
  if (restored) heading.value?.focus()
}

/** 宣告或解除安裝對應。針對已儲存的修訂，編輯中的內容不受影響。 */
const link = (installed: boolean) => write(installed ? 'POST' : 'DELETE', `/${view.value!.id}/link`, { revision: view.value!.revision }, (next) => {
  view.value = next
  return installed ? `已記錄 ntfy 安裝的是修訂 ${next.revision}，請到測試通知確認輸出。` : '已解除對應，先前的實測紀錄仍保留。'
})

/** 封存後不能再編輯，先處理未儲存的修改，再顯示引用提示。 */
async function askArchive() {
  if (!busy.value && await confirmDiscard()) archiving.value?.showModal()
}

/** 封存目前的草稿，不影響 ntfy。 */
async function archive() {
  archiving.value!.close()
  const archived = await write('POST', `/${view.value!.id}/archive`, { revision: view.value!.revision }, (next) => {
    adopt(next)
    fields.payload = ''
    return '已封存。ntfy 的檔案與使用中的服務沒有改變。'
  })
  if (archived) heading.value?.focus()
}

/** 下載已儲存的修訂。收到正確格式才建立連結，避免把錯誤頁存成檔案。 */
async function download(revision: Pick<TemplateRevision, 'number' | 'name'>) {
  if (busy.value) return
  begin()
  try {
    const blob = await request<Blob>('GET', `${templatesPath}/${view.value!.id}/revisions/${revision.number}/export`, undefined, 'application/yaml')
    if (left) return
    const anchor = document.createElement('a')
    anchor.href = URL.createObjectURL(blob)
    anchor.download = `${revision.name}.yml`
    anchor.click()
    setTimeout(() => URL.revokeObjectURL(anchor.href), 1000)
    message.value = `已匯出修訂 ${revision.number}。`
  } catch (error) {
    if (!left) problem.value = describeError(error)
  } finally {
    busy.value = false
  }
}

/** 以 Tab 進入時，瀏覽器只捲到游標所在的行；改為讓整個編輯區與焦點框都在畫面內。點選不處理，避免選取時位置移動。 */
const reveal = (event: Event) => (event.target as HTMLElement).scrollIntoView({ block: 'nearest' })

/** 欄位的錯誤說明，沒有錯誤時只保留原本的提示。 */
const describedBy = (field: string) => `template-${field}-hint${invalid.value?.field === field ? ' template-error' : ''}`

const previewStates: Record<TemplatePreview['state'], string> = {
  ready: '語法可在本機預覽。填入範例 JSON 後再檢查一次，就能看到輸出。', complete: '已依範例資料產生，以 ntfy 實際結果為準。',
  unsupported: '本機無法完整預覽', stopped: '已停止預覽', failed: '這份資料會讓 ntfy 執行失敗',
}

// 固定的安全占位內容。刻意不帶入草稿、範例資料或這個後台知道的任何位址與憑證。
const usages = [
  { label: 'Webhook 網址', text: 'https://ntfy.example.com/cueechoes-test?template=your-template' },
  { label: ' curl 範例', text: 'curl -H "Authorization: Bearer $NTFY_TOKEN" -H "Content-Type: application/json" --data-binary @payload.json "https://ntfy.example.com/cueechoes-test?template=your-template"' },
]
const area = 'w-full min-w-0 overflow-x-auto rounded-md border border-input bg-card p-3 font-mono text-base read-only:bg-background'
</script>

<template>
  <section aria-labelledby="template-heading" class="@container min-w-0 rounded-md border bg-card p-4">
    <div class="mb-3 flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
      <h2 id="template-heading" ref="heading" tabindex="-1" class="min-w-0 text-lg font-bold wrap-anywhere">{{ title }}</h2>
      <Button type="button" variant="outline" size="sm" @click="$emit('close')">{{ opening.imported && !view ? '取消匯入' : '關閉' }}</Button>
    </div>
    <p v-if="opening.reference" class="mb-3">{{ opening.reference.source === 'ntfy' ? `ntfy v${manualVersion} 的內建模板，唯讀。以同名檔案安裝會覆蓋內建輸出，請複製成其他名稱再修改。` : 'CueEchoes 的 Proxmox 範例，唯讀。發送端需要自行提供 title、message 與 severity。' }}</p>
    <p v-else-if="view" class="mb-3 text-muted-foreground tabular-nums">修訂 {{ view.revision }}，{{ showTime(view.updatedAt) }} 更新{{ view.archivedAt ? `，${showTime(view.archivedAt)} 封存，唯讀` : '' }}</p>
    <p v-else-if="opening.imported" class="mb-3">還沒有儲存。確認內容並填寫名稱後，才會建立草稿；檔名與來源路徑都不會使用。</p>

    <form ref="form" class="grid min-w-0 grid-cols-1 gap-4" autocomplete="off" @submit.prevent="save">
      <div v-if="!opening.reference" class="grid min-w-0 gap-4 @min-[40rem]:grid-cols-2">
        <div class="grid min-w-0 content-start gap-1.5">
          <Label for="template-name">名稱</Label>
          <Input id="template-name" v-model="fields.name" name="name" required maxlength="64" autocapitalize="off" spellcheck="false" :readonly="readonly || busy" :aria-invalid="invalid?.field === 'name'" :aria-describedby="describedBy('name')" />
          <p id="template-name-hint" class="text-sm text-muted-foreground">匯出時的檔名。限英數、底線與連字號，不含 .yml。</p>
          <p v-if="invalid?.field === 'name'" id="template-error" role="alert" class="text-destructive">{{ invalid.text }}</p>
        </div>
        <div class="grid min-w-0 content-start gap-1.5">
          <Label for="template-displayName">顯示名稱（選填）</Label>
          <Input id="template-displayName" v-model="fields.displayName" name="displayName" maxlength="100" :readonly="readonly || busy" :aria-invalid="invalid?.field === 'displayName'" :aria-describedby="describedBy('displayName')" />
          <p id="template-displayName-hint" class="text-sm text-muted-foreground">只顯示在後台，不寫入檔案。</p>
          <p v-if="invalid?.field === 'displayName'" id="template-error" role="alert" class="text-destructive">{{ invalid.text }}</p>
        </div>
        <div class="grid min-w-0 content-start gap-1.5 @min-[40rem]:col-span-2">
          <Label for="template-description">說明（選填）</Label>
          <Input id="template-description" v-model="fields.description" name="description" maxlength="200" :readonly="readonly || busy" :aria-invalid="invalid?.field === 'description'" :aria-describedby="describedBy('description')" />
          <p id="template-description-hint" class="text-sm text-muted-foreground">以純文字存入後台，請勿填入秘密。</p>
          <p v-if="invalid?.field === 'description'" id="template-error" role="alert" class="text-destructive">{{ invalid.text }}</p>
        </div>
      </div>

      <div class="grid min-w-0 gap-4" :class="{ '@min-[56rem]:grid-cols-[3fr_2fr]': !readonly }">
        <div class="grid min-w-0 content-start gap-1.5">
          <Label for="template-yaml">YAML</Label>
          <p id="template-yaml-hint" class="text-sm text-muted-foreground">只使用 title、message 與 priority，值須為字串，最多 32 KiB。請勿寫入憑證。Markdown 與圖示由發送端以 X-Markdown、X-Icon 標頭指定，寫在這裡沒有作用。</p>
          <textarea id="template-yaml" v-model="fields.yaml" name="yaml" required rows="14" wrap="off" autocapitalize="off" spellcheck="false" translate="no" :class="area" @keyup.tab="reveal" :readonly="readonly || busy" :aria-invalid="invalid?.field === 'yaml'" :aria-describedby="describedBy('yaml')" />
          <p v-if="invalid?.field === 'yaml'" id="template-error" role="alert" class="text-destructive">{{ invalid.text }}</p>
        </div>
        <div v-if="!readonly" class="grid min-w-0 content-start gap-1.5">
          <Label for="template-payload">範例 JSON（不會儲存）</Label>
          <p id="template-payload-hint" class="text-sm text-muted-foreground">只用來預覽，離開後清除。請使用合成資料，最多 32 KiB、16 層。</p>
          <textarea id="template-payload" v-model="fields.payload" name="payload" rows="8" wrap="off" autocapitalize="off" spellcheck="false" translate="no" :class="area" @keyup.tab="reveal" :readonly="busy" :aria-invalid="invalid?.field === 'payload'" :aria-describedby="describedBy('payload')" />
          <p v-if="invalid?.field === 'payload'" id="template-error" role="alert" class="text-destructive">{{ invalid.text }}</p>
          <div class="flex flex-wrap gap-2">
            <Button type="button" variant="outline" size="sm" class="h-auto max-w-full whitespace-normal" :aria-disabled="busy" @click="busy || (fields.payload = samplePayload)">載入範例 JSON</Button>
            <Button type="button" variant="outline" size="sm" class="h-auto max-w-full whitespace-normal" :aria-disabled="busy" @click="check()">檢查與預覽</Button>
          </div>
        </div>
      </div>

      <section v-if="result" aria-labelledby="template-result" class="grid min-w-0 grid-cols-1 gap-1 border-s-4 border-primary ps-3 wrap-anywhere">
        <h3 id="template-result" ref="resultHeading" tabindex="-1" class="w-fit font-bold">檢查結果</h3>
        <p>文件格式：正確，可以儲存與匯出。</p>
        <p>本機預覽：{{ previewStates[result.state] }}{{ result.reason ? `。${result.reason}` : '' }}</p>
        <div v-if="result.state === 'complete'" id="template-preview" class="my-2 rounded-md border bg-background p-3">
          <p class="font-bold whitespace-pre-wrap">{{ result.title || '（沒有標題）' }}</p>
          <p class="whitespace-pre-wrap">{{ result.message || '（沒有本文，ntfy 會改用預設文字 triggered）' }}</p>
          <p class="text-muted-foreground">優先度 {{ result.priority }}</p>
        </div>
        <p>ntfy 實測：{{ view ? `修訂 ${view.revision} ${statuses[view.status].label}` : '尚未驗證' }}。</p>
      </section>

      <div v-if="problem" class="grid min-w-0 grid-cols-1 gap-2">
        <p role="alert" class="text-destructive wrap-anywhere">{{ problem }}</p>
        <div v-if="conflict" id="template-conflict" class="grid min-w-0 grid-cols-1 gap-2">
          <div class="flex flex-wrap gap-2">
            <Button type="button" variant="outline" size="sm" :aria-disabled="busy" @click="readLatest(false)">比對最新修訂</Button>
            <Button type="button" variant="outline" size="sm" @click="$emit('copy', { ...fields, name: '' })">改存成另一份草稿</Button>
            <Button type="button" variant="destructive" size="sm" :aria-disabled="busy" @click="readLatest(true)">捨棄輸入並載入最新</Button>
          </div>
          <TemplateDiff v-if="latest" :before="latest.yaml!" :after="fields.yaml" :label="`從最新的修訂 ${latest.revision} 到你的輸入`" />
        </div>
      </div>
      <p role="status">{{ message }}</p>

      <div class="flex flex-wrap gap-2 *:h-auto *:max-w-full *:whitespace-normal *:wrap-anywhere">
        <Button v-if="!readonly" type="submit" :aria-disabled="busy">{{ view ? '儲存新修訂' : opening.imported ? '確認匯入' : '建立草稿' }}</Button>
        <Button v-if="opening.reference && list.editable" type="button" @click="$emit('copy', { yaml: fields.yaml })">複製成草稿</Button>
        <template v-if="view">
          <Button type="button" variant="outline" :aria-disabled="busy" @click="download({ number: view.revision, name: view.name })">匯出 {{ view.name }}.yml</Button>
          <Button v-if="list.editable" type="button" variant="outline" @click="$emit('copy', { ...fields, name: '' })">另存副本</Button>
          <Button type="button" variant="outline" :aria-expanded="history" @click="history = !history">版本紀錄</Button>
          <Button v-if="!readonly" type="button" variant="outline" aria-haspopup="dialog" :aria-disabled="busy" @click="askArchive">封存</Button>
        </template>
      </div>
      <p v-if="view" class="text-sm text-muted-foreground">匯出的是已儲存的修訂 {{ view.revision }}，不含尚未儲存的修改。</p>
    </form>

    <section v-if="view && history" class="mt-5 min-w-0" aria-labelledby="template-history-heading">
      <h3 id="template-history-heading" class="mb-2 font-bold">版本紀錄</h3>
      <TemplateHistory :id="view.id" :key="view.revision" :revision="view.revision" :yaml="fields.yaml" :readonly :busy @restore="restore" @export="download" />
    </section>

    <section v-if="view" id="template-install" class="mt-5 grid min-w-0 grid-cols-1 gap-2 border-t pt-4 wrap-anywhere" aria-labelledby="template-install-heading">
      <h3 id="template-install-heading" class="font-bold">安裝與實測</h3>
      <p class="flex items-baseline gap-2 tabular-nums"><StateMark :tone="statuses[view.status].tone" class="self-center" /><span class="min-w-0">修訂 {{ view.revision }} {{ statuses[view.status].label }}{{ view.status !== 'untested' && view.test ? `（${showTime(view.test.at)}）` : '' }}</span></p>
      <p v-if="view.status === 'untested' && view.test" class="tabular-nums">先前的紀錄：修訂 {{ view.test.revision }} 於 {{ showTime(view.test.at) }} 以 <span class="font-mono" translate="no">{{ view.test.name }}</span> {{ describeTest(view.test.outcome, view.test.received) }}。</p>
      <p class="tabular-nums">{{ view.link ? `你在 ${showTime(view.link.linkedAt)} 記錄 ntfy 的 ${view.link.name}.yml 是修訂 ${view.link.revision}。` : '還沒有記錄 ntfy 安裝的是哪個修訂。' }}</p>
      <p>後台讀不到 ntfy 的檔案。實測成功只代表當時上游的輸出正常，不代表檔案內容與草稿相同。</p>
      <details>
        <summary class="cursor-pointer py-2 font-medium">安裝步驟</summary>
        <ol class="list-decimal space-y-1 ps-6">
          <li>匯出檔案，由管理員放到 ntfy 的 template-dir，預設是 <code translate="no">/etc/ntfy/templates</code>。先備份同名的舊檔。</li>
          <li>在<RouterLink to="/test" class="text-primary underline underline-offset-4">測試通知</RouterLink>的「自訂模板設定」登錄同一個名稱。</li>
          <li>回到這裡記錄已安裝的修訂，再用合成資料試送。</li>
        </ol>
      </details>
      <div class="flex flex-wrap items-center gap-x-4 gap-y-2 *:max-w-full">
        <template v-if="!readonly">
          <Button type="button" variant="outline" class="h-auto whitespace-normal" :aria-disabled="busy" @click="link(true)">記錄已安裝修訂 {{ view.revision }}</Button>
          <Button v-if="view.link" type="button" variant="outline" class="h-auto whitespace-normal" :aria-disabled="busy" @click="link(false)">解除對應</Button>
        </template>
        <RouterLink v-if="registered" :to="{ path: '/test', query: { template: registered.id } }" class="text-primary underline underline-offset-4 pointer-coarse:py-2">到測試通知，發送到上游已安裝版本</RouterLink>
        <p v-else>「{{ view.link?.name ?? view.name }}」尚未登錄，不能試送。</p>
      </div>
      <details id="template-usage">
        <summary class="cursor-pointer py-2 font-medium">服務設定範例</summary>
        <p>請換成自己的網址、主題、模板名稱與服務專用的 Token。複製不會發送通知。</p>
        <div v-for="usage in usages" :key="usage.label" class="mt-2">
          <p class="font-medium">{{ usage.label }}</p>
          <code class="block rounded-md border bg-background p-2 text-sm wrap-anywhere" translate="no">{{ usage.text }}</code>
          <CopyButton :label="usage.label" :text="usage.text" />
        </div>
      </details>
    </section>

    <dialog
      v-if="view" ref="archiving" aria-labelledby="archive-heading"
      class="m-auto w-[min(30rem,calc(100%-2rem))] overflow-y-auto overscroll-contain rounded-md border bg-card p-5 text-foreground wrap-anywhere backdrop:bg-black/60"
    >
      <h2 id="archive-heading" class="text-xl font-bold">封存「{{ view.name }}」？</h2>
      <div class="my-3 space-y-2">
        <p v-if="view.link">ntfy 可能正在使用 {{ view.link.name }}.yml（記錄為修訂 {{ view.link.revision }}），設定了這個模板名稱的服務會繼續使用它。</p>
        <p v-else>請確認沒有服務的 Webhook 需要用這份草稿維護。</p>
        <p>封存不會刪除 ntfy 的檔案、解除登錄或停用服務。草稿改為唯讀，名稱可以重新使用，版本紀錄仍可查看與匯出。</p>
      </div>
      <div class="flex flex-wrap gap-2">
        <Button type="button" variant="outline" autofocus @click="archiving!.close()">取消</Button>
        <Button type="button" variant="destructive" @click="archive">確認封存</Button>
      </div>
    </dialog>
  </section>
</template>
