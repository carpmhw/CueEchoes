import { beforeEach, expect, test } from 'vitest'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

test.each(['from=', 'outcome=', 'account=ups&account=nas', 'unresolved'])('不以不完整的網址條件查詢：%s', async query => {
  const server = useFakeServer({ authenticated: true })
  const { app } = await open('/audit?' + query)
  expect(app.get('[role=alert]').text()).toContain('條件')
  expect(server.calls.some(call => call.startsWith('GET /api/audit'))).toBe(false)
})

test('待核對布林值大小寫不影響畫面', async () => {
  useFakeServer({ authenticated: true })
  const { app } = await open('/audit?unresolved=True')
  expect(app.get<HTMLInputElement>('input[name=unresolved]').element.checked).toBe(true)
  expect(app.text()).toContain('沒有需要核對')
})

test('核對已寫入但重讀失敗仍保留伺服器摘要', async () => {
  const { app, server, row } = await reviewPage()
  server.reply = () => {
    server.offline = true
    return Response.json({ decision: 'applied', reviewer: 'admin', reviewedAt: row.startedAt }, { status: 201 })
  }
  await app.get('[data-decision="applied"]').trigger('click')
  await app.get('dialog button[type=submit]').trigger('click')
  await settle()
  expect(app.text()).toContain('已生效 · admin')
  expect(app.text()).not.toContain('尚無核對結論')
  app.unmount()
})

/** 以同一個未知事件比對人工結論與原結果。 */
async function reviewPage() {
  const server = useFakeServer({ authenticated: true })
  const row = { id: 3, action: 'users.password', trackingId: 'ABC', outcome: 'unknown', received: null,
    startedAt: '2026-12-25T06:03:00Z', unresolved: true }
  Object.assign(server.content, { '/api/audit/3': row })
  return { server, row, ...await open('/audit/3') }
}

test('取消不送出，重複確認只送一次並重讀原結果', async () => {
  const { app, server, row } = await reviewPage()
  await app.get('[data-decision="applied"]').trigger('click')
  expect(app.get('dialog').text()).toMatch(/ABC.*已生效.*不可覆寫/)
  await app.get('dialog [autofocus]').trigger('click')
  expect(server.changes).toHaveLength(0)
  await app.get('[data-decision="notApplied"]').trigger('click')
  server.reply = () => {
    Object.assign(row, { unresolved: false, review: { reviewer: 'admin', decision: 'notApplied', reviewedAt: row.startedAt } })
    return Response.json({ decision: 'notApplied', reviewer: 'admin', reviewedAt: row.startedAt }, { status: 201 })
  }
  const button = app.get('dialog button[type=submit]')
  await Promise.all([button.trigger('click'), button.trigger('click')])
  await settle()
  expect(server.changes).toEqual([{ call: 'POST /api/audit/3/review', body: { decision: 'notApplied' } }])
  expect(server.calls.filter(c => c === 'GET /api/audit/3')).toHaveLength(2)
  expect(app.text()).toMatch(/原始結果：未知.*人工核對.*未生效/)
})

test.each([409, 503])('核對失敗 %i 不宣告成功', async status => {
  const { app, server } = await reviewPage()
  server.reply = () => new Response(null, { status })
  await app.get('[data-decision="applied"]').trigger('click')
  await app.get('dialog button[type=submit]').trigger('click')
  await settle()
  expect(app.get('[role=alert]').text()).toContain(status === 409 ? '重新整理' : '無法儲存')
  expect(app.text()).toContain('尚無核對結論')
})

test('下載排除游標，草稿不可下載，超量與登入失效都不產生附件', async () => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content, { '/api/audit?unresolved=false&account=ups': { entries: [], next: 2, retentionDays: 9 } })
  const { app, router } = await open('/audit?account=ups')
  await app.get('input[name=account]').setValue('nas')
  expect(app.get('[data-format=csv]').attributes('disabled')).toBeDefined()
  await app.get('input[name=account]').setValue('ups')
  server.reply = () => Response.json({ code: 'audit-limit', title: '請縮小查詢範圍' }, { status: 400 })
  await app.get('[data-format=csv]').trigger('click')
  await settle()
  expect(server.calls.at(-1)).toBe('GET /api/audit/export?format=csv&unresolved=false&account=ups')
  expect(app.text()).toContain('請縮小查詢範圍')
  server.authenticated = false
  await app.get('[data-format=json]').trigger('click')
  await settle()
  expect(router.currentRoute.value.name).toBe('login')
})

test.each([
  [{ markdown: true, hasIcon: true }, '格式：Markdown，圖示：有'],
  [{ markdown: false, hasIcon: false }, '格式：純文字，圖示：無'],
  [{ markdown: true, hasIcon: null }, '格式：Markdown'],
  [{ markdown: null, hasIcon: true }, '圖示：有'],
  [{ markdown: null, hasIcon: null }, undefined],
  [{}, undefined],
])('操作詳情只列出發送時指定的格式與有無圖示：%o', async (options, expected) => {
  const server = useFakeServer({ authenticated: true })
  Object.assign(server.content, { '/api/audit/3': { id: 3, action: 'message.publish.custom', trackingId: 'ABC', outcome: 'succeeded', received: true,
    startedAt: '2027-01-02T06:03:00Z', unresolved: false, ...options } })
  const { app } = await open('/audit/3')
  expect(app.text().match(/格式：(Markdown|純文字)|圖示：[有無]/g)?.join('，')).toBe(expected)
})
