import { flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory } from 'vue-router'
import App from '@/App.vue'
import { createAppRouter } from '@/router'
import { session } from '@/session'

/** 還原到剛開啟網頁的狀態。 */
export function resetApp() {
  document.head.innerHTML = '<meta name="color-scheme" content="light dark">'
  document.body.innerHTML = ''
  Object.assign(session, { loaded: false, authenticated: false, expired: false })
}

/** 以指定路徑開啟整個應用程式，掛到文件上才能檢查焦點。 */
export async function open(path: string) {
  const history = createMemoryHistory()
  history.replace(path)
  const router = createAppRouter(history)
  const app = mount(App, { attachTo: document.body, global: { plugins: [router] } })
  await settle()
  return { app, router }
}

/** 等待請求、導覽與焦點移動完成；導覽會載入分開打包的頁面，需要多等幾輪。 */
export async function settle() {
  for (let i = 0; i < 10; i++) {
    await flushPromises()
    await new Promise((resolve) => setTimeout(resolve))
  }
}
