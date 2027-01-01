import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test } from 'vitest'
import { session } from './session'
import { useFakeServer, writes } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

test('模板範例只預覽，編輯或重設使確認失效', async () => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/test-notifications/settings'], { canTemplate: true })
  const { app } = await open('/test')
  await app.get('input[value=template]').setValue()
  await app.get('input[value=lab-home]').setValue()
  await settle()
  await app.get('#template-example').trigger('click')
  expect((app.get('#template-json').element as HTMLTextAreaElement).value.includes('firing')).toBe(true)
  server.reply = () => Response.json({ name: 'grafana', bytes: 42, estimate: { title: 'test', message: 'ok', priority: 3 } })
  await app.get('main form').trigger('submit')
  await settle()
  expect(app.find('#template-send').exists()).toBe(true)
  await app.get('#template-json').setValue('{"a":1}')
  expect(app.find('#template-send').exists()).toBe(false)
  server.reply = () => Response.json({ code: 'invalid-input', line: 3, column: 2, title: '請檢查 JSON' }, { status: 400 })
  await app.get('main form').trigger('submit')
  await settle()
  expect(app.get('#json-error').text()).toContain('第 2 行，第 2 欄')
  expect(document.activeElement?.id).toBe('template-json')
  await app.get('#template-reset').trigger('click')
  expect((app.get('#template-json').element as HTMLTextAreaElement).value === '').toBe(true)
  expect(server.changes.map(c => c.call)).toEqual(Array(2).fill('POST /api/test-notifications/template/preview'))
})

test('從通知模板前來時預選名稱，仍須預覽與確認', async () => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/test-notifications/settings'], { canTemplate: true })
  server.content['/api/test-notifications/templates'].items.push({ id: 'own', name: 'ce-proxmox' })
  const { app } = await open('/test?template=own')
  expect((app.get('input[value=template]').element as HTMLInputElement).checked).toBe(true)
  expect((app.get('#template-name').element as HTMLSelectElement).value).toBe('own')
  expect(app.find('#template-send').exists()).toBe(false)
  expect(server.changes).toEqual([])
})

test.each([[false, 'own', '目前不能使用模板測試'], [true, 'gone', '已解除登錄']])('無法預選時說明原因（開放：%s，%s）', async (canTemplate, id, reason) => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/test-notifications/settings'], { canTemplate })
  const { app } = await open(`/test?template=${id}`)
  expect(text(app)).toContain(reason)
})

test('發送後修訂更新仍保留本次核對資訊', async () => {
  const server = useFakeServer({ authenticated: true })
  const settings = server.content['/api/test-notifications/settings']
  settings.canCustom = true
  const { app } = await open('/test')
  await app.get('input[value=custom]').setValue()
  await app.get('input[value=lab-home]').setValue()
  await app.get('#custom-message').setValue('a')
  server.reply = () => Response.json({ topic: 'lab-home', message: 'a', priority: 3, tags: [] })
  await app.get('main form').trigger('submit')
  await settle()
  let release = () => {}
  server.holdPath = '/api/test-notifications/custom'
  server.hold = new Promise(resolve => { release = resolve })
  server.reply = () => Response.json({ ...accepted, auditSaved: false })
  await app.get('#custom-send').trigger('click')
  settings.revision++
  await app.findAll('button').find(b => b.text().includes('重新整理'))!.trigger('click')
  await settle()
  release()
  await settle()
  expect(text(app).includes('請自行記下追蹤碼')).toBe(true)
  expect(text(app).includes('ABC123')).toBe(true)
})

test.each([
  ['收到結果', () => Response.json({ ...accepted, topic: 'lab-alerts', auditSaved: false }), ['已接受', '已收到相同識別碼的通知', '追蹤碼 ABC123', '請自行記下追蹤碼'], '/audit?trackingId=ABC123'],
  ['斷線', () => { throw new TypeError('Failed to fetch') }, ['結果未知', '依主題與時間找這次的追蹤碼'], '/audit'],
] as [string, () => Response, string[], string][])('模板送出後按頁首重新整理，%s仍留在畫面上', async (_, reply, parts, link) => {
  const { server, app, hold } = await previewTemplate()
  const release = hold()
  server.reply = reply
  await app.get('#template-send').trigger('click')
  const reads = () => server.calls.filter((call) => call === 'GET /api/test-notifications/settings').length
  const before = reads()
  const button = app.findAll('main button').find((b) => b.text() === '重新整理')!
  await button.trigger('click')
  await settle()
  release()
  await settle()

  for (const part of ['lab-alerts 的測試結果', ...parts]) expect(text(app)).toContain(part)
  expect(app.get('main section a').attributes('href')).toBe(link)
  expect(document.activeElement?.id).toBe('result-heading')
  expect(server.changes.map((c) => c.call)).toEqual(['POST /api/test-notifications/template/preview', 'POST /api/test-notifications/template'])
  // 等待期間的點擊不會延後執行，結束後才恢復。
  expect(reads()).toBe(before)
  expect(button.attributes('aria-disabled')).toBe('false')
  await button.trigger('click')
  await settle()
  expect(reads()).toBe(before + 1)
})

/** 開啟測試頁並完成模板預覽，停在確認發送之前。hold 延後試送的回應，傳回放行的函式。 */
async function previewTemplate() {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/test-notifications/settings'], { canTemplate: true, enabled: true, source: 'local', state: 'active' })
  const { app, router } = await open('/test')
  await app.get('input[value=template]').setValue()
  await app.get('input[value=lab-alerts]').setValue()
  await settle()
  await app.get('#template-example').trigger('click')
  server.reply = () => Response.json({ name: 'grafana', bytes: 42, reason: null, estimate: null })
  await app.get('main form').trigger('submit')
  await settle()
  const hold = () => {
    let release = () => {}
    server.holdPath = '/api/test-notifications/template'
    server.hold = new Promise((resolve) => { release = resolve })
    return () => release()
  }
  return { server, app, router, hold }
}

test('等待模板結果時停用收發設定，結束後恢復', async () => {
  const { server, app, hold } = await previewTemplate()
  await app.get('[aria-controls="notification-settings"]').trigger('click')
  const stop = () => app.findAll<HTMLButtonElement>('#notification-settings button').find((b) => b.text() === '停用測試通知')!.element
  const release = hold()
  server.reply = () => Response.json({ ...accepted, topic: 'lab-alerts', auditSaved: false })
  await app.get('#template-send').trigger('click')
  expect(text(app)).toContain('正在等待模板試送結果，暫時不能變更收發設定')
  stop().click()
  await settle()
  release()
  await settle()

  for (const part of ['lab-alerts 的測試結果', '追蹤碼 ABC123', '請自行記下追蹤碼']) expect(text(app)).toContain(part)
  expect(server.changes.map((c) => c.call)).toEqual(['POST /api/test-notifications/template/preview', 'POST /api/test-notifications/template'])
  expect(text(app)).not.toContain('暫時不能變更收發設定')
  stop().click()
  await settle()
  expect(server.changes.at(-1)!.call).toBe('PUT /api/test-notifications/settings')
})

test('收發設定執行期間不能確認模板，避免結果被清掉', async () => {
  const { server, app } = await previewTemplate()
  await app.get('[aria-controls="notification-settings"]').trigger('click')
  let release = () => {}
  server.holdPath = '/api/test-notifications/settings'
  server.hold = new Promise((resolve) => { release = resolve })
  app.findAll<HTMLButtonElement>('#notification-settings button').find((b) => b.text() === '停用測試通知')!.element.click()
  await settle()
  app.get<HTMLButtonElement>('#template-send').element.click()
  await settle()
  release()
  await settle()
  expect(server.changes.map((c) => c.call)).toEqual(['POST /api/test-notifications/template/preview', 'PUT /api/test-notifications/settings'])
})

test('等待模板結果時登入失效，晚到的結果不顯示也不重送', async () => {
  const { server, app, router, hold } = await previewTemplate()
  const release = hold()
  server.reply = () => Response.json({ ...accepted, topic: 'lab-alerts' })
  await app.get('#template-send').trigger('click')
  Object.assign(session, { authenticated: false, expired: true })
  await settle()
  expect(router.currentRoute.value.path).toBe('/login')
  release()
  await settle()
  expect(app.text()).not.toContain('ABC123')
  expect(server.changes).toHaveLength(2)
})

test('晚到的預覽不能覆蓋修改後的本文', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/test-notifications/settings'].canCustom = true
  const { app } = await open('/test')
  await app.get('input[value=custom]').setValue()
  await app.get('input[value=lab-home]').setValue()
  await app.get('#custom-message').setValue('a')
  let release = () => {}
  server.hold = new Promise(resolve => { release = resolve })
  server.reply = () => Response.json({ message: 'a', tags: [] })
  await app.get('main form').trigger('submit')
  await settle()
  await app.get('#custom-message').setValue('b')
  release()
  await settle()
  expect(app.find('#custom-preview').exists()).toBe(false)
})

test('自訂需預覽後明確確認，編輯立即作廢且斷線不重送', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/test-notifications/settings'].canCustom = true
  const { app } = await open('/test')
  expect(app.find('#custom-message').exists()).toBe(false)
  await app.get('input[value=custom]').setValue()
  await app.get('input[value=lab-home]').setValue()
  const message = '<b>中</b>\n🙂'
  await app.get('#custom-message').setValue(message)
  expect(text(app)).toContain('15 / 4096')
  server.reply = () => Response.json({ title: '', message, priority: 3, tags: [], topic: 'lab-home' })
  await app.get('main form').trigger('submit')
  await settle()
  expect(app.get('#custom-preview').text().includes('<b>中</b>')).toBe(true)
  expect(app.find('#custom-preview b').exists()).toBe(false)
  await app.get('#custom-title').setValue('新')
  expect(app.find('#custom-preview').exists()).toBe(false)
  await app.get('main form').trigger('submit')
  await settle()
  server.reply = () => { throw new TypeError('Failed to fetch') }
  await Promise.all([app.get('#custom-send').trigger('click'), app.get('#custom-send').trigger('click')])
  await settle()
  expect(server.changes.map(c => c.call)).toEqual(['POST /api/test-notifications/custom/preview', 'POST /api/test-notifications/custom/preview', 'POST /api/test-notifications/custom'])
  expect(text(app).includes('結果未知')).toBe(true)
  expect(app.find('#custom-send').exists()).toBe(false)
})

test('頁首重新整理會讀取其他分頁更新的設定', async () => {
  const { app, server } = await openTest(() => Response.json({}))
  server.content['/api/test-notifications/settings'].state = 'disabled'
  await app.findAll('button').find(b => b.text().includes('重新整理'))!.trigger('click')
  await settle()
  expect(text(app)).toContain('收發設定 · 已停用')
})

test('檔案模式明確開啟設定後，只預覽差異而不執行', async () => {
  const { app, server } = await openTest(() => Response.json({
    id: 'preview', steps: [{ operation: 'users.create', username: 'cueechoes-sender' }],
    notifications: 1, defaultAccess: 'deny-all', anonymous: [], rules: [], counts: {},
  }))
  await app.get('[aria-controls="notification-settings"]').trigger('click')
  await app.get('#notification-settings textarea').setValue('lab-home')
  await app.get('#notification-settings form').trigger('submit')
  await settle()
  expect(server.changes).toEqual([{ call: 'POST /api/test-notifications/setup/plan', body: {
    sender: 'cueechoes-sender', receiver: 'cueechoes-receiver', mode: 'create', topics: ['lab-home'], days: 365, revision: 0,
  } }])
  expect(text(app)).toContain('確認執行')
  expect(document.activeElement?.textContent).toContain('核對變更')
})

const accepted = {
  topic: 'lab-home', published: 'accepted', publishReason: null as string | null, received: true, receiveReason: null as string | null, trackingId: 'ABC123', auditSaved: true,
}

/** 開啟測試頁並指定後台的回應。 */
async function openTest(reply: () => Response) {
  const server = useFakeServer({ authenticated: true })
  server.reply = reply
  return { server, ...await open('/test') }
}

/** 選擇主題並送出。 */
async function send(app: VueWrapper) {
  await app.get('input[value=lab-home]').setValue()
  await app.get('main form').trigger('submit')
  await settle()
}

const text = (app: VueWrapper) => app.get('main').text().replace(/\s+/g, ' ')

test('只送出主題，分列伺服器與接收端的結果', async () => {
  const { app, server } = await openTest(() => Response.json(accepted))
  expect((app.get('main form').element as HTMLFormElement).checkValidity()).toBe(false)
  await send(app)

  expect(server.changes).toEqual([{ call: 'POST /api/test-notifications', body: { topic: 'lab-home' } }])
  expect(document.activeElement?.textContent).toContain('lab-home 的測試結果')
  const rows = app.findAll('main dl > div').map((row) => row.text())
  expect(rows).toHaveLength(3)
  expect(rows[0]).toMatch(/ntfy 伺服器.*已接受/)
  expect(rows[1]).toMatch(/測試接收端.*已收到相同的測試碼/)
  expect(rows[2]).toContain('無法得知手機是否顯示')
  expect(text(app)).toContain('測試碼 ABC123')
})

test('接收端沒有收到時不宣稱送達', async () => {
  const { app } = await openTest(() => Response.json({ ...accepted, received: false, receiveReason: '測試接收端在 10 秒內沒有收到這則訊息。' }))
  await send(app)

  expect(text(app)).toMatch(/已接受.*未驗證送達.*10 秒內沒有收到/)
  expect(text(app)).not.toContain('已收到')
})

test('被拒絕時不要求查看手機', async () => {
  const { app } = await openTest(() => Response.json({ ...accepted, published: 'rejected', publishReason: '發布缺少授權（HTTP 403）。', received: false, receiveReason: '訊息沒有送出，因此沒有等待收件。', auditSaved: false }))
  await send(app)

  expect(text(app)).toMatch(/沒有接受.*HTTP 403.*未驗證送達/)
  expect(app.findAll('main dl > div')).toHaveLength(2)
  expect(text(app)).toContain('沒有存入操作紀錄')
})

test.each([
  ['斷線', () => { throw new TypeError('Failed to fetch') }],
  ['代理逾時', () => new Response('<html>', { status: 504 })],
  ['空白回應', () => new Response('')],
])('%s時顯示未知而不是失敗，也不重送', async (_, reply) => {
  const { app, server } = await openTest(reply)
  await send(app)

  expect(text(app)).toMatch(/結果未知.*測試可能已經送出.*未驗證送達/)
  expect(text(app)).toContain('不代表沒有送出')
  expect(app.get('main section a').attributes('href')).toBe('/audit')
  expect(server.changes).toHaveLength(1)
})

test('超過次數時說明還要等多久，並收起上一次的結果', async () => {
  const { app, server } = await openTest(() => Response.json(accepted))
  await send(app)
  server.reply = () => Response.json({ code: 'rate-limited', title: '每分鐘最多發送 5 次測試。' }, { status: 429, headers: { 'Retry-After': '17' } })
  await send(app)

  expect(app.get('main [role=alert]').text()).toContain('17 秒後')
  expect(app.find('main section').exists()).toBe(false)
})

test('等待期間重複送出只會執行一次', async () => {
  const { app, server } = await openTest(() => Response.json(accepted))
  await app.get('input[value=lab-home]').setValue()
  let release = () => {}
  server.hold = new Promise((resolve) => { release = resolve })
  await app.get('main form').trigger('submit')
  await settle()
  expect(app.get('main form button').text()).toBe('正在等待收件…')
  await app.get('main form').trigger('submit')
  release()
  await settle()

  expect(server.changes).toHaveLength(1)
})

test('等待期間改選主題後斷線，結果仍屬於送出的主題', async () => {
  const { app, server } = await openTest(() => { throw new TypeError('Failed to fetch') })
  await app.get('input[value=lab-home]').setValue()
  let release = () => {}
  server.hold = new Promise((resolve) => { release = resolve })
  await app.get('main form').trigger('submit')
  await settle()
  await app.get('input[value=lab-alerts]').setValue()
  release()
  await settle()

  expect(app.get('main section h2').text()).toContain('lab-home')
})

test('停用時顯示原因，沒有表單', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/test-notifications'].disabledReason = '部署設定 Writes:SendTest 尚未開放這項操作。'
  const { app } = await open('/test')

  expect(text(app)).toContain('Writes:SendTest')
  expect(app.find('main form').exists()).toBe(false)
})

test('只開放測試通知時，總覽不說可以修改', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = [{ ...writes[0]!, id: 'message.publish', title: '發布' }]
  const { app } = await open('/')

  expect(app.text()).toContain('唯讀管理可用')
})
