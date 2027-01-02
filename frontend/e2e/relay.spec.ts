import { expect, type Page } from '@playwright/test'
import { expectAccessible, password, tabTo, test, visit } from './fixtures'

test.beforeEach(({ ntfy }) => ntfy.reset())

/** 每項使用獨立的後台，暫停狀態與紀錄不會互相影響。 */
async function signIn(page: Page, address: string, path: string, title: string) {
  await page.goto(address + path)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await expect(page.getByRole('heading', { level: 1, name: title })).toBeVisible()
}

/** 放大文字後整頁仍不可橫向捲動。 */
async function expectReflow(page: Page) {
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  await page.evaluate(() => { document.documentElement.style.fontSize = '' })
}

test('部署沒有開啟時說明原因，不提供操作', async ({ page, context, signedIn }) => {
  await context.addCookies(signedIn.cookies)
  await page.goto('/')
  await visit(page, 'Webhook 轉送')
  await expect(page.getByRole('heading', { level: 1, name: 'Webhook 轉送' })).toBeFocused()
  await expect(page.getByRole('heading', { name: '部署沒有開啟轉送' })).toBeVisible()
  await expect(page.getByRole('button', { name: /轉送$/ })).toHaveCount(0)
  await expectAccessible(page)
  await expectReflow(page)
})

test('只用鍵盤恢復、核對結果與暫停，各種結果都能分辨', async ({ page, relayAdmin, ntfy }, info) => {
  await signIn(page, relayAdmin.address, '/relay', 'Webhook 轉送')
  await expect(page.getByRole('heading', { name: '已暫停' })).toBeVisible()
  const event = (text: string) => JSON.stringify({ text, policy_name: 'CE_POLICY' })
  // 還沒恢復前不會送出；Secret 不符時也看不出是否暫停。
  expect(await relayAdmin.post(event('CE_EVENT_TEXT'))).toBe(503)
  expect(await relayAdmin.post(event('CE_EVENT_TEXT'), 'wrong')).toBe(403)
  expect(ntfy.writes).toEqual([])

  await tabTo(page, page.getByRole('button', { name: '恢復轉送' }))
  await page.keyboard.press('Enter')
  await expect(page.getByText('已恢復。')).toBeVisible()
  await expect(page.getByRole('button', { name: '暫停轉送' })).toBeFocused()

  expect(await relayAdmin.post(event('CE_EVENT_TEXT'))).toBe(200)
  ntfy.refusal = 403
  expect(await relayAdmin.post(event('CE_EVENT_TEXT'))).toBe(502)
  ntfy.refusal = 500
  expect(await relayAdmin.post(event('CE_EVENT_TEXT'))).toBe(502)
  ntfy.refusal = 0
  expect(ntfy.writes).toEqual(['POST /', 'POST /', 'POST /'])

  await page.getByRole('button', { name: '重新整理' }).press('Enter')
  const rows = page.locator('#deliveries').getByRole('listitem')
  await expect(rows).toHaveCount(3)
  await expect(rows.nth(0)).toContainText('結果未知（HTTP 500）')
  await expect(rows.nth(0)).toContainText('後台不會重送')
  await expect(rows.nth(1)).toContainText('ntfy 拒絕（HTTP 403）')
  await expect(rows.nth(1)).toContainText('沒有寫入這個主題的權限')
  await expect(rows.nth(2)).toContainText('ntfy 已接受')
  const refused = page.getByRole('region', { name: '入口拒絕' })
  await expect(refused).toContainText('Secret 缺少、空白、重複或不符')
  await expect(refused.getByRole('listitem')).toHaveCount(2)
  await expect(page.getByRole('main')).not.toContainText(/CE_EVENT_TEXT|CE_POLICY/)
  await expectAccessible(page)
  await expectReflow(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-Webhook 轉送.png`, fullPage: true })

  // 複製的只有路徑，不含這個後台的主機。
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write'])
  await page.getByRole('button', { name: '複製路徑 /v1/webhooks/cloudflare' }).press('Enter')
  await expect(page.getByText('已複製')).toBeVisible()
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe('/v1/webhooks/cloudflare')

  const filter = page.getByLabel('結果', { exact: true })
  await filter.focus()
  await filter.selectOption({ label: '需要核對' })
  await expect(rows).toHaveCount(1)
  await expect(filter).toBeFocused()
  await page.reload()
  await expect(filter).toHaveValue('unresolved')
  await expect(rows).toHaveCount(1)

  await page.getByRole('button', { name: '暫停轉送' }).press('Enter')
  await expect(page.getByText('已暫停。已經送出的訊息不會撤回。')).toBeVisible()
  expect(await relayAdmin.post(event('CE_EVENT_TEXT'))).toBe(503)
  expect(ntfy.writes).toHaveLength(3)
  await visit(page, '操作紀錄')
  for (const name of ['暫停 Webhook 轉送', '恢復 Webhook 轉送']) await expect(page.getByRole('main').getByRole('listitem').filter({ hasText: name })).toHaveCount(1)
})

test('換頁後焦點移到筆數，晚到的結果不影響其他頁', async ({ page, context, signedIn }) => {
  await context.addCookies(signedIn.cookies)
  const all = Array.from({ length: 120 }, (_, index) => ({
    trackingId: String(index).padStart(12, '0'), source: 'cloudflare', topic: 'n'.repeat(64), startedAt: '2026-12-28T08:58:12Z',
    outcome: 'accepted', upstreamStatus: 200, durationMs: 12, messageId: 'm'.repeat(64), unresolved: false,
  }))
  let release = () => {}
  let hold = Promise.resolve()
  await page.route('**/api/relay/deliveries?*', async (route) => {
    const current = Number(new URL(route.request().url()).searchParams.get('page'))
    await hold
    await route.fulfill({ json: { items: all.slice((current - 1) * 50, current * 50), total: 120, page: current, pageSize: 50, retentionDays: 14 } }).catch(() => {})
  })
  await page.goto('/relay')
  const summary = page.locator('#deliveries-summary')
  await expect(summary).toContainText('第 1／3 頁')
  await expectAccessible(page)
  await expectReflow(page)
  await page.getByRole('button', { name: '下一頁' }).press('Enter')
  await expect(summary).toContainText('第 2／3 頁')
  await expect(summary).toBeFocused()
  await tabTo(page, page.locator('#deliveries').getByRole('button', { name: /^複製訊息 ID/ }).first())
  await page.goBack()
  await expect(summary).toContainText('第 1／3 頁')

  hold = new Promise((resolve) => { release = resolve })
  await page.getByLabel('結果', { exact: true }).selectOption({ label: 'ntfy 已接受' })
  await visit(page, '設定')
  await expect(page.getByRole('heading', { level: 1, name: '設定' })).toBeFocused()
  release()
  await page.waitForTimeout(300)
  await expect(page.getByRole('heading', { level: 1, name: '設定' })).toBeFocused()
  await expect(page.locator('#deliveries')).toHaveCount(0)
})

test('登入失效時清除內容，重新登入後不重播操作', async ({ page, relayAdmin, consoleErrors }) => {
  await signIn(page, relayAdmin.address, '/relay?result=accepted', 'Webhook 轉送')
  await expect(page.getByRole('heading', { name: '已暫停' })).toBeVisible()
  const sent: string[] = []
  page.on('request', (request) => { if (request.method() === 'POST' && request.url().includes('/api/relay/')) sent.push(new URL(request.url()).pathname) })
  await page.context().clearCookies()
  await page.getByRole('button', { name: '恢復轉送' }).press('Enter')
  await expect(page.getByLabel('管理員密碼')).toBeVisible()
  await expect(page.locator('#deliveries')).toHaveCount(0)
  expect(consoleErrors.splice(0).every((error) => error.includes('401'))).toBe(true)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await expect(page.getByRole('heading', { name: '已暫停' })).toBeVisible()
  expect(new URL(page.url()).search).toBe('?result=accepted')
  expect(sent).toEqual(['/api/relay/resume'])
  expect(await relayAdmin.post('{"text":"CE_EVENT_TEXT"}')).toBe(503)
})
