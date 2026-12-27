import type { NtfyToken, ReadState } from './ntfy'
import { request } from './session'

/** 站內提醒的天數，也是網址參數可以使用的值。 */
export const reminderDays = [7, 14, 30] as const
export type ReminderDays = typeof reminderDays[number]

/** 所有一般帳號的 Token。asOf 是後台完成查詢的時間，判斷到期與閒置都以它為準，不使用瀏覽器的時鐘。 */
export interface TokenInventory {
  asOf: string
  /** partial 只涵蓋查詢成功的帳號；unavailable 代表無法判定，不可當成沒有 Token。 */
  state: 'complete' | 'partial' | 'unavailable'
  /** null 代表連帳號清單都沒有取得。 */
  totalAccounts: number | null
  checkedAccounts: number
  failures: { username: string; state: ReadState; reason: string; manual: string | null }[]
  reason: string | null
  items: { username: string; token: NtfyToken; note: string | null }[]
  /** 各天數內到期的累計數，無法判定時為 null。 */
  counts: Record<ReminderDays, number | null>
}

/** 尚未到期且剩餘時間不超過指定天數的項目。每天固定以 24 小時計，不受時區影響。 */
export function expiringTokens({ asOf, items }: Pick<TokenInventory, 'asOf' | 'items'>, days: ReminderDays) {
  return items.filter(({ token }) => {
    if (!token.expiresAt) return false
    const left = Date.parse(token.expiresAt) - Date.parse(asOf)
    return left > 0 && left <= days * 86_400_000
  })
}

/**
 * 查詢一次並算出各期限的數量。後台會逐一查詢每個帳號，因此只在使用者要求時呼叫，也不保留結果；
 * 數量與清單共用同一份資料，兩者才會一致。
 */
export async function fetchTokenInventory(): Promise<TokenInventory> {
  const view = await request<Omit<TokenInventory, 'counts'>>('GET', '/api/tokens')
  const count = (days: ReminderDays) => view.state === 'unavailable' ? null : expiringTokens(view, days).length
  return { ...view, counts: { 7: count(7), 14: count(14), 30: count(30) } }
}
