<script setup lang="ts">
import { until } from '@vueuse/core'
import { computed, nextTick, ref, shallowRef, toRefs, useTemplateRef } from 'vue'
import { describeError } from '@/api'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import ListOrder from '@/components/ListOrder.vue'
import ListPager from '@/components/ListPager.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import StateMark from '@/components/StateMark.vue'
import TopicDialog from '@/components/TopicDialog.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { useList } from '@/list'
import { describePermission, formatTime, importances, type Snapshot, type TopicNote } from '@/ntfy'
import { request } from '@/session'
import { saveTopic } from '@/topics'
import { useArrival, useTime, useWorkspace } from '@/workspace'

const showTime = useTime()
// 分開讀取：ntfy 沒有回應時，本機的主題說明仍能立即顯示與修改。
const { data: topics, problem: topicsProblem, pending: topicsPending, readAt: topicsReadAt, reload: reloadTopics } = useFetched(() => request<TopicNote[]>('GET', '/api/topics'))
// /api/acl 不含版本狀態，改讀同一次觀測的完整結果，才知道規則是否來自驗證過的版本。
const { data: snapshot, problem: accessProblem, pending, reload: reloadAccess } = useFetched(() => request<Snapshot>('GET', '/api/accounts'))
const access = computed(() => snapshot.value?.access)

const undo = useTemplateRef<HTMLElement>('undo')
/** 操作結果的說明，清單中沒有可以定位的項目時接手焦點。 */
const outcome = useTemplateRef('outcome')
/** 開啟中的表單：有 topic 時為修改，name 是從核對區帶入的名稱。 */
const editing = shallowRef<{ topic?: TopicNote; name?: string }>()
// 每次開啟都建立新的對話框。瀏覽器稍後才通知關閉，沿用同一個時，快速關閉再開啟會把新的也關掉。
const opened = ref(0)
/** 正在寫入或等待清單更新，這時不接受下一個操作。 */
const saving = ref(false)
const problem = ref('')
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

/** 讀取期間不提示，避免畫面閃動；讀取結束仍無法核對時要說明，否則會被當成沒有缺漏。 */
const hint = computed(() => {
  if (topicsPending.value || pending.value) return
  const { sides } = reconciliation.value
  if (!sides) return { text: '目前無法核對登錄與規則', action: '查看原因' }
  const count = sides[0]!.names.length
  return count ? { text: `${count} 個主題有具名規則但未登錄`, action: '查看' } : undefined
})
const reconcileHeading = useTemplateRef('reconcileHeading')

/** 每筆登錄的欄位。短欄位兩兩合成一組，都沒有填時只說一次未指定。 */
const describe = (topic: TopicNote) => [
  { label: '服務與分類', texts: [topic.serviceName, topic.category] },
  { label: '環境與重要度', texts: [topic.environment, topic.importance && importances[topic.importance]] },
  { label: '預期發送帳號', accounts: topic.publishers }, { label: '預期訂閱帳號', accounts: topic.subscribers },
]

/** 開啟表單。上一次操作的錯誤已經不適用，復原則保留到下一次成功寫入。 */
function open(next: { topic?: TopicNote; name?: string }) {
  if (saving.value) return
  problem.value = ''
  editing.value = next
  opened.value++
}

/** 重新讀取並等到最後一次讀取完成，途中按下重新整理時才不會以舊清單判斷。 */
async function refresh() {
  await reloadTopics()
  await until(topicsPending).toBe(false)
}

/** 說明結果並移到該筆主題。被條件擋住時清除條件，否則會像是沒有存到；確認清單真的有這一筆才清除。 */
async function locate(name: string, done: string) {
  // 更新期間可能已離開頁面，條件會保留到下次進入，不能再改動。
  if (!outcome.value) return
  const listed = !topicsProblem.value && topics.value!.some((topic) => topic.name === name)
  const hidden = listed && !matches.value.some((topic) => topic.name === name)
  if (hidden) clearFilters()
  if (listed) reveal(name)
  message.value = done + (hidden ? '已清除搜尋與篩選條件。' : listed || topicsProblem.value ? '' : '目前的清單中沒有這一筆，可能已被移除。')
  await nextTick()
  const row = [...document.querySelectorAll<HTMLElement>('main [data-topic]')].find((element) => element.dataset.name === name)
  ;(listed && row || outcome.value)?.focus()
}

/** 表單已經寫入成功。之後的讀取失敗只影響清單，因此分開說明，不讓人誤以為要重送。 */
async function finish(name: string, done: string) {
  removed.value = undefined
  message.value = ''
  saving.value = true
  await refresh()
  saving.value = false
  await locate(name, done)
}

/**
 * 執行一次移除或復原並更新清單，傳回是否成功。按鈕保持可聚焦，因此在這裡擋下重複送出。
 * 上一筆移除的內容只留在畫面上，下一個操作成功才放棄復原，失敗時不能連它一起遺失。
 */
async function change(action: () => Promise<unknown>, done: string) {
  if (saving.value) return false
  saving.value = true
  problem.value = ''
  if (!removed.value) message.value = ''
  try {
    await action()
    // 清單更新後才說完成：在那之前其他按鈕還不會有反應。
    await refresh()
    removed.value = undefined
    message.value = done
    return true
  } catch (error) {
    problem.value = describeError(error)
    return false
  } finally {
    saving.value = false
  }
}

/** 只刪除後台的登錄，可以復原，因此不另外詢問。原本的按鈕會消失，焦點移到復原。 */
async function remove(topic: TopicNote) {
  if (await change(() => request('DELETE', `/api/topics/${encodeURIComponent(topic.name)}`), `已移除「${topic.name}」。`)) await offerUndo(topic)
}

/** 顯示復原並移入焦點；操作期間可能已離開頁面，那時不需要移動。 */
async function offerUndo(topic: TopicNote) {
  removed.value = topic
  await nextTick()
  undo.value?.focus()
}

/** 把剛移除的登錄完整加回來。失敗時保留復原，否則內容就找不回來了。 */
async function restore(topic: TopicNote) {
  const done = `已復原「${topic.name}」。`
  if (await change(() => saveTopic('POST', topic), done)) return locate(topic.name, done)
  message.value = `「${topic.name}」還沒有復原。`
  await offerUndo(topic)
}
</script>

<template>
  <PageHeader title="主題與規則" :pending="pending" :problem="topicsProblem || accessProblem" :time="access?.lastSuccessAt ? `資料時間 ${showTime(access.lastSuccessAt)}` : undefined" @reload="reloadTopics(); reloadAccess()" />
  <p role="status" class="not-empty:mb-4 wrap-anywhere">{{ notice }}</p>
  <Button v-if="topics" data-register class="mb-4" :aria-disabled="saving" @click="open({})">登錄主題</Button>
  <p v-if="hint" data-hint class="mb-4 flex flex-wrap items-center gap-x-2.5">
    <StateMark tone="warning" />
    <span class="min-w-0">{{ hint.text }}</span>
    <button type="button" class="text-primary underline underline-offset-4 pointer-coarse:min-h-11" @click="reconcileHeading!.focus()">{{ hint.action }}</button>
  </p>

  <section class="mb-10" aria-labelledby="topics-heading">
    <h2 id="topics-heading" class="sr-only">已登錄的主題</h2>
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

    <p v-if="problem" role="alert" class="mb-3 text-destructive">{{ problem }}</p>
    <div ref="outcome" role="status" tabindex="-1" class="w-fit wrap-anywhere not-empty:mb-3">
      <p v-if="message" class="flex flex-wrap items-center gap-x-4 gap-y-2">
        {{ message }}{{ topicsProblem ? '清單未更新，請重新整理，無須重送。' : '' }}
        <button v-if="removed" ref="undo" type="button" class="text-primary underline underline-offset-4 pointer-coarse:min-h-11" @click="restore(removed)">復原</button>
      </p>
    </div>

    <template v-if="topics">
      <p v-if="topics.length === 0" class="mb-4 text-muted-foreground">還沒有登錄任何主題。</p>
      <p v-else-if="total === 0" class="mb-4">查無符合的登錄，請調整搜尋文字或篩選條件。</p>
      <template v-else>
        <!-- 欄名只供對照，各筆自己的標籤才會被讀出，因此對輔助技術隱藏。 -->
        <div data-columns aria-hidden="true" class="columns pb-1.5 text-sm text-muted-foreground">
          <span>主題與用途</span><span>服務與分類</span><span>環境與重要度</span><span>預期發送帳號</span><span>預期訂閱帳號</span>
        </div>
        <ul class="mb-4">
          <li v-for="topic in shown" :key="topic.name" data-topic :data-name="topic.name" tabindex="-1" class="record grid gap-x-4 gap-y-2 border-t py-3 last:border-b">
            <div class="min-w-0">
              <p class="font-mono font-bold wrap-anywhere" translate="no">{{ topic.name }}</p>
              <p class="wrap-anywhere">{{ topic.description }}</p>
              <p v-if="topic.tags.length" class="mt-1 flex flex-wrap gap-1 wrap-anywhere">
                <span class="mr-1 text-muted-foreground @min-[58rem]:sr-only">標籤</span>
                <span v-for="tag in topic.tags" :key="tag" class="min-w-0 rounded-sm bg-accent px-1.5 text-accent-foreground">{{ tag }}</span>
              </p>
            </div>
            <dl class="fields grid grid-cols-[repeat(auto-fill,minmax(min(14rem,100%),1fr))] gap-x-6 gap-y-1">
              <div v-for="field in describe(topic)" :key="field.label" class="flex min-w-0 gap-2">
                <dt class="shrink-0 text-muted-foreground @min-[58rem]:sr-only">{{ field.label }}</dt>
                <dd v-if="field.accounts?.length" class="flex min-w-0 flex-wrap content-start gap-1 wrap-anywhere" translate="no">
                  <span v-for="account in field.accounts" :key="account" class="min-w-0 rounded-sm bg-accent px-1.5 text-accent-foreground">{{ account }}</span>
                </dd>
                <dd v-else-if="field.texts?.some(Boolean)" class="min-w-0 wrap-anywhere">
                  <p v-for="(text, index) in field.texts" :key="index" :class="{ 'text-muted-foreground': index || !text }">{{ text || '未指定' }}</p>
                </dd>
                <dd v-else class="text-muted-foreground">未指定</dd>
              </div>
            </dl>
            <div class="actions flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
              <CopyButton label="主題" :text="topic.name" />
              <RouterLink
                :to="{ path: '/permissions', query: { topic: topic.name } }" :aria-label="`檢查權限 ${topic.name}`"
                class="text-primary underline underline-offset-4 pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:items-center"
              >
                檢查權限
              </RouterLink>
              <Button variant="outline" size="sm" :aria-disabled="saving" :aria-label="`編輯 ${topic.name}`" @click="open({ topic })">編輯</Button>
              <Button variant="outline" size="sm" :aria-disabled="saving" :aria-label="`移除 ${topic.name}`" @click="remove(topic)">移除</Button>
            </div>
          </li>
        </ul>
      </template>
      <ListPager v-model:size="conditions.size" label="登錄" :total="total" :page="page" :pages="pages" @turn="turn($event, 'topic-count')" />
    </template>
    <p class="mt-3 max-w-[43rem] text-muted-foreground">
      你自己記下的主題用途，只存在後台。ntfy 不提供主題清單，因此這裡不是所有使用中的主題。預期發送與訂閱帳號不代表帳號存在、實際訂閱或已獲授權，請以「檢查權限」為準。
    </p>
  </section>

  <section id="reconcile" class="mb-10" aria-labelledby="reconcile-heading">
    <h2 id="reconcile-heading" ref="reconcileHeading" tabindex="-1" class="w-fit text-lg font-bold">登錄與規則核對</h2>
    <p class="mb-3 max-w-[43rem]">以區分大小寫的完整名稱比對。只列出差異，不會自動登錄或修改規則，也不代表實際權限。</p>
    <p v-if="!reconciliation.sides">暫時無法核對。{{ reconciliation.reason }}</p>
    <div v-else class="grid gap-x-8 gap-y-5 sm:grid-cols-2">
      <div v-for="side in reconciliation.sides" :id="side.id" :key="side.id" class="min-w-0">
        <h3 class="font-bold tabular-nums">{{ side.title }}：{{ side.names.length }} 個</h3>
        <p v-if="side.names.length && side.help" class="text-muted-foreground">{{ side.help }}</p>
        <ul v-if="side.names.length" class="mt-1.5">
          <li v-for="name in side.names" :key="name" class="flex flex-wrap items-center justify-between gap-x-4 border-t py-1.5 last:border-b">
            <span class="min-w-0 font-mono wrap-anywhere" translate="no">{{ name }}</span>
            <span class="flex flex-wrap items-center gap-x-3">
              <RouterLink
                :to="{ path: '/permissions', query: { topic: name } }" :aria-label="`檢查權限 ${name}`"
                class="text-primary underline underline-offset-4 pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:items-center"
              >
                檢查權限
              </RouterLink>
              <Button v-if="side.id === 'unregistered'" variant="outline" size="sm" :aria-disabled="saving" :aria-label="`登錄 ${name}`" @click="open({ name })">登錄</Button>
            </span>
          </li>
        </ul>
      </div>
    </div>
  </section>

  <section v-if="access" aria-labelledby="rules-heading">
    <h2 id="rules-heading" class="text-lg font-bold">ntfy 的權限規則</h2>
    <p class="mb-3 max-w-[43rem]">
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
      <p class="mt-3 max-w-[43rem] text-muted-foreground">「所有人」的規則也適用於沒有對應規則的登入帳號，不只是匿名使用者。</p>
    </template>
  </section>
  <TopicDialog
    v-if="editing" :key="opened" v-bind="editing" :registered="topics!.map((topic) => topic.name)"
    :snapshot="pending || accessProblem ? undefined : snapshot" :rules-problem="pending ? '' : accessProblem"
    @done="finish" @close="editing = undefined"
  />
</template>

<style scoped>
.columns {
  display: none;
}

/* 欄名與各筆共用同一組欄寬才會對齊；欄位清單只在窄版自成一塊，這裡讓內容直接成為各欄。較窄時操作排成兩列，把寬度留給帳號。 */
@container (width >= 58rem) {
  .columns,
  .record {
    display: grid;
    grid-template-columns: minmax(0, 1.8fr) minmax(0, 0.95fr) minmax(0, 0.75fr) minmax(0, 1.45fr) minmax(0, 1.45fr) 8.25rem;
    column-gap: 1rem;
  }

  .record {
    align-items: baseline;
    padding-block: 0.625rem;
  }

  .fields,
  .fields > div {
    display: contents;
  }

  .actions {
    justify-content: end;
  }
}

@container (width >= 75rem) {
  .columns,
  .record {
    grid-template-columns: minmax(0, 1.8fr) minmax(0, 0.9fr) minmax(0, 0.7fr) minmax(0, 1.5fr) minmax(0, 1.5fr) 16rem;
  }
}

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
