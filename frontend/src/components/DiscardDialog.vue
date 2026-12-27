<script setup lang="ts">
import { onMounted, onUnmounted, useTemplateRef } from 'vue'
import { Button } from '@/components/ui/button'

/** 離開尚未送出的編輯前的確認。用原生對話框才能疊在其他表單對話框之上，關閉後焦點也會回到原處。 */
const emit = defineEmits<{ answer: [discard: boolean] }>()
const dialog = useTemplateRef('dialog')
let discard = false

onMounted(() => dialog.value!.showModal())
// 登出或工作階段失效會直接移除畫面，這時視為不捨棄，讓等待中的導覽結束。
onUnmounted(() => emit('answer', false))

/** 明確選擇捨棄；其他關閉方式（包含 Esc）都視為繼續編輯。 */
function confirm() {
  discard = true
  dialog.value!.close()
}
</script>

<template>
  <dialog
    ref="dialog" aria-labelledby="discard-heading" aria-describedby="discard-help" @close="$emit('answer', discard)"
    class="m-auto w-[min(28rem,calc(100%-2rem))] overflow-y-auto overscroll-contain rounded-md border bg-card p-5 text-foreground backdrop:overflow-hidden backdrop:overscroll-contain backdrop:bg-black/60"
  >
    <h2 id="discard-heading" class="text-xl font-bold">捨棄表單裡的修改？</h2>
    <p id="discard-help" class="my-3">離開後，表單裡的修改不會保留，也無法復原。</p>
    <div class="flex flex-wrap gap-2 *:max-w-full *:whitespace-normal">
      <Button type="button" variant="outline" autofocus @click="dialog!.close()">繼續編輯</Button>
      <Button type="button" variant="destructive" @click="confirm">捨棄修改</Button>
    </div>
  </dialog>
</template>
