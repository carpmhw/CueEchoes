<script setup lang="ts">
import { computed, nextTick, onUnmounted, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { useRoute } from 'vue-router'
import { describeError } from '@/api'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import TemplateEditor from '@/components/TemplateEditor.vue'
import { Button } from '@/components/ui/button'
import { findExample, formatPayload, missingExample } from '@/examples'
import { useFetched } from '@/fetched'
import { request } from '@/session'
import { statuses, templateLimit, templatesPath, type TemplateContent, type TemplateList, type TemplateOpening, type TemplateView } from '@/templates'
import { useTime } from '@/workspace'

/** 本機草稿、唯讀參考與已登錄名稱分開列出。這一頁不連線到 ntfy。 */
const showTime = useTime()
const { data, problem, pending, reload } = useFetched(() => request<TemplateList>('GET', templatesPath))
const opening = shallowRef<TemplateOpening>()
// 每次開啟都重新建立編輯區，前一份的輸入與晚到的回應才不會留下。
const opened = ref(0)
const openProblem = ref('')
/** 已同意離開並等待內容。這時鎖定原本的編輯區，期間的輸入才不會在換頁時消失。 */
const loading = ref(false)
const editor = useTemplateRef('editor')
const file = useTemplateRef('file')
/** 開啟編輯區的按鈕，關閉後把焦點還給它。 */
let opener = ''
let turn = 0
onUnmounted(() => { turn = -1 })

const groups = computed(() => {
  const items = data.value?.items ?? []
  return { active: items.filter((item) => !item.archivedAt), archived: items.filter((item) => item.archivedAt) }
})

/** 建立新的編輯區。呼叫前必須已處理前一份尚未儲存的內容。 */
function show(next: TemplateOpening) {
  openProblem.value = ''
  opening.value = next
  opened.value++
}

// 從通知範例前來時以範例的模板開啟新草稿，不會儲存。只在第一次讀到清單時執行，重新整理不取代編輯中的內容。
const wanted = useRoute().query.example
watch(data, (list) => {
  if (wanted === undefined) return
  const example = findExample(wanted)
  const reference = list!.references.find((item) => item.name === example?.template)
  opener = 'new'
  if (!example) openProblem.value = missingExample
  else if (!reference) openProblem.value = '這個範例不使用模板，請到測試通知以自訂通知試送。'
  else show(list!.editable ? { content: { yaml: reference.yaml, payload: formatPayload(example) } } : { reference })
}, { once: true })

/** 可以離開目前的編輯區時傳回 true。同時使先前尚未完成的開啟失效。 */
async function leave(from: string) {
  const current = ++turn
  // 前一次讀取已失效，不會再由它解除鎖定。
  loading.value = false
  if (!await (editor.value?.confirmDiscard() ?? true) || current !== turn) return false
  opener = from
  return true
}

/** 讀取原文後開啟草稿。只採用最後一次選擇。 */
async function openDraft(item: TemplateView) {
  if (!await leave(item.id)) return
  const current = turn
  openProblem.value = ''
  loading.value = true
  try {
    const view = await request<TemplateView>('GET', `${templatesPath}/${item.id}`)
    if (current === turn) show({ view })
  } catch (error) {
    if (current === turn) openProblem.value = describeError(error)
  } finally {
    if (current === turn) loading.value = false
  }
}

/** 讀取要匯入的檔案。只使用內容，檔名僅用來檢查副檔名；格式由後台檢查，確認前不會儲存。 */
async function importFile(event: Event) {
  const input = event.target as HTMLInputElement
  const chosen = input.files?.[0]
  if (!chosen || !await leave('import')) {
    input.value = ''
    return
  }
  openProblem.value = ''
  if (!/\.ya?ml$/i.test(chosen.name)) openProblem.value = '只能匯入 .yml 或 .yaml 檔案。'
  else if (chosen.size > templateLimit) openProblem.value = '檔案超過 32 KiB，沒有匯入。'
  if (openProblem.value) {
    input.value = ''
    return
  }
  const current = turn
  loading.value = true
  try {
    // 預設會移除 BOM，遇到無效的編碼則直接失敗，不以替代字元蒙混。
    const yaml = new TextDecoder('utf-8', { fatal: true }).decode(await chosen.arrayBuffer())
    if (current === turn) show({ content: { yaml }, imported: true })
  } catch {
    if (current === turn) openProblem.value = '無法讀取檔案，請確認編碼是 UTF-8。'
  } finally {
    if (current === turn) loading.value = false
    // 清除選擇，修正後才能再次選同一個檔案。
    input.value = ''
  }
}

/** 複製時帶著編輯中的內容，因此不詢問是否捨棄。 */
function copy(content: Partial<TemplateContent>) {
  turn++
  show({ content })
}

/** 關閉編輯區並把焦點還給開啟它的按鈕；按鈕已不在時移到標題。 */
async function close() {
  if (!await leave(opener)) return
  opening.value = undefined
  await nextTick()
  const target = document.querySelector<HTMLElement>(`main [data-open="${opener}"]`)
  const details = target?.closest('details')
  if (details) details.open = true
  ;(target ?? document.querySelector('h1'))?.focus()
}
</script>

<template>
  <PageHeader title="通知模板" :pending="pending" :problem="problem" @reload="reload" />
  <template v-if="data">
    <p class="mb-4 max-w-[43rem]">在後台整理 ntfy 的訊息模板。草稿只存在本機，匯出並由管理員安裝後才會影響通知，ntfy 離線時也能編輯。</p>
    <p v-if="!data.editable" class="mb-4 flex items-baseline gap-2"><StateMark tone="warning" class="self-center" /><span class="min-w-0">部署設定已停用模板編輯，仍可查看與匯出。</span></p>
    <div v-else class="mb-5 flex flex-wrap gap-2">
      <Button type="button" data-open="new" @click="leave('new').then((ready) => ready && show({}))">新增草稿</Button>
      <Button type="button" variant="outline" data-open="import" @click="file!.click()">匯入檔案</Button>
      <input ref="file" type="file" accept=".yml,.yaml" hidden aria-label="要匯入的模板檔案" @change="importFile">
    </div>
    <p v-if="openProblem" role="alert" class="mb-4 text-destructive">{{ openProblem }}</p>

    <div class="grid min-w-0 grid-cols-1 items-start gap-6" :class="opening ? '@min-[58rem]:grid-cols-[minmax(0,20rem)_minmax(0,1fr)]' : 'max-w-3xl'">
      <div class="grid min-w-0 grid-cols-1 gap-6">
        <section aria-labelledby="drafts-heading" class="min-w-0">
          <h2 id="drafts-heading" class="mb-1 text-lg font-bold tabular-nums">本機草稿：{{ groups.active.length }} 份</h2>
          <p v-if="!groups.active.length" class="text-muted-foreground">還沒有草稿。可以新增、匯入，或複製下方的參考模板。</p>
          <ul v-else>
            <li v-for="item in groups.active" :key="item.id" class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-t py-2.5 last:border-b">
              <div class="min-w-0 wrap-anywhere">
                <p class="font-mono font-bold" translate="no">{{ item.name }}</p>
                <p v-if="item.displayName">{{ item.displayName }}</p>
                <p class="text-muted-foreground tabular-nums">修訂 {{ item.revision }}，{{ statuses[item.status].label }}</p>
                <p class="text-sm text-muted-foreground tabular-nums">{{ showTime(item.updatedAt) }} 更新</p>
              </div>
              <Button type="button" variant="outline" size="sm" :data-open="item.id" :aria-label="`開啟 ${item.name}`" @click="openDraft(item)">開啟</Button>
            </li>
          </ul>
          <details v-if="groups.archived.length" class="mt-2">
            <summary class="cursor-pointer py-2 font-medium tabular-nums">已封存：{{ groups.archived.length }} 份</summary>
            <ul>
              <li v-for="item in groups.archived" :key="item.id" class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-t py-2">
                <p class="min-w-0 wrap-anywhere"><span class="font-mono" translate="no">{{ item.name }}</span> <span class="text-muted-foreground tabular-nums">{{ showTime(item.archivedAt!) }} 封存</span></p>
                <Button type="button" variant="outline" size="sm" :data-open="item.id" :aria-label="`開啟已封存的 ${item.name}`" @click="openDraft(item)">開啟</Button>
              </li>
            </ul>
          </details>
        </section>

        <section aria-labelledby="references-heading" class="min-w-0">
          <h2 id="references-heading" class="mb-1 text-lg font-bold">參考模板</h2>
          <ul>
            <li v-for="item in data.references" :key="item.name" class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-t py-2 last:border-b">
              <p class="min-w-0 wrap-anywhere"><span class="font-mono font-bold" translate="no">{{ item.name }}</span> <span class="text-muted-foreground">{{ item.source === 'ntfy' ? 'ntfy 內建' : '專案範例' }}，唯讀</span></p>
              <Button type="button" variant="outline" size="sm" :data-open="`reference-${item.name}`" :aria-label="`檢視 ${item.name}`" @click="leave(`reference-${item.name}`).then((ready) => ready && show({ reference: item }))">檢視</Button>
            </li>
          </ul>
        </section>

        <section aria-labelledby="registered-heading" class="min-w-0">
          <h2 id="registered-heading" class="mb-1 text-lg font-bold tabular-nums">已登錄的上游名稱：{{ data.registered.length }} 個</h2>
          <p class="text-muted-foreground">在<RouterLink to="/test" class="text-primary underline underline-offset-4">測試通知</RouterLink>登錄。只代表預期已安裝，無法確認檔案是否存在。</p>
          <ul v-if="data.registered.length" class="mt-1.5">
            <li v-for="item in data.registered" :key="item.id" class="flex flex-wrap justify-between gap-x-4 border-t py-2 last:border-b">
              <span class="min-w-0 font-mono wrap-anywhere" translate="no">{{ item.name }}</span>
              <span class="text-muted-foreground">{{ groups.active.some((draft) => draft.link?.name === item.name) ? '已對應草稿' : groups.active.some((draft) => draft.name === item.name) ? '有同名草稿，尚未對應' : '沒有草稿' }}</span>
            </li>
          </ul>
        </section>
      </div>
      <TemplateEditor v-if="opening" ref="editor" :key="opened" :inert="loading || undefined" :opening :list="data" @changed="reload" @close="close" @copy="copy" />
    </div>
  </template>
</template>
