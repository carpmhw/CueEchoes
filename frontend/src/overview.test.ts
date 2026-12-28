import type { VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test } from 'vitest'
import manifest from '../../backend/CueEchoes.Api/Ntfy/capabilities/ntfy-v2.39.0.json'
import { manuals, manualVersion } from './manuals'
import type { Reading } from './ntfy'
import { fresh, topicNote, useFakeServer, writes } from './testing/fakeServer'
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
  expect(app.text()).toMatch(/查詢時間 2026\/12\/25\s15:00:00/)
  expect(row(app, '帳號')).toMatch(/無法取得.*上次成功 2026\/12\/25\s14:03:00 \S+，當時是 3 個/)
  expect(app.findAll('#ntfy-status li')).toHaveLength(1)
  // 本機摘要不受 ntfy 影響。
  expect(row(app, '待核對')).toContain('51 筆')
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

/** 延後指定路徑的回應，傳回放行的方法。 */
function holdBack(server: ReturnType<typeof useFakeServer>, path: string) {
  let release = () => {}
  server.holdPath = path
  server.hold = new Promise((resolve) => { release = resolve })
  return async () => {
    release()
    server.hold = undefined
    await settle()
  }
}

/** 快速入口的說明，依序為帳號、Token 與測試通知。 */
const hints = (app: VueWrapper) => app.findAll('#shortcuts li').map((item) => item.get('p').text())

test('本機摘要列出待處理數量與最近操作，連往相同條件的清單', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/')

  expect(row(app, '待核對')).toContain('51 筆')
  expect(row(app, '近 24 小時失敗')).toContain('2 筆')
  expect(row(app, '已登錄主題')).toContain('1 個')
  expect(app.get('#local-summary').text()).toMatch(/統計時間 2026\/12\/25\s14:03:00/)
  expect(app.findAll('#local-summary a').map((link) => link.attributes('href'))).toEqual(['/audit?unresolved=true', '/topics', '/audit'])
  const [latest, second] = app.findAll('#local-summary li').map((item) => item.text())
  expect(latest).toMatch(/建立帳號.*未知.*12\/25\s14:02:00.*ABC123/)
  expect(second).toMatch(/設定規則.*成功.*DEF456/)
})

test('沒有待核對與操作時顯示真正的零', async () => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/dashboard'], { topicCount: 0, unresolvedCount: 0, failed24h: 0, recent: [] })
  const { app } = await open('/')

  expect(row(app, '待核對')).toContain('0 筆')
  expect(app.get('#local-summary').text()).toContain('還沒有任何操作')
})

test('等待 ntfy 時先顯示本機摘要，能力未知不提示可以修改', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = writes
  const release = holdBack(server, '/api/status')
  const { app } = await open('/')
  expect(row(app, '待核對')).toContain('51 筆')
  expect(app.get('#ntfy-status').text()).toContain('正在讀取')
  expect(app.text()).toContain('5 項可用')
  await release()
  expect(app.text()).toContain('可以查看與修改')

  const resume = holdBack(server, '/api/capabilities')
  await press(app, '重新整理')
  expect(app.text()).not.toContain('可以查看與修改')
  expect(hints(app).every((hint) => hint.includes('正在確認'))).toBe(true)
  expect(app.text()).not.toContain('項可用')
  await resume()
  expect(app.get('main [role=status]').text()).toBe('後台已回應')
  expect(app.text()).toContain('可以查看與修改')
})

test.each(['/api/dashboard', '/api/status', '/api/capabilities'] as const)('只有 %s 逾時時其他區塊照常，恢復後可以更新', async (path) => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = writes
  server.failPath = path
  const { app } = await open('/')
  const local = path !== '/api/dashboard'
  const status = path !== '/api/status'
  const capabilities = path !== '/api/capabilities'

  expect(app.findAll('[role=alert]')).toHaveLength(1)
  expect(app.get('[role=alert]').text()).toContain('504')
  expect(row(app, '待核對').includes('51 筆')).toBe(local)
  expect(row(app, '待核對').includes('無法取得')).toBe(!local)
  expect(app.text().includes('還沒有任何操作')).toBe(false)
  expect(app.text().includes('帳號與權限規則都已完整取得')).toBe(status)
  expect(app.text().includes('5 項可用')).toBe(capabilities)
  expect(app.text().includes('可以查看與修改')).toBe(status && capabilities)

  server.failPath = ''
  await press(app, '重新整理')
  expect(app.find('[role=alert]').exists()).toBe(false)
  expect(row(app, '待核對')).toContain('51 筆')
  expect(app.text()).toContain('可以查看與修改')
})

test.each([true, false])('健康異常後失聯，歷史依據最後成功觀測：%s', async success => {
  const server = useFakeServer({ authenticated: true })
  const status = server.content['/api/status']
  if (!success) status.health = failed(status.health, 'unreachable', '無回應')
  const { app } = await open('/')
  status.health = failed(status.health, 'unhealthy', '異常', true)
  status.observedAt = '2026-12-25T06:05:00Z'
  await press(app, '重新整理')
  expect(row(app, '服務')).toContain('異常')
  server.offline = true
  await press(app, '重新整理')
  expect(row(app, '服務')).toContain('無法取得')
  if (success) expect(row(app, '服務')).toMatch(/14:03:00 .*當時是 正常/)
  else expect(row(app, '服務')).not.toContain('上次成功')
})

test('更新失敗時舊數字附上時間，舊的能力清單不再顯示', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = writes
  const { app } = await open('/')
  server.offline = true
  await press(app, '重新整理')

  expect(row(app, '待核對')).toMatch(/無法取得.*上次統計 2026\/12\/25\s14:03:00 \S+，當時是 51 筆/)
  expect(row(app, '帳號')).toMatch(/無法取得.*上次成功 2026\/12\/25\s14:03:00 \S+，當時是 3 個/)
  expect(app.text()).not.toMatch(/可以查看|項可用/)
  expect(hints(app).every((hint) => hint.includes('無法確認'))).toBe(true)
})

test('快速入口依能力提示限制，開啟不觸發任何變更', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = [
    { id: 'users.create', title: '建立帳號', kind: 'write', enabled: false, reason: '部署設定沒有開放。', manual: null },
    { id: 'tokens.others.create', title: '建立 Token', kind: 'write', enabled: false, reason: '列出他人 Token要開啟該帳號的 Token 頁才會檢查。', manual: null },
    { id: 'message.publish', title: '發布', kind: 'write', enabled: true, reason: null, manual: null },
  ]
  const { app, router } = await open('/')

  expect(hints(app)[0]).toContain('部署設定沒有開放。')
  // 總覽不查詢 Token；測試主題是否設定也只有測試頁知道，兩者都不能說成可以直接使用。
  expect(hints(app)[1]).toContain('要開啟該帳號的 Token 頁才會檢查')
  expect(hints(app)[2]).toContain('由測試頁檢查')
  expect(app.findAll('#shortcuts a').map((link) => link.attributes('href'))).toEqual(['/accounts', '/tokens', '/test'])
  for (const path of ['/accounts', '/tokens', '/test']) {
    await app.get(`#shortcuts a[href="${path}"]`).trigger('click')
    await settle()
    expect(router.currentRoute.value.path).toBe(path)
    await router.push('/')
    await settle()
  }
  expect(server.calls.filter((call) => !call.startsWith('GET '))).toEqual([])
})

test.each([
  ['available', '2027-06-01T00:00:00Z', /2027\/6\/1\s08:00 到期.*不一定是瀏覽器看到的憑證/, /即將到期|已過期/],
  ['available', '2027-01-24T06:03:00Z', /即將到期/, /已過期/],
  ['available', '2027-01-24T06:03:01Z', /2027\/1\/24\s14:03 到期/, /即將到期|已過期/],
  ['available', '2026-12-25T06:03:00Z', /已過期/, /即將到期/],
  ['external', null, /由代理提供.*代理/, /到期日|過期/],
  ['unavailable', null, /無法讀取.*主機/, /由代理提供|過期/],
] as const)('後台憑證檔狀態 %s（%s）只說明能確定的內容', async (state, expires, shown, hidden) => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content['/api/dashboard'], { certificateState: state, certificateExpiresAt: expires })
  const { app } = await open('/')

  expect(row(app, '後台憑證檔')).toMatch(shown)
  expect(row(app, '後台憑證檔')).not.toMatch(hidden)
})

test('沒有版本或備份資料時說明到哪裡查核', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/')
  expect(row(app, '後台版本')).toContain('1.0.0+0123abc')

  server.content['/api/dashboard'].appVersion = null
  await press(app, '重新整理')
  expect(row(app, '後台版本')).toMatch(/無法辨識.*主機/)
  expect(row(app, '備份')).toContain('請在主機查核備份')
  expect(row(app, '備份')).not.toMatch(/\d+\/\d+|成功/)
})

/** 到期提醒區塊。 */
const expiry = (app: VueWrapper) => app.get('#expiring-tokens')

/** 盤點查詢的次數。 */
const scans = (server: ReturnType<typeof useFakeServer>) => server.calls.filter((call) => call === 'GET /api/tokens').length

test('只有按下檢查才查詢各帳號的 Token，整頁更新不重查', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/')
  await press(app, '重新整理')
  expect(scans(server)).toBe(0)
  expect(expiry(app).text()).toContain('尚未檢查')

  await press(app, '檢查到期')
  expect(scans(server)).toBe(1)
  // 內建資料有 5 天後與 25.7 天後各一枚，剛好到期與不到期的不計。
  expect(expiry(app).text()).toMatch(/2 枚 Token 在 30 天內到期.*全部 2 個帳號/)
  expect(expiry(app).text()).toMatch(/查詢時間 2026\/12\/25\s14:03:00/)
  expect(expiry(app).get('a').attributes('href')).toBe('/tokens?days=30')

  await press(app, '重新整理')
  expect(scans(server)).toBe(1)
  expect(expiry(app).text()).toContain('2 枚')
})

test('剛好 30 天計入，多一秒與已過期都不計', async () => {
  const server = useFakeServer({ authenticated: true })
  const inventory = server.content['/api/tokens']
  const [first] = inventory.items
  inventory.items = ['2027-01-24T06:03:00Z', '2027-01-24T06:03:01Z', '2026-12-25T06:02:59Z']
    .map((expiresAt, index) => ({ ...first!, token: { ...first!.token, id: String(index), expiresAt } }))
  const { app } = await open('/')
  await press(app, '檢查到期')

  expect(expiry(app).text()).toContain('1 枚 Token 在 30 天內到期')
})

test('零筆、部分成功、無法判定與沒有帳號各自說明', async () => {
  const server = useFakeServer({ authenticated: true })
  const complete = { ...server.content['/api/tokens'], items: [] }
  server.content['/api/tokens'] = complete
  const { app } = await open('/')
  await press(app, '檢查到期')
  expect(expiry(app).text()).toMatch(/沒有 30 天內到期的 Token.*全部 2 個帳號/)

  server.content['/api/tokens'] = { ...complete, state: 'partial', checkedAccounts: 1, failures: [{ username: 'nas', state: 'timeout', reason: 'ntfy 逾時未回應。', manual: null }] }
  await press(app, '重新檢查')
  expect(expiry(app).text()).toMatch(/查詢成功的帳號中，沒有 30 天內到期的 Token.*2 個帳號只查到 1 個.*nas/)
  expect(expiry(app).text()).not.toContain('全部 2 個帳號')

  server.content['/api/tokens'] = { ...complete, state: 'unavailable', totalAccounts: null, checkedAccounts: 0, reason: '無法連線到 ntfy。' }
  await press(app, '重新檢查')
  expect(expiry(app).text()).toMatch(/無法判定.*無法連線到 ntfy。.*不代表沒有/)
  expect(expiry(app).text()).not.toMatch(/\d+ 枚|沒有 30 天內到期/)

  server.content['/api/tokens'] = { ...complete, totalAccounts: 0, checkedAccounts: 0 }
  await press(app, '重新檢查')
  expect(expiry(app).text()).toContain('ntfy 沒有一般帳號')
})

test('重新檢查時撤下舊結果，失敗後不沿用，也不重複送出', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/')
  await press(app, '檢查到期')
  const release = holdBack(server, '/api/tokens')
  await press(app, '重新檢查')
  expect(expiry(app).text()).toContain('正在查詢')
  expect(expiry(app).text()).not.toContain('2 枚')
  await press(app, '重新檢查')
  expect(scans(server)).toBe(2)
  // 逐一查詢帳號很慢，等待期間其他區塊仍可更新。
  await press(app, '重新整理')
  expect(row(app, '待核對')).toContain('51 筆')
  await release()
  expect(expiry(app).text()).toContain('2 枚')

  server.failPath = '/api/tokens'
  await press(app, '重新檢查')
  expect(expiry(app).get('[role=status]').text()).toMatch(/沒有查到結果.*504/)
  expect(expiry(app).text()).not.toMatch(/2 枚|沒有 30 天內到期/)
  server.failPath = ''
  await press(app, '重新檢查')
  expect(expiry(app).text()).toContain('2 枚')
})

test('工作階段失效時離開總覽，不留下摘要', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app, router } = await open('/')
  server.authenticated = false
  await press(app, '重新整理')

  expect(router.currentRoute.value.name).toBe('login')
  expect(app.text()).not.toMatch(/待核對|ABC123|1\.0\.0/)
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

  expect(listedTopics(app)).toEqual(['todo'])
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
  expect(app.find('form').exists()).toBe(false)

  await press(app, '登錄主題')
  expect(document.activeElement?.id).toBe('topic-name')
  await fillTopic(app, { name: 'todo', description: '不該蓋掉' })
  await submitTopic(app)
  expect(app.get('dialog [role=alert]').text()).toContain('已經登錄過')
  expect(document.activeElement?.id).toBe('topic-name')
  expect(listed()).toEqual(['todo 待辦提醒'])

  await fillTopic(app, { name: 'nas_disk', description: '硬碟警告' })
  await submitTopic(app)
  expect(listed()).toEqual(['todo 待辦提醒', 'nas_disk 硬碟警告'])
  expect(app.find('dialog').exists()).toBe(false)
  expect(focusedTopic()).toBe('nas_disk')

  await press(app, '編輯 todo')
  expect(document.activeElement?.id).toBe('topic-description')
  expect(app.get('dialog h2').text()).toBe('編輯「todo」')
  expect(app.find('#topic-name').exists()).toBe(false)
  await fillTopic(app, { description: '家庭待辦' })
  await submitTopic(app)
  expect(listed()).toContain('todo 家庭待辦')
  expect(app.text()).toContain('已更新「todo」')
  expect(focusedTopic()).toBe('todo')

  await press(app, '移除 todo')
  expect(listed()).toEqual(['nas_disk 硬碟警告'])
  expect(document.activeElement?.textContent).toBe('復原')
  await press(app, '復原')
  expect(listed()).toContain('todo 家庭待辦')
  expect(focusedTopic()).toBe('todo')
})

test('復原失敗時保留復原按鈕，可以再試', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  await press(app, '移除 todo')

  server.rejectSave = true
  await press(app, '復原')
  expect(app.get('main [role=alert]').text()).toContain('後台發生錯誤')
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
  await app.get('dialog form').trigger('submit')
  await settle()
}

/** 開啟對話框，填寫後送出。 */
async function registerTopic(app: VueWrapper, values: Record<string, string>) {
  await press(app, '登錄主題')
  await fillTopic(app, values)
  await submitTopic(app)
}

/** 目前焦點所在的主題。 */
const focusedTopic = () => (document.activeElement as HTMLElement).dataset.name

/** 目前列出的主題名稱。 */
const listedTopics = (app: VueWrapper) => app.findAll('[data-topic]').map((item) => item.get('p').text())

/** 登錄數的整段說明。 */
const topicCount = (app: VueWrapper) => app.get('#topic-count').text()

test('寫入後清單過時不會讓同名登錄覆蓋服務', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  server.topicsUnavailable = true
  await registerTopic(app, { name: 'lab', description: '原用途', service: 'Mail' })
  expect(app.find('dialog').exists()).toBe(false)
  expect(app.text()).toContain('已登錄「lab」。清單未更新')
  expect(document.activeElement?.textContent).toContain('已登錄「lab」')
  expect(server.changes).toHaveLength(1)
  await registerTopic(app, { name: 'lab', description: '重複' })
  expect(app.get('dialog [role=alert]').text()).toContain('重新整理')
  expect(app.get<HTMLInputElement>('#topic-description').element.value).toBe('重複')
  expect(server.content['/api/topics']).toContainEqual(topicNote('lab', '原用途', { serviceName: 'Mail' }))
  await press(app, '取消')
  await press(app, '捨棄修改')
  server.topicsUnavailable = false
  await press(app, '重新整理')
  expect(app.text()).not.toContain('清單未更新')
})

test('在第二頁編輯後回到同一筆，頁次與條件不變', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = Array.from({ length: 30 }, (_, index) => topicNote(`lab-${index + 1}`, '測試'))
  const { app } = await open('/topics')
  await app.get('#topic-query').setValue('lab')
  await press(app, '下一頁')
  await press(app, '編輯 lab-28')
  await fillTopic(app, { description: '改過' })
  await submitTopic(app)

  expect(app.text()).toContain('已更新「lab-28」。')
  expect(app.text()).not.toContain('已清除')
  expect(focusedTopic()).toBe('lab-28')
  expect(topicCount(app)).toBe('符合 30 筆，共 30 筆登錄，目前是第 26–30 筆')
  expect(app.get<HTMLInputElement>('#topic-query').element.value).toBe('lab')
})

test.each(['登錄', '編輯'])('%s後不符合目前條件時清除條件並定位，保留排序', async (kind) => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = Array.from({ length: 30 }, (_, index) => topicNote(`lab-${index + 1}`, '測試', { environment: 'test' }))
  const { app } = await open('/topics')
  await app.get('#topic-order').setValue('descending')
  await app.get('#filter-environment').setValue('test')
  await app.get('#topic-query').setValue('lab-2')
  if (kind === '登錄') await registerTopic(app, { name: 'aaa', description: '正式', environment: 'prod' })
  else {
    await press(app, '編輯 lab-2')
    await fillTopic(app, { environment: 'prod' })
    await submitTopic(app)
  }

  const name = kind === '登錄' ? 'aaa' : 'lab-2'
  expect(focusedTopic()).toBe(name)
  expect(app.text()).toMatch(new RegExp(`已(登錄|更新)「${name}」。已清除搜尋與篩選條件`))
  expect(['#filter-environment', '#topic-query', '#topic-order'].map((id) => app.get<HTMLInputElement>(id).element.value)).toEqual(['', '', 'descending'])
  expect(topicCount(app)).toContain('目前是第 26–')
})

test('登錄後隨即被移除時不清除條件，焦點停在說明', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  await app.get('#topic-query').setValue('todo')
  // 寫入成功，但讀取清單前又被其他分頁移除，因此清單始終沒有這一筆。
  const others = server.content['/api/topics']
  Object.defineProperty(server.content, '/api/topics', { get: () => [...others], set: () => {} })
  await registerTopic(app, { name: 'lab', description: '測試' })

  expect(document.activeElement?.textContent).toMatch(/已登錄「lab」。目前的清單中沒有這一筆/)
  expect(app.get<HTMLInputElement>('#topic-query').element.value).toBe('todo')
})

test('更新清單途中離開頁面時，不改動保留的條件', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('todo', '待辦', { environment: 'test' })]
  const { app, router } = await open('/topics')
  await app.get('#filter-environment').setValue('test')
  await press(app, '登錄主題')
  await fillTopic(app, { name: 'lab', description: '測試', environment: 'prod' })
  let release = () => {}
  server.holdPath = '/api/topics'
  server.hold = new Promise((resolve) => { release = resolve })
  await submitTopic(app)
  expect(app.get('button[data-register]').attributes('aria-disabled')).toBe('true')
  await press(app, '登錄主題')
  await press(app, '編輯 todo')
  expect(app.find('dialog').exists()).toBe(false)
  await router.push('/settings')
  release()
  server.hold = undefined
  await settle()
  expect(app.get('h1').text()).toBe('設定')
  await router.push('/topics')
  await settle()
  expect(app.get<HTMLSelectElement>('#filter-environment').element.value).toBe('test')
})

test('移除失敗時在清單上方說明原因，下一次操作後清除', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  server.failPath = '/api/topics/todo'
  await press(app, '移除 todo')
  const alert = app.get('main [role=alert]')
  expect(alert.text()).not.toBe('')
  expect(alert.element.compareDocumentPosition(app.get('[data-topic]').element) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  expect(app.text()).not.toContain('已移除')

  server.failPath = ''
  await press(app, '編輯 todo')
  expect(app.find('main [role=alert]').exists()).toBe(false)
})

test('主題重新讀取成功後移除過期提示，仍可復原', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  server.topicsUnavailable = true
  await press(app, '移除 todo')
  expect(app.text()).toContain('清單未更新')
  server.topicsUnavailable = false
  await press(app, '重新整理')
  expect(app.text()).not.toContain('清單未更新')
  await press(app, '復原')
  expect(app.text()).toContain('已復原')
})

test('復原遇到其他分頁同名登錄時保留新資料', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  await press(app, '移除')
  server.content['/api/topics'] = [detailed]
  await press(app, '復原')
  expect(app.text()).toContain('還沒有復原')
  expect(server.content['/api/topics']).toEqual([detailed])
})

test('ntfy 沒有回應時仍能登錄全部欄位，移除後完整復原', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = []
  server.holdPath = '/api/accounts'
  server.hold = new Promise(() => {})
  const { app } = await open('/topics')

  await registerTopic(app, {
    name: 'todo', description: '待辦提醒', service: 'NextCueX', category: '生活', environment: '正式', importance: 'high',
    tags: ' 家庭 \n\nHome 重要\n', publishers: 'nas\nops', subscribers: 'ops\nPhone',
  })
  expect({ name: 'todo', ...server.changes.at(-1)!.body as object }).toEqual(detailed)

  const shown = app.get('[data-topic]').text()
  for (const text of ['NextCueX', '生活', '正式', '高', '家庭', 'Home 重要', 'nas', 'ops', 'Phone']) expect(shown).toContain(text)
  expect(app.text()).toContain('不代表帳號存在、實際訂閱或已獲授權')

  await press(app, '移除 todo')
  expect(server.content['/api/topics']).toEqual([])
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([detailed])
  expect(app.get('[data-topic]').text()).toBe(shown)
})

test('主題的環境與服務取交集，保留含空白的搜尋及完整登錄數', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [
    topicNote('a', 'mail service', { environment: 'prod', serviceName: 'mail' }),
    topicNote('b', 'news', { environment: 'prod', serviceName: 'news' }),
    topicNote('c', 'test', { environment: 'test', serviceName: 'mail' }),
  ]
  const { app } = await open('/topics')
  await app.get('#filter-environment').setValue('prod')
  await app.get('#filter-serviceName').setValue('mail')
  expect(listedTopics(app)).toEqual(['a'])
  expect(topicCount(app)).toBe('符合 1 筆，共 3 筆登錄')
  await app.get('#topic-query').setValue('mail service')
  expect(listedTopics(app)).toEqual(['a'])
  await app.get('#topic-query').setValue('prod mail')
  expect(app.text()).toContain('查無符合')
  await press(app, '清除條件')
  expect(listedTopics(app)).toEqual(['a', 'b', 'c'])
})

test('只有用途的登錄每組只說一次未指定，沒有標籤時不顯示', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/topics')

  expect(app.findAll('[data-topic] dt').map((label) => label.text())).toEqual(['服務與分類', '環境與重要度', '預期發送帳號', '預期訂閱帳號'])
  expect(app.findAll('[data-topic] dd').map((value) => value.text())).toEqual(Array(4).fill('未指定'))
  expect(app.get('[data-topic]').text()).not.toContain('標籤')
})

test('編輯帶入完整內容，取消不影響清單，清空後送出空值', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [detailed]
  const { app } = await open('/topics')
  const shown = app.get('[data-topic]').text()
  const value = (field: string) => (app.get(`#topic-${field}`).element as HTMLInputElement).value

  // 測試環境的點擊不會移動焦點，先移到按鈕才能確認關閉後回到原處。
  app.get<HTMLElement>('[aria-label="編輯 todo"]').element.focus()
  await press(app, '編輯 todo')
  expect(['service', 'category', 'environment', 'importance', 'tags', 'publishers', 'subscribers'].map(value))
    .toEqual(['NextCueX', '生活', '正式', 'high', '家庭\nHome 重要', 'nas\nops', 'ops\nPhone'])
  await fillTopic(app, { service: '改過', tags: '改過', publishers: '' })
  await press(app, '取消')
  await press(app, '捨棄修改')
  expect(app.get('[data-topic]').text()).toBe(shown)
  expect(document.activeElement?.getAttribute('aria-label')).toBe('編輯 todo')
  await press(app, '登錄主題')
  expect(['name', 'service', 'tags', 'publishers', 'importance'].map(value)).toEqual(['', '', '', '', ''])
  await press(app, '取消')
  expect(app.find('dialog').exists()).toBe(false)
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
  await registerTopic(app, { name: 'nas', description: '硬碟警告' })
  expect(app.get('dialog [role=alert]').text()).toBe('標籤最多 20 個。')
  expect(app.findAll('[role=alert]')).toHaveLength(1)
  await press(app, '取消')
  await press(app, '捨棄修改')

  server.rejectTopic = ''
  await press(app, '復原')
  expect(server.content['/api/topics']).toEqual([detailed])
})

/** 補充資料區；收合時欄位仍在表單內，只是看不到。 */
const details = (app: VueWrapper) => app.get<HTMLDetailsElement>('dialog details')

test('登錄時補充資料收合，編輯時只有已填才展開', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [detailed, topicNote('nas', '硬碟'), topicNote('ups', '電力', { subscribers: ['ops'] })]
  const { app } = await open('/topics')
  for (const [button, expanded, summary] of [['登錄主題', false, '補充資料（選填）'], ['編輯 nas', false, '補充資料（選填）'], ['編輯 ups', true, '已填 1 項'], ['編輯 todo', true, '已填 7 項']] as const) {
    await press(app, button)
    expect(details(app).element.open, button).toBe(expanded)
    expect(details(app).get('summary').text(), button).toContain(summary)
    if (!expanded) expect(details(app).get('summary').text()).not.toContain('已填')
    await press(app, '取消')
  }
})

test('填寫後收合仍會送出，取消時也會先詢問', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  await press(app, '登錄主題')
  details(app).element.open = true
  await fillTopic(app, { service: 'Mail', tags: '家庭' })
  details(app).element.open = false
  await settle()
  expect(details(app).get('summary').text()).toContain('已填 2 項')
  // 最後使用的欄位已經收合，繼續編輯時要展開才回得去。
  app.get<HTMLElement>('#topic-tags').element.focus()
  details(app).element.open = false
  await press(app, '取消')
  await press(app, '繼續編輯')
  expect(details(app).element.open).toBe(true)
  expect(document.activeElement?.id).toBe('topic-tags')
  details(app).element.open = false

  await fillTopic(app, { name: 'lab', description: '測試' })
  await submitTopic(app)
  expect(server.content['/api/topics']).toContainEqual(topicNote('lab', '測試', { serviceName: 'Mail', tags: ['家庭'] }))
})

test('收合時後台拒絕內容會展開，其他失敗不展開', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  server.rejectSave = true
  await registerTopic(app, { name: 'lab', description: '測試', tags: '太長' })
  expect(app.get('dialog [role=alert]').text()).toContain('後台發生錯誤')
  expect(details(app).element.open).toBe(false)

  server.rejectSave = false
  server.rejectTopic = '標籤最多 20 個，每個 1 到 32 個字元。'
  await submitTopic(app)
  expect(app.get('dialog [role=alert]').text()).toContain('標籤最多 20 個')
  expect(details(app).element.open).toBe(true)
  expect(app.get<HTMLTextAreaElement>('#topic-tags').element.value).toBe('太長')
  expect(listedTopics(app)).toEqual(['todo'])
})

test('後台拒絕時說明是哪一欄，並保留已輸入的內容', async () => {
  const server = useFakeServer({ authenticated: true })
  server.rejectTopic = '標籤最多 20 個，每個 1 到 32 個字元。'
  const { app } = await open('/topics')
  await registerTopic(app, { name: 'nas', description: '硬碟警告', tags: '太長' })

  expect(app.get('dialog [role=alert]').text()).toBe('標籤最多 20 個，每個 1 到 32 個字元。')
  expect((app.get('#topic-tags').element as HTMLTextAreaElement).value).toBe('太長')
  expect(listedTopics(app)).toEqual(['todo'])
})

/** 可選入預期發送或預期訂閱的帳號按鈕。 */
const picks = (app: VueWrapper, side: '發送' | '訂閱') => app.findAll(`dialog [aria-label="可選入的預期${side}帳號"] button`)
/** 按鈕文字，已選的加上星號。 */
const listedPicks = (app: VueWrapper) => (['發送', '訂閱'] as const).map((side) => picks(app, side).map((button) => button.text() + (button.attributes('aria-pressed') === 'true' ? ' *' : '')))
/** 按下指定帳號。 */
const pick = (app: VueWrapper, side: '發送' | '訂閱', username: string) => picks(app, side).find((button) => button.text().startsWith(username))!.trigger('click')
/** ups、phone、home 對 lab 各有專屬規則的主題頁。 */
async function openWithRules() {
  const server = useFakeServer({ authenticated: true })
  for (const username of ['phone', 'home']) server.content['/api/users'].lastValue!.push({ username, role: 'user', provisioned: false, version: username })
  server.content['/api/acl'].lastValue!.rules.push(...[['ups', 'write-only'], ['phone', 'read-only'], ['home', 'read-write'], ['nas', 'deny-all']]
    .map(([username, permission]) => ({ username: username!, topic: 'lab', permission: permission!, provisioned: false })))
  return { server, ...await open('/topics') }
}

test('由規則選入與移除預期帳號，手動輸入的保留，不寫入 ntfy', async () => {
  const { app, server } = await openWithRules()
  await press(app, '登錄 lab')
  expect(listedPicks(app)).toEqual([['home（讀寫）', 'ups（唯寫）'], ['home（讀寫）', 'phone（唯讀）']])
  expect(details(app).element.open).toBe(false)
  expect(details(app).get('summary').text()).toContain('3 個帳號可選入')
  const value = (field: string) => app.get<HTMLTextAreaElement>(`#topic-${field}`).element.value
  expect([value('publishers'), value('subscribers')]).toEqual(['', ''])

  await fillTopic(app, { publishers: 'grafana\n' })
  await pick(app, '發送', 'ups')
  expect(value('publishers')).toBe('grafana\nups')
  expect(listedPicks(app)[0]).toEqual(['home（讀寫）', 'ups（唯寫） *'])
  await pick(app, '發送', 'ups')
  expect(value('publishers')).toBe('grafana')
  await fillTopic(app, { publishers: 'grafana\n ups ' })
  expect(listedPicks(app)[0]).toEqual(['home（讀寫）', 'ups（唯寫） *'])
  // 讀寫的帳號選進其中一邊就算處理過。
  await pick(app, '訂閱', 'home')
  expect(details(app).get('summary').text()).toMatch(/已填 2 項.*1 個帳號可選入/)

  await fillTopic(app, { description: '測試' })
  await submitTopic(app)
  expect(server.content['/api/topics']).toContainEqual(topicNote('lab', '測試', { publishers: ['grafana', 'ups'], subscribers: ['home'] }))
  expect(server.calls.filter((call) => !call.startsWith('GET'))).toEqual(['POST /api/topics/lab'])

  // 之後移除規則，登錄的預期帳號仍保留。
  server.content['/api/acl'].lastValue!.rules = []
  await press(app, '重新整理')
  await press(app, '編輯 lab')
  expect(listedPicks(app)).toEqual([[], []])
  expect([value('publishers'), value('subscribers')]).toEqual(['grafana\nups', 'home'])
})

test('補充資料的提醒與整組欄位關聯', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  await press(app, '登錄主題')
  const group = app.get('#topic-tags').element.closest('[role=group]')!
  expect(document.getElementById(group.getAttribute('aria-describedby')!)!.textContent).toContain('不要填入密碼或 Token')
})

test('改變主題名稱時重列建議，已填的帳號不變', async () => {
  const { app } = await openWithRules()
  await press(app, '登錄主題')
  expect(listedPicks(app)).toEqual([[], []])
  expect(details(app).get('summary').text()).not.toContain('可選入')
  await fillTopic(app, { name: 'lab' })
  await pick(app, '發送', 'ups')
  await fillTopic(app, { name: 'Lab' })
  expect(listedPicks(app)).toEqual([[], []])
  expect(app.get<HTMLTextAreaElement>('#topic-publishers').element.value).toBe('ups')
})

test('無法確認實際權限時依規則分類並說明', async () => {
  const { app, server } = await openWithRules()
  await press(app, '登錄 lab')
  expect(details(app).text()).not.toContain('無法確認實際權限')
  await press(app, '取消')

  server.content['/api/status'].version = { ...fresh('2.40.0'), state: 'unverified', reason: '上游版本 2.40.0 未經驗證。' }
  await press(app, '重新整理')
  await press(app, '登錄主題')
  await fillTopic(app, { name: 'lab' })
  expect(listedPicks(app)).toEqual([['home（讀寫）', 'ups（唯寫）'], ['home（讀寫）', 'phone（唯讀）']])
  expect(details(app).text()).toContain('無法確認實際權限')
})

test.each(['讀取中', '請求失敗', '只有舊資料'])('規則%s時不列建議，仍能登錄', async (state) => {
  const server = useFakeServer({ authenticated: true })
  if (state === '讀取中') Object.assign(server, { holdPath: '/api/accounts', hold: new Promise(() => {}) })
  if (state === '請求失敗') server.failPath = '/api/accounts'
  if (state === '只有舊資料') Object.assign(server.content['/api/acl'], { state: 'timeout', reason: '讀取規則沒有完成。' })
  const { app } = await open('/topics')
  await press(app, '登錄主題')
  await fillTopic(app, { name: 'todo' })
  expect(listedPicks(app)).toEqual([[], []])
  if (state === '讀取中') expect(details(app).text()).not.toContain('無法列出')
  else expect(details(app).text()).toMatch(state === '只有舊資料' ? /無法列出.*自行輸入.*讀取規則沒有完成。/ : /無法列出.*自行輸入/)

  await fillTopic(app, { name: 'lab', description: '測試', publishers: 'ups' })
  await submitTopic(app)
  expect(server.content['/api/topics']).toContainEqual(topicNote('lab', '測試', { publishers: ['ups'] }))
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

  await registerTopic(app, { name: 'nas', description: '不該蓋掉' })
  expect(app.get('dialog [role=alert]').text()).toContain('已經登錄過')
  await press(app, '取消')
  await press(app, '捨棄修改')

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
  expect(topicCount(app)).toMatch(/^登錄數無法取得，以下是 20\d\d.+ 讀到的內容$/)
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

/** 清單上方的提示，沒有時為空字串。 */
const hint = (app: VueWrapper) => app.find('[data-hint]').exists() ? app.get('[data-hint]').text().replace(/\s+/g, ' ') : ''

test('由未登錄提示前往核對區，帶入原名登錄後提示與項目一併消失', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = [topicNote('todo', '待辦')]
  server.content['/api/acl'] = fresh({ defaultAccess: 'deny-all', rules: [rule('Todo'), rule('to*')] })
  const { app } = await open('/topics')
  expect(hint(app)).toBe('1 個主題有具名規則但未登錄查看')

  await press(app, '查看')
  expect(document.activeElement?.id).toBe('reconcile-heading')
  app.get<HTMLElement>('[aria-label="登錄 Todo"]').element.focus()
  await press(app, '登錄 Todo')
  expect(app.get<HTMLInputElement>('#topic-name').element.value).toBe('Todo')
  expect(document.activeElement?.id).toBe('topic-description')
  // 只有帶入的名稱時不算修改，可以直接關閉。
  await press(app, '取消')
  expect(app.find('dialog').exists()).toBe(false)
  expect(document.activeElement?.getAttribute('aria-label')).toBe('登錄 Todo')

  await press(app, '登錄 Todo')
  await fillTopic(app, { description: '大寫' })
  await submitTopic(app)
  expect(server.changes.map(({ call }) => call)).toEqual(['POST /api/topics/Todo'])
  expect(focusedTopic()).toBe('Todo')
  expect(hint(app)).toBe('')
  expect(gaps(app)).toEqual([[], ['todo']])

  await press(app, '移除 Todo')
  expect(hint(app)).toContain('1 個主題')
  await press(app, '復原')
  expect(hint(app)).toBe('')
})

test('零條規則時不提示；讀取中不提示，讀取結束仍無法核對時說明', async () => {
  const server = useFakeServer({ authenticated: true })
  const rules = server.content['/api/acl']
  server.content['/api/acl'] = fresh({ defaultAccess: 'deny-all', rules: [] })
  const { app } = await open('/topics')
  expect(gaps(app)).toEqual([[], ['todo']])
  expect(hint(app)).toBe('')

  let release = () => {}
  server.holdPath = '/api/accounts'
  server.hold = new Promise((resolve) => { release = resolve })
  server.content['/api/acl'] = failed(rules, 'timeout', 'ntfy 逾時未回應。', true)
  await press(app, '重新整理')
  expect(hint(app)).toBe('')
  release()
  server.hold = undefined
  await settle()
  expect(hint(app)).toBe('目前無法核對登錄與規則查看原因')
  await press(app, '查看原因')
  expect(document.activeElement?.id).toBe('reconcile-heading')
  expect(listedTopics(app)).toEqual(['todo'])
})

test('每筆主題可以前往權限檢查，返回後保留條件與頁次', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = Array.from({ length: 30 }, (_, index) => topicNote(`lab-${index + 1}`, '測試'))
  const { app, router } = await open('/topics')
  await app.get('#topic-query').setValue('lab')
  await press(app, '下一頁')
  const link = app.get('[data-name="lab-28"] a')
  expect(link.attributes('aria-label')).toBe('檢查權限 lab-28')
  await link.trigger('click')
  await settle()
  expect(router.currentRoute.value.fullPath).toBe('/permissions?topic=lab-28')
  await router.push('/topics')
  await settle()
  expect(topicCount(app)).toBe('符合 30 筆，共 30 筆登錄，目前是第 26–30 筆')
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

  await registerTopic(app, { name: 'alerts', description: '警報' })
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
  await registerTopic(app, { name: 'ups', description: '電力' })
  expect(topicCount(app)).toBe('共 3 筆登錄')

  await app.get('#topic-query').setValue('電力')
  server.content['/api/acl'] = failed(server.content['/api/acl'], 'unreachable', '無法連線到 ntfy。')
  await press(app, '重新整理')
  expect(topicCount(app)).toBe('符合 1 筆，共 3 筆登錄')
  expect(server.content['/api/topics']).toHaveLength(3)
  expect(server.calls.filter((call) => !call.startsWith('GET '))).toEqual(['POST /api/topics/ups'])
})

test('較早送出的更新晚到時，不會蓋掉剛登錄的主題', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/topics')
  let release = () => {}
  server.holdPath = '/api/topics'
  server.hold = new Promise((resolve) => { release = resolve })
  await press(app, '重新整理')
  server.hold = undefined

  await registerTopic(app, { name: 'nas_disk', description: '硬碟警告' })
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

  expect(app.text()).toMatch(/以下是 2026\/12\/25\s14:03:00 \S+ 的資料，可能已經變更/)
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

/** 指定數量的帳號，名稱從 user-01 開始；故意倒著排，才看得出有沒有排序。 */
const manyUsers = (count: number) => fresh(Array.from({ length: count }, (_, index) => {
  const username = `user-${String(count - index).padStart(2, '0')}`
  return { username, role: 'user', provisioned: false, version: username }
}))

/** 帳號或主題清單目前列出的名稱。 */
const listed = (app: VueWrapper) => app.findAll('main [data-name]').map((item) => item.attributes('data-name')!)

/** 分頁列的文字，不需要分頁時為空字串。 */
const pager = (app: VueWrapper) => app.find('main nav[data-pager]').exists() ? app.get('main nav[data-pager]').text().replace(/\s+/g, ' ') : ''

/** 只看第一筆、最後一筆與筆數。 */
const span = (app: VueWrapper) => [listed(app)[0], listed(app).at(-1), listed(app).length]

test('帳號依名稱排序並分頁，預設每頁 25 個', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/users'] = manyUsers(60)
  const { app } = await open('/accounts')
  expect(span(app)).toEqual(['user-01', 'user-25', 25])
  expect(app.text()).toContain('共 60 個帳號，目前是第 1–25 個')
  expect(pager(app)).toContain('第 1／3 頁')
  await press(app, '上一頁')
  expect(span(app)).toEqual(['user-01', 'user-25', 25])

  await press(app, '下一頁')
  await press(app, '下一頁')
  await press(app, '下一頁')
  expect(span(app)).toEqual(['user-51', 'user-60', 10])
  // 換頁後從清單開頭繼續讀。
  expect(document.activeElement?.textContent).toContain('目前是第 51–60 個')

  await app.get('#account-order').setValue('descending')
  expect(span(app)).toEqual(['user-60', 'user-36', 25])
  await app.get('[data-pager] select').setValue('50')
  expect(span(app)).toEqual(['user-60', 'user-11', 50])
  await app.get('[data-pager] select').setValue('10')
  expect(span(app)).toEqual(['user-60', 'user-51', 10])
})

test('改變條件後回到第一頁，區分沒有符合與沒有資料', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/users'] = manyUsers(60)
  const { app } = await open('/accounts')
  await press(app, '下一頁')
  await app.get('#account-query').setValue('user-')
  expect(span(app)).toEqual(['user-01', 'user-25', 25])
  await press(app, '下一頁')
  await app.get('#account-role').setValue('user')
  expect(span(app)).toEqual(['user-01', 'user-25', 25])
  await app.get('#account-role').setValue('admin')
  expect(app.text()).toContain('沒有符合的帳號')
  expect(pager(app)).toBe('')
})

test('末頁最後一筆消失後改列新的末頁，不顯示空白頁', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/users'] = manyUsers(26)
  const { app } = await open('/accounts')
  await press(app, '下一頁')
  expect(listed(app)).toEqual(['user-26'])
  server.content['/api/users'] = manyUsers(25)
  await press(app, '重新整理')
  expect(span(app)).toEqual(['user-01', 'user-25', 25])
  expect(pager(app)).toContain('第 1／1 頁')
})

test('從帳號 Token 返回時保留條件與頁次，焦點回到原本的帳號', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/users'] = manyUsers(60)
  Object.assign(server.content, { '/api/users/user-20/tokens': server.content['/api/users/ups/tokens'] })
  const { app, router } = await open('/accounts')
  await app.get('#account-query').setValue('user')
  await app.get('#account-order').setValue('descending')
  await press(app, '下一頁')
  await app.get('main a[href="/accounts/user-20/tokens"]').trigger('click')
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts/user-20/tokens')

  await app.get('nav[aria-label="麵包屑"] a').trigger('click')
  await settle()
  expect(app.get<HTMLInputElement>('#account-query').element.value).toBe('user')
  expect(span(app)).toEqual(['user-35', 'user-11', 25])
  expect((document.activeElement as HTMLElement).dataset.name).toBe('user-20')
  await app.get('#account-role').setValue('user')
  expect(span(app)).toEqual(['user-60', 'user-36', 25])
})

test('返回時原本的帳號已不在，焦點停在標題，不改選其他帳號', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/users'] = manyUsers(60)
  Object.assign(server.content, { '/api/users/user-30/tokens': server.content['/api/users/ups/tokens'] })
  const { app, router } = await open('/accounts')
  await press(app, '下一頁')
  await app.get('main a[href="/accounts/user-30/tokens"]').trigger('click')
  await settle()
  server.content['/api/users'] = fresh(server.content['/api/users'].lastValue!.filter((user) => user.username !== 'user-30'))
  router.back()
  await settle()
  expect(router.currentRoute.value.path).toBe('/accounts')
  expect(document.activeElement?.tagName).toBe('H1')
  expect(app.findAll('details[open]')).toHaveLength(0)
  expect(listed(app)[0]).toBe('user-26')
})

test('主題清單同樣排序、分頁並保留條件，搜尋選取會翻到所在頁', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/topics'] = Array.from({ length: 30 }, (_, index) => topicNote(`lab-${30 - index}`, '測試'))
  const { app, router } = await open('/topics')
  // 數字依大小排序，lab-2 在 lab-10 之前。
  expect(span(app)).toEqual(['lab-1', 'lab-25', 25])
  expect(topicCount(app)).toBe('共 30 筆登錄，目前是第 1–25 筆')
  await app.get('#topic-order').setValue('descending')
  await app.get('#topic-query').setValue('lab')
  await router.push('/settings')
  await router.push('/topics')
  await settle()
  expect(app.get<HTMLInputElement>('#topic-query').element.value).toBe('lab')
  expect(span(app)).toEqual(['lab-30', 'lab-6', 25])

  await app.get('button[aria-keyshortcuts]').trigger('click')
  await settle()
  const field = document.querySelector<HTMLInputElement>('[role=combobox]')!
  field.value = 'lab-3'
  field.dispatchEvent(new Event('input'))
  await settle()
  ;[...document.querySelectorAll<HTMLElement>('[role=option]')].find((option) => option.textContent!.trim() === 'lab-3')!.click()
  await settle()
  expect(app.get<HTMLInputElement>('#topic-query').element.value).toBe('')
  expect(span(app)).toEqual(['lab-5', 'lab-1', 5])
  expect((document.activeElement as HTMLElement).dataset.name).toBe('lab-3')
})

test('十筆以內不顯示分頁', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/accounts')
  expect(pager(app)).toBe('')
  expect(app.text()).toContain('共 3 個帳號')
  expect(app.text()).not.toContain('目前是第')
})
