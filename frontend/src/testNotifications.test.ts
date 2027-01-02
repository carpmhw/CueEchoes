import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test, vi } from 'vitest'
import { parseIcon } from './icon'
import { session } from './session'
import { useFakeServer, writes } from './testing/fakeServer'
import iconUrls from './testing/iconUrls.json'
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

const icon = 'https://cdn.example.com/icon.png'

/** 開啟自訂通知並填好主題與本文。預覽由替身依後台規則正規化。 */
async function openCustom() {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/test-notifications/settings'].canCustom = true
  const { app, router } = await open('/test')
  await app.get('input[value=custom]').setValue()
  await app.get('input[value=lab-home]').setValue()
  await app.get('#custom-message').setValue('**粗**')
  /** 要求後台預覽，停在確認發送之前。 */
  const preview = async () => {
    await app.get('main form').trigger('submit')
    await settle()
  }
  const publishes = () => server.changes.filter((c) => c.call === 'POST /api/test-notifications/custom')
  return { server, app, router, preview, publishes }
}

test.each(iconUrls)('圖示網址與後台使用相同測例：$input', ({ input, icon: expected }) => expect(parseIcon(input)).toBe(expected ?? undefined))

test('預設純文字且沒有圖示，送出的內容和過去相同', async () => {
  const { server, app, preview, publishes } = await openCustom()
  expect(app.get<HTMLInputElement>('input[name=format][value=plain]').element.checked).toBe(true)
  expect(app.get<HTMLInputElement>('#custom-icon').element.value).toBe('')
  await preview()
  expect(Object.keys(server.changes[0]!.body as object).sort()).toEqual(['message', 'priority', 'revision', 'tags', 'title', 'topic'])
  expect(app.get('#custom-preview').text()).toContain('純文字')
  expect(app.get('#custom-preview').text()).toContain('圖示：無')
  server.reply = () => Response.json(accepted)
  await app.get('#custom-send').trigger('click')
  await settle()
  expect(publishes().map((c) => c.body)).toEqual([{ topic: 'lab-home', title: '', message: '**粗**', priority: 3, tags: [], revision: 0 }])
})

test('確認內容列出格式與圖示，送出後台正規化後的預覽', async () => {
  const { server, app, preview, publishes } = await openCustom()
  await app.get('input[name=format][value=markdown]').setValue()
  await app.get('#custom-icon').setValue(`  ${icon} `)
  await preview()
  expect(server.changes[0]!.body).toMatchObject({ markdown: true, icon })
  for (const part of ['Markdown', icon, '**粗**']) expect(app.get('#custom-preview').text()).toContain(part)
  server.reply = () => Response.json(accepted)
  await Promise.all([app.get('#custom-send').trigger('click'), app.get('#custom-send').trigger('click')])
  await settle()
  expect(publishes().map((c) => c.body)).toEqual([{ topic: 'lab-home', title: '', message: '**粗**', priority: 3, tags: [], markdown: true, icon, revision: 0 }])
  expect(app.find('#custom-send').exists()).toBe(false)
})

test('不合規的圖示在本機擋下並聚焦欄位，後台指出時也相同', async () => {
  const { server, app, preview } = await openCustom()
  const field = app.get<HTMLInputElement>('#custom-icon')
  const check = () => {
    expect(document.activeElement?.id).toBe('custom-icon')
    expect(field.attributes('aria-invalid')).toBe('true')
    expect(field.attributes('aria-describedby')).toContain('send-error')
    expect(app.get('#send-error').text()).toContain('https://')
    expect(app.find('#custom-send').exists()).toBe(false)
  }
  await field.setValue('http://cdn.example.com/a.png')
  await preview()
  check()
  expect(server.changes).toEqual([])
  await field.setValue(icon)
  expect(field.attributes('aria-invalid')).toBe('false')
  server.reply = () => Response.json({ field: 'icon', code: 'invalid-input', title: '圖示網址必須是 https:// 開頭的完整網址。' }, { status: 400 })
  await preview()
  check()
})

test.each<[string, (app: VueWrapper) => Promise<unknown>]>([
  ['格式', (app) => app.get('input[name=format][value=markdown]').setValue()],
  ['圖示', (app) => app.get('#custom-icon').setValue(icon)],
  ['主題', (app) => app.get('input[value=lab-alerts]').setValue()],
])('變更%s後舊確認與晚到的預覽都失效', async (_, change) => {
  const { server, app, preview, publishes } = await openCustom()
  await preview()
  const old = app.get<HTMLButtonElement>('#custom-send').element
  await change(app)
  expect(app.find('#custom-send').exists()).toBe(false)
  old.click()
  await app.get('#custom-message').setValue('新的內容')
  let release = () => {}
  server.hold = new Promise((resolve) => { release = resolve })
  await app.get('main form').trigger('submit')
  await settle()
  await app.get('#custom-icon').setValue('https://cdn.example.com/b.png')
  release()
  await settle()
  expect(app.find('#custom-send').exists()).toBe(false)
  expect(publishes()).toEqual([])
})

test('設定修訂更新後清除格式與圖示，不能沿用舊確認', async () => {
  const { server, app, preview, publishes } = await openCustom()
  await app.get('input[name=format][value=markdown]').setValue()
  await app.get('#custom-icon').setValue(icon)
  await preview()
  server.content['/api/test-notifications/settings'].revision++
  await app.findAll('button').find((b) => b.text().includes('重新整理'))!.trigger('click')
  await settle()
  expect(app.find('#custom-send').exists()).toBe(false)
  await app.get('input[value=custom]').setValue()
  expect(app.get<HTMLInputElement>('input[name=format][value=plain]').element.checked).toBe(true)
  expect(app.get<HTMLInputElement>('#custom-icon').element.value).toBe('')
  expect(publishes()).toEqual([])
})

test('重設回到空白的純文字草稿並撤銷確認，主題保留', async () => {
  const { server, app, preview } = await openCustom()
  await app.get('input[name=format][value=markdown]').setValue()
  await app.get('#custom-icon').setValue(icon)
  await app.get('#custom-title').setValue('標題')
  await preview()
  await app.get('#custom-reset').trigger('click')
  await settle()
  const value = (id: string) => app.get<HTMLInputElement>(`#custom-${id}`).element.value
  expect([value('title'), value('message'), value('icon'), value('tags'), value('priority')]).toEqual(['', '', '', '', '3'])
  expect(app.get<HTMLInputElement>('input[name=format][value=plain]').element.checked).toBe(true)
  expect(app.get<HTMLInputElement>('input[value=custom]').element.checked).toBe(true)
  expect(app.get<HTMLInputElement>('input[value=lab-home]').element.checked).toBe(true)
  expect(app.find('#custom-send').exists()).toBe(false)
  expect(document.activeElement?.id).toBe('custom-title')
  expect(server.changes).toHaveLength(1)
})

test.each(['離頁', '登入失效'])('等待自訂結果時%s，不顯示晚到的結果也不重送', async (reason) => {
  const { server, app, router, preview, publishes } = await openCustom()
  await app.get('#custom-icon').setValue(icon)
  await preview()
  let release = () => {}
  server.holdPath = '/api/test-notifications/custom'
  server.hold = new Promise((resolve) => { release = resolve })
  server.reply = () => Response.json(accepted)
  await app.get('#custom-send').trigger('click')
  if (reason === '離頁') await router.push('/audit')
  else Object.assign(session, { authenticated: false, expired: true })
  await settle()
  release()
  await settle()
  expect(app.text()).not.toContain('ABC123')
  if (reason === '離頁') {
    await router.push('/test')
    await settle()
    expect(app.text()).not.toContain('ABC123')
    await app.get('input[value=custom]').setValue()
    expect(app.get<HTMLInputElement>('#custom-icon').element.value).toBe('')
  }
  expect(publishes()).toHaveLength(1)
})

test('後台回 401 時回到登入頁，不重送自訂通知', async () => {
  const { server, app, router, preview, publishes } = await openCustom()
  await preview()
  server.reply = () => Response.json({}, { status: 401 })
  await app.get('#custom-send').trigger('click')
  await settle()
  expect(router.currentRoute.value.path).toBe('/login')
  expect(publishes()).toHaveLength(1)
})

/** 依文字尋找自訂內容中的按鈕。 */
const tool = (app: VueWrapper, label: string) => app.findAll('#custom-tools button').find((b) => b.text() === label)!

test.each<[string, string, [number, number], string, string]>([
  ['粗體', '備份成功', [0, 2], '**備份**成功', '備份'],
  ['粗體', 'a', [1, 1], 'a**粗體文字**', '粗體文字'],
  ['行內程式碼', '主機 pve01', [3, 8], '主機 `pve01`', 'pve01'],
  ['連結', '看說明', [1, 3], '看[說明](https://)', 'https://'],
  ['連結', '', [0, 0], '[說明文字](https://)', 'https://'],
  ['清單', '第一\n第二\n第三', [1, 4], '- 第一\n- 第二\n第三', '- 第一\n- 第二'],
  ['清單', '一\n二', [3, 3], '一\n- 二', '- 二'],
  // 選取剛好停在下一行行首時，下一行不算在內。
  ['清單', '第一行\n第二行', [0, 3], '- 第一行\n第二行', '- 第一行'],
  ['清單', '第一行\n第二行', [0, 4], '- 第一行\n第二行', '- 第一行'],
  ['清單', '第一行\n第二行', [0, 5], '- 第一行\n- 第二行', '- 第一行\n- 第二行'],
  ['清單', '第一行\n第二行', [4, 4], '第一行\n- 第二行', '- 第二行'],
  ['清單', '\n第二行', [0, 0], '- \n第二行', '- '],
  ['清單', '\n第二行', [0, 1], '- \n第二行', '- '],
  ['清單', '  縮排\n', [0, 5], '-   縮排\n', '-   縮排'],
  ['清單', '第一行\n', [4, 4], '第一行\n- ', '- '],
])('%s快捷鍵套用到選取範圍：%j', async (label, before, [start, end], after, selected) => {
  const { server, app } = await openCustom()
  expect(app.find('#custom-tools').exists()).toBe(false)
  await app.get('input[name=format][value=markdown]').setValue()
  const field = app.get<HTMLTextAreaElement>('#custom-message')
  await field.setValue(before)
  field.element.setSelectionRange(start, end)
  await tool(app, label).trigger('click')
  await settle()
  const { value, selectionStart, selectionEnd } = field.element
  expect(value).toBe(after)
  expect(value.slice(selectionStart, selectionEnd)).toBe(selected)
  expect(document.activeElement?.id).toBe('custom-message')
  // 快捷鍵改的是原文，預覽與送出的內容都要跟著更新。
  await app.get('main form').trigger('submit')
  await settle()
  expect(server.changes.at(-1)!.body).toMatchObject({ message: after, markdown: true })
})

test('反向選取也不會改到下一行', async () => {
  const { app } = await openCustom()
  await app.get('input[name=format][value=markdown]').setValue()
  const field = app.get<HTMLTextAreaElement>('#custom-message')
  await field.setValue('第一行\n第二行')
  field.element.setSelectionRange(0, 4, 'backward')
  await tool(app, '清單').trigger('click')
  expect(field.element.value).toBe('- 第一行\n第二行')
})

test.each([
  ['單個反引號', 'echo `date`'],
  ['連續反引號', 'a``b'],
  ['不同長度的反引號', '`a` ```b'],
  ['以反引號開始', '`a'],
  ['以反引號結束', 'a`'],
  ['全是反引號', '```'],
  ['兩端都有空格', ' a '],
  ['反引號開始、空格結束', '`a '],
  ['只有前端有空格', ' a'],
  ['全是空格', '  '],
])('行內程式碼保留%s，預覽只有一個片段：%j', async (_, content) => {
  const { app } = await openCustom()
  await app.get('input[name=format][value=markdown]').setValue()
  const field = app.get<HTMLTextAreaElement>('#custom-message')
  for (const [before, after] of [['', ''], ['執行 ', ' 之後']] as const) {
    await field.setValue(before + content + after)
    field.element.setSelectionRange(before.length, before.length + content.length)
    await tool(app, '行內程式碼').trigger('click')
    await settle()
    const { value, selectionStart, selectionEnd } = field.element
    expect(value.slice(selectionStart, selectionEnd)).toBe(content)
    expect(document.activeElement?.id).toBe('custom-message')
    const body = app.get('#custom-panel-preview [data-body]')
    expect(body.findAll('code').map((code) => code.element.textContent)).toEqual([content])
    expect(body.find('pre').exists()).toBe(false)
    expect(body.element.textContent).toBe(before + content + after)
  }
})

test('沒有選取時插入行內程式碼的示例', async () => {
  const { app } = await openCustom()
  await app.get('input[name=format][value=markdown]').setValue()
  const field = app.get<HTMLTextAreaElement>('#custom-message')
  await field.setValue('')
  await tool(app, '行內程式碼').trigger('click')
  const { value, selectionStart, selectionEnd } = field.element
  expect([value, value.slice(selectionStart, selectionEnd)]).toEqual(['`程式碼`', '程式碼'])
})

test('切換格式與頁籤不改原文，本機預覽不會解鎖發送', async () => {
  const { server, app } = await openCustom()
  const field = app.get<HTMLTextAreaElement>('#custom-message')
  const message = '**粗**\n\n  - `a`'
  await field.setValue(message)
  const local = () => app.get('#custom-panel-preview [data-body]')
  expect(local().element.textContent).toBe(message)
  await app.get('input[name=format][value=markdown]').setValue()
  expect(local().find('strong').text()).toBe('粗')

  const [source, view] = app.findAll('[role=tab]')
  expect([source!.attributes('aria-selected'), view!.attributes('aria-selected')]).toEqual(['true', 'false'])
  expect([source!.attributes('tabindex'), view!.attributes('tabindex')]).toEqual(['0', '-1'])
  for (const [key, selected] of [['Home', source], ['End', view], ['End', view], ['ArrowRight', source], ['ArrowLeft', view]] as const) {
    await app.get('[role=tab][aria-selected=true]').trigger('keydown', { key })
    await settle()
    expect(selected!.attributes('aria-selected')).toBe('true')
  }
  expect(document.activeElement).toBe(view!.element)
  await source!.trigger('click')
  await app.get('input[name=format][value=plain]').setValue()
  expect(local().element.textContent).toBe(message)
  expect(field.element.value).toBe(message)
  expect(app.find('#custom-send').exists()).toBe(false)
  expect(server.changes).toEqual([])
})

test('停在預覽頁籤時，本文的錯誤會切回原文並聚焦', async () => {
  const { server, app, preview } = await openCustom()
  const view = app.findAll('[role=tab]')[1]!
  const check = async () => {
    await settle()
    expect(view.attributes('aria-selected')).toBe('false')
    expect(document.activeElement?.id).toBe('custom-message')
  }
  await view.trigger('click')
  server.reply = () => Response.json({ field: 'message', code: 'invalid-input', title: '超過長度' }, { status: 400 })
  await preview()
  await check()
  // 空白由瀏覽器檢查，隱藏的欄位沒有切回來就不會顯示原因。
  await app.get('#custom-message').setValue('')
  await view.trigger('click')
  app.get<HTMLFormElement>('main form').element.reportValidity()
  await check()
})

/** 開啟模板測試並填入內含同名鍵的事件。 */
async function openTemplate(options?: string[]) {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/test-notifications/settings'], { canTemplate: true })
  if (options) server.content['/api/test-notifications/templates'].options = options
  const { app } = await open('/test')
  await app.get('input[value=template]').setValue()
  await app.get('input[value=lab-home]').setValue()
  await settle()
  await app.get('#template-json').setValue(event)
  const preview = async () => {
    await app.get('main form').trigger('submit')
    await settle()
  }
  const publishes = () => server.changes.filter((c) => c.call === 'POST /api/test-notifications/template')
  return { server, app, preview, publishes }
}
const event = '{"markdown": false, "icon": "https://event.example.com/a.png", "n": 1.0}'

test('模板的格式與圖示放在事件之外，未選用時請求和過去相同', async () => {
  const { server, app, preview, publishes } = await openTemplate()
  const post = vi.spyOn(globalThis, 'fetch')
  const sent = () => post.mock.calls.at(-1)![1]!.body
  server.reply = () => Response.json({ name: 'grafana', bytes: 9, reason: '無法預估', estimate: null, markdown: false, icon: null })
  await preview()
  expect(sent()).toBe(`{"topic":"lab-home","revision":0,"templateId":"builtin-grafana","payload":\n${event}}`)
  expect(text(app)).toContain('格式：純文字')
  expect(text(app)).toContain('圖示：無')

  await app.get('#template-markdown').setValue(true)
  expect(app.find('#template-send').exists()).toBe(false)
  await app.get('#template-icon').setValue(` ${icon} `)
  server.reply = () => Response.json({ name: 'grafana', bytes: 9, reason: '無法預估', estimate: null, markdown: true, icon })
  await preview()
  const body = `{"topic":"lab-home","revision":0,"templateId":"builtin-grafana","markdown":true,"icon":"${icon}","payload":\n${event}}`
  expect(sent()).toBe(body)
  expect(text(app)).toContain('格式：Markdown')
  expect(text(app)).toContain(`圖示：${icon}`)
  server.reply = () => Response.json(accepted)
  await app.get('#template-send').trigger('click')
  await settle()
  expect(sent()).toBe(body)
  expect(publishes()).toHaveLength(1)
  post.mockRestore()
})

test('模板選項修改後須重新預覽，圖示不合規時聚焦該欄位，重設會清空', async () => {
  const { server, app, preview, publishes } = await openTemplate()
  // 和後台相同，回覆讀到的選項。
  server.reply = () => {
    const sent = server.changes.at(-1)!.body as { markdown?: boolean; icon?: string }
    return Response.json({ name: 'grafana', bytes: 9, reason: '無法預估', estimate: null, markdown: !!sent.markdown, icon: sent.icon ?? null })
  }
  const field = app.get<HTMLInputElement>('#template-icon')
  for (const change of [() => app.get('#template-markdown').setValue(true), () => field.setValue(icon), () => field.setValue('')]) {
    await preview()
    expect(app.find('#template-send').exists()).toBe(true)
    await change()
    expect(app.find('#template-send').exists()).toBe(false)
  }
  const before = server.changes.length
  const check = () => {
    expect(document.activeElement?.id).toBe('template-icon')
    expect(field.attributes('aria-invalid')).toBe('true')
    expect(field.attributes('aria-describedby')).toContain('json-error')
    expect(app.get('#template-json').attributes('aria-invalid')).toBe('false')
    expect(app.get('#json-error').text()).toContain('https://')
  }
  await field.setValue('http://cdn.example.com/a.png')
  await preview()
  check()
  expect(server.changes).toHaveLength(before)
  await field.setValue(icon)
  server.reply = () => Response.json({ field: 'icon', code: 'invalid-input', title: '圖示網址必須是 https:// 開頭的完整網址。' }, { status: 400 })
  await preview()
  check()
  await app.get('#template-reset').trigger('click')
  expect(field.element.value).toBe('')
  expect(app.get<HTMLInputElement>('#template-markdown').element.checked).toBe(false)
  expect(publishes()).toEqual([])
})

test('未經實測的模板選項停用並說明，仍可試送', async () => {
  const { server, app, preview } = await openTemplate(['markdown'])
  expect(app.get<HTMLInputElement>('#template-markdown').element.disabled).toBe(false)
  expect(app.get<HTMLInputElement>('#template-icon').element.disabled).toBe(true)
  expect(app.get('#template-options').text()).toContain('尚未確認這個 ntfy 版本能套用圖示')
  server.reply = () => Response.json({ name: 'grafana', bytes: 9, reason: '無法預估', estimate: null, markdown: false, icon: null })
  await preview()
  expect(app.find('#template-send').exists()).toBe(true)
})

test('事件文字夾帶選項時視為 JSON 錯誤，不提供確認', async () => {
  const { server, app, preview, publishes } = await openTemplate()
  await app.get('#template-json').setValue(`{"a":1},"icon":"${icon}"`)
  server.reply = () => Response.json({ name: 'grafana', bytes: 7, reason: '無法預估', estimate: null, markdown: false, icon })
  await preview()
  expect(app.find('#template-send').exists()).toBe(false)
  expect(app.get('#json-error').text()).toContain('只能是一個 JSON 物件')
  expect(document.activeElement?.id).toBe('template-json')
  expect(publishes()).toEqual([])
})
