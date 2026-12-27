<script setup lang="ts">
import { onMounted, ref, useTemplateRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import EchoMark from '@/components/EchoMark.vue'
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
  <main class="login" :data-pending="pending">
    <svg class="echo" viewBox="-400 -400 800 800" fill="none" stroke="currentColor" aria-hidden="true">
      <circle r="52" stroke-width="14" />
      <circle r="92" stroke-width="11" />
      <circle r="142" stroke-width="8.5" />
      <circle r="204" stroke-width="6.5" />
      <circle r="281" stroke-width="5" />
      <circle r="376" stroke-width="3.5" />
    </svg>

    <div class="panel">
      <p class="flex items-center gap-2 text-lg font-bold text-primary">
        <EchoMark class="size-7" />
        <span translate="no">CueEchoes</span>
      </p>
      <h1 class="text-3xl font-bold">登入通知管理</h1>
      <p v-if="session.passwordChanged" role="status">密碼已更換，所有裝置已登出。請用新密碼登入。</p>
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
    </div>
  </main>
</template>

<style scoped>
.login {
  position: relative;
  display: grid;
  min-block-size: 100dvh;
  align-items: start;
  overflow: clip;
  padding: clamp(2.5rem, 14dvh, 8rem) 1.5rem 2rem;
}

.panel {
  position: relative;
  display: grid;
  inline-size: 100%;
  max-inline-size: 22rem;
  gap: 1.25rem;
}

/* 訊號來源在右側畫面外緣，回聲越遠越細、越淡；只當背景，不影響表單的對比。 */
.echo {
  position: absolute;
  inset-block-end: -11rem;
  inset-inline-end: -11rem;
  inline-size: 30rem;
  color: var(--primary);
  pointer-events: none;
}

.echo circle {
  opacity: calc(0.9 - var(--step) * 0.15);
}

.echo circle:nth-child(1) { --step: 0; }
.echo circle:nth-child(2) { --step: 1; }
.echo circle:nth-child(3) { --step: 2; }
.echo circle:nth-child(4) { --step: 3; }
.echo circle:nth-child(5) { --step: 4; }
.echo circle:nth-child(6) { --step: 5; }

@media (width >= 56em) {
  .login {
    align-items: center;
    padding-block: 2rem;
    padding-inline-start: max(4rem, 14vw);
  }

  .echo {
    inset-block: 50% auto;
    inset-inline-end: -14rem;
    inline-size: min(58rem, 74vw);
    translate: 0 -50%;
  }
}

/* 只在等待驗證時擴散，代表請求正在進行。 */
@media (prefers-reduced-motion: no-preference) {
  .login[data-pending="true"] .echo circle {
    animation: echo 1.2s calc(var(--step) * 0.12s) ease-out infinite;
  }
}

@keyframes echo {
  40% {
    scale: 1.06;
    opacity: 1;
  }
}
</style>
