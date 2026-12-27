import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test } from 'vitest'
import manifest from '../../backend/CueEchoes.Api/Ntfy/capabilities/ntfy-v2.39.0.json'
import { manuals, manualVersion } from './manuals'
import type { Reading } from './ntfy'
import { fresh, topicNote, useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

const failed = <T>(reading: Reading<T>, state: Reading<T>['state'], reason: string, keep = false): Reading<T> =>
  ({ ...reading, state, reason, ...(keep ? {} : { lastValue: null, lastSuccessAt: null }) })

/** 依文字找按鈕並按下。 */
async function press(app: VueWrapper, name: string) {
  await app.findAll('button').find((button) => button.text() === name || button.attributes('aria-label') === name)!.trigger('click')
  await settle()
}

/** 總覽中指定項目的整段文字。 */
const row = (app: VueWrapper, label: string) => app.findAll('dl > div').find((item) => item.get('dt').text() === label)!.get('dd').text()

test('讀取期間顯示載入中，不先顯示零或空清單', async () => {
  const server = useFakeServer({ authenticated: true })
  let release = () => {}
  server.hold = new Promise((resolve) => { release = resolve })
  const { app } = await open('/accounts')

  expect(app.get('main [role=status]').text()).toBe('正在讀取…')
  expect(app.text()).not.toContain('共 0 個')
  expect(app.text()).not.toContain('沒有任何帳號')

  release()
  await settle()
  expect(app.text()).toContain('共 3 個帳號')
})

test('健康正常但規則不完整時標示無法取得，不顯示為零或完整唯讀版', async () => {
  const server = useFakeServer({ authenticated: true })
  const status = server.content['/api/status']
  Object.assign(status, { manageable: false, rules: failed(status.rules, 'malformed', '權限規則清單回應格式與實測版本不符。') })
  const { app } = await open('/')

  expect(app.text()).toContain('目前只提供診斷')
  expect(app.text()).not.toContain('唯讀管理可用')
  expect(row(app, '服務')).toContain('正常')
  expect(row(app, '帳號')).toContain('3 個')
  expect(row(app, '權限規則')).toContain('無法取得')
  expect(row(app, '權限規則')).toContain('格式與實測版本不符')
  expect(row(app, '權限規則')).not.toMatch(/\d+ 條/)
})

test('離線時說明下一步，舊數字附上當時的時間', async () => {
  const server = useFakeServer({ authenticated: true })
  const status = server.content['/api/status']
  const reason = '無法連線到 ntfy。'
  Object.assign(status, {
    observedAt: '2026-12-25T07:00:00Z', manageable: false,
    health: failed(status.health, 'unreachable', reason, true), version: failed(status.version, 'unreachable', reason, true),
    users: failed(status.users, 'unreachable', reason, true), rules: failed(status.rules, 'unreachable', reason, true),
  })
  const { app } = await open('/')

  expect(app.text()).toContain('無法確認 ntfy 的狀態')
  // 時間固定以台北顯示。
  expect(app.text()).toMatch(/查詢時間 12\/25\s15:00:00/)
  expect(row(app, '帳號')).toMatch(/無法取得.*上次成功 12\/25\s14:03:00，當時是 3 個/)
  expect(app.findAll('section li')).toHaveLength(1)
})

test('版本未驗證時仍顯示版本，且不影響唯讀管理', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/status'].version = { ...fresh('2.40.0'), state: 'unverified', reason: '上游版本 2.40.0 未經驗證。' }
  const { app } = await open('/')

  expect(app.text()).toContain('唯讀管理可用')
  expect(row(app, '版本')).toMatch(/^2\.40\.0/)
  expect(row(app, '版本')).toContain('未經驗證')
})

test('後台斷線時保留畫面內容，可以重試', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/')
  server.offline = true
  await press(app, '重新整理')
  expect(app.get('[role=alert]').text()).toContain('連不上管理後台')
  expect(row(app, '帳號')).toContain('3 個')

  server.offline = false
  await press(app, '重新整理')
  expect(app.find('[role=alert]').exists()).toBe(false)
})

test('搜尋帳號與篩選角色', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/accounts')
  const names = () => app.findAll('summary [translate=no]').map((name) => name.text())
  expect(names()).toEqual(['boss', 'nas', 'ups'])

  await app.get('#account-query').setValue(' NA ')
  expect(names()).toEqual(['nas'])
  expect(app.text()).toContain('符合 1 個，共 3 個帳號')

  await app.get('#account-role').setValue('admin')
  expect(app.text()).toContain('沒有符合的帳號')

  await app.get('#account-query').setValue('')
  expect(names()).toEqual(['boss'])
})

test('帳號列出自己的規則，沒有規則時說明套用什麼', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/accounts')
  const [boss, nas, ups] = app.findAll('main li')

  expect(boss!.text()).toContain('不受規則限制')
  expect(nas!.text()).toContain('2 條規則')
  expect(nas!.findAll('dl > *').map((cell) => cell.text())).toEqual(['nas_*', '唯寫', 'todo', '讀寫'])
  expect(ups!.text()).toContain('沒有自己的規則，依序套用所有人的規則與預設權限（拒絕）')
})

test('規則取不到時，帳號不會顯示成沒有規則', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/acl'] = failed(server.content['/api/acl'], 'malformed', '權限規則清單回應格式與實測版本不符。')
  const { app } = await open('/accounts')

  expect(app.findAll('main li')[1]!.text()).toContain('規則無法取得')
  expect(app.text()).not.toContain('0 條規則')
  expect(app.text()).not.toContain('沒有自己的規則')
})

test.each([['/accounts', '/api/users'], ['/topics', '/api/acl']] as const)('%s 從未成功時不顯示為空清單', async (page, path) => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content[path], failed(server.content[path] as Reading<unknown>, 'unauthorized', '缺少授權（HTTP 401）。'))
  const { app } = await open(page)

  expect(app.text()).toContain('缺少授權')
  expect(app.text()).toContain('不代表清單是空的')
  expect(app.text()).not.toMatch(/共 0|目前沒有任何/)
})

test('真正沒有規則時明確說明', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/acl'] = fresh({ defaultAccess: 'read-write', rules: [] })
  const { app } = await open('/topics')

  expect(app.text()).toContain('ntfy 目前沒有任何權限規則')
  expect(app.text()).toContain('沒有任何規則符合時：讀寫')
})

test('登錄的主題與萬用規則分開呈現，保留原始樣式且不加總', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  const [topics, , rules] = app.findAll('section')

  expect(topics!.findAll('li').map((item) => item.get('p').text())).toEqual(['todo'])
  expect(topics!.text()).not.toContain('nas_*')
  expect(rules!.findAll('tbody tr').map((line) => line.findAll('th, td').map((cell) => cell.text()))).toEqual([
    ['nas_*萬用', 'nas', '唯寫', '設定檔'], ['todo', 'nas', '讀寫', '手動設定'], ['up*萬用', '所有人', '唯寫', '手動設定'],
  ])
  expect(rules!.text()).toContain('共 3 條規則')
  expect(app.text()).not.toMatch(/共 \d+ 個主題|活躍/)
})

test('登錄、修改、移除與復原主題說明', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  const listed = () => server.content['/api/topics'].map((topic) => `${topic.name} ${topic.description}`)
  const fill = async (name: string, description: string) => {
    await app.get('#topic-name').setValue(name)
    await app.get('#topic-description').setValue(description)
    await app.get('form').trigger('submit')
    await settle()
  }

  await fill('todo', '不該蓋掉')
  expect(app.get('[role=alert]').text()).toContain('已經登錄過')
  expect(listed()).toEqual(['todo 待辦提醒'])

  await fill('nas_disk', '硬碟警告')
  expect(listed()).toEqual(['todo 待辦提醒', 'nas_disk 硬碟警告'])
  expect(document.activeElement?.id).toBe('topic-name')

  await press(app, '編輯 todo')
  expect(document.activeElement?.id).toBe('topic-description')
  expect(app.get('#topic-name').attributes('readonly')).toBeDefined()
  await app.get('#topic-description').setValue('家庭待辦')
  await app.get('form').trigger('submit')
  await settle()
  expect(listed()).toContain('todo 家庭待辦')

  await press(app, '移除 todo')
  expect(listed()).toEqual(['nas_disk 硬碟警告'])
  expect(document.activeElement?.textContent).toBe('復原')
  await press(app, '復原')
  expect(listed()).toContain('todo 家庭待辦')
})

test('復原失敗時保留復原按鈕，可以再試', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  await press(app, '移除 todo')

  server.rejectSave = true
  await press(app, '復原')
  expect(app.get('[role=alert]').text()).toContain('後台發生錯誤')
  expect(document.activeElement?.textContent).toBe('復原')

  server.rejectSave = false
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([topicNote('todo', '待辦提醒')])
})

/** 每個欄位都有內容的登錄；同一個帳號同時列為發送與訂閱。 */
const detailed = topicNote('todo', '待辦提醒', {
  serviceName: 'NextCueX', category: '生活', tags: ['家庭', 'Home 重要'], environment: '正式', importance: 'high', publishers: ['nas', 'ops'], subscribers: ['ops', 'Phone'],
})

/** 填寫主題表單的欄位，清單每行一項。 */
async function fillTopic(app: VueWrapper, values: Record<string, string>) {
  for (const [field, value] of Object.entries(values)) await app.get(`#topic-${field}`).setValue(value)
}

/** 送出主題表單。 */
async function submitTopic(app: VueWrapper) {
  await app.get('form').trigger('submit')
  await settle()
}

/** 目前列出的主題名稱。 */
const listedTopics = (app: VueWrapper) => app.findAll('[data-topic]').map((item) => item.get('p').text())

/** 登錄數的整段說明。 */
const topicCount = (app: VueWrapper) => app.get('#topic-count').text()

test('ntfy 沒有回應時仍能登錄全部欄位，移除後完整復原', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = []
  server.holdPath = '/api/accounts'
  server.hold = new Promise(() => {})
  const { app } = await open('/topics')

  await fillTopic(app, {
    name: 'todo', description: '待辦提醒', service: 'NextCueX', category: '生活', environment: '正式', importance: 'high',
    tags: ' 家庭 \n\nHome 重要\n', publishers: 'nas\nops', subscribers: 'ops\nPhone',
  })
  await submitTopic(app)
  expect({ name: 'todo', ...server.changes.at(-1)!.body as object }).toEqual(detailed)
  expect((app.get('#topic-tags').element as HTMLTextAreaElement).value).toBe('')

  const shown = app.get('[data-topic]').text()
  for (const text of ['NextCueX', '生活', '正式', '高', '家庭', 'Home 重要', 'nas', 'ops', 'Phone']) expect(shown).toContain(text)
  expect(app.text()).toContain('不代表帳號存在、實際訂閱或已獲授權')

  await press(app, '移除 todo')
  expect(server.content['/api/topics']).toEqual([])
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([detailed])
  expect(app.get('[data-topic]').text()).toBe(shown)
})

test('只有用途的登錄把其他欄位標為未指定', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/topics')

  expect(app.findAll('[data-topic] dd').map((value) => value.text())).toEqual(Array(7).fill('未指定'))
})

test('編輯帶入完整內容，取消不影響清單，清空後送出空值', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [detailed]
  const { app } = await open('/topics')
  const shown = app.get('[data-topic]').text()
  const value = (field: string) => (app.get(`#topic-${field}`).element as HTMLInputElement).value

  await press(app, '編輯 todo')
  expect(['service', 'category', 'environment', 'importance', 'tags', 'publishers', 'subscribers'].map(value))
    .toEqual(['NextCueX', '生活', '正式', 'high', '家庭\nHome 重要', 'nas\nops', 'ops\nPhone'])
  await fillTopic(app, { service: '改過', tags: '改過', publishers: '' })
  await press(app, '取消修改')
  expect(app.get('[data-topic]').text()).toBe(shown)
  expect(['service', 'tags', 'publishers', 'importance'].map(value)).toEqual(['', '', '', ''])
  expect(server.changes).toEqual([])

  await press(app, '編輯 todo')
  await fillTopic(app, { service: '', category: '', environment: '', importance: '', tags: '', publishers: '', subscribers: '' })
  await submitTopic(app)
  expect(server.content['/api/topics']).toEqual([topicNote('todo', '待辦提醒')])
})

test('復原失敗後再試仍送出移除前的完整內容', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [detailed]
  const { app } = await open('/topics')
  await press(app, '移除 todo')
  server.rejectSave = true
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([])

  server.rejectSave = false
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([detailed])
})

test('移除後下一個操作失敗，仍能復原移除的內容', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [detailed]
  const { app } = await open('/topics')
  await press(app, '移除 todo')

  server.rejectTopic = '標籤最多 20 個。'
  await fillTopic(app, { name: 'nas', description: '硬碟警告' })
  await submitTopic(app)
  expect(app.get('form [role=alert]').text()).toBe('標籤最多 20 個。')

  server.rejectTopic = ''
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([detailed])
})

test('後台拒絕時說明是哪一欄，並保留已輸入的內容', async () => {
  const server = useFakeServer({ authenticated: true })
  server.rejectTopic = '標籤最多 20 個，每個 1 到 32 個字元。'
  const { app } = await open('/topics')
  await fillTopic(app, { name: 'nas', description: '硬碟警告', tags: '太長' })
  await submitTopic(app)

  expect(app.get('form [role=alert]').text()).toBe('標籤最多 20 個，每個 1 到 32 個字元。')
  expect((app.get('#topic-tags').element as HTMLTextAreaElement).value).toBe('太長')
  expect(listedTopics(app)).toEqual(['todo'])
})

test.each([
  ['名稱', 'TOD'], ['用途', '待辦'], ['服務名稱', 'nextcuex'], ['分類', '生活'], ['標籤', 'home 重'], ['環境', '正式'],
  ['重要度', '高'], ['重要度代碼', 'HIGH'], ['發送帳號', 'NAS'], ['訂閱帳號', ' phone '],
])('以%s搜尋主題', async (_, query) => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('other', '無關'), detailed]
  const { app } = await open('/topics')

  await app.get('#topic-query').setValue(query)

  expect(listedTopics(app)).toEqual(['todo'])
})

test('搜尋不影響登錄總數、重名檢查與 ntfy 的規則', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('nas', '硬碟'), topicNote('todo', '待辦', { subscribers: ['Ops'] }), topicNote('ups', '電力')]
  const { app } = await open('/topics')
  expect(topicCount(app)).toBe('共 3 筆登錄')

  await app.get('#topic-query').setValue('ops')
  expect(listedTopics(app)).toEqual(['todo'])
  expect(topicCount(app)).toBe('符合 1 筆，共 3 筆登錄')

  await app.get('#topic-query').setValue('不存在')
  expect(listedTopics(app)).toEqual([])
  expect(app.text()).toContain('查無符合的登錄')
  expect(app.text()).not.toContain('還沒有登錄任何主題')
  expect(topicCount(app)).toBe('符合 0 筆，共 3 筆登錄')
  expect(app.findAll('tbody tr')).toHaveLength(3)

  await fillTopic(app, { name: 'nas', description: '不該蓋掉' })
  await submitTopic(app)
  expect(app.get('form [role=alert]').text()).toContain('已經登錄過')

  await app.get('#topic-query').setValue('')
  expect(listedTopics(app)).toEqual(['nas', 'todo', 'ups'])
  expect(topicCount(app)).toBe('共 3 筆登錄')
})

test('登錄讀取失敗時不顯示為零，只有真正的空清單才是零', async () => {
  const server = useFakeServer({ authenticated: true })
  server.topicsUnavailable = true
  const { app } = await open('/topics')
  expect(topicCount(app)).toBe('登錄數無法取得')
  expect(app.text()).not.toContain('還沒有登錄任何主題')
  expect(app.findAll('tbody tr')).toHaveLength(3)

  server.topicsUnavailable = false
  server.content['/api/topics'] = []
  await press(app, '重新整理')
  expect(topicCount(app)).toBe('共 0 筆登錄')
  expect(app.text()).toContain('還沒有登錄任何主題')

  // 舊清單仍可查看，但不能當成目前的數量。
  server.content['/api/topics'] = [detailed]
  await press(app, '重新整理')
  server.topicsUnavailable = true
  await press(app, '重新整理')
  expect(listedTopics(app)).toEqual(['todo'])
  expect(topicCount(app)).toBe('登錄數無法取得，以下是上次讀到的內容')
})

/** 核對區塊兩側列出的主題；暫停核對時沒有清單，為 undefined。 */
const gaps = (app: VueWrapper) => ['#unregistered', '#without-rule'].map((id) =>
  app.find(id).exists() ? app.findAll(`${id} li [translate=no]`).map((name) => name.text()) : undefined)

/** 一條手動設定的規則。 */
const rule = (topic: string, permission = 'read-write', username = 'nas') => ({ username, topic, permission, provisioned: false })

test('以完整名稱雙向核對，重複規則只列一次且不展開萬用樣式', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('todo', '待辦'), topicNote('nas', '硬碟')]
  server.content['/api/acl'] = fresh({ defaultAccess: 'read-write', rules: [
    rule('Todo'), rule('Todo', 'read-only', 'ups'), rule('nas', 'deny-all'), rule('to*'), rule('alerts', 'write-only', '*'),
    { ...rule('backup'), provisioned: true },
  ] })
  const { app } = await open('/topics')

  expect(gaps(app)).toEqual([['Todo', 'alerts', 'backup'], ['todo']])
  expect(app.get('#without-rule').text()).toContain('萬用規則或預設權限仍可能適用')
  expect(app.findAll('#unregistered a, #without-rule a').map((link) => link.attributes('href')))
    .toEqual(['/permissions?topic=Todo', '/permissions?topic=alerts', '/permissions?topic=backup', '/permissions?topic=todo'])
  expect(app.findAll('tbody tr')).toHaveLength(6)
})

test('沒有任何規則時，搜尋中移除與復原仍依完整清單核對', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('nas', '硬碟'), topicNote('todo', '待辦')]
  server.content['/api/acl'] = fresh({ defaultAccess: 'deny-all', rules: [] })
  const { app } = await open('/topics')
  await app.get('#topic-query').setValue('待辦')
  expect(gaps(app)).toEqual([[], ['nas', 'todo']])

  await press(app, '移除 todo')
  expect(gaps(app)).toEqual([[], ['nas']])
  await press(app, '復原')
  expect(gaps(app)).toEqual([[], ['nas', 'todo']])

  await fillTopic(app, { name: 'alerts', description: '警報' })
  await submitTopic(app)
  expect(gaps(app)).toEqual([[], ['alerts', 'nas', 'todo']])
})

test.each([
  ['timeout', 'ntfy 逾時未回應。'], ['malformed', '權限規則清單回應格式與實測版本不符。'],
] as const)('規則狀態為 %s 時即使有舊值也暫停核對，恢復後重新列出', async (state, reason) => {
  const server = useFakeServer({ authenticated: true })
  const current = server.content['/api/acl']
  server.content['/api/topics'] = [topicNote('nas', '硬碟')]
  const { app } = await open('/topics')
  expect(gaps(app)).toEqual([['todo'], ['nas']])

  server.content['/api/acl'] = failed(current, state, reason, true)
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([undefined, undefined])
  expect(app.get('#reconcile').text()).toContain(`暫時無法核對。${reason}`)
  expect(app.findAll('tbody tr')).toHaveLength(3)
  expect(listedTopics(app)).toEqual(['nas'])

  server.content['/api/acl'] = current
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([['todo'], ['nas']])
})

test.each([
  ['unverified', '上游版本 2.40.0 未經驗證。'], ['timeout', '讀取版本沒有完成。'],
] as const)('規則正常但版本狀態為 %s 時暫停核對，仍可查看規則', async (state, reason) => {
  const server = useFakeServer({ authenticated: true })
  const verified = server.content['/api/status'].version
  server.content['/api/topics'] = [topicNote('nas', '硬碟')]
  server.content['/api/status'].version = { ...verified, state, reason }
  const { app } = await open('/topics')

  expect(gaps(app)).toEqual([undefined, undefined])
  expect(app.get('#reconcile').text()).toContain(`暫時無法核對。${reason}`)
  expect(app.findAll('tbody tr')).toHaveLength(3)

  server.content['/api/status'].version = verified
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([['todo'], ['nas']])
})

test('任一側讀取中或讀取失敗時撤下提醒', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  expect(gaps(app)).toEqual([[], []])

  server.topicsUnavailable = true
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([undefined, undefined])
  expect(app.get('#reconcile').text()).toContain('暫時無法核對。本機登錄讀取失敗')

  server.topicsUnavailable = false
  let release = () => {}
  server.holdPath = '/api/accounts'
  server.hold = new Promise((resolve) => { release = resolve })
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([undefined, undefined])
  expect(app.get('#reconcile').text()).toContain('正在讀取')
  release()
  await settle()
  expect(gaps(app)).toEqual([[], []])

  server.holdPath = '/api/topics'
  server.hold = new Promise((resolve) => { release = resolve })
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([undefined, undefined])
  release()
  await settle()
  expect(gaps(app)).toEqual([[], []])

  server.offline = true
  await press(app, '重新整理')
  expect(gaps(app)).toEqual([undefined, undefined])
  expect(app.findAll('tbody tr')).toHaveLength(3)
})

test('登錄數只看本機清單，搜尋與規則中斷都不影響，也沒有上游變更', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('nas', '硬碟'), topicNote('todo', '待辦')]
  server.content['/api/acl'] = fresh({ defaultAccess: 'deny-all', rules: [rule('todo'), rule('todo', 'read-only', 'ups')] })
  const { app } = await open('/topics')
  await fillTopic(app, { name: 'ups', description: '電力' })
  await submitTopic(app)
  expect(topicCount(app)).toBe('共 3 筆登錄')

  await app.get('#topic-query').setValue('電力')
  server.content['/api/acl'] = failed(server.content['/api/acl'], 'unreachable', '無法連線到 ntfy。')
  await press(app, '重新整理')
  expect(topicCount(app)).toBe('符合 1 筆，共 3 筆登錄')
  expect(server.content['/api/topics']).toHaveLength(3)
  expect(server.calls.filter((call) => !call.startsWith('GET '))).toEqual(['PUT /api/topics/ups'])
})

test('較早送出的更新晚到時，不會蓋掉剛登錄的主題', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  let release = () => {}
  server.holdPath = '/api/topics'
  server.hold = new Promise((resolve) => { release = resolve })
  await press(app, '重新整理')
  server.hold = undefined

  await app.get('#topic-name').setValue('nas_disk')
  await app.get('#topic-description').setValue('硬碟警告')
  await app.get('form').trigger('submit')
  await settle()
  release()
  await settle()

  expect(app.find('[aria-label="編輯 nas_disk"]').exists()).toBe(true)
})

test('操作完成前離開頁面不會出錯', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app, router } = await open('/topics')
  let release = () => {}
  server.holdPath = '/api/topics/todo'
  server.hold = new Promise((resolve) => { release = resolve })
  await press(app, '移除 todo')
  await router.push('/settings')

  // 未處理的例外會讓 Vitest 直接判定失敗。
  release()
  await settle()
  expect(app.get('h1').text()).toBe('設定')
})

test('帳號清單是舊資料時標明時間', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/users'] = failed(server.content['/api/users'], 'timeout', 'ntfy 逾時未回應。', true)
  const { app } = await open('/accounts')

  expect(app.text()).toMatch(/以下是 12\/25\s14:03:00 的資料，可能已經變更/)
  expect(app.text()).toContain('共 3 個帳號')
})

test('ntfy 沒有回應時仍能立即維護主題說明', async () => {
  const server = useFakeServer({ authenticated: true })
  server.holdPath = '/api/accounts'
  server.hold = new Promise(() => {})
  const { app } = await open('/topics')

  await press(app, '移除 todo')

  expect(app.text()).toContain('還沒有登錄任何主題')
})

test('清單中的每個人工步驟都有對應說明，且版本相同', () => {
  const anchors = manifest.operations.map((operation) => 'manual' in operation ? operation.manual : '').filter(Boolean)

  expect(Object.keys(manuals).sort()).toEqual([...new Set(anchors)].sort())
  expect(manualVersion).toBe(manifest.baseline.version)
})
