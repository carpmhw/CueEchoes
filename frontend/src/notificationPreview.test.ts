import { mount } from '@vue/test-utils'
import { describe, expect, test } from 'vitest'
import { nextTick } from 'vue'
import NotificationPreview from './components/NotificationPreview.vue'

/** 掛上預覽，傳回元件與本文區塊。 */
function show(message: string, props: Partial<{ title: string; tags: string[]; markdown: boolean; icon: string }> = {}) {
  const view = mount(NotificationPreview, { props: { title: '', tags: [], markdown: true, icon: '', message, ...props } })
  return { view, body: view.get('[data-body]') }
}
/** 去掉屬性，只比對結構與文字。 */
const outline = (html: string) => html.replace(/<(\w+)[^>]*>/g, '<$1>').replace(/<!--.*?-->/g, '').replace(/\n/g, '⏎').trim()

describe('本文', () => {
  test('純文字逐字顯示', () => {
    const message = '**粗** # 標題\n  - `a`\n<b>x</b>\n[連結](https://example.com)'
    const { body } = show(message, { markdown: false })
    expect(body.element.textContent).toBe(message)
    expect(body.findAll('strong, ul, code, b, a')).toHaveLength(0)
    expect(body.classes()).toContain('whitespace-pre-wrap')
  })

  test.each([
    ['強調', '**粗** *斜* ***都有***', '<p><strong>粗</strong> <em>斜</em> <em><strong>都有</strong></em></p>'],
    ['標題從預覽標題的下一層開始', '# 一\n### 三\n###### 六', '<h3>一</h3><h5>三</h5><h6>六</h6>'],
    ['清單', '- a\n- b\n  1. c', '<ul><li>a</li><li>b<ol><li>c</li></ol></li></ul>'],
    ['引用', '> 引用\n> 第二行', '<blockquote><p>引用⏎第二行</p></blockquote>'],
    ['分隔線', 'a\n\n---', '<p>a</p><hr>'],
    ['行內程式碼', '主機 `pve 01`', '<p>主機 <code>pve 01</code></p>'],
    ['程式碼區塊', '```sh\n  a **b**\n\n<i>\n```', '<pre><code>  a **b**⏎⏎&lt;i&gt;⏎</code></pre>'],
    ['縮排程式碼', '    a', '<pre><code>a⏎</code></pre>'],
    ['強制換行', 'a\\\nb', '<p>a<br>b</p>'],
  ])('%s', (_, message, expected) => expect(outline(show(message).body.element.innerHTML)).toBe(expected))

  test('有序清單保留起始編號', () => expect(show('7. a').body.get('ol').attributes('start')).toBe('7'))

  test('連結只接受 HTTP(S)，以新分頁開啟且不傳來源', () => {
    const { body } = show('[a](https://example.com/a?b=1&c=2) <http://example.com/b>')
    expect(body.findAll('a').map((a) => [a.attributes('href'), a.text()])).toEqual([['https://example.com/a?b=1&c=2', 'a'], ['http://example.com/b', 'http://example.com/b']])
    for (const a of body.findAll('a')) expect(a.attributes()).toMatchObject({ target: '_blank', rel: 'noopener noreferrer', referrerpolicy: 'no-referrer' })
  })

  test.each(['javascript:alert(1)', 'JaVaScRiPt:alert(1)', 'java&#115;cript:alert(1)', 'data:text/html,x', 'vbscript:x', 'file:///etc/passwd', 'mailto:a@example.com', '//evil.example.com', '/api/session', 'https:evil.example.com', 'https:///evil.example.com'])('不產生連結：%s', (url) => {
    const { body } = show(`[看這裡](${url}) <${url}>`)
    expect(body.find('a').exists()).toBe(false)
    expect(body.text()).toContain('看這裡')
  })

  test('網址文字不會自動變成連結', () => expect(show('https://example.com www.example.com').body.find('a').exists()).toBe(false))

  test('HTML 與不支援的語法顯示為文字', () => {
    const message = '<script>alert(1)</script>\n\n<img src=x onerror=alert(1)> a <b onclick=x>b</b>\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n~~c~~'
    const { body } = show(message)
    expect(body.findAll('script, img, b, table, del, s')).toHaveLength(0)
    for (const part of ['<script>alert(1)</script>', 'onerror=alert(1)', '|---|---|', '~~c~~']) expect(body.element.textContent).toContain(part)
  })

  test('內文圖片只顯示替代文字', () => {
    const { body } = show('![架構圖](https://cdn.example.com/a.png) ![](https://cdn.example.com/b.png) [![內](https://cdn.example.com/c.png)](https://example.com)')
    expect(body.find('img').exists()).toBe(false)
    expect(body.text()).toContain('［圖片：架構圖］')
    expect(body.text()).toContain('［圖片］')
    expect(body.get('a').text()).toBe('［圖片：內］')
    expect(body.html()).not.toContain('cdn.example.com')
  })

  test('標題與標籤不解析', () => {
    const { view } = show('a', { title: '**標題** <b>x</b>', tags: ['*warning*', '<i>'] })
    expect(view.text()).toContain('**標題** <b>x</b>')
    expect(view.text()).toContain('*warning*、<i>')
    expect(view.findAll('strong, b, i, em')).toHaveLength(0)
  })

  test('說明這是本機預覽', () => expect(show('').view.text()).toContain('本機預覽，手機通知樣式可能不同'))
})

test.each(['[看這裡]()', '[看這裡](<>)', '[看這裡]( "標題")'])('沒有網址時不產生連結：%s', (message) => {
  const { body } = show(message)
  expect(body.find('a').exists()).toBe(false)
  expect(body.text()).toContain('看這裡')
})

describe('圖示', () => {
  test('換址後舊圖片才回報失敗時，不撤下新的圖示', async () => {
    const view = mount(NotificationPreview, { attachTo: document.body, props: { title: '', message: '內文', tags: [], markdown: false, icon: 'https://slow.example.com/a.png' } })
    await view.get('[data-icon] button').trigger('click')
    const old = view.get('img').element
    await view.setProps({ icon: 'https://cdn.example.com/b.png' })
    await view.get('[data-icon] button').trigger('click')
    old.dispatchEvent(new Event('error'))
    await nextTick()
    expect(view.get('img').attributes('src')).toBe('https://cdn.example.com/b.png')
    expect(view.get('[role=status]').text()).toBe('')
    view.unmount()
  })

  const icon = 'https://cdn.example.com/icon.png'

  test('按下後才載入，不傳來源；換址或清空後要再按一次', async () => {
    const { view } = show('內文', { icon: ` ${icon} ` })
    expect(view.find('img').exists()).toBe(false)
    await view.get('[data-icon] button').trigger('click')
    expect(view.get('img').attributes()).toMatchObject({ src: icon, referrerpolicy: 'no-referrer', alt: '通知圖示' })
    for (const next of ['https://cdn.example.com/b.png', icon, '']) {
      await view.setProps({ icon: next })
      expect(view.find('img').exists()).toBe(false)
    }
    expect(view.find('[data-icon] button').exists()).toBe(false)
    expect(view.get('[data-icon]').text()).toContain('無圖示')
  })

  test('載入後可以收起', async () => {
    const { view } = show('內文', { icon })
    await view.get('[data-icon] button').trigger('click')
    expect(view.get('[data-icon] button').text()).toBe('收起圖示')
    await view.get('[data-icon] button').trigger('click')
    expect(view.find('img').exists()).toBe(false)
  })

  test('失敗時提示並保留文字，可以再試一次', async () => {
    const { view, body } = show('**內文**', { title: '標題', icon })
    document.body.append(view.element)
    await view.get('[data-icon] button').trigger('click')
    await view.get('img').trigger('error')
    expect(view.find('img').exists()).toBe(false)
    expect(view.get('[role=status]').text()).toContain('無法載入')
    expect(view.text()).toContain('標題')
    expect(body.text()).toBe('內文')
    await view.get('[data-icon] button').trigger('click')
    expect(view.find('img').exists()).toBe(true)
    expect(view.get('[role=status]').text()).toBe('')
    await view.setProps({ icon: 'https://cdn.example.com/b.png' })
    await nextTick()
    expect(view.get('[role=status]').text()).toBe('')
    view.element.remove()
  })

  test.each(['http://cdn.example.com/a.png', 'javascript:alert(1)', 'https://a:b@cdn.example.com/a.png'])('不合規的網址不提供載入：%s', (url) => {
    const { view } = show('a', { icon: url })
    expect(view.find('[data-icon] button').exists()).toBe(false)
    expect(view.get('[data-icon]').text()).toContain('網址不合規')
  })
})
