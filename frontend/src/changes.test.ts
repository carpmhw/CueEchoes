import { mount, type VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { createMemoryHistory } from 'vue-router'
import { findEffectiveRule } from './changes'
import ChangeDialog from './components/ChangeDialog.vue'
import type { AccessRule } from './ntfy'
import { createAppRouter } from './router'
import { session } from './session'
import { topicNote, useFakeServer, writes } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'
import { provideWorkspace } from './workspace'

beforeEach(resetApp)

/** 依文字或名稱按下按鈕；對話框開啟時只在其中尋找，與實際可操作的範圍相同。 */
async function press(app: VueWrapper, name: string) {
  const scope = app.find('dialog').exists() ? app.get('dialog') : app
  await scope.findAll('button').find((button) => button.text() === name || button.attributes('aria-label') === name)!.trigger('click')
  await settle()
}

/** 開放所有操作的帳號頁。ups 是唯一可以修改的帳號，有一條精確規則與一條萬用規則。 */
async function openAccounts() {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = writes
  server.content['/api/acl'].lastValue!.rules.push(
    { username: 'ups', topic: 'todo', permission: 'read-only', provisioned: false },
    { username: 'ups', topic: 'ups_*', permission: 'write-only', provisioned: false },
  )
  return { server, ...await open('/accounts') }
}

/** 送出目前的表單。 */
async function submit(app: VueWrapper) {
  await app.get('dialog form').trigger('submit')
  await settle()
}

const rejected = (status: number, code: string, title: string) => () => Response.json({ code, title }, { status })
const text = (app: VueWrapper) => app.get('dialog').text().replace(/\s+/g, ' ')

test('部署沒有開放時不顯示修改按鈕，並說明原因在哪裡', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/accounts')

  expect(app.text()).toContain('目前只能查看')
  expect(app.findAll('main button').map((button) => button.text())).toEqual(['重新整理', '改看相對時間', '複製', '複製', '複製'])
})

test('只顯示有開放的操作', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/capabilities'] = writes.map((write) => ({ ...write, enabled: write.id === 'users.password' }))
  const { app } = await open('/accounts')

  expect(app.findAll('main button').map((button) => button.text())).toEqual(['重新整理', '改看相對時間', '複製', '複製', '複製', '重設密碼'])
})

test('管理員、設定檔帳號與萬用規則沒有修改按鈕', async () => {
  const { app } = await openAccounts()
  const [boss, nas, ups] = app.findAll('main li')

  expect(boss!.findAll('button').map((button) => button.text())).toEqual(['複製'])
  expect(boss!.text()).toContain('受保護')
  expect(nas!.findAll('button').map((button) => button.text())).toEqual(['複製'])
  expect(nas!.text()).toContain('設定檔維護，請修改設定檔')
  expect(ups!.findAll('button').map((button) => button.text())).toEqual(['變更', '移除', '複製', '新增規則', '重設密碼', '刪除帳號'])
  expect(ups!.text()).toContain('萬用規則，只能查看')
})

test('建立帳號後顯示結果並重新讀取', async () => {
  const { app, server } = await openAccounts()
  await press(app, '建立帳號')
  expect(document.activeElement?.id).toBe('change-username')
  await app.get('#change-username').setValue('grafana')
  await app.get('#change-password').setValue('a-long-password')
  server.calls = []
  await submit(app)

  expect(server.changes).toEqual([{ call: 'POST /api/users', body: { username: 'grafana', password: 'a-long-password' } }])
  expect(server.calls).toContain('GET /api/accounts')
  expect(app.find('dialog').exists()).toBe(false)
  expect(document.activeElement?.textContent).toMatch(/已完成.*追蹤碼 ABC123/)
  expect(app.get('main a[href="/audit?trackingId=ABC123"]').text()).toContain('ABC123')
  // 密碼送出後不留在畫面。
  expect(document.body.innerHTML).not.toContain('a-long-password')
})

test('各項變更都附上畫面看到的帳號版本', async () => {
  const { app, server } = await openAccounts()

  await press(app, '重設密碼：ups')
  expect(text(app)).toContain('Token 不受影響')
  await app.get('#change-password').setValue('a-long-password')
  await submit(app)

  await press(app, '變更 ups 對 todo 的權限')
  expect(app.get('#change-topic').attributes('readonly')).toBeDefined()
  expect((document.activeElement as HTMLInputElement).value).toBe('read-only')
  await app.get('input[value="deny-all"]').setValue()
  await submit(app)

  await press(app, '移除 ups 對 todo 的規則')
  expect(document.activeElement?.textContent).toBe('取消')
  await submit(app)

  await press(app, '刪除帳號：ups')
  await app.get('#change-confirmation').setValue('UPS')
  await submit(app)
  expect(app.get('dialog [role=alert]').text()).toContain('沒有刪除')
  await app.get('#change-confirmation').setValue('ups')
  await submit(app)

  expect(server.changes).toEqual([
    { call: 'POST /api/users/ups/password', body: { password: 'a-long-password', version: 'ups-1' } },
    { call: 'PUT /api/acl', body: { username: 'ups', topic: 'todo', permission: 'deny-all', version: 'ups-1' } },
    { call: 'DELETE /api/acl', body: { username: 'ups', topic: 'todo', version: 'ups-1' } },
    { call: 'DELETE /api/users/ups', body: { confirmation: 'ups', version: 'ups-1' } },
  ])
})

test('帳號名稱含特殊字元時送往正確的路徑', async () => {
  const { app, server } = await openAccounts()
  server.content['/api/users'].lastValue!.push({ username: 'a+b@home', role: 'user', provisioned: false, version: 'x' })
  await press(app, '重新整理')
  await press(app, '重設密碼：a+b@home')
  await app.get('#change-password').setValue('a-long-password')
  await submit(app)

  expect(server.changes[0]!.call).toBe('POST /api/users/a%2Bb%40home/password')
})

test('移除前說明之後改為套用哪條規則', async () => {
  const { app, server } = await openAccounts()
  await press(app, '移除 ups 對 todo 的規則')
  expect(text(app)).toContain('沒有其他規則符合，改為套用預設權限：拒絕')
  await press(app, '取消')
  expect(server.changes).toEqual([])

  server.content['/api/acl'].lastValue!.rules.push({ username: '*', topic: 'to*', permission: 'read-write', provisioned: false })
  await press(app, '重新整理')
  await press(app, '移除 ups 對 todo 的規則')
  expect(text(app)).toContain('改為套用所有人的規則 to*：讀寫')
})

test('萬用規則會優先時提醒這條規則不會生效', async () => {
  const { app } = await openAccounts()
  await press(app, '為 ups 新增規則')
  await app.get('#change-topic').setValue('ups_1')
  await app.get('input[value="deny-all"]').setValue()
  expect(text(app)).toContain('這條規則可能不會生效')
  expect(text(app)).toContain('實際權限會是唯寫')

  await app.get('#change-topic').setValue('ups_main')
  expect(text(app)).not.toContain('可能不會生效')
})

test('新增已有規則的主題時不覆寫', async () => {
  const { app, server } = await openAccounts()
  await press(app, '為 ups 新增規則')
  await app.get('#change-topic').setValue('todo')
  await app.get('input[value="deny-all"]').setValue()
  await submit(app)

  expect(app.get('dialog [role=alert]').text()).toContain('已經有規則')
  expect(document.activeElement?.id).toBe('change-topic')
  expect(server.changes).toEqual([])
})

/** 登錄了五個主題的帳號頁，並開啟 ups 的新增規則。ups 已有 todo 的專屬規則與 ups_* 萬用規則。 */
async function openPicker(prepare: (server: ReturnType<typeof useFakeServer>) => void = () => {}) {
  const opened = await openAccounts()
  opened.server.content['/api/topics'] = [
    topicNote('todo', '待辦提醒'), topicNote('nas', '硬碟警告'), topicNote('ups_main', '市電中斷'), topicNote('Backup', '每日備份'), topicNote('backup-db', '資料庫'),
  ]
  prepare(opened.server)
  await press(opened.app, '為 ups 新增規則')
  return opened
}
const field = (app: VueWrapper) => app.get<HTMLInputElement>('#change-topic')
/** 目前展開的選項名稱；收起時是空的。 */
const choices = (app: VueWrapper) => app.findAll('dialog [role=option]').map((option) => option.get('[translate=no]').text())
/** 在主題欄按鍵，回傳是否攔下瀏覽器原本的行為。 */
async function key(app: VueWrapper, name: string, more: KeyboardEventInit = {}) {
  const event = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true, ...more })
  field(app).element.dispatchEvent(event)
  await settle()
  return event.defaultPrevented
}

test('新增規則時以名稱或用途找到已登錄的主題，略過已有規則的', async () => {
  const { app, server } = await openPicker()
  expect(document.activeElement?.id).toBe('change-topic')
  expect(choices(app)).toEqual([])
  expect(field(app).attributes('aria-expanded')).toBe('false')
  expect(text(app)).toContain('1 個已有規則的主題不列出')

  await field(app).trigger('click')
  expect(choices(app)).toEqual(['Backup', 'backup-db', 'nas', 'ups_main'])
  expect(field(app).attributes('aria-expanded')).toBe('true')
  await field(app).setValue('BACK')
  expect(choices(app)).toEqual(['Backup', 'backup-db'])
  await field(app).setValue('硬碟')
  expect(choices(app)).toEqual(['nas'])
  expect(app.get('dialog [role=option]').text()).toContain('硬碟警告')

  await app.get('dialog [role=option]').trigger('click')
  expect(field(app).element.value).toBe('nas')
  expect(choices(app)).toEqual([])
  expect(text(app)).toContain('用途：硬碟警告')
  expect(app.find('input[name=permission]:checked').exists()).toBe(false)
  await app.get('input[value="write-only"]').setValue()
  await submit(app)
  expect(server.changes).toEqual([{ call: 'PUT /api/acl', body: { username: 'ups', topic: 'nas', permission: 'write-only', version: 'ups-1' } }])
})

test('選入會被萬用規則覆蓋的主題時仍有提醒', async () => {
  const { app, server } = await openPicker()
  // 與 ups_main 等長的萬用規則，可發布的優先。
  server.content['/api/acl'].lastValue!.rules.push({ username: 'ups', topic: 'ups_mai*', permission: 'write-only', provisioned: false })
  await press(app, '取消')
  await press(app, '重新整理')
  await press(app, '為 ups 新增規則')
  await field(app).setValue('市電')
  await app.get('dialog [role=option]').trigger('click')
  await app.get('input[value="read-only"]').setValue()
  expect(text(app)).toContain('這條規則可能不會生效')
})

test('未登錄的名稱照常送出，不會自動登錄；只差大小寫時提醒', async () => {
  const { app, server } = await openPicker()
  await field(app).setValue('Todo')
  expect(text(app)).toContain('已登錄的是「todo」，大小寫不同會視為另一個主題')
  await field(app).setValue('BACKUP')
  expect(text(app)).toContain('已登錄的是「Backup」')
  await field(app).setValue('lab-new')
  expect(choices(app)).toEqual([])
  expect(field(app).attributes('aria-expanded')).toBe('false')
  expect(text(app)).toContain('沒有符合的登錄，仍可使用輸入的名稱')
  // 以用途搜尋不到時，輸入的文字不是合格的名稱，不能說可以使用。
  await field(app).setValue('待辦')
  expect(text(app)).toContain('沒有符合的登錄。')
  expect(text(app)).not.toContain('仍可使用')
  await field(app).setValue('lab-new')
  await app.get('input[value="read-only"]').setValue()
  await submit(app)
  expect(server.changes).toEqual([{ call: 'PUT /api/acl', body: { username: 'ups', topic: 'lab-new', permission: 'read-only', version: 'ups-1' } }])
})

test('以方向鍵與 Enter 選擇主題，Esc 先收起清單，組字中不處理', async () => {
  const { app, server } = await openPicker()
  const active = () => {
    const id = field(app).attributes('aria-activedescendant')
    return id && document.getElementById(id)!.querySelector('[translate=no]')!.textContent
  }
  expect(await key(app, 'Enter')).toBe(false)
  expect(await key(app, 'ArrowDown', { isComposing: true })).toBe(false)
  expect(await key(app, 'ArrowDown', { keyCode: 229 })).toBe(false)
  expect(choices(app)).toEqual([])

  expect(await key(app, 'ArrowDown')).toBe(true)
  expect(active()).toBe('Backup')
  await key(app, 'ArrowDown')
  expect(active()).toBe('backup-db')
  expect(app.findAll('[role=option][aria-selected=true]')).toHaveLength(1)
  await key(app, 'ArrowUp')
  await key(app, 'ArrowUp')
  expect(active()).toBe('ups_main')
  await key(app, 'ArrowDown')
  expect(active()).toBe('Backup')
  for (const name of ['Enter', 'Escape']) expect(await key(app, name, { isComposing: true })).toBe(false)
  expect(active()).toBe('Backup')

  expect(await key(app, 'Escape')).toBe(true)
  expect(choices(app)).toEqual([])
  expect(active()).toBeUndefined()
  // 清單已收起，Esc 與 Enter 交回對話框。
  expect(await key(app, 'Escape')).toBe(false)
  expect(await key(app, 'Enter')).toBe(false)

  await key(app, 'ArrowUp')
  expect(active()).toBe('ups_main')
  // 重新篩選後不保留原本的選項，Enter 才不會帶入沒看到的主題。
  await field(app).setValue('back')
  expect(active()).toBeUndefined()
  await key(app, 'ArrowDown')
  await key(app, 'ArrowDown')
  expect(await key(app, 'Enter')).toBe(true)
  expect(field(app).element.value).toBe('backup-db')
  expect(choices(app)).toEqual([])
  expect(server.changes).toEqual([])
  expect(app.find('dialog').exists()).toBe(true)
})

test('離開主題欄時收起清單，按鈕可以展開與收起', async () => {
  const { app } = await openPicker()
  await press(app, '列出已登錄的主題')
  expect(choices(app)).toHaveLength(4)
  await press(app, '列出已登錄的主題')
  expect(choices(app)).toEqual([])
  await key(app, 'ArrowDown')
  await field(app).trigger('blur')
  expect(choices(app)).toEqual([])
})

test.each([
  ['還在讀取', (server) => Object.assign(server, { holdPath: '/api/topics', hold: new Promise(() => {}) }), /^(?!.*無法列出)/],
  ['讀取失敗', (server) => { server.topicsUnavailable = true }, /無法列出已登錄的主題，請直接輸入名稱/],
  ['沒有任何登錄', (server) => { server.content['/api/topics'] = [] }, /還沒有登錄任何主題，請直接輸入名稱/],
  ['都已有規則', (server) => { server.content['/api/topics'] = [topicNote('todo', '待辦')] }, /已登錄的主題都有規則了，仍可輸入其他名稱/],
] as [string, (server: ReturnType<typeof useFakeServer>) => void, RegExp][])('登錄%s時仍可直接輸入名稱並送出', async (_, prepare, message) => {
  const { app, server } = await openPicker(prepare)
  await key(app, 'ArrowDown')
  expect(choices(app)).toEqual([])
  expect(text(app)).toMatch(message)
  await field(app).setValue('lab-new')
  await app.get('input[value="read-only"]').setValue()
  await submit(app)
  expect(server.changes).toHaveLength(1)
})

test('只有新增規則時讀取登錄，變更既有規則不提供清單', async () => {
  const { app, server } = await openAccounts()
  await press(app, '變更 ups 對 todo 的權限')
  expect(field(app).attributes('readonly')).toBeDefined()
  expect(field(app).attributes('role')).toBeUndefined()
  await press(app, '取消')
  expect(server.calls).not.toContain('GET /api/topics')
  await press(app, '為 ups 新增規則')
  expect(server.calls.filter((call) => call === 'GET /api/topics')).toHaveLength(1)
})

test('他人已變更時不能直接重送，必須重新整理', async () => {
  const { app, server } = await openAccounts()
  server.reply = rejected(409, 'changed', '這個帳號或它的規則在你查看之後已經變更，沒有覆寫。')
  await press(app, '移除 ups 對 todo 的規則')
  await submit(app)

  expect(app.get('dialog [role=alert]').text()).toContain('沒有覆寫')
  expect(app.find('dialog [type=submit]').exists()).toBe(false)
  server.calls = []
  await press(app, '關閉並重新整理')
  expect(server.calls).toContain('GET /api/accounts')
  expect(app.find('dialog').exists()).toBe(false)
  expect(server.changes).toHaveLength(1)
})

test('被拒絕時顯示後台的說明並保留輸入內容', async () => {
  const { app, server } = await openAccounts()
  server.reply = rejected(503, 'audit-unavailable', '無法寫入稽核紀錄，因此沒有送出變更。')
  await press(app, '建立帳號')
  await app.get('#change-username').setValue('grafana')
  await submit(app)

  expect(app.get('dialog [role=alert]').text()).toBe('無法寫入稽核紀錄，因此沒有送出變更。')
  expect((app.get('#change-username').element as HTMLInputElement).value).toBe('grafana')
})

test('結果未知時顯示追蹤碼，並提醒不要重做', async () => {
  const { app, server } = await openAccounts()
  server.reply = () => Response.json({ outcome: 'unknown', trackingId: 'F00D', message: '無法確認是否生效。', auditSaved: false })
  await press(app, '移除 ups 對 todo 的規則')
  await submit(app)

  const notice = document.activeElement!.textContent!
  expect(notice).toContain('結果未知')
  expect(notice).toContain('核對前不要重做')
  expect(notice).toContain('F00D')
  expect(notice).toContain('沒有存入操作紀錄')
})

test.each([
  ['斷線', () => { throw new TypeError('Failed to fetch') }],
  ['回應傳到一半中斷', () => new Response(new ReadableStream({ start: (stream) => stream.error(new TypeError('network error')) }))],
  ['代理回傳空白內容', () => new Response('')],
  ['代理逾時', () => new Response('<html>', { status: 504 })],
  ['後台發生錯誤', () => Response.json({ title: 'error' }, { status: 500 })],
])('送出後%s時視為未知而不是失敗', async (_, reply) => {
  const { app, server } = await openAccounts()
  server.reply = reply
  await press(app, '移除 ups 對 todo 的規則')
  await submit(app)

  expect(document.activeElement?.textContent).toContain('結果未知')
  expect(server.changes).toHaveLength(1)
})

test('權杖失效後又斷線時，仍說明沒有執行', async () => {
  const { app, server } = await openAccounts()
  await press(app, '移除 ups 對 todo 的規則')
  server.generation++
  server.dropAfterRejection = true
  await submit(app)

  expect(app.get('dialog [role=alert]').text()).toContain('剛才的操作沒有執行')
  expect(server.changes).toEqual([])
})

test('等待期間重複送出只會執行一次', async () => {
  const { app, server } = await openAccounts()
  await press(app, '移除 ups 對 todo 的規則')
  await Promise.all([app.get('dialog form').trigger('submit'), app.get('dialog form').trigger('submit')])
  await settle()

  expect(server.changes).toHaveLength(1)
})

test('只寫入本機的表單沒有 ntfy 的變更結果，也能完成並關閉', async () => {
  session.authenticated = true
  const send = vi.fn(async () => {})
  const done = vi.fn()
  const close = vi.fn()
  const app = mount(defineComponent(() => {
    provideWorkspace()
    return () => h(ChangeDialog, { heading: '登錄主題', action: '登錄', wide: true, send, onDone: done, onClose: close }, () => h('input', { name: 'note' }))
  }), { attachTo: document.body, global: { plugins: [createAppRouter(createMemoryHistory())] } })
  await app.get('form').trigger('submit')
  await settle()

  expect(app.find('[role=alert]').exists()).toBe(false)
  expect(send).toHaveBeenCalledOnce()
  expect(done).toHaveBeenCalledOnce()
  expect(close).toHaveBeenCalledOnce()
  expect(app.get('dialog').attributes('open')).toBeUndefined()
  app.unmount()
})

test('已移除的轉送功能仍以原本的名稱顯示過去的操作', async () => {
  const server = useFakeServer({ authenticated: true })
  const row = { username: 'cloudflare', topic: 'cloudflare', permission: null, token: null, actor: 'admin', outcome: 'succeeded',
    startedAt: '2026-12-25T06:03:00Z', completedAt: '2026-12-25T06:03:00Z', received: null, unresolved: false, review: null }
  server.content['/api/audit?unresolved=false'] = { entries: [
    { ...row, id: 2, action: 'relay.resume', trackingId: 'AB02' }, { ...row, id: 1, action: 'relay.pause', trackingId: 'AB01' },
  ], next: null, retentionDays: 90 }
  const { app } = await open('/audit')
  expect(app.findAll('.record .font-bold').map((name) => name.text())).toEqual(['恢復 Webhook 轉送', '暫停 Webhook 轉送'])
  expect(app.findAll('.record a').map((link) => link.attributes('href'))).toEqual(['/audit/2', '/audit/1'])
  expect(app.findAll('a[href^="/relay"]')).toHaveLength(0)
})

test('從待核對網址進入本機事件，詳情重載與返回仍保留條件', async () => {
  const server = useFakeServer({ authenticated: true })
  const row = { id: 42, action: 'admin.password.recover', username: 'admin', actor: 'local-host', outcome: 'unknown',
    startedAt: '2026-12-25T06:03:00Z', trackingId: 'ABCD', received: null, unresolved: true }
  server.content['/api/audit?unresolved=true'] = { entries: [row], next: null, retentionDays: 17 }
  Object.assign(server.content, { '/api/audit/42': row })
  const { app, router } = await open('/audit?unresolved=true')
  expect(app.text()).toContain('17 天')
  await app.get('a[href="/audit/42?unresolved=true"]').trigger('click')
  await settle()
  expect(app.text()).toContain('離線復原管理員密碼')
  expect(app.find('a[href="/audit?unresolved=true"]').exists()).toBe(true)
  await router.push('/audit/43')
  await settle()
  expect(app.text()).toContain('已過期')
  expect(app.text()).not.toContain('ABCD')
  await router.push('/audit')
  await settle()
  expect(app.text()).toContain('還沒有任何操作')
})

test('過時分頁不混入新查詢', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/audit?unresolved=false'].next = 8
  server.holdPath = '/api/audit?unresolved=false&before=8'
  Object.assign(server.content, { [server.holdPath]: { entries: [{ id: 7, action: 'OLD', outcome: 'unknown', startedAt: '2026-01-01' }], next: null } })
  let release!: () => void
  server.hold = new Promise<void>(resolve => { release = resolve })
  const { app, router } = await open('/audit')
  await press(app, '顯示更早的紀錄')
  await router.push('/audit?unresolved=true')
  await settle()
  release()
  await settle()
  expect(app.text()).toContain('沒有需要核對')
  expect(app.text()).not.toContain('OLD')
})

test('操作紀錄顯示對象與結果，可以接續讀取', async () => {
  const server = useFakeServer({ authenticated: true })
  const entry = (id: number, outcome: string, more = {}) => ({
    id, trackingId: `T${id}`, actor: 'admin', action: 'users.password', username: 'ups', topic: null, permission: null, token: null, received: null,
    startedAt: '2026-12-25T06:03:00+00:00', completedAt: null, outcome, unresolved: ['pending', 'unknown'].includes(outcome), ...more,
  })
  Object.assign(server.content, {
    '/api/audit?unresolved=false': { entries: [entry(9, 'succeeded', { action: 'acl.set', topic: 'todo', permission: 'deny-all' })], next: 9 },
    '/api/audit?unresolved=false&before=9': { entries: [entry(8, 'failed', { action: 'tokens.others.revoke', token: 'tk_…wxyz nas-backup' })], next: null },
    '/api/audit?unresolved=true': { entries: [entry(7, 'pending'), entry(6, 'unknown', { action: 'message.publish', topic: 'lab-alerts', received: false })], next: null },
  })
  const { app } = await open('/audit')
  const rows = () => app.findAll('main li').map((row) => row.text().replace(/\s+/g, ' '))

  expect(rows()[0]).toMatch(/設定規則 ?ups ?todo：拒絕 ?成功 ?2026\/12\/25 14:03:00/)
  await press(app, '顯示更早的紀錄')
  expect(rows()).toHaveLength(2)
  expect(rows()[1]).toMatch(/撤銷 Token ?ups ?tk_…wxyz nas-backup ?失敗，沒有執行/)
  expect(app.text()).not.toContain('顯示更早的紀錄')

  await app.get('input[name=unresolved]').setValue(true)
  await settle()
  expect(rows()).toHaveLength(2)
  expect(rows()[0]).toContain('沒有結果，需要核對')
  expect(rows()[1]).toMatch(/發送測試通知.*lab-alerts.*未知，需要核對.*未驗證送達/)
  expect(rows()[0]).not.toContain('送達')
})

test('切換篩選後讀取失敗時，不會把原本的紀錄說成需要核對', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/audit?unresolved=false'].entries = [{
    id: 1, trackingId: 'T1', actor: 'admin', action: 'users.delete', username: 'ups', topic: null, permission: null, token: null, received: null,
    startedAt: '2026-12-25T06:03:00+00:00', completedAt: null, outcome: 'succeeded',
  }]
  const { app } = await open('/audit')
  server.offline = true
  await app.get('input[name=unresolved]').setValue(true)
  await settle()

  expect(app.findAll('main li')).toHaveLength(1)
  expect(app.text()).not.toContain('可能已經生效')
})

test('過長的密碼原樣送出，由後台說明原因', async () => {
  const { app } = await openAccounts()
  await press(app, '建立帳號')

  // 有長度上限時瀏覽器會默默截短貼上的內容，使用者以為設定的是完整密碼。
  expect(app.get('#change-password').attributes('maxlength')).toBeUndefined()
})

test('生效規則的順序與 ntfy 相同', () => {
  const rule = (username: string, topic: string, permission: string): AccessRule => ({ username, topic, permission, provisioned: false })
  const find = (topic: string, ...rules: AccessRule[]) => findEffectiveRule(rules, 'ups', topic)?.permission

  // 自己的規則先於所有人的規則，即使後者更長。
  expect(find('ups_main', rule('*', 'ups_main', 'read-write'), rule('ups', 'u*', 'deny-all'))).toBe('deny-all')
  expect(find('ups_main', rule('ups', 'u*', 'read-only'), rule('ups', 'ups_*', 'write-only'))).toBe('write-only')
  expect(find('ups_main', rule('ups', 'ups_*', 'write-only'), rule('ups', 'ups_main', 'deny-all'))).toBe('deny-all')
  // 長度相同時可以寫入的優先，更短的精確規則也會輸給萬用規則。
  expect(find('ups_1', rule('ups', 'ups_*', 'write-only'), rule('ups', 'ups_1', 'deny-all'))).toBe('write-only')
  expect(find('ups_1', rule('ups', 'ups_*', 'deny-all'), rule('ups', 'ups_1', 'write-only'))).toBe('write-only')
  // 寫入權限也相同時採用萬用規則。
  expect(find('ups_1', rule('ups', 'ups_*', 'read-only'), rule('ups', 'ups_1', 'deny-all'))).toBe('read-only')
  expect(find('ups_1', rule('ups', 'ups_1', 'write-only'), rule('ups', 'ups_*', 'read-write'))).toBe('read-write')
  expect(find('ups', rule('ups', 'ups*', 'deny-all'), rule('ups', 'ups', 'read-write'))).toBe('deny-all')
  expect(find('other', rule('nas', 'other', 'read-write'), rule('ups', 'oth', 'read-write'))).toBeUndefined()
})
