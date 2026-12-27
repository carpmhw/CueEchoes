import { expect, type Page } from '@playwright/test'
import { expectAccessible, password, tabTo, test } from './fixtures'

const background = (page: Page) => page.evaluate(() => getComputedStyle(document.body).backgroundColor)

test('改密後兩台裝置均須重新登入', async ({ browser, page, isolatedAdmin }) => {
  const second = await browser.newPage({ ignoreHTTPSErrors: true })
  try {
    for (const device of [page, second]) {
      await device.goto(`${isolatedAdmin}/settings`)
      await device.getByLabel('管理員密碼').fill(password)
      await device.keyboard.press('Enter')
      await expect(device.getByRole('heading', { name: '設定' })).toBeVisible()
    }
    await expect(page.locator('time')).toContainText('GMT+8')
    for (const colorScheme of ['light', 'dark'] as const) {
      await page.emulateMedia({ colorScheme })
      await expectAccessible(page)
    }
    const next = `new-${password}`
    await tabTo(page, page.getByLabel('現用密碼'))
    await page.keyboard.type(password)
    await tabTo(page, page.getByLabel('新密碼', { exact: true }))
    await page.keyboard.type(next)
    await tabTo(page, page.getByLabel('確認新密碼'))
    await page.keyboard.type(next)
    await page.keyboard.press('Enter')
    await expect(page.getByRole('status')).toContainText('密碼已更換')
    await expect(page.getByLabel('管理員密碼')).toHaveValue('')
    await second.reload()
    await expect(second.getByLabel('管理員密碼')).toBeVisible()
    await page.keyboard.type(next)
    await page.keyboard.press('Enter')
    await expect(page.getByRole('heading', { name: '總覽' })).toBeVisible()
    for (const device of [page, second]) {
      const stored = await device.evaluate(() => document.cookie + JSON.stringify(localStorage) + JSON.stringify(sessionStorage))
      expect(stored.includes(password)).toBe(false)
    }
  } finally {
    await second.close()
  }
})

test('只用鍵盤登入、切換主題並登出', async ({ page }, info) => {
  await page.emulateMedia({ colorScheme: 'light' })
  await page.goto('/settings')
  await expect(page.getByLabel('管理員密碼')).toBeFocused()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-登入-淺色.png` })

  await page.keyboard.type(password)
  await tabTo(page, page.getByRole('button', { name: '登入' }))
  await page.keyboard.press('Enter')

  await expect(page.getByRole('heading', { name: '設定' })).toBeFocused()
  await expectAccessible(page)
  const light = await background(page)

  await tabTo(page, page.getByRole('radio', { name: '跟隨系統' }))
  await page.keyboard.press('ArrowDown')
  await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('radio', { name: '深色' })).toBeChecked()
  expect(await background(page)).not.toBe(light)
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-設定-深色.png` })

  // 重新整理後仍登入，且記得選擇的主題。
  await page.reload()
  await expect(page.getByRole('radio', { name: '深色' })).toBeChecked()

  await tabTo(page, page.getByRole('button', { name: '登出' }))
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL('/login')
  await expect(page.getByLabel('管理員密碼')).toBeFocused()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-登入-深色.png` })

  await page.goBack()
  await expect(page.getByRole('heading', { name: '登入通知管理' })).toBeVisible()
})

test('放大文字後主要操作仍完整可見', async ({ page, context, signedIn }) => {
  await context.addCookies(signedIn.cookies)
  await page.goto('/')
  await expect(page.getByRole('heading', { name: '總覽' })).toBeVisible()

  // 等同使用者把瀏覽器文字放大到 200%。各裝置的字型寬度不同，加寬字距才不會只在字型較寬的裝置出錯。
  await page.evaluate(() => { document.documentElement.style.cssText = 'font-size: 200%; letter-spacing: 0.12em' })

  await expect(page.getByRole('button', { name: '登出' })).toBeInViewport({ ratio: 1 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
})

test('Cookie 不可被指令碼讀取，瀏覽器也沒有保存密碼或權杖', async ({ page, context, signedIn }) => {
  await context.addCookies(signedIn.cookies)
  await page.goto('/')
  await expect(page.getByRole('heading', { name: '總覽' })).toBeVisible()

  const cookies = await context.cookies()
  expect(cookies.map((cookie) => cookie.name).sort()).toEqual(['__Host-cueechoes', '__Host-cueechoes-csrf'])
  for (const cookie of cookies) expect(cookie).toMatchObject({ httpOnly: true, secure: true, sameSite: 'Strict' })
  // Vue Router 會在 sessionStorage 記錄捲動位置，因此比對內容而不是要求完全空白。
  const { readable, token } = await page.evaluate(async () => ({
    readable: document.cookie + JSON.stringify(localStorage) + JSON.stringify(sessionStorage),
    token: (await (await fetch('/api/session')).json()).antiforgeryToken as string,
  }))
  for (const secret of [password, token, ...cookies.map((cookie) => cookie.value)]) expect(readable.includes(secret)).toBe(false)
})
