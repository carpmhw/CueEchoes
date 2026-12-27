<script setup lang="ts">
import { ref, watch } from 'vue'
import { describeError } from '@/api'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { describePermission, formatTime } from '@/ntfy'
import { request } from '@/session'

interface AuditEntry {
  id: number
  trackingId: string
  actor: string
  action: string
  username: string
  topic: string | null
  permission: string | null
  token: string | null
  startedAt: string
  completedAt: string | null
  /** 測試通知是否由測試接收端收到，其他操作為 null。 */
  received: boolean | null
  outcome: 'pending' | 'succeeded' | 'failed' | 'unknown'
}

interface AuditPage {
  entries: AuditEntry[]
  next: number | null
}

const actions: Record<string, string> = {
  'admin.password.change': '更換管理員密碼', 'admin.password.recover': '離線復原管理員密碼',
  'users.create': '建立帳號', 'users.password': '重設密碼', 'users.delete': '刪除帳號', 'acl.set': '設定規則', 'acl.remove': '移除規則',
  'tokens.others.create': '建立不到期的 Token', 'tokens.others.create-expiring': '建立會到期的 Token', 'tokens.others.revoke': '撤銷 Token',
  'message.publish': '發送測試通知',
}
const outcomes = {
  succeeded: { tone: 'good', label: '成功' },
  failed: { tone: 'bad', label: '失敗，沒有執行' },
  unknown: { tone: 'warning', label: '未知，需要核對' },
  // 正常情況幾秒內就會寫回結果，仍停在這裡多半是後台中途停止。
  pending: { tone: 'warning', label: '沒有結果，需要核對' },
} as const

const unresolved = ref(false)

/** 讀取一頁並記下當時的篩選條件；讀取失敗時畫面會保留舊清單，說明必須依清單而不是核取方塊顯示。 */
async function fetchPage(onlyUnresolved: boolean, query = '') {
  return { ...await request<AuditPage>('GET', `/api/audit?unresolved=${onlyUnresolved}${query}`), onlyUnresolved }
}
const { data, problem, pending, reload } = useFetched(() => fetchPage(unresolved.value))
const moreProblem = ref('')
const loadingMore = ref(false)
watch(unresolved, reload)

/** 接續讀取較舊的紀錄。期間若已重新整理或切換篩選，就捨棄這次結果，避免混入不同條件的內容。 */
async function loadMore() {
  if (loadingMore.value) return
  const current = data.value!
  loadingMore.value = true
  moreProblem.value = ''
  try {
    const page = await fetchPage(current.onlyUnresolved, `&before=${current.next}`)
    if (data.value === current) data.value = { ...page, entries: [...current.entries, ...page.entries] }
  } catch (error) {
    moreProblem.value = describeError(error)
  } finally {
    loadingMore.value = false
  }
}
</script>

<template>
  <PageHeader title="操作紀錄" :pending="pending" :problem="problem" :time="data && '由新到舊，時間為台北時間'" @reload="reload" />
  <p class="mb-3">包含管理員密碼異動及從後台修改 ntfy 的操作。直接在 ntfy 主機上做的變更不會出現在這裡。</p>
  <label class="mb-4 flex min-h-10 w-fit items-center gap-2.5 pointer-coarse:min-h-11">
    <input v-model="unresolved" type="checkbox" name="unresolved" class="size-4.5">
    只看需要核對的項目
  </label>
  <template v-if="data">
    <p v-if="data.onlyUnresolved && data.entries.length" class="mb-3">
      管理員密碼異動請核對追蹤碼與登入結果。ntfy 操作請到<RouterLink to="/accounts" class="text-primary underline underline-offset-4">帳號</RouterLink>核對現況，再決定是否重做；測試通知直接重新測試即可。紀錄會保留原樣，不會因為核對過而改變。
    </p>
    <p v-if="data.entries.length === 0">{{ data.onlyUnresolved ? '沒有需要核對的項目。' : '還沒有任何操作。' }}</p>
    <ul v-else>
      <li v-for="entry in data.entries" :key="entry.id" class="grid gap-x-4 border-t py-3 last:border-b sm:grid-cols-[1fr_auto]">
        <div class="min-w-0">
          <p class="wrap-anywhere">
            <span class="font-bold">{{ actions[entry.action] ?? entry.action }}</span>
            <span class="ml-3" translate="no">{{ entry.username }}</span>
          </p>
          <p v-if="entry.topic" class="wrap-anywhere">
            <span class="font-mono" translate="no">{{ entry.topic }}</span><template v-if="entry.permission">：{{ describePermission(entry.permission) }}</template>
          </p>
          <p v-if="entry.token" class="wrap-anywhere">{{ entry.token }}</p>
          <p class="flex items-center gap-2">
            <StateMark :tone="outcomes[entry.outcome].tone" />
            {{ outcomes[entry.outcome].label }}
          </p>
          <p v-if="entry.received !== null">{{ entry.received ? '測試接收端已收到' : '未驗證送達' }}</p>
        </div>
        <div class="text-muted-foreground sm:text-right">
          <p class="tabular-nums"><time :datetime="entry.startedAt">{{ formatTime(entry.startedAt) }}</time></p>
          <p>操作者 <span translate="no">{{ entry.actor }}</span></p>
          <p>追蹤碼 <span class="font-mono" translate="no">{{ entry.trackingId }}</span></p>
        </div>
      </li>
    </ul>
    <p v-if="moreProblem" role="alert" class="mt-4 text-destructive">{{ moreProblem }}</p>
    <Button v-if="data.next !== null" variant="outline" class="mt-4" :aria-disabled="loadingMore" @click="loadMore">{{ loadingMore ? '正在讀取…' : '顯示更早的紀錄' }}</Button>
  </template>
</template>
