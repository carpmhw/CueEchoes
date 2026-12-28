import { until, useEventListener, useIntervalFn, useNow } from '@vueuse/core'
import { onBeforeRouteLeave, onBeforeRouteUpdate, useRouter, type LocationQuery, type RouteLocationNormalized } from 'vue-router'
import { inject, nextTick, onMounted, onUnmounted, provide, reactive, ref, watch, type InjectionKey, type Ref } from 'vue'
import { createConditions } from './list'
import { formatElapsed, formatTime } from './ntfy'
import { session } from './session'

/** 切頁後要接著定位的項目。只存在記憶體，名稱不會進入網址或瀏覽紀錄。 */
interface Arrival {
  path: '/accounts' | '/topics'
  name: string
  /** 使用者在搜尋中選取。false 代表從子頁返回，這時只還原位置，不改動條件。 */
  searched: boolean
}

/** 建立一次登入期間的工作狀態。 */
const createWorkspace = () => reactive({
  arrival: undefined as Arrival | undefined,
  accounts: { ...createConditions(), role: '' },
  topics: { ...createConditions(), environment: '', serviceName: '' },
  /** 以網址表示條件的頁面，記住最後一次的查詢字串。只保留條件，內容一律重新讀取。 */
  queries: { '/tokens': {}, '/audit': {} } as Record<string, LocationQuery>,
  /** 等待使用者決定是否捨棄編輯；有值時由版面顯示確認。 */
  answer: undefined as ((discard: boolean) => void) | undefined,
  /** 時間以相對或完整的方式顯示，所有頁面一致。 */
  relative: false,
  /** 只更新畫面上的相對時間，不向後台查詢，否則會一直延長工作階段。 */
  now: useNow({ scheduler: (update) => useIntervalFn(update, 30_000) }),
})
type Workspace = ReturnType<typeof createWorkspace>

const key: InjectionKey<Workspace> = Symbol('workspace')

/** 由登入後的版面建立，登出、逾時或改密離開版面時一起消失，下一次登入不會沿用。 */
export function provideWorkspace() {
  const workspace = createWorkspace()
  provide(key, workspace)
  return workspace
}

/** 登入後的頁面與元件共用同一份狀態。 */
export const useWorkspace = () => inject(key)!

/** 依目前的選擇顯示時間。相對時間會自行前進，不要放在會自動朗讀的區域。 */
export function useTime() {
  const workspace = useWorkspace()
  return (time: string) => workspace.relative ? formatElapsed(time, workspace.now.getTime()) : formatTime(time)
}

/**
 * 進入清單後移到指定的項目。一律等這次讀取完成才尋找，並以完整名稱比對，
 * 找不到時停在標題，不改選名稱相近的項目；從搜尋進入時另外說明原因。
 */
export function useArrival(path: Arrival['path'], { pending, reload, clear, reveal, isCurrent }: {
  pending: Ref<boolean>
  reload: () => Promise<void>
  /** 清除會把項目藏起來的篩選條件。 */
  clear: () => void
  /** 翻到項目所在的頁。 */
  reveal: (name: string) => void
  /** 這次讀到的是不是現況；不是就不能說項目已經移除。 */
  isCurrent: () => boolean
}) {
  const workspace = useWorkspace()
  const notice = ref('')
  let mounted = true

  /** 取出要定位的項目，等讀取完成後移動焦點。 */
  async function settle() {
    const { arrival } = workspace
    if (arrival?.path !== path) return
    workspace.arrival = undefined
    notice.value = ''
    if (arrival.searched) clear()
    await until(pending).toBe(false)
    reveal(arrival.name)
    await nextTick()
    if (!mounted) return
    // 返回後使用者可能已經開始操作，不搶走焦點。
    if (!arrival.searched && ![document.body, document.querySelector('h1')].includes(document.activeElement as HTMLElement)) return
    const row = [...document.querySelectorAll<HTMLElement>('main [data-name]')].find((element) => element.dataset.name === arrival.name)
    if (!row) {
      if (!arrival.searched) return
      notice.value = isCurrent() ? `「${arrival.name}」已不在清單中，可能已移除或改名。` : `沒有讀到最新的清單，無法確認「${arrival.name}」是否還在。`
      document.querySelector('h1')?.focus()
      return
    }
    const details = row.closest('details')
    if (details) details.open = true
    row.focus()
  }

  // 剛進入頁面時清單正在讀取；已經在同一頁時要重新讀取，才不會以舊清單判斷。
  onMounted(settle)
  // 說明只對當次讀到的清單成立，重新整理後要重新判斷。
  watch(pending, (reading) => { if (reading) notice.value = '' })
  watch(() => workspace.arrival, (arrival) => {
    if (arrival?.path !== path) return
    void reload()
    void settle()
  })
  onUnmounted(() => { mounted = false })
  return notice
}

/**
 * 保護尚未送出的編輯：切頁時先確認，傳回的函式供主動關閉表單時使用。送出中的表單不算，離開後不攔截也不重送；
 * 登入狀態結束時一律放行。內容只留在表單，不另外保存草稿。
 */
export function useUnsaved(dirty: () => boolean, form: () => HTMLElement | null | undefined) {
  const workspace = useWorkspace()
  const router = useRouter()
  const fields = 'input, select, textarea'
  let field: HTMLElement | undefined
  /** 已經同意捨棄，放行接下來的一次導覽。 */
  let agreed = false
  useEventListener(document, 'focusin', ({ target }) => {
    if (target instanceof HTMLElement && target.matches(fields) && form()?.contains(target)) field = target
  })

  /** 可以捨棄或沒有修改時傳回 true。又有新的詢問時，前一個視為不捨棄。選擇繼續編輯時回到最後使用的欄位，因為觸發離開的通常是表單以外的連結；欄位已被收合時先展開，否則焦點進不去。 */
  async function confirm() {
    if (!form() || !dirty()) return true
    const discard = await new Promise<boolean>((resolve) => {
      workspace.answer?.(false)
      workspace.answer = resolve
    })
    if (!discard && session.authenticated && !workspace.answer) {
      const target = field?.isConnected ? field : form()?.querySelector<HTMLElement>(fields)
      const details = target?.closest('details')
      if (details) details.open = true
      target?.focus()
    }
    return discard
  }

  /**
   * 確認捨棄後前往原本的目的地。瀏覽器的上一頁會先移動網址，等待回答時又按一次就會與畫面對不上，
   * 因此一律先取消導覽、讓路由還原網址，再依紀錄中的位置移動；一般連結沒有移動過，直接前往。
   */
  async function leave(to: RouteLocationNormalized) {
    const target = history.state?.position
    if (!await confirm()) {
      workspace.arrival = undefined
      return
    }
    agreed = true
    const steps = target - history.state?.position
    if (steps) router.go(steps)
    else await router.push(to)
  }

  /** 決定是否放行。只移到頁內位置時表單仍在原處，不需要詢問；改變查詢條件則可能讓表單消失。 */
  function guard(to: RouteLocationNormalized, from: RouteLocationNormalized) {
    const inPlace = to.path === from.path && JSON.stringify(to.query) === JSON.stringify(from.query)
    if (agreed || inPlace || !session.authenticated || !form() || !dirty()) {
      agreed = false
      return true
    }
    void leave(to)
    return false
  }
  onBeforeRouteLeave(guard)
  onBeforeRouteUpdate(guard)
  return confirm
}
