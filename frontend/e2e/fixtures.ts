import AxeBuilder from '@axe-core/playwright'
import { spawn } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { once } from 'node:events'
import { createServer, type AddressInfo } from 'node:net'
import { createInterface } from 'node:readline'
import { expect, test as base, type BrowserContext, type Locator, type Page } from '@playwright/test'
import { startFakeNtfy, type FakeNtfy } from './fakeNtfy'

export const password = process.env.E2E_PASSWORD!

/** 啟動獨立的後台，沿用臨時部署腳本並由 Kestrel 配置空閒埠。設定碼只在記憶體，不印出也不寫入報告。 */
async function serveAdmin(name: string, settings: Record<string, string>, use: (admin: { address: string; setupCode: string }) => Promise<void>) {
  const server = spawn('bash', ['e2e/serve.sh'], {
    env: { ...process.env, E2E_PORT: '0', E2E_WRITES: 'false', CUEECHOES_LAB_RUN: `${process.env.CUEECHOES_LAB_RUN}-${name}`, ...settings },
    stdio: ['ignore', 'pipe', 'inherit'],
  })
  const stopped = once(server, 'exit')
  let setupCode = ''
  try {
    for await (const line of createInterface({ input: server.stdout })) {
      setupCode ||= line.match(/設定碼 (\S{4}-\S{4}-\S{4})/)?.[1] ?? ''
      const address = line.match(/Now listening on: (https:\/\/127\.0\.0\.1:\d+)/)
      if (address) {
        await use({ address: address[1]!, setupCode })
        return
      }
    }
    throw new Error('獨立後台無法啟動')
  } finally {
    server.kill('SIGTERM')
    await stopped
  }
}

/** 找一個目前沒有使用的埠。轉送的埠要寫在設定裡，不能交給系統在監聽時才決定。 */
async function findFreePort() {
  const server = createServer().listen(0, '127.0.0.1')
  await once(server, 'listening')
  const { port } = server.address() as AddressInfo
  server.close()
  await once(server, 'close')
  return port
}

interface TestFixtures {
  consoleErrors: string[]
  isolatedAdmin: string
  notificationAdmin: string
  relayAdmin: { address: string; post: (body: string, secret?: string) => Promise<number> }
  freshAdmin: { address: string; setupCode: string }
}

// 內容安全政策擋下資源、或程式出錯時畫面可能看似正常，因此每項測試都檢查主控台。
export const test = base.extend<TestFixtures, { signedIn: Awaited<ReturnType<BrowserContext['storageState']>>; ntfy: FakeNtfy }>({
  // 改密會清掉整個程序的票證，不能與其他測試共用。
  isolatedAdmin: ({}, use) => serveAdmin('password', {}, ({ address }) => use(address)),
  // 綁定與每分鐘試送配額都會跨分頁保留，每個驗收情境使用獨立資料庫。
  notificationAdmin: ({}, use) => serveAdmin('notifications', { E2E_WRITES: 'true' }, ({ address }) => use(address)),
  // 開啟轉送的後台；post 代替 Cloudflare 送出事件，不經過瀏覽器，傳回狀態碼。
  relayAdmin: async ({}, use) => {
    const port = await findFreePort()
    const secret = randomBytes(32).toString('base64url')
    await serveAdmin('relay', { E2E_RELAY_PORT: String(port), E2E_RELAY_SECRET: secret }, ({ address }) => use({
      address,
      post: async (body, value = secret) => (await fetch(`http://127.0.0.1:${port}/v1/webhooks/cloudflare`, { method: 'POST', headers: { 'Content-Type': 'application/json', 'cf-webhook-auth': value }, body })).status,
    }))
  },
  // 還沒有管理員的後台。
  freshAdmin: ({}, use) => serveAdmin('setup', { E2E_FIRST_SETUP: 'true' }, use),
  ntfy: [async ({}, use) => {
    const ntfy = await startFakeNtfy()
    await use(ntfy)
    await ntfy.stop()
  }, { scope: 'worker', auto: true }],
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
export async function tabTo(page: Page, target: Locator, key: 'Tab' | 'Shift+Tab' = 'Tab') {
  for (let i = 0; i < 30; i++) {
    await page.keyboard.press(key)
    await expectFocusVisible(page)
    if (await target.evaluate((element) => element === document.activeElement)) return
  }
  throw new Error('以 Tab 鍵移動不到目標')
}

/** 從主要導覽前往頁面。窄螢幕要先開啟選單。 */
export async function visit(page: Page, name: string) {
  const menu = page.getByRole('button', { name: '選單', exact: true })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('navigation', { name: '主要功能' }).getByRole('link', { name, exact: true }).click()
}

/** 取得登出按鈕。窄螢幕的登出放在選單內，以鍵盤先開啟選單。 */
export async function openSignOut(page: Page) {
  const menu = page.getByRole('button', { name: '選單', exact: true })
  if (await menu.isVisible()) {
    await tabTo(page, menu)
    await page.keyboard.press('Enter')
    await expect(page.getByRole('dialog', { name: '選單' })).toBeVisible()
  }
  return page.getByRole('button', { name: '登出' })
}

/** 焦點框夠粗、完整位於畫面內，且元素中心沒有被其他內容蓋住。 */
export async function expectFocusVisible(page: Page) {
  const focus = await page.evaluate(() => {
    const element = document.activeElement!
    const box = element.getBoundingClientRect()
    const style = getComputedStyle(element)
    const hit = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2)
    return {
      element: element.outerHTML.slice(0, 80),
      position: `${box.top}~${box.bottom} / ${innerHeight}，${box.left}~${box.right} / ${document.documentElement.clientWidth}`,
      outlined: style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) >= 2,
      inside: box.x >= 0 && box.y >= 0 && box.right <= document.documentElement.clientWidth && box.bottom <= innerHeight,
      uncovered: hit !== null && (element.contains(hit) || hit.contains(element)),
    }
  })
  expect(focus, `${focus.element} ${focus.position}`).toMatchObject({ outlined: true, inside: true, uncovered: true })
}

/** 沒有橫向捲動（行動裝置模式的 innerWidth 會隨內容變寬，不能當基準），並通過 WCAG A／AA 自動檢查（含文字對比）。 */
export async function expectAccessible(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  const { violations } = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
  expect(violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' | ')}`)).toEqual([])
}
