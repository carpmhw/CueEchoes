<script setup lang="ts">
import { onMounted, ref, useTemplateRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import EntryScreen from '@/components/EntryScreen.vue'
import { describeError } from '@/api'
import { session, signIn } from '@/session'

const route = useRoute()
const router = useRouter()
const form = useTemplateRef('form')
const password = ref('')
const problem = ref('')
const revealed = ref(false)
const pending = ref(false)

/** 焦點回到密碼欄，讓使用者直接輸入或修正。 */
function focusPassword() {
  form.value!.querySelector<HTMLInputElement>('#password')!.focus()
}

/** 登入後回到原本要開啟的頁面。按鈕不設為停用以保留焦點，因此在這裡擋下重複送出。 */
async function submit() {
  if (pending.value) return
  pending.value = true
  problem.value = ''
  try {
    await signIn(password.value)
    const { redirect } = route.query
    await router.replace(typeof redirect === 'string' ? redirect : '/')
  } catch (error) {
    problem.value = describeError(error)
    focusPassword()
  } finally {
    pending.value = false
  }
}

onMounted(focusPassword)
</script>

<template>
  <EntryScreen title="登入通知管理" :pending="pending">
    <p v-if="session.passwordChanged" role="status">密碼已更換，所有裝置已登出。請用新密碼登入。</p>
    <p v-else-if="session.setupCompleted" role="status">管理員已經建立，請直接登入。</p>
    <p v-else-if="session.expired" role="status">工作階段已結束，請重新登入。</p>

    <form ref="form" class="grid gap-4" @submit.prevent="submit">
      <!-- 帳號固定，不需要輸入；保留給密碼管理員辨識要填入哪一組密碼。 -->
      <input class="sr-only" type="text" name="username" autocomplete="username" value="admin" readonly tabindex="-1" aria-hidden="true">
      <div class="grid gap-1.5">
        <Label for="password">管理員密碼</Label>
        <Input
          id="password"
          v-model="password"
          name="password"
          :type="revealed ? 'text' : 'password'"
          autocomplete="current-password"
          autocapitalize="off"
          spellcheck="false"
          enterkeyhint="go"
          required
          :aria-invalid="problem !== ''"
          :aria-describedby="problem ? 'password-problem' : undefined"
        />
        <p v-if="problem" id="password-problem" role="alert" class="text-destructive">{{ problem }}</p>
      </div>
      <label class="flex items-center gap-2 pointer-coarse:min-h-11">
        <input v-model="revealed" type="checkbox" class="size-4.5">
        顯示密碼
      </label>
      <Button type="submit" :aria-disabled="pending">{{ pending ? '正在登入…' : '登入' }}</Button>
    </form>
  </EntryScreen>
</template>
