import { beforeEach, expect, test } from 'vitest'
import { useFakeServer } from '@/testing/fakeServer'
import { open, resetApp, settle } from '@/testing/openApp'

beforeEach(resetApp)

test('每次進入設定重新讀取登入紀錄並標示時區', async () => {
  const server = useFakeServer({ authenticated: true })
  const { app, router } = await open('/settings')
  expect(app.text()).toContain('最近成功登入')
  expect(app.get('time').text()).toMatch(/2026.*GMT/)
  await router.push('/')
  server.content['/api/session/security'].lastSuccessfulLoginAt = null
  await router.push('/settings')
  await settle()
  expect(app.text()).toContain('尚無紀錄')
})

test.each(['確認不符', '錯密碼', '斷線', '成功', '稽核失敗'])('更換密碼：%s', async (scenario) => {
  const server = useFakeServer({ authenticated: true })
  const { app, router } = await open('/settings')
  expect(app.text()).toContain('所有裝置')
  server.reply = () => {
    if (scenario === '斷線') throw new TypeError()
    if (scenario === '錯密碼') return Response.json({ code: 'invalid-current-password' }, { status: 400 })
    if (scenario === '稽核失敗') return Response.json({ code: 'storage-failed', trackingId: 'ABC123' }, { status: 503 })
    return new Response(null, { status: 204 })
  }
  await app.get('#current').setValue('old password')
  await app.get('#new').setValue('  new password  ')
  await app.get('#confirm').setValue(scenario === '確認不符' ? 'new password' : '  new password  ')
  await app.get('form').trigger('submit')
  await settle()
  if (scenario === '確認不符') {
    expect(server.changes).toHaveLength(0)
    expect(app.text()).toContain('不一致')
    return
  }
  expect(server.changes).toEqual([{ call: 'POST /api/session/password', body: { currentPassword: 'old password', newPassword: '  new password  ' } }])
  if (scenario === '成功') {
    expect(router.currentRoute.value.path).toBe('/login')
    expect(app.text()).toContain('密碼已更換')
    expect(app.get<HTMLInputElement>('#password').element.value).toBe('')
  } else {
    expect(router.currentRoute.value.path).toBe('/settings')
    expect(app.get('[role=alert]').text()).toContain(scenario === '斷線' ? '結果未確認' : scenario === '錯密碼' ? '現用密碼不正確' : 'ABC123')
    if (scenario === '稽核失敗') expect(app.get('[role=alert] a').attributes('href')).toBe('/audit?trackingId=ABC123')
  }
})

test('操作紀錄區分首次設定、改密與復原', async () => {
  const server = useFakeServer({ authenticated: true })
  server.content['/api/audit?unresolved=false'].entries = ['setup', 'password.change', 'password.recover'].map((action, id) => ({
    id, action: `admin.${action}`, username: 'admin', actor: id === 2 ? 'local-host' : 'admin',
    startedAt: '2026-12-25T06:03:00Z', outcome: 'succeeded', trackingId: `ABC${id}`,
  }))
  const { app } = await open('/audit')
  expect(app.text()).toContain('建立管理員')
  expect(app.text()).toContain('更換管理員密碼')
  expect(app.text()).toContain('離線復原管理員密碼')
})
