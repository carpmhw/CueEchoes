<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, shallowRef, useTemplateRef } from 'vue'
import type { ChangeResult } from '@/changes'
import ChangeNotice from '@/components/ChangeNotice.vue'
import ManualSteps from '@/components/ManualSteps.vue'
import PageHeader from '@/components/PageHeader.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import TokenDialog from '@/components/TokenDialog.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { describeProtection, formatDate, type Capability, type NtfyToken, type NtfyUser, type Reading } from '@/ntfy'
import { request } from '@/session'
import { useTime } from '@/workspace'

const showTime = useTime()

/** 一個帳號的 Token。後台只提供遮罩後的內容，明文只在建立當次由對話框顯示。 */
const { username } = defineProps<{ username: string }>()

const { data, problem, pending, reload } = useFetched(async () => {
  const view = await request<{ user: NtfyUser | null; tokens: Reading<NtfyToken[]>; capabilities: Capability[] }>('GET', `/api/users/${encodeURIComponent(username)}/tokens`)
  return { ...view, readAt: Date.now(), enabled: new Set(view.capabilities.filter((capability) => capability.enabled).map((capability) => capability.id)) }
})
const protection = computed(() => data.value?.user ? describeProtection(data.value.user) : '')
const disabled = computed(() => data.value!.capabilities.filter((capability) => !capability.enabled))

/** 開啟中的對話框，沒有 token 時為建立。每次都換新的 key，理由與帳號頁相同。 */
const dialog = shallowRef<{ user: NtfyUser; token?: NtfyToken; replacing?: NtfyToken }>()
const opened = ref(0)
const result = shallowRef<ChangeResult>()

/**
 * 進行中的換發，只記得要換掉哪一枚與目前步驟，離開頁面就消失。後台無法知道使用端是否已經切換，
 * 因此建立與撤銷維持兩次獨立的操作，不合併也不自動接續。取消建立後會停在 create，沒有任何作用。
 */
const rotation = shallowRef<{ id: string; masked: string; step: 'create' | 'switch' }>()
const verified = ref(false)
const checking = ref(false)
const rotationProblem = ref('')
const rotationNotice = ref('')
const notice = useTemplateRef('notice')
const rotatable = computed(() => rotation.value?.step !== 'switch' && data.value!.enabled.has('tokens.others.create') && data.value!.enabled.has('tokens.others.revoke'))
const stopped = '換發已停止，舊的 Token 沒有撤銷。請先核對清單是否多出新的 Token，確認後可以單獨撤銷不需要的那一枚。'

/** 開啟對話框，同時收起上一次的結果。 */
function show(next: NonNullable<typeof dialog.value>) {
  result.value = undefined
  dialog.value = next
  opened.value++
}

/** 單獨建立或撤銷。換發中的引導隨之結束，否則可能在剛撤銷新的之後又撤銷舊的。這次可能就是撤銷舊的，因此只提醒核對。 */
function open(token?: NtfyToken) {
  rotationNotice.value = rotation.value?.step === 'switch' ? '換發引導已結束，請核對清單與到期時間。' : ''
  rotation.value = undefined
  show({ user: data.value!.user!, token })
}

/** 開始換發，先建立新的 Token。 */
function rotate(token: NtfyToken) {
  rotation.value = { id: token.id, masked: token.masked, step: 'create' }
  rotationNotice.value = ''
  show({ user: data.value!.user!, replacing: token })
}

/** 結束引導並說明原因。原本的按鈕會消失，因此把焦點移到說明。 */
async function stop(reason: string) {
  rotation.value = undefined
  rotationNotice.value = reason
  await nextTick()
  notice.value?.focus()
}

/** 顯示結果並重新讀取，畫面才會是核對用的現況。只有確認建立成功且留下紀錄時，換發才進入切換步驟。 */
function finish(outcome: ChangeResult) {
  result.value = outcome
  const current = rotation.value
  rotation.value = undefined
  if (current?.step === 'create') {
    if (outcome.outcome === 'succeeded' && outcome.auditSaved) {
      rotation.value = { ...current, step: 'switch' }
      verified.value = false
      rotationProblem.value = ''
    } else rotationNotice.value = stopped
  }
  void reload()
}

/** 關閉對話框。取消撤銷後要重新確認使用端的狀況，不沿用先前的勾選。 */
function dismiss() {
  dialog.value = undefined
  verified.value = false
}

/** 使用者確認已切換後，以剛讀到的現況重新核對舊的那一枚，才開啟撤銷確認。等待期間引導可能已經結束。 */
async function proceed() {
  if (!verified.value || checking.value) return
  const current = rotation.value!
  checking.value = true
  rotationProblem.value = ''
  await reload()
  checking.value = false
  if (rotation.value !== current || !verified.value) return
  const { user, tokens, enabled } = data.value!
  const target = tokens.lastValue?.find((token) => token.id === current.id)
  if (pending.value || problem.value || tokens.state !== 'ok') rotationProblem.value = '無法確認舊 Token 的現況，沒有撤銷。請稍後再試。'
  else if (!target) await stop('舊的 Token 已經不存在，不需要再撤銷。請核對清單是否符合預期。')
  else if (protection.value || target.provisioned) await stop('舊的 Token 由 ntfy 的設定檔維護，沒有撤銷。請修改設定檔。')
  else if (!enabled.has('tokens.others.revoke')) rotationProblem.value = '撤銷目前停用，舊的 Token 沒有撤銷。原因列在這一頁的「停用的操作」。'
  else show({ user: user!, token: target })
}

/**
 * 離開網頁時結束換發，瀏覽器的「上一頁」還原後才不會接著撤銷，因此連撤銷確認一起關閉；它可能已經送出，不能說成沒有撤銷。
 * 關閉建立對話框，讓離頁後才收到的結果無法再開啟保存步驟。
 */
function abandon() {
  if (dialog.value && !dialog.value.token) {
    rotationNotice.value = rotation.value ? stopped : '建立流程已停止，請核對清單與操作紀錄，避免重複建立。'
    rotation.value = undefined
    dialog.value = undefined
    return
  }
  if (!rotation.value || (rotation.value.step === 'create' && !dialog.value)) return
  const revoking = rotation.value.step === 'switch' && dialog.value !== undefined
  rotation.value = undefined
  rotationNotice.value = revoking ? '換發已停止，撤銷可能已經送出。請先核對清單與操作紀錄，不要直接重做。' : stopped
  if (revoking) dialog.value = undefined
}
onMounted(() => window.addEventListener('pagehide', abandon))
onUnmounted(() => window.removeEventListener('pagehide', abandon))
</script>

<template>
  <PageHeader :title="`「${username}」的 Token`" class="wrap-anywhere" :pending="pending" :problem="problem" :time="data?.tokens.lastSuccessAt ? `資料時間 ${showTime(data.tokens.lastSuccessAt)}` : undefined" @reload="reload" />
  <ChangeNotice v-if="result" :key="result.trackingId ?? ''" :result="result" />
  <p v-if="rotationNotice" ref="notice" tabindex="-1" class="mb-4 rounded-md border bg-card p-3">{{ rotationNotice }}</p>
  <template v-if="data">
    <section v-if="rotation?.step === 'switch'" class="mb-6 rounded-md border bg-card p-4" aria-labelledby="rotation-heading">
      <h2 id="rotation-heading" class="mb-2 text-lg font-bold">換發 <span class="font-mono" translate="no">{{ rotation.masked }}</span>：切換使用端</h2>
      <p>新的 Token 已經建立。這次操作尚未撤銷舊的 Token，請核對到期時間。接下來由你在使用端完成：</p>
      <ol class="my-2 grid list-decimal gap-1 pl-5">
        <li>把新的 Token 填入實際使用舊 Token 的服務。</li>
        <li>確認該服務可以如預期發送或接收。「最近使用」時間或後台的測試通知都不能代替這個步驟。</li>
        <li>在這裡繼續，另外確認撤銷舊的 Token。</li>
      </ol>
      <p class="text-muted-foreground">離開或重新載入這個頁面會結束引導，不會自動撤銷，請回到清單核對。</p>
      <form class="mt-3 grid gap-3" aria-labelledby="rotation-heading" @submit.prevent="proceed">
        <label class="flex items-start gap-2.5 pointer-coarse:py-2">
          <input v-model="verified" type="checkbox" name="verified" required class="mt-1.5 size-4.5 shrink-0">
          我已在實際使用的服務換成新的 Token，並確認可以正常收發
        </label>
        <p v-if="rotationProblem" role="alert" class="text-destructive">{{ rotationProblem }}</p>
        <div class="flex flex-wrap gap-2 *:max-w-full *:whitespace-normal">
          <Button type="submit" :aria-disabled="checking">{{ checking ? '正在核對…' : '繼續撤銷舊的 Token' }}</Button>
          <Button type="button" variant="outline" @click="stop(stopped)">先保留兩枚</Button>
        </div>
      </form>
    </section>
    <ReadingNotice :reading="data.tokens" />
    <template v-if="data.tokens.lastValue">
      <p v-if="protection" class="mb-4">{{ protection }}</p>
      <template v-else-if="data.enabled.has('tokens.others.create')">
        <p class="mb-2 text-muted-foreground">若在建立途中離頁，請先核對清單與操作紀錄，避免重複建立。</p>
        <Button class="mb-4" @click="open()">建立 Token</Button>
      </template>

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
              <div v-else class="flex flex-wrap gap-2">
                <Button v-if="rotatable" variant="outline" size="sm" :aria-label="`換發 ${token.label} ${token.masked}`" @click="rotate(token)">換發</Button>
                <Button v-if="data.enabled.has('tokens.others.revoke')" variant="destructive" size="sm" :aria-label="`撤銷 ${token.label} ${token.masked}`" @click="open(token)">撤銷</Button>
              </div>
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
    <TokenDialog v-if="dialog" :key="opened" v-bind="dialog" @done="finish" @reload="reload" @close="dismiss" />
  </template>
</template>
