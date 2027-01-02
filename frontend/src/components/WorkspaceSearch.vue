<script setup lang="ts">
import { computed, nextTick, ref, useId, watch } from 'vue'
import { isNavigationFailure, NavigationFailureType, useRouter, type RouteLocationRaw } from 'vue-router'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import type { NtfyUser, Reading, TopicNote } from '@/ntfy'
import { request } from '@/session'
import { useWorkspace } from '@/workspace'

/**
 * 搜尋頁面、帳號與本機登錄的主題，只用來前往，不執行任何操作。開啟時各讀一次，之後的輸入只在記憶體比對；
 * 關閉後整個元件消失，晚到的回應沒有地方可以顯示。
 */
const { pages } = defineProps<{ pages: { label: string; to: RouteLocationRaw }[] }>()
const emit = defineEmits<{ close: [] }>()

const router = useRouter()
const workspace = useWorkspace()
const id = useId()
/** 帳號與主題各自的上限。頁面數量固定，全部列出才不會漏掉入口。 */
const limit = 10

const { data: users, problem: usersProblem, pending: usersPending } = useFetched(() => request<Reading<NtfyUser[]>>('GET', '/api/users'))
const { data: topics, problem: topicsProblem, pending: topicsPending } = useFetched(() => request<TopicNote[]>('GET', '/api/topics'))
/** 讀取失敗時附上的舊清單不列出：搜尋結果看不出資料時間，會被當成現況。 */
const accounts = computed(() => users.value?.state === 'ok' ? users.value.lastValue ?? [] : [])
const accountsProblem = computed(() => usersProblem.value || (users.value && users.value.state !== 'ok' ? users.value.reason ?? '' : ''))

const query = ref('')
const groups = computed(() => {
  const keyword = query.value.trim().toLowerCase()
  return [
    { id: 'pages', label: '頁面', items: pages.map(({ label, to }) => ({ name: label, to, entity: false })) },
    { id: 'accounts', label: '帳號', items: accounts.value.map(({ username }) => ({ name: username, to: '/accounts' as const, entity: true })) },
    { id: 'topics', label: '已登錄的主題', items: topics.value?.map(({ name }) => ({ name, to: '/topics' as const, entity: true })) ?? [] },
  ].map((group) => {
    const matches = group.items.filter(({ name }) => name.toLowerCase().includes(keyword))
    return { ...group, total: matches.length, items: matches.slice(0, group.id === 'pages' ? matches.length : limit).map((item) => ({ ...item, id: `${id}-${group.id}-${item.name}` })) }
  }).filter((group) => group.total)
})
const items = computed(() => groups.value.flatMap((group) => group.items))
const total = computed(() => groups.value.reduce((sum, group) => sum + group.total, 0))

/** 以識別碼記住選取的項目，其他來源晚到時插入新結果也不會改選到別的項目。 */
const chosen = ref('')
const active = computed(() => items.value.find((item) => item.id === chosen.value) ?? items.value[0])
watch(query, () => { chosen.value = '' })

/** 移動選取並捲到看得見的位置，焦點一直留在輸入欄。 */
async function move(step: number) {
  if (!active.value) return
  chosen.value = items.value.at((items.value.indexOf(active.value) + step) % items.value.length)!.id
  await nextTick()
  document.getElementById(chosen.value)?.scrollIntoView?.({ block: 'nearest' })
}

/** 前往選取的項目。帳號與主題的名稱另外交給目標頁定位；沒有真的離開時要收回；正在詢問是否捨棄編輯時，由詢問的一方決定。 */
async function choose(item: typeof items.value[number]) {
  emit('close')
  if (item.entity) workspace.arrival = { path: item.to as '/accounts', name: item.name, searched: true }
  const failure = await router.push(item.to)
  if (failure && !isNavigationFailure(failure, NavigationFailureType.duplicated) && !workspace.answer) workspace.arrival = undefined
}

/** 組字中的按鍵屬於輸入法。Safari 在組字結束後才送出 Enter，只能從 keyCode 229 辨認。 */
function handleKey(event: KeyboardEvent) {
  if (event.isComposing || event.keyCode === 229) return
  if (event.key === 'ArrowDown') void move(1)
  else if (event.key === 'ArrowUp') void move(-1)
  else if (event.key === 'Enter' && active.value) void choose(active.value)
  else return
  event.preventDefault()
}
</script>

<template>
  <div class="grid gap-1.5">
    <Label :for="`${id}-query`">頁面、帳號或已登錄的主題</Label>
    <Input
      :id="`${id}-query`" v-model="query" type="search" role="combobox" autocomplete="off" autocapitalize="off" spellcheck="false" enterkeyhint="go"
      aria-autocomplete="list" :aria-expanded="items.length > 0" :aria-controls="items.length ? `${id}-list` : undefined" :aria-activedescendant="active?.id" @keydown="handleKey"
    />
  </div>
  <div v-if="items.length" :id="`${id}-list`" role="listbox" aria-label="搜尋結果" class="grid gap-3">
    <div v-for="group in groups" :key="group.id" role="group" :aria-labelledby="`${id}-${group.id}`">
      <p :id="`${id}-${group.id}`" class="px-3 text-sm text-muted-foreground tabular-nums">{{ group.label }}<template v-if="group.total > group.items.length">：符合 {{ group.total }} 個，只列出前 {{ group.items.length }} 個</template></p>
      <div
        v-for="item in group.items" :id="item.id" :key="item.id" role="option" :aria-selected="item === active" :translate="item.entity ? 'no' : undefined"
        class="flex min-h-10 cursor-pointer items-center rounded-md px-3 wrap-anywhere hover:bg-accent hover:text-accent-foreground aria-selected:bg-accent aria-selected:font-bold aria-selected:text-accent-foreground pointer-coarse:min-h-11"
        @click="choose(item)"
      >
        <span class="min-w-0">{{ item.name }}</span>
      </div>
    </div>
  </div>
  <div role="status" class="text-muted-foreground tabular-nums">
    <p v-if="query.trim()">{{ total ? `符合 ${total} 項` : usersPending || topicsPending ? '目前沒有符合的項目，仍在讀取。' : '沒有符合的項目。' }}</p>
    <p v-if="usersPending">正在讀取帳號…</p>
    <p v-else-if="accountsProblem">帳號無法取得：{{ accountsProblem }}</p>
    <p v-if="topicsPending">正在讀取已登錄的主題…</p>
    <p v-else-if="topicsProblem">已登錄的主題無法取得：{{ topicsProblem }}</p>
  </div>
</template>
