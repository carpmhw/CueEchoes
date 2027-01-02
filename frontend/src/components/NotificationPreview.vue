<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Button } from '@/components/ui/button'
import { parseIcon } from '@/icon'
import { MarkdownBody } from '@/markdown'

/** 在瀏覽器內顯示輸入中的通知。不連到後台，也不代表可以發送；格式只套用到本文。 */
const props = defineProps<{ title: string; message: string; tags: string[]; markdown: boolean; icon: string }>()
const address = computed(() => parseIcon(props.icon))
/** 使用者要求載入的網址。圖片主機會知道有人連線，因此換址後要再按一次。 */
const shown = ref('')
const failed = ref(false)
watch(address, () => { shown.value = ''; failed.value = false }, { flush: 'sync' })

/** 載入或收起圖示，失敗後再按就是重試。 */
function toggle() {
  failed.value = false
  shown.value = shown.value ? '' : address.value!
}
/** 撤下壞掉的圖片，文字不受影響。換址前的圖片可能很久才回報失敗，已經不在畫面上時忽略。 */
function fail(event: Event) {
  if (!(event.target as Element).isConnected) return
  shown.value = ''
  failed.value = true
}
</script>

<template>
  <section class="min-w-0 space-y-2 rounded-md border bg-background p-3 wrap-anywhere">
    <h2 class="font-bold">本機預覽，手機通知樣式可能不同</h2>
    <p v-if="address" class="text-sm text-muted-foreground">按下「載入圖示」後，圖片主機會收到這台裝置的連線。</p>
    <div class="flex items-start gap-3 border-t pt-3">
      <p v-if="title" class="min-w-0 flex-1 font-bold">{{ title }}</p>
      <p v-else class="min-w-0 flex-1 text-muted-foreground">（沒有標題）</p>
      <div data-icon class="flex w-20 shrink-0 flex-col items-center gap-1 text-center text-sm">
        <img v-if="shown" referrerpolicy="no-referrer" :src="shown" alt="通知圖示" class="size-12 rounded-md object-contain" @error="fail">
        <span v-else class="grid min-h-12 w-full place-items-center rounded-md border border-dashed border-input p-1">{{ address ? '圖示未載入' : address === '' ? '無圖示' : '網址不合規' }}</span>
        <Button v-if="address" type="button" variant="outline" size="sm" class="h-auto w-full px-1 text-sm whitespace-normal" @click="toggle">{{ shown ? '收起圖示' : '載入圖示' }}</Button>
      </div>
    </div>
    <div v-if="markdown" data-body class="space-y-2"><MarkdownBody :source="message" /></div>
    <div v-else data-body class="whitespace-pre-wrap">{{ message }}</div>
    <p v-if="tags.length" class="text-sm">標籤：{{ tags.join('、') }}</p>
    <p role="status" class="text-sm">{{ failed ? '圖示無法載入。請確認網址不需要登入、仍然有效，而且是 PNG 或 JPEG。' : '' }}</p>
  </section>
</template>
