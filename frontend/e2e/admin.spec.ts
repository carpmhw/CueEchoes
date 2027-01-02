import { expect, type Page } from '@playwright/test'
import { expectAccessible, expectFocusVisible, openSignOut, password, tabTo, test } from './fixtures'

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
    const responses: string[] = []
    second.on('response', response => {
      const path = new URL(response.url()).pathname
      if (path === '/api/session' || path === '/api/audit') responses.push(`${response.request().method()} ${path} ${response.status()}`)
    })
    const menu = second.getByRole('button', { name: '選單' })
    if (await menu.isVisible()) await menu.click()
    await second.locator('a[href="/audit"]:visible').first().click()
    await expect(second.getByLabel('管理員密碼')).toBeVisible()
    await second.getByLabel('管理員密碼').fill(next)
    await second.keyboard.press('Enter')
    await expect(second.getByLabel('只看需要核對的項目')).toBeVisible()
    expect(responses.slice(0, 3)).toEqual(['GET /api/audit 401', 'GET /api/session 200', 'POST /api/session 204'])
    expect(responses.filter(line => line.startsWith('POST'))).toHaveLength(1)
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

test('只用鍵盤以設定碼建立管理員', async ({ page, browser, freshAdmin, consoleErrors }, info) => {
  const { address, setupCode } = freshAdmin
  await page.emulateMedia({ colorScheme: 'light' })
  await page.goto(`${address}/settings`)
  await expect(page).toHaveURL(`${address}/setup`)
  await expect(page.getByLabel('設定碼')).toBeFocused()
  await expect(page.getByText('先停止後台並核對資料位置')).toBeInViewport()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-首次設定-淺色.png`, fullPage: true })

  await page.keyboard.type('AAAA-AAAA-AAAA')
  await tabTo(page, page.getByLabel('管理員密碼'))
  await page.keyboard.type(password)
  await tabTo(page, page.getByLabel('確認密碼'))
  await page.keyboard.type(password)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('alert')).toContainText('設定碼不正確')
  await expect(page.getByLabel('設定碼')).toBeFocused()
  await expectFocusVisible(page)
  await page.emulateMedia({ colorScheme: 'dark' })
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-首次設定-深色.png`, fullPage: true })
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('400')])

  await page.keyboard.press('ControlOrMeta+A')
  await page.keyboard.type(setupCode)
  await tabTo(page, page.getByRole('button', { name: '建立管理員' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '總覽' })).toBeFocused()
  const stored = await page.evaluate(() => document.cookie + JSON.stringify(localStorage) + JSON.stringify(sessionStorage) + JSON.stringify(history.state))
  for (const secret of [password, setupCode]) expect(stored.includes(secret)).toBe(false)

  // 設定只有一次，其他裝置改用剛才的密碼登入。
  const second = await browser.newPage({ ignoreHTTPSErrors: true })
  try {
    await second.goto(`${address}/setup`)
    await expect(second).toHaveURL(`${address}/login`)
    await second.getByLabel('管理員密碼').fill(password)
    await second.keyboard.press('Enter')
    await expect(second.getByRole('heading', { name: '總覽' })).toBeVisible()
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

  await tabTo(page, await openSignOut(page))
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

  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  expect(await overflow()).toBeLessThanOrEqual(0)
  await tabTo(page, await openSignOut(page))
  await expect(page.getByRole('button', { name: '登出' })).toBeInViewport({ ratio: 1 })
  expect(await overflow()).toBeLessThanOrEqual(0)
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

/** 目前視窗寬度下顯示的是手機選單還是側欄。 */
const isNarrow = (page: Page) => page.getByRole('button', { name: '選單', exact: true }).isVisible()

test('選單取消後焦點回到原按鈕，切頁後移到新頁標題', async ({ page, context, signedIn }, info) => {
  await context.addCookies(signedIn.cookies)
  await page.goto('/accounts/ups/tokens')
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
  test.skip(!await isNarrow(page), '側欄不需要選單')
  await page.evaluate(() => { document.documentElement.style.cssText = 'font-size: 200%; letter-spacing: 0.12em' })
  const trigger = page.getByRole('button', { name: '選單', exact: true })
  const menu = page.getByRole('dialog', { name: '選單' })

  await tabTo(page, trigger)
  await page.keyboard.press('Enter')
  await expect(menu).toBeVisible()
  expect(await menu.evaluate((element) => element.contains(document.activeElement))).toBe(true)
  await page.keyboard.press('Escape')
  await expect(menu).toBeHidden()
  await expect(trigger).toBeFocused()

  await page.keyboard.press('Enter')
  await expect(menu.getByRole('link', { name: '帳號', exact: true })).toHaveAttribute('aria-current', 'true')
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-選單.png` })
  await tabTo(page, menu.getByRole('link', { name: '主題與規則' }))
  await page.keyboard.press('Enter')
  await expect(menu).toBeHidden()
  await expect(page.getByRole('heading', { level: 1, name: '主題與規則' })).toBeFocused()
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
})

test('選單開啟時跨過斷點，會關閉並保留焦點', async ({ page, context, signedIn }) => {
  await context.addCookies(signedIn.cookies)
  await page.setViewportSize({ width: 600, height: 800 })
  await page.goto('/settings')
  await page.getByRole('button', { name: '選單', exact: true }).click()
  await expect(page.getByRole('dialog')).toBeVisible()
  await page.setViewportSize({ width: 1000, height: 800 })
  await expect(page.getByRole('dialog')).toBeHidden()
  await expect(page.getByRole('heading', { level: 1, name: '設定' })).toBeFocused()
  await expect(page.getByRole('button', { name: '登出' })).toBeInViewport({ ratio: 1 })
})

test('只用鍵盤收合側欄並切換頁面，跳到主要內容仍可用', async ({ page, context, signedIn }, info) => {
  await context.addCookies(signedIn.cookies)
  await page.goto('/audit?unresolved=true')
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
  await page.keyboard.press('Tab')
  await expect(page.getByRole('link', { name: '跳到主要內容' })).toBeFocused()
  await expectFocusVisible(page)
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(/\/audit\?unresolved=true/)
  expect(await page.evaluate(() => document.getElementById('content')!.contains(document.activeElement))).toBe(true)
  if (await isNarrow(page)) return

  await page.goto('/topics')
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
  await tabTo(page, page.getByRole('button', { name: '收合導覽' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '展開導覽' })).toBeFocused()
  const nav = page.getByRole('navigation', { name: '主要功能' })
  await expect(nav.getByRole('link')).toHaveCount(11)
  await expect(nav.getByRole('link', { name: '主題與規則' })).toHaveAttribute('aria-current', 'page')
  for (const colorScheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme })
    await expectAccessible(page)
    await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-收合導覽-${colorScheme}.png` })
  }
  // 入口超過畫面高度時，最後一個入口捲動後仍要完整露出，不被收合與登出蓋住。
  await nav.getByRole('link', { name: '設定' }).focus()
  await expect(nav.getByRole('link', { name: '設定' })).toBeInViewport({ ratio: 1 })
  await expect(page.getByRole('button', { name: '登出' })).toBeInViewport({ ratio: 1 })
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-收合導覽-最後入口.png` })
  await page.reload()
  await expect(page.getByRole('button', { name: '展開導覽' })).toBeVisible()
  await tabTo(page, nav.getByRole('link', { name: '帳號', exact: true }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { level: 1, name: '帳號' })).toBeFocused()
})

test('只用鍵盤搜尋並前往主題，Esc 回到原焦點', async ({ page, context, signedIn, ntfy }, info) => {
  ntfy.reset()
  await context.addCookies(signedIn.cookies)
  await page.goto('/settings')
  const { antiforgeryToken } = await (await page.request.get('/api/session')).json()
  const headers = { 'X-CSRF-TOKEN': antiforgeryToken }
  expect((await page.request.put('/api/topics/lab-search', { headers, data: { description: '搜尋測試' } })).ok()).toBe(true)
  const search = page.getByRole('dialog', { name: '搜尋' })
  const field = search.getByRole('combobox')

  await tabTo(page, page.getByRole('button', { name: '搜尋' }))
  await page.keyboard.press('Enter')
  await expect(field).toBeFocused()
  await expect(search.getByRole('option', { name: 'lab-search' })).toBeVisible()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-搜尋.png` })
  await page.keyboard.press('Escape')
  await expect(search).toBeHidden()
  await expect(page.getByRole('button', { name: '搜尋' })).toBeFocused()

  await page.keyboard.press('Control+k')
  await page.evaluate(() => { document.documentElement.style.cssText = 'font-size: 200%; letter-spacing: 0.12em' })
  await page.keyboard.type('LAB-SEA')
  await expect(search.getByRole('option')).toHaveCount(1)
  expect(await page.evaluate(() => document.querySelector('[role=dialog]')!.scrollWidth - document.querySelector('[role=dialog]')!.clientWidth)).toBeLessThanOrEqual(0)
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL('/topics')
  await expect(page.locator('[data-name="lab-search"]')).toBeFocused()
  await expect(search).toBeHidden()
  expect((await page.request.delete('/api/topics/lab-search', { headers })).ok()).toBe(true)
})

test('未送出的密碼不阻擋登出與工作階段失效，也不留下內容', async ({ page, isolatedAdmin, consoleErrors }) => {
  const draft = 'draft-new-password'
  const leftovers = () => page.evaluate(() => document.documentElement.outerHTML + JSON.stringify([{ ...localStorage }, { ...sessionStorage }, history.state]))
  await page.goto(`${isolatedAdmin}/login`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '總覽' })).toBeVisible()
  await page.goto(`${isolatedAdmin}/settings`)
  await page.getByLabel('新密碼', { exact: true }).fill(draft)
  const menu = page.getByRole('button', { name: '選單', exact: true })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('button', { name: '登出' }).click()
  await expect(page.getByLabel('管理員密碼')).toBeFocused()
  expect((await leftovers()).includes(draft)).toBe(false)

  await page.keyboard.type(password)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '總覽' })).toBeVisible()
  // 每次回應都會重設 Cookie；等設定頁讀完再清除，晚到的回應才不會讓工作階段恢復有效。
  const loaded = page.waitForResponse('**/api/session/security')
  await page.goto(`${isolatedAdmin}/settings`)
  await page.getByLabel('新密碼', { exact: true }).fill(draft)
  await (await loaded).finished()
  await page.context().clearCookies()
  // 開啟搜尋會讀取資料，收到 401 後立即回到登入頁，不詢問是否捨棄。
  await page.getByRole('button', { name: '搜尋' }).click()
  await expect(page.getByText('工作階段已結束，請重新登入。')).toBeVisible()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect((await leftovers()).includes(draft)).toBe(false)
  // 瀏覽器會自動記錄 401，屬於這個情境的正常結果。
  expect(consoleErrors.splice(0).every((message) => message.includes('401'))).toBe(true)
})
