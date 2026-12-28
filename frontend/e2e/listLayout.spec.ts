import { expect, type Locator, type Page } from '@playwright/test'
import { expectAccessible, tabTo, test, visit } from './fixtures'

test.beforeEach(async ({ page, context, signedIn, ntfy }) => {
  ntfy.reset()
  // 後台兩秒內共用上一次的查詢；等它過期，盤點才會是這項測試的內容。
  await page.waitForTimeout(2000)
  await context.addCookies(signedIn.cookies)
})

/** 沒有斷點可用的最長名稱。 */
const longest = 'n'.repeat(64)

/** 操作紀錄一筆的完整內容，各測試只改自己關心的欄位。 */
const entry = (id: number, changes = {}) => ({
  id, action: 'acl.set', username: 'ups', topic: 'lab-alerts', permission: 'write-only', token: null, outcome: 'succeeded', unresolved: false,
  received: null, review: null, startedAt: '2026-12-28T08:58:12Z', actor: 'admin', trackingId: `00000000000${id}`, ...changes,
})
const entries = [
  entry(1),
  entry(2, { action: 'users.create', topic: null, permission: null }),
  entry(3, { action: 'tokens.others.revoke', topic: null, permission: null, token: 'tk_…3e73 grafana' }),
  entry(4, { action: 'message.publish', permission: null, received: true }),
  entry(5, { username: longest, topic: longest, outcome: 'unknown', review: { decision: 'notApplied' } }),
]

/** 以固定的紀錄開啟操作紀錄頁；未知結果與人工核對若要真的產生，每筆都得等到逾時。 */
async function openAudit(page: Page) {
  await page.route('**/api/audit?*', (route) => route.fulfill({ json: { entries, next: null, retentionDays: 90 } }))
  await page.goto('/audit')
  await expect(records(page)).toHaveCount(entries.length)
}

const token = (tail: string, changes = {}) => ({ username: 'ups', token: `tk_${tail.padStart(29, '0')}`, label: 'grafana', expires: Math.floor(Date.now() / 1000) + 5 * 86_400, last_access: Math.floor(Date.now() / 1000) - 3 * 86_400, ...changes })

/** 主題登錄；只填用途的一筆，加上每欄都放到上限的一筆。 */
const topic = (name: string, changes = {}) => ({ name, description: '監控告警', serviceName: '', category: '', environment: '', importance: '', tags: [] as string[], publishers: [] as string[], subscribers: [] as string[], ...changes })
const topics = [
  topic('alerts', { serviceName: 'Grafana', category: '監控', environment: '正式', importance: 'high', tags: ['on-call'], publishers: ['grafana'], subscribers: ['phone'] }),
  topic('ci-builds'),
  topic(longest, { description: '用'.repeat(200), serviceName: 'S'.repeat(100), category: '類'.repeat(50), environment: 'e'.repeat(50), importance: 'low', tags: Array.from({ length: 20 }, (_, index) => `${index}`.padEnd(32, 't')), publishers: [longest], subscribers: [longest, 'phone'] }),
  topic('printer', { category: '居家' }),
]

/** 以固定的登錄開啟主題頁，不寫入共用的後台。 */
async function openTopics(page: Page) {
  await page.route('**/api/topics', (route) => route.fulfill({ json: topics }))
  await page.goto('/topics')
  await expect(page.locator('[data-topic]')).toHaveCount(topics.length)
}

const main = (page: Page) => page.getByRole('main')
const records = (page: Page) => main(page).locator('ul').last().getByRole('listitem')
const columns = (page: Page) => main(page).locator('[data-columns]')
const box = async (target: Locator) => (await target.boundingBox())!
/** 畫面上的文字範圍，不含元素撐滿欄位的空白。 */
const left = (target: Locator) => target.evaluate((element) => {
  const range = document.createRange()
  range.selectNodeContents(element)
  return Math.min(...[...range.getClientRects()].filter((rect) => rect.width > 1).map((rect) => rect.left))
})
const overflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)

/** 逐格比對欄名與內容的左緣，並確認內容沒有超出到下一欄。 */
async function expectAligned(page: Page, cells: Record<string, Locator>) {
  const heads = await columns(page).locator('span').evaluateAll((spans) => spans.map((span) => ({ name: span.textContent!, x: span.getBoundingClientRect().x })))
  for (const [name, cell] of Object.entries(cells)) {
    const index = heads.findIndex((head) => head.name === name)
    expect(index, `沒有「${name}」欄`).toBeGreaterThanOrEqual(0)
    expect(Math.abs(await left(cell) - heads[index]!.x), `${name} 的左緣`).toBeLessThanOrEqual(1)
    const { x, width } = await box(cell)
    expect(x + width, `${name} 的右緣`).toBeLessThanOrEqual((heads[index + 1]?.x ?? Infinity) + 1)
  }
}

test.describe('寬螢幕', () => {
  test.skip(({ isMobile }) => isMobile, '只在桌面專案驗證寬螢幕')

  for (const width of [1920, 2560]) {
    test(`操作紀錄、Token 與主題在 ${width}px 使用導覽右側的空間`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1080 })
      for (const path of ['/audit', '/tokens', '/topics']) {
        await page.goto(path)
        await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
        expect(await box(main(page)), path).toMatchObject({ x: 224, width: 1696 })
        expect(await overflow(page), path).toBeLessThanOrEqual(0)
      }
    })
  }

  test('切換到其他頁面時標題左緣不變，帳號與設定維持原本的寬度', async ({ page }) => {
    await page.setViewportSize({ width: 1920, height: 1080 })
    await page.goto('/audit')
    const title = (name: string) => page.getByRole('heading', { level: 1, name })
    const { x } = await box(title('操作紀錄'))
    for (const name of ['設定', '帳號']) {
      await visit(page, name)
      await expect(title(name)).toBeVisible()
      expect((await box(title(name))).x).toBe(x)
      expect((await box(main(page))).width).toBe(768)
    }
  })

  for (const width of [1920, 1280]) {
    test(`操作紀錄在 ${width}px 逐欄對齊，缺少的資料不會移位`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1080 })
      await openAudit(page)
      for (const [index, item] of entries.entries()) {
        const row = records(page).nth(index)
        await expectAligned(page, {
          時間: row.locator('time'),
          操作與帳號: row.locator('.font-bold'),
          ...(item.topic || item.token ? { '主題或 Token': row.getByText((item.topic ?? item.token)!, { exact: true }).last() } : {}),
          結果: row.locator('.result'),
          操作者: row.getByText(item.actor, { exact: true }),
          追蹤碼: row.getByText(item.trackingId, { exact: true }),
        })
      }
      expect(await overflow(page)).toBeLessThanOrEqual(0)
    })
  }

  // 系統字型的寬度各不相同；DejaVu Sans 是常見字型中偏寬的，沒有中文字型的 Linux 也會用到。
  for (const font of ['系統字型', 'DejaVu Sans']) test(`一般紀錄以${font}顯示時只佔一行，附帶結果與長名稱留在自己的欄位`, async ({ page }) => {
    await page.setViewportSize({ width: 1920, height: 1080 })
    await openAudit(page)
    if (font !== '系統字型') await page.evaluate((name) => { document.body.style.fontFamily = `"${name}", sans-serif` }, font)
    for (const index of [0, 1, 2]) expect((await box(records(page).nth(index))).height).toBeLessThan(56)
    // 換到下一行的帳號與動作對齊，結果的文字與同列其他文字在同一條線上。
    const wrapped = records(page).nth(4)
    expect(await left(wrapped.locator('.account'))).toBe(await left(wrapped.locator('.font-bold')))
    const baseline = (target: Locator) => target.evaluate((element) => {
      const mark = element.appendChild(document.createElement('span'))
      mark.style.cssText = 'display: inline-block; width: 0; height: 0'
      const { bottom } = mark.getBoundingClientRect()
      mark.remove()
      return bottom
    })
    expect(Math.abs(await baseline(wrapped.locator('.result p').first()) - await baseline(wrapped.locator('.font-bold')))).toBeLessThan(1)
    const result = await box(columns(page).getByText('結果'))
    const actor = await box(columns(page).getByText('操作者'))
    for (const text of ['測試接收端已收到', '人工核對：未生效']) {
      const { x, width } = await box(main(page).getByText(text))
      expect(Math.abs(x - result.x)).toBeLessThanOrEqual(1)
      expect(x + width).toBeLessThanOrEqual(actor.x)
    }
  })

  for (const [width, rows] of [[1920, 1], [1280, 2]] as const) {
    test(`操作紀錄的條件在 ${width}px 排成 ${rows} 列，日期與訊息完整可見`, async ({ page, consoleErrors }) => {
      await page.setViewportSize({ width, height: 1080 })
      await openAudit(page)
      const controls = main(page).locator('form').locator('input, select, button')
      const lines = new Set(await controls.evaluateAll((elements) => elements.map((element) => Math.round(element.getBoundingClientRect().bottom))))
      expect(lines.size).toBe(rows)
      for (const label of ['開始日期', '結束日期']) expect((await box(page.getByLabel(label))).width).toBeGreaterThanOrEqual(152)

      const download = page.getByRole('button', { name: '下載 CSV' })
      const check = await box(page.getByLabel('只看需要核對的項目'))
      const button = await box(download)
      expect(check.y).toBeGreaterThan(button.y)
      expect(check.y + check.height).toBeLessThan(button.y + button.height)

      await page.route('**/api/audit/export?*', (route) => route.fulfill({ status: 503 }))
      await download.click()
      await expect(main(page).getByRole('alert')).toBeVisible()
      expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('503')])
      await page.getByLabel('帳號').fill('lab')
      await expect(page.getByText('條件已變更，請先查詢再下載。')).toBeVisible()
      await expect(download).toBeDisabled()
    })
  }

  for (const width of [1920, 1280]) {
    test(`Token 在 ${width}px 逐欄對齊，備註表單跨欄且不影響其他筆`, async ({ page, ntfy }) => {
      const label = `layout-${width}`
      // 備註會留在後台的資料庫，各寬度使用不同的 Token。
      ntfy.tokens = [
        token(`a${width}`, { label }), token(`b${width}`, { label: '', expires: 0, last_access: 0 }),
        { ...token(`c${width}`, { label: longest }), provisioned: true } as ReturnType<typeof token>,
      ]
      await page.setViewportSize({ width, height: 1080 })
      await page.goto('/tokens')
      await expect(records(page)).toHaveCount(3)
      const cells = (row: Locator, use: string, tail: string, expiry: RegExp) => ({
        帳號: row.getByRole('link', { name: 'ups' }), 用途: row.getByText(use, { exact: true }), Token: row.getByText(`tk_…${tail}`), 到期: row.getByText(expiry),
      })
      const tail = (prefix: string) => `${prefix}${width}`.slice(-4)
      const named = records(page).filter({ hasText: label })
      const unnamed = records(page).filter({ hasText: '沒有填寫用途' })
      const managed = records(page).filter({ hasText: longest })
      await expectAligned(page, cells(named, label, tail('a'), /到期（剩/))
      await expectAligned(page, cells(unnamed, '沒有填寫用途', tail('b'), /^不到期$/))
      await expectAligned(page, cells(managed, longest, tail('c'), /到期（剩/))
      await expect(managed.getByText('由設定檔維護')).toBeVisible()
      if (width === 1920) for (const row of [named, unnamed]) expect((await box(row)).height).toBeLessThan(64)

      const before = await box(unnamed.getByRole('link', { name: 'ups' }))
      const edit = named.getByRole('button', { name: /^編輯備註/ })
      await edit.click()
      const note = page.getByLabel('備註', { exact: true })
      await expect(note).toBeFocused()
      const row = await box(named)
      const account = await box(named.getByRole('link', { name: 'ups' }))
      const field = await box(note)
      expect(field.y).toBeGreaterThan(account.y + account.height)
      expect(field.y + field.height).toBeLessThan(row.y + row.height)
      expect(field.x).toBe(row.x)
      expect(field.width).toBeLessThanOrEqual(688)
      expect((await box(unnamed.getByRole('link', { name: 'ups' }))).x).toBe(before.x)
      await page.getByRole('button', { name: '取消' }).click()
      await expect(edit).toBeFocused()

      await edit.click()
      await note.fill('x'.repeat(256))
      await page.getByRole('button', { name: '儲存備註' }).click()
      await expect(page.getByText('已儲存備註')).toBeVisible()
      await expect(edit).toBeFocused()
      await expectAligned(page, { ...cells(named, label, tail('a'), /到期（剩/), 備註: named.getByText('x'.repeat(256)) })
      expect(await overflow(page)).toBeLessThanOrEqual(0)
    })
  }

  for (const width of [1920, 1280]) {
    test(`主題在 ${width}px 逐欄對齊，未填與長內容都留在自己的欄位`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1080 })
      await openTopics(page)
      for (const item of topics) {
        const row = page.locator(`[data-name="${item.name}"]`)
        const cell = (index: number) => row.locator('dd').nth(index)
        await expectAligned(page, { 主題與用途: row.locator('p').first(), 服務與分類: cell(0), 環境與重要度: cell(1), 預期發送帳號: cell(2), 預期訂閱帳號: cell(3) })
        const last = await box(cell(3))
        const actions = await box(row.locator('.actions'))
        expect(last.x + last.width).toBeLessThanOrEqual(actions.x + 1)
        // 四項操作在寬螢幕排成一列，較窄時排成兩列。
        const lines = await row.locator('.actions').locator('button, a').evaluateAll((elements) => new Set(elements.map((element) => {
          const { top, bottom } = element.getBoundingClientRect()
          return Math.round((top + bottom) / 2)
        })).size)
        expect(lines).toBe(width === 1920 ? 1 : 2)
      }
      const plain = page.locator('[data-name="ci-builds"]')
      expect(await plain.getByText('未指定').count()).toBe(4)
      if (width === 1920) expect((await box(plain)).height).toBeLessThan(88)
      // 不必捲過表單就看得到清單。
      expect((await box(page.locator('[data-topic]').first())).y).toBeLessThan(500)
      expect(await overflow(page)).toBeLessThanOrEqual(0)
    })
  }

  test('兩種外觀都通過檢查，欄名不重複朗讀，焦點由左至右', async ({ page, ntfy }, info) => {
    ntfy.tokens = [token('dark')]
    await page.setViewportSize({ width: 1920, height: 1080 })
    for (const colorScheme of ['light', 'dark'] as const) {
      await page.emulateMedia({ colorScheme })
      await openAudit(page)
      await expect(columns(page)).toBeVisible()
      await expectAccessible(page)
      await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-寬版-操作紀錄-${colorScheme}.png`, fullPage: true })
      await page.goto('/tokens')
      await expect(columns(page)).toBeVisible()
      await expect(records(page)).toHaveCount(1)
      await expectAccessible(page)
      await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-寬版-Token-${colorScheme}.png`, fullPage: true })
      await openTopics(page)
      await expect(columns(page)).toBeVisible()
      await expectAccessible(page)
      await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-寬版-主題-${colorScheme}.png`, fullPage: true })
      const spoken = await page.locator('[data-name="alerts"]').ariaSnapshot()
      for (const label of ['標籤', '服務與分類', '環境與重要度', '預期發送帳號', '預期訂閱帳號']) expect(spoken).toContain(label)
      await page.getByRole('button', { name: '編輯 alerts' }).click()
      await expect(page.getByRole('dialog', { name: '編輯「alerts」' })).toBeVisible()
      await expectAccessible(page)
      await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-寬版-主題對話框-${colorScheme}.png` })
    }
    await page.goto('/tokens')
    await expect(records(page)).toHaveCount(1)
    expect(await records(page).first().ariaSnapshot()).toContain('最近使用')
    expect(await main(page).ariaSnapshot()).not.toContain('帳號 用途')

    await openAudit(page)
    const spoken = await records(page).first().ariaSnapshot()
    for (const label of ['操作者', '追蹤碼']) expect(spoken).toContain(label)
    expect(await main(page).ariaSnapshot()).not.toContain('操作與帳號')
    await page.getByRole('button', { name: '下載 JSON' }).focus()
    await tabTo(page, records(page).first().getByRole('button', { name: /^複製追蹤碼/ }))
    await page.keyboard.press('Tab')
    await expect(records(page).first().getByRole('link', { name: '查看詳情' })).toBeFocused()
  })
})

test('空間不足或放大文字時堆疊顯示，標籤看得見且沒有橫向捲動', async ({ page, ntfy, isMobile }, info) => {
  ntfy.tokens = [token(isMobile ? 'fone' : 'zoom', { label: longest })]
  /** 確認目前頁面已改為堆疊，且指定的標籤看得見。 */
  const expectStacked = async (labels: string[]) => {
    // 桌面專案以 1280px 放大文字，窄螢幕專案本身就是 320px。
    if (!isMobile) await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
    await expect(columns(page)).toBeHidden()
    for (const label of labels) expect((await box(records(page).last().getByText(label).first())).width).toBeGreaterThan(20)
    expect(await overflow(page)).toBeLessThanOrEqual(0)
  }
  await openAudit(page)
  await expectStacked(['操作者', '追蹤碼'])
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-堆疊-操作紀錄.png`, fullPage: true })
  await page.goto('/tokens')
  await expect(records(page)).toHaveCount(1)
  await expectStacked(['最近使用'])
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-堆疊-Token.png`, fullPage: true })

  await openTopics(page)
  if (!isMobile) await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await expect(columns(page)).toBeHidden()
  const row = page.locator('[data-name="alerts"]')
  for (const label of ['標籤', '服務與分類', '環境與重要度', '預期發送帳號', '預期訂閱帳號']) expect((await box(row.getByText(label, { exact: true }))).width).toBeGreaterThan(20)
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-堆疊-主題.png`, fullPage: true })

  // 對話框比畫面高，要能只用鍵盤捲到最後的按鈕。
  await row.getByRole('button', { name: '編輯 alerts' }).click()
  const dialog = page.getByRole('dialog', { name: '編輯「alerts」' })
  await expect(page.getByLabel('用途說明')).toBeFocused()
  // 已有補充資料時預設展開，標題仍在焦點順序內。
  await page.keyboard.press('Tab')
  await expect(dialog.locator('summary')).toBeFocused()
  for (const label of ['服務名稱', '分類', '環境', '重要度', '標籤', '預期發送帳號', '預期訂閱帳號']) {
    await page.keyboard.press('Tab')
    await expect(dialog.getByLabel(label, { exact: true })).toBeFocused()
    await expect(dialog.getByLabel(label, { exact: true })).toBeInViewport()
  }
  await tabTo(page, dialog.getByRole('button', { name: '取消' }))
  expect(await dialog.evaluate((element) => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0)
  expect(await overflow(page)).toBeLessThanOrEqual(0)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-堆疊-主題對話框.png` })
  await page.keyboard.press('Enter')
  await expect(row.getByRole('button', { name: '編輯 alerts' })).toBeFocused()
})
