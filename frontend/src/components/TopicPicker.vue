<script setup lang="ts">
import { computed, nextTick, ref, useTemplateRef } from 'vue'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import type { TopicNote } from '@/ntfy'
import { request } from '@/session'

/**
 * 新增規則時的主題名稱欄位，可直接輸入，也可從本機登錄選入名稱；選入不代表權限。
 * ruled 是帳號已有專屬規則的主題，不列為選項。每次開啟都重讀登錄，讀不到時就是一般的輸入欄。
 */
const { ruled } = defineProps<{ ruled: string[] }>()
const name = defineModel<string>({ required: true })

const { data: topics, problem } = useFetched(() => request<TopicNote[]>('GET', '/api/topics'))
const free = computed(() => (topics.value ?? []).filter((topic) => !ruled.includes(topic.name)).sort((a, b) => a.name < b.name ? -1 : 1))
const skipped = computed(() => (topics.value?.length ?? 0) - free.value.length)

const box = useTemplateRef('box')
const opened = ref(false)
/** 只有輸入文字後才篩選；主動展開時列出全部，已填名稱也能改選別的。 */
const searching = ref(false)
const found = computed(() => {
  const keyword = name.value.trim().toLowerCase()
  return free.value.filter((topic) => [topic.name, topic.description].some((text) => text.toLowerCase().includes(keyword)))
})
const options = computed(() => searching.value ? found.value : free.value)
const expanded = computed(() => opened.value && options.value.length > 0)
/** 以名稱記住目前選項，登錄晚到或重新篩選都不會改指別的主題。 */
const chosen = ref('')
const activeId = computed(() => {
  const index = options.value.findIndex((topic) => topic.name === chosen.value)
  return expanded.value && index >= 0 ? `change-topic-option-${index}` : undefined
})

/** 對目前名稱的說明。清單展開時會蓋住這一行，因此選項以外的狀況都寫在這裡。 */
const note = computed(() => {
  if (problem.value) return `目前無法列出已登錄的主題，請直接輸入名稱。原因：${problem.value}`
  if (!topics.value) return ''
  if (!topics.value.length) return '還沒有登錄任何主題，請直接輸入名稱。'
  const exact = topics.value.find((topic) => topic.name === name.value)
  if (exact) return `用途：${exact.description}`
  const similar = topics.value.find((topic) => topic.name.toLowerCase() === name.value.toLowerCase())
  if (similar) return `已登錄的是「${similar.name}」，大小寫不同會視為另一個主題。`
  if (name.value && !found.value.length) return /^[-_A-Za-z0-9]+$/.test(name.value) ? '沒有符合的登錄，仍可使用輸入的名稱。' : '沒有符合的登錄。'
  return free.value.length ? '' : '已登錄的主題都有規則了，仍可輸入其他名稱。'
})

/** 展開或收起，並清除上次停留的選項。 */
function show(open: boolean, filter = false) {
  opened.value = open
  searching.value = filter
  chosen.value = ''
}

/** 以按鈕展開或收起，焦點留在輸入欄才能接著用鍵盤選擇。 */
function toggle() {
  show(!expanded.value)
  box.value!.querySelector('input')!.focus()
}

/** 帶入名稱，之後仍可修改。 */
function choose(topic: string) {
  name.value = topic
  show(false)
}

/** 移動選取並捲到看得見的位置，到底後回到另一端。 */
async function move(step: 1 | -1) {
  if (!expanded.value) show(true)
  if (!options.value.length) return
  const index = options.value.findIndex((topic) => topic.name === chosen.value)
  chosen.value = options.value.at(index < 0 && step < 0 ? -1 : (index + step) % options.value.length)!.name
  await nextTick()
  document.getElementById(activeId.value!)?.scrollIntoView?.({ block: 'nearest' })
}

/**
 * 組字中的按鍵屬於輸入法；Safari 在組字結束後才送出 Enter，只能從 keyCode 229 辨認。
 * 清單展開時攔下 Esc 只收起清單，否則瀏覽器會要求關閉整個對話框。沒有選項時的 Enter 仍會送出表單。
 */
function handleKey(event: KeyboardEvent) {
  if (event.isComposing || event.keyCode === 229) return
  if (event.key === 'ArrowDown') void move(1)
  else if (event.key === 'ArrowUp') void move(-1)
  else if (event.key === 'Enter' && activeId.value) choose(chosen.value)
  else if (event.key === 'Escape' && expanded.value) show(false)
  else return
  event.preventDefault()
}
</script>

<template>
  <div class="grid gap-1.5">
    <Label for="change-topic">主題名稱</Label>
    <p id="change-topic-help" class="text-muted-foreground">
      可從已登錄的主題選擇，或輸入單一主題的名稱：英文字母、數字、- 與 _，不含萬用字元 *。<template v-if="skipped">{{ skipped }} 個已有規則的主題不列出。</template>
    </p>
    <div ref="box" class="relative">
      <Input
        id="change-topic" v-model="name" name="topic" required maxlength="64" pattern="[\-_A-Za-z0-9]+" class="pr-12 font-mono" autofocus
        autocomplete="off" autocapitalize="off" spellcheck="false" aria-describedby="change-topic-help change-topic-note"
        role="combobox" aria-autocomplete="list" :aria-expanded="expanded" :aria-controls="expanded ? 'change-topic-options' : undefined" :aria-activedescendant="activeId"
        @input="show(true, true)" @click="expanded || show(true)" @blur="show(false)" @keydown="handleKey"
      />
      <!-- 鍵盤以方向鍵展開，這個按鈕不另佔一個焦點。 -->
      <button
        v-if="free.length" type="button" tabindex="-1" aria-label="列出已登錄的主題" class="absolute inset-y-0 right-0 grid w-11 place-items-center text-muted-foreground"
        @mousedown.prevent @click="toggle"
      >
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" class="size-4" :class="{ 'rotate-180': expanded }"><path d="m3 6 5 5 5-5" /></svg>
      </button>
      <!-- 按下時不讓輸入欄失去焦點，清單才不會在選到之前先收起。 -->
      <div
        v-if="expanded" id="change-topic-options" role="listbox" aria-label="已登錄的主題" @mousedown.prevent
        class="absolute inset-x-0 top-full z-10 mt-1 max-h-[min(14rem,40dvh)] overflow-y-auto overscroll-contain rounded-md border border-input bg-card p-1 shadow-lg"
      >
        <div
          v-for="(topic, index) in options" :id="`change-topic-option-${index}`" :key="topic.name" role="option" :aria-selected="topic.name === chosen"
          class="cursor-pointer rounded-sm px-2.5 py-1.5 wrap-anywhere hover:bg-accent hover:text-accent-foreground aria-selected:bg-accent aria-selected:text-accent-foreground aria-selected:outline-2 aria-selected:-outline-offset-2 aria-selected:outline-ring"
          @click="choose(topic.name)"
        >
          <p class="font-mono font-bold" translate="no">{{ topic.name }}</p>
          <p class="text-muted-foreground">{{ topic.description }}</p>
        </div>
      </div>
    </div>
    <p id="change-topic-note" role="status" class="wrap-anywhere">{{ note }}</p>
  </div>
</template>
