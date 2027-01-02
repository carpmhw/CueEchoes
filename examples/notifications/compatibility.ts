/** 範例使用的模板；root 是不套模板、直接 POST 到 ntfy 根路徑的 JSON。 */
export type ExampleFormat = 'root' | 'ce-proxmox' | 'ce-cloudflare' | 'grafana' | 'github' | 'alertmanager'

type FieldType = 'string' | 'number' | 'array' | 'object'

/** 各格式的必要欄位與型別。頁面顯示與檢查共用這一份；alerts[] 代表每一則告警都要有。 */
export const requiredFields: Record<ExampleFormat, Readonly<Record<string, FieldType>>> = {
  root: { topic: 'string', title: 'string', message: 'string' },
  'ce-proxmox': { severity: 'string', title: 'string', message: 'string' },
  'ce-cloudflare': { text: 'string' },
  grafana: { status: 'string', title: 'string', message: 'string' },
  github: { action: 'string', 'issue.number': 'number', 'issue.title': 'string', 'issue.html_url': 'string', 'issue.user.html_url': 'string', 'repository.html_url': 'string' },
  alertmanager: { status: 'string', receiver: 'string', alerts: 'array', 'alerts[].labels.alertname': 'string', 'alerts[].annotations': 'object', 'alerts[].startsAt': 'string' },
}

const alertStates = ['firing', 'resolved']

/** 依路徑讀取欄位，途中不是物件時視為缺少。只讀自有屬性，不受原型上的名稱影響。 */
function read(data: unknown, path: string): unknown {
  return path.split('.').reduce<unknown>((value, key) =>
    value !== null && typeof value === 'object' && Object.hasOwn(value, key) ? (value as Record<string, unknown>)[key] : undefined, data)
}

/** 型別相符且有內容。空白文字不算；空物件算有提供，例如沒有摘要的 annotations。 */
function isValid(value: unknown, type: FieldType) {
  if (type === 'string') return typeof value === 'string' && value.trim() !== ''
  if (type === 'array') return Array.isArray(value)
  return typeof value === type && value !== null && !Array.isArray(value)
}

/**
 * 找出資料不符合範例的第一個原因，符合時傳回 null。
 * 這是範例本身的規則，用來在送出前擋下反例，不代表 ntfy 一定會拒絕相同內容。JSON 語法錯誤由解析的一方處理。
 */
export function findIncompatibility(format: ExampleFormat, payload: unknown): string | null {
  // 先認出事件種類，才不會把其他事件說成「缺少 issue 的某個欄位」。
  if (format === 'github' && (read(payload, 'issue') === undefined || read(payload, 'comment') !== undefined || read(payload, 'pull_request') !== undefined)) return 'unsupported-demo-event'
  if (format === 'alertmanager' && Array.isArray(read(payload, 'alerts')) && (read(payload, 'alerts') as unknown[]).length === 0) return 'empty-alerts'
  for (const [field, type] of Object.entries(requiredFields[format])) {
    const [list, rest] = field.split('[].') as [string, string?]
    const value = read(payload, list)
    if (rest ? !(Array.isArray(value) && value.every((item) => isValid(read(item, rest), type))) : !isValid(value, type)) return `missing-${field}`
  }
  // 只有根路徑 JSON 的這兩個鍵是 ntfy 的選項；模板事件中的同名鍵只是一般資料。
  if (format === 'root') {
    const [markdown, icon] = [read(payload, 'markdown'), read(payload, 'icon')]
    if (markdown !== undefined && typeof markdown !== 'boolean') return 'invalid-markdown'
    if (icon !== undefined && !(typeof icon === 'string' && /^https:\/\/[^\s/]/.test(icon))) return 'invalid-icon'
  }
  const status = read(payload, 'status')
  return (format === 'grafana' || format === 'alertmanager') && !alertStates.includes(status as string) ? 'unsupported-demo-event' : null
}
