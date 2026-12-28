<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { describeError } from '@/api'
import ManualSteps from '@/components/ManualSteps.vue'
import PageHeader from '@/components/PageHeader.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { advice, formatDate } from '@/ntfy'
import { request } from '@/session'
import { expiringTokens, fetchTokenInventory, reminderDays, type TokenInventory } from '@/tokenInventory'
import { useTime, useUnsaved } from '@/workspace'

const showTime = useTime()
type Item = TokenInventory['items'][number]

const day = 86_400_000
const route = useRoute()
const { data, problem, pending, reload } = useFetched(fetchTokenInventory)

/** 篩選只看網址，瀏覽器的前後頁才會一致；重複或不認得的值一律視為全部。 */
const days = computed(() => reminderDays.find((option) => route.query.days === String(option)))
const shown = computed(() => days.value ? expiringTokens(data.value!, days.value) : data.value!.items)
const filters = computed(() => [
  { days: undefined, label: data.value!.state === 'partial' ? '已查到的' : '全部', count: data.value!.items.length, to: '/tokens' },
  ...reminderDays.map((option) => ({ days: option, label: `${option} 天內`, count: data.value!.counts[option], to: `/tokens?days=${option}` })),
])
/** 部分帳號沒有查到時，任何數量前面都要先說明範圍。 */
const scope = computed(() => data.value!.state === 'partial' ? '查詢成功的帳號中，' : '')
const manual = computed(() => data.value!.failures.find((failure) => failure.manual)?.manual ?? null)

/** 以查詢時間為準說明期限；剩餘天數無條件捨去，不會讓人以為還有更多時間。 */
function describeExpiry({ expiresAt }: Item['token']) {
  if (!expiresAt) return { text: '不到期', urgent: false }
  const left = Date.parse(expiresAt) - Date.parse(data.value!.asOf)
  if (left <= 0) return { text: `已在 ${formatDate(expiresAt)} 到期`, urgent: true }
  return { text: `${formatDate(expiresAt)} 到期（${left < day ? '剩不到 1 天' : `剩 ${Math.floor(left / day)} 天`}）`, urgent: left <= 7 * day }
}

/** 只陳述經過的完整天數，不推斷是否已停用。主機時鐘不同步時，使用時間可能晚於查詢時間。 */
function describeLastAccess({ lastAccessAt }: Item['token']) {
  if (!lastAccessAt) return '沒有紀錄'
  const passed = Date.parse(data.value!.asOf) - Date.parse(lastAccessAt)
  if (passed < 0) return `${formatDate(lastAccessAt)}（晚於查詢時間，時間異常）`
  return `${formatDate(lastAccessAt)}（${passed < day ? '不到 1 天前' : `${Math.floor(passed / day)} 天前`}）`
}

/** 識別碼只在同一個帳號內比對，因此連同帳號一起作為鍵，與後台保存備註的方式相同。 */
const keyOf = (item: Item) => `${item.username} ${item.token.id}`

/** 正在編輯的項目。一次只編輯一枚；重新整理後該項目消失時，表單也跟著消失。 */
const editing = ref('')
const draft = ref('')
const saving = ref(false)
const noteProblem = ref('')
const message = ref('')
let original = ''
const confirmDiscard = useUnsaved(() => !saving.value && draft.value !== original, () => document.getElementById('token-note')?.closest('form'))
let opener: HTMLElement | undefined
// 切換篩選前已經確認過，畫面上的表單不留到下次出現。儲存途中，或失敗時已被篩掉而沒看到的，要留著讓人回來處理。
watch(days, () => {
  if (!saving.value && document.getElementById('token-note')) editing.value = ''
})

/** 盤點可能移除整列，等清單穩定後再開放編輯，避免新草稿隨表單消失。 */
async function toggle(item: Item, event: MouseEvent) {
  const button = event.currentTarget as HTMLElement
  if (pending.value || saving.value || !await confirmDiscard()) return
  if (editing.value === keyOf(item)) return close()
  opener = button
  editing.value = keyOf(item)
  draft.value = original = item.note ?? ''
  noteProblem.value = message.value = ''
  await nextTick()
  document.getElementById('token-note')?.focus()
}

/** 按下取消，有修改過的內容時先確認。 */
async function cancel() {
  if (!saving.value && await confirmDiscard()) close()
}

/** 收起表單並把焦點還給原本的按鈕。 */
function close() {
  editing.value = ''
  draft.value = original = ''
  opener?.focus()
}

/** 先詢問再盤點，避免清單缺漏時連同表單一起丟失修改。 */
async function refresh() {
  if (saving.value || !await confirmDiscard()) return
  if (editing.value) close()
  await reload()
}

/**
 * 儲存後只更新畫面上的這一項，不為了一則備註重新查詢所有帳號。
 * 盤點與編輯互斥，使用送出時的文字更新原項目。
 */
async function save(item: Item) {
  if (saving.value) return
  saving.value = true
  noteProblem.value = ''
  const submitted = draft.value
  try {
    await request('PUT', `/api/users/${encodeURIComponent(item.username)}/tokens/${item.token.id}/note`, { note: submitted })
  } catch (error) {
    noteProblem.value = describeError(error)
    return
  } finally {
    saving.value = false
  }
  const note = submitted.trim() || null
  data.value = { ...data.value!, items: data.value!.items.map((other) => keyOf(other) === keyOf(item) ? { ...other, note } : other) }
  message.value = `已${note ? '儲存' : '清除'}備註：${item.username} ${item.token.masked}`
  close()
}
</script>

<template>
  <PageHeader title="Token" :pending="pending || saving" :problem="problem" :time="data && `查詢時間 ${showTime(data.asOf)}`" @reload="refresh" />
  <p class="mb-4 max-w-[43rem]">所有一般帳號的 Token。快到期的項目只會列在這裡，後台不會發送提醒，也不會自動換發或撤銷，請定期進來查看。</p>

  <template v-if="data">
    <div v-if="data.state !== 'complete'" class="mb-5 flex max-w-[43rem] gap-2.5 rounded-md border bg-card p-3">
      <StateMark :tone="data.state === 'partial' ? 'warning' : 'bad'" class="mt-1.5" />
      <div class="min-w-0">
        <template v-if="data.state === 'partial'">
          <p class="font-bold tabular-nums">{{ data.totalAccounts }} 個帳號只查到 {{ data.checkedAccounts }} 個</p>
          <p>以下的數量與清單只包含查詢成功的帳號。</p>
        </template>
        <template v-else>
          <p class="font-bold">無法判定目前有哪些 Token</p>
          <p>{{ data.reason }}這不代表沒有 Token。請到<RouterLink to="/" class="text-primary underline underline-offset-4">總覽</RouterLink>查看連線狀態。</p>
        </template>
        <ul v-if="data.failures.length" class="my-2 grid gap-2">
          <li v-for="failure in data.failures" :key="failure.username">
            <RouterLink :to="{ name: 'tokens', params: { username: failure.username } }" class="text-primary underline underline-offset-4 wrap-anywhere" translate="no">{{ failure.username }}</RouterLink>
            <span class="block">{{ failure.reason }}{{ advice[failure.state] }}</span>
          </li>
        </ul>
        <ManualSteps :anchor="manual" />
      </div>
    </div>

    <p v-if="data.totalAccounts === 0">ntfy 沒有一般帳號，因此沒有 Token。</p>
    <template v-else-if="data.state !== 'unavailable'">
      <nav aria-label="到期篩選" class="mb-4">
        <ul class="flex flex-wrap gap-2">
          <li v-for="filter in filters" :key="filter.to">
            <RouterLink
              :to="filter.to" :aria-current="filter.days === days ? 'true' : undefined"
              class="flex min-h-10 items-center gap-2 rounded-md border border-input bg-card px-3 tabular-nums hover:bg-accent hover:text-accent-foreground aria-[current=true]:border-primary aria-[current=true]:bg-primary aria-[current=true]:text-primary-foreground pointer-coarse:min-h-11"
            >
              {{ filter.label }} <strong>{{ filter.count }}</strong>
            </RouterLink>
          </li>
        </ul>
      </nav>
      <p role="status" class="not-empty:mb-3">{{ message }}</p>

      <p v-if="shown.length === 0">{{ scope }}{{ days ? `沒有 ${days} 天內到期的 Token。` : '沒有任何 Token。' }}</p>
      <template v-else>
        <!-- 欄名只供對照，各筆自己的標籤才會被讀出，因此對輔助技術隱藏。 -->
        <div data-columns aria-hidden="true" class="columns pb-1.5 text-sm text-muted-foreground">
          <span>帳號</span><span>用途</span><span>Token</span><span>到期</span><span>最近使用</span><span>備註</span>
        </div>
        <ul>
          <li v-for="item in shown" :key="keyOf(item)" data-token class="record border-t py-3 last:border-b">
            <div class="flex flex-wrap items-start justify-between gap-x-4 gap-y-2">
              <div class="min-w-[min(14rem,100%)] flex-1">
                <p class="identity wrap-anywhere">
                  <RouterLink :to="{ name: 'tokens', params: { username: item.username } }" class="text-primary underline underline-offset-4" translate="no">{{ item.username }}</RouterLink>
                  <span class="ml-3" :class="item.token.label ? 'font-bold' : 'text-muted-foreground'">{{ item.token.label || '沒有填寫用途' }}</span>
                  <span class="ml-3 font-mono" translate="no">{{ item.token.masked }}</span>
                </p>
                <p class="text-balance tabular-nums" :class="{ 'font-bold': describeExpiry(item.token).urgent }">{{ describeExpiry(item.token).text }}</p>
                <p class="text-muted-foreground tabular-nums"><span class="@min-[58rem]:sr-only">最近使用：</span>{{ describeLastAccess(item.token) }}</p>
                <p v-if="item.token.provisioned" class="source text-muted-foreground">由設定檔維護</p>
                <p v-if="item.note" class="note wrap-anywhere"><span class="@min-[58rem]:sr-only">備註：</span>{{ item.note }}</p>
              </div>
              <Button
                variant="outline" size="sm" class="edit" :aria-label="`編輯備註：${item.username} ${item.token.label} ${item.token.masked}`"
                :aria-disabled="pending || saving" :aria-expanded="editing === keyOf(item)" @click="toggle(item, $event)"
              >
                編輯備註
              </Button>
            </div>
            <form v-if="editing === keyOf(item)" class="mt-3 grid max-w-[43rem] gap-3" @submit.prevent="save(item)">
              <div class="grid gap-1.5">
                <Label for="token-note">備註</Label>
                <Input id="token-note" v-model="draft" :readonly="saving" name="note" maxlength="256" autocomplete="off" aria-describedby="token-note-help" />
                <p id="token-note-help" class="text-muted-foreground">最多 256 個字元，只存在後台，不會改動 ntfy 的用途。清空後儲存即可刪除。會進入備份，不要填入密碼或 Token。</p>
              </div>
              <p v-if="noteProblem" role="alert" class="text-destructive">{{ noteProblem }}</p>
              <div class="flex flex-wrap gap-2">
                <Button type="submit" :aria-disabled="saving">{{ saving ? '正在儲存…' : '儲存備註' }}</Button>
                <Button type="button" variant="outline" :aria-disabled="saving" @click="cancel">取消</Button>
              </div>
            </form>
          </li>
        </ul>
      </template>
      <p class="mt-3 max-w-[43rem] text-muted-foreground">
        「最近使用」可能是建立時間：ntfy 建立 Token 時也會寫入。請向使用端確認後再決定是否停用。要換發或撤銷，請開啟該帳號的頁面。
      </p>
    </template>
  </template>
</template>

<style scoped>
.columns {
  display: none;
}

/* 欄名與各筆共用同一組欄寬才會對齊；外層區塊只在窄版有作用，這裡讓內容直接成為各欄。 */
@container (width >= 58rem) {
  .columns,
  .record {
    display: grid;
    grid-template-columns: minmax(0, 1.2fr) minmax(0, 0.9fr) 5.5rem minmax(0, 1.25fr) minmax(0, 1.25fr) minmax(0, 1.2fr) 6.25rem;
    column-gap: 1rem;
  }

  .record {
    align-items: baseline;
    padding-block: 0.5rem;
  }

  .record > div,
  .record > div > div,
  .identity {
    display: contents;
  }

  .identity > * {
    margin: 0;
  }

  .source {
    grid-area: 2 / 2;
  }

  .note {
    grid-area: 1 / 6;
  }

  .edit {
    grid-area: 1 / 7;
  }

  .record > form {
    grid-column: 1 / -1;
  }
}
</style>
