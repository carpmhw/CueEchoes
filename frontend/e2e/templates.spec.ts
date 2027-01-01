import { readFile } from 'node:fs/promises'
import { expect, type Page } from '@playwright/test'
import { expectAccessible, password, tabTo, test, visit } from './fixtures'

// 失敗時也不把草稿與範例資料存入截圖。
test.use({ screenshot: 'off' })
test.beforeEach(({ ntfy }) => ntfy.reset())

const yaml = `title: '[PVE] {{ .title }} CE_DRAFT_TEXT'\nmessage: '{{ .message }}'\npriority: '{{ if eq .severity "error" }}5{{ else if eq .severity "warning" }}4{{ else }}3{{ end }}'\n`

/** 每項使用獨立的後台，草稿與登錄不會互相影響。 */
async function signIn(page: Page, address: string, path = '/templates') {
  await page.goto(address + path)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await expect(page.getByRole('heading', { level: 1, name: '通知模板' })).toBeVisible()
}

/** 整頁不可橫向捲動。 */
const overflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)

/** 建立草稿並等到儲存完成。 */
async function create(page: Page, name: string, content = yaml) {
  await page.getByRole('button', { name: '新增草稿' }).click()
  await page.getByLabel('名稱', { exact: true }).fill(name)
  await page.getByLabel('YAML', { exact: true }).fill(content)
  await page.getByRole('button', { name: '建立草稿' }).click()
  await expect(page.getByRole('heading', { name: `草稿 ${name}` })).toBeVisible()
}

test('只用鍵盤複製、預覽、儲存與比對，全程不連線到 ntfy', async ({ page, notificationAdmin, ntfy, consoleErrors }) => {
  await signIn(page, notificationAdmin)
  ntfy.requests.length = 0
  await expectAccessible(page)
  await page.getByRole('heading', { level: 1 }).focus()
  await tabTo(page, page.getByRole('button', { name: '檢視 ce-proxmox' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '參考模板 ce-proxmox' })).toBeFocused()
  await expect(page.getByLabel('YAML', { exact: true })).not.toBeEditable()
  await expectAccessible(page)
  await tabTo(page, page.getByRole('button', { name: '複製成草稿' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '新草稿' })).toBeFocused()
  await tabTo(page, page.getByLabel('名稱', { exact: true }))
  await page.keyboard.type('my-proxmox')

  await tabTo(page, page.getByRole('button', { name: '載入範例 JSON' }))
  await page.keyboard.press('Enter')
  await tabTo(page, page.getByRole('button', { name: '檢查與預覽' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '檢查結果' })).toBeFocused()
  await expect(page.locator('#template-preview')).toContainText('[PVE] 備份提醒')
  await expect(page.locator('#template-preview')).toContainText('優先度 4')
  await expectAccessible(page)
  await tabTo(page, page.getByRole('button', { name: '建立草稿' }))
  await page.keyboard.press('Enter')
  await expect(page.getByText(/^已儲存修訂 1/)).toBeVisible()
  await expectAccessible(page)

  const editor = page.getByLabel('YAML', { exact: true })
  await editor.fill('title: CE_DRAFT_TEXT\nurl: CE_DRAFT_TEXT')
  await page.getByRole('button', { name: '儲存新修訂' }).press('Enter')
  await expect(editor).toBeFocused()
  await expect(page.getByRole('alert')).toContainText('第 2 行，第 1 欄')
  await expect(editor).toHaveAccessibleDescription(/第 2 行/)
  await expectAccessible(page)
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('400')])
  await editor.fill('title: CE_DRAFT_TEXT\n')
  await page.getByRole('button', { name: '儲存新修訂' }).press('Enter')
  await expect(page.getByText(/^已儲存修訂 2/)).toBeVisible()
  await page.getByRole('button', { name: '版本紀錄' }).press('Enter')
  await page.getByRole('button', { name: '比對修訂 1' }).press('Enter')
  await expect(page.getByRole('heading', { name: '修訂 1 的差異' })).toBeFocused()
  await expectAccessible(page)
  // 範例資料還在，回復前要先確認。
  await page.getByRole('button', { name: '回復修訂 1' }).press('Enter')
  const discard = page.getByRole('dialog', { name: '捨棄表單裡的修改？' })
  await expect(discard).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(discard).toHaveCount(0)
  await expect(editor).toBeFocused()
  await expect(editor).toHaveValue('title: CE_DRAFT_TEXT\n')
  await page.getByRole('button', { name: '回復修訂 1' }).press('Enter')
  await page.getByRole('button', { name: '捨棄修改' }).press('Enter')
  await expect(page.getByText(/^已由修訂 1 回復成修訂 3/)).toBeVisible()
  await expect(page.getByRole('heading', { name: '草稿 my-proxmox' })).toBeFocused()
  await expect(editor).toHaveValue(/if eq \.severity/)
  expect(ntfy.requests).toEqual([])
})

test('只有編輯區可以橫向捲動，放大兩倍仍可操作', async ({ page, notificationAdmin }) => {
  await signIn(page, notificationAdmin)
  await create(page, 'a'.repeat(64), `message: '${'CE_DRAFT_TEXT'.repeat(60)}'`)
  await page.getByLabel('範例 JSON（不會儲存）').fill(JSON.stringify({ x: 'CE_SAMPLE_JSON'.repeat(60) }))
  await page.getByRole('button', { name: '檢查與預覽' }).click()
  await expect(page.locator('#template-preview')).toBeVisible()
  await page.getByRole('button', { name: '版本紀錄' }).click()
  await page.getByRole('button', { name: '比對修訂 1' }).click()
  await expect(page.getByRole('heading', { name: '修訂 1 的差異' })).toBeFocused()
  for (const summary of ['安裝步驟', '服務設定範例']) await page.locator('summary').filter({ hasText: summary }).click()
  for (const size of ['100%', '200%']) {
    await page.evaluate((value) => { document.documentElement.style.fontSize = value }, size)
    await expectAccessible(page)
    const scrolling = await page.evaluate(() => [...document.querySelectorAll('main *')].filter((element) =>
      element.scrollWidth > element.clientWidth && ['auto', 'scroll'].includes(getComputedStyle(element).overflowX)).map((element) => element.id))
    expect(scrolling).toEqual(['template-yaml', 'template-payload'])
  }
})

test('兩個分頁同時編輯時保留輸入，離頁先確認，登出後清除', async ({ page, notificationAdmin, consoleErrors }) => {
  await signIn(page, notificationAdmin)
  await create(page, 'shared')
  const other = await page.context().newPage()
  await other.goto(`${notificationAdmin}/templates`)
  await other.getByRole('button', { name: '開啟 shared' }).click()
  await other.getByLabel('YAML', { exact: true }).fill('title: CE_DRAFT_TEXT other')
  await other.getByRole('button', { name: '儲存新修訂' }).click()
  await expect(other.getByText(/^已儲存修訂 2/)).toBeVisible()
  await other.close()

  const editor = page.getByLabel('YAML', { exact: true })
  await editor.fill('title: CE_DRAFT_TEXT mine')
  await page.getByRole('button', { name: '儲存新修訂' }).click()
  await expect(page.getByRole('alert')).toContainText('其他視窗')
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('409')])
  await expect(editor).toHaveValue('title: CE_DRAFT_TEXT mine')
  await page.getByRole('button', { name: '比對最新修訂' }).click()
  await expect(page.locator('#template-conflict [data-change=added]')).toContainText('mine')
  await expectAccessible(page)

  await editor.focus()
  await visit(page, '操作紀錄')
  await expect(page.getByRole('dialog', { name: '捨棄表單裡的修改？' })).toBeVisible()
  await page.getByRole('button', { name: '繼續編輯' }).press('Enter')
  await expect(editor).toBeFocused()
  const closing = page.waitForEvent('dialog')
  const reloading = page.reload().catch(() => {})
  const dialog = await closing
  expect(dialog.type()).toBe('beforeunload')
  await dialog.accept()
  await reloading
  await page.getByRole('button', { name: '開啟 shared' }).click()
  await expect(editor).toHaveValue('title: CE_DRAFT_TEXT other')
  await editor.fill('title: CE_DRAFT_TEXT unsaved')
  const menu = page.getByRole('button', { name: '選單', exact: true })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('button', { name: '登出' }).click()
  await expect(page.getByLabel('管理員密碼')).toBeVisible()
  expect(await page.content()).not.toContain('CE_DRAFT_TEXT')
})

test('匯入先檢視，匯出後重匯內容相同', async ({ page, notificationAdmin }) => {
  await signIn(page, notificationAdmin)
  const content = `title: "中文 \\"引號\\" CE_DRAFT_TEXT"\nmessage: |\n  第一行\n\n  {{ .x | upper }}\n`
  const pick = async (name: string, buffer: Buffer) => {
    const chooser = page.waitForEvent('filechooser')
    await page.getByRole('button', { name: '匯入檔案' }).press('Enter')
    await (await chooser).setFiles({ name, mimeType: 'application/yaml', buffer })
  }
  await pick('source-name.yaml', Buffer.from(content))
  await expect(page.getByRole('heading', { name: '匯入前檢視' })).toBeFocused()
  await expect(page.getByText('本機無法完整預覽')).toBeVisible()
  await expect(page.getByLabel('名稱', { exact: true })).toHaveValue('')
  await expectAccessible(page)
  await page.getByRole('button', { name: '取消匯入' }).press('Enter')
  await page.getByRole('button', { name: '捨棄修改' }).press('Enter')
  await expect(page.getByRole('button', { name: '匯入檔案' })).toBeFocused()
  await expect(page.getByText('本機草稿：0 份')).toBeVisible()

  await pick('source-name.yaml', Buffer.from(content))
  await page.getByLabel('名稱', { exact: true }).fill('imported')
  await page.getByRole('button', { name: '確認匯入' }).press('Enter')
  await expect(page.getByText(/^已儲存修訂 1/)).toBeVisible()
  const download = page.waitForEvent('download')
  await page.getByRole('button', { name: '匯出 imported.yml' }).press('Enter')
  const file = await download
  expect(file.suggestedFilename()).toBe('imported.yml')
  const bytes = await readFile((await file.path())!)
  expect(bytes.equals(Buffer.from(content))).toBe(true)
  await pick('imported.yml', bytes)
  // 前一份的內容與檢查結果相同，先確認已換成新的編輯區。
  await expect(page.getByRole('heading', { name: '匯入前檢視' })).toBeFocused()
  await expect(page.getByLabel('YAML', { exact: true })).toHaveValue(content)
  // 等自動檢查完成才結束，否則後台停止時會留下中斷的請求。
  await expect(page.getByText('本機無法完整預覽')).toBeVisible()
})

test('記錄安裝後到測試通知確認，改過草稿就撤下結果，封存前提示', async ({ page, notificationAdmin, ntfy }) => {
  await signIn(page, notificationAdmin)
  await create(page, 'ce-proxmox')
  await visit(page, '測試通知')
  await page.getByRole('radio', { name: '模板測試' }).check()
  await page.locator('summary').filter({ hasText: '自訂模板設定' }).click()
  await page.locator('#registration').fill('ce-proxmox')
  await page.getByRole('button', { name: '登錄名稱' }).press('Enter')
  await expect(page.getByText('已登錄名稱')).toBeVisible()

  await visit(page, '通知模板')
  await page.getByRole('button', { name: '開啟 ce-proxmox' }).click()
  const install = page.locator('#template-install')
  await page.getByRole('button', { name: '記錄已安裝修訂 1' }).press('Enter')
  await expect(install.getByText(/是修訂 1/)).toBeVisible()
  await expect(install.getByText('修訂 1 尚未驗證')).toBeVisible()
  await page.getByRole('link', { name: '發送到上游已安裝版本' }).click()
  await expect(page.locator('#template-name')).toHaveValue(/^[0-9a-f]{32}$/)
  await expect(page.getByRole('radio', { name: '模板測試' })).toBeChecked()
  await page.getByRole('radio', { name: 'lab-alerts' }).check()
  await page.locator('#template-json').fill('{"note":"CE_SAMPLE_JSON"}')
  await page.getByRole('button', { name: '預覽模板' }).press('Enter')
  await expect(page.locator('#template-send')).toBeVisible()
  expect(ntfy.writes).toEqual([])
  await page.locator('#template-send').press('Enter')
  await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
  expect(ntfy.writes).toEqual(['POST /lab-alerts'])

  await visit(page, '通知模板')
  await page.getByRole('button', { name: '開啟 ce-proxmox' }).click()
  await expect(install.getByText(/修訂 1 最近一次實測成功/)).toBeVisible()
  await page.getByLabel('YAML', { exact: true }).fill('title: CE_DRAFT_TEXT')
  await page.getByRole('button', { name: '儲存新修訂' }).click()
  await expect(install.getByText('修訂 2 尚未驗證')).toBeVisible()
  await expect(install.getByText(/先前的紀錄：修訂 1/)).toBeVisible()
  await page.getByRole('button', { name: '封存' }).press('Enter')
  const dialog = page.getByRole('dialog', { name: '封存「ce-proxmox」？' })
  await expect(dialog).toContainText('不會刪除 ntfy')
  await expectAccessible(page)
  await page.keyboard.press('Escape')
  await expect(page.getByRole('button', { name: '封存' })).toBeFocused()
  await page.keyboard.press('Enter')
  await dialog.getByRole('button', { name: '確認封存' }).press('Enter')
  await expect(page.getByText(/^已封存。/)).toBeVisible()
  await expect(page.getByLabel('YAML', { exact: true })).not.toBeEditable()
  expect(ntfy.writes).toEqual(['POST /lab-alerts'])
  await expectAccessible(page)
  expect(await overflow(page)).toBeLessThanOrEqual(0)
})
