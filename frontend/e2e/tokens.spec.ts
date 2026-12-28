import { expect, type Page } from '@playwright/test'
import { expectAccessible, tabTo, test } from './fixtures'

// 失敗截圖可能拍到剛建立的明文，圖片無法事後遮罩。
test.use({ screenshot: 'off' })

test.beforeEach(async ({ page, context, signedIn, ntfy }) => {
  ntfy.reset()
  // 後台兩秒內共用上一次的查詢；等它過期，畫面才會是還原後的內容。
  await page.waitForTimeout(2000)
  await context.addCookies(signedIn.cookies)
})

test('只用鍵盤建立與撤銷 Token，重新載入後找不到明文', async ({ page, ntfy }, info) => {
  const shot = (name: string) => page.screenshot({ path: `../artifacts/e2e/${info.project.name}-${name}.png` })
  const responses: { url: string; body: string }[] = []
  page.on('response', async (response) => {
    if (response.url().includes('/api/')) responses.push({ url: `${response.request().method()} ${response.url()}`, body: await response.text().catch(() => '') })
  })
  await page.goto('/accounts')
  await page.locator('summary', { hasText: 'ups' }).click()
  await page.getByRole('link', { name: '查看 ups 的 Token' }).click()
  await expect(page.getByRole('heading', { name: '「ups」的 Token' })).toBeFocused()

  await tabTo(page, page.getByRole('button', { name: '建立 Token' }))
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('用途')).toBeFocused()
  await page.keyboard.type('grafana')
  await tabTo(page, page.getByRole('radio', { name: '不到期' }))
  await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('radio', { name: '指定天數' })).toBeChecked()
  await tabTo(page, page.getByLabel('天數', { exact: true }))
  await page.keyboard.type('30')
  await expect(page.getByText(/約在 .+ 到期/)).toBeVisible()
  await expectAccessible(page)
  await shot('建立Token')
  await page.keyboard.press('Enter')

  await expect(page.getByRole('heading', { name: '立即保存這枚 Token' })).toBeFocused()
  const secret = ntfy.tokens[0]!.token
  await expect(page.getByRole('dialog')).toContainText(secret)
  await expectAccessible(page)
  // 截圖會留在報告，拍攝前先蓋住明文。
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-保存Token.png`, mask: [page.locator('dialog .select-all')] })
  for (let i = 0; i < 3; i++) await page.keyboard.press('Escape')
  await expect(page.getByRole('dialog')).toContainText(secret)
  await page.goBack()
  await expect(page).toHaveURL(/\/accounts\/ups\/tokens$/)
  expect(await page.getByRole('dialog').innerText().then((text) => text.includes(secret))).toBe(true)
  await page.getByRole('button', { name: '我已保存，關閉' }).click()
  await expect(page.getByText('已完成')).toBeVisible()

  await page.reload()
  await expect(page.getByRole('main').getByRole('listitem').filter({ hasText: 'grafana' })).toContainText(`tk_…${secret.slice(-4)}`)
  const kept = await page.evaluate(async () => JSON.stringify([
    document.documentElement.outerHTML, { ...localStorage }, { ...sessionStorage }, history.state, document.cookie, await caches.keys(), await indexedDB.databases(),
  ]))
  // 只比對是否出現，失敗訊息才不會印出明文。
  expect(kept.includes(secret)).toBe(false)
  expect(responses.filter((response) => response.body.includes(secret)).map((response) => new URL(response.url.split(' ')[1]!).pathname)).toEqual(['/api/users/ups/tokens'])
  expect(responses.filter((response) => response.body.includes(secret))[0]!.url).toMatch(/^POST /)
  await expectAccessible(page)
  await shot('Token清單')

  await page.getByRole('button', { name: /^撤銷 grafana/ }).focus()
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '取消' })).toBeFocused()
  await expectAccessible(page)
  await shot('撤銷Token')
  await page.getByRole('button', { name: '撤銷 Token' }).click()
  await expect(page.getByText('這個帳號沒有任何 Token。')).toBeVisible()
  expect(ntfy.tokens).toEqual([])
  expect(ntfy.writes).toEqual(['POST /v1/users/tokens', 'DELETE /v1/users/tokens'])
})

test('放大文字後 Token 頁與對話框沒有橫向捲動', async ({ page, ntfy }) => {
  ntfy.tokens = [{ username: 'ups', token: 'tk_00000000000000000000000000000', label: 'a-very-long-service-label-without-any-break-opportunity-at-all-64', expires: 0 }]
  await page.goto('/accounts/ups/tokens')
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  await expect(page.getByRole('button', { name: /^撤銷/ })).toBeVisible()
  expect(await overflow()).toBeLessThanOrEqual(0)
  const dialogOverflow = () => page.getByRole('dialog').evaluate((element) => element.scrollWidth - element.clientWidth)
  for (const name of [/^撤銷/, '建立 Token']) {
    await page.getByRole('button', { name }).click()
    expect(await dialogOverflow()).toBe(0)
    await page.getByRole('button', { name: '取消' }).click()
  }

  await page.getByRole('button', { name: '建立 Token' }).click()
  await page.getByLabel('用途').fill('grafana')
  await page.getByRole('radio', { name: '不到期' }).check()
  await page.getByRole('dialog').getByRole('button', { name: '建立 Token' }).click()
  await expect(page.getByRole('heading', { name: '立即保存這枚 Token' })).toBeFocused()
  expect(await dialogOverflow()).toBe(0)
  await page.getByRole('button', { name: '我已保存，關閉' }).click()
  await expect(page.getByText('已完成')).toBeVisible()
})

const old = { username: 'ups', token: 'tk_00000000000000000000000000old', label: 'grafana', expires: Math.floor(Date.now() / 1000) + 5 * 86_400, last_access: Math.floor(Date.now() / 1000) - 3 * 86_400 }
const other = { username: 'ups', token: 'tk_0000000000000000000000000kept', label: '', expires: 0 }
/** 等待人工驗證的換發引導。 */
const guide = (page: Page) => page.getByRole('region', { name: /切換使用端/ })

/** 只用鍵盤從舊的 Token 建立新的，停在顯示明文。 */
async function createReplacement(page: Page) {
  await page.getByRole('heading', { level: 1 }).focus()
  await tabTo(page, page.getByRole('button', { name: /^換發 grafana tk/ }))
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('用途')).toBeFocused()
  await page.keyboard.type('grafana-new')
  await tabTo(page, page.getByRole('radio', { name: '不到期' }))
  await page.keyboard.press('Space')
  await expectAccessible(page)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '立即保存這枚 Token' })).toBeFocused()
}

test('只用鍵盤篩選到期項目並維護備註', async ({ page, ntfy }, info) => {
  ntfy.tokens = [old, other, { ...other, username: 'nas-backup-server-with-a-long-name', token: `tk_${'managed'.padStart(29, '0')}`, label: 'backup' }]
  await page.goto('/tokens')
  const items = page.getByRole('main').locator('[data-token]')
  await expect(items).toHaveCount(3)
  await page.getByRole('heading', { level: 1 }).focus()
  await tabTo(page, page.getByRole('link', { name: '7 天內 1' }))
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(/\/tokens\?days=7$/)
  await expect(items).toHaveCount(1)
  await expect(items).toContainText('剩 4 天')
  await expect(items).toContainText('3 天前')

  await tabTo(page, page.getByRole('button', { name: /^編輯備註：ups grafana/ }))
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('備註', { exact: true })).toBeFocused()
  await page.keyboard.type('客廳的 NAS，2 月切換')
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-Token備註.png` })
  await page.keyboard.press('Enter')
  await expect(page.getByText('已儲存備註')).toBeVisible()
  await expect(page.getByRole('button', { name: /^編輯備註：ups grafana/ })).toBeFocused()

  await page.goBack()
  await expect(items).toHaveCount(3)
  await page.goForward()
  await expect(items).toHaveCount(1)
  await page.reload()
  await expect(items).toContainText('備註：客廳的 NAS，2 月切換')
  await page.goto('/tokens')
  await expect(items).toHaveCount(3)
  await expect(page.getByText('備註：客廳')).toHaveCount(1)
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-Token盤點.png`, fullPage: true })

  await page.getByRole('button', { name: /^編輯備註：ups grafana/ }).click()
  await page.getByLabel('備註', { exact: true }).fill('')
  await page.getByRole('button', { name: '儲存備註' }).click()
  await expect(page.getByText('已清除備註')).toBeVisible()
  await page.reload()
  await expect(items).toHaveCount(3)
  await expect(page.getByText('備註：客廳')).toHaveCount(0)
  expect(ntfy.writes).toEqual([])
})

test('只用鍵盤換發，人工驗證後另行確認才撤銷舊的', async ({ page, ntfy }, info) => {
  ntfy.tokens = [old, other]
  await page.goto('/accounts/ups/tokens')
  await createReplacement(page)
  const secret = ntfy.tokens.at(-1)!.token
  // 截圖會留在報告，拍攝前先蓋住明文。
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-換發保存Token.png`, mask: [page.locator('dialog .select-all')] })
  await tabTo(page, page.getByRole('button', { name: '我已保存，關閉' }))
  await page.keyboard.press('Enter')

  await expect(guide(page)).toBeVisible()
  await expect(page.getByText('已完成')).toBeVisible()
  // 只比對是否出現，失敗訊息才不會印出明文。
  expect(await page.evaluate(() => document.documentElement.outerHTML + JSON.stringify([{ ...localStorage }, { ...sessionStorage }, history.state])).then((text) => text.includes(secret))).toBe(false)
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-換發引導.png` })

  const proceed = page.getByRole('button', { name: '繼續撤銷舊的 Token' })
  const verified = guide(page).getByRole('checkbox')
  await proceed.click()
  await expect(page.getByRole('dialog')).toBeHidden()
  await expect(verified).toBeFocused()
  await page.keyboard.press('Space')
  await tabTo(page, proceed)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '取消' })).toBeFocused()
  await expect(page.getByRole('dialog')).toContainText('tk_…0old')
  await expectAccessible(page)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('dialog')).toBeHidden()
  await expect(verified).not.toBeChecked()
  expect(ntfy.writes).toEqual(['POST /v1/users/tokens'])

  await verified.check()
  await proceed.click()
  await page.getByRole('button', { name: '撤銷 Token' }).click()
  await expect(page.getByText('已完成')).toBeVisible()
  await expect(guide(page)).toBeHidden()
  expect(ntfy.writes).toEqual(['POST /v1/users/tokens', 'DELETE /v1/users/tokens'])
  expect(ntfy.tokens.map((token) => token.label)).toEqual(['', 'grafana-new'])
})

test('換發已送出但回應前離頁，返回時提示核對且不重送', async ({ page, ntfy }, info) => {
  ntfy.tokens = [old]
  await page.goto('/accounts/ups/tokens')
  await page.getByRole('button', { name: /^換發 grafana tk/ }).click()
  await page.getByLabel('用途').fill('pending-new')
  await page.getByRole('radio', { name: '不到期' }).check()
  let sent!: () => void
  const created = new Promise<void>(resolve => { sent = resolve })
  let release!: () => void
  const gate = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/users/ups/tokens', async route => {
    const response = await route.fetch()
    sent()
    await gate
    await route.fulfill({ response })
  }, { times: 1 })
  await page.evaluate(() => window.addEventListener('pageshow', event => {
    document.documentElement.dataset.restored = String(event.persisted)
  }))
  await page.getByRole('dialog').getByRole('button', { name: '建立 Token' }).click()
  await created
  await page.goto('/accounts')
  release()
  await page.goBack()
  const restored = await page.locator('html').getAttribute('data-restored')
  info.annotations.push({ type: '往返快取', description: restored === 'true' ? '命中' : '未命中' })
  await expect(page.getByText(/建立途中離頁|換發已停止/).first()).toBeVisible()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(guide(page)).toHaveCount(0)
  const visible = await page.evaluate(() => document.documentElement.outerHTML + JSON.stringify([localStorage, sessionStorage, history.state]))
  expect(visible.includes(ntfy.tokens.at(-1)!.token)).toBe(false)
  expect(ntfy.writes).toEqual(['POST /v1/users/tokens'])
})

test('換發中途離開後不會撤銷，也找不到明文', async ({ page, ntfy }, info) => {
  ntfy.tokens = [old]
  await page.goto('/accounts/ups/tokens')
  await createReplacement(page)
  const secret = ntfy.tokens.at(-1)!.token
  await page.reload()
  await expect(page.getByRole('button', { name: /^撤銷 grafana-new/ })).toBeVisible()
  await expect(guide(page)).toBeHidden()
  expect(await page.content().then((text) => text.includes(secret))).toBe(false)

  await createReplacement(page)
  await page.getByRole('button', { name: '我已保存，關閉' }).click()
  await expect(guide(page)).toBeVisible()
  await page.evaluate(() => window.addEventListener('pageshow', event => {
    document.documentElement.dataset.restored = String(event.persisted)
  }))
  await page.goto('/accounts')
  await page.goBack()
  await expect(page.getByRole('button', { name: /^撤銷 grafana tk/ })).toBeVisible()
  const restored = await page.locator('html').getAttribute('data-restored')
  info.annotations.push({ type: '往返快取', description: restored === 'true' ? '命中' : '未命中' })
  const visible = await page.evaluate(() => document.documentElement.outerHTML + JSON.stringify([localStorage, sessionStorage, history.state]))
  for (const item of ntfy.tokens.slice(1)) expect(visible.includes(item.token)).toBe(false)
  await expect(guide(page)).toBeHidden()
  expect(ntfy.writes).toEqual(['POST /v1/users/tokens', 'POST /v1/users/tokens'])
})

test('放大文字後盤點與換發引導沒有橫向捲動', async ({ page, ntfy }) => {
  const label = 'a-very-long-service-label-without-any-break-opportunity-at-all-64'
  // 備註會留在後台的資料庫，使用另一枚才不會影響其他測試。
  ntfy.tokens = [{ ...old, token: `tk_${'long'.padStart(29, '0')}`, label }]
  /** 放大文字，模擬使用者的瀏覽器設定。 */
  const enlarge = () => page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  /** 超出畫面寬度的像素。 */
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  await page.goto('/tokens')
  await enlarge()
  await page.getByRole('button', { name: /^編輯備註/ }).click()
  await page.getByLabel('備註', { exact: true }).fill('x'.repeat(256))
  await page.getByRole('button', { name: '儲存備註' }).click()
  await expect(page.getByText('已儲存備註')).toBeVisible()
  await page.getByRole('button', { name: /^編輯備註/ }).click()
  expect(await overflow()).toBeLessThanOrEqual(0)

  await page.getByRole('link', { name: 'ups', exact: true }).click()
  await page.getByRole('button', { name: /^換發/ }).click()
  expect(await page.getByRole('dialog').evaluate((element) => element.scrollWidth - element.clientWidth)).toBe(0)
  await page.getByLabel('用途').fill('new')
  await page.getByRole('radio', { name: '不到期' }).check()
  await page.getByRole('dialog').getByRole('button', { name: '建立 Token' }).click()
  await page.getByRole('button', { name: '我已保存，關閉' }).click()
  await expect(guide(page)).toBeVisible()
  expect(await overflow()).toBeLessThanOrEqual(0)
})

test('重新盤點前可取消，捨棄後即使失聯也不恢復草稿', async ({ page, ntfy, consoleErrors }) => {
  ntfy.tokens = [old]
  await page.goto('/tokens')
  const edit = page.getByRole('button', { name: /^編輯備註：ups grafana/ })
  await edit.click()
  const note = page.locator('#token-note')
  await note.fill('local-draft')
  const refresh = page.getByRole('button', { name: '重新整理' })
  const requests: string[] = []
  page.on('request', req => requests.push(req.method()))
  await refresh.click()
  await page.getByRole('button', { name: '繼續編輯' }).click({ timeout: 3000 })
  await expect(note).toBeFocused()
  await expect(note).toHaveValue('local-draft')
  expect(requests).toEqual([])
  await page.route('**/api/tokens', route => route.fulfill({ status: 503 }), { times: 1 })
  await refresh.click()
  await page.getByRole('button', { name: '捨棄修改' }).click()
  await expect(page.getByRole('alert')).toContainText('503')
  await expect(note).toHaveCount(0)
  await edit.click()
  await expect(note).not.toHaveValue('local-draft')
  expect(requests).toEqual(['GET'])
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('503')])
})

test('未儲存的備註與 Token 表單離開前先確認，離頁後找不到草稿', async ({ page, ntfy }) => {
  ntfy.tokens = [old]
  await page.goto('/tokens')
  await page.getByRole('button', { name: /^編輯備註：ups grafana/ }).click()
  await page.getByLabel('備註', { exact: true }).fill('draft-note')
  await page.getByRole('link', { name: 'ups', exact: true }).click()
  await page.getByRole('button', { name: '繼續編輯' }).click()
  await expect(page.getByLabel('備註', { exact: true })).toBeFocused()
  await page.getByRole('link', { name: 'ups', exact: true }).click()
  await page.getByRole('button', { name: '捨棄修改' }).click()
  await expect(page.getByRole('heading', { name: '「ups」的 Token' })).toBeFocused()

  await page.getByRole('button', { name: '建立 Token' }).click()
  await page.getByLabel('用途').fill('draft-label')
  await page.goBack({ waitUntil: 'commit' }).catch(() => {})
  await page.getByRole('button', { name: '捨棄修改' }).click()
  await expect(page).toHaveURL('/tokens')
  await expect(page.locator('dialog[open]')).toHaveCount(0)
  const kept = await page.evaluate(() => document.documentElement.outerHTML + JSON.stringify([{ ...localStorage }, { ...sessionStorage }, history.state]))
  expect(kept).not.toMatch(/draft-(note|label)/)
  expect(ntfy.writes).toEqual([])
})
