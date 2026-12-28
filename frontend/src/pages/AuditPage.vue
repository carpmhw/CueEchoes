<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { actions, decisions, outcomes, outcomeLabel, type AuditEntry } from '@/audit'
import { ApiError, describeError } from '@/api'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { describePermission } from '@/ntfy'
import { request } from '@/session'
import { useTime } from '@/workspace'

const showTime = useTime()

interface AuditPage {
  entries: AuditEntry[]
  next: number | null
  retentionDays: number
}

const route = useRoute()
const router = useRouter()
const labels = { from: '開始日期', to: '結束日期', account: '帳號', topic: '主題', action: '動作代號', trackingId: '追蹤碼', outcome: '原始結果' }
const keys = Object.keys(labels) as (keyof typeof labels)[]
const applied = computed(() => {
  const query: Record<string, string> = { unresolved: 'false' }
  for (const key of [...keys, 'unresolved']) {
    const value = route.query[key]
    if (typeof value === 'string') query[key] = key === 'unresolved' ? value.trim().toLowerCase() : value
  }
  return query
})
const draft = ref({ outcome: '', ...applied.value } as Record<string, string>)
const downloading = ref(false)
const downloadError = ref('')
const dirty = computed(() => [...keys, 'unresolved'].some(key => (draft.value[key] ?? '') !== (applied.value[key] ?? '')))
const formats = ['csv', 'json'] as const
/** 僅在完整收到正確格式後建立下載連結，避免將錯誤頁存成附件。 */
async function download(format: typeof formats[number]) {
  if (!data.value || dirty.value || pending.value || problem.value || downloading.value) return
  downloading.value = true
  downloadError.value = ''
  try {
    const params = new URLSearchParams({ format, ...data.value.query })
    const blob = await request<Blob>('GET', `/api/audit/export?${params}`, undefined, format === 'csv' ? 'text/csv' : 'application/json')
    const link = document.createElement('a')
    link.href = URL.createObjectURL(blob)
    link.download = `audit.${format}`
    link.click()
    setTimeout(() => URL.revokeObjectURL(link.href), 1000)
  } catch (error) {
    downloadError.value = describeError(error)
  } finally {
    downloading.value = false
  }
}
/** 只有已套用的條件才進入歷史紀錄。 */
function applyFilters() {
  const query = Object.fromEntries(Object.entries(draft.value).filter(([key, value]) => value && !(key === 'unresolved' && value === 'false')))
  void router.push({ path: '/audit', query })
}

/** 讀取一頁並記下當時的篩選條件；讀取失敗時畫面會保留舊清單，說明必須依清單而不是核取方塊顯示。 */
async function fetchPage(query: Record<string, string>, before?: number) {
  const params = new URLSearchParams(query)
  if (before) params.set('before', String(before))
  return { ...await request<AuditPage>('GET', `/api/audit?${params}`), query, onlyUnresolved: query.unresolved === 'true' }
}
const moreProblem = ref('')
const loadingMore = ref(false)
let generation = 0
const { data, problem, pending, readAt, reload } = useFetched(() => {
  generation++
  downloadError.value = ''
  loadingMore.value = false
  moreProblem.value = ''
  for (const key of [...keys, 'unresolved']) {
    const value = route.query[key]
    if (value !== undefined && (typeof value !== 'string' || !value))
      return Promise.reject(new ApiError(400, 'invalid-filter', 0, '網址條件空白或重複，請清除後重新查詢。'))
  }
  return fetchPage(applied.value)
})
watch(applied, query => {
  draft.value = { outcome: '', ...query }
  void reload()
})

/** 接續讀取較舊的紀錄。期間若已重新整理或切換篩選，就捨棄這次結果，避免混入不同條件的內容。 */
async function loadMore() {
  if (loadingMore.value || pending.value || problem.value) return
  const turn = generation
  const current = data.value!
  loadingMore.value = true
  moreProblem.value = ''
  try {
    const page = await fetchPage(current.query, current.next!)
    if (turn === generation) data.value = { ...page, entries: [...current.entries, ...page.entries] }
  } catch (error) {
    if (turn === generation) moreProblem.value = describeError(error)
  } finally {
    if (turn === generation) loadingMore.value = false
  }
}
</script>

<template>
  <PageHeader title="操作紀錄" :pending="pending" :problem="problem" :time="data && `讀取時間 ${showTime(readAt)}，由新到舊`" @reload="reload" />
  <p class="mb-3 max-w-[43rem]">包含管理員密碼異動及從後台修改 ntfy 的操作。直接在 ntfy 主機上做的變更不會出現在這裡。</p>
  <search>
    <form action="/audit" method="get" autocomplete="off" class="filters mb-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-4" @submit.prevent="applyFilters">
      <label v-for="key in keys" :key="key" class="grid min-w-0 gap-1" :for="`audit-${key}`">
        {{ labels[key] }}
        <select v-if="key === 'outcome'" id="audit-outcome" v-model="draft.outcome" name="outcome" class="min-h-11 w-full min-w-0 rounded-md border bg-background px-2 text-foreground">
          <option value="">全部</option>
          <option v-for="(item, value) in outcomes" :key="value" :value="value">{{ item.label }}</option>
        </select>
        <input v-else :id="`audit-${key}`" v-model="draft[key]" :name="key" :type="key === 'from' || key === 'to' ? 'date' : 'text'"
          :list="key === 'action' ? 'actions' : undefined" autocapitalize="none" :spellcheck="false"
          class="min-h-11 w-full min-w-0 rounded-md border bg-background px-2">
      </label>
      <datalist id="actions"><option v-for="(label, code) in actions" :key="code" :value="code">{{ label }}</option></datalist>
      <div class="flex flex-wrap items-end gap-2">
        <Button type="submit">查詢</Button>
        <Button type="button" variant="outline" @click="draft = { outcome: '', unresolved: 'false' }; applyFilters()">清除</Button>
      </div>
    </form>
  </search>
  <div class="mb-3 grid gap-3 @min-[58rem]:flex @min-[58rem]:items-center @min-[58rem]:gap-6">
    <label class="flex min-h-11 w-fit shrink-0 items-center gap-2.5">
      <input v-model="draft.unresolved" true-value="true" false-value="false" type="checkbox" name="unresolved" class="size-4.5" @change="applyFilters">
      只看需要核對的項目
    </label>
    <template v-if="data">
      <p class="min-w-0 text-muted-foreground">下載包含所有符合條件的帳號與主題，最多 5,000 筆。請安全保管，檔案不會自動刪除。</p>
      <div class="flex flex-wrap gap-2 @min-[58rem]:ml-auto @min-[58rem]:shrink-0">
        <Button v-for="format in formats" :key="format" :data-format="format" variant="outline"
          :disabled="dirty || pending || !!problem || downloading" @click="download(format)">下載 {{ format.toUpperCase() }}</Button>
      </div>
    </template>
  </div>
  <template v-if="data">
    <p v-if="dirty" role="status">條件已變更，請先查詢再下載。</p>
    <p v-if="downloadError" role="alert" class="text-destructive">{{ downloadError }}</p>
    <p class="mb-3 max-w-[43rem] wrap-anywhere text-muted-foreground">保留 {{ data.retentionDays }} 天。顯示條件：{{ data.onlyUnresolved ? '待核對' : '全部紀錄' }}
      <template v-for="key in keys" :key="key"><span v-if="data.query[key]"> · {{ labels[key] }}：{{ data.query[key] }}</span></template>
    </p>
    <p v-if="data.onlyUnresolved && data.entries.length" class="mb-3 max-w-[43rem]">
      結果未知或滿 60 秒仍無結果時，請先查證再核對。無法確認時請保留原狀，不要重送。
    </p>
    <p v-if="data.entries.length === 0">{{ data.onlyUnresolved ? '沒有需要核對的項目。' : Object.keys(data.query).length > 1 ? '沒有符合條件的紀錄。' : '還沒有任何操作。' }}</p>
    <template v-else>
      <!-- 欄名只供對照，各筆自己的標籤才會被讀出，因此對輔助技術隱藏。 -->
      <div data-columns aria-hidden="true" class="columns pb-1.5 text-sm text-muted-foreground">
        <span>時間</span><span>操作與帳號</span><span>主題或 Token</span><span>結果</span><span>操作者</span><span>追蹤碼</span>
      </div>
      <ul>
        <li v-for="entry in data.entries" :key="entry.id" class="record grid gap-x-4 border-t py-3 last:border-b sm:grid-cols-[1fr_auto]">
          <div class="min-w-0">
            <p class="change wrap-anywhere">
              <span class="font-bold">{{ actions[entry.action] ?? entry.action }}</span>
              <span class="account ml-3" translate="no">{{ entry.username }}</span>
            </p>
            <!-- 沒有主題或 Token 時仍保留這一格，後面的欄位才不會往前移。 -->
            <div class="target">
              <p v-if="entry.topic" class="wrap-anywhere">
                <span class="font-mono" translate="no">{{ entry.topic }}</span><template v-if="entry.permission">：{{ describePermission(entry.permission) }}</template>
              </p>
              <p v-if="entry.token" class="wrap-anywhere">{{ entry.token }}</p>
            </div>
            <div class="result">
              <p class="flex items-baseline gap-2">
                <StateMark :tone="outcomes[entry.outcome].tone" class="self-center" />
                {{ outcomeLabel(entry) }}
              </p>
              <p v-if="entry.received !== null">{{ entry.received ? '測試接收端已收到' : '未驗證送達' }}</p>
              <p v-if="entry.review">人工核對：{{ decisions[entry.review.decision] }}</p>
            </div>
          </div>
          <div class="min-w-0 wrap-anywhere text-muted-foreground sm:text-right">
            <p class="time tabular-nums"><time :datetime="entry.startedAt">{{ showTime(entry.startedAt) }}</time></p>
            <p><span class="@min-[58rem]:sr-only">操作者 </span><span translate="no">{{ entry.actor }}</span></p>
            <p><span class="@min-[58rem]:sr-only">追蹤碼 </span><span class="font-mono" translate="no">{{ entry.trackingId }}</span> <CopyButton label="追蹤碼" :text="entry.trackingId" /></p>
            <RouterLink v-if="!pending" :to="{ path: `/audit/${entry.id}`, query: data.query.unresolved === 'false' ? { ...data.query, unresolved: undefined } : data.query }" class="text-primary underline">查看詳情</RouterLink>
          </div>
        </li>
      </ul>
    </template>
    <p v-if="moreProblem" role="alert" class="mt-4 text-destructive">{{ moreProblem }}</p>
    <Button v-if="data.next !== null" variant="outline" class="mt-4" :aria-disabled="loadingMore" @click="loadMore">{{ loadingMore ? '正在讀取…' : '顯示更早的紀錄' }}</Button>
  </template>
</template>

<style scoped>
.columns {
  display: none;
}

/* 欄名與各筆共用同一組欄寬才會對齊；兩個區塊只在窄版有作用，這裡讓內容直接成為各欄。 */
@container (width >= 58rem) {
  .columns,
  .record {
    display: grid;
    grid-template-columns: 9.75rem minmax(0, 1.35fr) minmax(0, 1.1fr) minmax(0, 1fr) 4rem 10.5rem 4.25rem;
    column-gap: 1rem;
  }

  .record {
    align-items: baseline;
    padding-block: 0.5rem;
    text-align: start;
  }

  .record > div {
    display: contents;
  }

  .record > div > * {
    grid-row: 1;
    text-align: start;
  }

  .time {
    grid-column: 1;
  }

  .change {
    grid-column: 2;
  }

  .target {
    grid-column: 3;
  }

  .result {
    grid-column: 4;
  }

  /* 放不下時整個帳號換到下一行，不從名稱中間的連字號斷開。 */
  .account {
    display: inline-block;
    max-inline-size: 100%;
    margin: 0;
  }

  .change > .font-bold {
    margin-inline-end: 0.75rem;
  }
}

/* 日期欄要這個寬度才看得到完整日期，放不下一列時維持每列四欄。 */
@container (width >= 68rem) {
  .filters {
    grid-template-columns: 9.5rem 9.5rem repeat(5, minmax(0, 1fr)) auto;
  }
}

/* 含時區的完整時間要這個寬度才能排成一行，較窄時讓時區換行。時間與追蹤碼欄依較寬的 DejaVu Sans 留寬。 */
@container (width >= 75rem) {
  .columns,
  .record {
    grid-template-columns: 15.75rem minmax(0, 1.35fr) minmax(0, 1.1fr) minmax(0, 1fr) 4rem 10.5rem 4.25rem;
  }
}
</style>
