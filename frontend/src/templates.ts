import type { AuditEntry } from './audit'

/** 草稿目前修訂的實測狀態；改過內容或對應後由後台改回 untested。 */
export type TemplateStatus = 'untested' | 'accepted' | 'verified' | 'failed' | 'unknown'

/** 一份本機草稿。test 是最近一次實測，可能屬於較早的修訂。 */
export interface TemplateView {
  id: string
  name: string
  displayName: string
  description: string
  revision: number
  updatedAt: string
  archivedAt: string | null
  link: { name: string; revision: number; linkedAt: string } | null
  test: { revision: number; name: string; at: string; outcome: AuditEntry['outcome']; received: boolean } | null
  status: TemplateStatus
  /** 只有單筆查詢附上原文。 */
  yaml?: string
}

export interface TemplateRevision {
  templateId: string
  number: number
  name: string
  displayName: string
  description: string
  yaml: string
  createdAt: string
  restoredFrom: number | null
  testedAt: string | null
  testedName: string | null
  testOutcome: AuditEntry['outcome'] | null
  testReceived: boolean | null
}

export interface TemplateReference { name: string; source: 'ntfy' | 'cueechoes'; yaml: string }

export interface TemplateList {
  /** 部署設定停用編輯時為 false，仍可查看與匯出。 */
  editable: boolean
  references: TemplateReference[]
  items: TemplateView[]
  registered: { id: string; name: string }[]
}

/** 只有 complete 會附上輸出。 */
export interface TemplatePreview {
  state: 'ready' | 'complete' | 'unsupported' | 'stopped' | 'failed'
  reason: string | null
  title: string | null
  message: string | null
  priority: string | null
}

/** 編輯區的內容。payload 是暫時的範例資料，不會送去儲存。 */
export interface TemplateContent { name: string; displayName: string; description: string; yaml: string; payload: string }

/** 要在編輯區開啟的項目。沒有 view 與 reference 時是還沒有儲存的新草稿。 */
export interface TemplateOpening {
  view?: TemplateView
  reference?: TemplateReference
  content?: Partial<TemplateContent>
  imported?: boolean
}

export const templatesPath = '/api/notification-templates'

/** 匯入前先在瀏覽器擋下，與後台的上限相同。 */
export const templateLimit = 32 * 1024

/** 專案範例使用的合成資料。 */
export const samplePayload = JSON.stringify({ severity: 'warning', title: '備份提醒', message: '請檢查測試工作。' }, null, 2)

/** 實測結果的說明。伺服器接受與接收端收到是兩件事，不合併成一個「成功」。 */
export const describeTest = (outcome: AuditEntry['outcome'] | null, received: boolean | null) =>
  outcome === 'succeeded' ? (received ? '實測成功' : '實測時 ntfy 已接受，但未驗證收件') : outcome === 'failed' ? '實測失敗' : '實測結果未知'

export const statuses: Record<TemplateStatus, { tone: 'good' | 'warning' | 'bad'; label: string }> = {
  untested: { tone: 'warning', label: '尚未驗證' },
  accepted: { tone: 'warning', label: '最近一次實測 ntfy 已接受，但未驗證收件' },
  verified: { tone: 'good', label: '最近一次實測成功' },
  failed: { tone: 'bad', label: '最近一次實測失敗' },
  unknown: { tone: 'warning', label: '最近一次實測結果未知' },
}

export interface LineChange { change: 'same' | 'added' | 'removed'; text: string }

/**
 * 逐行比對。先略過相同的開頭與結尾，中間再找最長的共同順序；
 * 改動範圍過大時整段視為替換，避免接近上限的內容卡住畫面。
 */
export function compareLines(before: string, after: string): LineChange[] {
  const old = before.split(/\r?\n/)
  const next = after.split(/\r?\n/)
  let start = 0
  while (start < old.length && start < next.length && old[start] === next[start]) start++
  let end = 0
  while (end < old.length - start && end < next.length - start && old.at(-1 - end) === next.at(-1 - end)) end++
  const removed = old.slice(start, old.length - end)
  const added = next.slice(start, next.length - end)
  const mark = (change: LineChange['change'], lines: string[]) => lines.map((text) => ({ change, text }))
  const middle: LineChange[] = []
  let [i, j] = [0, 0]
  if (removed.length * added.length <= 1_000_000) {
    // lengths[i][j] 是兩邊從 i、j 開始的最長共同行數。
    const lengths = Array.from({ length: removed.length + 1 }, () => new Uint32Array(added.length + 1))
    for (let a = removed.length - 1; a >= 0; a--)
      for (let b = added.length - 1; b >= 0; b--)
        lengths[a]![b] = removed[a] === added[b] ? lengths[a + 1]![b + 1]! + 1 : Math.max(lengths[a + 1]![b]!, lengths[a]![b + 1]!)
    while (i < removed.length && j < added.length) {
      if (removed[i] === added[j]) {
        middle.push({ change: 'same', text: removed[i++]! })
        j++
      } else if (lengths[i + 1]![j]! >= lengths[i]![j + 1]!) middle.push({ change: 'removed', text: removed[i++]! })
      else middle.push({ change: 'added', text: added[j++]! })
    }
  }
  return [...mark('same', old.slice(0, start)), ...middle, ...mark('removed', removed.slice(i)), ...mark('added', added.slice(j)), ...mark('same', old.slice(old.length - end))]
}
