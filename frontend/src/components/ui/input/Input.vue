<script setup lang="ts">
import type { HTMLAttributes } from "vue"
import { useVModel } from "@vueuse/core"
import { cn } from "cn"

const props = defineProps<{
  defaultValue?: string | number
  modelValue?: string | number
  class?: HTMLAttributes["class"]
}>()

const emits = defineEmits<{
  (e: "update:modelValue", payload: string | number): void
}>()

const modelValue = useVModel(props, "modelValue", emits, {
  passive: true,
  defaultValue: props.defaultValue,
})
</script>

<template>
  <input
    v-model="modelValue"
    data-slot="input"
    :class="cn(
      'bg-card placeholder:text-muted-foreground border-input min-h-10 w-full min-w-0 rounded-md border px-3 py-1.5 text-base disabled:cursor-not-allowed disabled:opacity-60 aria-invalid:border-destructive pointer-coarse:min-h-11',
      props.class,
    )"
  >
</template>
