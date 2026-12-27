import { expect } from '@playwright/test'
import { expectAccessible, tabTo, test } from './fixtures'

test.beforeEach(async ({ page, context, signedIn, ntfy }) => {
  ntfy.reset()
  // 後台兩秒內共用上一次的查詢；等它過期，畫面才會是還原後的內容。
  await page.waitForTimeout(2000)
  await context.addCookies(signedIn.cookies)
})

test('只用鍵盤發送測試，收到與沒收到分開顯示', async ({ page, ntfy }, info) => {
  const shot = (name: string) => page.screenshot({ path: `../artifacts/e2e/${info.project.name}-測試通知-${name}.png`, fullPage: true })
  await page.goto('/')
  await page.getByRole('link', { name: '測試通知', exact: true }).click()
  await expect(page.getByRole('heading', { level: 1, name: '測試通知' })).toBeFocused()
  await tabTo(page, page.getByRole('radio', { name: 'lab-alerts' }))
  await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('radio', { name: 'lab-home' })).toBeChecked()
  await expectAccessible(page)
  await page.keyboard.press('Enter')

  await expect(page.getByRole('heading', { name: 'lab-home 的測試結果' })).toBeFocused()
  await expect(page.getByText('已收到相同的測試碼')).toBeVisible()
  await expectAccessible(page)
  await shot('收到')
  const code = await page.getByText(/^測試碼 /).locator('span').innerText()

  ntfy.delivering = false
  await page.getByRole('button', { name: '發送測試' }).click()
  await expect(page.getByRole('button', { name: '正在等待收件…' })).toBeVisible()
  await expectAccessible(page)
  await expect(page.getByText('10 秒內沒有收到')).toBeVisible({ timeout: 15_000 })
  await expect(page.getByText('未驗證送達')).toBeVisible()
  await expect(page.getByText('已接受', { exact: true })).toBeVisible()
  await expectAccessible(page)
  await shot('沒收到')
  expect(ntfy.writes).toEqual(['POST /', 'POST /'])

  await page.getByRole('link', { name: '操作紀錄' }).click()
  const entries = page.getByRole('main').getByRole('listitem')
  await expect(entries.nth(0)).toContainText('未驗證送達')
  await expect(entries.nth(1)).toContainText(code)
  await expect(entries.nth(1)).toContainText('測試接收端已收到')
})

test('放大文字後測試頁沒有橫向捲動', async ({ page }) => {
  await page.goto('/test')
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await page.getByRole('radio', { name: 'lab-nas' }).check()
  await page.getByRole('button', { name: '發送測試' }).click()
  await expect(page.getByText('已收到相同的測試碼')).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
})
