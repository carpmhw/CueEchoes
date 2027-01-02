import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test, vi } from 'vitest'
import { request } from './session'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

test('未登入開啟內頁會先到登入頁，登入後回到原本的頁面', async () => {
  useFakeServer()
  const { app, router } = await open('/settings')
  expect(router.currentRoute.value.name).toBe('login')
  expect(document.title).toBe('登入 | CueEchoes')

  await app.get('input[type=password]').setValue('right password')
  await app.get('form').trigger('submit')
  await settle()

  expect(router.currentRoute.value.path).toBe('/settings')
  expect(document.title).toBe('設定 | CueEchoes')
  // 換頁後焦點移到新頁標題，螢幕閱讀器才知道內容已更換。
  expect(document.activeElement?.textContent).toBe('設定')
})

test('密碼錯誤時說明原因並回到密碼欄', async () => {
  useFakeServer()
  const { app } = await open('/login')

  await app.get('input[type=password]').setValue('wrong')
  await app.get('form').trigger('submit')
  await settle()

  const field = app.get('input[type=password]')
  expect(app.get('[role=alert]').text()).toBe('密碼不正確。')
  expect(field.attributes('aria-invalid')).toBe('true')
  expect(document.activeElement).toBe(field.element)
})

test('嘗試太多次時顯示要等多久', async () => {
  const server = useFakeServer()
  server.limited = true
  const { app } = await open('/login')

  await app.get('input[type=password]').setValue('right password')
  await app.get('form').trigger('submit')
  await settle()

  expect(app.get('[role=alert]').text()).toBe('嘗試次數過多，請在 42 秒後再試。')
})

test('驗證期間重複送出只會登入一次', async () => {
  const server = useFakeServer()
  const { app } = await open('/login')
  await app.get('input[type=password]').setValue('right password')

  await Promise.all([app.get('form').trigger('submit'), app.get('form').trigger('submit')])
  await settle()

  expect(server.calls.filter((call) => call === 'POST /api/session')).toHaveLength(1)
})

test('工作階段結束後回到登入頁並說明原因', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app, router } = await open('/settings')
  server.authenticated = false

  await request('GET', '/api/anything').catch(() => {})
  await settle()

  expect(router.currentRoute.value).toMatchObject({ name: 'login', query: { redirect: '/settings' } })
  expect(app.text()).toContain('工作階段已結束，請重新登入。')
})

test('登出後回到登入頁', async () => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open('/')

  await app.findAll('button').find((button) => button.text() === '登出')!.trigger('click')
  await settle()

  expect(router.currentRoute.value.fullPath).toBe('/login')
  expect(app.text()).not.toContain('工作階段已結束')
})

test('登出失敗時留在原頁並說明', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app, router } = await open('/')
  server.offline = true

  await app.findAll('button').find((button) => button.text() === '登出')!.trigger('click')
  await settle()

  expect(router.currentRoute.value.path).toBe('/')
  expect(app.get('[role=alert]').text()).toContain('連不上管理後台')
})

test('登出成功後才斷線，仍視為已登出', async () => {
  const server = useFakeServer({ authenticated: true })
  server.dropAfterSignOut = true
  const { app, router } = await open('/')

  await app.findAll('button').find((button) => button.text() === '登出')!.trigger('click')
  await settle()

  expect(router.currentRoute.value.name).toBe('login')
  expect(app.text()).not.toContain('尚未登出')
})

test('收到的不是後台回應時可以重試', async () => {
  const server = useFakeServer()
  server.intercepted = true
  const { app } = await open('/login')
  expect(app.get('h1').text()).toBe('連不上管理後台')

  server.intercepted = false
  await app.get('button').trigger('click')
  await settle()

  expect(app.find('input[type=password]').exists()).toBe(true)
})

test('開啟時連不上後台可以重試', async () => {
  const server = useFakeServer()
  server.offline = true
  const { app } = await open('/login')
  expect(app.get('h1').text()).toBe('連不上管理後台')

  server.offline = false
  await app.get('button').trigger('click')
  await settle()

  expect(app.find('input[type=password]').exists()).toBe(true)
})

test('已登入時開啟登入頁會直接進入總覽', async () => {
  useFakeServer({ authenticated: true })
  const { router } = await open('/login')

  expect(router.currentRoute.value.path).toBe('/')
})

/** 側欄；手機選單開啟時才另外掛到文件末端。 */
const sidebar = (app: VueWrapper) => app.get('header')

/** 依文字找按鈕並按下，也涵蓋掛在應用程式之外的對話框。 */
async function press(name: string) {
  [...document.querySelectorAll('button')].find((button) => button.textContent!.trim() === name)!.click()
  await settle()
}

test('導覽依用途分組，子頁也標示所屬的入口', async () => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open('/topics')
  const nav = sidebar(app).get('nav[aria-label="主要功能"]')

  expect(nav.findAll('ul').map((list) => [
    list.attributes('aria-labelledby') ? document.getElementById(list.attributes('aria-labelledby')!)?.textContent?.trim() : '',
    list.findAll('a').map((link) => link.text()),
  ])).toEqual([
    ['', ['總覽']], ['資源', ['帳號', '主題與規則', 'Token', '通知模板', '通知範例']], ['診斷', ['權限檢查', '測試通知']], ['管理', ['Webhook 轉送', '操作紀錄', '設定']],
  ])
  const current = () => nav.findAll('[aria-current]').map((link) => [link.text(), link.attributes('aria-current')])
  expect(current()).toEqual([['主題與規則', 'page']])
  await router.push('/accounts/ups/tokens')
  await settle()
  expect(current()).toEqual([['帳號', 'true']])
})

test('收合後每個入口仍有名稱，重新開啟網頁時記得選擇', async () => {
  useFakeServer({ authenticated: true })
  const first = await open('/topics')
  await press('收合導覽')
  expect(localStorage.getItem('sidebar')).toBe('collapsed')
  expect(sidebar(first.app).findAll('nav a').map((link) => link.text())).toEqual(['總覽', '帳號', '主題與規則', 'Token', '通知模板', '通知範例', '權限檢查', '測試通知', 'Webhook 轉送', '操作紀錄', '設定'])
  expect(sidebar(first.app).get('[aria-current=page]').text()).toBe('主題與規則')
  first.app.unmount()

  const second = await open('/topics')
  expect(sidebar(second.app).text()).not.toContain('收合導覽')
  await press('展開導覽')
  expect(sidebar(second.app).text()).toContain('收合導覽')
  expect(localStorage.getItem('sidebar')).toBeNull()
})

test('瀏覽器不允許儲存時仍可收合與展開', async () => {
  useFakeServer({ authenticated: true })
  vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new DOMException('denied', 'SecurityError') })
  vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('denied', 'SecurityError') })
  try {
    const { app } = await open('/topics')
    await press('收合導覽')
    expect(sidebar(app).text()).toContain('展開導覽')
  } finally {
    vi.restoreAllMocks()
  }
})

test('手機選單可以切換頁面與登出，選擇後關閉', async () => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open('/')
  const menu = () => document.querySelector('[role=dialog]')
  await press('選單')
  expect(menu()?.textContent).toContain('操作紀錄')

  menu()!.querySelector<HTMLAnchorElement>('a[href="/settings"]')!.click()
  await settle()
  expect(menu()).toBeNull()
  expect(router.currentRoute.value.path).toBe('/settings')
  expect(document.activeElement?.textContent).toBe('設定')

  await press('選單')
  ;[...menu()!.querySelectorAll('button')].find((button) => button.textContent!.trim() === '登出')!.click()
  await settle()
  expect(menu()).toBeNull()
  expect(router.currentRoute.value.name).toBe('login')
  expect(app.find('header').exists()).toBe(false)
})

test('子頁以麵包屑回到上一層，操作詳情保留原本的條件', async () => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open('/accounts/ups/tokens')
  const trail = () => app.find('nav[aria-label="麵包屑"]')
  expect(trail().findAll('li').map((item) => item.text())).toEqual(['帳號', 'ups'])
  expect(trail().get('[aria-current=page]').text()).toBe('ups')
  expect(trail().get('a').attributes('href')).toBe('/accounts')

  await router.push('/audit/42?unresolved=true')
  await settle()
  expect(trail().get('a').attributes('href')).toBe('/audit?unresolved=true')
  await router.push('/settings')
  await settle()
  expect(trail().exists()).toBe(false)
})

test.each(['/accounts', '/accounts/ups/tokens', '/tokens?days=30', '/topics', '/templates', '/permissions?topic=todo', '/test', '/audit?unresolved=true', '/audit/42', '/settings'])('既有網址 %s 照常開啟', async (path) => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open(path)
  expect(router.currentRoute.value.fullPath).toBe(path)
  expect(app.get('a[href="#content"]').text()).toBe('跳到主要內容')
  expect(app.findAll('h1')).toHaveLength(1)
})
