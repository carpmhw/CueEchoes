/** 一次投遞。unresolved 由後台判斷，代表結果不明，要到 ntfy 核對。 */
export interface RelayDelivery {
  trackingId: string
  source: string
  topic: string
  startedAt: string
  outcome: 'pending' | 'accepted' | 'rejected' | 'unknown'
  /** ntfy 的 HTTP 狀態，沒有收到回應時為 null。 */
  upstreamStatus: number | null
  durationMs: number | null
  messageId: string | null
  unresolved: boolean
}

/** 轉送的狀態。paused 與 history 讀不到時為 null，不能當成沒有暫停或沒有紀錄。 */
export interface RelayStatus {
  deployment: 'disabled' | 'unavailable' | 'listening'
  /** 不能轉送的部署原因。 */
  problem: string | null
  readOnly: boolean
  paused: boolean | null
  /** 暫停是否已存入資料庫；沒有存入時只在這次執行期間有效。 */
  pauseSaved: boolean
  /** 現在不能恢復的原因。 */
  resumeProblem: string | null
  path: string
  topic: string | null
  /** 空字串代表純文字。 */
  template: string | null
  history: { lastAccepted: RelayDelivery | null; lastFailure: RelayDelivery | null; unresolved: number } | null
  refusals: { since: string; counts: Record<string, number> } | null
}

/** 一頁投遞紀錄，由新到舊。 */
export interface RelayDeliveryPage {
  items: RelayDelivery[]
  total: number
  page: number
  pageSize: number
  retentionDays: number
}

/** 結果篩選的選項，順序就是畫面的順序。 */
export const results = { unresolved: '需要核對', accepted: 'ntfy 已接受', rejected: 'ntfy 拒絕', unknown: '結果未知', pending: '處理中或沒有結果' }

/** 入口拒絕的原因。這些請求沒有送到 ntfy，只留下次數。 */
export const refusalReasons: Record<string, string> = {
  400: '內容格式不符，或網址帶有查詢參數',
  403: 'Secret 缺少、空白、重複或不符',
  404: '路徑不符',
  405: '不是 POST',
  413: '內容過大',
  415: '媒體類型、字元集或壓縮不支援',
  429: '超過流量或同時處理的上限',
  503: '轉送暫停、唯讀、憑證或資料庫無法使用',
}

/** 投遞結果的圖示與文字。已接受只代表 ntfy 收下，不代表手機收到。 */
export function describeOutcome({ outcome, upstreamStatus, unresolved }: RelayDelivery) {
  const status = upstreamStatus === null ? '' : `（HTTP ${upstreamStatus}）`
  if (outcome === 'accepted') return { tone: 'good', label: 'ntfy 已接受' } as const
  if (outcome === 'rejected') return { tone: 'bad', label: `ntfy 拒絕${status}` } as const
  if (outcome === 'unknown') return { tone: 'warning', label: `結果未知${status}` } as const
  return { tone: 'warning', label: unresolved ? '沒有結果' : '處理中' } as const
}

/** 失敗或不明時的下一步。結果不明的訊息可能已經送達，不能建議重送。 */
export function adviseOn({ outcome, upstreamStatus, unresolved }: RelayDelivery) {
  if (unresolved) return '訊息可能已經送達。請依時間到 ntfy 的主題核對，後台不會重送。'
  if (outcome !== 'rejected') return ''
  if (upstreamStatus === 401) return '專用 Token 無效或已到期。'
  if (upstreamStatus === 403) return '專用帳號沒有寫入這個主題的權限，請核對規則與主題名稱。'
  if (upstreamStatus === 400) return '使用模板時，請確認 ntfy 已安裝同名的檔案。'
  if (upstreamStatus === 429) return 'ntfy 限制了流量。'
  return '請核對 ntfy 的位址與版本。'
}
