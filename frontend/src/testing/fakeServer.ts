import { vi } from 'vitest'

/**
 * 依後端契約回應的替身，狀態碼與欄位對應 SessionEndpoints 與防偽檢查。
 * 權杖綁定身分：登入或登出後，先前取得的權杖就不再有效。
 */
export function useFakeServer({ authenticated = false } = {}) {
  const server = {
    authenticated,
    offline: false,
    limited: false,
    /** 登出成功後隨即斷線。 */
    dropAfterSignOut: false,
    /** 前方的代理以 200 回傳自己的網頁。 */
    intercepted: false,
    generation: 1,
    calls: [] as string[],
  }
  const problem = (status: number, code?: string, headers = {}) => new Response(code ? JSON.stringify({ code }) : null, { status, headers })

  vi.stubGlobal('fetch', async (path: string, init: RequestInit) => {
    if (server.offline) throw new TypeError('Failed to fetch')
    if (server.intercepted) return new Response('<html>', { headers: { 'Content-Type': 'text/html' } })
    const call = `${init.method} ${path}`
    server.calls.push(call)
    if (call === 'GET /api/session')
      return Response.json({ authenticated: server.authenticated, antiforgeryToken: `token-${server.generation}` })
    if (call === 'POST /api/session' && server.limited) return problem(429, undefined, { 'Retry-After': '42' })
    if (call !== 'POST /api/session' && !server.authenticated) return problem(401)
    if (init.method !== 'GET' && new Headers(init.headers).get('X-CSRF-TOKEN') !== `token-${server.generation}`) return problem(400, 'antiforgery')
    if (call === 'POST /api/session' && JSON.parse(init.body as string).password !== 'right password') return problem(401, 'invalid-password')
    if (path === '/api/session') {
      server.authenticated = init.method === 'POST'
      server.generation++
      if (init.method === 'DELETE') server.offline = server.dropAfterSignOut
      return new Response(null, { status: 204 })
    }
    return Response.json({ ok: true })
  })
  return server
}
