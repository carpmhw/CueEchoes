<script setup lang="ts">
import { useId } from 'vue'
import { useRoute, type LocationQueryRaw } from 'vue-router'

/** 側欄與手機選單共用的導覽清單。compact 時文字縮小並移到圖示下方，名稱一直看得見，不靠滑鼠提示。 */
const { groups } = defineProps<{ groups: { label: string; pages: { path: string; label: string; query?: LocationQueryRaw }[] }[]; compact?: boolean }>()
defineEmits<{ navigate: [] }>()
const route = useRoute()
/** 側欄與選單可能同時存在，標題的識別碼要分開。 */
const id = useId()

/** 線條圖示，旁邊一律有文字，因此對輔助技術隱藏。 */
const icons: Record<string, string> = {
  '/': 'M4 11.5 12 5l8 6.5V20h-5.5v-5h-5v5H4z',
  '/accounts': 'M12 11.5a3.75 3.75 0 1 0 0-7.5 3.75 3.75 0 0 0 0 7.5ZM4.5 20c.5-3.5 3.5-5.5 7.5-5.5s7 2 7.5 5.5',
  '/topics': 'M9.5 4 7.5 20M16.5 4l-2 16M4.5 9h16M3.5 15h16',
  '/tokens': 'M8 16.5a4.5 4.5 0 1 0 0-9 4.5 4.5 0 0 0 0 9ZM12.5 12H21v3.5M17 12v2.5',
  '/templates': 'M5 4h14v16H5zM8.5 8.5h7M10 12.5 8.5 14l1.5 1.5M14 12.5l1.5 1.5-1.5 1.5',
  '/examples': 'M4 5.5h6.5V12H4zM13.5 5.5H20M13.5 9H18M4 15.5h16M4 19h11',
  '/permissions': 'M12 3.5 5 6v5.5c0 4.5 3 7.5 7 9 4-1.5 7-4.5 7-9V6zM9 12l2.25 2.25L15.25 10',
  '/test': 'M20.5 4 3.5 10.5l7 3 3 7zM10.5 13.5 20.5 4',
  '/relay': 'M4 12h11M11 7.5 15.5 12 11 16.5M20 5v14',
  '/audit': 'M6 3.5h12v17H6zM9 8h6M9 12h6M9 16h3.5',
  '/settings': 'M4 7.5h8.5M17.5 7.5H20M4 16.5h2.5M11.5 16.5H20M15 10a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5ZM9 19a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5Z',
}

/** 子頁不在導覽內，改標示它所屬的入口，否則看不出目前在哪一區。 */
const current = (path: string) => route.path === path ? 'page' : route.meta.parent === path ? 'true' : undefined
</script>

<template>
  <nav aria-label="主要功能" class="grid" :class="compact ? 'gap-2' : 'gap-4'">
    <div v-for="(group, index) in groups" :key="group.label">
      <p v-if="group.label" :id="`${id}-${index}`" :class="compact ? 'sr-only' : 'px-3 text-sm text-muted-foreground'">{{ group.label }}</p>
      <ul class="grid gap-0.5" :class="{ 'border-t pt-2': compact && group.label }" :aria-labelledby="group.label ? `${id}-${index}` : undefined">
        <li v-for="page in group.pages" :key="page.path">
          <RouterLink
            :to="{ path: page.path, query: page.query }" :aria-current="current(page.path)"
            class="flex min-h-10 items-center rounded-md hover:bg-accent hover:text-accent-foreground aria-[current]:bg-accent aria-[current]:font-bold aria-[current]:text-accent-foreground pointer-coarse:min-h-11"
            :class="compact ? 'flex-col justify-center gap-0.5 px-1 py-1.5 text-center text-xs break-keep wrap-anywhere' : 'gap-2.5 px-3'"
            @click="$emit('navigate')"
          >
            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" class="size-5 shrink-0"><path :d="icons[page.path]" /></svg>
            {{ page.label }}
          </RouterLink>
        </li>
      </ul>
    </div>
  </nav>
</template>
