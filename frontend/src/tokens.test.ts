import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test, vi } from 'vitest'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

const path = '/api/users/ups/tokens'
const secret = 'tk_abcdefghijklmnopqrstuvwxyz012'

beforeEach(resetApp)

/** 登入並開啟 ups 的 Token 頁。 */
async function openTokens() {
  const server = useFakeServer({ authenticated: true })
  return { server, ...await open('/accounts/ups/tokens') }
}

/** 依文字或名稱按下按鈕；對話框開啟時只在其中尋找。 */
async function press(app: VueWrapper, name: string) {
  const scope = app.find('dialog').exists() ? app.get('dialog') : app
  await scope.findAll('button').find((button) => button.text() === name || button.attributes('aria-label') === name)!.trigger('click')
  await settle()
}

/** 送出目前的表單。 */
async function submit(app: VueWrapper) {
  await app.get('dialog form').trigger('submit')
  await settle()
}

/** 填妥並送出不到期的 Token，後台回傳明文。 */
async function create(app: VueWrapper, server: ReturnType<typeof useFakeServer>, outcome = 'succeeded') {
  server.reply = () => Response.json({ outcome, trackingId: 'ABC123', message: '後台的說明。', auditSaved: true, secret })
  await press(app, '建立 Token')
  await app.get('#token-label').setValue('grafana')
  await app.get('input[value=never]').setValue()
  await submit(app)
}

test('從帳號頁進入，管理員帳號沒有入口', async () => {
  useFakeServer({ authenticated: true })
  const { app, router } = await open('/accounts')
  const links = app.findAll('main li a')
  expect(links.map((link) => link.text())).toEqual(['查看 nas 的 Token', '查看 ups 的 Token'])

  await links[1]!.trigger('click')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
  expect(document.activeElement?.textContent).toBe('「ups」的 Token')
})

test('清單顯示遮罩、到期與最近使用，並列出停用的操作與人工步驟', async () => {
  const { app } = await openTokens()
  const rows = app.findAll('main li').map((row) => row.text().replace(/\s+/g, ' '))

  expect(rows[0]).toMatch(/nas-backup ?tk_…wxyz ?不到期 ?最近使用：2026\/12\/24 09:00/)
  expect(rows[1]).toMatch(/沒有填寫用途 ?tk_…1234 ?2027\/3\/1 08:00 到期 ?最近使用：沒有紀錄/)
  expect(app.get('section').text()).toContain('上游沒有提供。')
  expect(app.get('section').text()).toContain('ntfy token remove')
})

test('已經到期的 Token 會標明', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content[path].tokens.lastValue![1]!.expiresAt = '2020-01-01T00:00:00Z'
  const { app } = await open('/accounts/ups/tokens')

  expect(app.findAll('main li')[1]!.text()).toMatch(/已在 2020\/1\/1\s08:00 到期/)
})

test('明文只顯示到關閉為止，之後畫面與瀏覽器儲存都找不到', async () => {
  const { app, server } = await openTokens()
  await create(app, server)

  expect(server.changes).toEqual([{ call: `POST ${path}`, body: { label: 'grafana', expiresInDays: null, version: 'ups-1' } }])
  expect(app.get('dialog').text()).toContain(secret)
  expect(document.activeElement?.textContent).toBe('立即保存這枚 Token')
  server.calls = []
  await press(app, '我已保存，關閉')

  expect(app.find('dialog').exists()).toBe(false)
  expect(server.calls).toContain(`GET ${path}`)
  expect(document.activeElement?.textContent).toContain('已完成')
  expect(document.documentElement.outerHTML).not.toContain(secret)
  expect(JSON.stringify([{ ...localStorage }, { ...sessionStorage }, history.state])).not.toContain(secret)
})

test('還沒確認保存時不會被 Esc 關閉', async () => {
  const { app, server } = await openTokens()
  await create(app, server)
  const dialog = app.get('dialog').element as HTMLDialogElement
  const cancel = new Event('cancel', { cancelable: true })
  dialog.dispatchEvent(cancel)
  expect(cancel.defaultPrevented).toBe(true)
  // 瀏覽器強制關閉時重新開啟。
  dialog.close()
  await settle()

  expect(dialog.open).toBe(true)
  expect(dialog.textContent).toContain(secret)
})

test('還沒確認保存時上一頁不會離開', async () => {
  const { app, server, router } = await openTokens()
  await create(app, server)
  await router.push('/accounts')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
  expect(app.get('dialog').text()).toContain(secret)

  await press(app, '我已保存，關閉')
  await router.push('/accounts')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts')
})

test('離開網頁時丟棄明文，上一頁不會還原', async () => {
  const { app, server } = await openTokens()
  await create(app, server)
  window.dispatchEvent(new Event('pagehide'))
  await settle()

  expect(document.documentElement.outerHTML).not.toContain(secret)
  expect(app.find('dialog').exists()).toBe(false)
})

test('已建立但無法確認時仍顯示明文與後台的說明', async () => {
  const { app, server } = await openTokens()
  await create(app, server, 'unknown')

  expect(app.get('dialog').text()).toContain(secret)
  expect(app.get('dialog').text()).toContain('還沒有確認它在清單中')
  await press(app, '我已保存，關閉')
  expect(document.activeElement?.textContent).toContain('結果未知')
})

test('複製成功與被拒絕時都有說明', async () => {
  const { app, server } = await openTokens()
  const writeText = vi.fn(async (_: string) => {})
  vi.stubGlobal('navigator', { clipboard: { writeText } })
  await create(app, server)
  await press(app, '複製 Token')
  expect(writeText).toHaveBeenCalledWith(secret)
  expect(app.get('dialog [role=status]').text()).toContain('已複製')

  writeText.mockRejectedValue(new Error('denied'))
  await press(app, '複製 Token')
  expect(app.get('dialog [role=status]').text()).toContain('手動選取')
})

test('到期方式必須選擇，指定天數時送出數字', async () => {
  const { app, server } = await openTokens()
  await press(app, '建立 Token')
  expect(document.activeElement?.id).toBe('token-label')
  expect((app.get('dialog form').element as HTMLFormElement).checkValidity()).toBe(false)
  await app.get('#token-label').setValue('grafana')
  expect((app.get('dialog form').element as HTMLFormElement).checkValidity()).toBe(false)
  await app.get('input[value=days]').setValue()
  await app.get('#token-days').setValue('3651')
  expect((app.get('dialog form').element as HTMLFormElement).checkValidity()).toBe(false)
  await app.get('#token-days').setValue('30')
  expect(app.get('dialog [role=status]').text()).toMatch(/約在 20.+ 到期/)
  await submit(app)

  expect(server.changes[0]!.body).toEqual({ label: 'grafana', expiresInDays: 30, version: 'ups-1' })
})

test('建立後沒有收到回應時不重送，並說明如何善後', async () => {
  const { app, server } = await openTokens()
  server.reply = () => { throw new TypeError('Failed to fetch') }
  await press(app, '建立 Token')
  await app.get('#token-label').setValue('grafana')
  await app.get('input[value=never]').setValue()
  await submit(app)

  expect(server.changes).toHaveLength(1)
  expect(document.activeElement?.textContent).toContain('結果未知')
  expect(document.activeElement?.textContent).toContain('用途為「grafana」的新 Token，請撤銷後重新建立')
})

test('撤銷前確認帳號與目標，只送出識別碼', async () => {
  const { app, server } = await openTokens()
  await press(app, '撤銷 nas-backup tk_…wxyz')
  const text = app.get('dialog').text().replace(/\s+/g, ' ')
  expect(text).toMatch(/撤銷「ups」的 Token.*nas-backup.*tk_…wxyz/)
  expect(document.activeElement?.textContent).toBe('取消')
  await submit(app)

  expect(server.changes).toEqual([{ call: `DELETE ${path}/aa11`, body: undefined }])
  expect(document.activeElement?.textContent).toContain('已完成')
})

test('設定檔維護的帳號只能查看', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content[path].user!.provisioned = true
  const { app } = await open('/accounts/ups/tokens')

  expect(app.findAll('main button').map((button) => button.text())).toEqual(['重新整理'])
  expect(app.get('main').text()).toContain('請修改設定檔')
})

test('上游只有個人端點時沒有按鈕，顯示原因與人工步驟', async () => {
  const server = useFakeServer({ authenticated: true })
  const view = server.content[path]
  view.tokens = { state: 'malformed', reason: 'ntfy 沒有這個端點。', lastValue: null, lastSuccessAt: null }
  view.capabilities = view.capabilities.map((capability) => ({ ...capability, enabled: false, reason: 'ntfy 沒有這個端點。' }))
  const { app } = await open('/accounts/ups/tokens')

  expect(app.findAll('main button').map((button) => button.text())).toEqual(['重新整理'])
  expect(app.get('main').text()).toContain('這不代表清單是空的')
  expect(app.findAll('section > ul > li')).toHaveLength(5)
  expect(app.get('section').text()).toContain('ntfy token add')
})

test('換成另一個帳號時不沿用前一個帳號的資料', async () => {
  const { app, router, server } = await openTokens()
  const empty = { ...server.content[path], tokens: { ...server.content[path].tokens, lastValue: [] } }
  Object.assign(server.content, { '/api/users/nas/tokens': empty })
  await router.push('/accounts/nas/tokens')
  await settle()

  expect(app.get('h1').text()).toBe('「nas」的 Token')
  expect(app.get('main').text()).toContain('這個帳號沒有任何 Token')
})
