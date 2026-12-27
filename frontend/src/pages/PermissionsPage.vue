<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import { Button } from '@/components/ui/button'
import PermissionEvidence from '@/components/PermissionEvidence.vue'
import { useRoute, useRouter } from 'vue-router'
import { describeError } from '@/api'
import PageHeader from '@/components/PageHeader.vue'
import { useFetched } from '@/fetched'
import { describeRole, formatDate, permissions, type Snapshot, type TopicNote } from '@/ntfy'
import { editable, inspect, simulate, unavailable, verdict } from '@/permissions'
import { request } from '@/session'
import { useTime } from '@/workspace'

const showTime = useTime()
const route = useRoute()
const router = useRouter()
const { data, pending, problem, reload } = useFetched(async () => {
  const [accounts, local] = await Promise.allSettled([
    request<Snapshot>('GET', '/api/accounts'), request<TopicNote[]>('GET', '/api/topics'),
  ])
  const snapshot = accounts.status === 'fulfilled' ? accounts.value : undefined
  const notes = new Set(local.status === 'fulfilled' ? local.value.map(note => note.name) : [])
  const exact = new Set(snapshot?.access.lastValue?.rules.filter(r => !r.topic.includes('*')).map(r => r.topic))
  const topics = [...new Set([...notes, ...exact])].sort().map(name => ({
    name, source: [notes.has(name) && '本機登錄', exact.has(name) && '精確規則'].filter(Boolean).join('、'),
  }))
  const users = (snapshot?.users.lastValue ?? []).map(u => ({ name: u.username, label: `${u.username}（${describeRole(u.role)}）` }))
  users.push({ name: '*', label: '匿名使用者' })
  const issue = snapshot ? unavailable(snapshot) : `帳號與規則讀取失敗：${accounts.status === 'rejected' ? describeError(accounts.reason) : ''}`
  return { snapshot, users, topics, issue, localIssue: local.status === 'rejected' ? describeError(local.reason) : '' }
})

// 每次從網址及當前清單重新辨識，舊選取不可套用在新的觀測結果。
const topic = computed(() => data.value?.topics.find(t => t.name === route.query.topic))
const account = computed(() => route.query.topic === undefined && data.value?.users.find(u => u.name === route.query.account))
const rows = computed(() => {
  if (!data.value || pending.value || problem.value) return []
  const { snapshot, users, topics } = data.value
  const selected = account.value
  const target = topic.value
  const pairs = target ? users.map(user => ({ user, target })) : selected ? topics.map(target => ({ user: selected, target })) : []
  return pairs.map(({ user, target }) => ({
    user, target, result: snapshot && inspect(snapshot, user.name, target.name),
    edit: snapshot && editable(snapshot, user.name, target.name),
  }))
})

// 草稿綁定本次查詢列，切換方向時即使帳號和主題相同也要清除。
type Row = typeof rows.value[number]
const draft = shallowRef<{ row: Row; choice: string }>()
watch(rows, () => { draft.value = undefined })
const trial = computed(() => {
  if (!draft.value || !data.value?.snapshot) return
  const { row, choice } = draft.value
  return simulate(data.value.snapshot, row.user.name, row.target.name, choice)
})

/** 選單回到現況即取消，避免把假設傳入網址或後端。 */
function preview(row: Row, event: Event) {
  const choice = (event.target as HTMLSelectElement).value
  draft.value = choice ? { row, choice } : undefined
}

/** 每次只查一列或一欄，網址也只保留正在使用的方向。 */
function select(key: 'account' | 'topic', event: Event) {
  const value = (event.target as HTMLSelectElement).value
  void router.push({ path: '/permissions', query: value ? { [key]: value } : {} })
}
</script>

<template>
  <PageHeader title="權限檢查" :pending="pending" :problem="problem" @reload="reload"
    :time="data?.snapshot?.observedAt && `觀測時間 ${showTime(data.snapshot.observedAt)} · ntfy ${data.snapshot.upstreamVersion?.lastValue ?? '版本未知'}`" />
  <p>選帳號查看已知主題，或選主題查看所有帳號與匿名使用者。只依當時的權限規則判斷，不保證通知送達。</p>
  <p class="mt-2 text-muted-foreground">主題來自本機登錄與精確規則。萬用樣式不展開，清單無法涵蓋所有使用中的主題。</p>
  <template v-if="data">
    <p v-if="data.localIssue" role="alert" class="mt-3">本機登錄讀取失敗，主題清單不完整。{{ data.localIssue }}</p>
    <p v-if="data.issue" role="alert" class="mt-3">
      權限未知。{{ data.issue }}。舊資料只供辨識。
      <span v-if="data.snapshot?.access.state !== 'ok' || data.snapshot?.users.state !== 'ok'">清單不完整。</span>
      <span v-if="data.snapshot?.access.lastSuccessAt">規則最後成功讀取：{{ formatDate(data.snapshot.access.lastSuccessAt) }}（台北）。</span>
    </p>
    <div class="my-5 grid gap-4 sm:grid-cols-2">
      <label for="inspect-account" class="grid min-w-0 gap-1">按帳號查詢
        <select id="inspect-account" name="account" class="min-h-11 w-full min-w-0 rounded-md border border-input bg-background px-2 text-foreground"
          :value="account ? account.name : ''" @change="select('account', $event)">
          <option value="">選擇帳號</option>
          <option v-for="user in data.users" :key="user.name" :value="user.name">{{ user.label }}</option>
        </select>
      </label>
      <label for="inspect-topic" class="grid min-w-0 gap-1">按主題反查
        <select id="inspect-topic" name="topic" class="min-h-11 w-full min-w-0 rounded-md border border-input bg-background px-2 text-foreground"
          :value="topic?.name ?? ''" @change="select('topic', $event)">
          <option value="">選擇主題</option>
          <option v-for="item in data.topics" :key="item.name" :value="item.name">{{ item.name }}</option>
        </select>
      </label>
    </div>
    <p v-if="!data.topics.length">目前沒有已知主題。</p>
    <p v-if="route.query.topic !== undefined && !topic" role="alert">主題無效、重複指定或已不在清單，請重新選擇。</p>
    <p v-else-if="route.query.account !== undefined && !account" role="alert">帳號已不在清單，請重新選擇。</p>
    <p v-else-if="topic || account" role="status" class="mb-3 wrap-anywhere font-bold">
      {{ topic ? `${topic.name}（${topic.source}）` : account && account.label }} · {{ rows.length }} 筆
    </p>
    <article v-for="row in rows" :key="`${row.user.name}/${row.target.name}`" class="space-y-2 border-t py-4 wrap-anywhere">
      <h2 class="font-bold" translate="no">{{ topic ? row.user.label : row.target.name }}</h2>
      <p v-if="!topic" class="text-muted-foreground">{{ row.target.source }}</p>
      <p class="flex flex-wrap gap-x-6 font-medium">
        <span>讀取：{{ verdict[row.result?.read ?? 'unknown'] }}</span>
        <span>發布：{{ verdict[row.result?.write ?? 'unknown'] }}</span>
      </p>
      <p>{{ row.result?.reason ?? data.issue }}</p>
      <PermissionEvidence v-if="row.result" :result="row.result" />
      <template v-if="row.edit">
        <label class="flex flex-wrap items-center gap-2">
          模擬精確規則（僅預覽）
          <select name="simulation" autocomplete="off" class="min-h-11 min-w-0 max-w-full rounded-md border border-input bg-background px-2 text-foreground"
            :value="draft?.row === row ? draft.choice : ''" @change="preview(row, $event)">
            <option value="">維持現況</option>
            <option v-for="(label, value) in permissions" :key="value" :value="value">{{ row.edit.existing ? '替換' : '新增' }}：{{ label }}</option>
            <option v-if="row.edit.existing" value="remove">移除規則</option>
          </select>
        </label>
        <div v-if="draft?.row === row && trial" class="space-y-2 rounded-md border bg-card p-3">
          <div role="status">
            <h3 class="font-bold">現況 → 模擬後（不會儲存）</h3>
            <p>讀取：{{ verdict[trial.before.read] }} → {{ verdict[trial.after.read] }}</p>
            <p>發布：{{ verdict[trial.before.write] }} → {{ verdict[trial.after.write] }}</p>
            <p>{{ trial.before.read === 'unknown' || trial.after.read === 'unknown' ? '來源未確定' : trial.sourceChanged ? '來源改變' : '來源不變' }}：{{ trial.before.reason }} → {{ trial.after.reason }}</p>
          </div>
          <PermissionEvidence :result="trial.after" :simulated="trial.draft" />
          <Button variant="outline" size="sm" @click="draft = undefined">取消模擬</Button>
        </div>
      </template>
    </article>
  </template>
</template>
