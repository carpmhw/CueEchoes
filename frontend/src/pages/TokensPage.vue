<script setup lang="ts">
import { computed, ref, shallowRef } from 'vue'
import type { ChangeResult } from '@/changes'
import ChangeNotice from '@/components/ChangeNotice.vue'
import ManualSteps from '@/components/ManualSteps.vue'
import PageHeader from '@/components/PageHeader.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import TokenDialog from '@/components/TokenDialog.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { describeProtection, formatDate, formatTime, type Capability, type NtfyToken, type NtfyUser, type Reading } from '@/ntfy'
import { request } from '@/session'

/** 一個帳號的 Token。後台只提供遮罩後的內容，明文只在建立當次由對話框顯示。 */
const { username } = defineProps<{ username: string }>()

const { data, problem, pending, reload } = useFetched(async () => {
  const view = await request<{ user: NtfyUser | null; tokens: Reading<NtfyToken[]>; capabilities: Capability[] }>('GET', `/api/users/${encodeURIComponent(username)}/tokens`)
  return { ...view, readAt: Date.now(), enabled: new Set(view.capabilities.filter((capability) => capability.enabled).map((capability) => capability.id)) }
})
const protection = computed(() => data.value?.user ? describeProtection(data.value.user) : '')
const disabled = computed(() => data.value!.capabilities.filter((capability) => !capability.enabled))

/** 開啟中的對話框，沒有 token 時為建立。每次都換新的 key，理由與帳號頁相同。 */
const dialog = shallowRef<{ user: NtfyUser; token?: NtfyToken }>()
const opened = ref(0)
const result = shallowRef<ChangeResult>()

/** 開啟對話框，同時收起上一次的結果。 */
function open(token?: NtfyToken) {
  result.value = undefined
  dialog.value = { user: data.value!.user!, token }
  opened.value++
}

/** 顯示結果並重新讀取，畫面才會是核對用的現況。 */
function finish(outcome: ChangeResult) {
  result.value = outcome
  void reload()
}
</script>

<template>
  <p class="mb-2"><RouterLink to="/accounts" class="text-primary underline underline-offset-4 pointer-coarse:inline-block pointer-coarse:py-2">回到帳號</RouterLink></p>
  <PageHeader :title="`「${username}」的 Token`" class="wrap-anywhere" :pending="pending" :problem="problem" :time="data?.tokens.lastSuccessAt ? `資料時間 ${formatTime(data.tokens.lastSuccessAt)}` : undefined" @reload="reload" />
  <ChangeNotice v-if="result" :key="result.trackingId ?? ''" :result="result" />
  <template v-if="data">
    <ReadingNotice :reading="data.tokens" />
    <template v-if="data.tokens.lastValue">
      <p v-if="protection" class="mb-4">{{ protection }}</p>
      <Button v-else-if="data.enabled.has('tokens.others.create')" class="mb-4" @click="open()">建立 Token</Button>

      <p v-if="data.tokens.lastValue.length === 0">這個帳號沒有任何 Token。</p>
      <template v-else>
        <p class="mb-2 text-muted-foreground tabular-nums">共 {{ data.tokens.lastValue.length }} 枚，上限 60 枚。只顯示最後四個字元，可以和服務的設定對照。</p>
        <ul>
          <li v-for="token in data.tokens.lastValue" :key="token.id" class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-t py-3 last:border-b">
            <div class="min-w-0">
              <p class="wrap-anywhere">
                <span :class="token.label ? 'font-bold' : 'text-muted-foreground'">{{ token.label || '沒有填寫用途' }}</span>
                <span class="ml-3 font-mono" translate="no">{{ token.masked }}</span>
              </p>
              <p class="tabular-nums">
                <template v-if="!token.expiresAt">不到期</template>
                <strong v-else-if="Date.parse(token.expiresAt) <= data.readAt">已在 {{ formatDate(token.expiresAt) }} 到期</strong>
                <template v-else>{{ formatDate(token.expiresAt) }} 到期</template>
              </p>
              <p class="text-muted-foreground tabular-nums">最近使用：{{ token.lastAccessAt ? formatDate(token.lastAccessAt) : '沒有紀錄' }}</p>
            </div>
            <template v-if="!protection">
              <span v-if="token.provisioned" class="text-muted-foreground">由設定檔維護</span>
              <Button v-else-if="data.enabled.has('tokens.others.revoke')" variant="destructive" size="sm" :aria-label="`撤銷 ${token.label} ${token.masked}`" @click="open(token)">撤銷</Button>
            </template>
          </li>
        </ul>
        <p class="mt-3 text-muted-foreground">從未使用過的 Token，「最近使用」顯示的是建立時間。</p>
      </template>
    </template>

    <section v-if="disabled.length" class="mt-8" aria-labelledby="disabled-heading">
      <h2 id="disabled-heading" class="mb-2 text-lg font-bold">停用的操作</h2>
      <ul class="mb-3 grid gap-2">
        <li v-for="capability in disabled" :key="capability.id">
          {{ capability.title }}<span class="block text-muted-foreground">{{ capability.reason }}</span>
        </li>
      </ul>
      <ManualSteps :anchor="disabled.find((capability) => capability.manual)?.manual ?? null" />
    </section>
    <TokenDialog v-if="dialog" :key="opened" v-bind="dialog" @done="finish" @reload="reload" @close="dialog = undefined" />
  </template>
</template>
