import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, expect, test } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import App from './App.vue'
import { createAppRouter } from './router'
import { request, session } from './session'
import { useFakeServer } from './testing/fakeServer'

beforeEach(() => {
  document.head.innerHTML = '<meta name="color-scheme" content="light dark">'
  document.body.innerHTML = ''
  Object.assign(session, { loaded: false, authenticated: false, expired: false })
})

/** 以指定路徑開啟整個應用程式，掛到文件上才能檢查焦點。 */
async function open(path: string) {
  const history = createMemoryHistory()
  history.replace(path)
  const router = createAppRouter(history)
  const app = mount(App, { attachTo: document.body, global: { plugins: [router] } })
  await settle()
  return { app, router }
}

/** 等待請求、導覽與焦點移動完成；導覽會載入分開打包的頁面，需要多等幾輪。 */
async function settle() {
  for (let i = 0; i < 10; i++) {
    await flushPromises()
    await new Promise((resolve) => setTimeout(resolve))
  }
}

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
