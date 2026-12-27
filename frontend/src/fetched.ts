import { onMounted, ref, shallowRef } from 'vue'
import { describeError } from './api'

/**
 * 進入頁面時讀取，之後只由使用者手動更新。刻意不自動輪詢：每次請求都會延長工作階段，
 * 開著頁面就永遠不會因閒置而登出。更新失敗時保留先前的內容。
 */
export function useFetched<T>(load: () => Promise<T>) {
  const data = shallowRef<T>()
  const problem = ref('')
  const pending = ref(false)
  /** 最近一次成功讀取的本機時間，供內容本身沒有附上時間的頁面使用。 */
  const readAt = ref('')

  let latest = 0

  /** 重新讀取。只採用最後一次送出的結果，較早的回應晚到時不會蓋掉剛儲存的內容。 */
  async function reload() {
    const turn = ++latest
    pending.value = true
    let result: T | undefined
    let failure = ''
    try {
      result = await load()
    } catch (error) {
      failure = describeError(error)
    }
    if (turn !== latest) return
    if (!failure) {
      data.value = result
      readAt.value = new Date().toISOString()
    }
    problem.value = failure
    pending.value = false
  }

  onMounted(reload)
  return { data, problem, pending, readAt, reload }
}
