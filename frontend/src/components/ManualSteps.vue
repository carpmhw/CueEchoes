<script setup lang="ts">
import { manuals, manualVersion } from '@/manuals'

/** 後台做不到時，在 ntfy 主機上執行的步驟。anchor 沒有對應內容時不顯示。 */
defineProps<{ anchor: string | null }>()
</script>

<template>
  <details v-if="anchor && manuals[anchor]">
    <summary class="w-fit cursor-pointer text-primary underline underline-offset-4 pointer-coarse:py-2">改用指令操作（ntfy {{ manualVersion }}）</summary>
    <p class="mt-2">在執行 ntfy 的主機上操作，後台不會執行這些指令。</p>
    <pre class="my-2 rounded-md border bg-card p-3 text-sm whitespace-pre-wrap wrap-anywhere" translate="no"><code>{{ manuals[anchor]!.commands }}</code></pre>
    <p>{{ manuals[anchor]!.note }}</p>
  </details>
</template>
