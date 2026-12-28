import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createMemoryHistory } from 'vue-router'
import App from '@/App.vue'
import { createAppRouter } from '@/router'
import { session } from '@/session'

let opened: VueWrapper | undefined

/** 還原到剛開啟網頁的狀態。先卸載上一個應用程式，它掛在文件末端的對話框才不會在清空後出錯。 */
export function resetApp() {
  opened?.unmount()
  opened = undefined
  document.head.innerHTML = '<meta name="color-scheme" content="light dark">'
  document.body.innerHTML = ''
  localStorage.clear()
  // jsdom 沒有實作對話框，只補上開關與初始焦點；焦點限制與返回由瀏覽器測試驗證。
  HTMLDialogElement.prototype.showModal = function () {
    this.open = true
    this.querySelector<HTMLElement>('[autofocus]')?.focus()
  }
  HTMLDialogElement.prototype.close = function () {
    this.open = false
    this.dispatchEvent(new Event('close'))
  }
  Object.assign(session, { loaded: false, authenticated: false, expired: false, passwordChanged: false, setupRequired: false, setupCompleted: false })
}

/** 以指定路徑開啟整個應用程式，掛到文件上才能檢查焦點。 */
export async function open(path: string) {
  const history = createMemoryHistory()
  history.replace(path)
  const router = createAppRouter(history)
  const app = mount(App, { attachTo: document.body, global: { plugins: [router] } })
  opened = app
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
