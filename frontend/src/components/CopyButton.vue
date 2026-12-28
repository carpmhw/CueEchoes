<script setup lang="ts">
import { ref } from 'vue'

/** 複製一段識別文字。瀏覽器拒絕，或不是以 HTTPS 開啟而沒有剪貼簿功能時，改為提供可手動選取的文字。 */
const { text, label } = defineProps<{ text: string; label: string }>()
const state = ref<'' | 'copied' | 'refused'>('')

/** 先清除上一次的說明，再次複製時螢幕閱讀器才會重新讀出結果。 */
async function copy() {
  state.value = ''
  try {
    await navigator.clipboard.writeText(text)
    state.value = 'copied'
  } catch {
    state.value = 'refused'
  }
}
</script>

<template>
  <span data-copy class="inline-flex max-w-full flex-wrap items-center gap-x-2">
    <button type="button" :aria-label="`複製${label} ${text}`" class="text-primary underline underline-offset-4 pointer-coarse:min-h-11" @click="copy">複製</button>
    <span role="status" class="min-w-0 wrap-anywhere"><template v-if="state === 'copied'">已複製</template><template v-else-if="state === 'refused'">瀏覽器不允許複製，請手動選取：<span class="font-mono select-all" translate="no">{{ text }}</span></template></span>
  </span>
</template>
