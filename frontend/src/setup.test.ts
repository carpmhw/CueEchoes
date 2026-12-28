import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test } from 'vitest'
import { setupCode, useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

const phrase = 'long enough phrase'

/** 填完三個欄位後送出。 */
async function fill(app: VueWrapper, { confirmation = phrase } = {}) {
  await app.get('#code').setValue(setupCode)
  await app.get('#new').setValue(phrase)
  await app.get('#confirm').setValue(confirmation)
  await app.get('form').trigger('submit')
  await settle()
}

/** 尚未建立管理員時開啟首次設定頁。 */
async function openSetup() {
  const server = useFakeServer({ setupRequired: true })
  return { server, ...await open('/setup') }
}

test.each(['/', '/login', '/settings'])('尚未建立管理員時，開啟 %s 都會到首次設定頁', async (path) => {
  useFakeServer({ setupRequired: true })
  const { app, router } = await open(path)

  expect(router.currentRoute.value.path).toBe('/setup')
  expect(document.title).toBe('首次設定 | CueEchoes')
  expect(document.activeElement).toBe(app.get('#code').element)
  // 用過的後台出現這一頁，代表掛載到錯誤的位置，輸入密碼前就要看到。
  expect(app.text()).toContain('先停止後台並核對資料位置')
})

test('完成後直接進入總覽，且只送出設定碼與密碼', async () => {
  const { app, router, server } = await openSetup()

  await fill(app)

  expect(router.currentRoute.value.path).toBe('/')
  expect(document.activeElement?.textContent).toBe('總覽')
  expect(server.changes).toEqual([{ call: 'POST /api/session/setup', body: { code: setupCode, password: phrase } }])
})

test('已有管理員時不能開啟首次設定頁', async () => {
  useFakeServer()
  expect((await open('/setup')).router.currentRoute.value.path).toBe('/login')
  resetApp()
  useFakeServer({ authenticated: true })
  expect((await open('/setup')).router.currentRoute.value.path).toBe('/')
})

test('其他人已完成設定時改到登入頁並說明', async () => {
  const { app, router, server } = await openSetup()
  server.setupRequired = false

  await fill(app)

  expect(router.currentRoute.value.path).toBe('/login')
  expect(app.get('[role=status]').text()).toBe('管理員已經建立，請直接登入。')
})

test('兩次密碼不同時不送出並回到確認欄', async () => {
  const { app, server } = await openSetup()

  await fill(app, { confirmation: 'something different' })

  expect(server.changes).toEqual([])
  expect(app.get('[role=alert]').text()).toContain('不一致')
  expect(document.activeElement).toBe(app.get('#confirm').element)
  expect(app.get('#confirm').attributes('aria-invalid')).toBe('true')
})

test.each([
  ['invalid-setup-code', 'code', '設定碼不正確'],
  ['invalid-new-password', 'new', '至少 12 個字元'],
])('%s 時說明原因並回到對應欄位', async (code, field, message) => {
  const { app, server } = await openSetup()
  server.rejectSetup = () => Response.json({ code }, { status: 400 })

  await fill(app)

  expect(app.get('[role=alert]').text()).toContain(message)
  expect(document.activeElement).toBe(app.get(`#${field}`).element)
  expect(app.get(`#${field}`).attributes('aria-invalid')).toBe('true')
  expect(app.findAll('[aria-invalid=true]')).toHaveLength(1)
  // 手機鍵盤會遮住表單下方，說明必須緊鄰焦點所在的欄位。
  expect(app.get(`#${field}`).element.nextElementSibling).toBe(app.get('[role=alert]').element)
})

test('嘗試太多次時顯示要等多久', async () => {
  const { app, server } = await openSetup()
  server.limited = true

  await fill(app)

  expect(app.get('[role=alert]').text()).toBe('嘗試次數過多，請在 42 秒後再試。')
})

test('確定沒有保存時說明原因，可以直接再送', async () => {
  const { app, router, server } = await openSetup()
  server.rejectSetup = () => Response.json({ code: 'storage-failed', title: '無法建立管理員，請檢查後台資料庫後再試。' }, { status: 503 })
  await fill(app)
  expect(app.get('[role=alert]').text()).toBe('無法建立管理員，請檢查後台資料庫後再試。')

  server.rejectSetup = undefined
  await fill(app)

  expect(router.currentRoute.value.path).toBe('/')
})

test('送出後斷線時不重送，重新確認後才知道結果', async () => {
  const { app, router, server } = await openSetup()
  server.rejectSetup = () => { throw new TypeError('Failed to fetch') }
  await fill(app)
  expect(server.changes).toHaveLength(1)
  expect(app.get('[role=alert]').text()).toContain('結果未確認')

  const check = app.findAll('button').find((button) => button.text() === '重新確認狀態')!
  await check.trigger('click')
  await settle()
  expect(router.currentRoute.value.path).toBe('/setup')
  expect(app.get('[role=alert]').text()).toContain('尚未建立管理員，可以再次送出')

  // 其實已經建立，只是沒有收到回應與 Cookie。
  await fill(app)
  server.setupRequired = false
  await app.findAll('button').find((button) => button.text() === '重新確認狀態')!.trigger('click')
  await settle()
  expect(router.currentRoute.value.path).toBe('/login')
  expect(server.changes).toHaveLength(2)
})

test('驗證期間重複送出只會執行一次', async () => {
  const { app, server } = await openSetup()
  await app.get('#code').setValue(setupCode)
  await app.get('#new').setValue(phrase)
  await app.get('#confirm').setValue(phrase)

  await Promise.all([app.get('form').trigger('submit'), app.get('form').trigger('submit')])
  await settle()

  expect(server.changes).toHaveLength(1)
})

test('登入頁開著時後台改用空白資料，登入後會到首次設定頁', async () => {
  const server = useFakeServer()
  const { app, router } = await open('/login')
  server.setupRequired = true

  await app.get('#password').setValue('right password')
  await app.get('form').trigger('submit')
  await settle()

  expect(router.currentRoute.value.path).toBe('/setup')
})
