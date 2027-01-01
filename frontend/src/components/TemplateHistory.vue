<script setup lang="ts">
import { nextTick, onUnmounted, ref, shallowRef, useTemplateRef } from 'vue'
import { describeError } from '@/api'
import TemplateDiff from '@/components/TemplateDiff.vue'
import { Button } from '@/components/ui/button'
import { useFetched } from '@/fetched'
import { request } from '@/session'
import { describeTest, templatesPath, type TemplateRevision } from '@/templates'
import { useTime } from '@/workspace'

/**
 * 一份草稿的修訂，由新到舊。原文在比對時才個別讀取。父層在修訂改變後會重新建立這個元件，
 * 因此不必處理清單過期；離開後晚到的原文直接捨棄。
 */
const { id, revision, yaml, readonly } = defineProps<{ id: string; revision: number; yaml: string; readonly: boolean; busy: boolean }>()
defineEmits<{ restore: [from: number]; export: [revision: TemplateRevision] }>()
const showTime = useTime()
const { data, problem, pending } = useFetched(() => request<TemplateRevision[]>('GET', `${templatesPath}/${id}/revisions`))
const compared = shallowRef<TemplateRevision>()
const failure = ref('')
const heading = useTemplateRef('heading')
let latest = 0
onUnmounted(() => { latest = -1 })

/** 讀取修訂原文並移到比對結果。連續選擇時只採用最後一次。 */
async function compare(number: number) {
  const turn = ++latest
  failure.value = ''
  compared.value = undefined
  try {
    const result = await request<TemplateRevision>('GET', `${templatesPath}/${id}/revisions/${number}`)
    if (turn !== latest) return
    compared.value = result
    await nextTick()
    heading.value?.focus()
  } catch (error) {
    if (turn === latest) failure.value = describeError(error)
  }
}
</script>

<template>
  <div id="template-history" class="grid min-w-0 grid-cols-1 gap-3">
    <p role="status" :class="{ 'sr-only': !pending }">{{ pending ? '正在讀取版本紀錄…' : '' }}</p>
    <p v-if="problem || failure" role="alert" class="text-destructive">{{ problem || failure }}</p>
    <ul v-if="data">
      <li v-for="item in data" :key="item.number" class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-t py-2 last:border-b">
        <div class="min-w-0 wrap-anywhere">
          <p class="tabular-nums"><strong>修訂 {{ item.number }}</strong>{{ item.number === revision ? '（目前）' : '' }} <span class="font-mono" translate="no">{{ item.name }}</span></p>
          <p class="text-muted-foreground tabular-nums">{{ showTime(item.createdAt) }}{{ item.restoredFrom ? `，由修訂 ${item.restoredFrom} 回復` : '' }}</p>
          <p v-if="item.testedAt" class="tabular-nums">{{ showTime(item.testedAt) }} 以 <span class="font-mono" translate="no">{{ item.testedName }}</span> {{ describeTest(item.testOutcome, item.testReceived) }}</p>
        </div>
        <div class="flex flex-wrap gap-2">
          <Button type="button" size="sm" variant="outline" @click="compare(item.number)">比對修訂 {{ item.number }}</Button>
          <Button v-if="item.number !== revision" type="button" size="sm" variant="outline" :aria-disabled="busy" @click="$emit('export', item)">匯出修訂 {{ item.number }}</Button>
          <Button v-if="item.number !== revision && !readonly" type="button" size="sm" variant="outline" :aria-disabled="busy" @click="$emit('restore', item.number)">回復修訂 {{ item.number }}</Button>
        </div>
      </li>
    </ul>
    <section v-if="compared" aria-labelledby="template-compare" class="grid min-w-0 grid-cols-1 gap-2">
      <h4 id="template-compare" ref="heading" tabindex="-1" class="w-fit font-bold tabular-nums">修訂 {{ compared.number }} 的差異</h4>
      <p v-if="compared.displayName || compared.description" class="wrap-anywhere">當時的顯示名稱與說明：{{ compared.displayName || '未填寫' }}／{{ compared.description || '未填寫' }}</p>
      <TemplateDiff :before="compared.yaml" :after="yaml" :label="`從修訂 ${compared.number} 到目前編輯區`" />
    </section>
  </div>
</template>
