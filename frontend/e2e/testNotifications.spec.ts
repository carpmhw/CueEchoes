import { expect } from '@playwright/test'
import { expectAccessible, password, tabTo, test, visit } from './fixtures'

test.beforeEach(async ({ page, context, signedIn, ntfy }) => {
  ntfy.reset()
  // 後台兩秒內共用上一次的查詢；等它過期，畫面才會是還原後的內容。
  await page.waitForTimeout(2000)
  await context.addCookies(signedIn.cookies)
})

test('只用鍵盤發送測試，收到與沒收到分開顯示', async ({ page, ntfy }, info) => {
  const shot = (name: string) => page.screenshot({ path: `../artifacts/e2e/${info.project.name}-測試通知-${name}.png`, fullPage: true })
  await page.goto('/')
  await visit(page, '測試通知')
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
  const code = await page.getByText(/^測試碼 /).getByRole('link').innerText()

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

  await visit(page, '操作紀錄')
  const entries = page.getByRole('main').getByRole('listitem')
  await expect(entries.nth(0)).toContainText('未驗證送達')
  await expect(entries.nth(1)).toContainText(code)
  await expect(entries.nth(1)).toContainText('測試接收端已收到')
})

test('放大文字後測試頁沒有橫向捲動', async ({ page, notificationAdmin }) => {
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await expect(page.getByRole('radio', { name: 'lab-nas' })).toBeVisible()
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await page.getByRole('radio', { name: 'lab-nas' }).check()
  await page.getByRole('button', { name: '發送測試' }).click()
  await expect(page.getByText('已收到相同的測試碼')).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
})

test('鍵盤預覽新建與既有帳號，取消不寫入', async ({ page, ntfy, consoleErrors }) => {
  ntfy.users = [...(ntfy.users as object[]), { username: 'other', role: 'user' }]
  await page.goto('/test')
  await expect(page.getByRole('button', { name: '管理設定' })).toBeVisible()
  await tabTo(page, page.getByRole('button', { name: '管理設定' }))
  await page.keyboard.press('Enter')
  await page.getByLabel('允許主題').fill('lab-home')
  await page.getByRole('button', { name: '預覽差異' }).press('Enter')
  await expect(page.getByRole('heading', { name: '核對變更' })).toBeFocused()
  await expect(page.getByText(/共 6 項變更/)).toBeVisible()
  await expectAccessible(page)
  await page.getByRole('button', { name: '返回編輯' }).press('Enter')
  await page.getByLabel('使用現有帳號').check()
  await page.getByLabel('發送帳號').selectOption('ups')
  await page.getByLabel('接收帳號').selectOption('other')
  await page.getByRole('button', { name: '預覽差異' }).press('Enter')
  await expect(page.getByText(/共 4 項變更/)).toBeVisible()
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  expect(ntfy.writes).toEqual([])
  const other = await page.context().newPage()
  await other.goto('/test')
  await other.getByRole('button', { name: '管理設定' }).click()
  await other.getByRole('button', { name: '預覽差異' }).click()
  await expect(other.getByRole('heading', { name: '核對變更' })).toBeVisible()
  await other.close()
  await page.getByRole('button', { name: '確認執行' }).click()
  await expect(page.getByText(/計畫已失效/)).toBeVisible()
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('409')])
  expect(ntfy.writes).toEqual([])
})

// 失敗時也不可把自訂通知本文存入報告。
test.use({ screenshot: 'off' })
test('命名模板只在確認後送出並清除失效回應', async ({ page, notificationAdmin, ntfy, consoleErrors }) => {
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await page.getByRole('radio', { name: '模板測試' }).check()
  await page.getByRole('radio', { name: 'lab-alerts' }).check()
  await page.locator('summary').filter({ hasText: '自訂模板設定' }).click()
  await page.locator('#registration').fill('ce-proxmox')
  await page.getByRole('button', { name: '登錄名稱' }).press('Enter')
  await expect(page.locator('#registration')).toBeFocused()
  await page.getByRole('button', { name: '解除登錄 ce-proxmox' }).press('Enter')
  await expect(page.locator('#registration')).toBeFocused()
  const editor = page.locator('#template-json')
  const preview = page.getByRole('button', { name: '預覽模板' })
  await editor.fill('{\n!')
  await preview.press('Enter')
  await expect(editor).toBeFocused()
  await expect(page.getByRole('alert')).toContainText('第 2 行')
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('400')])
  await editor.fill(JSON.stringify({ note: 'CE_TEMPLATE_PRIVATE_INPUT'.repeat(600) }))
  await preview.press('Enter')
  await expect(page.getByRole('heading', { name: '送出摘要' })).toBeFocused()
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  await page.locator('#template-example').press('Enter')
  await expect(page.locator('#template-send')).toHaveCount(0)
  // 格式與圖示獨立於事件；不合規時在本機擋下，不取圖。
  const icon = page.locator('#template-icon')
  await page.getByRole('checkbox', { name: '本文使用 Markdown' }).press('Space')
  await icon.fill('http://cdn.example.com/a.png')
  await preview.press('Enter')
  await expect(icon).toBeFocused()
  await expect(icon).toHaveAccessibleDescription(/不可包含帳號密碼/)
  await expectAccessible(page)
  await icon.fill('https://cdn.example.com/icon.png')
  await preview.press('Enter')
  await expect(page.getByRole('heading', { name: '本機預估' })).toBeFocused()
  await expectAccessible(page)
  expect(ntfy.writes).toHaveLength(0)
  await page.keyboard.press('Tab')
  await expect(page.locator('#template-send')).toBeFocused()
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: 'lab-alerts 的測試結果' })).toBeFocused()
  await expect(page.getByRole('heading', { name: 'ntfy 實際結果' })).toBeVisible()
  await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
  expect(ntfy.writes).toEqual(['POST /lab-alerts'])
  expect(ntfy.requests.filter(({ path }) => path === '/lab-alerts').map(({ options }) => options)).toEqual([['grafana', 'true', 'https://cdn.example.com/icon.png']])
  await expectAccessible(page)
  await page.locator('#template-reset').press('Enter')
  await expect(icon).toHaveValue('')
  await expect(page.getByRole('heading', { name: 'ntfy 實際結果' })).toHaveCount(0)
  await page.locator('#template-example').press('Enter')
  let release!: () => void
  const held = new Promise<void>(resolve => { release = resolve })
  const path = '**/api/test-notifications/template/preview'
  await page.route(path, async route => {
    const response = await route.fetch()
    await held
    await route.fulfill({ response })
  }, { times: 1 })
  const started = page.waitForRequest(path)
  await preview.press('Enter')
  await started
  await editor.fill('{}')
  release()
  await expect(preview).toBeEnabled()
  await expect(page.locator('#template-send')).toHaveCount(0)
  await page.route(path, route => route.fulfill({ status: 401, json: {} }))
  await preview.press('Enter')
  await expect(page.getByLabel('管理員密碼')).toBeVisible()
  await expect(editor).toHaveCount(0)
  expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('401')])
})

test('模板送出後等待期間不能重新整理，離頁或登出後不顯示晚到的結果', async ({ page, notificationAdmin, ntfy }) => {
  const path = '**/api/test-notifications/template'
  /** 後台照常送出，但延後把結果交給頁面。arrived 代表後台已處理完；deliver 放行並等頁面收到。 */
  const hold = async () => {
    let arrive!: () => void, release!: () => void
    const arrived = new Promise<void>((resolve) => { arrive = resolve })
    const held = new Promise<void>((resolve) => { release = resolve })
    await page.route(path, async (route) => {
      const response = await route.fetch()
      arrive()
      await held
      await route.fulfill({ response })
    }, { times: 1 })
    const deliver = async () => {
      const received = page.waitForResponse(path)
      release()
      await (await received).finished()
    }
    return { arrived, deliver }
  }
  /** 載入範例、預覽並確認送出一次。 */
  const send = async () => {
    await page.getByRole('radio', { name: '模板測試' }).check()
    await page.getByRole('radio', { name: 'lab-alerts' }).check()
    await page.locator('#template-example').press('Enter')
    await page.getByRole('button', { name: '預覽模板' }).press('Enter')
    await expect(page.getByRole('heading', { name: '本機預估' })).toBeFocused()
    await page.locator('#template-send').press('Enter')
  }
  const result = page.getByRole('heading', { name: 'lab-alerts 的測試結果' })
  const reload = page.getByRole('button', { name: '重新整理' })
  const first = await hold()
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()

  await page.getByRole('button', { name: '管理設定' }).press('Enter')
  const settings = page.getByRole('button', { name: '預覽差異' })
  await expect(settings).toBeEnabled()
  await send()
  await first.arrived
  await expect(settings).toBeDisabled()
  await expect(page.getByText('暫時不能變更收發設定')).toBeVisible()
  await expect(reload).toHaveAttribute('aria-disabled', 'true')
  await expect(page.getByText('通常幾秒內完成')).toBeVisible()
  await expectAccessible(page)
  const reads: string[] = []
  page.on('request', (request) => { if (request.method() === 'GET' && request.url().includes('/api/')) reads.push(request.url()) })
  await reload.click({ force: true })
  await reload.press('Enter')
  await reload.press('Space')
  await first.deliver()
  await expect(result).toBeFocused()
  await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
  await expect(page.getByText(/^追蹤碼 /).getByRole('link')).toHaveAttribute('href', /trackingId=/)
  expect(reads).toEqual([])
  await expect(settings).toBeEnabled()
  expect(ntfy.writes).toEqual(['POST /lab-alerts'])
  await expectAccessible(page)
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)

  // 結束後恢復，基本與自訂模式也能重新整理。
  for (const name of ['模板測試', '基本測試', '自訂通知']) {
    await page.getByRole('radio', { name }).check()
    await expect(reload).toHaveAttribute('aria-disabled', 'false')
    const reading = page.waitForResponse('**/api/test-notifications/settings')
    await reload.press('Enter')
    await (await reading).finished()
    await expect(page.getByText('後台已回應')).toBeAttached()
  }

  // 離頁後才收到的結果不顯示，也不重送。
  const second = await hold()
  await send()
  await second.arrived
  await visit(page, '操作紀錄')
  await expect(page.getByRole('heading', { level: 1, name: '操作紀錄' })).toBeFocused()
  await second.deliver()
  await visit(page, '測試通知')
  await expect(page.getByRole('radio', { name: '基本測試' })).toBeChecked()
  await expect(result).toHaveCount(0)
  expect(ntfy.writes).toHaveLength(2)

  // 等待期間登出，重新登入後仍不顯示。
  const third = await hold()
  await send()
  await third.arrived
  const menu = page.getByRole('button', { name: '選單', exact: true })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('button', { name: '登出' }).click()
  await expect(page.getByLabel('管理員密碼')).toBeVisible()
  await third.deliver()
  await expect(result).toHaveCount(0)
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await expect(page.getByRole('radio', { name: '基本測試' })).toBeChecked()
  await expect(result).toHaveCount(0)
  expect(ntfy.writes).toEqual(Array(3).fill('POST /lab-alerts'))
})

test.describe('自訂通知', () => {
  test('鍵盤預覽與確認、雙視窗及登出清除', async ({ page, notificationAdmin, ntfy, consoleErrors }) => {
    await page.goto(`${notificationAdmin}/test`)
    await page.getByLabel('管理員密碼').fill(password)
    await page.getByRole('button', { name: '登入' }).click()
    await expect(page.getByLabel('基本測試')).toBeChecked()
    await page.getByLabel('自訂通知', { exact: true }).check()
    await page.getByLabel('lab-alerts', { exact: true }).check()
    await page.locator('#custom-message').fill('<i>測試🙂</i>\n' + '字'.repeat(80))
    await page.locator('#custom-tags').fill('a'.repeat(33))
    await page.getByRole('button', { name: '預覽通知' }).press('Enter')
    await expect(page.locator('#custom-tags')).toBeFocused()
    expect(consoleErrors.splice(0)).toEqual([expect.stringContaining('400')])
    await page.locator('#custom-tags').fill('a, a, b')
    await page.getByRole('button', { name: '預覽通知' }).press('Enter')
    await expect(page.getByRole('heading', { name: '自訂通知預覽' })).toBeFocused()
    await expect(page.locator('#custom-preview i')).toHaveCount(0)
    await expectAccessible(page)
    await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
    const other = await page.context().newPage()
    await other.goto(`${notificationAdmin}/test`)
    await other.getByLabel('自訂通知', { exact: true }).check()
    await expect(other.locator('#custom-message')).toHaveValue('')
    await other.close()
    expect(ntfy.writes).toHaveLength(0)
    await page.getByRole('button', { name: '確認發送' }).press('Enter')
    await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
    expect(ntfy.writes).toEqual(['POST /'])
    const menu = page.getByRole('button', { name: '選單', exact: true })
    if (await menu.isVisible()) await menu.click()
    await page.getByRole('button', { name: '登出' }).click()
    await expect(page.getByLabel('管理員密碼')).toBeVisible()
    await expect(page.locator('#custom-message')).toHaveCount(0)
  })
})

// 1×1 的 PNG，只用來確認瀏覽器成功顯示。
const pixel = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==', 'base64')

test('Markdown 預覽不執行內容也不自動連外，圖示按下才載入', async ({ page, notificationAdmin, ntfy, consoleErrors }, info) => {
  // 圖片主機由測試攔截，不會真的連外；記下每個離開後台的請求。
  const outside: { url: string; referer?: string }[] = []
  await page.context().route((url) => url.hostname !== '127.0.0.1', async (route) => {
    const request = route.request()
    outside.push({ url: request.url(), referer: (await request.allHeaders()).referer })
    const name = new URL(request.url()).pathname
    if (name.startsWith('/icon')) return route.fulfill({ contentType: 'image/png', body: pixel })
    if (name === '/login.png') return route.fulfill({ status: 401, contentType: 'text/html', body: '登入' })
    if (name === '/broken.png') return route.fulfill({ contentType: 'image/png', body: 'not an image' })
    return route.fulfill({ status: 404 })
  })
  const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await page.getByRole('radio', { name: '自訂通知' }).check()
  await page.getByRole('radio', { name: 'lab-alerts' }).check()
  await page.getByRole('radio', { name: 'Markdown' }).check()

  const message = page.locator('#custom-message')
  const body = page.locator('#custom-panel-preview [data-body]')
  const tabs = page.getByRole('tab')
  const narrow = await page.getByRole('tablist').isVisible()
  expect(narrow).toBe(info.project.name === '窄螢幕')
  /** 窄螢幕以鍵盤切換頁籤；寬螢幕兩邊並排，不需要切換。 */
  const showPanel = async (name: '原文' | '預覽') => {
    if (!narrow || await tabs.filter({ hasText: name }).getAttribute('aria-selected') === 'true') return
    await page.locator('[role=tab][aria-selected=true]').press(name === '預覽' ? 'ArrowRight' : 'ArrowLeft')
    await expect(tabs.filter({ hasText: name })).toBeFocused()
  }

  const hostile = '<script>window.hacked = 1</script>\n\n<img src="https://cdn.example.com/html.png" onerror="window.hacked = 1">\n\n[壞連結](javascript:window.hacked=1) ![內文圖](https://cdn.example.com/body.png)\n\n[好連結](https://example.com/docs)'
  await message.fill(hostile)
  await showPanel('預覽')
  await expect(message).toBeVisible({ visible: !narrow })
  await expect(body).toContainText('<script>window.hacked = 1</script>')
  await expect(body).toContainText('［圖片：內文圖］')
  await expect(body.getByRole('link')).toHaveCount(1)
  await expect(body.locator('img, script')).toHaveCount(0)
  expect(await page.evaluate(() => 'hacked' in window)).toBe(false)
  await expectAccessible(page)

  // 長網址、長單字與程式碼都留在預覽區內。
  await showPanel('原文')
  await message.fill(`**備份失敗**\n\n- 主機：\`pve01\`\n\n\`\`\`\n${'  long_command --flag '.repeat(20)}\n${'x'.repeat(200)}\n\`\`\`\n\n<https://example.com/${'a'.repeat(200)}>`)
  await showPanel('預覽')
  await expect(body.locator('strong')).toHaveText('備份失敗')
  expect(await overflow()).toBeLessThanOrEqual(0)
  await page.screenshot({ path: `../artifacts/e2e/${info.project.name}-自訂通知-Markdown.png`, fullPage: true })
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  expect(await overflow()).toBeLessThanOrEqual(0)
  await page.evaluate(() => { document.documentElement.style.fontSize = '' })

  const icon = page.locator('#custom-icon')
  const load = page.getByRole('button', { name: '載入圖示' })
  const image = page.getByRole('img', { name: '通知圖示' })
  await icon.fill('https://cdn.example.com/icon.png?v=1')
  await expect(load).toBeVisible()
  expect(outside).toEqual([])
  await load.press('Enter')
  await expect(image).toBeVisible()
  await expect.poll(() => image.evaluate((element: HTMLImageElement) => element.naturalWidth)).toBe(1)
  await expect(page.getByRole('button', { name: '收起圖示' })).toBeFocused()
  await expectAccessible(page)
  expect(outside).toEqual([{ url: 'https://cdn.example.com/icon.png?v=1', referer: undefined }])

  // 換址後不自動重取；失效、需登入與不是圖片的網址都只影響圖示。
  for (const name of ['missing.png', 'login.png', 'broken.png']) {
    await icon.fill(`https://cdn.example.com/${name}`)
    await expect(image).toHaveCount(0)
    const before = outside.length
    await page.waitForTimeout(200)
    expect(outside).toHaveLength(before)
    await load.press('Enter')
    await expect(page.getByText('圖示無法載入')).toBeVisible()
    await expect(body.locator('strong')).toHaveText('備份失敗')
    expect(outside.slice(before)).toEqual([{ url: `https://cdn.example.com/${name}`, referer: undefined }])
  }
  await expectAccessible(page)
  for (const error of consoleErrors.splice(0)) expect(error).toMatch(/Failed to load resource.*(404|401)/)

  // 本機預覽不會解鎖發送；確認後只送一次，內容與格式和確認畫面相同。
  await expect(page.getByRole('button', { name: '確認發送' })).toHaveCount(0)
  await icon.fill('https://cdn.example.com/icon.png')
  await page.getByRole('button', { name: '預覽通知' }).press('Enter')
  await expect(page.getByRole('heading', { name: '自訂通知預覽' })).toBeFocused()
  await expect(page.locator('#custom-preview')).toContainText('https://cdn.example.com/icon.png')
  await expectAccessible(page)
  expect(ntfy.writes).toEqual([])
  await page.getByRole('button', { name: '確認發送' }).press('Enter')
  await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
  expect(ntfy.writes).toEqual(['POST /'])
  expect(ntfy.messages).toEqual([expect.objectContaining({ markdown: true, icon: 'https://cdn.example.com/icon.png' })])

  // 離頁後再回來，不留下圖示也不重新連線。
  const before = outside.length
  await visit(page, '操作紀錄')
  await visit(page, '測試通知')
  await page.getByRole('radio', { name: '自訂通知' }).check()
  await expect(icon).toHaveValue('')
  await expect(page.getByRole('radio', { name: '純文字' })).toBeChecked()
  expect(outside).toHaveLength(before)
})

test('鍵盤使用 Markdown 快捷鍵，焦點與選取留在本文', async ({ page, notificationAdmin, ntfy }) => {
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await page.getByRole('radio', { name: '自訂通知' }).check()
  await page.getByRole('radio', { name: 'Markdown' }).check()
  const message = page.locator('#custom-message')
  await message.fill('備份成功')
  await message.press('ControlOrMeta+a')
  await page.getByRole('button', { name: '粗體' }).press('Enter')
  await expect(message).toBeFocused()
  await expect(message).toHaveValue('**備份成功**')
  // 選取留在文字上，可以直接改寫；復原會回到套用之前。
  await page.keyboard.insertText('備份失敗')
  await expect(message).toHaveValue('**備份失敗**')
  await message.press('ControlOrMeta+z')
  await message.press('ControlOrMeta+z')
  await expect(message).toHaveValue('備份成功')
  await message.press('End')
  await page.getByRole('button', { name: '連結' }).press('Enter')
  await page.keyboard.insertText('https://example.com')
  await expect(message).toHaveValue('備份成功[說明文字](https://example.com)')
  await message.press('ControlOrMeta+a')
  await page.getByRole('button', { name: '清單' }).press('Enter')
  await expect(message).toHaveValue('- 備份成功[說明文字](https://example.com)')
  expect(ntfy.writes).toEqual([])
})

test('鍵盤套用清單與行內程式碼，可一次復原且舊確認失效', async ({ page, notificationAdmin, ntfy }) => {
  const outside: string[] = []
  await page.route('https://cdn.example.com/**', (route) => { outside.push(route.request().url()); return route.abort() })
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await page.getByRole('radio', { name: '自訂通知' }).check()
  await page.getByRole('radio', { name: 'lab-alerts' }).check()
  await page.getByRole('radio', { name: 'Markdown' }).check()
  await page.locator('#custom-icon').fill('https://cdn.example.com/icon.png')
  const message = page.locator('#custom-message')
  const confirm = page.getByRole('button', { name: '確認發送' })
  const selected = () => message.evaluate((field: HTMLTextAreaElement) => field.value.slice(field.selectionStart, field.selectionEnd))

  // 第一項連同換行一起選取，第二項只選取到行尾。
  for (const [label, keys, after, selection] of [
    ['清單', ['Shift+ArrowDown'], '- 執行 echo `date`\n第二行', '- 執行 echo `date`'],
    ['行內程式碼', ['Shift+End'], '`` 執行 echo `date` ``\n第二行', '執行 echo `date`'],
  ] as const) {
    const before = '執行 echo `date`\n第二行'
    await message.fill(before)
    await page.getByRole('button', { name: '預覽通知' }).press('Enter')
    await expect(page.getByRole('heading', { name: '自訂通知預覽' })).toBeFocused()
    await expect(confirm).toBeVisible()

    await message.press('ControlOrMeta+Home')
    for (const key of keys) await message.press(key)
    await tabTo(page, page.getByRole('button', { name: label, exact: true }), 'Shift+Tab')
    await page.keyboard.press('Enter')
    await expect(message).toBeFocused()
    await expect(message).toHaveValue(after)
    expect(await selected()).toBe(selection)
    await expect(confirm).toHaveCount(0)

    await page.keyboard.press('ControlOrMeta+z')
    await expect(message).toBeFocused()
    await expect(message).toHaveValue(before)
    await expect(confirm).toHaveCount(0)
  }
  expect(ntfy.writes).toEqual([])
  expect(outside).toEqual([])
})

test('確認後逐題驗證，離頁再回來只讀取作業', async ({ page, notificationAdmin, ntfy }) => {
  await page.goto(`${notificationAdmin}/test`)
  await page.getByLabel('管理員密碼').fill(password)
  await page.getByRole('button', { name: '登入' }).click()
  await page.getByRole('button', { name: '管理設定' }).click()
  await page.getByLabel('允許主題').fill('lab-alerts')
  await page.getByRole('button', { name: '預覽差異' }).click()
  await page.getByRole('button', { name: '確認執行' }).press('Enter')
  await expect(page.getByRole('heading', { name: '待驗證' })).toBeFocused()
  await expectAccessible(page)
  await page.reload()
  await expect(page.getByRole('button', { name: '啟用綁定' })).toBeDisabled()
  expect(ntfy.writes).toHaveLength(6)
  await page.getByRole('button', { name: '發送驗證通知到 lab-alerts' }).press('Enter')
  await expect(page.getByText(/後台已收到/)).toBeVisible()
  // 收件證據先於修訂讀回，等步驟恢復鍵盤操作才按 Enter。
  await expect(page.getByRole('button', { name: '啟用綁定' })).toBeEnabled()
  await expect(page.getByRole('heading', { name: '待驗證' })).toBeFocused()
  await page.getByRole('button', { name: '啟用綁定' }).press('Enter')
  await expect(page.getByRole('heading', { name: /收發設定 · 已啟用/ })).toBeVisible()
  expect(ntfy.writes).toHaveLength(7)
  await page.getByLabel('自訂通知', { exact: true }).check()
  await page.getByRole('radio', { name: 'lab-alerts', exact: true }).check()
  await page.locator('#custom-message').fill('中文🙂\n' + 'a'.repeat(100))
  await page.getByRole('button', { name: '預覽通知' }).press('Enter')
  await expect(page.getByRole('heading', { name: '自訂通知預覽' })).toBeFocused()
  await expectAccessible(page)
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await page.getByRole('button', { name: '確認發送' }).press('Enter')
  await expect(page.getByRole('heading', { name: 'lab-alerts 的測試結果' })).toBeFocused()
  await expect(page.getByText('已收到相同識別碼的通知')).toBeVisible()
  await expectAccessible(page)
  expect(ntfy.writes).toHaveLength(8)
})
