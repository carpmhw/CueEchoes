import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, describe, expect, test, vi } from 'vitest'
import cases from '../../examples/notifications/cases.json'
import evidence from '../../examples/notifications/evidence.json'
import { findIncompatibility, type ExampleFormat } from '../../examples/notifications/compatibility'
import { examples, sources } from './examples'
import { manualVersion } from './manuals'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

/** 依名稱按下主要區域的按鈕。 */
async function press(app: VueWrapper, label: string) {
  const button = app.findAll<HTMLButtonElement>('main button').find((item) => (item.attributes('aria-label') ?? item.text()).trim() === label)
  if (!button) throw new Error(`找不到按鈕：${label}`)
  await button.trigger('click')
  await settle()
}
/** 目前畫面的文字。 */
const text = (app: VueWrapper) => app.get('main').text().replace(/\s+/g, ' ')
/** 依識別碼取得範例的資料。 */
const payload = (id: string) => structuredClone(cases.find((item) => item.id === id)!.payload) as Record<string, any>
/** 主要區域的連結目的地。 */
const links = (app: VueWrapper) => app.findAll('main a').map((a) => a.attributes('href')!)

/** 開放三種測試模式，並登錄範例模板。 */
function openTests({ registered = true, canCustom = true } = {}) {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/test-notifications/settings'], { canTemplate: true, canCustom })
  if (registered) server.content['/api/test-notifications/templates'].items.push({ id: 'own', name: 'ce-proxmox' })
  return server
}
/** 有沒有呼叫任何會送到 ntfy 的端點。預覽不算，它只在後台計算。 */
const published = (calls: string[]) => calls.filter((call) => /^(POST|PUT|DELETE) \/api\/test-notifications/.test(call) && !call.endsWith('/preview'))

describe('相容性規則', () => {
  test('每個來源至少兩筆有效狀態與一筆反例，標示與檢查結果一致', () => {
    expect(Object.keys(sources).sort()).toEqual(['Alertmanager', 'Cloudflare', 'GitHub', 'Grafana', 'Proxmox', 'Synology', 'UPS'])
    for (const source of Object.keys(sources)) {
      const items = examples.filter((item) => item.source === source)
      const reasons = items.map((item) => findIncompatibility((item.template ?? 'root') as ExampleFormat, item.payload))
      expect(reasons).toEqual(items.map((item) => item.expected.rejectBeforePublish ?? null))
      expect(reasons.filter((reason) => !reason).length).toBeGreaterThanOrEqual(2)
      expect(reasons.filter(Boolean).length).toBeGreaterThanOrEqual(1)
    }
    expect(evidence.ntfy).toBe(manualVersion)
  })

  test.each<[string, ExampleFormat, () => unknown, string | null]>([
    ['長字串', 'grafana', () => ({ ...payload('grafana-firing'), message: '字'.repeat(5000) }), null],
    ['多個告警', 'alertmanager', () => ({ ...payload('alertmanager-firing'), alerts: [...payload('alertmanager-firing').alerts, ...payload('alertmanager-firing').alerts] }), null],
    ['空白文字', 'grafana', () => ({ ...payload('grafana-firing'), message: ' \n' }), 'missing-message'],
    ['null', 'ce-proxmox', () => ({ ...payload('pve-error'), title: null }), 'missing-title'],
    ['缺少嚴重度', 'ce-proxmox', () => ({ title: 'a', message: 'b' }), 'missing-severity'],
    ['缺少 alerts', 'alertmanager', () => ({ status: 'firing', receiver: 'lab' }), 'missing-alerts'],
    ['空陣列', 'alertmanager', () => ({ status: 'firing', receiver: 'lab', alerts: [] }), 'empty-alerts'],
    ['其中一則缺少開始時間', 'alertmanager', () => { const data = payload('alertmanager-firing'); return { ...data, alerts: [...data.alerts, { ...data.alerts[0], startsAt: undefined }] } }, 'missing-alerts[].startsAt'],
    ['alerts 不是陣列', 'alertmanager', () => ({ ...payload('alertmanager-firing'), alerts: { a: 1 } }), 'missing-alerts'],
    ['沒有摘要的告警', 'alertmanager', () => { const data = payload('alertmanager-firing'); data.alerts[0].annotations = {}; return data }, null],
    ['本文不是文字', 'grafana', () => ({ ...payload('grafana-firing'), message: { a: 1 } }), 'missing-message'],
    ['編號是 0', 'github', () => { const data = payload('github-opened'); data.issue.number = 0; return data }, null],
    ['未知狀態', 'alertmanager', () => ({ ...payload('alertmanager-firing'), status: 'pending' }), 'unsupported-demo-event'],
    ['未知狀態', 'grafana', () => ({ ...payload('grafana-firing'), status: 'nodata' }), 'unsupported-demo-event'],
    ['留言事件', 'github', () => ({ ...payload('github-opened'), comment: { id: 1 } }), 'unsupported-demo-event'],
    ['issue 缺少網址', 'github', () => { const data = payload('github-opened'); delete data.issue.html_url; return data }, 'missing-issue.html_url'],
    ['原型上的名稱', 'github', () => ({ action: 'constructor', issue: { number: 1, title: 'a', html_url: 'b', user: {} }, repository: {} }), 'missing-issue.user.html_url'],
    ['沒有政策名稱', 'ce-cloudflare', () => ({ text: 'Hello World!' }), null],
    ['空白的內容', 'ce-cloudflare', () => ({ text: ' ', policy_name: 'Tunnel Health' }), 'missing-text'],
    ['不是物件', 'grafana', () => [], 'missing-status'],
    ['是 null', 'root', () => null, 'missing-topic'],
    ['格式與圖示', 'root', () => payload('pve-root-markdown'), null],
    ['格式是文字', 'root', () => ({ ...payload('pve-root-markdown'), markdown: 'true' }), 'invalid-markdown'],
    ['圖示是 null', 'root', () => ({ ...payload('pve-root-markdown'), icon: null }), 'invalid-icon'],
    ['圖示不是 HTTPS', 'root', () => ({ ...payload('pve-root-markdown'), icon: 'http://cdn.example.com/a.png' }), 'invalid-icon'],
    ['模板事件有同名鍵', 'grafana', () => ({ ...payload('grafana-firing'), markdown: 'x', icon: 1 }), null],
  ])('%s（%s）', (_, format, data, reason) => expect(findIncompatibility(format, data())).toBe(reason))
})

test('NAS 與 UPS 以設備類別和資料來源命名，不含硬體型號', () => {
  // 廠商型號多為兩個以上的大寫字母接三位以上的數字。
  expect(JSON.stringify([cases, sources])).not.toMatch(/\b[A-Z]{2,}\d{3,}/)
  expect(sources.Synology!.name).toBe('Synology NAS')
  for (const part of ['NUT', 'SNMP']) expect(sources.UPS!.origin).toContain(`UPS（${part}）`)
  const names = { nas: 'Synology NAS', 'ups-nut': 'UPS（NUT）', 'ups-snmp': 'UPS（SNMP）' }
  for (const [id, name] of Object.entries(names)) for (const [state, prefix] of [['firing', '[FIRING]'], ['resolved', '[RESOLVED]']]) {
    const item = examples.find((example) => example.id === `${id}-${state}`)!
    expect(item.payload).toMatchObject({ title: `${prefix} ${name}`, status: state })
    expect(item.expected.titleIncludes).toBe(`${prefix} ${name}`)
  }
  expect([payload('nas-invalid').title, payload('ups-nut-invalid').title]).toEqual(['Synology NAS', 'UPS（NUT）'])
})

describe('範例頁', () => {
  test('UPS 範例的畫面、複製與下載內容都使用通用名稱', async () => {
    openTests()
    const { app } = await open('/examples')
    await press(app, '載入 UPS：UPS（SNMP）改用電池')
    expect(JSON.parse(app.get('#example-payload').text())).toEqual(payload('ups-snmp-firing'))
    expect(links(app)).toContain('/test?example=ups-snmp-firing')
    const write = vi.fn(async (_: string) => {})
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator), { clipboard: { writeText: write } }))
    for (const button of app.findAll('#example-card [data-copy] button')) await button.trigger('click')
    let blob: Blob | undefined
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})
    Object.assign(URL, { createObjectURL: (value: Blob) => { blob = value; return 'blob:test' }, revokeObjectURL: () => {} })
    await press(app, '下載 ups-snmp-firing.json')
    const shared = [text(app), await blob!.text(), ...write.mock.calls.map(([value]) => value)]
    expect(shared.length).toBeGreaterThan(3)
    for (const value of shared) expect(value).not.toMatch(/\b[A-Z]{2,}\d{3,}/)
    expect(JSON.parse(shared[1]!)).toMatchObject({ title: '[FIRING] UPS（SNMP）' })
    vi.unstubAllGlobals()
  })

  test('載入、複製、下載與取消都不送出任何變更', async () => {
    const server = openTests()
    const { app } = await open('/examples')
    for (const { name } of Object.values(sources)) expect(app.findAll('main h2').map((h) => h.text())).toContain(name)
    expect(app.findAll('main [data-open]')).toHaveLength(cases.length)

    await press(app, '載入 Proxmox VE：備份失敗（error）')
    expect(document.activeElement?.textContent).toBe('Proxmox VE：備份失敗（error）')
    const shown = text(app)
    for (const part of ['ce-proxmox', 'severity', '優先度 5', 'template-dir', `ntfy v${evidence.ntfy}`, evidence.version, '真實來源', '工作 "vm-101" 未完成。']) expect(shown).toContain(part)
    expect(JSON.parse(app.get('#example-payload').text())).toEqual(payload('pve-error'))
    // 預期結果只供對照，不會混入要送出的資料。
    expect(app.get('#example-payload').text()).not.toContain('titleIncludes')

    const write = vi.fn(async (_: string) => {})
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator), { clipboard: { writeText: write } }))
    for (const button of app.findAll('#example-card [data-copy] button')) await button.trigger('click')
    const copied = write.mock.calls.map(([value]) => value)
    expect(copied).toContain('https://ntfy.example.com/cueechoes-test?template=ce-proxmox')
    expect(copied.find((value) => value.startsWith('curl'))).toContain('@pve-error.json')
    expect(copied.find((value) => value.includes('{{'))).toContain('"{{ escape message }}"')
    for (const value of copied) for (const secret of [location.host, 'tk_', '工作']) expect(value).not.toContain(secret)

    let blob: Blob | undefined
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})
    Object.assign(URL, { createObjectURL: (value: Blob) => { blob = value; return 'blob:test' }, revokeObjectURL: () => {} })
    await press(app, '下載 pve-error.json')
    expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe('pve-error.json')
    expect(JSON.parse(await blob!.text())).toEqual(payload('pve-error'))

    await press(app, '取消')
    expect(app.find('#example-card').exists()).toBe(false)
    expect(document.activeElement?.getAttribute('aria-label')).toBe('載入 Proxmox VE：備份失敗（error）')
    expect(server.changes).toEqual([])
    expect(server.calls.filter((call) => !call.startsWith('GET '))).toEqual([])
    vi.unstubAllGlobals()
  })

  test('Cloudflare 範例和其他服務一樣直接送到 ntfy', async () => {
    const server = openTests()
    const { app } = await open('/examples')
    await press(app, '載入 Cloudflare：告警（含政策名稱）')
    const shown = text(app)
    for (const part of ['自訂標頭', 'User-Agent', '電子郵件', '優先度 3，由模板固定', '該服務的秘密欄位', '真實來源：未驗證']) expect(shown).toContain(part)
    expect(shown).toContain('https://ntfy.example.com/cueechoes-test?template=ce-cloudflare')
    expect(shown).toContain('curl -H "Authorization: Bearer $NTFY_TOKEN"')
    expect(shown).not.toContain('依 severity')
    expect(shown).not.toMatch(/Webhook 轉送|hooks\.example|Relay/)
    expect(server.changes).toEqual([])
  })

  test('根路徑範例說明固定優先度，並帶到自訂通知', async () => {
    openTests()
    const { app } = await open('/examples')
    await press(app, '載入 Proxmox VE：備份提醒（根路徑）')
    expect(text(app)).toContain('優先度 4')
    expect(text(app)).toContain('標籤 warning')
    expect(links(app)).toContain('/test?example=pve-root')
    expect(links(app).some((href) => href.startsWith('/templates'))).toBe(false)
  })

  test.each([['pve-root-markdown', 'Proxmox VE：備份完成（自訂通知，Markdown 與圖示）'], ['grafana-root-markdown', 'Grafana：節點告警（自訂通知，Markdown 與圖示）']])('%s 說明格式與要替換的圖示，不載入圖片', async (id, name) => {
    const server = openTests()
    const { app } = await open('/examples')
    await press(app, `載入 ${name}`)
    for (const part of ['格式 Markdown', payload(id).icon, '請換成自己的']) expect(text(app)).toContain(part)
    expect(JSON.parse(app.get('#example-payload').text())).toEqual(payload(id))
    // 服務不會送出這種格式，不能引導使用者把它設成 Webhook。
    expect(text(app)).toContain('不是 Proxmox VE 或 Grafana 的設定')
    expect(text(app)).not.toContain('Webhook 網址')
    expect(text(app)).toContain('curl')
    expect(text(app)).not.toContain('PVE 的 Body')
    expect(app.find('#example-card img').exists()).toBe(false)
    expect(links(app)).toContain(`/test?example=${id}`)
    expect(server.changes).toEqual([])
  })

  test.each(cases.filter((item) => item.expected.rejectBeforePublish).map((item) => [item.id, item.source, item.label] as const))('反例 %s 說明原因且不提供試送', async (id, source, label) => {
    const server = openTests()
    const { app } = await open('/examples')
    await press(app, `載入 ${sources[source]!.name}：${label}`)
    expect(app.get('#example-card').text()).toContain('送出前就會擋下')
    expect(app.get('#example-card').text()).not.toContain('curl')
    expect(text(app)).toContain('不代表 ntfy 也會拒絕')
    expect(links(app)).not.toContain(`/test?example=${id}`)
    expect(server.changes).toEqual([])
  })

  test('停用模板編輯時不提供編輯入口', async () => {
    const server = openTests()
    server.content['/api/notification-templates'].editable = false
    const { app } = await open('/examples')
    await press(app, '載入 Grafana：節點恢復')
    expect(links(app)).toContain('/test?example=grafana-resolved')
    expect(links(app).some((href) => href.startsWith('/templates'))).toBe(false)
  })
})

describe('載入至測試通知', () => {
  test('帶入模板與資料，改壞後在本機攔截，語法錯誤另外指出位置', async () => {
    const server = openTests()
    const { app } = await open('/test?example=pve-error')
    expect(app.get<HTMLSelectElement>('#template-name').element.value).toBe('own')
    const editor = app.get<HTMLTextAreaElement>('#template-json')
    expect(JSON.parse(editor.element.value)).toEqual(payload('pve-error'))
    expect(text(app)).toContain('Proxmox VE：備份失敗（error）')
    await app.get('input[value=lab-home]').setValue()
    expect(server.changes).toEqual([])

    await editor.setValue(JSON.stringify({ severity: 'error', title: 'a' }))
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.get('#json-error').text()).toBe('與範例不相容：必要欄位 message 缺少或型別不符。沒有送出；這是範例的規則，不代表 ntfy 也會拒絕。要改測其他資料，請先按「重設內容」。')
    expect(document.activeElement?.id).toBe('template-json')
    expect(server.changes).toEqual([])

    server.reply = () => Response.json({ code: 'invalid-input', line: 2, column: 2, title: 'JSON 格式不正確。' }, { status: 400 })
    await editor.setValue('{')
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.get('#json-error').text()).toBe('第 1 行，第 2 欄（UTF-8 位元組）。JSON 格式不正確。')

    // 重設後就是使用者自己的資料，不再套用範例的規則。
    await app.get('#template-reset').trigger('click')
    server.reply = () => Response.json({ name: 'ce-proxmox', bytes: 2, reason: '無法預估', estimate: null })
    await editor.setValue('{}')
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.find('#json-error').exists()).toBe(false)
    expect(app.find('#template-send').exists()).toBe(true)
    expect(published(server.calls)).toEqual([])
  })

  test('直接開啟反例時也在本機攔截', async () => {
    const server = openTests()
    const { app } = await open('/test?example=alertmanager-invalid')
    expect(app.get<HTMLSelectElement>('#template-name').element.value).toBe('builtin-alertmanager')
    await app.get('input[value=lab-home]').setValue()
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.get('#json-error').text()).toContain('alerts 沒有任何告警')
    expect(server.changes).toEqual([])
  })

  test('尚未登錄模板時說明下一步，不改選其他模板的資料', async () => {
    openTests({ registered: false })
    const { app } = await open('/test?example=pve-error')
    expect(text(app)).toContain('尚未登錄 ce-proxmox')
    expect(app.get<HTMLTextAreaElement>('#template-json').element.value).toBe('')
  })

  test('登錄後自動帶入等待中的範例', async () => {
    const server = openTests({ registered: false })
    const { app } = await open('/test?example=pve-error')
    const catalog = server.content['/api/test-notifications/templates']
    server.reply = () => Response.json({ ...catalog, revision: 1, items: [...catalog.items, { id: 'own', name: 'ce-proxmox' }] })
    await app.get('#registration').setValue('ce-proxmox')
    await press(app, '登錄名稱')
    expect(app.get<HTMLSelectElement>('#template-name').element.value).toBe('own')
    expect(JSON.parse(app.get<HTMLTextAreaElement>('#template-json').element.value)).toEqual(payload('pve-error'))
    expect(text(app)).not.toContain('尚未登錄 ce-proxmox')
  })

  test('根路徑範例填入自訂通知，主題仍由使用者選擇', async () => {
    const server = openTests()
    const { app } = await open('/test?example=pve-root')
    expect(app.get<HTMLInputElement>('input[value=custom]').element.checked).toBe(true)
    const field = (name: string) => app.get<HTMLInputElement>(`[name=${name}]`).element.value
    expect([field('title'), field('message'), field('priority'), field('tags')]).toEqual(['[PVE][warning] 備份提醒', '請檢查測試工作。', '4', 'warning'])
    expect(app.findAll<HTMLInputElement>('input[name=topic]').some((input) => input.element.checked)).toBe(false)
    expect(server.changes).toEqual([])
  })

  test.each(['pve-root-markdown', 'grafana-root-markdown'])('%s 帶入全部欄位，退出保留輸入，重設後清空', async (id) => {
    const server = openTests()
    const { app } = await open(`/test?example=${id}`)
    const sample = payload(id)
    const value = (name: string) => app.get<HTMLInputElement>(`[name=${name}]`).element.value
    const values = () => [value('title'), value('message'), value('priority'), value('tags'), app.get<HTMLInputElement>('input[name=format]:checked').element.value, value('icon')]
    expect(values()).toEqual([sample.title, sample.message, String(sample.priority), sample.tags.join(', '), 'markdown', sample.icon])
    expect(app.findAll<HTMLInputElement>('input[name=topic]').some((input) => input.element.checked)).toBe(false)
    expect(app.find('main img').exists()).toBe(false)
    expect(server.changes).toEqual([])

    await app.get('input[value=lab-home]').setValue()
    const preview = async () => {
      await app.get('main form').trigger('submit')
      await settle()
      expect(app.find('#custom-send').exists()).toBe(true)
    }
    await preview()
    expect(server.changes.at(-1)!.body).toMatchObject({ topic: 'lab-home', markdown: true, icon: sample.icon })
    await press(app, '載入圖示')
    expect(app.find('main img').exists()).toBe(true)
    const before = values()
    await press(app, '改用一般自訂通知')
    expect(app.find('#custom-send').exists()).toBe(false)
    expect(app.find('main img').exists()).toBe(false)
    expect(values()).toEqual(before)

    await preview()
    await press(app, '載入圖示')
    await press(app, '重設內容')
    expect(app.find('#custom-send').exists()).toBe(false)
    expect(app.find('main img').exists()).toBe(false)
    expect(values()).toEqual(['', '', '3', '', 'plain', ''])
    expect(app.get<HTMLInputElement>('input[value=lab-home]').element.checked).toBe(true)
    expect(published(server.calls)).toEqual([])
  })

  test('沒有標籤的根路徑範例也能帶入', async () => {
    openTests()
    const item = examples.find(({ id }) => id === 'pve-root')!.payload as { tags?: string[] }
    const { tags } = item
    delete item.tags
    try {
      const { app } = await open('/test?example=pve-root')
      expect(app.get<HTMLInputElement>('input[value=custom]').element.checked).toBe(true)
      expect(app.get<HTMLInputElement>('[name=message]').element.value).toBe(payload('pve-root').message)
      expect(app.get<HTMLInputElement>('[name=tags]').element.value).toBe('')
    } finally {
      item.tags = tags
    }
  })

  test('已移除的 Cloudflare 根路徑範例顯示找不到，不帶入內容', async () => {
    const server = openTests()
    const { app } = await open('/test?example=cloudflare-root')
    expect(text(app)).toContain('找不到這個範例')
    expect(app.find('[name=message]').exists() && app.get<HTMLInputElement>('[name=message]').element.value).toBeFalsy()
    expect(published(server.calls)).toEqual([])
  })

  test.each([
    ['title', '', '標題'],
    ['title', ' \u3000', '標題'],
    ['message', ' \n', '本文'],
  ])('根路徑範例的 %s 是 %j 時在本機擋下，改正後重新預覽才送一次', async (name, blank, label) => {
    const server = openTests()
    const { app } = await open('/test?example=pve-root')
    await app.get('input[value=lab-home]').setValue()
    expect(app.get('label[for=custom-title]').text()).toBe('標題（範例必填）')
    server.reply = () => Response.json({ ...payload('pve-root'), topic: 'lab-home' })
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.find('#custom-send').exists()).toBe(true)

    const field = app.get<HTMLInputElement>(`#custom-${name}`)
    const original = field.element.value
    await field.setValue(blank)
    expect(app.find('#custom-send').exists()).toBe(false)
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.get('#send-error').text()).toContain(`範例的${label}必填`)
    expect(document.activeElement?.id).toBe(`custom-${name}`)
    expect(field.attributes('aria-invalid')).toBe('true')
    expect(field.attributes('aria-describedby')).toContain('send-error')
    expect(app.find('#custom-send').exists()).toBe(false)
    expect(server.changes).toHaveLength(1)

    // 切換模式不會解除範例的檢查。
    await app.get('input[value=basic]').setValue()
    await app.get('input[value=custom]').setValue()
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.get('#send-error').text()).toContain(`範例的${label}必填`)
    expect(server.changes).toHaveLength(1)

    await app.get(`#custom-${name}`).setValue(original)
    await app.get('main form').trigger('submit')
    await settle()
    expect(published(server.calls)).toEqual([])
    server.reply = () => Response.json({ topic: 'lab-home', published: 'accepted', publishReason: null, received: true, receiveReason: null, trackingId: 'ABC123', auditSaved: true })
    let release = () => {}
    server.holdPath = '/api/test-notifications/custom'
    server.hold = new Promise((resolve) => { release = resolve })
    await app.get('#custom-send').trigger('click')
    expect(app.findAll('main button').find((b) => b.text() === '改用一般自訂通知')!.attributes('disabled')).toBeDefined()
    release()
    await settle()
    expect(published(server.calls)).toEqual(['POST /api/test-notifications/custom'])
    expect(server.changes.at(-1)!.body).toMatchObject({ topic: 'lab-home', title: payload('pve-root').title, message: payload('pve-root').message })
  })

  test('改用一般自訂通知後保留輸入，標題恢復選填', async () => {
    const server = openTests()
    const settings = server.content['/api/test-notifications/settings']
    const { app } = await open('/test?example=pve-root')
    const exit = () => app.findAll('main button').find((b) => b.text() === '改用一般自訂通知')
    await app.get('input[value=lab-home]').setValue()
    await app.get('#custom-message').setValue('自己的內容')
    await app.get('#custom-title').setValue('自己的標題')
    let release = () => {}
    server.hold = new Promise((resolve) => { release = resolve })
    server.reply = () => Response.json({ topic: 'lab-home', title: '自己的標題', message: '自己的內容', priority: 4, tags: ['warning'] })
    await app.get('main form').trigger('submit')
    expect(exit()!.attributes('disabled')).toBeDefined()
    release()
    await settle()
    expect(app.find('#custom-send').exists()).toBe(true)

    await exit()!.trigger('click')
    await settle()
    expect(app.find('#custom-send').exists()).toBe(false)
    expect(exit()).toBeUndefined()
    expect(text(app)).not.toContain('已帶入範例')
    expect(text(app)).not.toContain('設定已變更')
    expect(document.activeElement?.id).toBe('custom-title')
    const value = (name: string) => app.get<HTMLInputElement>(`[name=${name}]`).element.value
    expect([value('title'), value('message'), value('priority'), value('tags')]).toEqual(['自己的標題', '自己的內容', '4', 'warning'])
    expect(app.get('label[for=custom-title]').text()).toBe('標題（選填）')
    expect(app.get<HTMLInputElement>('#custom-title').element.required).toBe(false)
    expect(app.get<HTMLTextAreaElement>('#custom-message').element.required).toBe(true)

    await app.get('#custom-title').setValue('')
    server.reply = () => Response.json({ topic: 'lab-home', title: '', message: '自己的內容', priority: 4, tags: ['warning'] })
    await app.get('main form').trigger('submit')
    await settle()
    expect(app.find('#custom-send').exists()).toBe(true)
    expect(server.changes.at(-1)).toMatchObject({ call: 'POST /api/test-notifications/custom/preview', body: { title: '' } })

    // 設定變更仍會清除草稿；已退出的範例不會再自動帶入。
    settings.revision++
    await press(app, '重新整理')
    expect(app.get<HTMLInputElement>('input[value=basic]').element.checked).toBe(true)
    settings.canCustom = false
    await press(app, '重新整理')
    settings.canCustom = true
    await press(app, '重新整理')
    await app.get('input[value=custom]').setValue()
    expect(value('message')).toBe('')
    expect(text(app)).not.toContain('已帶入範例')
    expect(published(server.calls)).toEqual([])
  })

  test('設定完成後才開放自訂通知時仍會帶入，之後設定變更則說明內容已清除', async () => {
    const server = openTests({ canCustom: false })
    const settings = server.content['/api/test-notifications/settings']
    const { app } = await open('/test?example=pve-root')
    expect(text(app)).not.toContain('已帶入範例')
    settings.canCustom = true
    await press(app, '重新整理')
    expect(app.get<HTMLInputElement>('input[value=custom]').element.checked).toBe(true)
    expect(app.get<HTMLInputElement>('[name=message]').element.value).toBe('請檢查測試工作。')
    expect(text(app)).toContain('已帶入範例')

    settings.revision++
    await press(app, '重新整理')
    expect(app.get<HTMLInputElement>('input[value=basic]').element.checked).toBe(true)
    expect(text(app)).not.toContain('已帶入範例')
    expect(text(app)).toContain('範例內容已清除')
    expect(published(server.calls)).toEqual([])
  })

  test('等待登錄時先輸入的內容保留，由使用者決定是否改用範例', async () => {
    const server = openTests({ registered: false })
    const { app } = await open('/test?example=pve-error')
    const catalog = server.content['/api/test-notifications/templates']
    const editor = app.get<HTMLTextAreaElement>('#template-json')
    await editor.setValue('{"mine":1}')
    server.reply = () => Response.json({ ...catalog, revision: 1, items: [...catalog.items, { id: 'own', name: 'ce-proxmox' }] })
    await app.get('#registration').setValue('ce-proxmox')
    await press(app, '登錄名稱')
    expect(editor.element.value).toBe('{"mine":1}')
    expect(text(app)).not.toContain('尚未登錄 ce-proxmox')
    // 目錄再次變動時不會突然改選模板。
    await app.get('#template-reset').trigger('click')
    server.reply = () => Response.json({ ...catalog, revision: 2, items: [...catalog.items, { id: 'own', name: 'ce-proxmox' }, { id: 'b', name: 'other' }] })
    await app.get('#registration').setValue('other')
    await press(app, '登錄名稱')
    expect(editor.element.value).toBe('')
    await press(app, '改用範例')
    expect(app.get<HTMLSelectElement>('#template-name').element.value).toBe('own')
    expect(JSON.parse(editor.element.value)).toEqual(payload('pve-error'))
  })

  test.each([['pve-root', { canCustom: false }, 'TestNotifications__AllowCustom'], ['gone', {}, '已下架']])('無法載入 %s 時說明原因', async (id, options, reason) => {
    openTests(options)
    const { app } = await open(`/test?example=${id}`)
    expect(text(app)).toContain(reason)
  })
})

describe('載入至編輯器', () => {
  test('以範例模板開啟尚未儲存的草稿，離開前先確認', async () => {
    const server = openTests()
    const { app, router } = await open('/templates?example=pve-error')
    expect(JSON.parse(app.get<HTMLTextAreaElement>('#template-payload').element.value)).toEqual(payload('pve-error'))
    expect(app.get<HTMLTextAreaElement>('#template-yaml').element.value).toBe(server.content['/api/notification-templates'].references[0]!.yaml)
    expect(server.changes).toEqual([])
    void router.push('/examples')
    await settle()
    expect(document.querySelector('dialog[open]')?.textContent).toContain('捨棄')
  })

  test('回到同一頁並捨棄修改後不再保留範例內容', async () => {
    openTests()
    const { app, router } = await open('/templates?example=pve-error')
    void router.push('/templates')
    await settle()
    ;[...document.querySelectorAll('button')].find((b) => b.textContent!.trim() === '捨棄修改')!.click()
    await settle()
    expect(router.currentRoute.value.fullPath).toBe('/templates')
    expect(app.find('#template-payload').exists()).toBe(false)
  })

  test('重新整理不會再次開啟', async () => {
    openTests()
    const { app } = await open('/templates?example=pve-error')
    await app.get('#template-payload').setValue('{"mine":1}')
    await app.findAll('button').find((b) => b.text().includes('重新整理'))!.trigger('click')
    await settle()
    expect(app.get<HTMLTextAreaElement>('#template-payload').element.value).toBe('{"mine":1}')
  })

  test.each([['gone', '已下架'], ['pve-root', '不使用模板']])('%s 說明原因', async (id, reason) => {
    openTests()
    const { app } = await open(`/templates?example=${id}`)
    expect(text(app)).toContain(reason)
    expect(app.find('#template-payload').exists()).toBe(false)
  })
})

test('下架範例卡不影響草稿與基本測試', async () => {
  const server = openTests()
  const removed = examples.splice(0)
  try {
    const { app, router } = await open('/examples')
    expect(app.findAll('main [data-open]')).toHaveLength(0)
    await router.push('/templates')
    await settle()
    await press(app, '新增草稿')
    await press(app, '載入範例 JSON')
    await app.get('#template-name').setValue('mine')
    await app.get('#template-yaml').setValue('title: a')
    await app.get('main form').trigger('submit')
    await settle()
    expect(text(app)).toContain('已儲存修訂 1')
    await app.get('#template-payload').setValue('')
    await router.push('/test')
    await settle()
    server.reply = () => Response.json({ topic: 'lab-home', published: 'accepted', publishReason: null, received: true, receiveReason: null, trackingId: 'ABC123', auditSaved: true })
    await app.get('input[value=lab-home]').setValue()
    await app.get('main form').trigger('submit')
    await settle()
    expect(text(app)).toContain('已收到相同的測試碼')
  } finally {
    examples.push(...removed)
  }
})
