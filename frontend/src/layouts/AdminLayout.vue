<script setup lang="ts">
import { useEventListener, useMediaQuery } from '@vueuse/core'
import { DialogClose, DialogContent, DialogOverlay, DialogPortal, DialogRoot, DialogTitle } from 'reka-ui'
import { computed, nextTick, ref, watch } from 'vue'
import { onBeforeRouteUpdate, useRoute, useRouter } from 'vue-router'
import { Button } from '@/components/ui/button'
import DiscardDialog from '@/components/DiscardDialog.vue'
import EchoMark from '@/components/EchoMark.vue'
import NavigationLinks from '@/components/NavigationLinks.vue'
import WorkspaceSearch from '@/components/WorkspaceSearch.vue'
import { describeError } from '@/api'
import { session, signOut } from '@/session'
import { provideWorkspace } from '@/workspace'

const route = useRoute()
const router = useRouter()
const workspace = provideWorkspace()

/** 導覽的分組。名稱取自各頁的標題，兩處才不會不一致。 */
const sections = [
  { label: '', paths: ['/'] },
  { label: '資源', paths: ['/accounts', '/topics', '/tokens', '/templates', '/examples'] },
  { label: '診斷', paths: ['/permissions', '/test'] },
  { label: '管理', paths: ['/relay', '/audit', '/settings'] },
].map(({ paths, ...section }) => ({ ...section, pages: paths.map((path) => ({ path, label: router.resolve(path).meta.title! })) }))
/** 部署停用模板編輯時不列出入口，直接開啟網址仍可查看草稿。只有側欄、選單與搜尋帶上先前的條件；其他連結依自己寫明的條件開啟，不會被暫存的篩選藏起內容。 */
const groups = computed(() => sections.map((section) => ({ ...section, pages: section.pages.filter(({ path }) => path !== '/templates' || session.templatesEnabled).map((page) => ({ ...page, query: workspace.queries[page.path] })) })))
watch(() => route.fullPath, () => {
  if (route.path in workspace.queries) workspace.queries[route.path] = route.query
}, { immediate: true })

// 這時各頁都已同意離開，記下的位置才不會留給之後另一次進入。搜尋選取的帳號優先。
onBeforeRouteUpdate((to, from) => {
  if (from.name === 'tokens' && to.path === '/accounts') workspace.arrival ??= { path: '/accounts', name: from.params.username as string, searched: false }
})

const pages = computed(() => groups.value.flatMap((group) => group.pages.map(({ path, query, label }) => ({ label, to: { path, query } }))))
const parent = computed(() => route.meta.parent)
const problem = ref('')

const sidebarKey = 'sidebar'
const collapsed = ref(readCollapsed())

/** 讀出上次是否收合。儲存空間不可用時照常展開。 */
function readCollapsed() {
  try {
    return localStorage.getItem(sidebarKey) === 'collapsed'
  } catch {
    return false
  }
}

/** 切換側欄寬度，只記住這一個選擇。 */
function toggleSidebar() {
  collapsed.value = !collapsed.value
  try {
    if (collapsed.value) localStorage.setItem(sidebarKey, 'collapsed')
    else localStorage.removeItem(sidebarKey)
  } catch {
    // 不能儲存時仍套用到目前頁面，只是下次開啟不會記得。
  }
}

/** 手機選單。取消時由對話框把焦點還給原按鈕，切頁則由路由移到新頁標題。 */
const menu = ref(false)
const desktop = useMediaQuery('(width >= 48em)')

/** 跨過斷點後選單不再適用。焦點原本就在被隱藏的按鈕上時，改放在頁面標題；選單開啟時由下面的 returnFocus 處理。 */
watch(desktop, () => {
  if (!menu.value && document.activeElement?.checkVisibility() === false) document.querySelector('h1')?.focus()
  menu.value = false
}, { flush: 'post' })

/** 關閉後預設把焦點還給開啟前的元素；它已經隨斷點隱藏時改放在頁面標題，焦點才不會消失。 */
function returnFocus(event: Event) {
  if (!desktop.value) return
  event.preventDefault()
  document.querySelector('h1')?.focus()
}

/** 搜尋。快捷鍵不能打斷正在進行的輸入、組字或其他對話框，這時保留瀏覽器原本的行為。 */
const searching = ref(false)
const shortcut = /Mac|iPhone|iPad/.test(navigator.userAgent) ? '⌘ K' : 'Ctrl K'
useEventListener(window, 'keydown', (event) => {
  if (event.key.toLowerCase() !== 'k' || !(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey || event.isComposing) return
  if ((event.target as Element).closest?.('input:not([type=radio], [type=checkbox]), textarea, select') || document.querySelector('dialog[open], [role=dialog]')) return
  event.preventDefault()
  searching.value = true
})

// 登入狀態一結束就關閉，不等回到登入頁。換頁與詢問捨棄時也要關閉：前者可能來自瀏覽器的上一頁，後者會被它擋住而無法操作。
watch([() => session.authenticated, () => route.fullPath, () => workspace.answer], () => { menu.value = searching.value = false })

/** 回覆等待中的確認。先清空再回覆，之後的導覽才能重新詢問。 */
function answerDiscard(discard: boolean) {
  const { answer } = workspace
  workspace.answer = undefined
  answer?.(discard)
}

/** 開啟後直接輸入，不先停在關閉按鈕。 */
function focusQuery(event: Event) {
  event.preventDefault()
  ;(event.target as HTMLElement).querySelector('input')!.focus()
}

/** 登出後由路由帶回登入頁；失敗時工作階段仍有效，必須讓使用者知道，因此先關閉選單。 */
async function leave() {
  menu.value = false
  problem.value = ''
  try {
    await signOut()
  } catch (error) {
    problem.value = `尚未登出。${describeError(error)}`
  }
}
</script>

<template>
  <a href="#content" class="sr-only rounded-md bg-card px-4 py-2 focus:not-sr-only focus:absolute focus:top-2 focus:left-2 focus:z-10">跳到主要內容</a>
  <div class="shell" :class="{ collapsed }">
    <header class="flex flex-wrap items-center gap-x-4 gap-y-2 border-b bg-card px-4 py-3 md:sticky md:top-0 md:h-dvh md:flex-col md:flex-nowrap md:items-stretch md:gap-5 md:overflow-y-auto md:border-r md:border-b-0 md:pb-0" :class="collapsed ? 'md:px-2 md:pt-4' : 'md:px-5 md:pt-5'">
      <!-- 放大文字且字型較寬時，名稱會移到圖示下方，不會超出畫面。 -->
      <p class="flex flex-wrap items-center gap-x-2 text-lg font-bold" :class="{ 'md:justify-center': collapsed }">
        <EchoMark class="size-6 text-primary" />
        <span translate="no" :class="{ 'md:sr-only': collapsed }">CueEchoes</span>
      </p>
      <div class="ml-auto flex flex-wrap gap-2 md:ml-0 md:grid">
        <Button
          variant="outline" size="sm" aria-haspopup="dialog" :aria-expanded="searching" aria-keyshortcuts="Control+K Meta+K"
          :class="collapsed ? 'md:px-1 md:text-xs' : 'md:justify-between'" @click="searching = true"
        >
          搜尋<kbd aria-hidden="true" class="font-sans text-sm text-muted-foreground max-md:hidden" :class="{ hidden: collapsed }">{{ shortcut }}</kbd>
        </Button>
        <Button variant="outline" size="sm" class="md:hidden" aria-haspopup="dialog" :aria-expanded="menu" @click="menu = true">選單</Button>
      </div>
      <!-- 導覽放不下時只捲動導覽，收合與登出留在畫面內，也不會蓋住連結。內距留給焦點外框，捲動區才不會把它裁掉。 -->
      <NavigationLinks :groups="groups" :compact="collapsed" class="-m-1.5 min-h-24 flex-1 content-start overflow-y-auto overscroll-contain p-1.5 max-md:hidden" />
      <div class="grid shrink-0 gap-2 border-t bg-card py-3 max-md:hidden">
        <Button variant="outline" size="sm" :class="{ 'px-1 text-xs whitespace-normal': collapsed }" @click="toggleSidebar">{{ collapsed ? '展開導覽' : '收合導覽' }}</Button>
        <Button variant="outline" size="sm" :class="{ 'px-1 text-xs': collapsed }" @click="leave">登出</Button>
      </div>
    </header>
    <!-- 寬版頁面依這裡的寬度切換排法；上限在 1920px 螢幕扣除展開的側欄後剛好填滿。 -->
    <main id="content" tabindex="-1" class="w-full px-4 py-6 outline-none md:px-10 md:py-9" :class="route.meta.wide ? '@container max-w-[106rem]' : 'max-w-3xl'">
      <p v-if="problem" role="alert" class="mb-4 text-destructive">{{ problem }}</p>
      <nav v-if="parent" aria-label="麵包屑" class="mb-2">
        <ol class="trail flex flex-wrap items-center gap-x-2">
          <!-- 詳情頁的網址帶著清單當時的條件，回去時一併還原。 -->
          <li><RouterLink :to="{ path: parent, query: route.query }" class="text-primary underline underline-offset-4 pointer-coarse:inline-block pointer-coarse:py-2">{{ router.resolve(parent).meta.title }}</RouterLink></li>
          <li class="min-w-0"><span aria-current="page" class="font-bold wrap-anywhere" :translate="route.params.username ? 'no' : undefined">{{ route.params.username ?? route.meta.title }}</span></li>
        </ol>
      </nav>
      <!-- 換成另一個帳號或通知範例時重新建立頁面，不沿用前一份資料。 -->
      <RouterView :key="`${$route.path} ${$route.query.example ?? ''}`" />
    </main>
  </div>

  <DiscardDialog v-if="workspace.answer" @answer="answerDiscard" />

  <DialogRoot v-model:open="menu">
    <DialogPortal>
      <DialogOverlay class="fixed inset-0 z-20 bg-black/60" />
      <DialogContent :aria-describedby="undefined" @close-auto-focus="returnFocus" class="fixed inset-y-0 left-0 z-20 grid w-[min(20rem,100%)] content-start gap-5 overflow-y-auto overscroll-contain bg-card p-4 outline-none">
        <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
          <DialogTitle class="text-lg font-bold">選單</DialogTitle>
          <DialogClose as-child><Button variant="outline" size="sm">關閉</Button></DialogClose>
        </div>
        <NavigationLinks :groups="groups" @navigate="menu = false" />
        <Button variant="outline" size="sm" @click="leave">登出</Button>
      </DialogContent>
    </DialogPortal>
  </DialogRoot>

  <DialogRoot v-model:open="searching">
    <DialogPortal>
      <DialogOverlay class="fixed inset-0 z-20 bg-black/60" />
      <DialogContent
        :aria-describedby="undefined" class="fixed inset-x-0 top-[8dvh] z-20 mx-auto grid max-h-[84dvh] w-[min(36rem,calc(100%-2rem))] content-start gap-4 overflow-y-auto overscroll-contain rounded-md border bg-card p-4 outline-none"
        @open-auto-focus="focusQuery" @escape-key-down="$event.isComposing && $event.preventDefault()"
      >
        <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
          <DialogTitle class="text-lg font-bold">搜尋</DialogTitle>
          <DialogClose as-child><Button variant="outline" size="sm">關閉</Button></DialogClose>
        </div>
        <WorkspaceSearch :pages="pages" @close="searching = false" />
      </DialogContent>
    </DialogPortal>
  </DialogRoot>
</template>

<style scoped>
.shell {
  display: grid;
  min-block-size: 100dvh;
  /* 內容再寬也不撐開整頁，放大文字時才不會連標題列一起超出畫面。 */
  grid-template: auto 1fr / minmax(0, 1fr);
}

/* 分隔符號只供辨識層級，空的替代文字讓螢幕閱讀器略過。 */
.trail > li + li {
  display: flex;
  gap: 0.5rem;
}

.trail > li + li::before {
  content: "›" / "";
  color: var(--muted-foreground);
}

/* 斷點用 em，放大文字時會提早改回單欄。 */
@media (width >= 48em) {
  .shell {
    grid-template: 1fr / 14rem minmax(0, 1fr);
  }

  .shell.collapsed {
    grid-template-columns: 6rem minmax(0, 1fr);
  }
}
</style>
