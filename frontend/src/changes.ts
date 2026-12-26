import { ApiError } from './api'
import type { AccessRule, NtfyUser } from './ntfy'
import { request } from './session'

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

/** ntfy 保存規則時會在底線前加上跳脫字元，比較長度時也計算在內。 */
const storedLength = (rule: AccessRule) => rule.topic.replaceAll('_', '\\_').length

/** 能否寫入，用於長度相同時的比較。 */
const writable = (rule: AccessRule) => Number(rule.permission === 'read-write' || rule.permission === 'write-only')

/**
 * 找出帳號對一個主題實際套用的規則，順序與 ntfy v2.39.0 相同：帳號自己的規則先於所有人的規則，
 * 其次是較長的樣式，再來是可以寫入的規則，都相同時是萬用規則。因此精確規則不一定優先。
 */
export function findEffectiveRule(rules: AccessRule[], username: string, topic: string): AccessRule | undefined {
  for (const owner of [username, '*']) {
    const [best] = rules
      .filter((rule) => rule.username === owner && new RegExp(`^${rule.topic.replaceAll('*', '.*')}$`).test(topic))
      .sort((a, b) => storedLength(b) - storedLength(a) || writable(b) - writable(a) || Number(a.topic === topic) - Number(b.topic === topic))
    if (best) return best
  }
  return undefined
}
