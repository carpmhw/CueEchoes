import { beforeEach, expect, test } from 'vitest'
import { refreshSession, request, session, signIn, signOut } from './session'
import { useFakeServer } from './testing/fakeServer'

beforeEach(() => Object.assign(session, { loaded: false, authenticated: false, expired: false }))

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
