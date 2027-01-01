import { manualVersion } from './manuals'
import { permissions, type AccessRule, type Snapshot } from './ntfy'

/** 呼叫端只從已知主題列選取。設定檔維護的精確規則不能以模擬替換或移除。 */
export function editable(data: Snapshot, username: string, topic: string) {
  if (unavailable(data) || username === '*' || !/^[\w-]{1,64}$/.test(topic)) return
  const account = data.users.lastValue!.find(u => u.username === username)
  if (!account || account.role !== 'user' || account.provisioned) return
  const existing = data.access.lastValue!.rules.find(r => r.username === username && r.topic === topic)
  if (!existing?.provisioned) return { existing }
}

/** 只替換副本中的單條精確規則，以擁有者和樣式辨識來源，避免將副本誤認為另一條規則。 */
export function simulate(data: Snapshot, username: string, topic: string, choice: string) {
  const target = editable(data, username, topic)
  if (!target || (choice === 'remove' ? !target.existing : !Object.hasOwn(permissions, choice))) return
  const access = data.access.lastValue!
  const rules = access.rules.filter(r => r !== target.existing)
  const draft = { username, topic, permission: choice, provisioned: false }
  if (choice !== 'remove') rules.push(draft)
  const before = inspect(data, username, topic)
  const after = inspect({ ...data, access: { ...data.access, lastValue: { ...access, rules } } }, username, topic)
  return { before, after, draft, sourceChanged: before.winner?.username !== after.winner?.username || before.source !== after.source }
}

export const verdict = { allow: '允許', deny: '拒絕', unknown: '未知' }
export interface Result {
  read: keyof typeof verdict
  write: keyof typeof verdict
  source: string
  winner?: AccessRule
  reason: string
  warning: string
  candidates: { rule: AccessRule; reason: string; warning: string }[]
}

/** 只認 *，其餘全部按原字比對；逐段尋找避免多個星號造成正規表示式回溯。 */
function matches(pattern: string, topic: string) {
  const parts = pattern.split('*')
  if (parts.length === 1) return pattern === topic
  const last = parts.pop()!
  const first = parts.shift()!
  if (!topic.startsWith(first) || !topic.endsWith(last)) return false
  let at = first.length
  for (const part of parts) {
    const index = topic.indexOf(part, at)
    if (index < 0) return false
    at = index + part.length
  }
  return at <= topic.length - last.length
}

/** 不合併多條規則的權限。 */
const writable = (permission: string) => permission === 'read-write' || permission === 'write-only'
/** 只有明確包含讀取的權限才能列為允許。 */
const readable = (permission: string) => permission === 'read-write' || permission === 'read-only'

/** 以同一組排序鍵產生覆蓋理由；底線在 ntfy 儲存時另佔一個跳脫字元。 */
function rank(rule: AccessRule) {
  return [Number(rule.username !== '*'), rule.topic.replaceAll('_', '\\_').length, Number(writable(rule.permission)), Number(rule.topic.includes('*'))]
}
const reasons = ['本人規則優先於所有人', '儲存樣式較長（底線計兩字元）', '同長時可發布者優先', '同長且發布權限相同時萬用規則優先']

/** 不以 API 回傳順序解決平手，null 和沒有命中須分開處理。 */
export function matchRules(rules: AccessRule[], username: string, topic: string) {
  const candidates = rules.filter(r => (r.username === username || r.username === '*') && matches(r.topic, topic))
    .map(rule => ({ rule, keys: rank(rule) }))
    .sort((a, b) => {
      for (const [i, key] of a.keys.entries()) if (key !== b.keys[i]) return b.keys[i]! - key
      return 0
    })
  const [first, second] = candidates
  const tie = second && first!.keys.every((key, i) => key === second.keys[i])
  return { candidates, winner: tie ? null : first?.rule }
}

/** 舊值只用來辨識選項，不能把舊規則配上新帳號。 */
export function unavailable(data: Snapshot) {
  for (const [name, item] of [['版本', data.upstreamVersion], ['帳號', data.users], ['權限規則', data.access]] as const) {
    if (!item || item.state !== 'ok' || !item.lastValue || !data.observedAt || item.lastSuccessAt !== data.observedAt)
      return `${name}無法確認：${item?.reason || '缺少本次觀測資料'}`
  }
  if (data.upstreamVersion.lastValue !== manualVersion) return '尚未驗證此版本的規則順序'
  if (!Object.hasOwn(permissions, data.access.lastValue!.defaultAccess)) return '缺少可辨識的預設權限'
  return ''
}

/** 提醒和判斷分開，未生效的廣泛授權仍可能影響其他人或主題。 */
function warning(permission: string, scope: string, active: boolean) {
  if (!scope || !readable(permission) && !writable(permission)) return ''
  const direction = [readable(permission) && '讀取', writable(permission) && '發布'].filter(Boolean).join('及')
  return `${active ? '生效' : '候選'}授權可能過寬：${direction}可能涵蓋${scope}。`
}

/** 從同一次快照判斷一組帳號與主題，未知時不宣稱任何候選已覆蓋其他規則。 */
export function inspect(data: Snapshot, username: string, topic: string): Result {
  const unknown: Result = { read: 'unknown', write: 'unknown', source: 'unknown', reason: unavailable(data), warning: '', candidates: [] }
  if (unknown.reason) return unknown
  const role = username === '*' ? 'anonymous' : data.users.lastValue!.find(u => u.username === username)?.role
  if (role !== 'admin' && role !== 'user' && username !== '*') return { ...unknown, reason: '無法確認帳號角色' }
  const { rules, defaultAccess } = data.access.lastValue!
  const { candidates, winner } = matchRules(rules, username, topic)
  const admin = role === 'admin'
  const uncertain = !admin && (winner === null || candidates.some(c => !Object.hasOwn(permissions, c.rule.permission)))
  const evidence = candidates.map(({ rule, keys }) => {
    const active = !admin && !uncertain && rule === winner
    const difference = keys.findIndex((key, i) => key !== candidates[0]!.keys[i])
    const scope = [rule.username === '*' && '匿名及其他帳號', rule.topic.includes('*') && '清單外主題'].filter(Boolean).join('、')
    return { rule, warning: warning(rule.permission, scope, active),
      reason: uncertain ? '候選，無法確認' : admin ? '管理員角色優先' : active ? '生效' : `被覆蓋：${reasons[difference]}` }
  })
  const defaultWarning = defaultAccess === 'deny-all' ? ''
    : '預設' + warning(defaultAccess, '匿名、其他帳號及清單外主題', !admin && !candidates.length)
  if (uncertain) return { ...unknown, reason: winner === null ? '多條規則同順位，無法確認優先順序' : '無法辨識候選權限', candidates: evidence, warning: defaultWarning }
  const permission = admin ? 'read-write' : winner?.permission ?? defaultAccess
  const denied = candidates.some(c => c.rule.topic === topic && c.rule.permission === 'deny-all')
  let reason = admin ? '管理員角色授權' : winner ? `${winner.username === '*' ? '所有人' : '本人'}規則：${winner.topic}` : '上游預設權限'
  if (!admin && denied && writable(permission)) reason += '；精確拒絕未生效，仍可發布'
  return { read: readable(permission) ? 'allow' : 'deny', write: writable(permission) ? 'allow' : 'deny',
    source: admin ? 'admin' : winner?.topic ?? 'default', winner: admin ? undefined : winner ?? undefined,
    reason, candidates: evidence, warning: defaultWarning }
}

/**
 * 登錄主題時可選入的帳號：只列對該主題有專屬規則的一般帳號，依實際生效的權限分類，萬用規則覆蓋時才不會分錯邊。
 * 無法判定時改用規則所寫的權限並標記 uncertain。結果只供選入，不用來宣稱能否收發，因此未驗證的版本也提供。
 */
export function suggestAccounts(data: Snapshot, topic: string) {
  const outdated = [data.users, data.access].find(({ state }) => state !== 'ok' && state !== 'unverified')
  if (outdated) return { problem: outdated.reason ?? '沒有取得完整的規則。', publishers: [], subscribers: [], uncertain: false }
  const names = new Set(data.users.lastValue!.filter(({ role }) => role === 'user').map(({ username }) => username))
  const accounts = data.access.lastValue!.rules
    .filter((rule) => rule.topic === topic && !topic.includes('*') && names.has(rule.username))
    .map(({ username, permission }) => {
      const winner = inspect(data, username, topic).winner
      return { username, permission: winner?.permission ?? permission, uncertain: !winner }
    })
    .sort((a, b) => a.username < b.username ? -1 : 1)
  // 規則寫拒絕的帳號不會列出，但無法判定時實際可能由別的規則放行，因此仍算在 uncertain 內。
  return {
    problem: '', uncertain: accounts.some(({ uncertain }) => uncertain),
    publishers: accounts.filter(({ permission }) => writable(permission)), subscribers: accounts.filter(({ permission }) => readable(permission)),
  }
}
