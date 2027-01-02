import cases from '../../examples/notifications/cases.json'
import { findIncompatibility, requiredFields, type ExampleFormat } from '../../examples/notifications/compatibility'

/** 一筆合成事件。expected 是預期結果，只供顯示與測試比對，不會混入 payload。 */
export interface NotificationExample {
  id: string
  source: string
  label: string
  /** null 代表不套模板，直接 POST 到 ntfy 的根路徑。 */
  template: Exclude<ExampleFormat, 'root'> | null
  payload: object
  expected: { titleIncludes?: string; messageIncludes?: string; priority?: number; rejectBeforePublish?: string }
}

/** 與契約測試共用同一份資料。從檔案移除一筆，頁面上的卡片就會消失。 */
export const examples = cases as NotificationExample[]

/** 各來源的說明。origin 是事件從哪裡來，sender 是實際呼叫 ntfy 的一方。 */
export const sources: Record<string, { name: string; origin: string; sender: string; note?: string }> = {
  Proxmox: { name: 'Proxmox VE', origin: 'PVE 的備份與系統事件', sender: 'PVE 的 Webhook 通知目標', note: '兩種發送方式選一種即可。事件不一定有 hostname，要使用前先查該事件提供的欄位。通知目標、Matcher 與手機要分開確認。' },
  Grafana: { name: 'Grafana', origin: 'Grafana 的告警規則', sender: 'Grafana 的 Webhook contact point', note: '同一組告警合併成一則，有變化或到重送間隔時會再送。message 空白時，本文會變成 ntfy 的預設文字，請檢查 Grafana 的訊息模板。' },
  Synology: { name: 'Synology NAS', origin: 'NAS 溫度指標，由既有的監控系統收集', sender: 'Grafana', note: '文字是合成資料，沒有建議的溫度門檻。改由 Alertmanager 發送時，請用 Alertmanager 的範例。' },
  UPS: { name: 'UPS', origin: 'UPS（NUT）來自 NUT Exporter，UPS（SNMP）來自 SNMP，都經過 Alloy 與監控後端', sender: 'Grafana', note: '不會連接或操作 UPS。' },
  GitHub: { name: 'GitHub', origin: 'GitHub 的 issue 事件', sender: 'GitHub Actions，或自己的轉送服務', note: 'GitHub 的 Webhook 設定不能加上 Authorization 標頭。不要因此開放匿名寫入，也不要把 Token 放進網址。' },
  Alertmanager: { name: 'Alertmanager', origin: 'Prometheus 等監控系統的告警', sender: 'Alertmanager 的 webhook_configs', note: '標題只取第一則告警的名稱，本文列出全部。' },
  Cloudflare: { name: 'Cloudflare', origin: 'Cloudflare Notifications 的告警', sender: 'Cloudflare 的通用 Webhook', note: '以自訂標頭帶上 Authorization，並標為秘密；Secret 欄位留空。不想安裝模板時，可以改用自訂標頭指定標題與本文，內容見專案的 Cloudflare 範例說明。Webhook 不帶 User-Agent，ntfy 的網域經過 Cloudflare 代理時要先放行這個路徑。請另外保留電子郵件通知。從這裡試送不能代替 Cloudflare 的 Save and Test。' },
}

export const missingExample = '找不到這個範例，可能已下架。'

/** 依網址上的識別碼尋找。同名參數重複時不猜測要用哪一個。 */
export const findExample = (id: unknown) => examples.find((item) => item.id === id)

/** 加上來源的完整名稱，各頁一致。 */
export const nameOf = ({ source, label }: NotificationExample) => `${sources[source]!.name}：${label}`

/** 放進編輯區與下載檔案的內容。 */
export const formatPayload = ({ payload }: NotificationExample) => JSON.stringify(payload, null, 2)

/** 範例的必要欄位。 */
export const fieldsOf = ({ template }: NotificationExample) => Object.keys(requiredFields[template ?? 'root'])

/**
 * 依範例的規則檢查一段 JSON，相容時傳回空字串。
 * 語法錯誤不在這裡說明，交給後台指出行列，兩種錯誤才不會混在一起。
 */
export function describeIncompatibility({ template }: NotificationExample, text: string) {
  let data: unknown
  try {
    data = JSON.parse(text)
  } catch {
    return ''
  }
  const reason = findIncompatibility(template ?? 'root', data)
  if (!reason) return ''
  if (reason === 'empty-alerts') return 'alerts 沒有任何告警'
  if (reason === 'unsupported-demo-event') return template === 'github' ? '只支援 issue 事件' : 'status 只支援 firing 與 resolved'
  if (reason.startsWith('invalid-')) return `選填欄位 ${reason.slice('invalid-'.length)} 的型別或格式不符`
  return `必要欄位 ${reason.slice('missing-'.length)} 缺少或型別不符`
}
