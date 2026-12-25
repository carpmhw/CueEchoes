import { createServer } from 'node:http'
import type { AddressInfo } from 'node:net'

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
    /** 中斷所有連線，後台看起來就是連不上。 */
    offline: false,
    users: users as unknown,
    requests: [] as { path: string; authorization?: string; userAgent?: string }[],
    /** 還原成正常狀態，供下一項測試使用。 */
    reset() {
      Object.assign(ntfy, { healthy: true, offline: false, users, requests: [] })
    },
    /** 結束監聽；後台會保留連線，因此主動切斷。 */
    stop: () => new Promise<void>((resolve) => {
      server.close(() => resolve())
      server.closeAllConnections()
    }),
  }
  const server = createServer((request, response) => {
    if (ntfy.offline) return void request.socket.destroy()
    ntfy.requests.push({ path: request.url!, authorization: request.headers.authorization, userAgent: request.headers['user-agent'] })
    const content: Record<string, unknown> = {
      '/v1/health': { healthy: ntfy.healthy },
      '/v1/version': { version: '2.39.0', commit: '052c966', date: '' },
      '/v1/users': ntfy.users,
    }
    response.writeHead(ntfy.healthy || request.url !== '/v1/health' ? 200 : 503, { 'Content-Type': 'application/json' })
    response.end(JSON.stringify(content[request.url!]))
  })
  await new Promise<void>((resolve) => server.listen(Number(process.env.E2E_NTFY_PORT), '127.0.0.1', resolve))
  return ntfy
}

export type FakeNtfy = Awaited<ReturnType<typeof startFakeNtfy>>
