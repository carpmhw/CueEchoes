<script setup lang="ts">
import { usePreferredDark } from '@vueuse/core'
import { computed, nextTick, ref, useTemplateRef } from 'vue'
import { ApiError, describeError } from '@/api'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { changePassword, request } from '@/session'
import { theme } from '@/theme'
import { useUnsaved } from '@/workspace'

const systemDark = usePreferredDark()
const { data, problem } = useFetched(() => request<{ lastSuccessfulLoginAt: string | null }>('GET', '/api/session/security'))
const clock = new Intl.DateTimeFormat('zh-TW', {
  year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', timeZoneName: 'shortOffset',
})
const form = useTemplateRef('form')
const current = ref('')
const password = ref('')
const confirmation = ref('')
const pending = ref(false)
const error = ref('')
const trackingId = ref('')
// 密碼管理員會自行帶入現用密碼，那不是使用者的修改，因此只看新密碼。
useUnsaved(() => !pending.value && (password.value || confirmation.value) !== '', () => form.value)
const invalid = ref('')

/** 確認值只在本頁比對；連線中斷時可能已提交，不自動重試。 */
async function submit() {
  if (pending.value) return
  error.value = invalid.value = trackingId.value = ''
  if (password.value !== confirmation.value) {
    invalid.value = 'confirm'
    error.value = '兩次輸入的新密碼不一致，請重新確認。'
  } else {
    pending.value = true
    try {
      await changePassword(current.value, password.value)
      current.value = password.value = confirmation.value = ''
    } catch (cause) {
      if (!(cause instanceof ApiError)) throw cause
      if (cause.code === 'invalid-current-password') {
        invalid.value = 'current'
        error.value = '現用密碼不正確，請重新輸入。'
      } else if (cause.code === 'invalid-new-password') {
        invalid.value = 'new'
        error.value = '請依規則輸入不同的新密碼。'
      } else if (cause.code === 'storage-failed') {
        trackingId.value = cause.trackingId ?? ''
        error.value = '無法儲存密碼。' + (trackingId.value ? '請核對操作紀錄，追蹤碼：' : '請檢查後台資料庫。')
      } else if (!cause.status || cause.code === 'invalid-response' || cause.status >= 500) {
        error.value = '更換結果未確認。連線恢復後，請先核對登入狀態與操作紀錄。'
      } else error.value = describeError(cause)
    } finally {
      pending.value = false
    }
  }
  if (invalid.value) {
    await nextTick()
    form.value?.querySelector<HTMLInputElement>(`#${invalid.value}`)?.focus()
  }
}
const options = computed(() => [
  { value: 'system', label: '跟隨系統', note: `目前為${systemDark.value ? '深色' : '淺色'}` },
  { value: 'light', label: '淺色' },
  { value: 'dark', label: '深色' },
])
</script>

<template>
  <h1 tabindex="-1" class="mb-6 text-2xl font-bold">設定</h1>
  <fieldset>
    <legend class="mb-1 text-lg font-bold">外觀</legend>
    <label v-for="option in options" :key="option.value" class="flex min-h-10 w-fit items-center gap-2.5 pointer-coarse:min-h-11">
      <input v-model="theme" type="radio" name="theme" :value="option.value" class="size-4.5">
      {{ option.label }}
      <span v-if="option.note" class="text-muted-foreground">{{ option.note }}</span>
    </label>
  </fieldset>
  <h2 class="mt-8 mb-1 text-lg font-bold">工作階段</h2>
  <p>閒置 30 分鐘後會自動登出。</p>
  <p v-if="problem" role="alert">無法讀取登入時間。{{ problem }}</p>
  <p v-else>最近成功登入：<time v-if="data?.lastSuccessfulLoginAt" :datetime="data.lastSuccessfulLoginAt">{{ clock.format(new Date(data.lastSuccessfulLoginAt)) }}</time>
    <span v-else>{{ data ? '尚無紀錄' : '讀取中…' }}</span>
  </p>

  <h2 id="change-title" class="mt-8 mb-1 text-lg font-bold">更換管理員密碼</h2>
  <p>更換後，所有裝置都需要重新登入。</p>
  <form ref="form" class="mt-4 grid max-w-sm grid-cols-1 gap-4" method="post" action="/api/session/password"
    aria-labelledby="change-title" @submit.prevent="submit" @input="error = invalid = ''">
    <input type="hidden" autocomplete="username" name="username" value="admin">
    <div class="grid gap-1.5">
      <Label for="current">現用密碼</Label>
      <Input id="current" v-model="current" name="currentPassword" autocomplete="current-password" type="password" required
        :aria-invalid="invalid === 'current'" :aria-describedby="invalid === 'current' ? 'change-error' : undefined" />
    </div>
    <div class="grid gap-1.5">
      <Label for="new">新密碼</Label>
      <p id="rules" class="text-sm text-muted-foreground">至少 12 個字元，不含換行，且須與現用密碼不同。</p>
      <Input id="new" v-model="password" name="newPassword" autocomplete="new-password" type="password" required minlength="12"
        :aria-invalid="invalid === 'new'" :aria-describedby="invalid === 'new' ? 'rules change-error' : 'rules'" />
    </div>
    <div class="grid gap-1.5">
      <Label for="confirm">確認新密碼</Label>
      <Input id="confirm" v-model="confirmation" name="confirmation" autocomplete="new-password" type="password" required
        :aria-invalid="invalid === 'confirm'" :aria-describedby="invalid === 'confirm' ? 'change-error' : undefined" />
    </div>
    <p v-if="error" id="change-error" role="alert" class="text-destructive">{{ error }}<RouterLink v-if="trackingId" :to="{ path: '/audit', query: { trackingId } }" class="underline">{{ trackingId }}</RouterLink></p>
    <Button type="submit" class="justify-self-start" :aria-disabled="pending">{{ pending ? '更換中…' : '更換密碼' }}</Button>
  </form>
</template>
