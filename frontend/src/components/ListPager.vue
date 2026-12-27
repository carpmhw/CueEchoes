<script setup lang="ts">
import { Button } from '@/components/ui/button'
import { pageSizes } from '@/list'

/** 清單下方的換頁與每頁筆數。總數不超過最小的每頁筆數時不需要。 */
const { page, pages } = defineProps<{ label: string; total: number; page: number; pages: number }>()
const emit = defineEmits<{ turn: [number] }>()
const size = defineModel<typeof pageSizes[number]>('size', { required: true })

/** 到底時按鈕仍可聚焦，鍵盤使用者不會因為按鈕停用而失去位置。 */
function go(step: number) {
  if (page + step >= 1 && page + step <= pages) emit('turn', page + step)
}
</script>

<template>
  <nav v-if="total > pageSizes[0]" data-pager :aria-label="`${label}分頁`" class="my-4 flex flex-wrap items-center gap-x-4 gap-y-2">
    <Button variant="outline" size="sm" :aria-disabled="page === 1" @click="go(-1)">上一頁</Button>
    <span class="tabular-nums">第 {{ page }}／{{ pages }} 頁</span>
    <Button variant="outline" size="sm" :aria-disabled="page === pages" @click="go(1)">下一頁</Button>
    <label class="flex flex-wrap items-center gap-2">
      每頁
      <select v-model="size" name="size" class="min-h-9 rounded-md border border-input bg-card px-2 text-base text-foreground pointer-coarse:min-h-11">
        <option v-for="option in pageSizes" :key="option" :value="option">{{ option }}</option>
      </select>
    </label>
  </nav>
</template>
