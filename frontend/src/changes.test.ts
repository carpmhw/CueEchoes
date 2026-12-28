import { mount, type VueWrapper } from '@vue/test-utils'
import { beforeEach, expect, test, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { createMemoryHistory } from 'vue-router'
import { findEffectiveRule } from './changes'
import ChangeDialog from './components/ChangeDialog.vue'
import type { AccessRule } from './ntfy'
import { createAppRouter } from './router'
import { session } from './session'
import { useFakeServer, writes } from './testing/fakeServer'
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
