import { randomBytes } from 'node:crypto'
import { createServer, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'

interface Token {
  username: string
  token: string
  label: string
  expires: number
  last_access?: number
}

export const users = [
  { username: 'boss', role: 'admin' },
  { username: 'nas-backup-server-with-a-long-name', role: 'user', provisioned: true, grants: [{ topic: 'nas_*', permission: 'write-only', provisioned: true }, { topic: 'todo', permission: 'read-write' }] },
  { username: 'ups', role: 'user' },
  { username: '*', role: 'anonymous', default_access: 'deny-all', grants: [{ topic: 'up*', permission: 'write-only' }] },
]

/** 由測試程序直接控制的 ntfy 替身，同時記錄後台實際送出的內容。 */
export async function startFakeNtfy() {
  const ntfy = {
    healthy: true,
    version: '2.41.0',
    /** 中斷所有連線，後台看起來就是連不上。 */
    offline: false,
    users: users as unknown,
    /** 目前所有的 Token，不分帳號。 */
    tokens: [] as Token[],
    /** 訂閱者能否收到發布的訊息。 */
    delivering: true,
    /** 收到變更後不處理也不回應，後台會等到逾時。 */
    silent: false,
    /** 拒絕發布時回傳的狀態碼，0 代表接受。 */
    refusal: 0,
    /** 收到的變更，格式為「方法 路徑」。 */
    writes: [] as string[],
    /** 以根路徑發布的內容，供核對格式與圖示。 */
    messages: [] as Record<string, unknown>[],
    requests: [] as { path: string; authorization?: string; userAgent?: string; options: unknown[] }[],
    /** 還原成正常狀態，供下一項測試使用。 */
    reset() {
      Object.assign(ntfy, { healthy: true, version: '2.41.0', offline: false, silent: false, refusal: 0, delivering: true, users, tokens: [], writes: [], messages: [], requests: [] })
    },
    /** 結束監聽；後台會保留連線，因此主動切斷。 */
    stop: () => new Promise<void>((resolve) => {
      server.close(() => resolve())
      server.closeAllConnections()
    }),
  }
  const subscribers = new Set<{ topic: string; stream: ServerResponse }>()

  /** 接受一則訊息，並推送給該主題的所有訂閱者。 */
  function publish(message: { topic: string; message: string }) {
    const event = { id: crypto.randomUUID(), time: 1, event: 'message', ...message }
    for (const { topic, stream } of subscribers) if (ntfy.delivering && topic === message.topic) stream.write(`${JSON.stringify(event)}\n`)
    return event
  }

  /** 建立時回傳明文，撤銷時依明文刪除。 */
  function applyToken(call: string, { username, token, label, expires }: Token) {
    if (call.startsWith('DELETE')) {
      ntfy.tokens = ntfy.tokens.filter((item) => item.token !== token)
      return { success: true }
    }
    const created = { username, token: `tk_${randomBytes(15).toString('hex').slice(0, 29)}`, label, expires, last_access: Math.floor(Date.now() / 1000) }
    ntfy.tokens = [...ntfy.tokens, created]
    return created
  }

  /** 套用變更並反映在帳號清單，行為與實測版本相同。 */
  function apply(call: string, { username, topic, permission }: { username: string; topic?: string; permission?: string }) {
    const list = structuredClone(ntfy.users) as { username: string; role: string; grants?: { topic: string; permission: string }[] }[]
    const user = list.find((item) => item.username === username)
    if (call === 'POST /v1/users') list.unshift({ username, role: 'user' })
    if (call.endsWith('/access')) user!.grants = [...(user!.grants ?? []).filter((grant) => grant.topic !== topic), ...(call.startsWith('PUT') ? [{ topic: topic!, permission: permission! }] : [])]
    ntfy.users = call === 'DELETE /v1/users' ? list.filter((item) => item !== user) : list
  }

  const server = createServer(async (request, response) => {
    if (ntfy.offline) return void request.socket.destroy()
    ntfy.requests.push({ path: request.url!, authorization: request.headers.authorization, userAgent: request.headers['user-agent'],
      options: ['x-template', 'x-markdown', 'x-icon'].map((name) => request.headers[name]) })
    if (request.method !== 'GET') {
      const call = `${request.method} ${request.url}`
      ntfy.writes.push(call)
      if (ntfy.silent) return
      if (ntfy.refusal && request.url === '/') return void response.writeHead(ntfy.refusal).end()
      const body = JSON.parse(Buffer.concat(await request.toArray()).toString())
      if (request.url === '/') ntfy.messages.push(body)
      const reply = ['grafana', 'ce-proxmox'].includes(request.headers['x-template'] as string)
        ? publish({ topic: request.url!.slice(1), message: 'CE_TEMPLATE_OUTPUT' })
        : request.url === '/' ? publish(body) : request.url === '/v1/users/tokens' ? applyToken(call, body) : apply(call, body)
      response.writeHead(200, { 'Content-Type': 'application/json' })
      return void response.end(JSON.stringify(reply ?? { success: true }))
    }
    const topic = /^\/([\w-]+)\/json$/.exec(request.url!)?.[1]
    if (topic) {
      const subscriber = { topic, stream: response }
      subscribers.add(subscriber)
      response.on('close', () => subscribers.delete(subscriber))
      return void response.write('{"id":"o","event":"open"}\n')
    }
    const manager = request.headers.authorization === `Bearer ${process.env.E2E_TOKEN}`
    const content: Record<string, unknown> = {
      '/v1/account': manager ? { username: 'boss', role: 'admin' } : {
        username: ntfy.tokens.find(t => `Bearer ${t.token}` === request.headers.authorization)?.username ?? 'cueechoes-test', role: 'user',
      },
      '/v1/health': { healthy: ntfy.healthy },
      '/v1/version': { version: ntfy.version, commit: '87a5e53', date: '' },
      '/v1/users': ntfy.users,
    }
    const owner = /^\/v1\/users\/tokens\?username=(.+)$/.exec(request.url!)?.[1]
    if (owner) content[request.url!] = ntfy.tokens.filter((item) => item.username === decodeURIComponent(owner))
    response.writeHead(ntfy.healthy || request.url !== '/v1/health' ? 200 : 503, { 'Content-Type': 'application/json' })
    response.end(JSON.stringify(content[request.url!]))
  })
  await new Promise<void>((resolve) => server.listen(Number(process.env.E2E_NTFY_PORT), '127.0.0.1', resolve))
  return ntfy
}

export type FakeNtfy = Awaited<ReturnType<typeof startFakeNtfy>>
