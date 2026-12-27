<script setup lang="ts">
import { ref } from 'vue'
import { Button } from '@/components/ui/button'
import EchoMark from '@/components/EchoMark.vue'
import { describeError } from '@/api'
import { signOut } from '@/session'

const links = [
  { to: '/', label: '總覽' },
  { to: '/accounts', label: '帳號' },
  { to: '/tokens', label: 'Token' },
  { to: '/topics', label: '主題與規則' },
  { to: '/permissions', label: '權限檢查' },
  { to: '/test', label: '測試通知' },
  { to: '/audit', label: '操作紀錄' },
  { to: '/settings', label: '設定' },
]
const problem = ref('')

/** 登出後由路由帶回登入頁；失敗時工作階段仍有效，必須讓使用者知道。 */
async function leave() {
  problem.value = ''
  try {
    await signOut()
  } catch (error) {
    problem.value = `尚未登出。${describeError(error)}`
  }
}
</script>

<template>
  <a href="#content" class="sr-only rounded-md bg-card px-4 py-2 focus:not-sr-only focus:absolute focus:top-2 focus:left-2 focus:z-10">跳到主要內容</a>
  <div class="shell">
    <header class="flex flex-wrap items-center gap-x-4 gap-y-2 border-b bg-card px-4 py-3 md:sticky md:top-0 md:h-dvh md:flex-col md:flex-nowrap md:items-stretch md:gap-6 md:scroll-pb-20 md:overflow-y-auto md:border-r md:border-b-0 md:p-5">
      <!-- 放大文字且字型較寬時，名稱會移到圖示下方，不會超出畫面。 -->
      <p class="flex flex-wrap items-center gap-x-2 text-lg font-bold">
        <EchoMark class="size-6 text-primary" />
        <span translate="no">CueEchoes</span>
      </p>
      <nav aria-label="主要功能" class="order-last w-full md:order-none">
        <ul class="flex flex-wrap gap-1 md:flex-col">
          <li v-for="link in links" :key="link.to">
            <RouterLink
              :to="link.to"
              class="flex min-h-10 items-center rounded-md px-3 hover:bg-accent hover:text-accent-foreground aria-[current=page]:bg-accent aria-[current=page]:font-bold aria-[current=page]:text-accent-foreground pointer-coarse:min-h-11"
            >
              {{ link.label }}
            </RouterLink>
          </li>
        </ul>
      </nav>
      <!-- 導覽放不下時由導覽捲動，登出仍固定在畫面內。 -->
      <Button variant="outline" size="sm" class="ml-auto md:sticky md:bottom-0 md:mt-auto md:ml-0" @click="leave">登出</Button>
    </header>
    <main id="content" tabindex="-1" class="w-full max-w-3xl px-4 py-6 outline-none md:px-10 md:py-9">
      <p v-if="problem" role="alert" class="mb-4 text-destructive">{{ problem }}</p>
      <!-- 換成另一個帳號時重新建立頁面，不沿用前一個帳號的資料。 -->
      <RouterView :key="$route.path" />
    </main>
  </div>
</template>

<style scoped>
.shell {
  display: grid;
  min-block-size: 100dvh;
  grid-template-rows: auto 1fr;
}

/* 斷點用 em，放大文字時會提早改回單欄。 */
@media (width >= 48em) {
  .shell {
    grid-template: 1fr / 14rem 1fr;
  }
}
</style>
