import { expect, type Page } from '@playwright/test'
import { readFile } from 'node:fs/promises'
import { expectAccessible, expectFocusVisible, tabTo, test, visit } from './fixtures'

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
  // 完成提示先於清單讀回；確認規則已移除，避免以舊版本開啟刪除表單。
  await expect(page.locator('summary', { hasText: 'grafana-test' })).toContainText('0 條規則')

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
  await visit(page, '操作紀錄')
  await expect(page.getByRole('main').getByRole('listitem').first()).toContainText('刪除帳號')
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-操作紀錄.png`, fullPage: true })
})

test('只用鍵盤選入已登錄的主題並授權，清單完整可見', async ({ page, ntfy, isMobile }, info) => {
  const names = ['pick-alerts', 'pick-backup', 'pick-doors', 'pick-printer', `pick-${'z'.repeat(59)}`]
  const { antiforgeryToken } = await (await page.request.get('/api/session')).json()
  const headers = { 'X-CSRF-TOKEN': antiforgeryToken }
  for (const [index, name] of names.entries()) expect((await page.request.post(`/api/topics/${name}`, { headers, data: { description: index === 4 ? '很長的用途'.repeat(20) : `用途 ${index}` } })).ok()).toBe(true)
  try {
    await page.goto('/accounts')
    await page.locator('summary', { hasText: 'ups' }).click()
    if (!isMobile) await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
    await page.getByRole('button', { name: '為 ups 新增規則' }).focus()
    await page.keyboard.press('Enter')
    const field = page.getByRole('combobox', { name: '主題名稱' })
    const dialog = page.getByRole('dialog', { name: '為「ups」新增規則' })
    const list = page.getByRole('listbox', { name: '已登錄的主題' })
    const active = list.locator('[aria-selected=true]')
    await expect(field).toBeFocused()
    await expect(page.getByRole('button', { name: '列出已登錄的主題' })).toBeVisible()
    await expect(list).toBeHidden()

    // 逐一移到每個選項，選項與用途都要捲進清單與畫面內。
    for (const name of names) {
      await page.keyboard.press('ArrowDown')
      await expect(active).toContainText(name)
      await expect(field).toBeFocused()
      const cut = await active.evaluate((option) => {
        const [inner, ...outer] = [option, option.parentElement!, option.closest('dialog')!].map((element) => element.getBoundingClientRect())
        // 用途很長時選項比清單高，只能捲動閱讀。
        return { fits: inner!.height > outer[0]!.height || outer.every((box) => inner!.top >= box.top - 1 && inner!.bottom <= box.bottom + 1), wide: option.scrollWidth - option.clientWidth }
      })
      expect(cut, name).toEqual({ fits: true, wide: 0 })
    }
    await page.keyboard.press('ArrowDown')
    await expect(active).toContainText(names[0]!)
    for (const colorScheme of ['light', 'dark'] as const) {
      await page.emulateMedia({ colorScheme })
      await expectAccessible(page)
      expect(await dialog.evaluate((element) => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0)
      await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-新增規則-選主題-${colorScheme}.png` })
    }

    // 第一次 Esc 只收起清單；沒有修改時第二次才關閉對話框。
    await page.keyboard.press('Escape')
    await expect(list).toBeHidden()
    await expect(dialog).toBeVisible()
    await page.keyboard.press('Escape')
    await expect(page.locator('dialog[open]')).toHaveCount(0)
    await expect(page.getByRole('button', { name: '為 ups 新增規則' })).toBeFocused()

    await page.keyboard.press('Enter')
    await page.getByRole('button', { name: '列出已登錄的主題' }).click()
    await expect(field).toBeFocused()
    await list.getByRole('option', { name: 'pick-doors' }).click()
    await expect(field).toHaveValue('pick-doors')
    await expect(field).toBeFocused()
    await field.fill('')
    await page.keyboard.type('用途 1')
    await expect(list.getByRole('option')).toHaveCount(1)
    await page.keyboard.press('ArrowDown')
    await page.keyboard.press('Enter')
    await expect(field).toHaveValue('pick-backup')
    await expect(list).toBeHidden()
    await expect(page.getByText('用途：用途 1')).toBeVisible()
    expect(ntfy.writes).toEqual([])
    await tabTo(page, page.getByRole('radio', { name: '讀寫' }))
    await page.keyboard.press('Space')
    await page.keyboard.press('Enter')
    await expect(page.getByRole('button', { name: '移除 ups 對 pick-backup 的規則' })).toBeVisible()
    expect(ntfy.writes).toEqual(['PUT /v1/users/access'])
  } finally {
    // 登錄由所有測試共用，不能留給下一項。
    for (const name of names) await page.request.delete(`/api/topics/${name}`, { headers })
  }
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
  const code = await page.getByRole('main').getByText('追蹤碼').getByRole('link').innerText()
  expect(ntfy.writes).toEqual(['PUT /v1/users'])

  await page.getByRole('link', { name: code }).press('Enter')
  await expect(page.getByLabel('追蹤碼', { exact: true })).toHaveValue(code)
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
  await page.getByRole('navigation', { name: '麵包屑' }).getByRole('link').press('Enter')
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

/** 捨棄修改前的確認視窗。 */
const discard = (page: Page) => page.getByRole('dialog', { name: '捨棄表單裡的修改？' })

test('未送出的表單離開前先確認，取消後焦點回到原欄位', async ({ page, ntfy }, info) => {
  await page.goto('/topics')
  await page.getByRole('heading', { level: 1 }).waitFor()
  await page.goto('/accounts')
  await page.locator('summary', { hasText: 'ups' }).click()
  await page.getByRole('link', { name: '查看 ups 的 Token' }).click()
  await expect(page.getByRole('heading', { name: '「ups」的 Token' })).toBeVisible()
  await page.getByRole('navigation', { name: '麵包屑' }).getByRole('link').click()
  await expect(page.locator('[data-name="ups"]')).toBeFocused()

  await tabTo(page, page.getByRole('button', { name: '為 ups 新增規則' }))
  await page.keyboard.press('Enter')
  await page.keyboard.type('lab-draft')
  // 瀏覽器的上一頁：確認視窗疊在表單之上，取消後網址與輸入都不變。
  await page.goBack({ waitUntil: 'commit' }).catch(() => {})
  await expect(discard(page)).toBeVisible()
  await expect(page.getByRole('button', { name: '繼續編輯' })).toBeFocused()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-捨棄確認.png` })
  await page.keyboard.press('Enter')
  await expect(discard(page)).toBeHidden()
  await expect(page).toHaveURL('/accounts')
  await expect(page.getByLabel('主題名稱')).toBeFocused()
  await expect(page.getByLabel('主題名稱')).toHaveValue('lab-draft')

  // 連按 Esc 時瀏覽器可能強制關閉表單，仍要看得到確認。
  for (let i = 0; i < 4; i++) await page.keyboard.press('Escape')
  await expect(page.getByRole('dialog', { name: '為「ups」新增規則' })).toBeVisible()
  if (!await discard(page).isVisible()) await page.getByRole('button', { name: '取消' }).click()
  await page.getByRole('button', { name: '捨棄修改' }).click()
  await expect(page.locator('dialog[open]')).toHaveCount(0)
  await expect(page.getByRole('button', { name: '為 ups 新增規則' })).toBeFocused()
  expect(ntfy.writes).toEqual([])
})

test('修改主題時按上一頁，取消後回到編輯區，送出中離開只寫入一次', async ({ page }) => {
  const written: string[] = []
  page.on('request', (request) => request.method() !== 'GET' && written.push(`${request.method()} ${new URL(request.url()).pathname}`))
  /** 對話框擋住導覽，只能用瀏覽器的上一頁離開。 */
  const back = () => page.evaluate(() => { history.back() })
  let release = () => {}
  const held = new Promise<void>((resolve) => { release = resolve })
  // 開頁前就攔截，只扣住修改。送出前一刻才開啟攔截時，Playwright 偶爾會漏掉緊接著的請求。
  await page.route('**/api/topics/lab-leave', async (route) => {
    if (route.request().method() === 'PUT') await held
    await route.continue()
  })
  await page.goto('/permissions')
  await page.getByRole('heading', { level: 1, name: '權限檢查' }).waitFor()
  await visit(page, '主題與規則')
  await page.getByRole('button', { name: '登錄主題' }).click()
  await page.getByLabel('主題名稱').fill('lab-leave')
  await page.getByLabel('用途說明').fill('原本')
  await page.keyboard.press('Enter')
  await expect(page.locator('[data-name="lab-leave"]')).toBeFocused()
  await page.getByRole('button', { name: '編輯 lab-leave' }).click()
  await page.getByLabel('用途說明').fill('改過')
  // 對話框開啟時清單無法操作，不會移除正在編輯的主題。
  await expect(page.getByRole('button', { name: '移除 lab-leave' }).click({ timeout: 500 })).rejects.toThrow()
  await back()
  await page.getByRole('button', { name: '繼續編輯' }).click()
  await expect(page).toHaveURL('/topics')
  await expect(page).toHaveTitle('主題與規則 | CueEchoes')
  await expect(page.getByLabel('用途說明')).toBeFocused()
  await expect(page.getByLabel('用途說明')).toHaveValue('改過')
  expect(written).toEqual(['POST /api/topics/lab-leave'])

  await page.keyboard.press('Enter')
  await expect.poll(() => written.length).toBe(2)
  await back()
  await expect(page.getByRole('heading', { level: 1, name: '權限檢查' })).toBeFocused()
  const answered = page.waitForResponse('**/api/topics/lab-leave')
  release()
  await answered

  await page.goto('/topics')
  await expect(page.locator('[data-name="lab-leave"]')).toContainText('改過')
  await page.getByRole('button', { name: '移除 lab-leave' }).click()
  await expect(page.getByText('已移除「lab-leave」')).toBeVisible()
  expect(written).toEqual(['POST /api/topics/lab-leave', 'PUT /api/topics/lab-leave', 'DELETE /api/topics/lab-leave'])
})

test('帳號分頁與條件在往返後保留，複製被拒絕時可以手選', async ({ page, ntfy }) => {
  ntfy.users = [{ username: '*', role: 'anonymous', default_access: 'deny-all' }, ...Array.from({ length: 60 }, (_, index) => ({ username: `lab-${String(index + 1).padStart(2, '0')}`, role: 'user', grants: [] }))]
  await page.goto('/accounts')
  await expect(page.getByText('共 60 個帳號，目前是第 1–25 個')).toBeVisible()
  await page.getByRole('heading', { level: 1 }).focus()
  await page.getByRole('button', { name: '下一頁' }).focus()
  await page.keyboard.press('Enter')
  await expect(page.getByText('目前是第 26–50 個')).toBeFocused()
  await expectFocusVisible(page)
  await expectAccessible(page)
  await page.locator('[data-name="lab-30"]').click()
  await page.getByRole('link', { name: '查看 lab-30 的 Token' }).press('Enter')
  await expect(page.getByRole('heading', { name: '「lab-30」的 Token' })).toBeFocused()
  await page.goBack()
  await expect(page.locator('[data-name="lab-30"]')).toBeFocused()
  await expect(page.getByText('目前是第 26–50 個')).toBeVisible()

  // 換成一定會拒絕的剪貼簿，不依賴瀏覽器的權限設定。
  await page.evaluate(() => { navigator.clipboard.writeText = () => Promise.reject(new DOMException('denied', 'NotAllowedError')) })
  await page.getByRole('button', { name: '複製帳號 lab-30' }).click()
  await expect(page.getByText('請手動選取')).toBeVisible()
  await page.evaluate(() => { document.documentElement.style.cssText = 'font-size: 200%; letter-spacing: 0.12em' })
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  expect(await overflow()).toBeLessThanOrEqual(0)
  // 上游缺少預設權限時，說明內含不能斷行的欄位名稱。
  ntfy.users = [{ username: '*', role: 'anonymous' }, { username: 'lab-30', role: 'user', grants: [] }]
  await expect(async () => {
    await page.getByRole('button', { name: '重新整理' }).click()
    await expect(page.getByText('可能已經變更')).toBeVisible({ timeout: 1000 })
  }).toPass()
  expect(await overflow()).toBeLessThanOrEqual(0)
})

test('連按上一頁時網址與畫面一致，選單也不會擋住確認', async ({ page }) => {
  await page.goto('/')
  await page.getByRole('heading', { level: 1, name: '總覽' }).waitFor()
  await visit(page, '權限檢查')
  await expect(page.getByRole('heading', { level: 1, name: '權限檢查' })).toBeFocused()
  await visit(page, '設定')
  await expect(page.getByRole('heading', { level: 1, name: '設定' })).toBeFocused()
  // 用留在頁面上的表單，才能同時開啟選單。
  await page.getByLabel('新密碼', { exact: true }).fill('lab-draft')
  /** 按瀏覽器的上一頁，不等待導覽完成。 */
  const back = () => page.evaluate(() => { history.back() })

  // 選單或搜尋開著時按上一頁：確認視窗要能操作。
  const menu = page.getByRole('button', { name: '選單', exact: true })
  await (await menu.isVisible() ? menu : page.getByRole('button', { name: '搜尋' })).click()
  await expect(page.getByRole('dialog')).toBeVisible()
  await back()
  await expect(discard(page)).toBeVisible()
  await expect(page.getByRole('dialog')).toHaveCount(1)
  await back()
  await page.waitForTimeout(200)
  await page.getByRole('button', { name: '繼續編輯' }).click()
  await expect(page).toHaveURL('/settings')
  await expect(page.getByLabel('新密碼', { exact: true })).toBeFocused()
  await expect(page.getByLabel('新密碼', { exact: true })).toHaveValue('lab-draft')

  await back()
  await expect(discard(page)).toBeVisible()
  await back()
  await page.waitForTimeout(200)
  await page.getByRole('button', { name: '捨棄修改' }).click()
  await expect(page.getByRole('heading', { level: 1, name: '權限檢查' })).toBeFocused()
  await expect(page).toHaveURL('/permissions')
  // 捨棄後是真正的返回，可以再往前一頁與往後一頁。
  await back()
  await expect(page.getByRole('heading', { level: 1, name: '總覽' })).toBeFocused()
  await expect(page).toHaveURL('/')

  // 沒有修改時，換頁後選單或搜尋不會留在新頁上。
  await (await menu.isVisible() ? menu : page.getByRole('button', { name: '搜尋' })).click()
  await page.evaluate(() => { history.forward() })
  await expect(page).toHaveURL('/permissions')
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page.getByRole('heading', { level: 1, name: '權限檢查' })).toBeFocused()
})
