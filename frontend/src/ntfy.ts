import type { AuditEntry } from './audit'

/** 後端對每項讀取的分類，名稱與 ReadState 相同。 */
export type ReadState =
  | 'ok' | 'notConfigured' | 'missingToken' | 'unreachable' | 'timeout' | 'interrupted' | 'insecureConnection' | 'redirected'
  | 'unauthorized' | 'throttled' | 'upstreamError' | 'malformed' | 'unhealthy' | 'unverified' | 'notProbed'

/** state 不是 ok 或 unverified 時，lastValue 是舊資料；從未成功則為 null，不可當成零或空清單。 */
export interface Reading<T> {
  state: ReadState
  reason: string | null
  lastValue: T | null
  lastSuccessAt: string | null
}

export interface Status {
  observedAt: string
  upstream: string
  manageable: boolean
  health: Reading<boolean>
  version: Reading<string>
  users: Reading<number>
  rules: Reading<number>
}

/** 總覽的本機摘要，只取自後台自己的資料，與 ntfy 是否正常無關。 */
export interface Dashboard {
  observedAt: string
  topicCount: number
  unresolvedCount: number
  failed24h: number
  /** 由新到舊，最多五筆。 */
  recent: Pick<AuditEntry, 'action' | 'startedAt' | 'outcome' | 'trackingId'>[]
  /** null 代表建置時沒有留下可辨識的版本。 */
  appVersion: string | null
  certificateExpiresAt: string | null
  /** external 代表後台沒有自己的憑證；unavailable 代表設定了憑證檔但讀不到。 */
  certificateState: 'available' | 'external' | 'unavailable'
}

export interface NtfyUser {
  username: string
  role: string
  provisioned: boolean
  /** 帳號與其規則的指紋，修改時送回，後台才知道畫面是否仍是現況。 */
  version: string
}

/** 後台遮罩後的 Token。id 只用來指定撤銷對象，不能還原出明文。 */
export interface NtfyToken {
  id: string
  masked: string
  label: string
  /** null 代表不到期。 */
  expiresAt: string | null
  lastAccessAt: string | null
  provisioned: boolean
}

export interface AccessRule {
  username: string
  topic: string
  permission: string
  provisioned: boolean
}

export interface AccessList {
  defaultAccess: string
  rules: AccessRule[]
}

/** 帳號指紋僅用於異動；唯讀推論使用同次觀測的上游版本。 */
export interface Snapshot {
  observedAt: string
  upstreamVersion: Reading<string>
  users: Reading<NtfyUser[]>
  access: Reading<AccessList>
}

export interface Capability {
  id: string
  title: string
  kind: 'read' | 'write'
  enabled: boolean
  reason: string | null
  manual: string | null
}

/** 本機登錄的主題。未填的欄位是空字串或空陣列；帳號只是預期用途，不代表實際授權。 */
export interface TopicNote {
  name: string
  description: string
  serviceName: string
  category: string
  tags: string[]
  environment: string
  importance: keyof typeof importances
  publishers: string[]
  subscribers: string[]
}

/** 各種失敗的下一步。原因由後端說明，這裡只補上管理員可以做什麼。 */
export const advice: Record<ReadState, string> = {
  ok: '',
  notConfigured: '在部署設定的 Ntfy:Url 填入 ntfy 的位址，然後重新啟動後台。',
  missingToken: '確認 Ntfy:TokenFile 指定的檔案存在且後台可以讀取，內容只有一枚以 tk_ 開頭的管理員 Token。',
  unreachable: '確認 ntfy 正在執行，而且後台所在的主機連得到它。',
  timeout: 'ntfy 可能忙碌或網路不穩，稍後再重新整理。',
  interrupted: '確認 ntfy 沒有重新啟動，並檢查前方的代理，稍後再重新整理。',
  insecureConnection: '確認該埠提供 HTTPS，並檢查憑證是否過期、簽發者是否受信任、主機名稱是否相符。後台不提供略過驗證的選項。',
  redirected: '把 Ntfy:Url 改成 ntfy 的最終位址，後台不會跟著轉往其他位置。',
  unauthorized: '確認 Token 屬於管理員帳號且沒有被撤銷。更換 Token 檔後不必重新啟動；被拒絕的 Token 每分鐘只會再試一次，避免 ntfy 封鎖這台主機。',
  throttled: '等待一分鐘後再重新整理。',
  upstreamError: '查看 ntfy 的日誌找出原因。',
  malformed: '確認 ntfy 的版本，並檢查前方的代理是否回傳了自己的內容。',
  unhealthy: '查看 ntfy 的日誌找出原因。',
  unverified: '查詢仍可使用。要開放管理操作，必須先驗證這個版本。',
  notProbed: '',
}

/** 可以設定的權限，依此順序顯示。 */
export const permissions: Record<string, string> = {
  'read-write': '讀寫',
  'read-only': '唯讀',
  'write-only': '唯寫',
  'deny-all': '拒絕',
}

/** 主題重要度，依此順序顯示。 */
export const importances = { '': '未指定', low: '低', normal: '一般', high: '高' }

const roles: Record<string, string> = { admin: '管理員', user: '一般帳號' }

/** 上游新增的權限種類直接顯示原文，不猜測意思。 */
export const describePermission = (permission: string) => permissions[permission] ?? permission

/** 上游新增的角色直接顯示原文。 */
export const describeRole = (role: string) => roles[role] ?? role

const clock = new Intl.DateTimeFormat('zh-TW', {
  timeZone: 'Asia/Taipei', year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23', timeZoneName: 'shortOffset',
})

/** 含時區的完整時間。固定以台北時間顯示，不受瀏覽器所在時區影響。 */
export const formatTime = (time: string) => clock.format(new Date(time))

/** 以本機時鐘換算經過多久，捨去不滿的單位。時間晚於本機時鐘時代表兩邊沒有對時，改列完整時間。 */
export function formatElapsed(time: string, now: number) {
  const minutes = Math.floor((now - Date.parse(time)) / 60_000)
  if (minutes < -1) return formatTime(time)
  if (minutes < 1) return '不到 1 分鐘前'
  if (minutes < 60) return `${minutes} 分鐘前`
  return minutes < 1440 ? `${Math.floor(minutes / 60)} 小時前` : `${Math.floor(minutes / 1440)} 天前`
}

const calendar = new Intl.DateTimeFormat('zh-TW', {
  timeZone: 'Asia/Taipei', year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
})

/** 可能跨年的時間，例如到期日，因此包含年份。 */
export const formatDate = (time: string) => calendar.format(new Date(time))

/** 不能從後台修改的原因；可以修改時為空字串。後台會再檢查一次，這裡只是不顯示無效的按鈕。 */
export function describeProtection(account: NtfyUser) {
  if (account.role === 'admin') return '管理員帳號受保護，不能從後台修改。'
  if (account.role !== 'user') return '無法判別這個帳號的角色，因此不能從後台修改。'
  if (account.provisioned) return '這個帳號由 ntfy 的設定檔維護，請修改設定檔。'
  return ''
}
