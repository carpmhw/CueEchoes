<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { Button } from '@/components/ui/button'
import { describeError } from './api'
import { refreshSession, session } from './session'

const problem = ref('')

/** 確認登入狀態。連不上時留在這裡，不誤導使用者重新登入。 */
async function load() {
  problem.value = ''
  try {
    await refreshSession()
  } catch (error) {
    problem.value = describeError(error)
  }
}

onMounted(load)
</script>

<template>
  <RouterView v-if="session.loaded" />
  <main v-else-if="problem" class="mx-auto grid min-h-dvh max-w-md content-center justify-items-start gap-4 p-6">
    <h1 class="text-2xl font-bold">連不上管理後台</h1>
    <p role="alert">{{ problem }}</p>
    <p class="text-muted-foreground">各服務仍會直接向 ntfy 發送通知，不受影響。</p>
    <Button @click="load">重新連線</Button>
  </main>
  <p v-else role="status" class="p-6 text-muted-foreground">正在連線…</p>
</template>
