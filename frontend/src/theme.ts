import { ref, watch } from 'vue'

export type Theme = 'system' | 'light' | 'dark'

const key = 'color-scheme'

/** 使用者選擇的外觀。繪製前的套用在 public/color-scheme.js，這裡負責之後的變更。 */
export const theme = ref<Theme>(readStored())

watch(theme, (value) => {
  document.querySelector<HTMLMetaElement>('meta[name="color-scheme"]')!.content = value === 'system' ? 'light dark' : value
  try {
    if (value === 'system') localStorage.removeItem(key)
    else localStorage.setItem(key, value)
  } catch {
    // 儲存空間被停用時仍套用到目前頁面，只是下次開啟不會記得。
  }
}, { flush: 'sync' })

window.addEventListener('storage', (event) => {
  if (event.key === key) theme.value = readStored()
})

/** 讀出記住的選擇，沒有記錄或內容無法辨識時跟隨系統。 */
function readStored(): Theme {
  try {
    const stored = localStorage.getItem(key)
    return stored === 'light' || stored === 'dark' ? stored : 'system'
  } catch {
    return 'system'
  }
}
