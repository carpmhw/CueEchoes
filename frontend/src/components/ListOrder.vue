<script setup lang="ts">
import { Label } from '@/components/ui/label'
import type { Conditions } from '@/list'

/** 名稱排序方向。 */
defineProps<{ id: string }>()
const order = defineModel<Conditions['order']>({ required: true })
</script>

<template>
  <div class="grid gap-1.5">
    <Label :for="id">排序</Label>
    <select :id="id" v-model="order" name="order" class="min-h-10 rounded-md border border-input bg-card px-3 text-base text-foreground pointer-coarse:min-h-11">
      <option value="ascending">名稱 A 到 Z</option>
      <option value="descending">名稱 Z 到 A</option>
    </select>
  </div>
</template>
