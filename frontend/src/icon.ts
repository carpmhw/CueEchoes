// 主機不含 @，因此帳號密碼會在此拒絕；路徑中的 @ 不受影響。
const pattern = /^https:\/\/(?:\[[\da-f:.]+\]|[^\s\p{Cc}/?#@\\:[\]]+)(?::\d+)?(?:[/?#][^\s\p{Cc}\\]*)?$/iu

/** 圖示網址被拒絕時的說明，與後台相同。 */
export const iconHint = '圖示網址必須是 https:// 開頭的完整網址，不可包含帳號密碼、空白、控制字元或反斜線。'

/**
 * 檢查圖示網址並修剪兩端空格。空字串代表沒有圖示，undefined 代表不合規。
 * 規則與後台的 CustomNotification.TryParseIcon 相同，測例共用 testing/iconUrls.json；只檢查格式，不連線。
 */
export function parseIcon(text: string) {
  const trimmed = text.replace(/^ +| +$/g, '')
  if (!trimmed) return ''
  return pattern.test(trimmed) && URL.canParse(trimmed) ? `https${trimmed.slice(5)}` : undefined
}
