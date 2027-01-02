<script setup lang="ts">
import { nextTick, shallowRef } from 'vue'
import ExampleCard from '@/components/ExampleCard.vue'
import { Button } from '@/components/ui/button'
import { examples, nameOf, sources, type NotificationExample } from '@/examples'

/** 各來源的合成範例。資料隨前端打包，這一頁不呼叫後台，也不會發送通知。 */
const opened = shallowRef<NotificationExample>()
/** 反例排在最後，不夾在有效的狀態之間。 */
const isRejected = ({ expected }: NotificationExample) => Boolean(expected.rejectBeforePublish)
const groups = Object.entries(sources)
  .map(([source, info]) => ({ source, ...info, items: examples.filter((item) => item.source === source).sort((a, b) => Number(isRejected(a)) - Number(isRejected(b))) }))
  .filter(({ items }) => items.length)

/** 關閉範例，把焦點還給開啟它的按鈕。 */
async function close() {
  const { id } = opened.value!
  opened.value = undefined
  await nextTick()
  document.querySelector<HTMLElement>(`main [data-open="${id}"]`)?.focus()
}
</script>

<template>
  <h1 tabindex="-1" class="mb-4 text-2xl font-bold">通知範例</h1>
  <p class="mb-5 max-w-[43rem]">各來源的合成事件，用來核對欄位、模板與預期結果。載入、複製與下載都不會發送通知。正式服務直接向 ntfy 發送，不經過 CueEchoes；只有 Cloudflare 例外，它經由 Webhook 轉送。</p>
  <p v-if="!groups.length" class="text-muted-foreground">目前沒有範例。</p>
  <div class="grid min-w-0 grid-cols-1 items-start gap-6" :class="opened ? '@min-[58rem]:grid-cols-[minmax(0,22rem)_minmax(0,1fr)]' : 'max-w-3xl'">
    <div class="grid min-w-0 grid-cols-1 gap-5">
      <section v-for="group in groups" :key="group.source" :aria-labelledby="`source-${group.source}`" class="min-w-0 border-t pt-3">
        <h2 :id="`source-${group.source}`" class="text-lg font-bold">{{ group.name }}</h2>
        <p class="mb-2 text-muted-foreground wrap-anywhere">發送者：{{ group.sender }}</p>
        <ul class="flex flex-wrap gap-2">
          <li v-for="item in group.items" :key="item.id" class="max-w-full">
            <Button type="button" variant="outline" size="sm" class="h-auto max-w-full whitespace-normal wrap-anywhere aria-[current]:border-primary aria-[current]:font-bold" :data-open="item.id" :aria-label="`載入 ${nameOf(item)}`" :aria-current="opened?.id === item.id || undefined" @click="opened = item">{{ item.label }}</Button>
          </li>
        </ul>
      </section>
    </div>
    <ExampleCard v-if="opened" :key="opened.id" :example="opened" @close="close" />
  </div>
</template>
