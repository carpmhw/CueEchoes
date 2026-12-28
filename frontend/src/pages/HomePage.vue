<script setup lang="ts">
import { computed, ref, useTemplateRef } from 'vue'
import { actions, outcomes } from '@/audit'
import CapabilityGroup from '@/components/CapabilityGroup.vue'
import CopyButton from '@/components/CopyButton.vue'
import ExpiringTokens from '@/components/ExpiringTokens.vue'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { advice, formatDate, type Capability, type Dashboard, type Reading, type Status } from '@/ntfy'
import { request } from '@/session'
import { useTime } from '@/workspace'

const showTime = useTime()

// 三項各自讀取：ntfy 逾時時仍看得到本機的待辦，本機查詢失敗也不會藏起連線診斷。
const { data: local, problem: localProblem, pending: localPending, reload: reloadLocal } = useFetched(() => request<Dashboard>('GET', '/api/dashboard'))
const { data: status, problem: statusProblem, pending: statusPending, reload: reloadStatus } = useFetched(() => request<Status>('GET', '/api/status'))
const { data: capabilities, problem: capabilitiesProblem, pending: capabilitiesPending, reload: reloadCapabilities } = useFetched(() => request<Capability[]>('GET', '/api/capabilities'))

/** 按下檢查的次數。0 代表還沒查過；每次加一都會換掉整個查詢元件，舊結果不會留在畫面。 */
const checks = ref(0)
const expiry = useTemplateRef('expiry')

/** 三區同時失敗通常是同一個原因，因此合併成一則通知，各區只說明自己還剩下什麼。 */
const problem = computed(() => {
  const failures = [['本機摘要', localProblem.value], ['ntfy 狀態', statusProblem.value], ['可用操作', capabilitiesProblem.value]].filter(([, reason]) => reason)
  return failures.length ? `${failures.map(([name]) => name).join('、')}讀取失敗。${[...new Set(failures.map(([, reason]) => reason))].join('')}` : ''
})

/** 能力清單沒有附上時間，只有剛讀到的才算數；重新讀取中或失敗時一律視為未知。 */
const confirmed = computed(() => capabilitiesPending.value || capabilitiesProblem.value ? undefined : capabilities.value)

/** 本機的數字。讀不到時不顯示為零，舊數字只附在旁邊並標明時間。 */
const counts = computed(() => [
  { label: '待核對', value: local.value && `${local.value.unresolvedCount} 筆`, help: '結果未知或中途中斷的操作，請先查證再核對。', link: { to: '/audit?unresolved=true', text: '查看待核對的操作' } },
  { label: '近 24 小時失敗', value: local.value && `${local.value.failed24h} 筆`, help: '沒有執行的操作，不含結果未知。' },
  { label: '已登錄主題', value: local.value && `${local.value.topicCount} 個`, help: '自行登錄的數量，不是使用中的主題數。', link: { to: '/topics', text: '查看主題目錄' } },
].map((row) => ({
  ...row,
  shown: localProblem.value ? '無法取得' : row.value ?? '正在讀取…',
  previous: localProblem.value && local.value ? `上次統計 ${showTime(local.value.observedAt)}，當時是 ${row.value}` : '',
})))

const shortcuts = computed(() => [
  { to: '/accounts', label: '建立帳號', capability: 'users.create', ready: '已開放，在帳號頁填寫並確認後才會建立。' },
  { to: '/tokens', label: '管理 Token', capability: 'tokens.others.create', ready: '已開放，選擇帳號並確認後才會建立。' },
  { to: '/test', label: '發送測試通知', capability: 'message.publish', ready: '部署已開放。測試主題與收發帳號由測試頁檢查，按下發送後才會送出。' },
].map((item) => {
  const capability = confirmed.value?.find(({ id }) => id === item.capability)
  const hint = capabilitiesPending.value ? '正在確認是否開放…'
    : !capability ? '無法確認是否開放，仍可前往查看。'
    : capability.enabled ? item.ready : capability.reason
  return { ...item, hint, tone: capability?.enabled ? 'good' as const : 'warning' as const }
}))

/** 先回答「現在能做什麼」。只有帳號與規則都完整時才算可用，能否修改另外由部署設定決定；只開放測試通知不算能修改。 */
const summary = computed(() => {
  if (statusProblem.value || !status.value) return { tone: 'bad', title: '沒有讀到 ntfy 的狀態', text: '後台沒有回應這次查詢，無法判斷 ntfy 目前是否正常。' } as const
  const { manageable, health } = status.value
  if (manageable && !confirmed.value) return { tone: 'good', title: '帳號與規則可以查詢', text: `帳號與權限規則都已完整取得，${capabilitiesPending.value ? '正在確認' : '但無法確認'}能否修改。` } as const
  const writable = confirmed.value?.some((capability) => capability.kind === 'write' && capability.id !== 'message.publish' && capability.enabled)
  if (manageable && writable) return { tone: 'good', title: '可以查看與修改', text: '帳號與權限規則都已完整取得。能修改的項目列在下方。' } as const
  if (manageable) return { tone: 'good', title: '唯讀管理可用', text: '帳號與權限規則都已完整取得。' } as const
  if (health.state === 'notConfigured') return { tone: 'warning', title: '尚未連接 ntfy', text: '後台可以登入，但還沒有指定要管理的 ntfy。' } as const
  if (health.state === 'ok' || health.state === 'unhealthy')
    return { tone: 'warning', title: '目前只提供診斷', text: 'ntfy 有回應，但帳號或權限規則沒有完整取得，請勿以這裡的數字判斷現況。' } as const
  return { tone: 'bad', title: '無法確認 ntfy 的狀態', text: '這只代表後台查不到，不代表各服務的通知已經中斷。' } as const
})

const rows = computed(() => {
  const { health, version, users, rules } = status.value!
  return [
    // 上游回報異常時保留上次成功的健康值；後台失聯時不能沿用異常標籤。
    { label: '服務', reading: health, value: !statusProblem.value && health.state === 'unhealthy' ? '異常' : health.lastValue === null ? null : health.lastValue ? '正常' : '異常' },
    { label: '版本', reading: version, value: version.lastValue },
    { label: '帳號', reading: users, value: users.lastValue === null ? null : `${users.lastValue} 個` },
    { label: '權限規則', reading: rules, value: rules.lastValue === null ? null : `${rules.lastValue} 條` },
  ].map((row) => {
    const current = !statusProblem.value && (isCurrent(row.reading) || row.reading.state === 'unhealthy')
    return { ...row, current, tone: !current ? 'bad' as const : row.reading.state === 'ok' ? 'good' as const : row.reading.state === 'unverified' ? 'warning' as const : 'bad' as const }
  })
})

/** 同一個原因通常影響好幾項，下一步只列一次。 */
const nextSteps = computed(() => statusProblem.value ? [] : [...new Set(rows.value.map((row) => advice[row.reading.state]).filter(Boolean))])

/** 期限以後台的統計時間判斷，不使用瀏覽器的時鐘。 */
const certificate = computed(() => {
  const { certificateState, certificateExpiresAt, observedAt } = local.value!
  if (certificateState === 'external') return { tone: undefined, text: '由代理提供', help: '後台沒有自己的憑證，請在反向代理的主機查核期限。' }
  if (certificateState === 'unavailable') return { tone: 'bad' as const, text: '無法讀取', help: '部署設定指定了憑證檔，但後台讀不到。請在主機確認檔案存在、內容正確，而且後台有權限讀取。' }
  const left = Date.parse(certificateExpiresAt!) - Date.parse(observedAt)
  const [tone, prefix] = left <= 0 ? ['bad' as const, '已過期：'] : left <= 30 * 86_400_000 ? ['warning' as const, '即將到期：'] : ['good' as const, '']
  return { tone, text: `${prefix}${formatDate(certificateExpiresAt!)} 到期`, help: '取自後台的公開憑證檔。經由代理使用，或剛更換檔案時，不一定是瀏覽器看到的憑證。' }
})

/** 版本未驗證仍是這次讀到的資料，其他失敗狀態則只剩舊資料。 */
function isCurrent(reading: Reading<unknown>) {
  return reading.state === 'ok' || reading.state === 'unverified'
}
</script>

<template>
  <PageHeader
    title="總覽" :pending="localPending || statusPending || capabilitiesPending" :problem="problem"
    :time="problem ? undefined : '各區分別標示資料時間'"
    @reload="reloadLocal(); reloadStatus(); reloadCapabilities()"
  />

  <section id="local-summary" class="mb-10" aria-labelledby="local-heading">
    <h2 id="local-heading" class="text-lg font-bold">需要處理的事</h2>
    <p class="mb-3 text-muted-foreground tabular-nums">後台自己的紀錄，ntfy 離線時也能查看。<template v-if="local && !localProblem">統計時間 {{ showTime(local.observedAt) }}</template></p>
    <dl>
      <div v-for="item in counts" :key="item.label" class="grid gap-x-4 border-t py-3 last:border-b sm:grid-cols-[8rem_1fr]">
        <dt class="text-muted-foreground">{{ item.label }}</dt>
        <dd class="flex flex-wrap items-center justify-between gap-x-4">
          <div class="min-w-0">
            <p class="text-lg font-bold tabular-nums">{{ item.shown }}</p>
            <p v-if="item.previous" class="tabular-nums">{{ item.previous }}</p>
            <p class="text-muted-foreground">{{ item.help }}</p>
          </div>
          <RouterLink v-if="item.link" :to="item.link.to" class="text-primary underline underline-offset-4 pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:items-center">{{ item.link.text }}</RouterLink>
        </dd>
      </div>
    </dl>

    <template v-if="local">
      <h3 class="mt-6 font-bold">最近的操作</h3>
      <p v-if="localProblem" class="tabular-nums">以下是 {{ showTime(local.observedAt) }} 讀到的內容，可能已有新的操作。</p>
      <p v-if="local.recent.length === 0">還沒有任何操作。</p>
      <ul v-else class="mt-1.5">
        <li v-for="entry in local.recent" :key="`${entry.trackingId} ${entry.startedAt}`" class="flex flex-wrap items-center gap-x-4 border-t py-2 last:border-b">
          <span class="min-w-[min(12rem,100%)] flex-1 wrap-anywhere">{{ actions[entry.action] ?? entry.action }}</span>
          <span class="flex items-center gap-2"><StateMark :tone="outcomes[entry.outcome].tone" />{{ outcomes[entry.outcome].label }}</span>
          <span class="w-full text-muted-foreground tabular-nums">
            <time :datetime="entry.startedAt">{{ showTime(entry.startedAt) }}</time>
            <span class="ml-3">追蹤碼 <span class="font-mono" translate="no">{{ entry.trackingId }}</span></span>
            <CopyButton label="追蹤碼" :text="entry.trackingId" class="ml-2" />
          </span>
        </li>
      </ul>
      <RouterLink to="/audit" class="mt-2 inline-flex items-center text-primary underline underline-offset-4 pointer-coarse:min-h-11">查看全部操作紀錄</RouterLink>
    </template>
  </section>

  <section id="expiring-tokens" class="mb-10" aria-labelledby="expiring-heading">
    <h2 id="expiring-heading" class="text-lg font-bold">Token 到期提醒</h2>
    <p class="mb-3">檢查時會逐一查詢每個帳號，因此不會自動執行，也不隨「重新整理」更新。</p>
    <!-- 同一個區域持續存在，結果才會由螢幕閱讀器讀出。 -->
    <div role="status" class="mb-3">
      <ExpiringTokens v-if="checks" ref="expiry" :key="checks" />
      <p v-else>尚未檢查。</p>
    </div>
    <div class="flex flex-wrap items-center gap-x-5 gap-y-2">
      <Button variant="outline" size="sm" :aria-disabled="expiry?.pending" @click="expiry?.pending || checks++">{{ checks ? '重新檢查' : '檢查到期' }}</Button>
      <RouterLink to="/tokens?days=30" class="text-primary underline underline-offset-4 pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:items-center">開啟 30 天內到期的清單</RouterLink>
    </div>
  </section>

  <section id="shortcuts" class="mb-10" aria-labelledby="shortcuts-heading">
    <h2 id="shortcuts-heading" class="mb-3 text-lg font-bold">快速入口</h2>
    <ul>
      <li v-for="item in shortcuts" :key="item.to" class="grid gap-x-4 border-t py-2.5 last:border-b sm:grid-cols-[8rem_1fr]">
        <RouterLink :to="item.to" class="w-fit text-primary underline underline-offset-4 pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:items-center">{{ item.label }}</RouterLink>
        <div class="flex min-w-0 gap-2">
          <StateMark :tone="item.tone" class="mt-1" />
          <p class="min-w-0 wrap-anywhere">{{ item.hint }}</p>
        </div>
      </li>
    </ul>
  </section>

  <section id="ntfy-status" class="mb-10" aria-labelledby="status-heading">
    <h2 id="status-heading" class="text-lg font-bold">ntfy 狀態</h2>
    <p v-if="!status && statusPending">正在讀取…</p>
    <template v-else>
      <p v-if="status && !statusProblem" class="mb-3 text-muted-foreground tabular-nums">查詢時間 {{ showTime(status.observedAt) }}</p>
      <div class="mt-3 rounded-md border bg-card p-4 md:p-5">
        <h3 class="flex items-center gap-2.5 text-xl font-bold">
          <StateMark :tone="summary.tone" class="size-5" />
          {{ summary.title }}
        </h3>
        <p class="mt-1">{{ summary.text }}</p>
        <ul v-if="status && nextSteps.length" class="mt-3 grid list-disc gap-1 pl-5">
          <li v-for="step in nextSteps" :key="step">{{ step }}</li>
        </ul>
      </div>
      <template v-if="status">
        <dl class="mt-6">
          <div v-for="item in rows" :key="item.label" class="grid gap-x-4 border-t py-3 last:border-b sm:grid-cols-[8rem_1fr]">
            <dt class="text-muted-foreground">{{ item.label }}</dt>
            <dd>
              <p class="flex items-center gap-2 text-lg font-bold tabular-nums">
                <StateMark :tone="item.tone" />
                {{ item.current ? item.value : '無法取得' }}
              </p>
              <p v-if="item.reading.reason && !statusProblem" class="wrap-anywhere">{{ item.reading.reason }}</p>
              <p v-if="!item.current && item.reading.lastSuccessAt" class="text-muted-foreground tabular-nums">
                上次成功 {{ showTime(item.reading.lastSuccessAt) }}<template v-if="item.value">，當時是 {{ item.value }}</template>
              </p>
            </dd>
          </div>
        </dl>
        <p v-if="status.upstream" class="mt-3 text-muted-foreground wrap-anywhere">管理的 ntfy：<span translate="no">{{ status.upstream }}</span></p>
      </template>
    </template>
  </section>

  <section class="mb-10" aria-labelledby="capabilities-heading">
    <h2 id="capabilities-heading" class="text-lg font-bold">可以使用的操作</h2>
    <p class="mb-3">依這次連線的檢查結果與部署設定。修改類的操作預設停用，要逐項開放。</p>
    <p v-if="capabilitiesProblem">沒有讀到這次的檢查結果，無法確認哪些操作可用。</p>
    <p v-else-if="!confirmed">正在讀取…</p>
    <template v-else>
      <CapabilityGroup title="查詢" :capabilities="confirmed.filter((capability) => capability.kind === 'read')" />
      <CapabilityGroup title="管理" :capabilities="confirmed.filter((capability) => capability.kind === 'write')" />
    </template>
  </section>

  <section aria-labelledby="maintenance-heading">
    <h2 id="maintenance-heading" class="mb-3 text-lg font-bold">維運資訊</h2>
    <p v-if="local && localProblem" class="mb-3 tabular-nums">版本與憑證是 {{ showTime(local.observedAt) }} 讀到的內容，可能已經變更。</p>
    <dl>
      <template v-if="local">
        <div class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">後台版本</dt>
          <dd>
            <p class="font-bold wrap-anywhere" :translate="local.appVersion ? 'no' : undefined">{{ local.appVersion ?? '無法辨識' }}</p>
            <p v-if="!local.appVersion" class="text-muted-foreground">這個映像沒有記錄版本，請在主機執行 <code class="font-mono" translate="no">docker compose images</code> 查核使用中的映像。</p>
          </dd>
        </div>
        <div class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
          <dt class="text-muted-foreground">後台憑證檔</dt>
          <dd>
            <p class="flex items-center gap-2 font-bold tabular-nums"><StateMark v-if="certificate.tone" :tone="certificate.tone" /><span class="min-w-0 wrap-anywhere">{{ certificate.text }}</span></p>
            <p class="text-muted-foreground">{{ certificate.help }}</p>
          </dd>
        </div>
      </template>
      <div v-else class="grid gap-x-4 border-t py-3 sm:grid-cols-[8rem_1fr]">
        <dt class="text-muted-foreground">版本與憑證</dt>
        <dd class="font-bold">{{ localProblem ? '無法取得' : '正在讀取…' }}</dd>
      </div>
      <div class="grid gap-x-4 border-y py-3 sm:grid-cols-[8rem_1fr]">
        <dt class="text-muted-foreground">備份</dt>
        <dd>
          <p class="font-bold">請在主機查核備份</p>
          <p class="text-muted-foreground">備份存在主機，後台讀不到，因此無法得知最近一次的時間與結果。</p>
        </dd>
      </div>
    </dl>
  </section>
</template>
