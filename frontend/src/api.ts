/** 後台拒絕或無法處理的請求。status 為 0 代表根本沒有連上後台。 */
export class ApiError extends Error {
  // 行列只用於指出 JSON 錯誤，避免把原始輸入放進例外。
  constructor(
    readonly status: number,
    readonly code: string,
    readonly retryAfter = 0,
    /** 後台寫給使用者看的說明，只有後台自己拒絕的請求才有。 */
    readonly detail = '',
    readonly trackingId?: string,
    readonly field?: string,
    readonly line?: number,
    readonly column?: number,
  ) {
    super(`${status} ${code}`)
  }
}

export class TemplateBody {
  readonly json: string
  // 保留重複鍵與數字精度，讓後端判定原文。獨立一行使編輯器可對齊解析位置。
  // 格式與圖示放在事件之外，事件內的同名鍵不受影響；沒有啟用時不送出。
  constructor(topic: string, revision: number, templateId: string, payload: string, options: { markdown?: true; icon?: string } = {}) {
    this.json = `${JSON.stringify({ topic, revision, templateId, ...options }).slice(0, -1)},"payload":\n${payload}}`
  }
}

/** 送出同源請求。只負責傳輸與錯誤轉換，登入狀態由 session 處理。 */
export async function send<T>(method: string, path: string, antiforgeryToken: string, body?: unknown, attachment?: string): Promise<T> {
  const headers: Record<string, string> = {}
  if (method !== 'GET') headers['X-CSRF-TOKEN'] = antiforgeryToken
  if (body !== undefined) headers['Content-Type'] = 'application/json'

  let response: Response
  let text: string
  try {
    response = await fetch(path, { method, headers, body: body instanceof TemplateBody ? body.json : JSON.stringify(body) })
    if (attachment && response.ok) {
      if (response.headers.get('Content-Type')?.split(';')[0] !== attachment) throw new ApiError(response.status, 'invalid-response')
      return await response.blob() as T
    }
    // 內容傳到一半也可能斷線，和沒有連上一樣處理。
    text = await response.text()
  } catch (error) {
    if (error instanceof ApiError) throw error
    throw new ApiError(0, 'network')
  }

  // 前方的代理可能插入自己的網頁；內容不是 JSON 時，成功的狀態碼也不能當成後台的回應。
  let content
  try {
    content = text ? JSON.parse(text) : undefined
  } catch {
    throw new ApiError(response.status, 'invalid-response')
  }
  if (response.ok) return content as T
  throw new ApiError(response.status, content?.code ?? 'unknown', Number(response.headers.get('Retry-After') ?? 0),
    content?.code ? content.title : '', content?.trackingId, content?.field, content?.line, content?.column)
}

/** 轉成使用者看得懂的說明與下一步。 */
export function describeError(error: unknown): string {
  if (!(error instanceof ApiError)) throw error
  if (error.status === 0) return '連不上管理後台，請確認網路後再試。'
  if (error.status === 429) return `嘗試次數過多，請在 ${error.retryAfter} 秒後再試。`
  if (error.code === 'invalid-password') return '密碼不正確。'
  if (error.code === 'antiforgery') return '頁面閒置過久，剛才的操作沒有執行，請再試一次。'
  if (error.code === 'invalid-response') return '收到的不是管理後台的回應，請確認網路或代理設定後再試。'
  if (error.detail) return error.detail
  return `後台發生錯誤（${error.status}），請稍後再試。`
}
