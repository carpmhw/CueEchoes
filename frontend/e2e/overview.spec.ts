import { expect, type Page } from '@playwright/test'
import { users } from './fakeNtfy'
import { expectAccessible, expectFocusVisible, password, tabTo, test, visit } from './fixtures'

test.beforeEach(async ({ context, signedIn, ntfy }) => {
  ntfy.reset()
  await context.addCookies(signedIn.cookies)
  // 後台由所有測試共用；前一項中途失敗時會留下登錄，先清空才不會連帶失敗。
  const left: { name: string }[] = await (await context.request.get('/api/topics')).json()
  if (!left.length) return
  const { antiforgeryToken } = await (await context.request.get('/api/session')).json()
  for (const { name } of left) expect((await context.request.delete(`/api/topics/${name}`, { headers: { 'X-CSRF-TOKEN': antiforgeryToken } })).ok()).toBe(true)
})

/** 更新到出現指定內容為止；後台會短暫共用上一次的查詢結果。 */
async function refreshUntil(page: Page, text: string) {
  await expect(async () => {
    await page.getByRole('button', { name: '重新整理' }).click()
    await expect(page.getByText(text).first()).toBeVisible({ timeout: 1000 })
  }).toPass()
}

test('瀏覽器只連到後台，拿不到管理 Token', async ({ page, ntfy, baseURL }) => {
  const token = process.env.E2E_TOKEN!
  const origins = new Set<string>()
  const bodies: Promise<string>[] = []
  page.on('request', (request) => origins.add(new URL(request.url()).origin))
  page.on('response', (response) => bodies.push(response.text().then((text) => JSON.stringify(response.headers()) + text)))

  await page.goto('/')
  await refreshUntil(page, '可以查看與修改')
  for (const name of ['帳號', '主題與規則', '通知模板', '測試通知', '操作紀錄', '設定']) {
    await visit(page, name)
    await expect(page.getByRole('heading', { level: 1, name })).toBeVisible()
    await page.waitForLoadState('networkidle')
  }

  expect([...origins]).toEqual([baseURL])
  // 不直接比對內容，失敗訊息才不會印出 Token。
  expect((await Promise.all(bodies)).filter((body) => body.includes(token)).length).toBe(0)
  expect(bodies.length).toBeGreaterThan(8)
  expect(ntfy.requests.filter((request) => request.path === '/v1/users').every((request) => request.authorization === `Bearer ${token}`)).toBe(true)
  // 瀏覽器一定會帶 User-Agent，沒有任何一筆代表上游只收到後端的請求。
  expect(ntfy.requests.filter((request) => request.userAgent)).toEqual([])
})

test('規則不完整與離線時降級，恢復後回到正常', async ({ page, ntfy }, info) => {
  await page.goto('/')
  await refreshUntil(page, '可以查看與修改')
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-總覽-正常.png`, fullPage: true })

  ntfy.users = [{ username: 'boss', role: 'admin' }, { username: '*', role: 'anonymous' }]
  await refreshUntil(page, '目前只提供診斷')
  await expect(page.getByText('無法取得', { exact: true })).toHaveCount(1)
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-總覽-診斷.png`, fullPage: true })

  ntfy.offline = true
  await refreshUntil(page, '無法確認 ntfy 的狀態')
  await visit(page, '帳號')
  await expect(page.getByText('可能已經變更')).toBeVisible()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-帳號-離線.png`, fullPage: true })

  ntfy.reset()
  await refreshUntil(page, `共 ${users.length - 1} 個帳號`)
  await expect(page.getByText('可能已經變更')).toHaveCount(0)
})

test('總覽的數量與來源頁一致，只用鍵盤開啟各入口且沒有寫入', async ({ page, ntfy }, info) => {
  // 先留下一筆結果未知的操作：替身收到後不回應，後台等到逾時。
  ntfy.silent = true
  const { antiforgeryToken } = await (await page.request.get('/api/session')).json()
  const headers = { 'X-CSRF-TOKEN': antiforgeryToken }
  const { trackingId } = await (await page.request.post('/api/users', { headers, data: { username: 'lab-lost', password: 'only-for-this-lab' } })).json()
  const day = 86_400
  const now = Math.floor(Date.now() / 1000)
  ntfy.reset()
  ntfy.tokens = [now + 5 * day, now + 40 * day, now - day].map((expires, index) => (
    { username: 'ups', token: `tk_${String(index).repeat(29)}`, label: `lab-${index}`, expires }))
  const written: string[] = []
  page.on('request', (request) => request.method() !== 'GET' && written.push(`${request.method()} ${new URL(request.url()).pathname}`))
  const scans = () => ntfy.requests.filter((request) => request.path.startsWith('/v1/users/tokens')).length
  const local = page.getByRole('region', { name: '需要處理的事' })
  /** 只看「待核對」這一列，其他數字剛好相同時才不會誤判。 */
  const waiting = local.locator('dl > div').filter({ has: page.getByText('待核對', { exact: true }) })
  const expiring = page.getByRole('region', { name: 'Token 到期提醒' })
  const shortcuts = page.getByRole('region', { name: '快速入口' })

  await page.goto('/')
  await refreshUntil(page, '可以查看與修改')
  const unresolved = (await (await page.request.get('/api/audit?unresolved=true')).json()).entries as { id: number; trackingId: string }[]
  expect(unresolved.map((entry) => entry.trackingId)).toContain(trackingId)
  await expect(waiting).toContainText(`${unresolved.length} 筆`)
  await expect(local.getByRole('listitem').first()).toContainText(trackingId)
  await expect(page.getByText('請在主機查核備份')).toBeVisible()
  await expect(page.getByText('即將到期：')).toBeVisible()
  expect(scans()).toBe(0)

  await page.getByRole('button', { name: '重新整理' }).focus()
  await tabTo(page, page.getByRole('button', { name: '檢查到期' }))
  await page.keyboard.press('Enter')
  await expect(expiring.getByText('1 枚 Token 在 30 天內到期')).toBeVisible()
  await expect(page.getByRole('button', { name: '重新檢查' })).toBeFocused()
  expect(scans()).toBe(2)
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-總覽-待處理.png`, fullPage: true })

  await tabTo(page, expiring.getByRole('link'))
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL('/tokens?days=30')
  await expect(page.getByRole('main').locator('[data-token]')).toHaveCount(1)
  await expect(page.locator('[data-token]')).toContainText('lab-0')

  await page.goto('/')
  await page.getByRole('button', { name: '重新整理' }).focus()
  await tabTo(page, local.getByRole('link', { name: '查看待核對的操作' }))
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL('/audit?unresolved=true')
  await expect(page.getByLabel('只看需要核對的項目')).toBeChecked()
  await expect(page.getByRole('main').getByRole('listitem')).toHaveCount(unresolved.length)

  for (const [name, path, title] of [['建立帳號', '/accounts', '帳號'], ['管理 Token', '/tokens', 'Token'], ['發送測試通知', '/test', '測試通知']] as const) {
    await page.goto('/')
    // 等待上方的操作紀錄與狀態載入，避免開始移動焦點才插入整段清單。
    await expect(local.getByRole('listitem').first()).toContainText(trackingId)
    await expect(page.getByRole('button', { name: '重新整理' })).toBeEnabled()
    await page.getByRole('button', { name: '檢查到期' }).focus()
    await tabTo(page, shortcuts.getByRole('link', { name }))
    await page.keyboard.press('Enter')
    await expect(page).toHaveURL(path)
    await expect(page.getByRole('heading', { level: 1, name: title, exact: true })).toBeFocused()
  }
  expect(written).toEqual([])
  expect(ntfy.writes).toEqual([])

  // 核對後總覽少一筆，也不留給後面的測試。
  const { id } = unresolved.find((entry) => entry.trackingId === trackingId)!
  expect((await page.request.post(`/api/audit/${id}/review`, { headers, data: { decision: 'notApplied' } })).status()).toBe(201)
  await page.goto('/')
  await expect(waiting).toContainText(`${unresolved.length - 1} 筆`)
  await expect(local.getByRole('listitem').first()).toContainText('未知')
})

test('ntfy 離線時總覽仍有本機數字，放大文字沒有橫向捲動', async ({ page, ntfy }, info) => {
  ntfy.offline = true
  await page.goto('/')
  await refreshUntil(page, '無法確認 ntfy 的狀態')
  const local = page.getByRole('region', { name: '需要處理的事' })
  await expect(local.getByText(/^\d+ 筆$/)).toHaveCount(2)
  await expect(local.getByText('無法取得')).toHaveCount(0)
  await page.getByRole('button', { name: '檢查到期' }).click()
  await expect(page.getByText('無法判定有沒有快到期的 Token')).toBeVisible()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-總覽-離線.png`, fullPage: true })
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
})

test('只用鍵盤搜尋帳號並查看規則', async ({ page }, info) => {
  await page.goto('/accounts')
  await expect(page.getByText(`共 ${users.length - 1} 個帳號`)).toBeVisible()

  await tabTo(page, page.getByLabel('搜尋帳號'))
  await page.keyboard.type('nas')
  await expect(page.getByText('符合 1 個')).toBeVisible()
  await tabTo(page, page.locator('summary').first())
  await page.keyboard.press('Enter')

  await expect(page.getByText('nas_*')).toBeVisible()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-帳號.png`, fullPage: true })
})

test('放大文字後帳號與主題頁沒有橫向捲動', async ({ page }) => {
  for (const path of ['/accounts', '/topics']) {
    await page.goto(path)
    if (path === '/topics') {
      await page.getByRole('button', { name: '登錄主題' }).click()
      await page.getByLabel('主題名稱').fill('nas_disk')
      await page.getByLabel('用途說明').fill('硬碟警告')
      await page.keyboard.press('Enter')
      await expect(page.getByRole('button', { name: '移除 nas_disk' })).toBeVisible()
    }
    await expect(page.getByText(path === '/topics' ? '共 3 條規則' : `共 ${users.length - 1} 個帳號`)).toBeVisible()
    await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth), path).toBeLessThanOrEqual(0)
  }
  await page.getByRole('button', { name: '移除 nas_disk' }).click()
  await expect(page.getByText('還沒有登錄任何主題')).toBeVisible()
})

test('登錄後重讀失敗仍不能以同名登錄清空服務', async ({ page, isolatedAdmin, consoleErrors }) => {
  await page.goto(`${isolatedAdmin}/topics`)
  await page.locator('#password').fill(password)
  await page.keyboard.press('Enter')
  const open = page.getByRole('button', { name: '登錄主題' })
  await open.click()
  await page.locator('#topic-name').fill('lab')
  await page.locator('#topic-description').fill('原用途')
  await page.locator('dialog summary').click()
  await page.locator('#topic-service').fill('Mail')
  await page.route('**/api/topics', route => route.fulfill({ status: 503 }), { times: 1 })
  const submit = page.getByRole('button', { name: '登錄', exact: true })
  await submit.click()
  await expect(page.getByRole('status').filter({ hasText: /已登錄「lab」。清單未更新/ })).toBeFocused()
  await open.click()
  await page.locator('#topic-name').fill('lab')
  await page.locator('#topic-description').fill('重複')
  await submit.click()
  await expect(page.getByText(/已經登錄過，請重新整理/)).toBeVisible()
  expect(await (await page.request.get(`${isolatedAdmin}/api/topics`)).json()).toMatchObject([{ description: '原用途', serviceName: 'Mail' }])
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('503'), expect.stringContaining('409')])
})

test('鍵盤組合篩選主題，失效後重新登入不沿用條件', async ({ page, isolatedAdmin, consoleErrors }) => {
  await page.goto(`${isolatedAdmin}/topics`)
  await page.locator('#password').fill(password)
  await page.keyboard.press('Enter')
  await page.getByRole('button', { name: '登錄主題' }).click()
  await page.locator('#topic-name').fill('Topic-A')
  await page.locator('#topic-description').fill('通知')
  await page.locator('dialog summary').click()
  await page.locator('#topic-service').fill('mail')
  await page.locator('#topic-environment').fill('prod')
  await page.keyboard.press('Enter')
  await expect(page.locator('#topic-count')).toHaveText('共 1 筆登錄')
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  const environment = page.getByLabel('篩選環境')
  const service = page.getByLabel('篩選服務')
  await page.getByLabel('搜尋登錄').focus()
  for (const field of [environment, service]) {
    await page.keyboard.press('Tab')
    await expect(field).toBeFocused()
    await page.keyboard.press('ArrowDown')
  }
  await expect(environment).toHaveValue('prod')
  await expect(service).toHaveValue('mail')
  await page.getByLabel('搜尋登錄').fill('other')
  await expect(page.getByText(/查無符合的登錄/)).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  await page.route('**/api/topics', route => route.fulfill({ status: 401 }), { times: 1 })
  await page.getByRole('button', { name: '重新整理' }).click()
  await expect(page.locator('#password')).toBeVisible()
  // 真正結束伺服器工作階段，避免重新登入時仍帶著有效的 Cookie。
  await page.context().clearCookies()
  await page.locator('#password').fill(password)
  await page.keyboard.press('Enter')
  await expect(environment).toHaveValue('')
  await expect(service).toHaveValue('')
  await expect(page.getByLabel('搜尋登錄')).toHaveValue('')
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('401')])
})

test('只用鍵盤登錄與移除主題，萬用規則分開列出', async ({ page }, info) => {
  await page.emulateMedia({ colorScheme: 'dark' })
  await page.goto('/topics')
  // 後台會短暫重用觀測結果，前一個測試留下的資料要先更新。
  await refreshUntil(page, '共 3 條規則')
  await expect(page.getByRole('rowheader')).toHaveCount(3)

  await tabTo(page, page.getByRole('button', { name: '登錄主題' }))
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('主題名稱')).toBeFocused()
  await page.keyboard.type('up*')
  await page.keyboard.press('Tab')
  await page.keyboard.type('不接受萬用樣式')
  await page.keyboard.press('Enter')
  await expect(page.getByRole('dialog', { name: '登錄主題' })).toBeVisible()
  await expect(page.getByText('還沒有登錄任何主題')).toBeVisible()

  await page.getByLabel('主題名稱').fill('todo')
  await page.keyboard.press('Enter')
  await expect(page.getByText('已登錄「todo」')).toBeVisible()
  await expect(page.locator('[data-name="todo"]')).toBeFocused()
  await expectFocusVisible(page)
  await expect(page.getByRole('rowheader', { name: 'nas_*' })).toBeVisible()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-主題-深色.png`, fullPage: true })

  await page.reload()
  await expect(page.getByRole('button', { name: '移除 todo' })).toBeVisible()
  await tabTo(page, page.getByRole('button', { name: '移除 todo' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '復原' })).toBeFocused()
  await expect(page.getByText('還沒有登錄任何主題')).toBeVisible()
})

test('只用鍵盤登錄完整資料與復原，兩類提醒都能帶主題到權限檢查', async ({ page, ntfy }, info) => {
  ntfy.users = [
    { username: 'boss', role: 'admin' },
    { username: 'nas', role: 'user', grants: [{ topic: 'Todo', permission: 'read-write' }, { topic: 'to*', permission: 'read-only' }] },
    { username: '*', role: 'anonymous', default_access: 'deny-all' },
  ]
  const account = `nas-${'a'.repeat(60)}`
  const link = (name: string) => page.locator('#reconcile').getByRole('link', { name: `檢查權限 ${name}`, exact: true })
  const stored = async () => (await page.request.get('/api/topics')).json()
  const written: string[] = []
  page.on('request', (request) => request.method() !== 'GET' && written.push(`${request.method()} ${new URL(request.url()).pathname}`))
  await page.goto('/topics')
  await expect(async () => {
    await page.getByRole('button', { name: '重新整理' }).click()
    await expect(link('Todo')).toBeVisible({ timeout: 1000 })
  }).toPass()
  await page.reload()
  await expect(link('Todo')).toBeVisible()

  await tabTo(page, page.getByRole('button', { name: '登錄主題' }))
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('主題名稱')).toBeFocused()
  // 依焦點順序逐欄輸入；清單欄位的 Enter 是換行，不會送出表單。
  for (const text of ['todo', '家庭待辦']) {
    await page.keyboard.type(text)
    await page.keyboard.press('Tab')
  }
  await expect(page.locator('dialog summary')).toBeFocused()
  await expectFocusVisible(page)
  await page.keyboard.press('Enter')
  await page.keyboard.press('Tab')
  for (const text of ['NextCueX', '生活', '正式']) {
    await page.keyboard.type(text)
    await page.keyboard.press('Tab')
  }
  await expect(page.getByLabel('重要度')).toBeFocused()
  for (let i = 0; i < 3; i++) await page.keyboard.press('ArrowDown')
  await page.keyboard.press('Tab')
  await expect(page.getByLabel('標籤')).toBeFocused()
  await page.keyboard.type('長'.repeat(32))
  await page.keyboard.press('Enter')
  await page.keyboard.type('Home 重要')
  // 瀏覽器只保證多行欄位的游標可見，整個欄位可能略超出畫面，因此這裡只確認焦點順序。
  for (const label of ['預期發送帳號', '預期訂閱帳號']) {
    await page.keyboard.press('Tab')
    await expect(page.getByLabel(label)).toBeFocused()
    await page.keyboard.type(account)
  }
  await tabTo(page, page.getByRole('button', { name: '登錄', exact: true }))
  await page.keyboard.press('Enter')
  await expect(page.getByText('已登錄「todo」')).toBeVisible()

  const before = await stored()
  expect(before).toEqual([{
    name: 'todo', description: '家庭待辦', serviceName: 'NextCueX', category: '生活', environment: '正式', importance: 'high',
    tags: ['長'.repeat(32), 'Home 重要'], publishers: [account], subscribers: [account],
  }])
  await expect(link('todo')).toBeVisible()
  await expectAccessible(page)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-主題-目錄.png`, fullPage: true })

  await page.reload()
  await expect(link('todo')).toBeVisible()
  await tabTo(page, page.getByRole('button', { name: '移除 todo' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '復原' })).toBeFocused()
  await page.keyboard.press('Enter')
  await expect(page.getByText('已復原「todo」')).toBeVisible()
  await expect(page.locator('[data-name="todo"]')).toBeFocused()
  expect(await stored()).toEqual(before)

  for (const name of ['Todo', 'todo']) {
    await page.goto('/topics')
    await expect(link(name)).toBeVisible()
    // 從清單的最後一個按鈕開始，確認兩側的連結都在焦點順序內。
    await page.getByRole('button', { name: '移除 todo' }).focus()
    await tabTo(page, link(name))
    await page.keyboard.press('Enter')
    await expect(page).toHaveURL(`/permissions?topic=${name}`)
    await expect(page.getByLabel('按主題反查')).toHaveValue(name)
  }

  await page.goto('/topics')
  await page.getByRole('button', { name: '移除 todo' }).click()
  await expect(page.getByText('還沒有登錄任何主題')).toBeVisible()
  // 只有本機目錄的寫入，ntfy 沒有收到任何變更。
  expect(written).toEqual(['POST /api/topics/todo', 'DELETE /api/topics/todo', 'POST /api/topics/todo', 'DELETE /api/topics/todo'])
  expect(ntfy.writes).toEqual([])
})

test('只用鍵盤由提示登錄主題、編輯與取消，焦點都回到原處', async ({ page, ntfy }, info) => {
  ntfy.users = [
    { username: 'boss', role: 'admin' },
    { username: 'nas', role: 'user', grants: [{ topic: 'Todo', permission: 'read-write' }] },
    { username: '*', role: 'anonymous', default_access: 'deny-all' },
  ]
  const written: string[] = []
  page.on('request', (request) => request.method() !== 'GET' && written.push(`${request.method()} ${new URL(request.url()).pathname}`))
  await page.goto('/topics')
  await refreshUntil(page, '共 1 條規則')
  await expect(page.getByText('1 個主題有具名規則但未登錄')).toBeVisible()
  await tabTo(page, page.getByRole('button', { name: '查看', exact: true }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: '登錄與規則核對' })).toBeFocused()
  await expectFocusVisible(page)
  const register = page.getByRole('button', { name: '登錄 Todo' })
  await tabTo(page, register)
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('主題名稱')).toHaveValue('Todo')
  await expect(page.getByLabel('用途說明')).toBeFocused()
  for (const colorScheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme })
    await expectAccessible(page)
    await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-主題-登錄-${colorScheme}.png` })
  }
  // 沒有修改時 Esc 直接關閉。
  await page.keyboard.press('Escape')
  await expect(page.locator('dialog[open]')).toHaveCount(0)
  await expect(register).toBeFocused()
  await page.keyboard.press('Enter')
  await page.keyboard.type('大寫')
  await page.keyboard.press('Enter')
  const row = page.locator('[data-name="Todo"]')
  await expect(row).toBeFocused()
  await expectFocusVisible(page)
  await expect(page.getByText('但未登錄：0 個')).toBeVisible()
  await expect(page.getByText('1 個主題有具名規則但未登錄')).toHaveCount(0)

  const edit = row.getByRole('button', { name: '編輯 Todo' })
  await tabTo(page, edit)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('dialog', { name: '編輯「Todo」' })).toBeVisible()
  await expect(page.getByLabel('用途說明')).toBeFocused()
  await page.keyboard.type('改過')
  await page.keyboard.press('Escape')
  await expect(page.getByRole('button', { name: '繼續編輯' })).toBeFocused()
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('用途說明')).toBeFocused()
  await expect(page.getByLabel('用途說明')).toHaveValue('大寫改過')
  // 只有用途的主題預設收合，Tab 不會進入看不到的欄位；展開後再收合也一樣。
  const summary = page.locator('dialog summary')
  await page.keyboard.press('Tab')
  await expect(summary).toBeFocused()
  await expect(page.getByLabel('服務名稱')).toBeHidden()
  await page.keyboard.press('Space')
  await expect(page.getByLabel('服務名稱')).toBeVisible()
  await page.keyboard.press('Space')
  await expect(page.getByLabel('服務名稱')).toBeHidden()
  await page.keyboard.press('Tab')
  await expect(page.getByRole('button', { name: '儲存修改' })).toBeFocused()
  await tabTo(page, page.getByRole('button', { name: '取消' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '繼續編輯' })).toBeFocused()
  await tabTo(page, page.getByRole('button', { name: '捨棄修改' }))
  await page.keyboard.press('Enter')
  await expect(page.locator('dialog[open]')).toHaveCount(0)
  await expect(edit).toBeFocused()
  expect(written).toEqual(['POST /api/topics/Todo'])

  await tabTo(page, row.getByRole('button', { name: '移除 Todo' }))
  await page.keyboard.press('Enter')
  await expect(page.getByRole('button', { name: '復原' })).toBeFocused()
  await expect(page.getByText('1 個主題有具名規則但未登錄')).toBeVisible()
  expect(ntfy.writes).toEqual([])
})

test('只用鍵盤由規則選入預期帳號，長名稱與放大文字都能操作', async ({ page, ntfy, isMobile }, info) => {
  const longest = `nas-${'a'.repeat(60)}`
  const grant = (permission: string, topic = 'lab-pick') => [{ topic, permission }]
  ntfy.users = [
    { username: 'boss', role: 'admin' },
    { username: longest, role: 'user', grants: grant('write-only') },
    { username: 'home', role: 'user', grants: grant('read-write') },
    // 較長的萬用規則會蓋過專屬規則，實際只能發布。
    { username: 'ups', role: 'user', grants: [...grant('read-only'), ...grant('write-only', 'lab-pick*')] },
    { username: 'old', role: 'user', grants: grant('deny-all') },
    { username: '*', role: 'anonymous', default_access: 'deny-all', grants: grant('read-only', 'lab-*') },
  ]
  await page.goto('/topics')
  await refreshUntil(page, '共 6 條規則')
  if (!isMobile) await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await page.getByRole('button', { name: '登錄 lab-pick' }).focus()
  await page.keyboard.press('Enter')
  await page.keyboard.type('選入測試')
  await page.keyboard.press('Tab')
  await expect(page.locator('dialog summary')).toContainText('3 個帳號可選入')
  await page.keyboard.press('Enter')

  const senders = page.getByRole('group', { name: '可選入的預期發送帳號' }).getByRole('button')
  const receivers = page.getByRole('group', { name: '可選入的預期訂閱帳號' }).getByRole('button')
  await expect(senders).toHaveText(['home（讀寫）', `${longest}（唯寫）`, 'ups（唯寫）'])
  await expect(receivers).toHaveText(['home（讀寫）'])
  // 多行欄位在窄螢幕可能略超出畫面，從欄位接著移到按鈕。
  await page.getByLabel('預期發送帳號', { exact: true }).focus()
  await tabTo(page, senders.nth(1))
  await page.keyboard.press('Space')
  await tabTo(page, senders.nth(2))
  await page.keyboard.press('Enter')
  await page.getByLabel('預期訂閱帳號', { exact: true }).focus()
  await tabTo(page, receivers.first())
  await page.keyboard.press('Space')
  await expect(page.getByLabel('預期發送帳號', { exact: true })).toHaveValue(`${longest}\nups`)
  await expect(senders.nth(1)).toHaveAttribute('aria-pressed', 'true')
  await expect(senders.first()).toHaveAttribute('aria-pressed', 'false')
  for (const colorScheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme })
    await expectAccessible(page)
    expect(await page.getByRole('dialog').evaluate((element) => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0)
    await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-主題-選入帳號-${colorScheme}.png` })
  }
  await tabTo(page, page.getByRole('button', { name: '登錄', exact: true }))
  await page.keyboard.press('Enter')
  await expect(page.locator('[data-name="lab-pick"]')).toBeFocused()
  expect(await (await page.request.get('/api/topics')).json()).toMatchObject([{ name: 'lab-pick', publishers: [longest, 'ups'], subscribers: ['home'] }])
  expect(ntfy.writes).toEqual([])
})

test('補充資料收合後，繼續編輯回到原欄位，後台拒絕時看得到原因', async ({ page, consoleErrors }, info) => {
  await page.goto('/topics')
  await page.getByRole('button', { name: '登錄主題' }).click()
  await page.getByLabel('主題名稱').fill('lab-fold')
  await page.getByLabel('用途說明').fill('測試')
  const summary = page.locator('dialog summary')
  await summary.click()
  await page.getByLabel('標籤').fill('長'.repeat(33))
  await summary.click()
  await expect(summary).toContainText('已填 1 項')
  await page.getByRole('button', { name: '取消' }).click()
  await page.getByRole('button', { name: '繼續編輯' }).click()
  await expect(page.getByLabel('標籤')).toBeFocused()

  await summary.click()
  await page.getByRole('button', { name: '登錄', exact: true }).click()
  const alert = page.getByRole('alert')
  await expect(alert).toContainText('標籤最多 20 個')
  await expect(alert).toBeInViewport({ ratio: 1 })
  await expect(page.getByLabel('標籤')).toHaveValue('長'.repeat(33))
  await expect(page.locator('dialog details')).toHaveAttribute('open')
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-主題-後台拒絕.png` })
  expect(await (await page.request.get('/api/topics')).json()).toEqual([])
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('400')])
})

test('三筆登錄的總數不受同名規則、搜尋與 ntfy 斷線影響', async ({ page, ntfy }) => {
  ntfy.users = [
    { username: 'boss', role: 'admin' },
    { username: 'nas', role: 'user', grants: [{ topic: 'Todo', permission: 'read-write' }] },
    { username: 'ups', role: 'user', grants: [{ topic: 'Todo', permission: 'read-only' }] },
    { username: '*', role: 'anonymous', default_access: 'deny-all' },
  ]
  const registered = async () => (await (await page.request.get('/api/topics')).json()).length
  const written: string[] = []
  page.on('request', (request) => request.method() !== 'GET' && written.push(`${request.method()} ${new URL(request.url()).pathname}`))
  await page.goto('/topics')
  // 名稱只差大小寫，要用會區分大小寫的正規表示式比對。
  for (const name of ['nas', 'todo', 'Todo']) {
    await page.getByRole('button', { name: '登錄主題' }).click()
    await page.getByLabel('主題名稱').fill(name)
    await page.getByLabel('用途說明').fill(name === 'nas' ? '硬碟' : '待辦')
    await page.keyboard.press('Enter')
    await expect(page.getByText(new RegExp(`已登錄「${name}」`))).toBeVisible()
  }
  await refreshUntil(page, '共 2 條規則')
  await expect(page.getByText('共 3 筆登錄')).toBeVisible()
  expect(await registered()).toBe(3)

  await page.getByLabel('搜尋登錄').fill('硬碟')
  await expect(page.getByText('符合 1 筆，共 3 筆登錄')).toBeVisible()
  ntfy.offline = true
  await refreshUntil(page, '可能已經變更')
  await expect(page.getByText('暫時無法核對')).toBeVisible()
  await expect(page.getByText('符合 1 筆，共 3 筆登錄')).toBeVisible()
  await expect(page.locator('#reconcile').getByRole('link')).toHaveCount(0)
  await expect(page.getByText('目前無法核對登錄與規則')).toBeVisible()
  expect(await registered()).toBe(3)

  await page.getByLabel('搜尋登錄').fill('')
  for (const name of ['nas', 'todo', 'Todo']) {
    await page.getByRole('button', { name: `移除 ${name}`, exact: true }).click()
    await expect(page.getByText(new RegExp(`已移除「${name}」`))).toBeVisible()
  }
  expect(await registered()).toBe(0)
  expect(written).toEqual([...['nas', 'todo', 'Todo'].map((name) => `POST /api/topics/${name}`), ...['nas', 'todo', 'Todo'].map((name) => `DELETE /api/topics/${name}`)])
  expect(ntfy.writes).toEqual([])
})

test('ntfy 版本未經驗證時暫停核對，恢復後重新列出', async ({ page, ntfy }) => {
  ntfy.version = '2.40.0'
  await page.goto('/topics')
  await refreshUntil(page, '上游版本 2.40.0 未經驗證')
  await expect(page.getByText('暫時無法核對')).toBeVisible()
  await expect(page.locator('#reconcile').getByRole('link')).toHaveCount(0)
  await expect(page.getByText('共 3 條規則')).toBeVisible()

  ntfy.reset()
  await refreshUntil(page, '有具名規則但未登錄：1 個')
  await expect(page.getByRole('link', { name: '檢查權限 todo', exact: true })).toBeVisible()
})
