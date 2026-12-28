<script setup lang="ts">
import { computed, nextTick, reactive, ref, toRefs, useTemplateRef } from 'vue'
import { describeError } from '@/api'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import ListOrder from '@/components/ListOrder.vue'
import ListPager from '@/components/ListPager.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { useList } from '@/list'
import { describePermission, formatTime, importances, type Snapshot, type TopicNote } from '@/ntfy'
import { request } from '@/session'
import { useArrival, useTime, useUnsaved, useWorkspace } from '@/workspace'

const showTime = useTime()
// 分開讀取：ntfy 沒有回應時，本機的主題說明仍能立即顯示與修改。
const { data: topics, problem: topicsProblem, pending: topicsPending, readAt: topicsReadAt, reload: reloadTopics } = useFetched(() => request<TopicNote[]>('GET', '/api/topics'))
// /api/acl 不含版本狀態，改讀同一次觀測的完整結果，才知道規則是否來自驗證過的版本。
const { data: snapshot, problem: accessProblem, pending, reload: reloadAccess } = useFetched(() => request<Snapshot>('GET', '/api/accounts'))
const access = computed(() => snapshot.value?.access)

const form = useTemplateRef('form')
const undo = useTemplateRef<HTMLElement>('undo')
/** 清單欄位在表單中每行一項，標籤可以包含空白與逗號。 */
const blank = {
  name: '', description: '', serviceName: '', category: '', environment: '', importance: '' as TopicNote['importance'],
  tags: '', publishers: '', subscribers: '', editing: false,
}
const draft = reactive({ ...blank })
/** 表單開始編輯時的內容，與 draft 不同才算修改過。 */
let original = { ...blank }
const textFields = [
  { key: 'serviceName', id: 'topic-service', label: '服務名稱', maximum: 100 },
  { key: 'category', id: 'topic-category', label: '分類', maximum: 50 },
  { key: 'environment', id: 'topic-environment', label: '環境', maximum: 50 },
] as const
const listFields = [
  { key: 'tags', label: '標籤', help: '每行一個，最多 20 個，每個最多 32 字。' },
  { key: 'publishers', label: '發送帳號', help: '每行一個帳號名稱，最多 50 個。' },
  { key: 'subscribers', label: '訂閱帳號', help: '每行一個帳號名稱，最多 50 個。' },
] as const
const saving = ref(false)
/** 這份表單正在送出。移除與復原也會佔用 saving，但那時表單仍有未送出的內容。 */
let submitting = false
const confirmDiscard = useUnsaved(() => !submitting && Object.entries(original).some(([key, value]) => draft[key as keyof typeof draft] !== value), () => form.value)
const formProblem = ref('')
const message = ref('')
const removed = ref<TopicNote>()

/** 只篩選畫面上的清單；總數與重名檢查一律使用完整資料。搜尋文字只留在這次登入的記憶體，不送往後台，也不寫入網址。 */
const conditions = useWorkspace().topics
const { query } = toRefs(conditions)
// 即使已選條件的最後一筆被移除，仍要看得到該條件並能清除。
const filters = computed(() => (['environment', 'serviceName'] as const).map(key => ({
  key, label: key === 'environment' ? '篩選環境' : '篩選服務',
  values: [...new Set([conditions[key], ...(topics.value ?? []).map(topic => topic[key])].filter(Boolean))].sort(),
})))
const filtered = computed(() => Boolean(query.value.trim() || conditions.environment || conditions.serviceName))

/** 手動清除與全域搜尋定位共用相同條件，保留排序與每頁筆數。 */
function clearFilters() {
  Object.assign(conditions, { query: '', environment: '', serviceName: '' })
}

const matches = computed(() => {
  const keyword = query.value.trim().toLowerCase()
  return topics.value?.filter((topic) =>
    (!conditions.environment || conditions.environment === topic.environment) &&
    (!conditions.serviceName || conditions.serviceName === topic.serviceName) && [
    topic.name, topic.description, topic.serviceName, topic.category, topic.environment,
    topic.importance, topic.importance && importances[topic.importance], ...topic.tags, ...topic.publishers, ...topic.subscribers,
  ].some((text) => text.toLowerCase().includes(keyword))) ?? []
})
const { shown, pages, page, range, total, reveal, turn } = useList(conditions, () => matches.value, (topic) => topic.name)
const notice = useArrival('/topics', {
  pending: topicsPending, reload: reloadTopics, reveal,
  clear: clearFilters,
  isCurrent: () => !topicsProblem.value,
})
const count = computed(() => {
  // 這裡會自動朗讀，因此固定用完整時間，不隨相對時間更新。
  if (topicsProblem.value) return topics.value ? `登錄數無法取得，以下是 ${formatTime(topicsReadAt.value)} 讀到的內容` : '登錄數無法取得'
  if (!topics.value) return '正在讀取登錄…'
  return `${filtered.value ? `符合 ${total.value} 筆，` : ''}共 ${topics.value.length} 筆登錄${range.value && `，目前是第 ${range.value} 筆`}`
})

/**
 * 兩側都有這次完整讀到的資料，而且 ntfy 是驗證過的版本才核對；舊值可能已經變更，只供查看。只比對完整名稱，
 * 刻意不推算萬用規則與預設權限：那屬於權限檢查頁，這裡的提醒不代表能否收發。
 */
const reconciliation = computed(() => {
  if (topicsProblem.value) return { reason: '本機登錄讀取失敗，請重新整理。' }
  if (accessProblem.value) return { reason: `權限規則讀取失敗：${accessProblem.value}` }
  if (topicsPending.value || pending.value || !topics.value || !snapshot.value || !access.value) return { reason: '正在讀取登錄與規則…' }
  if (access.value.state !== 'ok' || !access.value.lastValue) return { reason: access.value.reason }
  if (snapshot.value.upstreamVersion.state !== 'ok') return { reason: snapshot.value.upstreamVersion.reason }
  const registered = new Set(topics.value.map((topic) => topic.name))
  const ruled = new Set(access.value.lastValue.rules.map((rule) => rule.topic).filter((topic) => /^[-_A-Za-z0-9]{1,64}$/.test(topic)))
  return { sides: [
    { id: 'unregistered', title: '有具名規則但未登錄', help: '', names: [...ruled].filter((name) => !registered.has(name)).sort() },
    { id: 'without-rule', title: '已登錄但無同名精確規則', help: '萬用規則或預設權限仍可能適用，請檢查權限後再判斷。', names: [...registered].filter((name) => !ruled.has(name)).sort() },
  ] }
})

/** 清單中每筆登錄的補充欄位。 */
const describe = (topic: TopicNote) => [
  { label: '服務名稱', text: topic.serviceName }, { label: '分類', text: topic.category }, { label: '環境', text: topic.environment },
  { label: '重要度', text: topic.importance && importances[topic.importance] }, { label: '標籤', items: topic.tags },
  { label: '發送帳號', items: topic.publishers, accounts: true }, { label: '訂閱帳號', items: topic.subscribers, accounts: true },
]

/** 移到表單欄位，讓鍵盤與螢幕閱讀器使用者直接接著輸入。等待期間可能已離開頁面，那時不需要移動。 */
async function focusField(id: string) {
  await nextTick()
  form.value?.querySelector<HTMLInputElement>(id)?.focus()
}

/** 清空表單，回到登錄新主題的狀態。 */
function resetDraft() {
  original = { ...blank }
  Object.assign(draft, original)
  formProblem.value = ''
}

/** 主動放棄修改，有內容會遺失時先確認。等待結果時不處理，失敗後才能接著修改。 */
async function cancelEdit() {
  if (saving.value || !await confirmDiscard()) return
  resetDraft()
  await focusField('#topic-name')
}

/**
 * 沿用同一份表單修改，名稱固定不變，因此先確認能否捨棄目前的內容。陣列轉成文字後再編輯，取消時不會動到清單。
 * 等待結果時不切換，否則完成後會清掉另一筆的內容。
 */
async function edit(topic: TopicNote) {
  if (saving.value || !await confirmDiscard()) return
  original = {
    ...topic, tags: topic.tags.join('\n'), publishers: topic.publishers.join('\n'), subscribers: topic.subscribers.join('\n'), editing: true,
  }
  Object.assign(draft, original)
  formProblem.value = ''
  void focusField('#topic-description')
}

/**
 * 執行一次變更並更新清單，傳回是否成功。按鈕保持可聚焦，因此在這裡擋下重複送出。
 * 上一筆移除的內容只留在畫面上，下一個操作成功才放棄復原，失敗時不能連它一起遺失。
 */
async function change(action: () => Promise<unknown>, done: string) {
  if (saving.value) return false
  saving.value = true
  formProblem.value = ''
  if (!removed.value) message.value = ''
  try {
    await action()
    // 清單更新後才說完成：在那之前其他按鈕還不會有反應。
    await reloadTopics()
    removed.value = undefined
    message.value = done
    return true
  } catch (error) {
    formProblem.value = describeError(error)
    return false
  } finally {
    saving.value = false
  }
}

/** 一律送出所有欄位：後台會保留省略的欄位，漏送就無法清空，復原也會不完整。 */
const save = ({ name, ...content }: TopicNote, editing = false) => request(editing ? 'PUT' : 'POST', `/api/topics/${encodeURIComponent(name)}`, content)

/** 每行一項，略過空行。其餘規則由後台檢查並說明。 */
const lines = (text: string) => text.split('\n').map((line) => line.trim()).filter(Boolean)

/** 登錄或修改。已登錄的名稱要從清單編輯，避免不小心蓋掉原本的內容。 */
async function submit() {
  if (!draft.editing && topics.value!.some((topic) => topic.name === draft.name)) {
    formProblem.value = `「${draft.name}」已經登錄過，請在清單中編輯。`
    return focusField('#topic-name')
  }
  const { editing, ...fields } = draft
  const topic = { ...fields, tags: lines(fields.tags), publishers: lines(fields.publishers), subscribers: lines(fields.subscribers) }
  if (saving.value) return
  submitting = true
  const saved = await change(() => save(topic, editing), editing ? `已更新「${topic.name}」。` : `已登錄「${topic.name}」。`)
  submitting = false
  if (!saved) return
  resetDraft()
  await focusField('#topic-name')
}

/** 只刪除後台的登錄，可以復原，因此不另外詢問。原本的按鈕會消失，焦點移到復原。 */
async function remove(topic: TopicNote) {
  if (draft.editing && draft.name === topic.name && !await confirmDiscard()) return
  if (!await change(() => request('DELETE', `/api/topics/${encodeURIComponent(topic.name)}`), `已移除「${topic.name}」。`)) return
  if (draft.editing && draft.name === topic.name) resetDraft()
  await offerUndo(topic)
}

/** 顯示復原並移入焦點；操作期間可能已離開頁面，那時不需要移動。 */
async function offerUndo(topic: TopicNote) {
  removed.value = topic
  await nextTick()
  undo.value?.focus()
}

/** 把剛移除的登錄完整加回來。失敗時保留復原，否則內容就找不回來了。 */
async function restore(topic: TopicNote) {
  if (await change(() => save(topic), `已復原「${topic.name}」。`)) return focusField('#topic-name')
  message.value = `「${topic.name}」還沒有復原。`
  await offerUndo(topic)
}
</script>

<template>
  <PageHeader title="主題與規則" :pending="pending" :problem="topicsProblem || accessProblem" :time="access?.lastSuccessAt ? `資料時間 ${showTime(access.lastSuccessAt)}` : undefined" @reload="reloadTopics(); reloadAccess()" />
  <p role="status" class="not-empty:mb-4 wrap-anywhere">{{ notice }}</p>
  <section class="mb-10" aria-labelledby="topics-heading">
    <h2 id="topics-heading" class="text-lg font-bold">已登錄的主題</h2>
    <p>你自己記下的主題用途，只存在後台。ntfy 不提供主題清單，因此這裡不是所有使用中的主題。</p>
    <p class="mb-3">發送與訂閱帳號只是預期用途，不代表帳號存在、實際訂閱或已獲授權。</p>

    <search v-if="topics" class="mb-3 flex flex-wrap gap-x-4 gap-y-3">
      <div class="grid min-w-[min(12rem,100%)] flex-1 gap-1.5">
        <Label for="topic-query">搜尋登錄</Label>
        <Input id="topic-query" v-model="query" type="search" name="query" autocomplete="off" autocapitalize="off" spellcheck="false" />
      </div>
      <div v-for="{ key, label, values } in filters" :key="key" class="grid min-w-[min(8rem,100%)] flex-1 gap-1.5">
        <Label :for="`filter-${key}`">{{ label }}</Label>
        <select :id="`filter-${key}`" v-model="conditions[key]" :name="key" autocomplete="off"
          class="min-h-10 min-w-0 rounded-md border border-input bg-card px-2 text-base text-foreground pointer-coarse:min-h-12">
          <option value="">全部</option>
          <option v-for="value in values" :key="value" :value="value" translate="no">{{ value }}</option>
        </select>
      </div>
      <ListOrder id="topic-order" v-model="conditions.order" />
      <Button type="button" variant="outline" class="self-end" @click="clearFilters">清除條件</Button>
    </search>
    <p id="topic-count" role="status" tabindex="-1" class="mb-2 w-fit text-muted-foreground tabular-nums">{{ count }}</p>

    <div role="status">
      <p v-if="message" class="mb-3 flex flex-wrap items-center gap-x-4 gap-y-2">
        {{ message }}{{ topicsProblem ? '清單未更新，請重新整理，無須重送。' : '' }}
        <button v-if="removed" ref="undo" type="button" class="text-primary underline underline-offset-4 pointer-coarse:min-h-11" @click="restore(removed)">復原</button>
      </p>
    </div>

    <template v-if="topics">
      <p v-if="topics.length === 0" class="mb-4 text-muted-foreground">還沒有登錄任何主題。</p>
      <p v-else-if="total === 0" class="mb-4">查無符合的登錄，請調整搜尋文字或篩選條件。</p>
      <ul v-else class="mb-5">
        <li v-for="topic in shown" :key="topic.name" data-topic :data-name="topic.name" tabindex="-1" class="flex flex-wrap items-center gap-x-4 gap-y-2 border-t py-2.5 last:border-b">
          <div class="min-w-[min(10rem,100%)] flex-1">
            <p class="font-mono font-bold wrap-anywhere" translate="no">{{ topic.name }}</p>
            <p class="wrap-anywhere">{{ topic.description }}</p>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <CopyButton label="主題" :text="topic.name" />
            <Button variant="outline" size="sm" :aria-label="`編輯 ${topic.name}`" @click="edit(topic)">編輯</Button>
            <Button variant="outline" size="sm" :aria-label="`移除 ${topic.name}`" @click="remove(topic)">移除</Button>
          </div>
          <dl class="grid w-full grid-cols-[repeat(auto-fill,minmax(min(14rem,100%),1fr))] gap-x-6 gap-y-1">
            <div v-for="field in describe(topic)" :key="field.label" class="flex gap-2">
              <dt class="shrink-0 text-muted-foreground">{{ field.label }}</dt>
              <dd class="flex min-w-0 flex-wrap content-start gap-1 wrap-anywhere" :translate="field.accounts ? 'no' : undefined">
                <template v-if="field.text">{{ field.text }}</template>
                <template v-else-if="field.items?.length">
                  <span v-for="item in field.items" :key="item" class="min-w-0 rounded-sm bg-accent px-1.5 text-accent-foreground">{{ item }}</span>
                </template>
                <span v-else class="text-muted-foreground">未指定</span>
              </dd>
            </div>
          </dl>
        </li>
      </ul>
      <ListPager v-model:size="conditions.size" label="登錄" :total="total" :page="page" :pages="pages" @turn="turn($event, 'topic-count')" />
    </template>

    <form v-if="topics" ref="form" class="grid gap-3 rounded-md border bg-card p-4" aria-labelledby="topic-form-heading" @submit.prevent="submit">
      <h3 id="topic-form-heading" class="font-bold">{{ draft.editing ? '修改登錄' : '登錄主題' }}</h3>
      <div class="grid gap-1.5">
        <Label for="topic-name">主題名稱</Label>
        <Input
          id="topic-name" v-model="draft.name" name="topic" required maxlength="64" pattern="[\-_A-Za-z0-9]+" class="font-mono read-only:opacity-70"
          :readonly="draft.editing" autocomplete="off" autocapitalize="off" spellcheck="false" aria-describedby="topic-name-help"
        />
        <p id="topic-name-help" class="text-muted-foreground">英文字母、數字、- 與 _，不含萬用字元 *。</p>
      </div>
      <div class="grid gap-1.5">
        <Label for="topic-description">用途說明</Label>
        <Input id="topic-description" v-model="draft.description" name="description" required maxlength="200" autocomplete="off" />
      </div>
      <fieldset class="grid min-w-0 gap-3 sm:grid-cols-2" aria-describedby="topic-details-help">
        <legend class="mb-2 font-bold">補充資料（選填）</legend>
        <p id="topic-details-help" class="text-muted-foreground sm:col-span-full">內容會以純文字進入備份，不要填入密碼或 Token。帳號不必已經存在。</p>
        <div v-for="field in textFields" :key="field.key" class="grid content-start gap-1.5">
          <Label :for="field.id">{{ field.label }}</Label>
          <Input :id="field.id" v-model="draft[field.key]" :name="field.key" :maxlength="field.maximum" autocomplete="off" />
        </div>
        <div class="grid content-start gap-1.5">
          <Label for="topic-importance">重要度</Label>
          <select id="topic-importance" v-model="draft.importance" name="importance" class="min-h-10 rounded-md border border-input bg-card px-3 text-base text-foreground pointer-coarse:min-h-11">
            <option v-for="(label, value) in importances" :key="value" :value="value">{{ label }}</option>
          </select>
        </div>
        <div v-for="field in listFields" :key="field.key" class="grid content-start gap-1.5" :class="{ 'sm:col-span-full': field.key === 'tags' }">
          <Label :for="`topic-${field.key}`">{{ field.label }}</Label>
          <textarea
            :id="`topic-${field.key}`" v-model="draft[field.key]" :name="field.key" rows="2" autocomplete="off" autocapitalize="off" spellcheck="false"
            class="field-sizing-content max-h-60 min-h-18 w-full min-w-0 rounded-md border border-input bg-card px-3 py-1.5 text-base" :aria-describedby="`topic-${field.key}-help`"
          />
          <p :id="`topic-${field.key}-help`" class="text-muted-foreground">{{ field.help }}</p>
        </div>
      </fieldset>
      <p v-if="formProblem" role="alert" class="text-destructive">{{ formProblem }}</p>
      <div class="flex flex-wrap gap-2">
        <Button type="submit" :aria-disabled="saving">{{ draft.editing ? '儲存修改' : '登錄' }}</Button>
        <Button v-if="draft.editing" type="button" variant="outline" :aria-disabled="saving" @click="cancelEdit">取消修改</Button>
      </div>
    </form>
  </section>

  <section id="reconcile" class="mb-10" aria-labelledby="reconcile-heading">
    <h2 id="reconcile-heading" class="text-lg font-bold">登錄與規則核對</h2>
    <p class="mb-3">以區分大小寫的完整名稱比對。只列出差異，不會自動登錄或修改規則，也不代表實際權限。</p>
    <p v-if="!reconciliation.sides">暫時無法核對。{{ reconciliation.reason }}</p>
    <div v-else class="grid gap-x-8 gap-y-5 sm:grid-cols-2">
      <div v-for="side in reconciliation.sides" :id="side.id" :key="side.id" class="min-w-0">
        <h3 class="font-bold tabular-nums">{{ side.title }}：{{ side.names.length }} 個</h3>
        <p v-if="side.names.length && side.help" class="text-muted-foreground">{{ side.help }}</p>
        <ul v-if="side.names.length" class="mt-1.5">
          <li v-for="name in side.names" :key="name" class="flex flex-wrap items-center justify-between gap-x-4 border-t py-1.5 last:border-b">
            <span class="min-w-0 font-mono wrap-anywhere" translate="no">{{ name }}</span>
            <RouterLink
              :to="{ path: '/permissions', query: { topic: name } }" :aria-label="`檢查權限 ${name}`"
              class="text-primary underline underline-offset-4 pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:items-center"
            >
              檢查權限
            </RouterLink>
          </li>
        </ul>
      </div>
    </div>
  </section>

  <section v-if="access" aria-labelledby="rules-heading">
    <h2 id="rules-heading" class="text-lg font-bold">ntfy 的權限規則</h2>
    <p class="mb-3">
      含有 * 的是萬用規則，會套用到所有符合的主題，數量不等於主題數。要修改單一主題的規則，請到<RouterLink to="/accounts" class="text-primary underline underline-offset-4">帳號</RouterLink>展開該帳號。
    </p>
    <ReadingNotice :reading="access" />
    <template v-if="access.lastValue">
      <p class="mb-3">沒有任何規則符合時：<strong>{{ describePermission(access.lastValue.defaultAccess) }}</strong></p>
      <p v-if="access.lastValue.rules.length === 0">ntfy 目前沒有任何權限規則。</p>
      <div v-else class="rules">
        <table class="w-full">
          <caption class="pb-2 text-left text-muted-foreground tabular-nums">共 {{ access.lastValue.rules.length }} 條規則</caption>
          <thead>
            <tr class="text-left">
              <th scope="col">主題樣式</th>
              <th scope="col">適用帳號</th>
              <th scope="col">權限</th>
              <th scope="col">來源</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="rule in access.lastValue.rules" :key="`${rule.username} ${rule.topic}`">
              <th scope="row" class="text-left">
                <span class="font-mono wrap-anywhere" translate="no">{{ rule.topic }}</span>
                <span v-if="rule.topic.includes('*')" class="ml-2 rounded-sm bg-accent px-1.5 py-0.5 text-sm font-normal whitespace-nowrap text-accent-foreground">萬用</span>
              </th>
              <td data-label="適用帳號">
                <template v-if="rule.username === '*'">所有人</template>
                <span v-else class="wrap-anywhere" translate="no">{{ rule.username }}</span>
              </td>
              <td data-label="權限">{{ describePermission(rule.permission) }}</td>
              <td data-label="來源">{{ rule.provisioned ? '設定檔' : '手動設定' }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <p class="mt-3 text-muted-foreground">「所有人」的規則也適用於沒有對應規則的登入帳號，不只是匿名使用者。</p>
    </template>
  </section>
</template>

<style scoped>
.rules {
  container-type: inline-size;
}

.rules :is(th, td) {
  border-block-end: 1px solid var(--border);
  padding-block: 0.5rem;
  padding-inline-end: 1rem;
  vertical-align: baseline;
}

/* 放不下四欄時每條規則自成一段，欄名改放在各值前面。 */
@container (width < 34rem) {
  .rules thead {
    display: none;
  }

  .rules :is(tbody, tr, th, td) {
    display: block;
  }

  .rules tr {
    border-block-end: 1px solid var(--border);
    padding-block: 0.625rem;
  }

  .rules :is(th, td) {
    border: 0;
    padding: 0;
  }

  .rules td::before {
    content: attr(data-label) "：";
    color: var(--muted-foreground);
  }
}
</style>
