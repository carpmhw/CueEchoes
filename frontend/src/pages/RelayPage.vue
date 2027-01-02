<script setup lang="ts">
import { computed, nextTick, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { describeError } from '@/api'
import CopyButton from '@/components/CopyButton.vue'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { adviseOn, describeOutcome, refusalReasons, results, type RelayDeliveryPage, type RelayStatus } from '@/relay'
import { request } from '@/session'
import { useTime } from '@/workspace'

/** Webhook 轉送的狀態、暫停開關與投遞紀錄。能不能開啟由部署設定決定，這一頁不顯示也不能修改憑證。 */
const showTime = useTime()
const route = useRoute()
const router = useRouter()
const { data: status, problem, pending, readAt, reload } = useFetched(() => request<RelayStatus>('GET', '/api/relay/status'))

/** 網址上的條件。無法辨識或重複時使用預設值，不送出後台會拒絕的查詢。 */
const applied = computed(() => {
  const { result, page } = route.query
  return { result: typeof result === 'string' && Object.hasOwn(results, result) ? result : '', page: typeof page === 'string' && /^[1-9]\d{0,5}$/.test(page) ? Number(page) : 1 }
})
const { data: list, problem: listProblem, pending: listPending, reload: reloadList } = useFetched(() => {
  const { result, page } = applied.value
  return request<RelayDeliveryPage>('GET', `/api/relay/deliveries?${new URLSearchParams({ ...(result && { result }), page: String(page) })}`)
})
const pages = computed(() => Math.max(1, Math.ceil(list.value!.total / list.value!.pageSize)))
/** 新的內容出現後要取得焦點的元素。換網址時路由會把焦點移到標題，從這一頁操作時要再移回來。 */
let focused = ''
watch(applied, async () => {
  await reloadList()
  await nextTick()
  if (focused) document.getElementById(focused)?.focus()
  focused = ''
})

/** 條件只放在網址，返回與重新登入後才會回到同一頁。省略預設值。 */
function show(result: string, page: number, focus: string) {
  focused = focus
  void router.push({ path: '/relay', query: { ...(result && { result }), ...(page > 1 && { page }) } })
}

/** 換到另一頁。到底時按鈕仍可聚焦，因此在這裡擋下。 */
function turn(page: number) {
  if (page < 1 || page > pages.value || listPending.value) return
  show(applied.value.result, page, 'deliveries-summary')
}

/** 目前能不能轉送，由最根本的原因開始判斷。 */
const state = computed(() => {
  const { deployment, problem: reason, paused, readOnly, resumeProblem } = status.value!
  if (deployment === 'disabled') return { tone: 'warning', title: '部署沒有開啟轉送', text: '需要時請依部署手冊準備憑證與網路，再把 Relay__Enabled 設為 true 並重新部署。' } as const
  if (deployment === 'unavailable') return { tone: 'bad', title: '轉送沒有啟動', text: `${reason}修正後重新部署。` } as const
  if (reason) return { tone: 'bad', title: '目前不能轉送', text: reason } as const
  if (paused === null) return { tone: 'bad', title: '無法確認是否暫停', text: '讀不到後台資料庫，期間收到的事件都會拒絕。請檢查資料卷。' } as const
  if (readOnly) return { tone: 'warning', title: '目前不能轉送', text: resumeProblem! } as const
  if (paused) return { tone: 'warning', title: '已暫停', text: '收到的事件會以 503 拒絕，不會送到 ntfy，恢復後也不會補送。' } as const
  return { tone: 'good', title: '轉送中', text: '通過驗證的事件會送到下方的主題，並通知它的訂閱者。' } as const
})
/** 暫停隨時可以操作，包含上次沒有存入資料庫時；恢復則要已經監聽。 */
const toggle = computed(() => {
  const { deployment, paused, pauseSaved } = status.value!
  if (!paused || !pauseSaved) return deployment === 'listening' || paused === false ? 'pause' : undefined
  return deployment === 'listening' ? 'resume' : undefined
})

const working = ref(false)
const notice = ref('')
const actionProblem = ref('')
let mounted = true
onUnmounted(() => { mounted = false })

/** 送出一次暫停或恢復，再讀取後台的實際狀態；失敗也要重讀，暫停可能只在這次執行期間生效。離開後不再更新。 */
async function change(action: 'pause' | 'resume') {
  if (working.value || action === 'resume' && status.value!.resumeProblem) return
  working.value = true
  notice.value = actionProblem.value = ''
  let failure = ''
  try {
    await request('POST', `/api/relay/${action}`)
  } catch (error) {
    failure = describeError(error)
  }
  if (!mounted) return
  await reload()
  if (failure) actionProblem.value = failure
  else notice.value = action === 'pause' ? '已暫停。已經送出的訊息不會撤回。' : '已恢復。暫停期間的事件不會補送。'
  working.value = false
}

const refused = computed(() => Object.entries(status.value!.refusals?.counts ?? {}).filter(([, count]) => count > 0))
const row = 'grid gap-x-4 border-t py-2 sm:grid-cols-[8rem_minmax(0,1fr)]'
</script>

<template>
  <PageHeader title="Webhook 轉送" :pending="pending" :problem="problem" :time="status && `讀取時間 ${showTime(readAt)}`" @reload="reload(); reloadList()" />
  <p class="mb-5">接收 Cloudflare Notifications 的 Webhook，驗證後送到一個固定的 ntfy 主題。後台或 Cloudflare Tunnel 停機時，這個來源的通知會中斷，也不會補送；請另外保留電子郵件通知。</p>

  <template v-if="status">
    <section aria-labelledby="relay-state" class="mb-7 rounded-md border bg-card p-4 wrap-anywhere">
      <div class="flex gap-2.5">
        <StateMark :tone="state.tone" class="mt-1.5" />
        <div class="min-w-0">
          <h2 id="relay-state" class="text-lg font-bold">{{ state.title }}</h2>
          <p id="relay-reason">{{ state.text }}</p>
          <p v-if="!status.pauseSaved" class="mt-1">暫停沒有存入資料庫，重新啟動後可能恢復轉送。請檢查資料卷，再暫停一次。</p>
        </div>
      </div>
      <Button v-if="toggle" id="relay-toggle" type="button" :variant="toggle === 'pause' ? 'outline' : 'default'" class="mt-3" aria-describedby="relay-reason"
        :aria-disabled="working || toggle === 'resume' && !!status.resumeProblem" @click="change(toggle)">{{ toggle === 'pause' ? '暫停轉送' : '恢復轉送' }}</Button>
      <p id="relay-notice" role="status" :class="{ 'mt-2': notice }">{{ notice }}</p>
      <p v-if="actionProblem" id="relay-problem" role="alert" class="mt-2 text-destructive">{{ actionProblem }}</p>
    </section>

    <section aria-labelledby="relay-settings" class="mb-7">
      <h2 id="relay-settings" class="mb-1 text-lg font-bold">部署設定</h2>
      <dl class="border-b wrap-anywhere">
        <div :class="row"><dt class="text-muted-foreground">路徑</dt><dd><code translate="no">{{ status.path }}</code> <CopyButton label="路徑" :text="status.path" /><p class="text-muted-foreground">前面加上 Cloudflare Tunnel 的公開主機。後台不知道那個網址。</p></dd></div>
        <div :class="row"><dt class="text-muted-foreground">主題</dt><dd><code v-if="status.topic" translate="no">{{ status.topic }}</code><template v-else>尚未啟用</template></dd></div>
        <div :class="row"><dt class="text-muted-foreground">模式</dt><dd><template v-if="status.template === null">尚未啟用</template><template v-else-if="status.template">命名模板 <code translate="no">{{ status.template }}</code></template><template v-else>純文字</template></dd></div>
      </dl>
    </section>

    <section aria-labelledby="relay-summary" class="mb-7">
      <h2 id="relay-summary" class="mb-1 text-lg font-bold">最近的結果</h2>
      <p v-if="!status.history">無法取得投遞紀錄，這不代表沒有收到事件。</p>
      <dl v-else class="border-b wrap-anywhere">
        <div :class="row"><dt class="text-muted-foreground">最近成功</dt><dd class="tabular-nums"><template v-if="status.history.lastAccepted">{{ showTime(status.history.lastAccepted.startedAt) }}，追蹤碼 <span class="font-mono" translate="no">{{ status.history.lastAccepted.trackingId }}</span></template><template v-else>沒有</template></dd></div>
        <div :class="row"><dt class="text-muted-foreground">最後失敗</dt><dd class="tabular-nums"><template v-if="status.history.lastFailure">{{ describeOutcome(status.history.lastFailure).label }}，{{ showTime(status.history.lastFailure.startedAt) }}，追蹤碼 <span class="font-mono" translate="no">{{ status.history.lastFailure.trackingId }}</span></template><template v-else>沒有</template></dd></div>
        <div :class="row"><dt class="text-muted-foreground">需要核對</dt><dd class="tabular-nums">{{ status.history.unresolved }} 筆</dd></div>
      </dl>
    </section>

    <section v-if="status.refusals" aria-labelledby="relay-refusals" class="mb-7">
      <h2 id="relay-refusals" class="mb-1 text-lg font-bold">入口拒絕</h2>
      <p class="mb-2 text-muted-foreground tabular-nums">從 {{ showTime(status.refusals.since) }} 開始計算，重新啟動後歸零。這些請求沒有送到 ntfy，也沒有追蹤碼。</p>
      <p v-if="!refused.length">沒有拒絕任何請求。</p>
      <ul v-else class="border-b">
        <li v-for="[code, count] in refused" :key="code" class="grid grid-cols-[3rem_minmax(0,1fr)_auto] gap-x-3 border-t py-2 tabular-nums"><span>{{ code }}</span><span>{{ refusalReasons[code] }}</span><span>{{ count }} 次</span></li>
      </ul>
    </section>
  </template>

  <section id="deliveries" aria-labelledby="deliveries-heading">
    <h2 id="deliveries-heading" class="mb-1 text-lg font-bold">投遞紀錄</h2>
    <p class="mb-3">不保存通知內容。沒有紀錄不代表請求沒有抵達，請以測試時間對照上方的拒絕次數，以及 Cloudflare 與 cloudflared 的紀錄。「已接受」只代表 ntfy 收下，手機是否顯示要另外確認。</p>
    <div class="mb-3 flex flex-wrap items-center gap-2">
      <label for="relay-result">結果</label>
      <select id="relay-result" name="result" :value="applied.result" class="min-h-11 max-w-full min-w-0 rounded-md border bg-background px-2 text-foreground" @change="show(($event.target as HTMLSelectElement).value, 1, 'relay-result')">
        <option value="">全部</option>
        <option v-for="(label, value) in results" :key="value" :value="value">{{ label }}</option>
      </select>
    </div>
    <p role="status" class="sr-only">{{ listPending ? '正在讀取紀錄…' : '' }}</p>
    <p v-if="listProblem" role="alert" class="mb-3 text-destructive">{{ listProblem }}<template v-if="list">以下是上次讀到的紀錄。</template></p>
    <template v-if="list">
      <p v-if="list.total" id="deliveries-summary" tabindex="-1" class="mb-2 text-muted-foreground tabular-nums">共 {{ list.total }} 筆，第 {{ list.page }}／{{ pages }} 頁。已有結果的保留 {{ list.retentionDays }} 天，最多 10,000 筆；需要核對的不會自動刪除。</p>
      <template v-if="!list.items.length">
        <p>{{ list.total ? '這一頁沒有紀錄。' : applied.result ? '沒有符合條件的紀錄。' : '還沒有投遞紀錄。' }}</p>
        <Button v-if="list.total" type="button" variant="outline" size="sm" class="mt-3" @click="turn(1)">回到第 1 頁</Button>
      </template>
      <ul v-else class="border-b">
        <li v-for="item in list.items" :key="item.trackingId" class="grid gap-x-4 border-t py-3 sm:grid-cols-[minmax(0,1fr)_auto]">
          <div class="min-w-0 wrap-anywhere">
            <p class="flex items-baseline gap-2 font-bold"><StateMark :tone="describeOutcome(item).tone" class="self-center" />{{ describeOutcome(item).label }}</p>
            <p v-if="adviseOn(item)">{{ adviseOn(item) }}</p>
            <p class="text-muted-foreground">主題 <span class="font-mono" translate="no">{{ item.topic }}</span><template v-if="item.durationMs !== null">，{{ item.durationMs }} 毫秒</template></p>
            <p v-if="item.messageId" class="text-muted-foreground">訊息 ID <span class="font-mono" translate="no">{{ item.messageId }}</span> <CopyButton label="訊息 ID" :text="item.messageId" /></p>
          </div>
          <div class="min-w-0 wrap-anywhere text-muted-foreground sm:text-right">
            <p class="tabular-nums"><time :datetime="item.startedAt">{{ showTime(item.startedAt) }}</time></p>
            <p>追蹤碼 <span class="font-mono" translate="no">{{ item.trackingId }}</span> <CopyButton label="追蹤碼" :text="item.trackingId" /></p>
          </div>
        </li>
      </ul>
      <nav v-if="list.items.length && pages > 1" aria-label="投遞紀錄分頁" class="my-4 flex flex-wrap items-center gap-x-4 gap-y-2">
        <Button type="button" variant="outline" size="sm" :aria-disabled="list.page === 1" @click="turn(list.page - 1)">上一頁</Button>
        <Button type="button" variant="outline" size="sm" :aria-disabled="list.page === pages" @click="turn(list.page + 1)">下一頁</Button>
      </nav>
    </template>
  </section>
</template>
