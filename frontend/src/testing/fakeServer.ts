import { vi } from 'vitest'
import type { AccessList, Capability, Dashboard, NtfyToken, NtfyUser, Reading, Status, TopicNote } from '@/ntfy'
import type { TokenInventory } from '@/tokenInventory'

const at = '2026-12-25T06:03:00Z'

/** 替身接受的設定碼。 */
export const setupCode = 'ABCD-EFGH-JKMN'

/** 剛成功取得的資料。 */
export const fresh = <T>(value: T): Reading<T> => ({ state: 'ok', reason: null, lastValue: value, lastSuccessAt: at })

/** 主題登錄，未指定的欄位和後台一樣是空字串或空陣列。 */
export const topicNote = (name: string, description: string, more: Partial<TopicNote> = {}): TopicNote =>
  ({ name, description, serviceName: '', category: '', tags: [], environment: '', importance: '', publishers: [], subscribers: [], ...more })

/** 正常連線時各端點的內容，測試再改壞其中一項。 */
function healthy() {
  return {
    '/api/session/security': { lastSuccessfulLoginAt: at as string | null },
    '/api/dashboard': {
      observedAt: at, topicCount: 1, unresolvedCount: 51, failed24h: 2,
      recent: [
        { action: 'users.create', startedAt: '2026-12-25T06:02:00Z', outcome: 'unknown', trackingId: 'ABC123' },
        { action: 'acl.set', startedAt: '2026-12-25T05:00:00Z', outcome: 'succeeded', trackingId: 'DEF456' },
      ],
      appVersion: '1.0.0+0123abc', certificateExpiresAt: '2027-06-01T00:00:00Z', certificateState: 'available',
    } as Dashboard,
    '/api/status': {
      observedAt: at, upstream: 'http://ntfy', manageable: true,
      health: fresh(true), version: fresh('2.39.0'), users: fresh(3), rules: fresh(3),
    } as Status,
    '/api/capabilities': [
      { id: 'users.list', title: '帳號清單', kind: 'read', enabled: true, reason: null, manual: null },
      { id: 'users.role', title: '變更角色', kind: 'write', enabled: false, reason: '上游只允許經本機管理。', manual: 'cli-角色' },
    ] as Capability[],
    '/api/users': fresh<NtfyUser[]>([
      { username: 'boss', role: 'admin', provisioned: false, version: 'boss-1' },
      { username: 'nas', role: 'user', provisioned: true, version: 'nas-1' },
      { username: 'ups', role: 'user', provisioned: false, version: 'ups-1' },
    ]),
    '/api/acl': fresh<AccessList>({
      defaultAccess: 'deny-all',
      rules: [
        { username: 'nas', topic: 'nas_*', permission: 'write-only', provisioned: true },
        { username: 'nas', topic: 'todo', permission: 'read-write', provisioned: false },
        { username: '*', topic: 'up*', permission: 'write-only', provisioned: false },
      ],
    }),
    '/api/users/ups/tokens': {
      user: { username: 'ups', role: 'user', provisioned: false, version: 'ups-1' } as NtfyUser | null,
      tokens: fresh<NtfyToken[]>([
        { id: 'aa11', masked: 'tk_…wxyz', label: 'nas-backup', expiresAt: null, lastAccessAt: '2026-12-24T01:00:00Z', provisioned: false },
        { id: 'bb22', masked: 'tk_…1234', label: '', expiresAt: '2027-03-01T00:00:00Z', lastAccessAt: null, provisioned: false },
      ]),
      capabilities: [
        ...['list', 'create', 'create-expiring', 'revoke'].map((name) => ({ id: `tokens.others.${name}`, title: name, kind: 'write', enabled: true, reason: null, manual: 'cli-token' })),
        { id: 'tokens.others.change-expiry', title: '變更他人 Token 的到期時間', kind: 'write', enabled: false, reason: '上游沒有提供。', manual: 'cli-token' },
      ] as Capability[],
    },
    // 只有後端回傳的欄位；各期限的數量由前端計算。
    '/api/tokens': {
      asOf: at, state: 'complete', totalAccounts: 2, checkedAccounts: 2, failures: [], reason: null,
      items: [
        { username: 'nas', note: null, token: { id: 'cc33', masked: 'tk_…5678', label: 'backup', expiresAt: '2026-12-30T06:03:00Z', lastAccessAt: '2026-12-15T06:02:59Z', provisioned: true } },
        { username: 'ups', note: '客廳 NAS', token: { id: 'aa11', masked: 'tk_…wxyz', label: 'nas-backup', expiresAt: null, lastAccessAt: '2026-12-24T07:00:00Z', provisioned: false } },
        { username: 'ups', note: null, token: { id: 'bb22', masked: 'tk_…1234', label: '', expiresAt: '2027-01-20T00:00:00Z', lastAccessAt: null, provisioned: false } },
        { username: 'ups', note: null, token: { id: 'dd44', masked: 'tk_…9999', label: 'old', expiresAt: at, lastAccessAt: '2026-12-26T00:00:00Z', provisioned: false } },
      ],
    } as Omit<TokenInventory, 'counts'>,
    '/api/test-notifications': { topics: ['lab-alerts', 'lab-home'], disabledReason: null as string | null },
    '/api/test-notifications/templates': {
      revision: 0, items: ['github', 'grafana', 'alertmanager'].map(name => ({ id: `builtin-${name}`, name })),
      examples: [{ templateId: 'builtin-grafana', label: '告警', payload: { status: 'firing', title: '節點', message: '離線' } }],
    },
    '/api/test-notifications/settings': {
      source: 'files', state: 'files', revision: 0, enabled: true, hasKeys: true, canVerify: true, canCustom: false, canTemplate: false, restrictions: {},
      topics: ['lab-alerts', 'lab-home'], deployed: ['lab-alerts', 'lab-home'], accounts: [], credentials: [],
      version: fresh('2.39.0'), health: fresh(true), candidate: null,
    },
    '/api/audit?unresolved=false': { entries: [] as unknown[], next: null as number | null, retentionDays: 90 },
    '/api/audit?unresolved=true': { entries: [] as unknown[], next: null as number | null, retentionDays: 90 },
    '/api/topics': [topicNote('todo', '待辦提醒')],
  }
}

/**
 * 依後端契約回應的替身，狀態碼與欄位對應 SessionEndpoints 與防偽檢查。
 * 權杖綁定身分：登入或登出後，先前取得的權杖就不再有效。
 */
export function useFakeServer({ authenticated = false, setupRequired = false } = {}) {
  const server = {
    authenticated,
    /** 還沒有管理員。設定碼固定為 setupCode。 */
    setupRequired,
    /** 取代首次設定的回應；函式可以直接丟出例外來模擬斷線。 */
    rejectSetup: undefined as (() => Response) | undefined,
    offline: false,
    limited: false,
    /** 登出成功後隨即斷線。 */
    dropAfterSignOut: false,
    /** 拒絕權杖後隨即斷線。 */
    dropAfterRejection: false,
    /** 前方的代理以 200 回傳自己的網頁。 */
    intercepted: false,
    /** 尚未完成的請求；指定 holdPath 時只影響該路徑，登入狀態不受影響。 */
    hold: undefined as Promise<void> | undefined,
    holdPath: '',
    /** 只有這個路徑由前方的代理回報逾時，其他請求照常。 */
    failPath: '',
    /** 變更與測試通知的回應；函式可以直接丟出例外來模擬斷線。 */
    reply: (): Response => Response.json({ outcome: 'succeeded', trackingId: 'ABC123', message: '變更已生效，並已重新讀取確認。', auditSaved: true, secret: null }),
    /** 收到的變更內容。 */
    changes: [] as { call: string; body: unknown }[],
    /** 儲存主題說明時失敗。 */
    rejectSave: false,
    /** 主題內容不符規則時後台的說明。 */
    rejectTopic: '',
    topicsUnavailable: false,
    /** 拒絕儲存 Token 備註的回應；函式可以直接丟出例外來模擬斷線。 */
    rejectNote: undefined as (() => Response) | undefined,
    generation: 1,
    calls: [] as string[],
    content: healthy(),
  }
  const problem = (status: number, code?: string, headers = {}) => new Response(code ? JSON.stringify({ code }) : null, { status, headers })

  vi.stubGlobal('fetch', async (path: string, init: RequestInit) => {
    if (server.offline) throw new TypeError('Failed to fetch')
    if (server.intercepted) return new Response('<html>', { headers: { 'Content-Type': 'text/html' } })
    const call = `${init.method} ${path}`
    server.calls.push(call)
    if (call === 'GET /api/session') {
      const response = Response.json({ authenticated: server.authenticated, antiforgeryToken: `token-${server.generation}`, setupRequired: server.setupRequired })
      if (server.holdPath === path) await server.hold
      return response
    }
    const anonymous = call === 'POST /api/session' || call === 'POST /api/session/setup'
    if (anonymous && server.limited) return problem(429, undefined, { 'Retry-After': '42' })
    if (!anonymous && !server.authenticated) return problem(401)
    if (init.method !== 'GET' && new Headers(init.headers).get('X-CSRF-TOKEN') !== `token-${server.generation}`) {
      server.offline = server.dropAfterRejection
      return problem(400, 'antiforgery')
    }
    if (call === 'POST /api/session/setup') {
      const body = JSON.parse(init.body as string) as { code: string }
      server.changes.push({ call, body })
      if (server.rejectSetup) return server.rejectSetup()
      if (!server.setupRequired) return problem(409, 'setup-completed')
      if (body.code !== setupCode) return problem(400, 'invalid-setup-code')
      server.setupRequired = false
      server.authenticated = true
      server.generation++
      return new Response(null, { status: 204 })
    }
    if (call === 'POST /api/session' && server.setupRequired) return problem(409, 'setup-required')
    if (call === 'POST /api/session' && JSON.parse(init.body as string).password !== 'right password') return problem(401, 'invalid-password')
    if (call === 'POST /api/session/password') {
      server.changes.push({ call, body: JSON.parse(init.body as string) })
      const result = server.reply()
      if (result.status === 204) {
        server.authenticated = false
        server.generation++
      }
      return result
    }
    if (path === '/api/session') {
      server.authenticated = init.method === 'POST'
      server.generation++
      if (init.method === 'DELETE') server.offline = server.dropAfterSignOut
      return new Response(null, { status: 204 })
    }
    // 內容在收到請求時就決定，之後才放行的回應會是舊資料。
    const content = path === '/api/accounts'
      ? { users: server.content['/api/users'], access: server.content['/api/acl'], capabilities: server.content['/api/capabilities'],
        observedAt: server.content['/api/status'].observedAt, upstreamVersion: server.content['/api/status'].version }
      : server.content[path as keyof typeof server.content] ?? { ok: true }
    if (server.holdPath ? path === server.holdPath : true) await server.hold
    if (path === server.failPath) return problem(504)
    if (path === '/api/topics' && server.topicsUnavailable) return problem(503)
    if (path.startsWith('/api/topics/')) {
      const write = init.method === 'PUT' || init.method === 'POST'
      if (write && server.rejectSave) return problem(500)
      if (write && server.rejectTopic) return Response.json({ code: 'invalid-topic', title: server.rejectTopic }, { status: 400 })
      const name = decodeURIComponent(path.slice('/api/topics/'.length))
      const old = server.content['/api/topics'].find((topic) => topic.name === name)
      if (old && init.method === 'POST') return Response.json({ code: 'topic-exists', title: '主題已經登錄過，請重新整理清單後再編輯。' }, { status: 409 })
      server.content['/api/topics'] = server.content['/api/topics'].filter((topic) => topic.name !== name)
      if (write) {
        const body = JSON.parse(init.body as string) as Partial<TopicNote>
        server.changes.push({ call, body })
        // 省略或 null 的欄位保留舊值，因此漏送欄位的復原會在測試中遺失資料。
        const sent = Object.fromEntries(Object.entries(body).filter(([, value]) => value !== null))
        server.content['/api/topics'].push({ ...old ?? topicNote(name, ''), ...sent, name })
        if (init.method === 'POST') return new Response(null, { status: 201 })
      }
      return new Response(null, { status: 204 })
    }
    const noted = /^\/api\/users\/([^/]+)\/tokens\/([^/]+)\/note$/.exec(path)
    if (noted) {
      const body = JSON.parse(init.body as string) as { note: string }
      server.changes.push({ call, body })
      if (server.rejectNote) return server.rejectNote()
      const inventory = server.content['/api/tokens']
      server.content['/api/tokens'] = { ...inventory, items: inventory.items.map((item) =>
        item.username === decodeURIComponent(noted[1]!) && item.token.id === noted[2] ? { ...item, note: body.note.trim() || null } : item) }
      return new Response(null, { status: 204 })
    }
    if (path.startsWith('/api/audit/export?')) return server.reply()
    if (init.method === 'GET' && /^\/api\/audit\/\d+$/.test(path) && !(path in server.content)) return problem(404)
    if (init.method !== 'GET' && /^\/api\/(users|acl|test-notifications|audit)/.test(path)) {
      server.changes.push({ call, body: init.body ? JSON.parse(init.body as string) : undefined })
      return server.reply()
    }
    return Response.json(content)
  })
  return server
}

/** 部署開放的寫入操作。 */
export const writes: Capability[] = ['users.create', 'users.password', 'users.delete', 'acl.set', 'acl.remove']
  .map((id) => ({ id, title: id, kind: 'write', enabled: true, reason: null, manual: null }))
