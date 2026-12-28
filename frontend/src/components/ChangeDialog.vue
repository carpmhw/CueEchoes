<script setup lang="ts" generic="Result extends ChangeResult | void">
import { nextTick, onMounted, onUnmounted, ref, shallowRef, useTemplateRef } from 'vue'
import { onBeforeRouteLeave, onBeforeRouteUpdate } from 'vue-router'
import { ApiError, describeError } from '@/api'
import type { ChangeResult } from '@/changes'
import { Button } from '@/components/ui/button'
import { session } from '@/session'
import { useUnsaved } from '@/workspace'

/**
 * 變更表單共用的外框：只送出一次、等待時不關閉、顯示拒絕原因，並在收到 Token 明文時改為保存步驟。
 * check 傳回送出前就能發現的問題與要修正的欄位；safe 時初始焦點放在取消；wide 給欄位較多的表單使用。
 * 只寫入後台的表單沒有 ntfy 的變更結果，send 不傳回內容，完成後直接關閉。
 */
const { send, check, destructive } = defineProps<{
  heading: string
  action: string
  destructive?: boolean
  safe?: boolean
  wide?: boolean
  send: () => Promise<Result>
  check?: () => { problem: string; field: string } | undefined
}>()
const emit = defineEmits<{ done: [Result]; reload: []; close: [] }>()

const dialog = useTemplateRef('dialog')
const form = useTemplateRef('form')
const secretHeading = useTemplateRef('secretHeading')
const alert = useTemplateRef('alert')
const pending = ref(false)
const problem = ref('')
const outdated = ref(false)
/** 含有明文的結果，只存在於這個對話框，關閉後就沒有其他地方保留。 */
const received = shallowRef<ChangeResult>()
const copied = ref('')
/** 已經決定關閉。瀏覽器稍後才通知，要分得出是這裡關閉的，還是連按 Esc 被強制關閉。 */
let settled = false
/** 開啟前的焦點。強制關閉後重新開啟時，瀏覽器記得的位置可能已經失效。 */
const opener = document.activeElement as HTMLElement | null

/** 開啟當下的欄位內容，用來判斷是否修改過。含有密碼，因此只在記憶體比對。 */
const snapshot = () => JSON.stringify([...new FormData(form.value!)])
let initial = ''
// 刪除與移除只是確認，沒有可以遺失的編輯內容。
const confirmDiscard = useUnsaved(() => !destructive && !pending.value && !received.value && snapshot() !== initial, () => form.value)

onMounted(() => {
  initial = snapshot()
  dialog.value!.showModal()
  window.addEventListener('pagehide', finish)
})
// 卸載後的回應已沒有原本的接收者，尤其不能再保存新建 Token。
onUnmounted(() => {
  settled = true
  received.value = undefined
  window.removeEventListener('pagehide', finish)
})
// 對話框擋不住瀏覽器的「上一頁」，還沒保存就離開會永久失去明文。工作階段已經結束時優先離開。
const keepSecret = () => !received.value || !session.authenticated
onBeforeRouteLeave(keepSecret)
onBeforeRouteUpdate(keepSecret)

/** 關閉並記下是主動關閉，不再詢問。 */
function dismiss() {
  settled = true
  dialog.value?.close()
  // 剛隱藏的欄位此時仍可能是目前焦點，無法用來判斷瀏覽器是否已經還原，因此一律指定。
  opener?.focus({ preventScroll: true })
}

/** 取消或按 Esc。有修改過的內容時先確認。 */
async function cancel() {
  if (!pending.value && await confirmDiscard()) dismiss()
}

/** 送出一次。先關閉視窗再回報，焦點才會停在結果上而不是被帶回原本的按鈕。 */
async function submit() {
  if (pending.value) return
  const mistake = check?.()
  if (mistake) {
    problem.value = mistake.problem
    dialog.value!.querySelector<HTMLInputElement>(mistake.field)!.focus()
    return
  }
  pending.value = true
  problem.value = ''
  try {
    const result = await send()
    if (settled || !session.authenticated) return
    pending.value = false
    if (result?.secret) {
      received.value = result
      await nextTick()
      secretHeading.value?.focus()
      return
    }
    dismiss()
    emit('done', result)
  } catch (error) {
    problem.value = describeError(error)
    outdated.value = error instanceof ApiError && error.code === 'changed'
    // 表單比畫面高，或剛展開收合的欄位時，說明會落在看不到的地方。
    await nextTick()
    alert.value?.scrollIntoView?.({ block: 'nearest' })
  } finally {
    pending.value = false
  }
}

/** 複製明文。瀏覽器可能拒絕存取剪貼簿，這時仍可手動選取。 */
async function copy() {
  copied.value = ''
  try {
    await navigator.clipboard.writeText(received.value!.secret!)
    copied.value = '已複製。貼到服務的設定後再關閉。'
  } catch {
    copied.value = '瀏覽器不允許複製，請手動選取上方的 Token。'
  }
}

/** 丟棄明文並回報結果。離開網頁時也會執行，瀏覽器的「上一頁」才不會還原出明文。 */
function finish() {
  if (!received.value) return
  const result: ChangeResult = { ...received.value, secret: null }
  received.value = undefined
  dismiss()
  emit('done', result as Result)
}

/**
 * 等待結果、尚未保存明文或有修改過的內容時不關閉。
 * 瀏覽器只允許攔截第一次 Esc，連按時會強制關閉，這時重新開啟。
 */
function handleClose() {
  if (settled) return emit('close')
  dialog.value!.showModal()
  if (!received.value) void cancel()
}

/** 一律攔下 Esc，再依目前狀態決定是否關閉。 */
function handleEscape(event: Event) {
  event.preventDefault()
  if (!received.value) void cancel()
}

/** 內容已經過時，重新讀取後從頭開始。 */
function refresh() {
  dismiss()
  emit('reload')
}
</script>

<template>
  <dialog
    ref="dialog" aria-labelledby="change-heading" class="m-auto overflow-y-auto overscroll-contain rounded-md border bg-card p-5 text-foreground backdrop:overflow-hidden backdrop:overscroll-contain backdrop:bg-black/60"
    :class="wide ? 'w-[min(40rem,calc(100%-2rem))]' : 'w-[min(30rem,calc(100%-2rem))]'"
    @cancel="handleEscape" @close="handleClose"
  >
    <div v-if="received" class="grid grid-cols-1 gap-4">
      <h2 id="change-heading" ref="secretHeading" tabindex="-1" class="text-xl font-bold">立即保存這枚 Token</h2>
      <p>這是唯一一次顯示。關閉後任何地方都查不到，遺失時只能撤銷後重新建立。</p>
      <p v-if="received.outcome !== 'succeeded'"><strong>Token 已經建立，但還沒有確認它在清單中。</strong>{{ received.message }}</p>
      <!-- 不使用輸入欄位：瀏覽器會把欄位內容存進瀏覽紀錄供還原。 -->
      <p class="rounded-md border bg-background p-3 font-mono wrap-anywhere select-all" translate="no">{{ received.secret }}</p>
      <p role="status">{{ copied }}</p>
      <div class="flex flex-wrap gap-2 *:max-w-full *:whitespace-normal">
        <Button type="button" @click="copy">複製 Token</Button>
        <Button type="button" variant="outline" @click="finish">我已保存，關閉</Button>
      </div>
    </div>
    <form v-else ref="form" class="grid grid-cols-1 gap-4" aria-labelledby="change-heading" @submit.prevent="submit">
      <h2 id="change-heading" class="text-xl font-bold wrap-anywhere">{{ heading }}</h2>
      <slot />
      <p v-if="problem" ref="alert" role="alert" class="scroll-my-4 text-destructive">{{ problem }}</p>
      <div class="flex flex-wrap gap-2 *:max-w-full *:whitespace-normal">
        <Button v-if="outdated" type="button" @click="refresh">關閉並重新整理</Button>
        <Button v-else type="submit" :variant="destructive ? 'destructive' : 'default'" :aria-disabled="pending">{{ pending ? '正在處理…' : action }}</Button>
        <Button type="button" variant="outline" :aria-disabled="pending" :autofocus="safe" @click="cancel">取消</Button>
      </div>
    </form>
  </dialog>
</template>
