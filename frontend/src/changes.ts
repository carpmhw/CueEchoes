import { ApiError } from './api'
import type { AccessRule, NtfyUser } from './ntfy'
import { request } from './session'
import { matchRules } from './permissions'

/** 後台送出變更後的結果。trackingId 為 null 代表連後台的回應都沒有收到。 */
export interface ChangeResult {
  outcome: 'succeeded' | 'failed' | 'unknown'
  trackingId: string | null
  message: string
  auditSaved: boolean
  /** 剛建立的 Token 明文，只在這次回應出現；不可存入任何儲存空間。 */
  secret: string | null
}

/** 帳號頁可以開啟的變更。 */
export type AccountChange =
  | { kind: 'create' }
  | { kind: 'password' | 'delete'; user: NtfyUser }
  | { kind: 'set'; user: NtfyUser; rule?: AccessRule }
  | { kind: 'remove'; user: NtfyUser; rule: AccessRule }

/** 沒有收到後台自己的回應，因此不知道操作是否已經執行。 */
export const isUnanswered = (error: unknown) =>
  error instanceof ApiError && (error.status === 0 || error.code === 'invalid-response' || (error.status >= 500 && !error.detail))

/**
 * 送出一次變更，不重試。沒有收到後台自己的回應時，變更可能已經執行，因此回報未知而不是失敗；
 * 後台明確拒絕時才拋出例外，由表單顯示原因。
 */
export async function submitChange(method: string, path: string, body?: unknown): Promise<ChangeResult> {
  try {
    const result = await request<ChangeResult | undefined>(method, path, body)
    // 前方的代理可能以成功狀態回傳空白內容。
    if (result) return result
  } catch (error) {
    if (!isUnanswered(error)) throw error
  }
  return { outcome: 'unknown', trackingId: null, message: '沒有收到後台的回應，無法確認這項變更是否執行。', auditSaved: true, secret: null }
}

/** 表單與唯讀檢查共用優先順序，平手時不可誤報回退預設。 */
export function findEffectiveRule(rules: AccessRule[], username: string, topic: string) {
  return matchRules(rules, username, topic).winner
}
