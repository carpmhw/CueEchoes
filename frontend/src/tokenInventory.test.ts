import { enableAutoUnmount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest'
import { ApiError } from './api'
import { session } from './session'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'
import { expiringTokens, fetchTokenInventory } from './tokenInventory'

const asOf = '2026-12-25T06:03:00.000Z'

beforeEach(resetApp)
// 所有頁面共用登入狀態，前一項測試留下的頁面會跟著重新載入，請求次數就不準。
enableAutoUnmount(afterEach)

/** 一枚只指定到期時間的 Token。 */
const item = (id: string, expiresAt: string | null) => ({
  username: 'ups', note: null, token: { id, masked: 'tk_…wxyz', label: id, expiresAt, lastAccessAt: null, provisioned: false },
})

/** 後端的盤點回應，可以改壞其中幾項。 */
const view = (changes = {}) => ({ asOf, state: 'complete', totalAccounts: 1, checkedAccounts: 1, failures: [], reason: null, items: [], ...changes })

/** 讓後台固定回傳指定內容，並記錄收到的請求。 */
function answer(reply: () => Response) {
  const calls: string[] = []
  vi.stubGlobal('fetch', async (path: string, init: RequestInit) => {
    calls.push(`${init.method} ${path}`)
    return reply()
  })
  return calls
}

describe('共用查詢', () => {
  test('三個期限以同一個 UTC 基準計算，邊界前後 1 毫秒也正確', async () => {
    const items = [
      item('expired', '2026-12-25T06:02:59.999Z'), item('now', asOf), item('soon', '2026-12-25T06:03:00.001Z'),
      item('7-', '2027-01-01T06:02:59.999Z'), item('7', '2027-01-01T06:03:00.000Z'), item('7+', '2027-01-01T06:03:00.001Z'),
      item('14-', '2027-01-08T06:02:59.999Z'), item('14', '2027-01-08T06:03:00.000Z'), item('14+', '2027-01-08T06:03:00.001Z'),
      item('30-', '2027-01-24T06:02:59.999Z'), item('30', '2027-01-24T06:03:00.000Z'), item('30+', '2027-01-24T06:03:00.001Z'),
      item('forever', null),
    ]
    answer(() => Response.json(view({ items })))

    const inventory = await fetchTokenInventory()

    expect(inventory.counts).toEqual({ 7: 3, 14: 6, 30: 9 })
    expect(expiringTokens(inventory, 7).map((i) => i.token.id)).toEqual(['soon', '7-', '7'])
    expect(expiringTokens(inventory, 14).map((i) => i.token.id)).toEqual(['soon', '7-', '7', '7+', '14-', '14'])
    expect(expiringTokens(inventory, 30).map((i) => i.token.id)).toEqual(['soon', '7-', '7', '7+', '14-', '14', '14+', '30-', '30'])
  })

  test('成功查到零枚時是零，不是缺值', async () => {
    answer(() => Response.json(view({ totalAccounts: 0, checkedAccounts: 0 })))
    expect((await fetchTokenInventory()).counts).toEqual({ 7: 0, 14: 0, 30: 0 })
  })

  test('部分成功時是已查部分的小計，並保留涵蓋範圍與原因', async () => {
    const failures = [{ username: 'nas', state: 'timeout', reason: '逾時。', manual: null }]
    const partial = view({ state: 'partial', totalAccounts: 2, failures, items: [item('a', '2026-12-26T00:00:00Z')] })
    answer(() => Response.json(partial))
    expect(await fetchTokenInventory()).toEqual({ ...partial, counts: { 7: 1, 14: 1, 30: 1 } })
  })

  test('無法判定時三個數量都是缺值', async () => {
    answer(() => Response.json(view({ state: 'unavailable', totalAccounts: null, checkedAccounts: 0, reason: '連不上。' })))
    expect((await fetchTokenInventory()).counts).toEqual({ 7: null, 14: null, 30: null })
  })

  test('載入模組不送出請求，每次呼叫只送一次且不快取', async () => {
    vi.resetModules()
    const calls = answer(() => Response.json(view()))
    const fresh = await import('./tokenInventory')
    expect(calls).toEqual([])
    await fresh.fetchTokenInventory()
    expect(calls).toEqual(['GET /api/tokens'])
    await fresh.fetchTokenInventory()
    expect(calls).toHaveLength(2)
  })

  test('後台錯誤時拒絕，工作階段失效時一併登出', async () => {
    answer(() => new Response(null, { status: 500 }))
    await expect(fetchTokenInventory()).rejects.toMatchObject({ status: 500 })

    session.authenticated = true
    answer(() => new Response(null, { status: 401 }))
    await expect(fetchTokenInventory()).rejects.toBeInstanceOf(ApiError)
    expect(session.authenticated).toBe(false)
  })
})

describe('全域頁', () => {
  /** 清單各列的文字。 */
  const rows = (app: VueWrapper) => app.findAll('[data-token]').map((row) => row.text().replace(/\s+/g, ' '))
  /** 目前套用的期限。 */
  const current = (app: VueWrapper) => app.findAll('nav[aria-label="到期篩選"] [aria-current]').map((link) => link.text().replace(/\s+/g, ' '))
  /** 依名稱按下按鈕。 */
  async function press(app: VueWrapper, name: string) {
    await app.findAll('main button').find((button) => button.text() === name || button.attributes('aria-label') === name)!.trigger('click')
    await settle()
  }
  /** 盤點查詢的次數。 */
  const requests = (server: ReturnType<typeof useFakeServer>) => server.calls.filter((call) => call === 'GET /api/tokens').length
  const edit = '編輯備註：ups nas-backup tk_…wxyz'

  test('從導覽進入，只查詢一次，列出所有項目與帳號連結', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app, router } = await open('/')
    expect(requests(server)).toBe(0)
    await app.get('nav[aria-label="主要功能"] a[href="/tokens"]').trigger('click')
    await settle()

    expect(document.activeElement?.textContent).toBe('Token')
    expect(requests(server)).toBe(1)
    expect(rows(app)).toHaveLength(4)
    expect(current(app)).toEqual(['全部 4'])
    expect(app.findAll('[data-token] a').map((link) => link.attributes('href'))).toEqual(['/accounts/nas/tokens', ...Array(3).fill('/accounts/ups/tokens')])
    await app.get('[data-token] a[href="/accounts/ups/tokens"]').trigger('click')
    await settle()
    expect(router.currentRoute.value.path).toBe('/accounts/ups/tokens')
  })

  test('顯示期限、最近使用的完整天數、異常與缺值', async () => {
    useFakeServer({ authenticated: true })
    const { app } = await open('/tokens')
    const [managed, forever, blank, expired] = rows(app)

    // 差 1 秒滿 11 天，只算完整的 10 天。
    expect(managed).toMatch(/nas.*backup.*tk_…5678.*2026\/12\/30 14:03 到期.*剩 5 天.*最近使用：2026\/12\/15 14:02（10 天前）/)
    expect(managed).toContain('由設定檔維護')
    expect(forever).toMatch(/不到期.*最近使用：.*（不到 1 天前）.*客廳 NAS/)
    expect(blank).toMatch(/沒有填寫用途.*最近使用：沒有紀錄/)
    expect(expired).toMatch(/已在 2026\/12\/25 14:03 到期.*時間異常/)
    expect(app.get('main').text()).toContain('可能是建立時間')
    expect(app.get('main').text()).toContain('不會發送提醒')
  })

  test.each([7, 14, 30] as const)('days=%i 的列數等於同一份查詢的數量', async (days) => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open(`/tokens?days=${days}`)
    const count = { 7: 1, 14: 1, 30: 2 }[days]

    expect(rows(app)).toHaveLength(count)
    expect(current(app)).toEqual([`${days} 天內 ${count}`])
    expect(requests(server)).toBe(1)
  })

  test.each(['days=8', 'days=', 'days', 'days=07', 'days=7&days=30', 'days=abc'])('無效參數回到全部：%s', async (query) => {
    useFakeServer({ authenticated: true })
    const { app } = await open(`/tokens?${query}`)
    expect(rows(app)).toHaveLength(4)
    expect(current(app)).toEqual(['全部 4'])
  })

  test('切換篩選與前後頁只改變顯示，手動更新才重新查詢', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app, router } = await open('/tokens')
    await app.get('a[href="/tokens?days=30"]').trigger('click')
    await settle()
    expect(rows(app)).toHaveLength(2)
    router.back()
    await settle()
    expect(rows(app)).toHaveLength(4)
    router.forward()
    await settle()
    expect(rows(app)).toHaveLength(2)
    expect(requests(server)).toBe(1)

    server.content['/api/tokens'] = { ...server.content['/api/tokens'], items: [] }
    await press(app, '重新整理')
    expect(requests(server)).toBe(2)
    expect(app.get('main').text()).toContain('沒有 30 天內到期的 Token')
  })

  test('更新失敗時保留並標明舊資料', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/tokens')
    server.offline = true
    await press(app, '重新整理')

    expect(app.get('[role=alert]').text()).toMatch(/連不上管理後台.*以下是上次讀到的內容/)
    expect(rows(app)).toHaveLength(4)
  })

  test('部分帳號失敗時標明涵蓋範圍、原因與人工步驟', async () => {
    const server = useFakeServer({ authenticated: true })
    const { items, ...rest } = server.content['/api/tokens']
    server.content['/api/tokens'] = {
      ...rest, state: 'partial', checkedAccounts: 1, items: items.slice(1),
      failures: [{ username: 'nas', state: 'upstreamError', reason: '列出他人 Token回應異常（HTTP 404）。', manual: 'cli-token' }],
    }
    const { app } = await open('/tokens?days=7')
    const text = app.get('main').text()

    expect(text).toContain('2 個帳號只查到 1 個')
    expect(text).toContain('nas')
    expect(text).toContain('HTTP 404')
    expect(text).toContain('ntfy token list')
    // 查到的部分是零枚，但不能讓人以為全部都沒有。
    expect(text).toContain('查詢成功的帳號中，沒有 7 天內到期的 Token')
  })

  test.each([
    { totalAccounts: null, failures: [] },
    { totalAccounts: 1, failures: [{ username: 'ups', state: 'timeout' as const, reason: '逾時。', manual: null }] },
  ])('無法判定時不顯示零枚：$totalAccounts', async (changes) => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/tokens'] = { ...server.content['/api/tokens'], state: 'unavailable', checkedAccounts: 0, items: [], reason: '後台的原因。', ...changes }
    const { app } = await open('/tokens?days=30')
    const text = app.get('main').text()

    expect(text).toMatch(/無法判定.*後台的原因。.*不代表沒有 Token/)
    expect(text).not.toMatch(/沒有 30 天內到期|沒有任何 Token|因此沒有 Token/)
    expect(app.find('nav[aria-label="到期篩選"]').exists()).toBe(false)
    for (const { username } of changes.failures) expect(text).toContain(username)
  })

  test('成功查到沒有一般帳號時直接說明是零枚', async () => {
    const server = useFakeServer({ authenticated: true })
    server.content['/api/tokens'] = { ...server.content['/api/tokens'], totalAccounts: 0, checkedAccounts: 0, items: [] }
    const { app } = await open('/tokens')
    expect(app.get('main').text()).toContain('ntfy 沒有一般帳號，因此沒有 Token')
  })

  test('新增、修改與清除備註只影響指定項目，不重新查詢所有帳號', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/tokens')
    await press(app, edit)
    const input = app.get<HTMLInputElement>('#token-note')
    expect(document.activeElement).toBe(input.element)
    expect(input.element.value).toBe('客廳 NAS')
    expect(input.attributes('maxlength')).toBe('256')
    await input.setValue('  臥室 NAS ')
    await app.get('[data-token] form').trigger('submit')
    await settle()

    expect(server.changes).toEqual([{ call: 'PUT /api/users/ups/tokens/aa11/note', body: { note: '  臥室 NAS ' } }])
    expect(rows(app)[1]).toContain('臥室 NAS')
    expect(app.find('#token-note').exists()).toBe(false)
    expect(document.activeElement?.getAttribute('aria-label')).toBe(edit)
    expect(app.get('main').text()).toContain('已儲存備註')

    await press(app, edit)
    await app.get('#token-note').setValue('')
    await app.get('[data-token] form').trigger('submit')
    await settle()
    expect(rows(app)[1]).not.toContain('臥室')
    expect(app.get('main').text()).toContain('已清除備註')
    expect(requests(server)).toBe(1)
  })

  test('取消或儲存失敗時不改動清單，失敗會保留輸入與原因', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/tokens')
    await press(app, edit)
    await app.get('#token-note').setValue('改掉')
    await press(app, '取消')
    await app.get('[aria-labelledby=discard-heading]').findAll('button')[1]!.trigger('click')
    await settle()
    expect(server.changes).toEqual([])
    expect(rows(app)[1]).toContain('客廳 NAS')
    expect(document.activeElement?.getAttribute('aria-label')).toBe(edit)

    server.rejectNote = () => Response.json({ code: 'changed', title: '這枚 Token 已經不存在，沒有儲存備註。' }, { status: 409 })
    await press(app, edit)
    await app.get('#token-note').setValue('改掉')
    await app.get('[data-token] form').trigger('submit')
    await settle()
    expect(app.get('[data-token] [role=alert]').text()).toContain('沒有儲存備註')
    expect(app.get<HTMLInputElement>('#token-note').element.value).toBe('改掉')
    expect(app.text()).not.toContain('已儲存備註')
  })

  test('盤點完成前不能編輯可能已消失的項目', async () => {
    const server = useFakeServer({ authenticated: true })
    const { app } = await open('/tokens')
    const original = server.content['/api/tokens']
    server.content['/api/tokens'] = { ...original, items: original.items.slice(0, 1) }
    let release = () => {}
    server.hold = new Promise((resolve) => { release = resolve })
    server.holdPath = '/api/tokens'
    await press(app, '重新整理')
    await press(app, edit)
    expect(app.find('#token-note').exists()).toBe(false)
    release()
    await settle()

    expect(rows(app)).toHaveLength(1)
    server.content['/api/tokens'] = original
    await press(app, '重新整理')
    expect(app.find('#token-note').exists()).toBe(false)
    await press(app, edit)
    expect(app.find('#token-note').exists()).toBe(true)
  })
})
