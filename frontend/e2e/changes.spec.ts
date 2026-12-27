import { expect } from '@playwright/test'
import { readFile } from 'node:fs/promises'
import { expectAccessible, expectFocusVisible, tabTo, test } from './fixtures'

const newPassword = 'e2e-new-password'

test.beforeEach(async ({ page, context, signedIn, ntfy }) => {
  ntfy.reset()
  // 後台兩秒內共用上一次的查詢；等它過期，畫面才會是還原後的內容。
  await page.waitForTimeout(2000)
  await context.addCookies(signedIn.cookies)
})

test('只用鍵盤建立帳號、授權、移除並刪除', async ({ page, ntfy }, info) => {
  const shot = (name: string) => page.screenshot({ path: `../artifacts/e2e/${info.project.name}-${name}.png` })
  await page.goto('/accounts')
  await page.getByRole('button', { name: '建立帳號' }).focus()
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('帳號名稱', { exact: true })).toBeFocused()
  await page.keyboard.type('grafana-test')
  await tabTo(page, page.getByLabel('新密碼'))
  await page.keyboard.type(newPassword)
  await expectAccessible(page)
  await shot('建立帳號')
  await page.keyboard.press('Enter')
  await expect(page.getByText('已完成')).toBeVisible()
  await expectAccessible(page)

  await page.locator('summary', { hasText: 'grafana-test' }).focus()
  await page.keyboard.press('Enter')
  await tabTo(page, page.getByRole('button', { name: '為 grafana-test 新增規則' }))
  await page.keyboard.press('Enter')
  await page.keyboard.type('lab-alerts')
  await tabTo(page, page.getByRole('radio', { name: '讀寫' }))
  await page.keyboard.press('ArrowDown')
  await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('radio', { name: '唯寫' })).toBeChecked()
  await expectAccessible(page)
  await shot('新增規則')
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '移除 grafana-test 對 lab-alerts 的規則' })).toBeVisible()

  await page.getByRole('button', { name: '移除 grafana-test 對 lab-alerts 的規則' }).focus()
  await page.keyboard.press('Enter')
  await expect(page.getByText('改為套用預設權限：拒絕')).toBeVisible()
  await expect(page.getByRole('button', { name: '取消' })).toBeFocused()
  await expectFocusVisible(page)
  await expectAccessible(page)
  await shot('移除規則')
  // Esc 等同取消，焦點回到原本的按鈕。
  await page.keyboard.press('Escape')
  await expect(page.getByRole('button', { name: '移除 grafana-test 對 lab-alerts 的規則' })).toBeFocused()
  await page.keyboard.press('Enter')
  await page.getByRole('button', { name: '移除規則' }).click()
  await expect(page.getByText('已完成')).toBeVisible()

  await page.getByRole('button', { name: '刪除帳號：grafana-test' }).click()
  await page.getByLabel('輸入帳號名稱以確認').fill('grafana-tes')
  await page.keyboard.press('Enter')
  await expect(page.getByText('大小寫也必須相同')).toBeVisible()
  await expectAccessible(page)
  await shot('刪除帳號')
  await page.getByLabel('輸入帳號名稱以確認').fill('grafana-test')
  await page.keyboard.press('Enter')
  await expect(page.locator('summary', { hasText: 'grafana-test' })).toHaveCount(0)

  expect(ntfy.writes).toEqual(['POST /v1/users', 'PUT /v1/users/access', 'DELETE /v1/users/access', 'DELETE /v1/users'])
  await page.getByRole('link', { name: '操作紀錄' }).click()
  await expect(page.getByRole('main').getByRole('listitem').first()).toContainText('刪除帳號')
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-操作紀錄.png`, fullPage: true })
})

test('兩個分頁修改同一條規則時，後送出的不會覆寫', async ({ page, context, ntfy, consoleErrors }) => {
  const other = await context.newPage()
  for (const tab of [page, other]) {
    await tab.goto('/accounts')
    await tab.locator('summary', { hasText: 'ups' }).click()
    await tab.getByRole('button', { name: '為 ups 新增規則' }).click()
    await tab.getByLabel('主題名稱').fill('todo')
  }
  await other.getByRole('radio', { name: '唯讀' }).check()
  await other.getByRole('button', { name: '儲存權限' }).click()
  await expect(other.getByText('已完成')).toBeVisible()
  await page.getByRole('radio', { name: '讀寫' }).check()
  await page.getByRole('button', { name: '儲存權限' }).click()
  await expect(page.getByRole('alert')).toContainText('沒有覆寫')

  await page.getByRole('button', { name: '關閉並重新整理' }).click()
  await expect(page.getByRole('button', { name: '變更 ups 對 todo 的權限' })).toBeVisible()
  expect(ntfy.writes).toHaveLength(1)
  // 瀏覽器會自動記錄 409，屬於這個情境的正常結果。
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('409')])
})

test('逾時且無法核對時顯示未知與追蹤碼，只送出一次', async ({ page, ntfy }, info) => {
  await page.goto('/accounts')
  await page.locator('summary', { hasText: 'ups' }).click()
  await page.getByRole('button', { name: '重設密碼：ups' }).click()
  await page.getByLabel('新密碼').fill(newPassword)
  ntfy.silent = true
  await page.getByRole('button', { name: '重設密碼', exact: true }).click()
  await expect(page.getByText('正在處理…')).toBeVisible()
  // 瀏覽器只允許攔截第一次 Esc，連按時會強制關閉，仍必須看得到結果。
  for (let i = 0; i < 3; i++) await page.keyboard.press('Escape')
  await expect(page.getByRole('dialog')).toBeVisible()

  await expect(page.getByText('結果未知')).toBeVisible({ timeout: 8000 })
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-結果未知.png` })
  const code = await page.getByText('追蹤碼').locator('span').innerText()
  expect(ntfy.writes).toEqual(['PUT /v1/users'])

  await page.getByRole('link', { name: code }).press('Enter')
  await expect(page.getByLabel('追蹤碼')).toHaveValue(code)
  await page.getByLabel('帳號', { exact: true }).fill('ups')
  await page.getByLabel('帳號', { exact: true }).press('Enter')
  await expect(page).toHaveURL(/account=ups/)
  await page.getByLabel('只看需要核對的項目').check()
  await expect(page.getByRole('main').getByRole('listitem').filter({ hasText: code })).toContainText('未知，需要核對')
  await expect(page).toHaveURL(/unresolved=true/)
  await page.getByRole('link', { name: '查看詳情' }).press('Enter')
  await page.waitForURL(/\/audit\/\d+/)
  await page.reload()
  await expect(page.getByText('原始結果：未知，需要核對')).toBeVisible()
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await page.getByRole('button', { name: '未生效' }).press('Enter')
  await expect(page.getByRole('button', { name: '取消' })).toBeFocused()
  await expectAccessible(page)
  expect(await page.getByRole('dialog').evaluate(el => el.scrollWidth - el.clientWidth)).toBe(0)
  await tabTo(page, page.getByRole('button', { name: '確認儲存' }))
  await page.keyboard.press('Enter')
  await expect(page.getByText(/未生效 · admin/)).toBeVisible()
  await expect(page.getByText('原始結果：未知')).toBeVisible()
  await page.getByRole('link', { name: '返回操作紀錄' }).press('Enter')
  await expect(page.getByText('沒有需要核對的項目。')).toBeVisible()
  await page.getByLabel('只看需要核對的項目').uncheck()
  await expect(page.getByText('人工核對：未生效')).toBeVisible()
  for (const format of ['csv', 'json']) {
    const ready = page.waitForEvent('download')
    await page.getByRole('button', { name: `下載 ${format.toUpperCase()}` }).press('Enter')
    const file = await ready
    expect(file.suggestedFilename()).toBe(`audit.${format}`)
    const content = await readFile(await file.path(), 'utf8')
    expect(content).toContain(code)
    expect(content).toContain('notApplied')
    expect(content).not.toContain(newPassword)
    await file.delete()
  }
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0)
  expect(ntfy.writes).toEqual(['PUT /v1/users'])
})

test('放大文字後表單與操作紀錄沒有橫向捲動', async ({ page }) => {
  await page.goto('/accounts')
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await page.locator('summary', { hasText: 'ups' }).click()
  await page.getByRole('button', { name: '為 ups 新增規則' }).click()
  const dialog = page.getByRole('dialog')
  expect(await dialog.evaluate((element) => [element.scrollWidth - element.clientWidth, document.documentElement.scrollWidth - document.documentElement.clientWidth])).toEqual([0, 0])
  await page.getByRole('button', { name: '取消' }).click()

  await page.goto('/audit')
  await expect(page.getByRole('main').getByRole('listitem').first()).toBeVisible()
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
})
