<script setup lang="ts">
import { nextTick, onMounted, ref, useTemplateRef } from 'vue'
import { ApiError, describeError } from '@/api'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import EntryScreen from '@/components/EntryScreen.vue'
import { refreshSession, setUpAdmin } from '@/session'

const form = useTemplateRef('form')
const code = ref('')
const password = ref('')
const confirmation = ref('')
const revealed = ref(false)
const pending = ref(false)
const problem = ref('')
const invalid = ref('')
const unconfirmed = ref(false)

/** 狀態更新後由路由決定去向，這裡不換頁。連線中斷時可能已經建立，因此不自動重送。 */
async function submit() {
  if (pending.value) return
  problem.value = invalid.value = ''
  unconfirmed.value = false
  if (password.value !== confirmation.value) {
    invalid.value = 'confirm'
    problem.value = '兩次輸入的密碼不一致，請重新確認。'
  } else {
    pending.value = true
    try {
      await setUpAdmin(code.value, password.value)
    } catch (error) {
      if (!(error instanceof ApiError)) throw error
      if (error.code === 'invalid-setup-code') {
        invalid.value = 'code'
        problem.value = '設定碼不正確，請使用最近一次啟動時日誌中的設定碼。'
      } else if (error.code === 'invalid-new-password') {
        invalid.value = 'new'
        problem.value = '密碼至少 12 個字元，不含換行。'
      } else if (error.code !== 'storage-failed' && (!error.status || error.code === 'invalid-response' || error.status >= 500)) {
        unconfirmed.value = true
        problem.value = '設定結果未確認。連線恢復後，請先重新確認狀態，不要直接重送。'
      } else problem.value = describeError(error)
    } finally {
      pending.value = false
    }
  }
  if (invalid.value) {
    await nextTick()
    form.value?.querySelector<HTMLInputElement>(`#${invalid.value}`)?.focus()
  }
}

/** 已經建立時路由會帶到登入頁或總覽，仍留在這一頁就代表沒有建立。 */
async function check() {
  try {
    await refreshSession()
    unconfirmed.value = false
    problem.value = '尚未建立管理員，可以再次送出。'
  } catch (error) {
    problem.value = describeError(error)
  }
}

onMounted(() => form.value!.querySelector<HTMLInputElement>('#code')!.focus())
</script>

<template>
  <EntryScreen title="建立管理員" :pending="pending">
    <p>輸入後台啟動日誌中的設定碼，並設定管理員密碼。完成後會直接登入。</p>
    <p class="border-s-4 border-destructive ps-3">這個後台曾經使用過？請先停止後台並核對資料位置，不要繼續設定。</p>

    <form ref="form" class="grid gap-4" @submit.prevent="submit">
      <!-- 帳號固定，不需要輸入；保留給密碼管理員辨識要儲存哪一組密碼。 -->
      <input class="sr-only" type="text" name="username" autocomplete="username" value="admin" readonly tabindex="-1" aria-hidden="true">
      <div class="grid gap-1.5">
        <Label for="code">設定碼</Label>
        <p id="code-hint" class="text-sm text-muted-foreground">12 個英數字，每次重新啟動都會更換。</p>
        <Input
          id="code"
          v-model="code"
          class="font-mono uppercase"
          name="code"
          autocomplete="one-time-code"
          autocapitalize="characters"
          spellcheck="false"
          enterkeyhint="next"
          required
          :aria-invalid="invalid === 'code'"
          :aria-describedby="invalid === 'code' ? 'code-hint setup-problem' : 'code-hint'"
        />
        <p v-if="invalid === 'code'" id="setup-problem" role="alert" class="text-destructive">{{ problem }}</p>
      </div>
      <div class="grid gap-1.5">
        <Label for="new">管理員密碼</Label>
        <p id="new-hint" class="text-sm text-muted-foreground">至少 12 個字元。</p>
        <Input
          id="new"
          v-model="password"
          name="newPassword"
          :type="revealed ? 'text' : 'password'"
          autocomplete="new-password"
          autocapitalize="off"
          spellcheck="false"
          enterkeyhint="next"
          required
          minlength="12"
          :aria-invalid="invalid === 'new'"
          :aria-describedby="invalid === 'new' ? 'new-hint setup-problem' : 'new-hint'"
        />
        <p v-if="invalid === 'new'" id="setup-problem" role="alert" class="text-destructive">{{ problem }}</p>
      </div>
      <div class="grid gap-1.5">
        <Label for="confirm">確認密碼</Label>
        <Input
          id="confirm"
          v-model="confirmation"
          name="confirmation"
          :type="revealed ? 'text' : 'password'"
          autocomplete="new-password"
          autocapitalize="off"
          spellcheck="false"
          enterkeyhint="go"
          required
          :aria-invalid="invalid === 'confirm'"
          :aria-describedby="invalid === 'confirm' ? 'setup-problem' : undefined"
        />
        <p v-if="invalid === 'confirm'" id="setup-problem" role="alert" class="text-destructive">{{ problem }}</p>
      </div>
      <label class="flex items-center gap-2 pointer-coarse:min-h-11">
        <input v-model="revealed" type="checkbox" class="size-4.5">
        顯示密碼
      </label>
      <p v-if="problem && !invalid" role="alert" class="text-destructive">{{ problem }}</p>
      <Button v-if="unconfirmed" type="button" variant="outline" @click="check">重新確認狀態</Button>
      <Button type="submit" :aria-disabled="pending">{{ pending ? '正在建立…' : '建立管理員' }}</Button>
    </form>
  </EntryScreen>
</template>
