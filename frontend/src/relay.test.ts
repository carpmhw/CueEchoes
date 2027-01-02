import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, describe, expect, test, vi } from 'vitest'
import { actions } from './audit'
import type { RelayDelivery, RelayStatus } from './relay'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

const at = '2026-12-25T06:00:00Z'
/** 一筆投遞，預設是 ntfy 已接受。 */
const delivery = (trackingId: string, more: Partial<RelayDelivery> = {}): RelayDelivery =>
  ({ trackingId, source: 'cloudflare', topic: 'cloudflare', startedAt: at, outcome: 'accepted', upstreamStatus: 200, durationMs: 42, messageId: `m${trackingId}`, unresolved: false, ...more })
/** 已開啟、監聽中且沒有暫停的狀態。 */
const listening: RelayStatus = {
  deployment: 'listening', problem: null, readOnly: false, paused: false, pauseSaved: true, resumeProblem: null, path: '/v1/webhooks/cloudflare', topic: 'cloudflare', template: '',
  history: { lastAccepted: null, lastFailure: null, unresolved: 0 }, refusals: { since: at, counts: { 400: 0, 403: 0, 404: 0, 405: 0, 413: 0, 415: 0, 429: 0, 503: 0 } },
}

/** 以指定的狀態與紀錄啟動後台替身。 */
function serve(status: Partial<RelayStatus> = {}, deliveries: RelayDelivery[] = []) {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/relay/status'] = { ...listening, ...status }
  server.deliveries = deliveries
  return server
}
/** 目前畫面的文字。 */
const text = (app: VueWrapper) => app.get('main').text().replace(/\s+/g, ' ')
/** 依名稱取得主要區域的按鈕。 */
const button = (app: VueWrapper, label: string) => app.findAll<HTMLButtonElement>('main button').find((item) => item.text() === label)
/** 依名稱按下主要區域的按鈕。 */
async function press(app: VueWrapper, label: string) {
  await button(app, label)!.trigger('click')
  await settle()
}
/** 送出的寫入請求。 */
const writes = (calls: string[]) => calls.filter((call) => call.startsWith('POST /api/relay'))
/** 讀取紀錄的請求。 */
const reads = (calls: string[]) => calls.filter((call) => call.startsWith('GET /api/relay/deliveries'))

describe('狀態', () => {
  test.each<[string, Partial<RelayStatus>, string[], string | undefined]>([
    ['沒有開啟', { deployment: 'disabled', paused: true, topic: null, template: null, refusals: null, resumeProblem: '部署設定 Relay:Enabled 沒有開啟轉送。' }, ['部署沒有開啟轉送', 'Relay__Enabled'], undefined],
    ['設定有誤', { deployment: 'unavailable', paused: true, topic: null, template: null, refusals: null, problem: '部署設定 Relay:Port 與監控使用的埠相同。', resumeProblem: '部署設定 Relay:Port 與監控使用的埠相同。' }, ['轉送沒有啟動', 'Relay:Port 與監控使用的埠相同'], undefined],
    ['憑證在執行中失效', { paused: false, problem: '檔案無法讀取。', resumeProblem: '檔案無法讀取。' }, ['目前不能轉送', '檔案無法讀取。'], '暫停轉送'],
    ['唯讀', { readOnly: true, paused: true, resumeProblem: '後台目前以唯讀方式執行。' }, ['目前不能轉送', '後台目前以唯讀方式執行'], '恢復轉送'],
    ['首次啟用', { paused: true }, ['已暫停'], '恢復轉送'],
    ['轉送中', {}, ['轉送中', '純文字'], '暫停轉送'],
    ['使用模板', { template: 'ce-cloudflare' }, ['轉送中', '命名模板', 'ce-cloudflare'], '暫停轉送'],
    ['讀不到暫停狀態', { paused: null, history: null }, ['無法確認是否暫停', '無法取得'], '暫停轉送'],
    ['暫停沒有存入', { paused: true, pauseSaved: false }, ['已暫停', '重新啟動後可能恢復'], '暫停轉送'],
  ])('%s', async (_, status, parts, action) => {
    const server = serve(status)
    const { app } = await open('/relay')
    for (const part of parts) expect(text(app)).toContain(part)
    expect(['暫停轉送', '恢復轉送'].filter((label) => button(app, label))).toEqual(action ? [action] : [])
    if (status.resumeProblem && action === '恢復轉送') {
      expect(button(app, '恢復轉送')!.attributes('aria-disabled')).toBe('true')
      await press(app, '恢復轉送')
    }
    expect(writes(server.calls)).toEqual([])
  })

  test('只複製相對路徑，不以目前的主機推測公開網址', async () => {
    serve()
    const { app } = await open('/relay')
    const write = vi.fn(async (_: string) => {})
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator), { clipboard: { writeText: write } }))
    await app.get('main [aria-label="複製路徑 /v1/webhooks/cloudflare"]').trigger('click')
    expect(write.mock.calls).toEqual([['/v1/webhooks/cloudflare']])
    expect(text(app)).not.toContain(location.host)
    vi.unstubAllGlobals()
  })

  test('分辨驗證拒絕、ntfy 拒絕、未知與接受，沒有紀錄時提示外部核對', async () => {
    const items = [
      delivery('AAAA00000001'),
      delivery('AAAA00000002', { outcome: 'rejected', upstreamStatus: 403, messageId: null }),
      delivery('AAAA00000003', { outcome: 'unknown', upstreamStatus: null, messageId: null, unresolved: true }),
      delivery('AAAA00000004', { outcome: 'pending', upstreamStatus: null, messageId: null, durationMs: null, unresolved: true }),
      delivery('AAAA00000005', { outcome: 'pending', upstreamStatus: null, messageId: null, durationMs: null }),
    ]
    serve({ history: { lastAccepted: items[0]!, lastFailure: items[1]!, unresolved: 2 }, refusals: { since: at, counts: { ...listening.refusals!.counts, 403: 7 } } }, items)
    const { app } = await open('/relay')
    const shown = text(app)
    for (const part of ['7 次', 'Secret 缺少、空白、重複或不符', '不代表請求沒有抵達', 'AAAA00000002', 'ntfy 拒絕（HTTP 403）']) expect(shown).toContain(part)
    const rows = app.findAll('#deliveries li').map((row) => row.text())
    expect(rows).toHaveLength(5)
    for (const [index, part] of ['ntfy 已接受', '沒有寫入這個主題的權限', '訊息可能已經送達', '沒有結果', '處理中'].entries()) expect(rows[index]).toContain(part)
    expect(rows[0]).toContain('mAAAA00000001')
    expect(rows[4]).not.toContain('重送')
    expect(shown).toContain('手機是否顯示要另外確認')
  })

  test('沒有任何紀錄', async () => {
    serve()
    const { app } = await open('/relay')
    expect(text(app)).toContain('還沒有投遞紀錄')
    expect(text(app)).toContain('沒有拒絕任何請求')
  })

  test('讀取失敗時保留上次內容', async () => {
    const server = serve({}, [delivery('AAAA00000001')])
    const { app } = await open('/relay')
    server.offline = true
    await press(app, '重新整理')
    expect(text(app)).toContain('連不上管理後台')
    expect(text(app)).toContain('以下是上次讀到的內容')
    expect(text(app)).toContain('AAAA00000001')
  })
})

describe('暫停與恢復', () => {
  test('各送出一次，完成後重新讀取並說明', async () => {
    const server = serve()
    const { app } = await open('/relay')
    await press(app, '暫停轉送')
    expect(app.get('#relay-notice').text()).toContain('已暫停')
    expect(text(app)).toContain('已經送出的訊息不會撤回')
    await press(app, '恢復轉送')
    expect(app.get('#relay-notice').text()).toContain('已恢復')
    expect(writes(server.calls)).toEqual(['POST /api/relay/pause', 'POST /api/relay/resume'])
  })

  test('處理中重複按下不會再送一次', async () => {
    const server = serve()
    const { app } = await open('/relay')
    let release = () => {}
    server.holdPath = '/api/relay/pause'
    server.hold = new Promise((resolve) => { release = resolve })
    await button(app, '暫停轉送')!.trigger('click')
    await app.get('#relay-toggle').trigger('click')
    release()
    await settle()
    expect(writes(server.calls)).toEqual(['POST /api/relay/pause'])
  })

  test('暫停沒有存入資料庫時顯示失敗，不宣稱已保存', async () => {
    const server = serve()
    const { app } = await open('/relay')
    server.rejectRelay = () => {
      Object.assign(server.content['/api/relay/status'], { paused: true, pauseSaved: false })
      return Response.json({ code: 'storage-unavailable', title: '暫停沒有存入資料庫。' }, { status: 503 })
    }
    await press(app, '暫停轉送')
    expect(app.get('#relay-problem').text()).toContain('暫停沒有存入資料庫')
    expect(app.get('#relay-notice').text()).toBe('')
    expect(text(app)).toContain('重新啟動後可能恢復')
    expect(button(app, '暫停轉送')).toBeDefined()
  })

  test('恢復條件在送出後才改變時說明原因', async () => {
    const server = serve({ paused: true })
    const { app } = await open('/relay')
    server.rejectRelay = () => {
      Object.assign(server.content['/api/relay/status'], { problem: 'Token 無法讀取。', resumeProblem: 'Token 無法讀取。' })
      return Response.json({ code: 'relay-not-ready', title: 'Token 無法讀取。' }, { status: 409 })
    }
    await press(app, '恢復轉送')
    expect(app.get('#relay-problem').text()).toContain('Token 無法讀取。')
    expect(button(app, '恢復轉送')!.attributes('aria-disabled')).toBe('true')
  })

  test('工作階段失效後回到登入頁，重新登入不重播', async () => {
    const server = serve({}, [delivery('AAAA00000001')])
    const { app, router } = await open('/relay?result=accepted')
    server.authenticated = false
    await press(app, '暫停轉送')
    expect(router.currentRoute.value.name).toBe('login')
    expect(app.text()).not.toContain('AAAA00000001')
    await app.get('input[type=password]').setValue('right password')
    await app.get('form').trigger('submit')
    await settle()
    expect(router.currentRoute.value.fullPath).toBe('/relay?result=accepted')
    expect(writes(server.calls)).toEqual(['POST /api/relay/pause'])
    expect(text(app)).toContain('轉送中')
  })

  test('離開後才回來的結果不影響其他頁', async () => {
    const server = serve()
    const { app, router } = await open('/relay')
    let release = () => {}
    server.holdPath = '/api/relay/pause'
    server.hold = new Promise((resolve) => { release = resolve })
    await button(app, '暫停轉送')!.trigger('click')
    await router.push('/settings')
    await settle()
    const before = server.calls.length
    release()
    await settle()
    expect(app.get('h1').text()).toBe('設定')
    expect(app.text()).not.toContain('已暫停')
    expect(server.calls).toHaveLength(before)
  })

  test('操作紀錄有對應的名稱', () => {
    expect([actions['relay.pause'], actions['relay.resume']]).toEqual(['暫停 Webhook 轉送', '恢復 Webhook 轉送'])
  })
})

describe('紀錄', () => {
  const many = Array.from({ length: 120 }, (_, index) => delivery(`B${String(index).padStart(11, '0')}`, index % 2 ? {} : { outcome: 'rejected', upstreamStatus: 401, messageId: null }))

  test('篩選回到第一頁，換頁後焦點移到筆數，條件留在網址', async () => {
    const server = serve({}, many)
    const { app, router } = await open('/relay')
    expect(text(app)).toContain('共 120 筆，第 1／3 頁')
    await press(app, '下一頁')
    expect(document.activeElement?.id).toBe('deliveries-summary')
    expect(router.currentRoute.value.query).toEqual({ page: '2' })
    expect(text(app)).toContain('B00000000050')
    await press(app, '下一頁')
    expect(button(app, '下一頁')!.attributes('aria-disabled')).toBe('true')
    await press(app, '下一頁')
    expect(router.currentRoute.value.query).toEqual({ page: '3' })

    await app.get('#relay-result').setValue('rejected')
    await settle()
    expect(router.currentRoute.value.query).toEqual({ result: 'rejected' })
    expect(document.activeElement?.id).toBe('relay-result')
    expect(text(app)).toContain('共 60 筆，第 1／2 頁')
    expect(reads(server.calls).at(-1)).toBe('GET /api/relay/deliveries?result=rejected&page=1')
    router.back()
    await settle()
    expect(app.get<HTMLSelectElement>('#relay-result').element.value).toBe('')
    expect(text(app)).toContain('第 3／3 頁')
    // 換條件只重新讀取紀錄，不重讀狀態。
    expect(server.calls.filter((call) => call === 'GET /api/relay/status')).toHaveLength(1)
  })

  test('晚到的舊條件不會蓋掉目前的結果', async () => {
    const server = serve({}, many)
    const { app } = await open('/relay')
    let release = () => {}
    server.holdPath = '/api/relay/deliveries?result=rejected&page=1'
    server.hold = new Promise((resolve) => { release = resolve })
    await app.get('#relay-result').setValue('rejected')
    await settle()
    await app.get('#relay-result').setValue('accepted')
    await settle()
    release()
    await settle()
    expect(app.findAll('#deliveries li').every((row) => row.text().includes('ntfy 已接受'))).toBe(true)
  })

  test.each([['?result=bogus&page=-1', '第 1／3 頁'], ['?result=accepted&result=unknown', '第 1／3 頁'], ['?page=9', '這一頁沒有紀錄']])('網址條件 %s 有誤時仍可使用', async (query, part) => {
    serve({}, many)
    const { app } = await open(`/relay${query}`)
    expect(text(app)).toContain(part)
    if (query === '?page=9') {
      await press(app, '回到第 1 頁')
      expect(text(app)).toContain('共 120 筆，第 1／3 頁')
    }
  })

  test('紀錄讀不到時狀態仍可查看', async () => {
    const server = serve({}, many)
    server.failPath = '/api/relay/deliveries?page=1'
    const { app } = await open('/relay')
    expect(text(app)).toContain('轉送中')
    expect(app.get('#deliveries [role=alert]').text()).toContain('504')
    expect(text(app)).not.toContain('還沒有投遞紀錄')
  })
})
