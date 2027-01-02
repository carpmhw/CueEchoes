import MarkdownIt, { type Token } from 'markdown-it'
import { h, type FunctionalComponent, type VNodeChild } from 'vue'

// 只用 CommonMark，停用原始 HTML 與自動連結，也不載入外掛；未啟用的語法會保留成文字。
const parser = new MarkdownIt('commonmark', { html: false, linkify: false })
// 只認完整的 HTTP(S) 網址，其餘連結不成立，原樣顯示。相對路徑會連到後台本身，也不接受。
parser.validateLink = (url) => /^https?:\/\/[^/\\]/i.test(url) && URL.canParse(url)

/** 有內容的節點。沒有列出的類型只留下裡面的文字。 */
function wrap(token: Token, children: VNodeChild[]): VNodeChild {
  switch (token.type) {
    // 緊密清單的段落標為隱藏，不另外換段。
    case 'paragraph_open': return token.hidden ? children : h('p', children)
    // 預覽區本身是第二層標題，內文從第三層開始，才不會打亂頁面的結構。
    case 'heading_open': return h(`h${Math.min(6, Number(token.tag.slice(1)) + 2)}`, { class: 'font-bold' }, children)
    case 'bullet_list_open': return h('ul', { class: 'list-disc ps-6' }, children)
    case 'ordered_list_open': return h('ol', { class: 'list-decimal ps-6', start: token.attrGet('start') ?? undefined }, children)
    case 'list_item_open': return h('li', children)
    case 'blockquote_open': return h('blockquote', { class: 'space-y-2 border-s-4 ps-3' }, children)
    case 'strong_open': return h('strong', children)
    case 'em_open': return h('em', children)
    // 解析器不檢查空的網址，沒有目的地時只留下文字。
    case 'link_open': return !token.attrGet('href') ? children : h('a', {
      href: token.attrGet('href'), target: '_blank', rel: 'noopener noreferrer', referrerpolicy: 'no-referrer', class: 'text-primary underline underline-offset-4',
    }, children)
    default: return children
  }
}

/** 沒有內層的節點。圖片只留下替代文字，不建立任何會連線的元素。 */
function leaf(token: Token): VNodeChild {
  switch (token.type) {
    case 'inline': return nest(token.children ?? [])
    case 'softbreak': return '\n'
    case 'hardbreak': return h('br')
    case 'hr': return h('hr')
    case 'code_inline': return h('code', { class: 'rounded-sm bg-accent px-1 font-mono text-accent-foreground' }, token.content)
    case 'fence':
    case 'code_block': return h('pre', { class: 'rounded-md border bg-background p-2 font-mono text-sm whitespace-pre-wrap' }, h('code', token.content))
    case 'image': return token.content ? `［圖片：${token.content}］` : '［圖片］'
    default: return token.content
  }
}

/** 把解析器的平面清單還原成巢狀節點。只產生上面列出的元素，不經過 HTML 字串。 */
function nest(tokens: Token[]): VNodeChild[] {
  const root: VNodeChild[] = []
  const open: { token: Token; children: VNodeChild[] }[] = []
  for (const token of tokens) {
    if (token.nesting === 1) {
      open.push({ token, children: [] })
      continue
    }
    const node = token.nesting === -1 ? open.pop()! : undefined
    ;(open.at(-1)?.children ?? root).push(node ? wrap(node.token, node.children) : leaf(token))
  }
  return root
}

/** 顯示一段 Markdown。 */
export const MarkdownBody: FunctionalComponent<{ source: string }> = ({ source }) => nest(parser.parse(source, {}))
MarkdownBody.props = ['source']
