import { until } from '@vueuse/core'
import { nextTick, watch } from 'vue'
import { createRouter, type RouterHistory } from 'vue-router'
import AdminLayout from './layouts/AdminLayout.vue'
import AccountsPage from './pages/AccountsPage.vue'
import AuditPage from './pages/AuditPage.vue'
import AuditDetailPage from './pages/AuditDetailPage.vue'
import ExamplesPage from './pages/ExamplesPage.vue'
import HomePage from './pages/HomePage.vue'
import LoginPage from './pages/LoginPage.vue'
import PermissionsPage from './pages/PermissionsPage.vue'
import RelayPage from './pages/RelayPage.vue'
import SettingsPage from './pages/SettingsPage.vue'
import SetupPage from './pages/SetupPage.vue'
import TemplatesPage from './pages/TemplatesPage.vue'
import TestPage from './pages/TestPage.vue'
import TokenInventoryPage from './pages/TokenInventoryPage.vue'
import TokensPage from './pages/TokensPage.vue'
import TopicsPage from './pages/TopicsPage.vue'
import { session } from './session'

declare module 'vue-router' {
  interface RouteMeta {
    title?: string
    /** 子頁所屬的清單，用於麵包屑與標示目前位置。 */
    parent?: string
    /** 以清單為主的頁面，寬螢幕上使用導覽右側的空間。 */
    wide?: boolean
  }
}

/** 建立路由。沒有管理員時只能開啟首次設定頁，之後除登入頁外都需要登入；這只決定顯示哪一頁，真正的權限由後端檢查。 */
export function createAppRouter(history: RouterHistory) {
  const router = createRouter({
    history,
    routes: [
      { path: '/login', name: 'login', component: LoginPage, meta: { title: '登入' } },
      { path: '/setup', name: 'setup', component: SetupPage, meta: { title: '首次設定' } },
      {
        path: '/',
        component: AdminLayout,
        children: [
          { path: '', component: HomePage, meta: { title: '總覽' } },
          { path: 'accounts', component: AccountsPage, meta: { title: '帳號' } },
          { path: 'accounts/:username/tokens', name: 'tokens', component: TokensPage, props: true, meta: { title: '帳號的 Token', parent: '/accounts' } },
          { path: 'tokens', component: TokenInventoryPage, meta: { title: 'Token', wide: true } },
          { path: 'templates', component: TemplatesPage, meta: { title: '通知模板', wide: true } },
          { path: 'examples', component: ExamplesPage, meta: { title: '通知範例', wide: true } },
          { path: 'topics', component: TopicsPage, meta: { title: '主題與規則', wide: true } },
          { path: 'permissions', component: PermissionsPage, meta: { title: '權限檢查' } },
          { path: 'test', component: TestPage, meta: { title: '測試通知' } },
          { path: 'relay', component: RelayPage, meta: { title: 'Webhook 轉送' } },
          { path: 'audit', component: AuditPage, meta: { title: '操作紀錄', wide: true } },
          { path: 'audit/:id(\\d+)', component: AuditDetailPage, meta: { title: '操作詳情', parent: '/audit' } },
          { path: 'settings', component: SettingsPage, meta: { title: '設定' } },
        ],
      },
      { path: '/:path(.*)*', redirect: '/' },
    ],
  })

  router.beforeEach(async (to) => {
    // 尚未確認登入狀態前先停在原處，由 App 顯示載入或連線失敗。
    await until(() => session.loaded).toBe(true)
    if (session.setupRequired) return to.name === 'setup' || { name: 'setup' }
    if (to.name === 'login') return session.authenticated ? '/' : true
    if (to.name === 'setup') return session.authenticated ? '/' : { name: 'login' }
    return session.authenticated || { name: 'login', query: to.path === '/' ? {} : { redirect: to.fullPath } }
  })

  router.afterEach(async (to, from, failure) => {
    // 取消離開時仍在原頁，標題與焦點都不變。
    if (failure) return
    document.title = `${to.meta.title} | CueEchoes`
    // 首次開啟時由瀏覽器決定焦點；登入頁與首次設定頁會自行把焦點放在第一個欄位。
    if (from.matched.length === 0 || to.name === 'login' || to.name === 'setup') return
    await nextTick()
    document.querySelector('h1')?.focus()
  })

  watch(() => session.authenticated, (authenticated) => {
    const current = router.currentRoute.value
    if (authenticated || current.name === 'login' || current.matched.length === 0) return
    // 只有被動結束才帶著原頁面，主動登出後重新登入從總覽開始。
    void router.push({ name: 'login', query: session.expired && current.path !== '/' ? { redirect: current.fullPath } : {} })
  })

  // 完成設定，或後台改用空白資料時換頁；已登入時由上面的檢查再帶到總覽。不留在瀏覽紀錄，返回時才不會又被帶走。
  watch(() => session.setupRequired, (required) => {
    if (router.currentRoute.value.matched.length > 0) void router.replace({ name: required ? 'setup' : 'login' })
  })

  return router
}
