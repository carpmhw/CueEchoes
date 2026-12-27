import { beforeEach, expect, test } from 'vitest'
import { useFakeServer } from './testing/fakeServer'
import { open, resetApp, settle } from './testing/openApp'

beforeEach(resetApp)

/** 同名本機與 ACL 主題、所有人授權及個人拒絕可同時驗證兩方向。 */
function setup() {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/acl'].lastValue!.rules.push(
    { username: '*', topic: 'nas', permission: 'read-only', provisioned: true },
    { username: 'ups', topic: 'nas', permission: 'deny-all', provisioned: false },
  )
  return server
}

test('反查與帳號檢查一致，萬用不展開且精確主題只出現一次', async () => {
  const server = setup()
  const { app } = await open('/permissions?topic=nas')
  const rows = () => app.findAll('main article').map(row => row.text())
  expect(rows()).toHaveLength(4)
  expect(rows().join('')).toMatch(/boss.*管理員角色授權/)
  expect(rows().join('')).toMatch(/匿名.*讀取：允許.*發布：拒絕/)
  expect(rows().find(r => r.includes('ups'))).toContain('讀取：拒絕')
  await app.get('select[name=account]').setValue('ups')
  await settle()
  expect(rows()).toHaveLength(2)
  expect(rows().find(r => r.startsWith('nas'))).toContain('讀取：拒絕')
  expect(rows().find(r => r.startsWith('todo'))).toMatch(/本機登錄.*精確規則/)
  await app.get('select[name=account]').setValue('*')
  await settle()
  expect(rows().find(r => r.startsWith('nas'))).toContain('讀取：允許')
  expect(server.calls.filter(c => c !== 'GET /api/session').sort()).toEqual(['GET /api/accounts', 'GET /api/topics'])
})

test('重複、空白與已失效的主題連結清除結果，切換後重新判斷', async () => {
  const server = setup()
  const { app, router } = await open('/permissions?topic=nas')
  for (const query of ['topic=nas&topic=todo', 'topic=', 'topic=nas*', 'topic=gone']) {
    await router.push('/permissions?' + query)
    await settle()
    expect(app.get('main [role=alert]').text()).toContain('主題')
    expect(app.findAll('article')).toHaveLength(0)
    expect(app.get<HTMLSelectElement>('select[name=topic]').element.value).toBe('')
  }
  await router.push('/permissions?topic=todo')
  await settle()
  expect(app.findAll('article')).toHaveLength(4)
  server.content['/api/topics'] = []
  server.content['/api/acl'].lastValue!.rules = []
  await app.get('main button').trigger('click')
  await settle()
  expect(app.findAll('article')).toHaveLength(0)
  expect(app.text()).toContain('沒有已知主題')
})

test('本機清單失敗仍可查 ACL，觀測失效後標示未知', async () => {
  const server = setup()
  server.topicsUnavailable = true
  const { app } = await open('/permissions?topic=nas')
  expect(app.text()).toContain('清單不完整')
  expect(app.text()).toContain('讀取：允許')
  Object.assign(server.content['/api/acl'], { state: 'timeout', reason: '權限查詢逾時' })
  await app.get('main button').trigger('click')
  await settle()
  expect(app.text()).toContain('權限查詢逾時')
  expect(app.text()).toContain('讀取：未知')
  expect(app.text()).not.toContain('讀取：允許')
  expect(app.find('select[name=simulation]').exists()).toBe(false)
})
