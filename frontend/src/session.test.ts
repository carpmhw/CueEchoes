import { beforeEach, expect, test, vi } from 'vitest'
import { changePassword, refreshSession, request, session, signIn, signOut } from './session'
import { useFakeServer } from './testing/fakeServer'

beforeEach(() => Object.assign(session, { loaded: false, authenticated: false, expired: false }))

test('立即登入會等改密後的匿名權杖，不重複查詢', async () => {
  const server = useFakeServer({ authenticated: true })
  await refreshSession()
  let release = () => {}
  server.reply = () => {
    server.hold = new Promise<void>(resolve => { release = resolve })
    server.holdPath = '/api/session'
    return new Response(null, { status: 204 })
  }
  const changing = changePassword('original phrase', 'right password')
  await vi.waitFor(() => expect(session.authenticated).toBe(false))
  const login = signIn('right password')
  release()
  await Promise.all([changing, login])
  expect(server.calls.filter(call => call === 'GET /api/session')).toHaveLength(3)
  expect(session.authenticated).toBe(true)
})

test('改密後直接取得匿名權杖，不另送登出', async () => {
  const server = useFakeServer({ authenticated: true })
  server.reply = () => new Response(null, { status: 204 })
  await refreshSession()
  await changePassword('original phrase', 'right password')
  expect(session).toMatchObject({ authenticated: false, expired: false, passwordChanged: true })
  expect(server.calls).toEqual(['GET /api/session', 'POST /api/session/password', 'GET /api/session'])
  await signIn('right password')
  expect(session).toMatchObject({ authenticated: true, passwordChanged: false })
})

test('登入後的變更帶上新身分的防偽權杖', async () => {
  useFakeServer()
  await refreshSession()
  await signIn('right password')

  expect(session.authenticated).toBe(true)
  expect(await request('POST', '/api/anything', { a: 1 })).toEqual({ ok: true })
})

test('密碼錯誤不會被當成工作階段逾時', async () => {
  useFakeServer()
  await refreshSession()

  await expect(signIn('wrong')).rejects.toMatchObject({ status: 401, code: 'invalid-password' })
  expect(session).toMatchObject({ authenticated: false, expired: false })
})

test('操作時收到 401 會標示工作階段已結束', async () => {
  const server = useFakeServer({ authenticated: true })
  await refreshSession()
  server.authenticated = false

  await expect(request('GET', '/api/anything')).rejects.toMatchObject({ status: 401 })
  expect(session).toMatchObject({ authenticated: false, expired: true })
})

test('收到 401 後須先取得匿名權杖，失敗時不送密碼也不重播原操作', async () => {
  const server = useFakeServer({ authenticated: true })
  const attempts = vi.spyOn(globalThis, 'fetch')
  await refreshSession()
  server.authenticated = false
  server.generation++
  await expect(request('POST', '/api/anything')).rejects.toMatchObject({ status: 401 })
  server.offline = true
  await expect(signIn('right password')).rejects.toMatchObject({ status: 0 })
  expect(attempts.mock.calls.map(([url, init]) => `${init?.method} ${url}`))
    .toEqual(['GET /api/session', 'POST /api/anything', 'GET /api/session'])
  server.offline = false
  await signIn('right password')
  expect(server.calls).toEqual(['GET /api/session', 'POST /api/anything', 'GET /api/session', 'POST /api/session', 'GET /api/session'])
})

test('防偽權杖失效時不自動重送，但更新權杖讓使用者可以再試', async () => {
  const server = useFakeServer({ authenticated: true })
  await refreshSession()
  server.generation++

  await expect(request('POST', '/api/anything')).rejects.toMatchObject({ code: 'antiforgery' })
  expect(server.calls.filter((call) => call === 'POST /api/anything')).toHaveLength(1)

  expect(await request('POST', '/api/anything')).toEqual({ ok: true })
})

test('登出後不顯示逾時，已經逾時才登出也視為完成', async () => {
  const server = useFakeServer({ authenticated: true })
  await refreshSession()
  await signOut()
  expect(session).toMatchObject({ authenticated: false, expired: false })

  server.authenticated = true
  await refreshSession()
  server.authenticated = false
  await signOut()
  expect(session).toMatchObject({ authenticated: false, expired: false })
})

test('連不上後台時回報 network，且不改變登入狀態', async () => {
  const server = useFakeServer({ authenticated: true })
  await refreshSession()
  server.offline = true

  await expect(request('GET', '/api/anything')).rejects.toMatchObject({ status: 0, code: 'network' })
  expect(session.authenticated).toBe(true)
})
