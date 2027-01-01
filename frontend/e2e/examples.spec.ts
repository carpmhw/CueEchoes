import { readFile } from 'node:fs/promises'
import { expect, type Page } from '@playwright/test'
import cases from '../../examples/notifications/cases.json' with { type: 'json' }
import { expectAccessible, password, tabTo, test, visit } from './fixtures'

// 失敗時也不把通知內容存入截圖。
test.use({ screenshot: 'off' })
test.beforeEach(({ ntfy }) => ntfy.reset())

/** 每項使用獨立的後台，綁定、登錄與限流不會互相影響。 */
async function signIn(page: Page, address: string, path: string) {
  await page.goto(address + path)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  // 版面出現後才能判斷窄螢幕有沒有選單。
  await expect(page.getByRole('heading', { level: 1, name: path === '/' ? '總覽' : '測試通知' })).toBeVisible()
}

/** 整頁不可橫向捲動。 */
const overflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)

test('只用鍵盤載入、下載、切頁與取消，全程不連線到 ntfy', async ({ page, notificationAdmin, ntfy }, info) => {
  await signIn(page, notificationAdmin, '/')
  await visit(page, '通知範例')
  await expect(page.getByRole('heading', { level: 1, name: '通知範例' })).toBeFocused()
  await expectAccessible(page)
  const requests: string[] = []
  page.on('request', (request) => requests.push(new URL(request.url()).pathname))

  const open = page.getByRole('button', { name: '載入 Proxmox VE：備份失敗（error）' })
  await tabTo(page, open)
  await page.keyboard.press('Enter')
  const card = page.locator('#example-card')
  await expect(card.getByRole('heading', { level: 2 })).toBeFocused()
  await expect(card).toContainText('優先度 5')
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-通知範例.png`, fullPage: true })
  const downloading = page.waitForEvent('download')
  await tabTo(page, card.getByRole('button', { name: '下載 pve-error.json' }))
  await page.keyboard.press('Enter')
  const download = await downloading
  expect(download.suggestedFilename()).toBe('pve-error.json')
  expect(JSON.parse(await readFile(await download.path(), 'utf8'))).toEqual(cases.find(({ id }) => id === 'pve-error')!.payload)

  await page.context().grantPermissions(['clipboard-read', 'clipboard-write'])
  await card.getByRole('button', { name: /^複製 curl 指令/ }).press('Enter')
  await expect(card.getByText('已複製')).toBeVisible()
  const copied = await page.evaluate(() => navigator.clipboard.readText())
  expect(copied).toContain('"https://ntfy.example.com/cueechoes-test?template=ce-proxmox"')
  expect(copied).not.toContain(new URL(notificationAdmin).host)

  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  await page.evaluate(() => { document.documentElement.style.fontSize = '' })
  await card.getByRole('button', { name: '取消' }).press('Enter')
  await expect(open).toBeFocused()

  // 反例說明原因，不提供試送。
  await page.getByRole('button', { name: '載入 Alertmanager：反例：alerts 是空的' }).press('Enter')
  await expect(card).toContainText('alerts 沒有任何告警')
  await expect(card.getByRole('link', { name: '到測試通知試送' })).toHaveCount(0)
  await expectAccessible(page)
  expect(requests.filter((path) => path.startsWith('/api/'))).toEqual([])

  await page.getByRole('button', { name: '載入 Proxmox VE：備份失敗（error）' }).press('Enter')
  await card.getByRole('link', { name: '到通知模板編輯' }).press('Enter')
  await expect(page.getByRole('heading', { name: '新草稿' })).toBeFocused()
  await page.getByRole('button', { name: '檢查與預覽' }).press('Enter')
  await expect(page.locator('#template-preview')).toContainText('[PVE] 備份失敗')
  await expect(page.locator('#template-preview')).toContainText('優先度 5')
  await expectAccessible(page)
  await visit(page, '通知範例')
  await page.getByRole('button', { name: '捨棄修改' }).click()
  await expect(page.getByRole('heading', { level: 1, name: '通知範例' })).toBeFocused()
  expect(ntfy.writes).toEqual([])
})

test('試送頁在送出前攔截改壞的範例，登入失效後清除', async ({ page, notificationAdmin, ntfy, consoleErrors }) => {
  await signIn(page, notificationAdmin, '/test?example=alertmanager-firing')
  const editor = page.locator('#template-json')
  await expect(page.getByText('已帶入範例「Alertmanager：節點告警」')).toBeVisible()
  await expect(editor).toHaveValue(/DemoNode/)
  await page.getByRole('radio', { name: 'lab-alerts' }).check()
  const previews: string[] = []
  page.on('request', (request) => { if (request.url().endsWith('/template/preview')) previews.push(request.url()) })
  await editor.fill('{"status":"firing","receiver":"lab","alerts":[]}')
  const preview = page.getByRole('button', { name: '預覽模板' })
  await preview.press('Enter')
  await expect(editor).toBeFocused()
  await expect(page.getByRole('alert')).toContainText('與範例不相容：alerts 沒有任何告警')
  await expectAccessible(page)
  expect(previews).toEqual([])

  // 語法錯誤由後台指出位置，文字和相容性錯誤不同。
  await editor.fill('{\n!')
  await preview.press('Enter')
  await expect(page.getByRole('alert')).toContainText('第 2 行')
  await expect(page.getByRole('alert')).not.toContainText('不相容')
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('400')])

  await page.context().clearCookies()
  await editor.fill('{"status":"firing","title":"CE_SAMPLE_JSON"}')
  await page.locator('#template-reset').press('Enter')
  await editor.fill('{"note":"CE_SAMPLE_JSON"}')
  await preview.press('Enter')
  await expect(page.getByLabel('管理員密碼')).toBeVisible()
  await expect(editor).toHaveCount(0)
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('401')])
  expect(ntfy.writes).toEqual([])
})

test('根路徑範例指出空白的必填欄位，修正後送一次，退出後標題選填', async ({ page, notificationAdmin, ntfy }) => {
  await signIn(page, notificationAdmin, '/test?example=pve-root')
  const title = page.locator('#custom-title')
  const message = page.locator('#custom-message')
  const preview = page.getByRole('button', { name: '預覽通知' })
  const heading = page.getByRole('heading', { name: '自訂通知預覽' })
  await expect(message).toHaveValue('請檢查測試工作。')
  await page.getByRole('radio', { name: 'lab-alerts' }).check()
  const previews: string[] = []
  page.on('request', (request) => { if (request.url().endsWith('/custom/preview')) previews.push(request.url()) })

  // 完全空白由瀏覽器擋下，只有空格時由頁面說明。
  await title.fill('')
  await preview.press('Enter')
  await expect(title).toBeFocused()
  expect(await title.evaluate((input: HTMLInputElement) => input.validity.valueMissing)).toBe(true)
  await title.fill('  ')
  await preview.press('Enter')
  await expect(title).toBeFocused()
  await expect(page.getByRole('alert')).toContainText('範例的標題必填')
  await expect(title).toHaveAccessibleDescription(/範例的標題必填/)
  await expectAccessible(page)
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  await page.evaluate(() => { document.documentElement.style.fontSize = '' })
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  await title.fill('測試')
  await message.fill(' ')
  await preview.press('Enter')
  await expect(message).toBeFocused()
  await expect(page.getByRole('alert')).toContainText('範例的本文必填')
  expect(previews).toEqual([])

  await message.fill('內容')
  await preview.press('Enter')
  await expect(heading).toBeFocused()
  expect(ntfy.writes).toEqual([])
  await page.getByRole('button', { name: '確認發送' }).press('Enter')
  await expect(page.getByRole('heading', { name: 'lab-alerts 的測試結果' })).toBeFocused()
  expect(ntfy.writes).toEqual(['POST /'])

  await preview.press('Enter')
  await expect(heading).toBeFocused()
  const exit = page.getByRole('button', { name: '改用一般自訂通知' })
  await page.getByRole('heading', { level: 1 }).focus()
  await tabTo(page, exit)
  await page.keyboard.press('Enter')
  await expect(title).toBeFocused()
  await expect(heading).toHaveCount(0)
  await expect(exit).toHaveCount(0)
  await expect(title).toHaveValue('測試')
  await expect(message).toHaveValue('內容')
  await title.fill('')
  await preview.press('Enter')
  await expect(heading).toBeFocused()
  await expectAccessible(page)
  expect(previews).toHaveLength(3)
  expect(ntfy.writes).toEqual(['POST /'])
})

test('部署沒有開放時說明原因，放大文字後不橫向捲動', async ({ page, isolatedAdmin, ntfy }) => {
  await signIn(page, isolatedAdmin, '/test?example=pve-error')
  await expect(page.getByText(/TestNotifications__AllowTemplates/)).toBeVisible()
  await expectAccessible(page)
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  expect(ntfy.writes).toEqual([])
})

test('從建立收發帳號到換發與停用的完整流程，每一步只送出一次', async ({ page, notificationAdmin, ntfy }) => {
  test.slow()
  await signIn(page, notificationAdmin, '/')
  await visit(page, '測試通知')

  // 自動建立、驗證與啟用。
  await page.getByRole('button', { name: '管理設定' }).press('Enter')
  await page.getByLabel('允許主題').fill('lab-alerts')
  await page.getByRole('button', { name: '預覽差異' }).press('Enter')
  await expect(page.getByRole('heading', { name: '核對變更' })).toBeFocused()
  expect(ntfy.writes).toEqual([])
  await page.getByRole('button', { name: '確認執行' }).press('Enter')
  await expect(page.getByRole('heading', { name: '待驗證' })).toBeFocused()
  expect(ntfy.writes).toHaveLength(6)
  await page.getByRole('button', { name: '發送驗證通知到 lab-alerts' }).press('Enter')
  await expect(page.getByText(/後台已收到/)).toBeVisible()
  await expect(page.getByRole('button', { name: '啟用綁定' })).toBeEnabled()
  await page.getByRole('button', { name: '啟用綁定' }).press('Enter')
  await expect(page.getByRole('heading', { name: '收發設定 · 已啟用' })).toBeVisible()
  const sent = ['POST /']
  expect(ntfy.writes.slice(6)).toEqual(sent)

  /** 讀出這次結果的追蹤碼。 */
  const readCode = () => page.getByText(/^(測試碼|追蹤碼) /).getByRole('link').innerText()
  const codes: string[] = []
  const result = page.getByRole('heading', { name: 'lab-alerts 的測試結果' })

  // 基本測試。
  await page.getByRole('radio', { name: 'lab-alerts', exact: true }).check()
  await page.getByRole('button', { name: '發送測試' }).press('Enter')
  await expect(result).toBeFocused()
  await expect(page.getByText('已收到相同的測試碼')).toBeVisible()
  codes.push(await readCode())
  sent.push('POST /')

  // 根路徑範例帶到自訂通知，預覽後取消，再預覽並送出。
  await visit(page, '通知範例')
  await page.getByRole('button', { name: '載入 Proxmox VE：備份提醒（根路徑）' }).press('Enter')
  await page.getByRole('link', { name: '到測試通知，填入自訂通知' }).press('Enter')
  await expect(page.locator('#custom-message')).toHaveValue('請檢查測試工作。')
  await page.getByRole('radio', { name: 'lab-alerts', exact: true }).check()
  await page.getByRole('button', { name: '預覽通知' }).press('Enter')
  await expect(page.getByRole('heading', { name: '自訂通知預覽' })).toBeFocused()
  await expect(page.locator('#custom-preview')).toContainText('優先度 4，標籤：warning')
  expect(ntfy.writes.slice(6)).toEqual(sent)
  await page.getByRole('button', { name: '確認發送' }).press('Enter')
  await expect(result).toBeFocused()
  codes.push(await readCode())
  sent.push('POST /')

  // 命名模板範例先等待登錄，登錄後自動帶入。
  await visit(page, '通知範例')
  await page.getByRole('button', { name: '載入 Proxmox VE：備份失敗（error）' }).press('Enter')
  await page.getByRole('link', { name: '到測試通知試送' }).press('Enter')
  await expect(page.getByText('尚未登錄 ce-proxmox')).toBeVisible()
  await page.locator('summary').filter({ hasText: '自訂模板設定' }).press('Enter')
  await page.locator('#registration').fill('ce-proxmox')
  await page.getByRole('button', { name: '登錄名稱' }).press('Enter')
  await expect(page.locator('#template-json')).toHaveValue(/vm-101/)
  await page.getByRole('radio', { name: 'lab-alerts', exact: true }).check()
  await page.getByRole('button', { name: '預覽模板' }).press('Enter')
  await expect(page.getByRole('heading', { name: '送出摘要' })).toBeFocused()
  await expectAccessible(page)
  expect(ntfy.writes.slice(6)).toEqual(sent)
  await page.locator('#template-send').press('Enter')
  await expect(result).toBeFocused()
  await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
  codes.push(await readCode())
  sent.push('POST /lab-alerts')

  // 每次發送都能用追蹤碼找到，紀錄不含範例內容。
  expect(new Set(codes).size).toBe(3)
  await visit(page, '操作紀錄')
  const entries = page.getByRole('main').getByRole('listitem')
  for (const code of codes) await expect(entries.filter({ hasText: code })).toHaveCount(1)
  await expect(page.getByRole('main')).not.toContainText('vm-101')

  // 換發兩枚 Token，重新驗證後啟用，再停用。舊 Token 不會自動撤銷。
  await visit(page, '測試通知')
  await page.getByRole('button', { name: '管理設定' }).press('Enter')
  await page.getByRole('button', { name: '依目前綁定預覽換發' }).press('Enter')
  await expect(page.getByText(/共 2 項變更/)).toBeVisible()
  await page.getByRole('button', { name: '確認執行' }).press('Enter')
  await expect(page.getByRole('heading', { name: '待驗證' })).toBeFocused()
  await page.getByRole('button', { name: '發送驗證通知到 lab-alerts' }).press('Enter')
  await expect(page.getByText(/後台已收到/)).toBeVisible()
  await expect(page.getByRole('button', { name: '啟用綁定' })).toBeEnabled()
  await page.getByRole('button', { name: '啟用綁定' }).press('Enter')
  await expect(page.getByText('已啟用。舊 Token 保留在帳號頁')).toBeVisible()
  sent.push('POST /v1/users/tokens', 'POST /v1/users/tokens', 'POST /')
  expect(ntfy.writes.slice(6)).toEqual(sent)
  await page.getByRole('button', { name: '停用測試通知' }).press('Enter')
  await expect(page.getByRole('heading', { name: '收發設定 · 已停用' })).toBeVisible()
  await expect(page.getByText('目前不能發送測試')).toBeVisible()
  await expectAccessible(page)
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  expect(ntfy.writes.slice(6)).toEqual(sent)
  expect(ntfy.tokens).toHaveLength(4)
})
