import AxeBuilder from '@axe-core/playwright'
import { expect, test as base, type BrowserContext, type Locator, type Page } from '@playwright/test'

const password = process.env.E2E_PASSWORD!

// 內容安全政策擋下資源、或程式出錯時畫面可能看似正常，因此每項測試都檢查主控台。
const test = base.extend<{ consoleErrors: string[] }, { signedIn: Awaited<ReturnType<BrowserContext['storageState']>> }>({
  // 登入限流每分鐘 5 次，不需要測登入流程的項目共用同一個工作階段。
  signedIn: [async ({ browser }, use, info) => {
    const { baseURL, ignoreHTTPSErrors } = info.project.use
    const page = await browser.newPage({ baseURL, ignoreHTTPSErrors })
    await page.goto('/login')
    await page.getByLabel('管理員密碼').fill(password)
    await page.getByRole('button', { name: '登入' }).click()
    await expect(page.getByRole('heading', { name: '總覽' })).toBeVisible()
    const state = await page.context().storageState()
    await page.close()
    await use(state)
  }, { scope: 'worker' }],
  consoleErrors: [async ({ page }, use) => {
    const errors: string[] = []
    page.on('console', (message) => message.type() === 'error' && errors.push(message.text()))
    page.on('pageerror', (error) => errors.push(String(error)))
    await use(errors)
    expect(errors).toEqual([])
  }, { auto: true }],
})

/** 只用鍵盤移到目標，途中每個焦點都必須看得見且沒有被遮住。 */
async function tabTo(page: Page, target: Locator) {
  for (let i = 0; i < 15; i++) {
    await page.keyboard.press('Tab')
    await expectFocusVisible(page)
    if (await target.evaluate((element) => element === document.activeElement)) return
  }
  throw new Error('以 Tab 鍵移動不到目標')
}

/** 焦點框夠粗、完整位於畫面內，且元素中心沒有被其他內容蓋住。 */
async function expectFocusVisible(page: Page) {
  const focus = await page.evaluate(() => {
    const element = document.activeElement!
    const box = element.getBoundingClientRect()
    const style = getComputedStyle(element)
    const hit = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2)
    return {
      element: element.outerHTML.slice(0, 80),
      outlined: style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) >= 2,
      inside: box.x >= 0 && box.y >= 0 && box.right <= document.documentElement.clientWidth && box.bottom <= innerHeight,
      uncovered: hit !== null && (element.contains(hit) || hit.contains(element)),
    }
  })
  expect(focus).toMatchObject({ outlined: true, inside: true, uncovered: true })
}

/** 沒有橫向捲動（行動裝置模式的 innerWidth 會隨內容變寬，不能當基準），並通過 WCAG A／AA 自動檢查（含文字對比）。 */
async function expectAccessible(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  const { violations } = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
  expect(violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' | ')}`)).toEqual([])
}

const background = (page: Page) => page.evaluate(() => getComputedStyle(document.body).backgroundColor)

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

  // 等同使用者把瀏覽器文字放大到 200%。
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })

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
