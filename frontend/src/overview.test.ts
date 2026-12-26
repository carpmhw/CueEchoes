import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test } from 'vitest'
import manifest from '../../backend/CueEchoes.Api/Ntfy/capabilities/ntfy-v2.39.0.json'
import { manuals, manualVersion } from './manuals'
import type { Reading } from './ntfy'
import { fresh, useFakeServer } from './testing/fakeServer'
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
  const [topics, rules] = app.findAll('section')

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
  expect(server.content['/api/topics']).toEqual([{ name: 'todo', description: '待辦提醒' }])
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
  server.holdPath = '/api/acl'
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
