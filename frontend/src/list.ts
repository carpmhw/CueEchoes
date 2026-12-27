import { computed, nextTick, watch } from 'vue'

/** 每頁筆數的選項。 */
export const pageSizes = [10, 25, 50] as const

/** 清單的顯示條件。page 是使用者要看的頁次，清單變短時由 useList 改用最後一頁。 */
export const createConditions = () => ({ query: '', order: 'ascending' as 'ascending' | 'descending', size: 25 as typeof pageSizes[number], page: 1 })
export type Conditions = ReturnType<typeof createConditions>

/** 名稱中的數字依大小排序；只差大小寫的名稱仍有固定順序。 */
const collator = new Intl.Collator('en', { numeric: true })

/**
 * 將完整清單的篩選結果排序後分頁。只能用在一次取得全部內容的清單；部分成功或以游標接續讀取的清單，
 * 排序後會讓人誤以為涵蓋全部。
 */
export function useList<T>(conditions: Conditions, matches: () => T[], nameOf: (item: T) => string) {
  const ordered = computed(() => {
    const direction = conditions.order === 'ascending' ? 1 : -1
    return [...matches()].sort((a, b) => direction * collator.compare(nameOf(a), nameOf(b)))
  })
  const pages = computed(() => Math.max(1, Math.ceil(ordered.value.length / conditions.size)))
  /** 清單還沒讀到時不改動保留的頁次，返回時才能停在原本那一頁。 */
  const page = computed(() => Math.min(conditions.page, pages.value))
  const start = computed(() => (page.value - 1) * conditions.size)
  const shown = computed(() => ordered.value.slice(start.value, start.value + conditions.size))
  /** 只有分成多頁時才說明目前的範圍。 */
  const range = computed(() => pages.value > 1 ? `${start.value + 1}–${start.value + shown.value.length}` : '')

  // 同步執行：定位項目時會先清除條件再指定頁次，延後執行會把頁次改回第一頁。
  watch(() => JSON.stringify({ ...conditions, page: 0 }), () => { conditions.page = 1 }, { flush: 'sync' })

  /** 翻到指定項目所在的頁，不在清單中時維持原狀。 */
  function reveal(name: string) {
    const index = ordered.value.findIndex((item) => nameOf(item) === name)
    if (index >= 0) conditions.page = Math.floor(index / conditions.size) + 1
  }

  /** 換頁後把焦點移到清單上方的筆數說明，才會從新一頁的開頭繼續讀。 */
  async function turn(to: number, summary: string) {
    conditions.page = to
    await nextTick()
    document.getElementById(summary)?.focus()
  }

  return { shown, pages, page, range, total: computed(() => ordered.value.length), reveal, turn }
}
