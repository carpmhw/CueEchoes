import type { TopicNote } from './ntfy'
import { request } from './session'

/** 登錄或修改主題。一律送出所有欄位：後台會保留省略的欄位，漏送就無法清空，復原也會不完整。 */
export const saveTopic = (method: 'POST' | 'PUT', { name, ...content }: TopicNote) =>
  request<void>(method, `/api/topics/${encodeURIComponent(name)}`, content)
