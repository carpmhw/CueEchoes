export interface AuditEntry {
  id: number
  trackingId: string
  actor: string
  action: string
  username: string
  topic: string | null
  permission: string | null
  token: string | null
  startedAt: string
  completedAt: string | null
  received: boolean | null
  /** 發送通知時指定的格式與有無圖示。沒有這兩個選項的操作與升級前的紀錄為 null。 */
  markdown?: boolean | null
  hasIcon?: boolean | null
  outcome: 'pending' | 'succeeded' | 'failed' | 'unknown'
  unresolved: boolean
  review: { decision: 'applied' | 'notApplied'; reviewer: string; reviewedAt: string } | null
}

export const actions: Record<string, string> = {
  'admin.setup': '建立管理員', 'admin.password.change': '更換管理員密碼', 'admin.password.recover': '離線復原管理員密碼',
  'users.create': '建立帳號', 'users.password': '重設密碼', 'users.delete': '刪除帳號', 'acl.set': '設定規則', 'acl.remove': '移除規則',
  'tokens.others.create': '建立不到期的 Token', 'tokens.others.create-expiring': '建立會到期的 Token', 'tokens.others.revoke': '撤銷 Token',
  // 轉送已經移除，名稱留給保存期限內的舊紀錄。
  'relay.pause': '暫停 Webhook 轉送', 'relay.resume': '恢復 Webhook 轉送',
  'message.publish': '發送測試通知',
  'message.publish.custom': '發送自訂通知',
  'message.publish.template': '發送模板測試',
  'template.catalog.add': '登錄模板名稱',
  'template.catalog.remove': '解除模板登錄',
  'template.draft.create': '建立模板草稿', 'template.draft.import': '匯入模板草稿', 'template.draft.update': '更新模板草稿', 'template.draft.restore': '回復模板草稿',
  'template.draft.archive': '封存模板草稿', 'template.draft.link': '記錄模板安裝版本', 'template.draft.unlink': '解除模板對應',
  'notification.setup': '確認收發設定', 'notification.verify': '驗證候選主題', 'notification.activate': '啟用收發綁定',
  'notification.disable': '停用測試通知', 'notification.enable': '恢復測試通知', 'notification.remove': '移除測試主題',
  'notification.cancel': '取消收發設定', 'notification.resume': '繼續收發設定', 'notification.files': '切回檔案模式',
}
export const decisions = { applied: '已生效', notApplied: '未生效' }
export const outcomes = {
  succeeded: { tone: 'good', label: '成功' },
  failed: { tone: 'bad', label: '失敗，沒有執行' },
  unknown: { tone: 'warning', label: '未知' },
  pending: { tone: 'warning', label: '尚無結果' },
} as const

/** 只依後端判斷是否已滿一分鐘，避免裝置時鐘誤差。 */
export function outcomeLabel(entry: AuditEntry) {
  if (entry.unresolved) return entry.outcome === 'pending' ? '沒有結果，需要核對' : '未知，需要核對'
  if (entry.outcome === 'pending' && !entry.review) return '處理中'
  return outcomes[entry.outcome].label
}
