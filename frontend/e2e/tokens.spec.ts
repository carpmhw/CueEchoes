import { expect } from '@playwright/test'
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
